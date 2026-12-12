using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    internal readonly record struct Location(EngineContext Context, int Index, uint? GlobalId);
    internal sealed record Pass(string Key, uint First, uint Last, string Label, Location Target, Pass[] Children);
    internal enum UsageKind { Read, Write, ReadWrite, Barrier, Clear }
    internal readonly record struct Usage(uint Id, UsageKind Kind, Location Target, string Name, string Slot = "");
    private readonly record struct Resource(ulong Id, string Name);
    private sealed record ResourceUsage(Usage[] Marks, string? Failure = null);
    private sealed record Row(FrameEvents.Node Node, int Depth, string Id, string Label, string Twist, bool IsTemporary)
    {
        public Thickness Indent => new(Depth * 12, 0, 0, 0);
        public Visibility TwistVisibility => string.IsNullOrEmpty(Twist) ? Visibility.Hidden : Visibility.Visible;
        public FontWeight Weight => Node.IsGroup ? FontWeights.SemiBold : FontWeights.Normal;
        public string Tooltip => IsTemporary ? "从时间线临时显示，原筛选条件仍然有效" : Label;
    }

    private readonly GpuBaseDocument document;
    private readonly Dictionary<uint, FrameEvents> trees = new();
    private readonly Dictionary<(uint Queue, string Node), bool> expanded = new();
    private readonly Dictionary<ulong, ResourceUsage> history = new();
    private readonly ComboBox queues = new() { MinWidth = 86, Margin = new Thickness(2) };
    private readonly ComboBox mode = new() { ItemsSource = new[] { "主要动作", "原始事件（全部 API）" }, SelectedIndex = 0, Margin = new Thickness(2) };
    private readonly TextBox search = new() { Margin = new Thickness(2), MinWidth = 55, ToolTip = "按事件名称或 Global ID 搜索" };
    private readonly TextBox jump = new() { Margin = new Thickness(2), Width = 56, ToolTip = "输入 Global ID 并回车" };
    private readonly ListView events = new() { BorderThickness = new Thickness(0), SelectionMode = SelectionMode.Single };
    private readonly TextBlock hint = new() { Text = "正在读取事件…", Margin = new Thickness(6, 2, 6, 3), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock trackName = new() { Margin = new Thickness(9, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ToggleButton lockTrack = new() { Content = "锁定资源", Margin = new Thickness(4, 1, 6, 1), Padding = new Thickness(5, 1, 5, 1), IsEnabled = false };
    private readonly DispatcherTimer searchDelay;
    private readonly EventRuler ruler;
    private GpuCaptureSelection? selection;
    private FrameEvents? current;
    private Location? location;
    private Location? reveal;
    private Resource? canvas;
    private Resource? locked;
    private Resource? target;
    private GpuResourceHistoryRequest? historyRequest;
    private EngineContext[] contexts = [];
    private readonly Dictionary<int, Row> rowsByIndex = new();
    private bool navigationQueued;
    private bool rowsDirty = true;
    private bool passesDirty = true;
    private bool scrollToSelection;
    private (uint First, uint Last)? rulerBounds;
    private string trackStatus = "";
    private bool analysis;
    private int modification = int.MinValue;
    private int? modificationId;
    private long lastSelectionChange;
    private bool inferring;
    private bool rebuilding;
    private bool switchingQueue;
    private bool closed;

    public EventNavigation(GpuBaseDocument document)
    {
        this.document = document;
        ruler = new EventRuler(GoTo);
        ruler.PassSelected += pass => GoTo(pass.Target);
        var eventPanel = new DockPanel();
        var header = new DockPanel();
        var toolbar = new WrapPanel { Margin = new Thickness(2) };
        toolbar.Children.Add(queues);
        toolbar.Children.Add(mode);
        toolbar.Children.Add(OutputWorkbench.MakeButton("↑", "上一条事件", () => Step(-1)));
        toolbar.Children.Add(OutputWorkbench.MakeButton("↓", "下一条事件", () => Step(1)));
        toolbar.Children.Add(new TextBlock { Text = "跳转 ID", Margin = new Thickness(5, 0, 1, 0), VerticalAlignment = VerticalAlignment.Center });
        toolbar.Children.Add(jump);
        var searchBar = new DockPanel { Margin = new Thickness(2, 0, 2, 0) };
        var searchLabel = new TextBlock { Text = "搜索", Margin = new Thickness(4, 0, 3, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(searchLabel, Dock.Left);
        searchBar.Children.Add(searchLabel);
        searchBar.Children.Add(search);
        DockPanel.SetDock(toolbar, Dock.Top);
        header.Children.Add(toolbar);
        header.Children.Add(searchBar);
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(hint, Dock.Bottom);
        eventPanel.Children.Add(header);
        eventPanel.Children.Add(hint);
        eventPanel.Children.Add(events);
        EventView = eventPanel;
        EventView.IsVisibleChanged += (_, _) => { if (EventView.IsVisible) QueueNavigationRefresh(); };
        AutomationProperties.SetName(queues, "事件队列");
        AutomationProperties.SetName(mode, "事件显示范围");
        AutomationProperties.SetName(search, "搜索事件名称或 Global ID");
        AutomationProperties.SetName(jump, "跳转到 Global ID");
        AutomationProperties.SetName(events, "Global ID 事件浏览器");
        VirtualizingPanel.SetIsVirtualizing(events, true);
        VirtualizingPanel.SetVirtualizationMode(events, VirtualizationMode.Recycling);
        ScrollViewer.SetHorizontalScrollBarVisibility(events, ScrollBarVisibility.Disabled);
        var columns = new GridView();
        columns.Columns.Add(new GridViewColumn { Header = "Global ID", Width = 91, DisplayMemberBinding = new Binding(nameof(Row.Id)) });
        var names = new GridViewColumn { Header = "名称", Width = 200, CellTemplate = BuildNameTemplate() };
        columns.Columns.Add(names);
        events.View = columns;
        AttachStudyMenu();
        events.SizeChanged += (_, _) => names.Width = Math.Max(95, events.ActualWidth - 116);
        events.SelectionChanged += (_, _) =>
        {
            if (rebuilding || events.SelectedItem is not Row row || current == null) return;
            if (row.Node.Index is int index) GoTo(new(current.Data.EngineContext, index, row.Node.First));
            else if (FirstLocation(current.Data.EngineContext, row.Node) is { } first) GoTo(first);
        };
        events.PreviewKeyDown += (_, args) =>
        {
            if (events.SelectedItem is not Row row || !row.Node.IsGroup || args.Key is not (Key.Left or Key.Right)) return;
            Expand(row.Node, args.Key == Key.Right);
            args.Handled = true;
        };
        queues.SelectionChanged += (_, _) =>
        {
            if (rebuilding || queues.SelectedItem is not EngineContext context || selection == null || Equals(selection.EngineContext, context))
                return;
            switchingQueue = true;
            try
            {
                selection.SetEngineContext(context);
                SetSelection(selection);
            }
            finally { switchingQueue = false; }
        };
        mode.SelectionChanged += (_, _) => { reveal = null; RefreshRows(); };
        searchDelay = new DispatcherTimer(DispatcherPriority.Background, eventPanel.Dispatcher) { Interval = TimeSpan.FromMilliseconds(145) };
        searchDelay.Tick += (_, _) => { searchDelay.Stop(); RefreshRows(); };
        search.TextChanged += (_, _) => { reveal = null; searchDelay.Stop(); searchDelay.Start(); };
        jump.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            if (uint.TryParse(jump.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && Resolve(id) is { } match)
                GoTo(match);
            else hint.Text = "找不到该 Global ID";
            args.Handled = true;
        };

        var timeline = new DockPanel { LastChildFill = false, ClipToBounds = true };
        timeline.SetBinding(Panel.BackgroundProperty, EventRuler.ThemeBrush(PIXTheme.PanelBackgroundBrushProperty, SystemColors.WindowBrush));
        var surface = new Grid { Height = EventRuler.PlotHeight };
        surface.Children.Add(ruler);
        var tools = new DockPanel
        {
            Height = EventRuler.HeadingHeight,
            Margin = new Thickness(0, EventRuler.HeadingTop, 0, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        var fit = OutputWorkbench.MakeButton("全帧", "显示完整 Global ID 范围", ruler.Fit);
        var back = OutputWorkbench.MakeButton("‹ 上层", "返回上层 Pass", ruler.Back);
        back.Visibility = Visibility.Collapsed;
        var legend = EventRuler.CreateLegend(surface);
        ruler.ScopeChanged += () =>
        {
            back.Visibility = ruler.Scope == null ? Visibility.Collapsed : Visibility.Visible;
            back.ToolTip = ruler.Scope is { } group ? $"返回上层 · {group.Label}" : "返回上层 Pass";
        };
        trackName.SetBinding(TextBlock.ForegroundProperty, EventRuler.ThemeBrush(PIXTheme.ControlForegroundBrushProperty, SystemColors.WindowTextBrush));
        DockPanel.SetDock(lockTrack, Dock.Right);
        DockPanel.SetDock(fit, Dock.Right);
        DockPanel.SetDock(back, Dock.Right);
        DockPanel.SetDock(legend, Dock.Right);
        tools.Children.Add(lockTrack);
        tools.Children.Add(fit);
        tools.Children.Add(back);
        tools.Children.Add(legend);
        tools.Children.Add(trackName);
        surface.Children.Add(tools);
        DockPanel.SetDock(surface, Dock.Top);
        DockPanel.SetDock(ruler.ScrollBar, Dock.Top);
        timeline.Children.Add(surface);
        timeline.Children.Add(ruler.ScrollBar);
        TimelineView = timeline;
        TimelineView.IsVisibleChanged += (_, _) => { if (TimelineView.IsVisible) QueueNavigationRefresh(); };
        AutomationProperties.SetName(ruler, "Global ID、Pass 和资源使用轨道");
        lockTrack.Click += (_, _) =>
        {
            locked = lockTrack.IsChecked == true ? canvas : null;
            lockTrack.IsChecked = locked.HasValue;
            ApplyResource();
        };
        UpdateTrackTitle();
    }

    public DockPanel EventView { get; }
    public DockPanel TimelineView { get; }

    public void SetSelection(GpuCaptureSelection? next)
    {
        if (closed || next == null) return;
        selection = next;
        if (contexts.Length == 0) RefreshContexts(next);
        var active = next.EngineContext;
        if (active == null || GetData(active) is not { } data) return;
        bool changed = current == null || !current.Matches(data);
        var index = next.CurrentEventIndex;
        var point = new Location(active, index, FrameEvents.TryBounds(data, index, out var range) ? range.First : null);
        if (!changed && location == point) return;
        if (location != point) lastSelectionChange = Stopwatch.GetTimestamp();
        location = point;
        if (reveal is { } prior && (prior.Context.Id != point.Context.Id || prior.Index != point.Index))
        {
            reveal = null;
            rowsDirty = true;
        }
        ruler.SetCursor(point.GlobalId, panIntoView: !switchingQueue);
        if (!changed && !rowsDirty && EventView.IsVisible) SelectVisibleRow(point.Index);
        scrollToSelection = true;
        QueueNavigationRefresh();
    }

    private void RefreshContexts(GpuCaptureSelection next)
    {
        var visible = document.EngineContexts.Where(context => context.IsGpuContext() && GetData(context) != null).ToArray();
        if (!visible.Any() && next.EngineContext is { } fallback && GetData(fallback) != null)
            visible = [fallback];
        if (!contexts.SequenceEqual(visible))
        {
            contexts = visible;
            rebuilding = true;
            try { queues.ItemsSource = contexts; }
            finally { rebuilding = false; }
        }
        var ranges = contexts.Select(GetData).OfType<EventData>()
            .Where(data => data.GpuIdMap.GpuIdToEventIndex.Count > 0).ToArray();
        if (ranges.Length > 0)
        {
            var bounds = (ranges.Min(data => data.GpuIdMap.FirstGpuId), ranges.Max(data => data.GpuIdMap.MaxGpuId));
            if (rulerBounds != bounds) ruler.SetBounds(bounds.Item1, bounds.Item2);
            rulerBounds = bounds;
        }
    }

    private void QueueNavigationRefresh()
    {
        if (closed || navigationQueued || !EventView.IsVisible && !TimelineView.IsVisible) return;
        navigationQueued = true;
        _ = EventView.Dispatcher.InvokeAsync(() =>
        {
            navigationQueued = false;
            if (closed || location is not { } point || GetData(point.Context) is not { } data ||
                !EventView.IsVisible && !TimelineView.IsVisible) return;
            if (current == null || !current.Matches(data))
            {
                current = TreeFor(point.Context);
                rowsDirty = passesDirty = true;
                rebuilding = true;
                try { queues.SelectedItem = point.Context; }
                finally { rebuilding = false; }
            }
            if (TimelineView.IsVisible && passesDirty)
            {
                passesDirty = false;
                SetPassTrack();
            }
            if (!EventView.IsVisible) return;
            if (scrollToSelection && (rowsDirty || !rowsByIndex.ContainsKey(point.Index)))
                rowsDirty |= RevealAncestors(point.Index);
            if (rowsDirty) RefreshRows();
            if (scrollToSelection && SelectVisibleRow(point.Index) is { } row) events.ScrollIntoView(row);
            scrollToSelection = false;
        }, DispatcherPriority.Background);
    }

    public void SetResource(PipelineItem? item, PassFact? study = null)
    {
        Resource? resource = study != null ? new(study.Resource, $"{study.ResourceName} · {study.Binding.Slot} · GID {study.Global}") :
            item?.Resource is { } native ? new(native.EngineId, TextureBrowser.Name(item)) : null;
        if (resource == canvas) return;
        canvas = resource;
        lockTrack.IsEnabled = locked.HasValue || canvas.HasValue;
        ApplyResource();
    }

    public void Tick(GpuCaptureSelection? next, bool engineAvailable)
    {
        if (closed || document.IsClosed) return;
        if (next != null) RefreshContexts(next);
        SetSelection(next);
        var activeMod = document.ModManager.ActiveMod;
        var currentModification = activeMod?.ApplicationNumber ?? 0;
        int? currentModificationId = currentModification == 0 ? null : activeMod?.Id;
        bool modChanged = modification != currentModification || modificationId != currentModificationId;
        if (analysis != document.IsAnalysisRunning || modChanged)
        {
            if (modification != int.MinValue && modChanged)
            {
                // Attachments and usage are both scoped to the active capture modification.
                InvalidateFrameFlow();
                trees.Clear();
                current = null;
                rowsDirty = passesDirty = true;
            }
            analysis = document.IsAnalysisRunning;
            modification = currentModification;
            modificationId = currentModificationId;
            ClearStudyReplay(modChanged);
            flow?.ReplayChanged();
            history.Clear();
            historyRequest?.Cancel();
            historyRequest = null;
            if (current == null) SetSelection(next);
            PublishTrack();
        }
        if (FlowDocumentActive && (engineAvailable || flow?.View.IsVisible == true)) RestorePublishedFlow();
        if (!analysis || !engineAvailable || Stopwatch.GetElapsedTime(lastSelectionChange).TotalMilliseconds < 250) return;
        if (TimelineView.IsVisible && target is { } resource && historyRequest == null && !history.ContainsKey(resource.Id))
        {
            LoadHistory(resource);
            return;
        }
        if ((EventView.IsVisible || TimelineView.IsVisible) && !inferring && historyRequest == null &&
            current is { } model && model.NextUnconfirmedCandidate() is uint candidate)
            Infer(model, candidate);
    }

    public void ConfirmSelected(ActiveResourceListRequest request)
    {
        if (current == null || !ReferenceEquals(request.Document, document) || !request.Result.Succeeded || request.PipelineResources == null)
            return;
        if (selection?.EngineContext?.Id != current.Data.EngineContext.Id) return;
        uint id = (uint)request.GpuId;
        if (current.Confirmed(id) || !current.IsCandidate(id)) return;
        Confirm(current, id, FrameEvents.GetAttachments(request.PipelineResources.Items));
    }

    private async void Infer(FrameEvents model, uint id)
    {
        inferring = true;
        try
        {
            int bank = modification;
            var bindings = await GpuResourceManager.GetInstance(document).GetPipelineResourcesAsync(id);
            if (closed || !document.IsAnalysisRunning || modification != bank || model.Confirmed(id)) return;
            if (trees.GetValueOrDefault(model.Data.EngineContext.Id) != model) return;
            var attachments = bindings != null && bindings.Hr.Succeeded ? FrameEvents.GetAttachments(bindings.Items) : default;
            Confirm(model, id, attachments);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("PIX Pass attachments: {0}", error.Message);
            if (!closed) Confirm(model, id, default);
        }
        finally { inferring = false; }
    }

    private void Confirm(FrameEvents model, uint id, FrameEvents.Attachments attachments)
    {
        model.Confirm(id, attachments);
        if (!ReferenceEquals(model, current) || attachments.Label == null) return;
        rowsDirty = passesDirty = scrollToSelection = true;
        QueueNavigationRefresh();
    }

    private void LoadHistory(Resource resource)
    {
        var request = new GpuResourceHistoryRequest(document, resource.Id, false, completed =>
        {
            if (closed || document.IsClosed || !ReferenceEquals(historyRequest, completed) || target?.Id != resource.Id) return;
            historyRequest = null;
            if (!analysis) return;
            history[resource.Id] = completed.Result.Succeeded && completed.History != null
                ? new ResourceUsage(MergeUsage(completed.History.Select(ParseUsage).OfType<Usage>()))
                : new ResourceUsage([], "资源历史不可用");
            if (history.Count > 32) history.Remove(history.Keys.First(id => id != resource.Id));
            PublishTrack();
        });
        historyRequest = request;
        document.RequestProcessor.Enqueue(request);
    }

    private Usage? ParseUsage(PixGpuResourceReadWriteRecord record)
    {
        var context = document.GetEngineContextById(record.EngineContext);
        var data = context != null && context.IsGpuContext() ? GetData(context) : null;
        Location? resolved;
        bool barrier = Helpers.IsBarrierBinding(record.Slot.Binding);
        if (barrier && data != null && TryEventLocation(data, record.EventIndex) is { } barrierEvent) resolved = barrierEvent;
        else if (data != null && TryLocation(data, record.GpuId, out var exact)) resolved = exact;
        else if (record.GpuId != uint.MaxValue) resolved = Resolve(record.GpuId);
        else resolved = data == null ? null : TryEventLocation(data, record.EventIndex);
        if (resolved is not { GlobalId: { } id } point) return null;

        var name = GetData(point.Context)?.GetEvent(point.Index)?.Name ?? string.Empty;
        UsageKind? kind = name.StartsWith("Clear", StringComparison.Ordinal) ? UsageKind.Clear
            : barrier || FrameEvents.Api(name) is ("ResourceBarrier" or "Barrier") ? UsageKind.Barrier
            : record.Read != 0 && record.Written != 0 ? UsageKind.ReadWrite
            : record.Written != 0 ? UsageKind.Write : record.Read != 0 ? UsageKind.Read : null;
        return kind.HasValue ? new Usage(id, kind.Value, point, name, TextureBrowser.SlotName(record.Slot)) : null;
    }

    private static Location? TryEventLocation(EventData data, uint eventIndex)
    {
        if (eventIndex >= data.EventCount || !FrameEvents.TryBounds(data, (int)eventIndex, out var range)) return null;
        return new Location(data.EngineContext, (int)eventIndex, range.First);
    }

    private static Usage[] MergeUsage(IEnumerable<Usage> marks)
    {
        return marks.GroupBy(mark => mark.Target).SelectMany(group =>
        {
            var access = group.Where(mark => mark.Kind is UsageKind.Read or UsageKind.Write or UsageKind.ReadWrite).ToArray();
            var special = group.Where(mark => mark.Kind is UsageKind.Barrier or UsageKind.Clear).Distinct();
            if (access.Length == 0) return special;
            var kind = access.Any(mark => mark.Kind != UsageKind.Write) && access.Any(mark => mark.Kind != UsageKind.Read)
                ? UsageKind.ReadWrite : access[0].Kind;
            return special.Append(access[0] with { Kind = kind });
        }).OrderBy(mark => mark.Id).ToArray();
    }

    private void ApplyResource()
    {
        var resource = locked ?? canvas;
        if (resource == target) return;
        target = resource;
        historyRequest?.Cancel();
        historyRequest = null;
        PublishTrack();
    }

    private void PublishTrack()
    {
        var items = target is { } id && history.TryGetValue(id.Id, out var cached) ? cached : null;
        ruler.SetUsage(items?.Marks ?? []);
        trackStatus = target == null ? "选中纹理可查看资源使用" : !analysis ? "等待回放"
            : items == null ? "正在读取资源历史…" : items.Failure ??
                (items.Marks.Length == 0 ? "无可定位的 GPU 使用记录" : $"{items.Marks.Length:N0} 条使用记录");
        UpdateTrackTitle();
    }

    private void UpdateTrackTitle()
    {
        trackName.Text = target is { } resource ? $"{resource.Name} · {trackStatus}" : trackStatus;
        trackName.ToolTip = trackName.Text;
    }

    private void SetPassTrack()
    {
        if (current != null) ruler.SetPasses(current.Data.EngineContext.Id, BuildPasses(current, current.Roots).ToArray());
    }

    private static IEnumerable<Pass> BuildPasses(FrameEvents model, IEnumerable<FrameEvents.Node> nodes)
    {
        foreach (var node in nodes)
        {
            if (!node.IsGroup) continue;
            var children = BuildPasses(model, node.Children).ToArray();
            if (!node.IsStructural && node.First is { } first && node.Last is { } last &&
                model.PassName(node) is { } label && FirstLocation(model.Data.EngineContext, node, actionsOnly: true) is { } destination)
            {
                yield return new Pass(node.Key, first, last, label, destination, children);
                continue;
            }
            foreach (var child in children) yield return child;
        }
    }

    private void RefreshRows()
    {
        if (current == null || rebuilding || !EventView.IsVisible)
        {
            rowsDirty = true;
            return;
        }
        rowsDirty = false;
        var rows = new List<Row>();
        var matches = search.Text.Trim();
        bool all = mode.SelectedIndex == 1;
        var matched = new Dictionary<FrameEvents.Node, bool>();
        foreach (var root in current.Roots)
            Add(root, 0);
        rebuilding = true;
        try
        {
            rowsByIndex.Clear();
            foreach (var row in rows)
                if (row.Node.Index is int index) rowsByIndex.TryAdd(index, row);
            events.ItemsSource = rows;
            if (location is { } point)
                events.SelectedItem = rowsByIndex.GetValueOrDefault(point.Index);
        }
        finally { rebuilding = false; }
        hint.Text = rows.Count == 0 ? "没有匹配的事件" : reveal.HasValue ? "已临时显示定位事件" : "";
        hint.Visibility = hint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        void Add(FrameEvents.Node node, int depth)
        {
            var label = current.PassName(node);
            if (node.Kind == FrameEvents.Kind.Candidate && (label == null || all))
            {
                foreach (var child in node.Children) Add(child, depth);
                return;
            }
            bool forced = reveal is { } forcedEvent && node.Index == forcedEvent.Index;
            if (!HasMatch(node)) return;
            if (!all && !node.IsAction && !node.IsGroup && !forced) return;
            var id = FormatId(node);
            bool open = node.IsGroup && (matches.Length > 0 || IsExpanded(node, depth));
            rows.Add(new Row(node, depth, id, label ?? node.Name, node.IsGroup ? (open ? "▾" : "▸") : "", forced));
            if (open)
                foreach (var child in node.Children) Add(child, depth + 1);
        }

        bool HasMatch(FrameEvents.Node node)
        {
            if (matched.TryGetValue(node, out bool known)) return known;
            if (reveal is { } forced && forced.Index == node.Index) return true;
            bool self = (all || node.IsAction || node.IsGroup) && (matches.Length == 0 ||
                (current.PassName(node) ?? node.Name).Contains(matches, StringComparison.OrdinalIgnoreCase) ||
                FormatId(node).Contains(matches, StringComparison.OrdinalIgnoreCase));
            return matched[node] = self || node.Children.Any(HasMatch);
        }
    }

    private static string FormatId(FrameEvents.Node node) => node.First is { } first
        ? node.IsGroup && node.Last is { } last && first != last ? $"{first}–{last}" : first.ToString(CultureInfo.InvariantCulture) : "—";

    private bool IsExpanded(FrameEvents.Node node, int depth) => current != null &&
        expanded.GetValueOrDefault((current.Data.EngineContext.Id, node.Key), node.Kind == FrameEvents.Kind.Marker && depth < 2);

    private void Expand(FrameEvents.Node node, bool open)
    {
        if (current == null) return;
        expanded[(current.Data.EngineContext.Id, node.Key)] = open;
        RefreshRows();
    }

    private bool RevealAncestors(int index)
    {
        if (current == null || index < 0 || events.SelectedItem is Row selected && selected.Node.Index == index) return false;
        bool changed = false;
        foreach (var (node, depth) in current.Ancestors(index))
        {
            changed |= !IsExpanded(node, depth);
            expanded[(current.Data.EngineContext.Id, node.Key)] = true;
        }
        return changed;
    }

    private DataTemplate BuildNameTemplate()
    {
        var panel = new FrameworkElementFactory(typeof(DockPanel));
        panel.SetBinding(FrameworkElement.MarginProperty, new Binding(nameof(Row.Indent)));
        panel.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(Row.Tooltip)));
        var twist = new FrameworkElementFactory(typeof(Button));
        twist.SetValue(DockPanel.DockProperty, Dock.Left);
        twist.SetValue(FrameworkElement.WidthProperty, 16d);
        twist.SetValue(Control.PaddingProperty, new Thickness(0));
        twist.SetValue(Control.BorderThicknessProperty, new Thickness(0));
        twist.SetValue(Control.BackgroundProperty, System.Windows.Media.Brushes.Transparent);
        twist.SetValue(UIElement.FocusableProperty, false);
        twist.SetBinding(ContentControl.ContentProperty, new Binding(nameof(Row.Twist)));
        twist.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(Row.TwistVisibility)));
        twist.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((sender, args) =>
        {
            if (sender is Button { DataContext: Row row }) Expand(row.Node, row.Twist == "▸");
            args.Handled = true;
        }));
        panel.AppendChild(twist);
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding(nameof(Row.Label)));
        text.SetBinding(TextBlock.FontWeightProperty, new Binding(nameof(Row.Weight)));
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        panel.AppendChild(text);
        return new DataTemplate { VisualTree = panel };
    }

    private void Step(int direction)
    {
        if (current == null) return;
        var searchText = search.Text.Trim();
        bool all = mode.SelectedIndex == 1;
        var actions = current.Roots.SelectMany(node => node.Descendants()).Where(node => (node.IsAction || all && !node.IsGroup) && node.Index.HasValue &&
            (searchText.Length == 0 || node.Name.Contains(searchText, StringComparison.OrdinalIgnoreCase) ||
                FormatId(node).Contains(searchText, StringComparison.OrdinalIgnoreCase))).ToArray();
        int anchor = location?.Index ?? -1;
        var match = direction > 0 ? actions.FirstOrDefault(node => node.Index > anchor) : actions.LastOrDefault(node => node.Index < anchor);
        if (match != null && FirstLocation(current.Data.EngineContext, match) is { } next) GoTo(next);
    }

    private static Location? FirstLocation(EngineContext context, FrameEvents.Node node, bool actionsOnly = false)
    {
        var events = node.Descendants().Where(item => !item.IsGroup && item.Index.HasValue);
        var first = events.FirstOrDefault(item => item.IsAction && item.First.HasValue);
        if (!actionsOnly) first ??= events.FirstOrDefault(item => item.First.HasValue) ?? events.FirstOrDefault();
        return first?.Index is { } index ? new Location(context, index, first.First) : null;
    }

    private EventData? GetData(EngineContext context) => document.GetEventData(context) is { GpuIdMap: not null, FlatEventList: not null } data ? data : null;

    private Location? Resolve(uint id)
    {
        if (id == uint.MaxValue) return null;
        if (document.GpuWorkCollection[id]?.EngineContext is { } preferred && GetData(preferred) is { } native && TryLocation(native, id, out var result))
            return result;
        foreach (var context in contexts)
            if (GetData(context) is { } data && TryLocation(data, id, out result)) return result;
        return null;
    }

    private static bool TryLocation(EventData data, uint id, out Location result)
    {
        result = default;
        if (id == uint.MaxValue || !data.GpuIdMap.GpuIdToEventIndex.TryGetValue(id, out int index)) return false;
        result = new Location(data.EngineContext, index, id);
        return true;
    }

    private void GoTo(Location point)
    {
        if (selection == null || closed) return;
        if (!Equals(current?.Data.EngineContext, point.Context) || !rowsByIndex.ContainsKey(point.Index))
        {
            reveal = point;
            rowsDirty = true;
        }
        selection.SelectEventAndSwitchContext(point.Context, point.Index);
        SetSelection(selection);
        scrollToSelection = true;
        QueueNavigationRefresh();
    }

    private Row? SelectVisibleRow(int index)
    {
        var row = rowsByIndex.GetValueOrDefault(index);
        if (ReferenceEquals(events.SelectedItem, row)) return row;
        rebuilding = true;
        try { events.SelectedItem = row; }
        finally { rebuilding = false; }
        return row;
    }

    public void Close()
    {
        closed = true;
        ClearStudyReplay(true);
        CloseShaderWorkspaces();
        InvalidateFlowRequests();
        flowRequests.Dispose();
        flowLifetime.Cancel();
        flow?.Close();
        searchDelay.Stop();
        historyRequest?.Cancel();
        historyRequest = null;
    }
}
