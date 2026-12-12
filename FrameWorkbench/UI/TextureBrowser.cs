using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;

namespace FrameWorkbench;

internal sealed class TextureBrowser
{
    private readonly GpuBaseDocument document;
    private readonly Action<PipelineItem> select;
    private readonly Action<PipelineItem, bool> openTab;
    private readonly ComboBox filter = new() { Margin = new Thickness(6, 3, 6, 4), MinWidth = 110 };
    private readonly ListBox cards = new() { BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TabControl groups = new() { BorderThickness = new Thickness(0) };
    private readonly TabItem output = new() { Header = "输出" };
    private readonly TabItem input = new() { Header = "输入" };
    private readonly TabItem analysis = new() { Header = "通道分析", Visibility = Visibility.Collapsed };
    internal Border ChannelHost { get; } = new();
    internal Action<ContextMenu, Func<PipelineItem?>>? ExtendTextureMenu { get; set; }
    private TabItem? previousTab;

    internal void ShowChannels(bool show)
    {
        if (show)
        {
            if (groups.SelectedItem != analysis) previousTab = groups.SelectedItem as TabItem;
            analysis.Visibility = Visibility.Visible;
            groups.SelectedItem = analysis;
            CancelPreview();
        }
        else
        {
            if (groups.SelectedItem == analysis) groups.SelectedItem = previousTab ?? output;
            analysis.Visibility = Visibility.Collapsed;
        }
    }
    private readonly DockPanel body = new();
    private readonly TextBlock empty = new() { Margin = new Thickness(9), TextWrapping = TextWrapping.Wrap };
    private readonly Dictionary<PreviewKey, ImageSource?> cache = new();
    private readonly Queue<PreviewKey> cacheOrder = new();
    private readonly HashSet<CardVisual> realized = [];
    private Entry[] entries = [];
    private PipelineItem[] resources = [];
    private PixGpuResourceSlot? selected;
    private bool dispatch;
    private uint eventId = uint.MaxValue;
    private int version;
    private long lastEventChange;
    private bool rebuilding;
    private bool choosing;
    private bool rebuildQueued;
    private bool entriesDirty = true;
    private bool previewAllowed;
    private bool previewQueued;
    private ScrollViewer? scroll;
    private BackgroundRequest? outstanding;

    private readonly record struct PreviewKey(uint Event, PixGpuResourceSlot Slot, ulong Resource, ulong View, int Format,
        int Modification, int? ModificationId);
    private sealed record Entry(TextureBrowser Owner, PipelineItem Item, PreviewKey Key);
    private sealed record Card(Image Image, TextBlock PreviewText);

    private sealed class CardVisual : ContentControl
    {
        public Entry? Entry { get; private set; }
        public Card? Card { get; private set; }

        public CardVisual()
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            Loaded += (_, _) => Bind();
            Unloaded += (_, _) => Unbind();
            DataContextChanged += (_, _) => { if (IsLoaded) Bind(); };
            PreviewMouseLeftButtonDown += (_, _) =>
            {
                if (Entry is { } entry && ReferenceEquals(entry.Owner.cards.SelectedItem, entry) && !entry.Owner.entriesDirty)
                    entry.Owner.select(entry.Item);
            };
        }

        protected override Size MeasureOverride(Size constraint)
        {
            Bind();
            return base.MeasureOverride(constraint);
        }

        private void Bind()
        {
            if (ReferenceEquals(Entry, DataContext) && Entry != null) return;
            Unbind();
            if (DataContext is not Entry entry) return;
            Entry = entry;
            (Content, Card) = entry.Owner.CreateCard(entry, this);
            entry.Owner.realized.Add(this);
            entry.Owner.QueuePreview();
        }

        private void Unbind()
        {
            Entry?.Owner.realized.Remove(this);
            Entry = null;
            Card = null;
            Content = null;
            ContextMenu = null;
        }
    }
    private sealed record StageChoice(string Name, PixPipelineStageType? Stage, bool Default = false)
    {
        public override string ToString() => Name;
    }

    public TextureBrowser(GpuBaseDocument document, Action<PipelineItem> select, Action<PipelineItem, bool> openTab, Action auto)
    {
        this.document = document;
        this.select = select;
        this.openTab = openTab;
        View = new DockPanel { LastChildFill = true };
        var reset = new Button { Content = "自动输出", Margin = new Thickness(6, 5, 6, 3), Padding = new Thickness(7, 3, 7, 3), HorizontalAlignment = HorizontalAlignment.Left };
        reset.Click += (_, _) => { groups.SelectedItem = output; auto(); };
        DockPanel.SetDock(reset, Dock.Top);
        View.Children.Add(reset);
        View.Children.Add(groups);
        groups.Items.Add(output);
        groups.Items.Add(input);
        analysis.Content = ChannelHost;
        groups.Items.Add(analysis);
        groups.SelectedItem = output;
        groups.SelectionChanged += (_, args) =>
        {
            if (ReferenceEquals(args.Source, groups))
                QueueRebuild();
        };
        filter.SelectionChanged += (_, _) => { if (!rebuilding) QueueRebuild(); };
        AutomationProperties.SetName(filter, "着色器阶段");
        AutomationProperties.SetName(cards, "当前事件的纹理和缓冲区");
        FrameFlowPanel.ConfigureList(cards);
        cards.ItemTemplate = new DataTemplate { VisualTree = new FrameworkElementFactory(typeof(CardVisual)) };
        var itemStyle = new Style(typeof(ListBoxItem));
        itemStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        cards.ItemContainerStyle = itemStyle;
        VirtualizingPanel.SetIsVirtualizing(cards, true);
        VirtualizingPanel.SetVirtualizationMode(cards, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(cards, ScrollUnit.Pixel);
        VirtualizingPanel.SetCacheLengthUnit(cards, VirtualizationCacheLengthUnit.Page);
        VirtualizingPanel.SetCacheLength(cards, new VirtualizationCacheLength(0.25));
        cards.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => QueuePreview()));
        cards.Unloaded += (_, _) => scroll = null;
        DockPanel.SetDock(filter, Dock.Top);
        DockPanel.SetDock(empty, Dock.Top);
        body.Children.Add(filter);
        body.Children.Add(empty);
        body.Children.Add(cards);
        cards.SelectionChanged += (_, _) =>
        {
            if (!entriesDirty && !rebuilding && !choosing && cards.SelectedItem is Entry entry)
                select(entry.Item);
        };
        View.IsVisibleChanged += (_, _) =>
        {
            if (!View.IsVisible) CancelPreview();
            else
            {
                if (entriesDirty) QueueRebuild();
                QueuePreview();
            }
        };
        output.Content = body;
    }

    public DockPanel View { get; }
    public static bool IsImage(PipelineItem item) => item.ReferencePoint.EngineDesc.Type == PixGpuResourceType.PIX_GPU_RESOURCE_IMAGE;
    public static bool IsInput(PipelineItem item) => (IsImage(item) || item.ReferencePoint.EngineDesc.Type == PixGpuResourceType.PIX_GPU_RESOURCE_BUFFER) &&
        item.ReferencePoint.EngineSlot.Binding is PixBufferBinding.PIX_BINDING_SRV or PixBufferBinding.PIX_BINDING_SRV_FROM_DESCRIPTOR_HEAP;

    public static string Name(PipelineItem item) => !string.IsNullOrWhiteSpace(item.ReferencePoint.ApiName)
        ? item.ReferencePoint.ApiName.TrimEnd('\0') : $"资源 #{item.ReferencePoint.EngineDesc.Id}";

    public static string StageName(PixPipelineStageType stage) => stage.ToString().Replace("PIX_PIPELINE_STAGE_", "");

    public static string Format(PipelineItem item) => TextureFormat.FromFormatX(item.ReferencePoint.EngineDesc.FormatX).ToString();

    public static string SlotName(PixGpuResourceSlot slot) => slot.Binding switch
    {
        PixBufferBinding.PIX_BINDING_RTV => $"RTV{slot.Index}",
        PixBufferBinding.PIX_BINDING_BACKBUFFER => "Backbuffer",
        PixBufferBinding.PIX_BINDING_DEPTH => "Depth",
        PixBufferBinding.PIX_BINDING_SRV or PixBufferBinding.PIX_BINDING_SRV_FROM_DESCRIPTOR_HEAP =>
            $"{StageName(slot.Stage.Type)} t{slot.Index}, space{slot.Space}",
        PixBufferBinding.PIX_BINDING_UAV or PixBufferBinding.PIX_BINDING_UAV_FROM_DESCRIPTOR_HEAP =>
            $"{StageName(slot.Stage.Type)} u{slot.Index}, space{slot.Space} · 读写",
        _ => GpuResourceManager.GetGpuPipelineSlotName(slot)
    };

    public void SetEvent(uint next, PipelineItem[] items, bool isDispatch)
    {
        if (next == eventId && ReferenceEquals(items, resources) && isDispatch == dispatch)
            return;
        eventId = next;
        lastEventChange = Stopwatch.GetTimestamp();
        resources = items;
        dispatch = isDispatch;
        CancelPreview();
        QueueRebuild();
    }

    public void MarkSlot(PixGpuResourceSlot? slot)
    {
        selected = slot;
        if (entriesDirty) return;
        if (cards.SelectedItem is Entry existing && slot.HasValue && Helpers.AreSameGpuResourceSlot(existing.Key.Slot, slot))
            return;
        choosing = true;
        try
        {
            cards.SelectedItem = slot.HasValue ? entries.FirstOrDefault(entry => Helpers.AreSameGpuResourceSlot(entry.Key.Slot, slot)) : null;
        }
        finally { choosing = false; }
    }

    private void QueueRebuild()
    {
        entriesDirty = true;
        if (rebuilding || rebuildQueued || !View.IsVisible) return;
        cards.IsEnabled = false;
        rebuildQueued = true;
        _ = View.Dispatcher.InvokeAsync(() =>
        {
            rebuildQueued = false;
            if (View.IsVisible && !document.IsClosed) Rebuild();
        }, DispatcherPriority.Background);
    }

    private void Rebuild()
    {
        if (groups.SelectedItem == analysis) { CancelPreview(); return; }
        var showInputs = groups.SelectedItem == input;
        rebuilding = true;
        try
        {
            var tab = showInputs ? input : output;
            if (tab.Content != body)
            {
                (showInputs ? output : input).Content = null;
                tab.Content = body;
            }
            filter.Visibility = showInputs ? Visibility.Visible : Visibility.Collapsed;
            var choice = filter.SelectedItem as StageChoice;
            var stage = dispatch ? PixPipelineStageType.PIX_PIPELINE_STAGE_CS : PixPipelineStageType.PIX_PIPELINE_STAGE_PS;
            var stages = resources.Where(IsInput).Select(item => item.ReferencePoint.EngineSlot.Stage.Type).Distinct().Order();
            StageChoice[] options = [new($"常用阶段 · {StageName(stage)}", stage, true), new("全部绑定", null),
                .. stages.Select(type => new StageChoice(StageName(type), type))];
            filter.ItemsSource = options;
            filter.SelectedItem = options.FirstOrDefault(option => option == choice) ?? options[0];
            var selectedStage = ((StageChoice)filter.SelectedItem).Stage;

            var items = showInputs
                ? resources.Where(item => IsInput(item) && (!selectedStage.HasValue || item.ReferencePoint.EngineSlot.Stage.Type == selectedStage))
                : resources.Where(item => OutputWorkbench.OutputRank(item) != int.MaxValue);
            var modification = document.ModManager.ActiveMod;
            entries = items.OrderBy(item => showInputs ? (int)item.ReferencePoint.EngineSlot.Stage.Type : OutputWorkbench.OutputRank(item))
                .ThenBy(item => item.ReferencePoint.EngineSlot.Space).ThenBy(item => item.ReferencePoint.EngineSlot.Index)
                .Select(item =>
                {
                    var info = item.ReferencePoint;
                    var desc = info.EngineDesc;
                    return new Entry(this, item, new PreviewKey(eventId, info.EngineSlot, desc.Id, desc.ApiRef, desc.FormatX,
                        modification?.ApplicationNumber ?? 0, modification?.Id));
                }).ToArray();
            cards.ItemsSource = entries;
            entriesDirty = false;
            empty.Text = eventId == uint.MaxValue ? "请选择事件" : showInputs ? "此阶段没有已绑定的输入纹理或缓冲区" : "此事件没有已绑定的输出";
            empty.Visibility = entries.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            MarkSlot(selected);
        }
        finally { rebuilding = false; cards.IsEnabled = true; }
        QueuePreview();
    }

    private (FrameworkElement Content, Card Card) CreateCard(Entry entry, CardVisual container)
    {
        var item = entry.Item;
        var info = item.ReferencePoint;
        var desc = info.EngineDesc;
        var image = new Image { Stretch = Stretch.Uniform };
        bool texture = IsImage(item);
        var caption = new TextBlock { Text = texture ? "等待预览" : "Buffer", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var layout = new StackPanel { Margin = new Thickness(3, 3, 3, 4) };
        var preview = new Grid { Height = texture ? 76 : 26, ClipToBounds = true };
        preview.SetResourceReference(Panel.BackgroundProperty, SystemColors.ControlLightBrushKey);
        preview.Children.Add(image);
        preview.Children.Add(caption);
        layout.Children.Add(preview);
        layout.Children.Add(new TextBlock { Text = SlotName(info.EngineSlot), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 3, 0, 0) });
        layout.Children.Add(new TextBlock { Text = Name(item), TextTrimming = TextTrimming.CharacterEllipsis });
        var width = desc.Image.ViewWidth > 0 ? desc.Image.ViewWidth : desc.Image.Width;
        var height = desc.Image.ViewHeight > 0 ? desc.Image.ViewHeight : desc.Image.Height;
        var metadata = texture ? $"{width} × {height} · {Format(item)}" : $"{desc.SizeBytes:N0} B · {Format(item)}";
        layout.Children.Add(new TextBlock { Text = metadata, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.75 });
        var card = new Card(image, caption);
        container.ToolTip = $"{Name(item)} · {metadata}";
        AutomationProperties.SetName(container, $"{SlotName(info.EngineSlot)} {Name(item)}");
        var menu = new ContextMenu();
        foreach (bool fixedEvent in new[] { false, true })
        {
            var command = new MenuItem { Header = fixedEvent ? "固定此刻" : "追踪资源", IsEnabled = item.Resource != null };
            command.Click += (_, _) =>
            {
                if (!entriesDirty && ReferenceEquals(container.Entry, entry))
                {
                    CancelPreview();
                    openTab(item, fixedEvent);
                }
            };
            menu.Items.Add(command);
        }
        if (texture && item.Resource != null)
            ExtendTextureMenu?.Invoke(menu, () => !entriesDirty && ReferenceEquals(container.Entry, entry) && IsCurrent(entry) ? item : null);
        container.ContextMenu = menu;
        if (cache.TryGetValue(entry.Key, out var cached))
            Paint(card, cached);
        return (layout, card);
    }

    public void CancelPreview()
    {
        version++;
        previewAllowed = false;
        outstanding?.Cancel();
    }

    public void SetPreviewAllowed(bool allowed)
    {
        if (!allowed && previewAllowed) CancelPreview();
        previewAllowed = allowed;
        if (allowed) QueuePreview();
    }

    private void QueuePreview()
    {
        if (previewQueued || !previewAllowed || entriesDirty || outstanding != null || !View.IsVisible ||
            Stopwatch.GetElapsedTime(lastEventChange).TotalMilliseconds < 250) return;
        previewQueued = true;
        _ = View.Dispatcher.InvokeAsync(() =>
        {
            previewQueued = false;
            LoadVisiblePreview();
        }, DispatcherPriority.Background);
    }

    private async void LoadVisiblePreview()
    {
        if (!previewAllowed || entriesDirty || outstanding != null || !View.IsVisible ||
            !document.IsAnalysisRunning || document.IsClosed || eventId == uint.MaxValue)
            return;
        var viewport = scroll ??= FindScrollViewer(cards);
        if (viewport == null)
            return;
        var visible = new Rect(0, 0, viewport.ActualWidth, viewport.ActualHeight);
        CardVisual? candidate = null;
        foreach (var item in realized)
        {
            if (item.Entry is not { } entry || !IsCurrent(entry) || !IsImage(entry.Item) ||
                cache.ContainsKey(entry.Key) || !item.IsVisible || item.ActualHeight <= 0 ||
                !viewport.IsAncestorOf(item))
                continue;
            var bounds = item.TransformToAncestor(viewport).TransformBounds(new Rect(item.RenderSize));
            if (visible.IntersectsWith(bounds))
            {
                candidate = item;
                break;
            }
        }
        if (candidate?.Entry is not { } pending)
            return;
        int requestVersion = version;
        ImageSource? preview = null;
        try
        {
            var request = TextureReplay.Create(pending.Item, pending.Key.Event);
            outstanding = request;
            document.RequestProcessor.Enqueue(request);
            await request.Task;
            if (requestVersion != version || !IsCurrent(pending) || !document.IsAnalysisRunning || !View.IsVisible)
                return;
            if (request.Result.Succeeded)
                preview = TextureReplay.GetImage(request);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or TargetInvocationException or MissingMemberException or System.Runtime.InteropServices.ExternalException)
        {
            System.Diagnostics.Trace.TraceWarning("PIX texture preview: {0}", error.Message);
        }
        finally { outstanding = null; QueuePreview(); }
        if (requestVersion != version || !IsCurrent(pending))
            return;
        cache[pending.Key] = preview;
        cacheOrder.Enqueue(pending.Key);
        if (cacheOrder.Count > 128)
            cache.Remove(cacheOrder.Dequeue());
        foreach (var item in realized)
            if (item.Entry?.Key == pending.Key && item.Card is { } card) Paint(card, preview);
    }

    private bool IsCurrent(Entry entry)
    {
        if (document.IsClosed || entry.Key.Event != eventId) return false;
        var modification = document.ModManager.ActiveMod;
        return entry.Key.Modification == (modification?.ApplicationNumber ?? 0) && entry.Key.ModificationId == modification?.Id;
    }

    private static void Paint(Card card, ImageSource? preview)
    {
        card.Image.Source = preview;
        card.PreviewText.Visibility = preview == null ? Visibility.Visible : Visibility.Collapsed;
        if (preview == null) card.PreviewText.Text = "预览不可用";
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        if (parent is ScrollViewer scroll) return scroll;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(parent, i)) is { } result) return result;
        return null;
    }

    internal static class TextureReplay
    {
        private static readonly Type RequestType = typeof(PipelineView).Assembly.GetType("Microsoft.PIX.Requests.TextureRequest", throwOnError: true)!;
        private static readonly PropertyInfo TextureProperty = RequestType.GetProperty("TextureObject")!;

        public static BackgroundRequest Create(PipelineItem item, uint eventId)
        {
            var info = item.ReferencePoint;
            var op = new PixOpViewTexture
            {
                Binding = info.EngineSlot.Binding, GpuResourceId = info.EngineDesc.Id, ApiObjectId = info.EngineDesc.ApiRef,
                GpuId = eventId, Visualization = (ushort)PixVisualization.PIX_VISUALIZATION_IMAGE
            };
            return (BackgroundRequest)Activator.CreateInstance(RequestType, op, info.EngineDesc, info.EngineSlot, null)!;
        }

        internal static TextureObject3? GetTexture(BackgroundRequest request) => TextureProperty.GetValue(request) as TextureObject3;

        public static ImageSource? GetImage(BackgroundRequest request) => GetTexture(request) is { } texture
            ? Render(texture, 168, 76, enlarge: true) : null;

        internal static ImageSource? Render(TextureObject3 texture, int maxWidth, int maxHeight, bool enlarge = false) =>
            RenderCore(texture, maxWidth, maxHeight, enlarge, "rgba", "unit", DisplayCurve.sRGB, out _);

        internal static BitmapSource? RenderEvidence(TextureObject3 texture, int maxWidth, int maxHeight,
            string channel, string range, out string mapping, bool legacySrgb = false)
        {
            if (channel is "rg" or "ba")
            {
                var left = RenderEvidence(texture, Math.Max(1, maxWidth / 2), maxHeight, channel[..1], range, out string leftMapping, legacySrgb);
                var right = RenderEvidence(texture, Math.Max(1, maxWidth / 2), maxHeight, channel[1..], range, out string rightMapping, legacySrgb);
                mapping = $"{channel[..1].ToUpperInvariant()} · {leftMapping} / {channel[1..].ToUpperInvariant()} · {rightMapping}";
                if (left == null || right == null) return null;
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                {
                    dc.DrawImage(left, new Rect(0, 0, left.PixelWidth, left.PixelHeight));
                    dc.DrawImage(right, new Rect(left.PixelWidth, 0, right.PixelWidth, right.PixelHeight));
                }
                var pair = new RenderTargetBitmap(left.PixelWidth + right.PixelWidth, Math.Max(left.PixelHeight, right.PixelHeight),
                    96, 96, PixelFormats.Pbgra32);
                pair.Render(visual);
                pair.Freeze();
                return pair;
            }
            var curve = legacySrgb ? DisplayCurve.sRGB : DisplayCurve.Linear;
            if (RenderCore(texture, maxWidth, maxHeight, false, channel, range, curve, out mapping) is not BitmapSource bitmap) return null;
            if (channel != "rgba")
                return GrayChannel(bitmap, channel == "a" ? "r" : channel);
            var image = new WriteableBitmap(bitmap);
            image.Freeze();
            return image;
        }

        internal static BitmapSource GrayChannel(BitmapSource bitmap, string channel)
        {
            int component = channel switch { "b" => 0, "g" => 1, "r" or "depth" => 2, "a" => 3,
                _ => throw new ArgumentException("未知的纹理显示通道。") };
            var source = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            int stride = checked(source.PixelWidth * 4);
            var pixels = new byte[checked(stride * source.PixelHeight)];
            source.CopyPixels(pixels, stride, 0);
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = pixels[i + 1] = pixels[i + 2] = pixels[i + component];
                pixels[i + 3] = byte.MaxValue;
            }
            var gray = BitmapSource.Create(source.PixelWidth, source.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            gray.Freeze();
            return gray;
        }

        private static ImageSource? RenderCore(TextureObject3 texture, int maxWidth, int maxHeight, bool enlarge,
            string channel, string range, DisplayCurve curve, out string mapping)
        {
            mapping = $"0–1 · {curve}";
            if (texture.Descriptor.IsEmpty)
                return null;
            var slice = texture.SelectedSliceDesc;
            if (slice.width <= 0 || slice.height <= 0)
                return null;
            var scale = Math.Min((double)maxWidth / slice.width, (double)maxHeight / slice.height);
            if (!enlarge) scale = Math.Min(1, scale);
            var width = Math.Max(1, Math.Round(slice.width * scale));
            var height = Math.Max(1, Math.Round(slice.height * scale));
            var histogram = new HistogramParameterList();
            System.Windows.Media.Media3D.Point4D black = new(0, 0, 0, 0), white = new(1, 1, 1, 1);
            if (range == "auto" && texture.SelectedSliceHistogram is { } observed)
            {
                var channels = new[] { (observed.HorizontalMin.X, observed.HorizontalMax.X),
                    (observed.HorizontalMin.Y, observed.HorizontalMax.Y), (observed.HorizontalMin.Z, observed.HorizontalMax.Z) };
                double low = channels.Where(c => double.IsFinite(c.Item1) && c.Item1 >= -1e12 && c.Item1 < c.Item2)
                    .Select(c => c.Item1).DefaultIfEmpty(0).Min();
                double high = channels.Where(c => double.IsFinite(c.Item2) && c.Item2 <= 1e12 && c.Item1 < c.Item2)
                    .Select(c => c.Item2).DefaultIfEmpty(1).Max();
                if (low < 0 || high > 1)
                {
                    low = Math.Min(0, low);
                    high = Math.Max(1, high);
                    black = new(low, low, low, 0);
                    white = new(high, high, high, 1);
                    mapping = FormattableString.Invariant($"{low:R}–{high:R} · {curve}");
                }
            }
            histogram.Initialize(texture.SelectedSliceFormat, black, white);
            if (channel != "rgba")
            {
                int component = channel switch { "r" or "depth" => 0, "g" => 1, "b" => 2, "a" => 3,
                    _ => throw new ArgumentException("未知的纹理显示通道。") };
                if (histogram[component] is not { Valid: true, SwizzleFromIndex: >= 0 })
                    throw new ArgumentException($"当前绑定格式没有可显示的 {channel} 通道。");
                if (component == 3)
                    for (int i = 0; i < 4; i++)
                        histogram[i]?.SetCurrentValue(TextureChannelInfo.EnabledProperty, i == 3);
            }
            var display = new RenderParameters
            {
                Canvas = new Size(width, height), Render = new Rect(0, 0, width, height), SourceRect = new Rect(),
                DisplayCurve = curve, DisplayPurpose = DisplayPurpose.Surface, ApplyHistogram = true
            };
            return texture.Render(display, histogram, false, false, [0, 0, 0, 1], false, false).D3DImageSource;
        }
    }
}
