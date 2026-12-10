using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.PIX;

namespace FrameWorkbench;

internal sealed class EventRuler : FrameworkElement
{
    private const double Inset = 72;
    private const double RightInset = 12;
    private const double RulerHeight = 20;
    private const double PassHeight = 22;
    private const double UsageHeight = 23;
    private const double HitRadius = 6;
    public const double HeadingTop = RulerHeight + PassHeight;
    public const double HeadingHeight = 23;
    private const double UsageTop = HeadingTop + HeadingHeight;
    public const double PlotHeight = UsageTop + UsageHeight;

    private static readonly DependencyProperty BackgroundProperty = RegisterBrush(nameof(BackgroundProperty),
        SystemColors.WindowBrush);
    private static readonly DependencyProperty ForegroundProperty = RegisterBrush(nameof(ForegroundProperty),
        SystemColors.WindowTextBrush);
    private static readonly DependencyProperty SeparatorProperty = RegisterBrush(nameof(SeparatorProperty),
        SystemColors.ControlDarkBrush);
    private static readonly DependencyProperty UsageFillProperty = RegisterBrush(nameof(UsageFillProperty),
        SystemColors.WindowBrush);

    private static readonly (Brush Fill, Brush Border, Brush Text) LightPass =
        (FrozenBrush(0xB1, 0xAC, 0xD6), FrozenBrush(0x59, 0x50, 0x8C), FrozenBrush(0x23, 0x1D, 0x37));
    private static readonly (Brush Fill, Brush Border, Brush Text) DarkPass =
        (FrozenBrush(0x55, 0x49, 0x77), FrozenBrush(0xB1, 0xA5, 0xE8), FrozenBrush(0xF7, 0xF4, 0xFF));

    private static readonly (string Label, string Glyph, Brush Brush, double Baseline)[] UsageStyles =
    [
        ("读", "▾", FrozenBrush(220, 156, 33), 9),
        ("写", "▴", FrozenBrush(52, 154, 224), 14),
        ("读写", "◆", FrozenBrush(55, 165, 118), 18),
        ("Barrier", "▏", FrozenBrush(201, 104, 166), 7),
        ("Clear", "○", FrozenBrush(133, 147, 109), 7)
    ];

    private readonly record struct PassHit(Rect Bounds, Rect Arrow, EventNavigation.Pass Pass);
    private readonly record struct ScopeEntry(string Key, double Left, double Width);

    private readonly Action<EventNavigation.Location> navigate;
    private readonly List<PassHit> visiblePasses = [];
    private readonly List<ScopeEntry> path = [];
    private EventNavigation.Pass[] roots = [];
    private EventNavigation.Pass[] passes = [];
    private EventNavigation.Usage[] usage = [];
    private EventNavigation.Usage[][] usageByKind = UsageStyles.Select(_ => Array.Empty<EventNavigation.Usage>()).ToArray();
    private uint? queue;
    private uint? cursor;
    private bool hasBounds;
    private double first;
    private double last = 1;
    private double left;
    private double width = 1;
    private bool syncingScrollBar;
    private Point? dragStart;
    private bool canPan;
    private double dragLeft;
    private bool dragged;

    public EventRuler(Action<EventNavigation.Location> navigate)
    {
        this.navigate = navigate;
        SetBinding(BackgroundProperty, ThemeBrush(PIXTheme.PanelBackgroundBrushProperty, SystemColors.WindowBrush));
        SetBinding(ForegroundProperty, ThemeBrush(PIXTheme.ControlForegroundBrushProperty, SystemColors.WindowTextBrush));
        SetBinding(SeparatorProperty, ThemeBrush(PIXTheme.ControlBorderBrushProperty, SystemColors.ControlDarkBrush));
        SetBinding(UsageFillProperty, ThemeBrush(PIXTheme.WindowBackgroundBrushProperty, SystemColors.WindowBrush));

        ScrollBar.ValueChanged += (_, args) =>
        {
            if (!syncingScrollBar) SetViewport(args.NewValue, width);
        };
        AutomationProperties.SetName(ScrollBar, "时间线横向滚动");
    }

    public ScrollBar ScrollBar { get; } = new()
    {
        Orientation = Orientation.Horizontal,
        Height = 15,
        Margin = new Thickness(Inset, 0, RightInset, 0),
        IsEnabled = false
    };

    public EventNavigation.Pass? Scope { get; private set; }
    public event Action? ScopeChanged;

    public static Binding ThemeBrush(DependencyProperty property, Brush fallback) => new()
    {
        Source = Theme.Instance,
        Path = new PropertyPath("(0).(1)", ThemeRoot.ThemeProperty, property),
        FallbackValue = fallback,
        TargetNullValue = fallback
    };

    public static FrameworkElement CreateLegend(FrameworkElement surface)
    {
        var legend = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 4, 0) };
        var labels = new List<(Run Text, string Label)>();
        foreach (var (label, glyph, brush, _) in UsageStyles)
        {
            var item = new TextBlock { Margin = new Thickness(3, 0, 4, 0), ToolTip = label, FontSize = 11 };
            item.SetBinding(TextBlock.ForegroundProperty, ThemeBrush(PIXTheme.ControlForegroundBrushProperty, SystemColors.WindowTextBrush));
            item.Inlines.Add(new Run(glyph) { Foreground = brush, FontWeight = FontWeights.Bold });
            var text = new Run();
            item.Inlines.Add(text);
            labels.Add((text, label));
            legend.Children.Add(item);
        }
        surface.SizeChanged += (_, args) =>
        {
            foreach (var (text, label) in labels)
                text.Text = args.NewSize.Width >= 530 ? $" {label}" : "";
        };
        return legend;
    }

    public void SetBounds(uint min, uint max)
    {
        if (min == uint.MaxValue || max == uint.MaxValue || max < min) return;
        double end = (double)max + 1;
        if (hasBounds && first == min && last == end) return;
        bool wasFit = !hasBounds || width == last - first;
        hasBounds = true;
        first = min;
        last = end;
        if (wasFit) Fit();
        else SetViewport(left, width);
    }

    public void SetPasses(uint queueId, EventNavigation.Pass[] entries)
    {
        if (queue != queueId) path.Clear();
        queue = queueId;
        roots = entries;
        ShowScope();
    }

    public void SetUsage(EventNavigation.Usage[] entries)
    {
        usage = entries;
        var groups = entries.ToLookup(mark => mark.Kind);
        usageByKind = UsageStyles.Select((_, kind) => groups[(EventNavigation.UsageKind)kind].ToArray()).ToArray();
        InvalidateVisual();
    }

    public void SetCursor(uint? id, bool panIntoView)
    {
        if (cursor == id) return;
        cursor = id;
        if (panIntoView && hasBounds && id is { } selected && selected >= first && selected < last)
        {
            double padding = width / TrackWidth * HitRadius;
            if (selected < left) SetViewport(selected - padding, width);
            else if (selected > left + width) SetViewport(selected - width + padding, width);
        }
        InvalidateVisual();
    }

    public void Fit() => SetViewport(first, last - first);

    public void Back()
    {
        if (path.Count == 0) return;
        var previous = path[^1];
        path.RemoveAt(path.Count - 1);
        ShowScope();
        SetViewport(previous.Left, previous.Width);
    }

    private void Enter(EventNavigation.Pass pass)
    {
        if (pass.Children.Length == 0) return;
        path.Add(new ScopeEntry(pass.Key, left, width));
        ShowScope();
        double span = (double)pass.Last - pass.First + 1;
        double padding = Math.Max(1, span * 0.06);
        SetViewport(pass.First - padding, span + 2 * padding);
    }

    private void ShowScope()
    {
        Scope = null;
        passes = roots;
        for (int i = 0; i < path.Count; i++)
        {
            var group = Array.Find(passes, pass => pass.Key == path[i].Key);
            if (group == null || group.Children.Length == 0)
            {
                path.RemoveRange(i, path.Count - i);
                break;
            }
            Scope = group;
            passes = group.Children;
        }
        visiblePasses.Clear();
        ScopeChanged?.Invoke();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        visiblePasses.Clear();
        var clip = new Rect(0, 0, ActualWidth, ActualHeight);
        drawing.DrawRectangle(GetBrush(BackgroundProperty), null, clip);
        if (ActualWidth <= Inset + RightInset || ActualHeight <= 0) return;

        drawing.PushClip(new RectangleGeometry(clip));
        var line = new Pen(GetBrush(SeparatorProperty), 1);
        var trackBackground = GetBrush(UsageFillProperty);
        drawing.DrawRectangle(trackBackground, null, new Rect(0, RulerHeight, ActualWidth, PassHeight));
        drawing.DrawRectangle(trackBackground, null, new Rect(0, UsageTop, ActualWidth, UsageHeight));
        foreach (var y in new[] { RulerHeight, HeadingTop, UsageTop })
            drawing.DrawLine(line, new Point(0, y + 0.5), new Point(ActualWidth, y + 0.5));

        var foreground = GetBrush(ForegroundProperty);
        DrawText(drawing, "Global ID", 9, 3, Inset - 13, foreground);
        DrawText(drawing, "Pass", 9, RulerHeight + 4, Inset - 13, foreground);

        drawing.PushClip(new RectangleGeometry(new Rect(Inset, 0, TrackWidth, ActualHeight)));
        if (hasBounds)
        {
            DrawRuler(drawing, line, foreground);
            DrawPasses(drawing, trackBackground);
            DrawUsage(drawing);
        }
        if (cursor is { } id && id >= left && id <= left + width)
        {
            var x = Pixel(id);
            drawing.DrawLine(new Pen(foreground, 1.5), new Point(x, 0), new Point(x, ActualHeight));
            drawing.DrawGeometry(foreground, null, Polygon(new(x - 4, 0), new(x + 4, 0), new(x, 6)));
        }
        drawing.Pop();
        drawing.Pop();
    }

    private void DrawRuler(DrawingContext drawing, Pen line, Brush foreground)
    {
        double step = NiceStep(width / Math.Max(1, TrackWidth / 77));
        for (double id = Math.Ceiling(left / step) * step; id <= left + width && id < last; id += step)
        {
            double x = Pixel(id);
            drawing.DrawLine(line, new Point(x, RulerHeight - 5), new Point(x, RulerHeight));
            if (x + 20 < ActualWidth - RightInset)
                DrawText(drawing, id.ToString("0", CultureInfo.InvariantCulture), x + 3, 3,
                    Math.Min(72, ActualWidth - RightInset - x - 3), foreground);
        }
    }

    private void DrawPasses(DrawingContext drawing, Brush trackBackground)
    {
        double end = left + width;
        var background = (trackBackground as SolidColorBrush)?.Color ?? SystemColors.WindowColor;
        var luminance = 0.2126 * background.ScR + 0.7152 * background.ScG + 0.0722 * background.ScB;
        var (fill, outline, text) = luminance < 0.35 ? DarkPass : LightPass;
        var border = new Pen(outline, 1);
        foreach (var pass in passes)
        {
            if (pass.Last + 1d <= left || pass.First >= end) continue;
            double x0 = Pixel(Math.Max(left, pass.First));
            double x1 = Pixel(Math.Min(end, pass.Last + 1d));
            double size = x1 - x0;
            var body = new Rect(x0, RulerHeight + 2, Math.Max(2, size - 1), PassHeight - 4);
            var arrow = Rect.Empty;
            if (size < 11)
            {
                double x = x0 + size / 2;
                drawing.DrawLine(border, new Point(x, body.Top + 2), new Point(x, body.Bottom - 2));
                body = new Rect(x - 2, body.Top, 4, body.Height);
            }
            else
            {
                drawing.DrawRectangle(fill, border, body);
                double labelStart = body.Left + 4;
                if (pass.Children.Length > 0 && size >= 18 && pass.First >= left)
                {
                    arrow = new Rect(body.Left, body.Top, 15, body.Height);
                    var middle = body.Top + body.Height / 2;
                    drawing.DrawGeometry(text, null, Polygon(new(body.Left + 6, middle - 3), new(body.Left + 6, middle + 3), new(body.Left + 10, middle)));
                    labelStart = arrow.Right + 2;
                }
                if (body.Right - labelStart >= 20)
                    DrawText(drawing, pass.Label, labelStart, body.Top + 1, body.Right - labelStart - 3, text);
            }
            visiblePasses.Add(new PassHit(body, arrow, pass));
        }
    }

    private void DrawUsage(DrawingContext drawing)
    {
        double right = left + width;
        for (int kind = 0; kind < usageByKind.Length; kind++)
        {
            var marks = usageByKind[kind];
            var (_, _, brush, baseline) = UsageStyles[kind];
            int index = LowerBound(marks, left);
            while (index < marks.Length && marks[index].Id <= right)
            {
                double start = Pixel(marks[index++].Id);
                double end = start;
                while (index < marks.Length && marks[index].Id <= right && Pixel(marks[index].Id) - end <= 7)
                    end = Pixel(marks[index++].Id);
                double y = UsageTop + baseline;
                if (end - start >= 1)
                {
                    var band = Polygon(new(start - 4, y + 3), new(start, y - 3), new(end, y - 3), new(end + 4, y + 3));
                    drawing.DrawGeometry(brush, null, band);
                }
                else DrawGlyph(drawing, (EventNavigation.UsageKind)kind, brush, start, y);
            }
        }
    }

    private static void DrawGlyph(DrawingContext drawing, EventNavigation.UsageKind kind, Brush brush, double x, double y)
    {
        switch (kind)
        {
            case EventNavigation.UsageKind.Read:
                drawing.DrawGeometry(brush, null, Polygon(new(x - 4, y - 3), new(x + 4, y - 3), new(x, y + 4)));
                break;
            case EventNavigation.UsageKind.Write:
                drawing.DrawGeometry(brush, null, Polygon(new(x - 5, y + 4), new(x + 5, y + 4), new(x, y - 4)));
                break;
            case EventNavigation.UsageKind.ReadWrite:
                drawing.DrawGeometry(brush, null, Polygon(new(x, y - 4), new(x + 4, y), new(x, y + 4), new(x - 4, y)));
                break;
            case EventNavigation.UsageKind.Barrier:
                drawing.DrawRectangle(brush, null, new Rect(x - 1.5, y - 5, 3, 10));
                break;
            case EventNavigation.UsageKind.Clear:
                drawing.DrawEllipse(null, new Pen(brush, 1.5), new Point(x, y), 3.5, 3.5);
                break;
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs args)
    {
        Zoom(args.GetPosition(this).X, Math.Pow(0.77, args.Delta / 120d));
        args.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs args)
    {
        var point = args.GetPosition(this);
        dragStart = point;
        dragLeft = left;
        dragged = false;
        canPan = HitPass(point) == null && HitUsage(point) == null;
        CaptureMouse();
        args.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        var point = args.GetPosition(this);
        if (dragStart is { } origin && IsMouseCaptured)
        {
            double delta = point.X - origin.X;
            dragged |= Math.Abs(delta) > SystemParameters.MinimumHorizontalDragDistance;
            if (canPan && dragged) SetViewport(dragLeft - delta * width / TrackWidth, width);
            return;
        }
        var usageMark = HitUsage(point);
        var passHit = HitPass(point);
        string? tip = usageMark is { } mark ? UsageTooltip(mark)
            : passHit is { } hit ? PassTooltip(hit.Pass, hit.Arrow.Contains(point)) : null;
        if (!Equals(ToolTip, tip)) ToolTip = tip;
        Cursor = tip == null ? Cursors.Arrow : Cursors.Hand;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs args)
    {
        if (dragStart == null) return;
        var point = args.GetPosition(this);
        var origin = dragStart.Value;
        dragStart = null;
        ReleaseMouseCapture();
        if (!dragged && Math.Abs(point.Y - origin.Y) <= SystemParameters.MinimumVerticalDragDistance)
            ActivateAt(point);
        args.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs args)
    {
        dragStart = null;
        base.OnLostMouseCapture(args);
    }

    public event Action<EventNavigation.Pass>? PassSelected;

    private void ActivateAt(Point point)
    {
        if (HitUsage(point) is { } mark) navigate(mark.Target);
        else if (HitPass(point) is { } hit)
        {
            if (hit.Arrow.Contains(point)) Enter(hit.Pass);
            else PassSelected?.Invoke(hit.Pass);
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs args)
    {
        var point = args.GetPosition(this);
        if (OnUsageTrack(point))
        {
            var snapshot = usage;
            var nearby = NearbyUsage(point.X, 22).Take(16).ToArray();
            if (nearby.Length == 0) return;
            var menu = new ContextMenu { PlacementTarget = this, Placement = PlacementMode.MousePoint };
            foreach (var mark in nearby)
            {
                var item = new MenuItem { Header = UsageTooltip(mark) };
                item.Click += (_, _) => { if (ReferenceEquals(usage, snapshot)) navigate(mark.Target); };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
            args.Handled = true;
        }
        else if (HitPass(point) is { Pass: { Children.Length: > 0 } pass })
        {
            var menu = new ContextMenu { PlacementTarget = this, Placement = PlacementMode.MousePoint };
            var item = new MenuItem { Header = "展开子阶段" };
            item.Click += (_, _) => { if (passes.Contains(pass)) Enter(pass); };
            menu.Items.Add(item);
            menu.IsOpen = true;
            args.Handled = true;
        }
    }

    private bool OnUsageTrack(Point point) => point.Y >= UsageTop && point.Y <= UsageTop + UsageHeight &&
        point.X >= Inset && point.X <= ActualWidth - RightInset;

    private EventNavigation.Usage? HitUsage(Point point)
    {
        if (!OnUsageTrack(point)) return null;
        var (start, end) = UsageWindow(point.X, HitRadius);
        double id = IdAt(point.X);
        double distance = double.PositiveInfinity;
        EventNavigation.Usage? closest = null;
        for (int i = start; i < end; i++)
        {
            var mark = usage[i];
            double gap = Math.Abs(mark.Id - id);
            bool sameDistance = Math.Abs(gap - distance) <= 1e-8;
            if (sameDistance ? mark.Target.Context.Id == queue && closest?.Target.Context.Id != queue : gap < distance)
            {
                distance = gap;
                closest = mark;
            }
        }
        return closest;
    }

    private IEnumerable<EventNavigation.Usage> NearbyUsage(double x, double radius)
    {
        double targetId = IdAt(x);
        var (start, end) = UsageWindow(x, radius);
        return usage.Skip(start).Take(end - start).OrderBy(mark => Math.Abs(mark.Id - targetId))
            .ThenBy(mark => mark.Target.Context.Id != queue).ThenBy(mark => mark.Id);
    }

    private (int Start, int End) UsageWindow(double x, double radius)
    {
        double min = Math.Max(left, IdAt(x - radius));
        double max = Math.Min(left + width, IdAt(x + radius));
        return (LowerBound(usage, min), LowerBound(usage, Math.Floor(max) + 1));
    }

    private PassHit? HitPass(Point point)
    {
        if (point.Y < RulerHeight || point.Y >= HeadingTop || point.X < Inset || point.X > ActualWidth - RightInset) return null;
        PassHit? nearest = null;
        double distance = double.PositiveInfinity;
        foreach (var hit in visiblePasses)
        {
            if (!hit.Bounds.Contains(point)) continue;
            double gap = Math.Abs(point.X - (hit.Bounds.Left + hit.Bounds.Width / 2));
            if (gap >= distance) continue;
            distance = gap;
            nearest = hit;
        }
        return nearest;
    }

    private static string UsageTooltip(EventNavigation.Usage mark) =>
        $"{UsageStyles[(int)mark.Kind].Label} · Global ID {mark.Id} · {mark.Target.Context.Name} · {mark.Name}";

    private static string PassTooltip(EventNavigation.Pass pass, bool arrow) =>
        $"{pass.Label} · Global ID {pass.First}–{pass.Last} · {pass.Target.Context.Name}{(arrow ? " · 展开子阶段" : "")}";

    private static int LowerBound(EventNavigation.Usage[] marks, double id)
    {
        int low = 0, high = marks.Length;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (marks[mid].Id < id) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    private void Zoom(double x, double factor)
    {
        double fraction = Math.Clamp((x - Inset) / TrackWidth, 0, 1);
        double zoomed = Math.Clamp(width * factor, 1, last - first);
        SetViewport(left + (width - zoomed) * fraction, zoomed);
    }

    private void SetViewport(double start, double span)
    {
        width = Math.Clamp(span, 1, last - first);
        left = Math.Clamp(start, first, last - width);
        syncingScrollBar = true;
        try
        {
            ScrollBar.Minimum = first;
            ScrollBar.Maximum = last - width;
            ScrollBar.ViewportSize = width;
            ScrollBar.SmallChange = Math.Max(1, width / 20);
            ScrollBar.LargeChange = width;
            ScrollBar.Value = left;
            ScrollBar.IsEnabled = width < last - first;
        }
        finally { syncingScrollBar = false; }
        visiblePasses.Clear();
        InvalidateVisual();
    }

    private double TrackWidth => Math.Max(1, ActualWidth - Inset - RightInset);
    private double Pixel(double id) => Inset + (id - left) * TrackWidth / width;
    private double IdAt(double x) => left + (x - Inset) * width / TrackWidth;

    private static double NiceStep(double target)
    {
        double power = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(1, target))));
        double relative = target / power;
        return power * (relative <= 1 ? 1 : relative <= 2 ? 2 : relative <= 5 ? 5 : 10);
    }

    private void DrawText(DrawingContext drawing, string content, double x, double y, double maxWidth, Brush brush)
    {
        var text = new FormattedText(content, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 11, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = Math.Max(1, maxWidth), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis
        };
        drawing.DrawText(text, new Point(x, y));
    }

    private Brush GetBrush(DependencyProperty property) => (Brush)GetValue(property);

    private static DependencyProperty RegisterBrush(string fieldName, Brush fallback) =>
        DependencyProperty.Register(fieldName[..^"Property".Length], typeof(Brush), typeof(EventRuler),
            new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender));

    private static StreamGeometry Polygon(params Point[] points)
    {
        var geometry = new StreamGeometry();
        using (var writer = geometry.Open())
        {
            writer.BeginFigure(points[0], true, true);
            writer.PolyLineTo(points.Skip(1).ToArray(), true, true);
        }
        geometry.Freeze();
        return geometry;
    }

    private static Brush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
