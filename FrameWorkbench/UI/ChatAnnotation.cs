using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FrameWorkbench;

internal static class ChatAnnotation
{
    internal static byte[] Encode(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    internal static BitmapSource Decode(byte[] image)
    {
        using var stream = new MemoryStream(image);
        var frame = BitmapFrame.Create(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad
        );
        frame.Freeze();
        return frame;
    }

    private static byte[] SaveInk(StrokeCollection strokes)
    {
        using var stream = new MemoryStream();
        strokes.Save(stream);
        return stream.ToArray();
    }

    internal static ChatFile? Edit(
        Window? owner,
        ChatStore store,
        ChatTarget target,
        byte[] original,
        ChatFile? prior = null
    )
    {
        var bitmap = Decode(original);
        var ink = new InkCanvas
        {
            Width = bitmap.PixelWidth,
            Height = bitmap.PixelHeight,
            Background = new ImageBrush(bitmap) { Stretch = Stretch.Fill },
            DefaultDrawingAttributes = new DrawingAttributes
            {
                Color = Colors.OrangeRed,
                Width = 4,
                Height = 4,
                FitToCurve = false,
                IgnorePressure = true,
            },
        };
        if (prior?.Marks != null)
        {
            using var stream = new MemoryStream(store.Read(prior.Marks));
            ink.Strokes = new StrokeCollection(stream);
        }
        var undo = new Stack<byte[]>();
        var redo = new Stack<byte[]>();
        byte[] state = SaveInk(ink.Strokes);
        void Record()
        {
            var next = SaveInk(ink.Strokes);
            if (state.AsSpan().SequenceEqual(next))
                return;
            undo.Push(state);
            state = next;
            redo.Clear();
        }
        void Restore(Stack<byte[]> from, Stack<byte[]> to)
        {
            if (!from.TryPop(out var next))
                return;
            to.Push(state);
            state = next;
            using var stream = new MemoryStream(next);
            ink.Strokes = new StrokeCollection(stream);
        }
        var root = new DockPanel();
        var bar = new WrapPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        var mode = new ComboBox
        {
            ItemsSource = new[] { "画笔", "圈", "箭头", "橡皮" },
            SelectedIndex = 0,
        };
        bar.Children.Add(mode);
        mode.SelectionChanged += (_, _) =>
            ink.EditingMode = mode.SelectedIndex switch
            {
                0 => InkCanvasEditingMode.Ink,
                3 => InkCanvasEditingMode.EraseByPoint,
                _ => InkCanvasEditingMode.None,
            };
        var color = new ComboBox
        {
            ItemsSource = new[] { "红", "黄", "绿", "白" },
            SelectedIndex = 0,
        };
        color.SelectionChanged += (_, _) =>
            ink.DefaultDrawingAttributes.Color = new[]
            {
                Colors.OrangeRed,
                Colors.Gold,
                Colors.Lime,
                Colors.White,
            }[color.SelectedIndex];
        bar.Children.Add(color);
        var width = new Slider
        {
            Minimum = 2,
            Maximum = 24,
            Value = 4,
            Width = 80,
            ToolTip = "笔宽",
        };
        width.ValueChanged += (_, _) =>
        {
            ink.DefaultDrawingAttributes.Width = ink.DefaultDrawingAttributes.Height = width.Value;
            ink.EraserShape = new EllipseStylusShape(width.Value * 3, width.Value * 3);
        };
        bar.Children.Add(width);
        Point? anchor = null;
        ink.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (mode.SelectedIndex is 1 or 2)
            {
                anchor = e.GetPosition(ink);
                ink.CaptureMouse();
                e.Handled = true;
            }
        };
        ink.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (anchor is { } a)
            {
                var b = e.GetPosition(ink);
                var pts = new StylusPointCollection();
                void P(double x, double y) => pts.Add(new StylusPoint(x, y));
                if (mode.SelectedIndex == 1)
                {
                    for (int i = 0; i <= 80; i++)
                    {
                        double angle = i * Math.PI / 40;
                        P(
                            (a.X + b.X) / 2 + (b.X - a.X) / 2 * Math.Cos(angle),
                            (a.Y + b.Y) / 2 + (b.Y - a.Y) / 2 * Math.Sin(angle)
                        );
                    }
                }
                else
                {
                    Vector d = b - a;
                    if (d.Length > 0)
                    {
                        double n = Math.Min(25, d.Length / 3);
                        d.Normalize();
                        Vector s = new(-d.Y, d.X);
                        foreach (
                            var point in new[]
                            {
                                a,
                                b,
                                b - n * d + n * .55 * s,
                                b,
                                b - n * d - n * .55 * s,
                            }
                        )
                            P(point.X, point.Y);
                    }
                }
                if (pts.Count > 0)
                    ink.Strokes.Add(new Stroke(pts, ink.DefaultDrawingAttributes.Clone()));
                anchor = null;
                ink.ReleaseMouseCapture();
                Record();
                e.Handled = true;
            }
            else
                ink.Dispatcher.BeginInvoke(new Action(Record));
        };
        bar.Children.Add(OutputWorkbench.MakeButton("撤销", "撤销标注", () => Restore(undo, redo)));
        bar.Children.Add(OutputWorkbench.MakeButton("重做", "恢复标注", () => Restore(redo, undo)));
        bar.Children.Add(OutputWorkbench.MakeButton("清除", "清除标注", () =>
            {
                ink.Strokes.Clear();
                Record();
            }));
        var box = new Viewbox { Stretch = Stretch.Uniform, Child = ink };
        var win = new Window
        {
            Owner = owner,
            Title = "标注渲染目标 · " + target.Label,
            Width = 820,
            Height = 580,
            Content = root,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        bar.Children.Add(
            OutputWorkbench.MakeButton("加入对话", "保存原图和标注", () => win.DialogResult = true)
        );
        root.Children.Add(box);
        if (win.ShowDialog() != true)
            return null;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(bitmap, new Rect(0, 0, ink.Width, ink.Height));
            ink.Strokes.Draw(dc);
        }
        var result = new RenderTargetBitmap(
            bitmap.PixelWidth,
            bitmap.PixelHeight,
            96,
            96,
            PixelFormats.Pbgra32
        );
        result.Render(visual);
        var bytes = Encode(result);
        return new(
            prior?.Id ?? Guid.NewGuid().ToString("N"),
            $"RT 标注 · {target.Event}.png",
            "image/png",
            store.Blob(bytes),
            bytes.Length,
            store.Blob(original),
            store.Blob(SaveInk(ink.Strokes)),
            target
        );
    }
}
