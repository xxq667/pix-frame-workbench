using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FrameWorkbench;

// The viewport is expressed in texture coordinates. The reference column uses
// the same zoom and centre only when the two source extents are equal.
internal sealed class ChannelCanvas : FrameworkElement
{
    private static readonly Pen Halo = Stroke(Colors.Black, 3);
    private static readonly Pen Crosshair = Stroke(Color.FromRgb(99, 226, 255), 1);
    private static readonly Pen Region = Stroke(Color.FromRgb(255, 207, 115), 1);
    private static readonly Brush Backdrop = new SolidColorBrush(Color.FromRgb(23, 24, 26));
    private BitmapSource? source, reference;
    private Point? drag;
    private Point center;
    private bool selecting, moved;
    private bool second;
    internal ChannelView State { get; private set; } = new(new());
    internal bool SelectArea { get; set; }
    internal event Action<int, int>? Hover;
    internal event Action? SelectionChanged;
    internal event Action<bool>? Peek;
    internal event Action? ViewChanged;

    internal ChannelCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        Cursor = Cursors.Cross;
        AutomationProperties.SetName(this, "通道画布");
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        MouseLeave += (_, _) => ReportPin();
        LostMouseCapture += (_, _) => drag = null;
        LostKeyboardFocus += (_, _) => Peek?.Invoke(false);
    }

    private static Pen Stroke(Color color, double width)
    {
        var result = new Pen(new SolidColorBrush(color), width);
        result.Freeze();
        return result;
    }

    internal void Set(BitmapSource? image, ChannelView state, BitmapSource? before = null)
    {
        source = image;
        reference = before;
        State = state;
        drag = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        InvalidateVisual();
        ReportPin();
        ViewChanged?.Invoke();
    }

    internal void Display(BitmapSource image)
    {
        source = image;
        InvalidateVisual();
    }

    internal void Fit(bool actual = false)
    {
        if (source == null || ActualWidth <= 0 || ActualHeight <= 0) return;
        double ratio = Math.Min(PaneWidth / source.PixelWidth, ActualHeight / source.PixelHeight);
        Update(State with { Zoom = actual ? 1 / (ratio * VisualTreeHelper.GetDpi(this).DpiScaleX) : 1, CenterX = .5, CenterY = .5 });
    }

    internal void ClearArea()
    {
        Update(State with { Area = null });
        SelectionChanged?.Invoke();
    }

    internal void Pin(int x, int y)
    {
        if (source == null || x < 0 || x >= source.PixelWidth || y < 0 || y >= source.PixelHeight) return;
        Update(State with { X = x, Y = y });
        ReportPin();
        SelectionChanged?.Invoke();
    }

    private void ReportPin()
    {
        if (State is { X: int x, Y: int y }) Hover?.Invoke(x, y);
        else Hover?.Invoke(-1, -1);
    }

    private double PaneWidth => reference == null ? ActualWidth : ActualWidth / 2;
    private bool SameExtent => reference == null || reference.PixelWidth == source?.PixelWidth && reference.PixelHeight == source.PixelHeight;

    private Rect ImageBounds(BitmapSource image, bool left)
    {
        double fit = Math.Min(PaneWidth / image.PixelWidth, ActualHeight / image.PixelHeight);
        bool sync = !left || SameExtent;
        double w = fit * image.PixelWidth * (sync ? State.Zoom : 1);
        double h = fit * image.PixelHeight * (sync ? State.Zoom : 1);
        return new Rect((!left && reference != null ? 1.5 : .5) * PaneWidth - w * (sync ? State.CenterX : .5),
            ActualHeight * .5 - h * (sync ? State.CenterY : .5), w, h);
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Backdrop, null, new Rect(RenderSize));
        if (source == null || ActualWidth <= 0 || ActualHeight <= 0) return;
        if (reference != null) Draw(reference, true);
        Draw(source, false);
        if (reference != null) dc.DrawLine(Halo, new(PaneWidth, 0), new(PaneWidth, ActualHeight));

        void Draw(BitmapSource image, bool left)
        {
            var rect = ImageBounds(image, left);
            dc.PushClip(new RectangleGeometry(new(left || reference == null ? 0 : PaneWidth, 0, PaneWidth, ActualHeight)));
            dc.DrawImage(image, rect);
            if (!left || SameExtent)
            {
                double scale = rect.Width / image.PixelWidth;
                if (State.Area is { } area)
                {
                    Rect selection = new(rect.Left + area.X * scale, rect.Top + area.Y * scale, area.Width * scale, area.Height * scale);
                    dc.DrawRectangle(null, Halo, selection);
                    dc.DrawRectangle(null, Region, selection);
                }
                if (State is { X: int px, Y: int py })
                {
                    double x = Math.Round(rect.Left + (px + .5) * scale) + .5;
                    double y = Math.Round(rect.Top + (py + .5) * scale) + .5;
                    foreach (var pen in new[] { Halo, Crosshair })
                    {
                        dc.DrawLine(pen, new(x - 13, y), new(x - 3, y));
                        dc.DrawLine(pen, new(x + 3, y), new(x + 13, y));
                        dc.DrawLine(pen, new(x, y - 13), new(x, y - 3));
                        dc.DrawLine(pen, new(x, y + 3), new(x, y + 13));
                    }
                }
            }
            dc.Pop();
        }
    }

    private (int X, int Y)? Texel(Point p, bool clamp = false)
    {
        if (source == null || PaneWidth <= 0 || ActualHeight <= 0) return null;
        bool left = reference != null && (clamp ? !second : p.X < PaneWidth);
        if (left && !SameExtent) return null;
        var rect = ImageBounds(source, left);
        if (!clamp && !rect.Contains(p)) return null;
        return (Math.Clamp((int)((p.X - rect.X) * source.PixelWidth / rect.Width), 0, source.PixelWidth - 1),
            Math.Clamp((int)((p.Y - rect.Y) * source.PixelHeight / rect.Height), 0, source.PixelHeight - 1));
    }

    private void Update(ChannelView state)
    {
        State = state with { CenterX = Math.Clamp(state.CenterX, 0, 1), CenterY = Math.Clamp(state.CenterY, 0, 1) };
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (source == null || drag.HasValue) return;
        var pos = e.GetPosition(this);
        bool left = reference != null && pos.X < PaneWidth;
        if (left && !SameExtent) return;
        var rect = ImageBounds(source, left);
        if (rect.Width <= 0 || rect.Height <= 0) return;
        double zoom = Math.Clamp(State.Zoom * Math.Pow(1.22, e.Delta / 120.0), .25, 256);
        double delta = 1 - State.Zoom / zoom;
        Update(State with { Zoom = zoom,
            CenterX = State.CenterX + ((pos.X - rect.Left) / rect.Width - State.CenterX) * delta,
            CenterY = State.CenterY + ((pos.Y - rect.Top) / rect.Height - State.CenterY) * delta });
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (source == null || e.ChangedButton is not (MouseButton.Left or MouseButton.Middle)) return;
        Focus();
        if (e.ClickCount > 1) { Fit(); return; }
        Point pos = e.GetPosition(this);
        if (Texel(pos) == null) return;
        second = reference != null && pos.X >= PaneWidth;
        selecting = e.ChangedButton == MouseButton.Left && (SelectArea || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        moved = false;
        center = new(State.CenterX, State.CenterY);
        drag = pos;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        Point pos = e.GetPosition(this);
        if (source == null) return;
        if (drag is not { } start)
        {
            if (State.X == null)
            {
                if (Texel(pos) is { } point) Hover?.Invoke(point.X, point.Y);
                else ReportPin();
            }
            return;
        }
        var d = pos - start;
        if (!moved && d.Length < 2) return;
        moved = true;
        if (selecting && Texel(start, true) is { } a && Texel(pos, true) is { } b)
            Update(State with { Area = new(Math.Min(a.X,b.X), Math.Min(a.Y,b.Y), Math.Abs(a.X-b.X)+1, Math.Abs(a.Y-b.Y)+1) });
        else
        {
            var rect = ImageBounds(source, false);
            if (rect.Width > 0 && rect.Height > 0)
                Update(State with { CenterX = center.X - d.X / rect.Width, CenterY = center.Y - d.Y / rect.Height });
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (drag == null || e.ChangedButton is not (MouseButton.Left or MouseButton.Middle)) return;
        drag = null;
        ReleaseMouseCapture();
        if (!moved && e.ChangedButton == MouseButton.Left && Texel(e.GetPosition(this)) is { } p)
        {
            if (State.X == p.X && State.Y == p.Y) Unpin(); else Pin(p.X, p.Y);
        }
        else if (selecting) SelectionChanged?.Invoke();
        e.Handled = true;
    }

    internal void Unpin()
    {
        Update(State with { X = null, Y = null });
        ReportPin();
        SelectionChanged?.Invoke();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Space) { if (!e.IsRepeat) Peek?.Invoke(true); e.Handled = true; }
        if (e.Key == Key.Escape) { Unpin(); ClearArea(); e.Handled = true; }
        if (State is not { X: int x, Y: int y }) return;
        var (dx, dy) = e.Key switch { Key.Left => (-1,0), Key.Right => (1,0), Key.Up => (0,-1), Key.Down => (0,1), _ => (0,0) };
        if (dx != 0 || dy != 0) { Pin(x + dx, y + dy); e.Handled = true; }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.Key == Key.Space) { Peek?.Invoke(false); e.Handled = true; }
    }
}
