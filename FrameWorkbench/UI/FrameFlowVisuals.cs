using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.PIX;

namespace FrameWorkbench;

internal sealed partial class FrameFlowPanel
{
    private static Brush FlowAccent => SystemColors.HighlightBrush;
    private static Brush FlowAccentText => SystemColors.HighlightTextBrush;
    private static Brush FlowText => SystemColors.WindowTextBrush;
    private static Brush FlowBorder => SystemColors.ControlDarkBrush;
    private static readonly Brush[] StageColors =
    [
        BrushOf("#285F83"), BrushOf("#536374"), BrushOf("#276B66"),
        BrushOf("#835923"), BrushOf("#674690"), BrushOf("#3E6270"),
    ];

    private static Brush BrushOf(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private static void ApplyFlowTheme(Panel panel)
    {
        panel.SetBinding(Panel.BackgroundProperty, EventRuler.ThemeBrush(PIXTheme.WindowBackgroundBrushProperty, SystemColors.WindowBrush));
        panel.SetBinding(TextElement.ForegroundProperty, EventRuler.ThemeBrush(PIXTheme.ControlForegroundBrushProperty, FlowText));
        panel.UseLayoutRounding = true;
    }

    private static StackPanel StageSection() => new() { Margin = new(15, 2, 15, 4) };

    private static Border Card(UIElement child)
    {
        var border = new Border { Child = child, Padding = new(18, 14, 18, 16),
            BorderThickness = new(1), CornerRadius = new(11) };
        border.SetBinding(Border.BackgroundProperty, EventRuler.ThemeBrush(PIXTheme.PanelBackgroundBrushProperty, SystemColors.ControlBrush));
        border.SetBinding(Border.BorderBrushProperty, EventRuler.ThemeBrush(PIXTheme.ControlBorderBrushProperty, FlowBorder));
        return border;
    }

    private static TextBlock Muted(string value, double size = 12)
    {
        var label = Text(value, size);
        label.Opacity = .82;
        return label;
    }

    private static FrameworkElement StageNumber(int number)
    {
        var label = Text(number.ToString(), 14, bold: true);
        label.Foreground = SystemParameters.HighContrast ? FlowAccentText : Brushes.White;
        label.Margin = new(0);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.HorizontalAlignment = HorizontalAlignment.Center;
        return new Border { Width = 30, Height = 30, CornerRadius = new(15), Margin = new(0, 0, 10, 0),
            Background = SystemParameters.HighContrast ? FlowAccent : StageColors[(number - 1) % StageColors.Length],
            VerticalAlignment = VerticalAlignment.Center, Child = label };
    }

    private static FrameworkElement FlowArrow(bool horizontal = false)
    {
        var arrow = new Path
        {
            Data = Geometry.Parse(horizontal ? "M 0,6 L 23,6 M 17,0 L 23,6 L 17,12" : "M 7,0 L 7,25 M 0,18 L 7,25 L 14,18"),
            StrokeThickness = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new(horizontal ? 3 : 0, 5, horizontal ? 3 : 0, 5),
        };
        arrow.SetBinding(Shape.StrokeProperty, EventRuler.ThemeBrush(PIXTheme.ControlForegroundBrushProperty, FlowText));
        arrow.Opacity = .65;
        return arrow;
    }

    internal static void ConfigureList(ListBox list)
    {
        // The native PIX theme can supply a ListBox style without an ItemsPresenter.
        var scroll = new FrameworkElementFactory(typeof(ScrollViewer)) { Name = "PART_ScrollViewer" };
        scroll.SetValue(ScrollViewer.CanContentScrollProperty, true);
        scroll.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        scroll.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        scroll.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        list.Template = new ControlTemplate(typeof(ListBox)) { VisualTree = scroll };
        list.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        list.Background = Brushes.Transparent;
        list.Padding = new(0);
    }

    private static Style DirectoryStyle()
    {
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 2, 3, 2)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(9, 6, 7, 6)));
        style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 34d));
        style.Setters.Add(new Setter(Control.BackgroundProperty,
            EventRuler.ThemeBrush(PIXTheme.PanelBackgroundBrushProperty, SystemColors.ControlBrush)));
        style.Setters.Add(new Setter(Control.ForegroundProperty,
            EventRuler.ThemeBrush(PIXTheme.ControlForegroundBrushProperty, FlowText)));
        var border = new FrameworkElementFactory(typeof(Border)) { Name = "StageDirectoryItem" };
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        var template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, .8, "StageDirectoryItem"));
        template.Triggers.Add(hover);
        var selected = new Trigger { Property = Selector.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Border.BackgroundProperty, FlowAccent, "StageDirectoryItem"));
        selected.Setters.Add(new Setter(Control.ForegroundProperty, FlowAccentText));
        selected.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.SemiBold));
        template.Triggers.Add(selected);
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }

    private static Expander Expansion(string title, UIElement child, bool open)
    {
        var expander = new Expander { Header = title, Content = child, IsExpanded = open, Margin = new(0, 6, 0, 3),
            Padding = new(5), FontSize = 13 };
        expander.SetBinding(Control.ForegroundProperty, EventRuler.ThemeBrush(PIXTheme.ControlForegroundBrushProperty, FlowText));
        expander.SetBinding(Control.BackgroundProperty, EventRuler.ThemeBrush(PIXTheme.WindowBackgroundBrushProperty, SystemColors.ControlBrush));
        return expander;
    }

    private sealed class TextureGrid : UniformGrid
    {
        protected override Size MeasureOverride(Size constraint)
        {
            int columns = Children.Count > 1 && constraint.Width >= 550 ? 2 : 1;
            if (Columns != columns) Columns = columns;
            return base.MeasureOverride(constraint);
        }
    }

    private static void AddMedia(Panel panel, FrameFlowTexture[] textures, Func<FrameFlowTexture, int, FrameworkElement> card)
    {
        if (textures.Length == 0) return;
        var grid = new TextureGrid { Margin = new(-4, 3, -4, 0) };
        foreach (var texture in textures) grid.Children.Add(card(texture, textures.Length == 1 ? 236 : 202));
        panel.Children.Add(grid);
    }

    private sealed class TransferPanel : Panel
    {
        public TransferPanel(UIElement input, UIElement output)
        {
            Margin = new(-4, 2, -4, 1);
            Children.Add(input);
            Children.Add(FlowArrow(horizontal: true));
            Children.Add(FlowArrow());
            Children.Add(output);
        }

        protected override Size MeasureOverride(Size available)
        {
            bool wide = available.Width >= 590;
            double cell = wide ? (available.Width - 36) / 2 : available.Width;
            Children[0].Measure(new(cell, double.PositiveInfinity));
            Children[1].Measure(wide ? new(36, 40) : new(0, 0));
            Children[2].Measure(wide ? new(0, 0) : new(available.Width, 36));
            Children[3].Measure(new(cell, double.PositiveInfinity));
            double height = wide ? Math.Max(Children[0].DesiredSize.Height, Children[3].DesiredSize.Height) :
                Children[0].DesiredSize.Height + 36 + Children[3].DesiredSize.Height;
            double width = double.IsInfinity(available.Width) ?
                Children[0].DesiredSize.Width + Children[3].DesiredSize.Width + 36 : available.Width;
            return new(width, height);
        }

        protected override Size ArrangeOverride(Size final)
        {
            if (final.Width >= 590)
            {
                double cell = (final.Width - 36) / 2;
                Children[0].Arrange(new(0, 0, cell, Children[0].DesiredSize.Height));
                Children[1].Arrange(new(cell, 0, 36, final.Height));
                Children[2].Arrange(new(0, 0, 0, 0));
                Children[3].Arrange(new(cell + 36, 0, cell, Children[3].DesiredSize.Height));
            }
            else
            {
                double before = Children[0].DesiredSize.Height;
                Children[0].Arrange(new(0, 0, final.Width, before));
                Children[1].Arrange(new(0, 0, 0, 0));
                Children[2].Arrange(new(0, before, final.Width, 36));
                Children[3].Arrange(new(0, before + 36, final.Width, Children[3].DesiredSize.Height));
            }
            return final;
        }
    }

    private static FrameworkElement TransferGrid(UIElement input, UIElement output) => new TransferPanel(input, output);

    private static FrameworkElement TextureCard(FrameFlowTexture texture, int height,
        Action<FrameFlowTexture, FrameworkElement, Image, TextBlock> bind,
        Action<FrameFlowTexture>? open = null, Action<FrameworkElement, FrameFlowChannel[]>? channels = null,
        Action<FrameworkElement>? volume = null)
    {
        var block = new StackPanel();
        FrameworkElement Name(FrameFlowTexture snapshot, string label, int size) =>
            open == null ? Text(label, size, bold: true) :
                Button(label, snapshot.Caption, () => open(snapshot), isLink: true, fontSize: size);

        if (texture.Before is { } earlier)
        {
            block.Children.Add(Text("前后对照", 17, bold: true));
            var labels = new UniformGrid { Columns = 2, Margin = new(0, 3, 0, 4) };
            labels.Children.Add(Name(earlier, $"之前 · Global ID {earlier.Fact.Global}", 13));
            labels.Children.Add(Name(texture, $"之后 · Global ID {texture.Fact.Global}", 13));
            block.Children.Add(labels);
            var surface = PreviewSurface(Math.Max(300, height));
            var left = AddImage(surface, earlier);
            var right = AddImage(surface, texture);
            AddDivider(surface, left, right, texture, interactive: open != null);
            block.Children.Add(surface);
            block.Children.Add(Text(texture.Name, 15, bold: true));
            block.Children.Add(Muted($"{texture.Caption} · {ChannelName(texture.Channel)}"));
        }
        else
        {
            block.Children.Add(Name(texture, texture.Name, 17));
            block.Children.Add(Muted($"{texture.Caption} · {ChannelName(texture.Channel)}"));
            var surface = PreviewSurface(height);
            AddImage(surface, texture);
            block.Children.Add(surface);
        }

        if (texture.Observation != null) block.Children.Add(Muted(texture.Observation, 13));
        if (texture.Description is { Length: > 0 } detail) block.Children.Add(Text(detail, 13));
        var groups = ChannelGroups(texture);
        foreach (var group in groups.Where(c => c.Label != null || c.Description != null))
            block.Children.Add(Muted(string.Join(" · ", new[] { ChannelName(group.Channel), group.Label, group.Description }
                .Where(part => !string.IsNullOrWhiteSpace(part)))));
        if (channels != null && groups.Length > 1)
        {
            var target = new Button { Content = $"▦  通道详情（{groups.Length}）", Margin = new(0, 7, 0, 0),
                Padding = new(8, 6, 8, 6), HorizontalContentAlignment = HorizontalAlignment.Left };
            target.Click += (_, _) => channels(target, groups);
            block.Children.Add(target);
        }
        if (volume != null && texture.VolumeDepth > 1)
        {
            var target = new Button { Content = $"深度切片（{texture.VolumeDepth}）", Margin = new(0, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left };
            target.Click += (_, _) => volume(target);
            block.Children.Add(target);
        }
        var card = Card(block);
        card.CornerRadius = new(7);
        card.Padding = new(10, 7, 10, 9);
        card.Margin = new(4, 4, 4, 4);
        card.SetBinding(Border.BackgroundProperty, EventRuler.ThemeBrush(PIXTheme.WindowBackgroundBrushProperty, SystemColors.WindowBrush));
        return card;

        Grid AddImage(Grid surface, FrameFlowTexture snapshot)
        {
            var image = new Image { Stretch = Stretch.Uniform, SnapsToDevicePixels = true };
            // Clip the full-width layer, in the same coordinates as the divider.
            // WPF may arrange the uniformly fitted Image at a smaller width.
            var layer = new Grid { ClipToBounds = true };
            layer.Children.Add(image);
            var status = Muted("等待预览");
            status.HorizontalAlignment = HorizontalAlignment.Center;
            status.VerticalAlignment = VerticalAlignment.Center;
            surface.Children.Add(layer);
            surface.Children.Add(status);
            // A partial comparison keeps both statuses visible without pretending the snapshots match.
            if (texture.Before != null) status.HorizontalAlignment = ReferenceEquals(snapshot, texture) ?
                HorizontalAlignment.Right : HorizontalAlignment.Left;
            bind(snapshot, surface, image, status);
            return layer;
        }
    }

    private static Grid PreviewSurface(int height)
    {
        var surface = new Grid { Height = height, ClipToBounds = true, Margin = new(0, 4, 0, 5) };
        surface.SetBinding(Panel.BackgroundProperty, EventRuler.ThemeBrush(PIXTheme.PanelBackgroundBrushProperty, SystemColors.ControlBrush));
        return surface;
    }

    private static void AddDivider(Grid surface, FrameworkElement left, FrameworkElement right, FrameFlowTexture texture, bool interactive)
    {
        var overlay = new Canvas { IsHitTestVisible = false };
        var line = new Border { Width = 2, Background = Brushes.WhiteSmoke };
        var handle = new Border { Width = 25, Height = 34, CornerRadius = new(12),
            Background = StageColors[0], BorderBrush = Brushes.WhiteSmoke, BorderThickness = new(2) };
        overlay.Children.Add(line);
        if (interactive) overlay.Children.Add(handle);
        surface.Children.Add(overlay);

        double ratio = .5;
        surface.SizeChanged += (_, _) => Apply();
        if (interactive)
        {
            surface.Focusable = true;
            surface.Cursor = Cursors.SizeWE;
            AutomationProperties.SetName(surface, $"对照 Global ID {texture.Before!.Fact.Global} 和 {texture.Fact.Global}。可用方向键移动分隔线。");
            surface.MouseLeftButtonDown += (_, e) =>
            {
                surface.Focus();
                surface.CaptureMouse();
                Drag(e.GetPosition(surface).X);
                e.Handled = true;
            };
            surface.MouseMove += (_, e) => { if (surface.IsMouseCaptured) Drag(e.GetPosition(surface).X); };
            surface.MouseLeftButtonUp += (_, e) =>
            {
                if (!surface.IsMouseCaptured) return;
                surface.ReleaseMouseCapture();
                e.Handled = true;
            };
            surface.KeyDown += (_, e) =>
            {
                if (e.Key is not (Key.Left or Key.Right or Key.Home or Key.End)) return;
                ratio = e.Key switch { Key.Home => 0, Key.End => 1, Key.Left => Math.Max(0, ratio - .04), _ => Math.Min(1, ratio + .04) };
                Apply();
                e.Handled = true;
            };
        }

        Rect ImageRect()
        {
            double width = texture.Width ?? texture.Binding.Width;
            double height = texture.Height ?? texture.Binding.Height;
            double aspect = width > 0 && height > 0 ? width / height : 1;
            double w = Math.Min(surface.ActualWidth, surface.ActualHeight * aspect);
            double h = w / aspect;
            return new((surface.ActualWidth - w) / 2, (surface.ActualHeight - h) / 2, w, h);
        }

        void Drag(double x)
        {
            var rect = ImageRect();
            if (rect.Width <= 0) return;
            ratio = Math.Clamp((x - rect.Left) / rect.Width, 0, 1);
            Apply();
        }

        void Apply()
        {
            var rect = ImageRect();
            double x = rect.Left + rect.Width * ratio;
            left.Clip = new RectangleGeometry(new Rect(0, 0, x, surface.ActualHeight));
            right.Clip = new RectangleGeometry(new Rect(x, 0, Math.Max(0, surface.ActualWidth - x), surface.ActualHeight));
            line.Height = rect.Height;
            Canvas.SetLeft(line, x - 1);
            Canvas.SetTop(line, rect.Top);
            Canvas.SetLeft(handle, x - handle.Width / 2);
            Canvas.SetTop(handle, rect.Top + (rect.Height - handle.Height) / 2);
        }
    }

    private static string ChannelName(string channel) =>
        channel switch { "rgb" => "RGB", "rgba" => "RGBA", "depth" => "深度", "a" => "Alpha", _ => channel.ToUpperInvariant() };

    internal static FrameFlowChannel[] ChannelGroups(FrameFlowTexture texture)
    {
        string format = texture.Binding.Format.ToUpperInvariant();
        bool alpha = Regex.IsMatch(format, @"(?:^|_)A8_|(?:B|G)\d+A\d+_|BC[1237]_");
        bool green = Regex.IsMatch(format, @"R\d+G\d+|B\d+G\d+");
        bool blue = Regex.IsMatch(format, @"G\d+B\d+|B\d+G\d+R");
        bool Supported(FrameFlowChannel c) => c.Channel switch
        {
            "a" => alpha, "g" or "rg" => green || format.Contains("BC5_", StringComparison.Ordinal),
            "b" => blue, "ba" => blue && alpha, "depth" => texture.Channel == "depth" || texture.Binding.Position?.Binding == "PIX_BINDING_DEPTH",
            _ => true,
        };
        if (texture.Channels != null) return texture.Channels.Where(Supported).ToArray();
        if (texture.Channel == "depth") return [];
        if (alpha && (blue || format.Contains("BC", StringComparison.Ordinal))) return [new("rgb"), new("a")];
        if (green && !blue || format.Contains("BC5_", StringComparison.Ordinal)) return [new("r"), new("g")];
        return [];
    }

    private async void OpenChannels(FrameFlowDocument current, FrameFlowTexture texture, FrameworkElement target, FrameFlowChannel[] channels)
    {
        if (!ReferenceEquals(diagram, current)) return;
        var body = new StackPanel();
        ApplyFlowTheme(body);
        body.Children.Add(Text($"{texture.Name} · 通道详情", 17, bold: true));
        body.Children.Add(Muted(texture.Caption));
        var grid = new TextureGrid { Margin = new(0, 5, 0, 0) };
        body.Children.Add(grid);
        var popup = new Popup { PlacementTarget = target, Placement = PlacementMode.Center, AllowsTransparency = true, StaysOpen = false };
        var close = Button("关闭", "关闭通道详情", () => popup.IsOpen = false);
        close.HorizontalAlignment = HorizontalAlignment.Right;
        body.Children.Add(close);
        var wrapper = Card(body);
        wrapper.Width = Math.Clamp(View.ActualWidth - 35, 278, 850);
        popup.Child = new ScrollViewer { Content = wrapper, MaxHeight = Math.Max(280, View.ActualHeight - 38), Focusable = false };
        using var request = CancellationTokenSource.CreateLinkedTokenSource(contextLifetime.Token);
        popup.Closed += (_, _) => { if (!request.IsCancellationRequested) request.Cancel(); };
        using var registration = request.Token.Register(() => _ = View.Dispatcher.BeginInvoke(() => popup.IsOpen = false));
        var pending = new List<Media>();
        foreach (var channel in channels)
        {
            var variant = channel.Channel is "rgb" or "rgba" && texture.Channel == "rgba" ? texture :
                texture with { Channel = channel.Channel == "rgb" ? "rgba" : channel.Channel, Sha256 = null };
            var surface = PreviewSurface(175);
            var image = new Image { Stretch = Stretch.Uniform };
            var status = Muted("等待预览");
            status.HorizontalAlignment = HorizontalAlignment.Center;
            status.VerticalAlignment = VerticalAlignment.Center;
            surface.Children.Add(image);
            surface.Children.Add(status);
            var content = new StackPanel { Margin = new(5, 2, 5, 4) };
            string format = channel.Channel is "rg" or "ba" ?
                $"{channel.Channel[..1].ToUpperInvariant()} / {channel.Channel[1..].ToUpperInvariant()}" : ChannelName(channel.Channel);
            content.Children.Add(Text(channel.Label == null ? format : $"{channel.Label} · {format}", 14, bold: true));
            content.Children.Add(surface);
            if (channel.Description is { Length: > 0 } description) content.Children.Add(Muted(description));
            grid.Children.Add(content);
            pending.Add(new(variant, surface, image, status));
        }
        popup.IsOpen = true;
        close.Focus();
        body.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { popup.IsOpen = false; e.Handled = true; } };
        try
        {
            foreach (var entry in pending)
            {
                request.Token.ThrowIfCancellationRequested();
                entry.Status.Text = "正在读取预览…";
                var result = previewCache.GetValueOrDefault(entry.Texture) ?? await GetPreview(current, entry.Texture, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (result.Image != null) Remember(entry.Texture, result);
                Paint(entry, result);
            }
            if (popup.IsOpen)
            {
                var dismissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                popup.Closed += (_, _) => dismissed.TrySetResult();
                await dismissed.Task.WaitAsync(request.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally { popup.IsOpen = false; }
    }
}
