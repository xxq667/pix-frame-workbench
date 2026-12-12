using System.Globalization;
using System.Windows.Documents;
using Microsoft.PIX;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FrameWorkbench;

internal sealed partial class FrameFlowPanel
{
    private const double ActualWidth = 860;
    private readonly EventNavigation navigation;
    private readonly TextBox search = new() { MinWidth = 142, Margin = new(4, 3, 2, 3), ToolTip = "搜索阶段或 Global ID（Ctrl+F）" };
    private readonly TextBlock title = Text("", 16, bold: true);
    private readonly TextBlock summary = Text("");
    private readonly TextBlock coverage = Text("");
    private readonly TextBlock reviewStatus = Text("", bold: true);
    private readonly Button editions;
    private readonly TextBlock gaps = Text("");
    private readonly TextBlock analysisStatus = Text("");
    private readonly TextBlock operationStatus = Text("");
    private readonly TextBlock matches = Text("");
    private readonly ListBox directory = new() { BorderThickness = new(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ListBox cards = new() { BorderThickness = new(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ScrollViewer canvas;
    private ScrollViewer? cardScroll;
    private ScrollContentPresenter? cardViewport;
    private readonly HashSet<StageVisual> realized = [];
    private readonly HashSet<FrameFlowStage> expanded = [];
    private readonly HashSet<FrameFlowStage> moreExpanded = [];
    private readonly HashSet<FrameFlowStage> moreCollapsedInFull = [];
    private readonly HashSet<FrameFlowStage> proofsExpanded = [];
    private readonly Dictionary<FrameFlowTexture, FrameFlowPreview> previewCache = [];
    private readonly Queue<FrameFlowTexture> previewOrder = new();
    private readonly SemaphoreSlim previewGate = new(1);
    private readonly Button save;
    private readonly Button cancelExport;
    private readonly Button nextMatch;
    private readonly ComboBox readingView = new() { MinWidth = 100, Margin = new(4, 3, 2, 3) };
    private CancellationTokenSource contextLifetime = new();
    private CancellationTokenSource? visibleRequest;
    private FrameFlowTexture? requestedTexture;
    private int interactivePreviewRequests;
    private ILookup<FrameFlowTexture, Media> visibleMedia = Array.Empty<Media>().ToLookup(m => m.Texture);
    private CancellationTokenSource? exportRequest;
    private FrameFlowDocument? diagram;
    private Row[] rows = [];
    private FrameFlowStage[] searchResults = [];
    private int matchIndex = -1;
    private bool syncing, closed, fit = true;
    private double zoom = 1;
    private bool viewportQueued;
    private Row? scrollingTo;
    private bool auxiliaryExpanded;
    private FrameFlowView mode;
    private StudyTopicPanel? topicPanel;
    private Action? showReadingMode;
    internal bool InTopics => readingView.SelectedIndex == 2;
    internal void ResumeTopics() { if (InTopics) topicPanel?.Load(); }
    internal void AddStudyCandidate(StudyJournal book, string name, string text)
    {
        if (topicPanel != null) topicPanel.AddCandidate(book, name, text);
        else book.AddCandidate(name, text);
    }

    internal void ShowTopics(string? name = null, string? key = null)
    {
        if (closed) return;
        if (!InTopics) readingView.SelectedIndex = 2;
        if (name != null || key != null) topicPanel?.Load(name, key);
    }

    public DockPanel View { get; } = new() { LastChildFill = true };

    private sealed record Row(FrameFlowPanel Owner, FrameFlowDocument Document, FrameFlowStage? Stage, bool QueueHeader, int Number = 0, bool Arrow = false)
    {
        public string Label => Stage == null ? Document.Presentation.AuxiliaryLabel :
            $"{Number:D2}   {Stage.Title}";
    }

    private sealed record Media(FrameFlowTexture Texture, FrameworkElement Element, Image Image, TextBlock Status)
    {
        public FrameFlowPreview? Painted { get; set; }
    }

    private sealed class StageVisual : ContentControl
    {
        private Row? row;
        public Row? BoundRow => row;
        public readonly List<Media> Media = [];

        public StageVisual()
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            Loaded += (_, _) => Bind();
            Unloaded += (_, _) => Unbind();
            DataContextChanged += (_, _) => { if (IsLoaded) Bind(); };
        }

        protected override Size MeasureOverride(Size constraint)
        {
            // The virtualizing panel needs the card's height on its first
            // measure. Waiting for Loaded makes every new card zero-height.
            Bind();
            return base.MeasureOverride(constraint);
        }

        private void Bind()
        {
            if (ReferenceEquals(row, DataContext) && row != null) return;
            Unbind();
            if (DataContext is not Row next) return;
            row = next;
            Content = next.Owner.BuildStage(next, Media, this);
            next.Owner.realized.Add(this);
            next.Owner.QueueViewportUpdate();
        }

        private void Unbind()
        {
            if (row is { } previous)
            {
                previous.Owner.realized.Remove(this);
                previous.Owner.QueueViewportUpdate();
            }
            row = null;
            Media.Clear();
            Content = null;
        }
    }

    public FrameFlowPanel(EventNavigation navigation)
    {
        this.navigation = navigation;
        ApplyFlowTheme(View);
        ConfigureList(cards);
        ConfigureList(directory);
        canvas = new ScrollViewer { Content = cards, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Point? dragStart = null;
        Vector? dragDelta = null;
        Point? zoomAnchor = null;
        double dragX = 0, dragY = 0;
        double appliedScale = 1;
        bool gestureQueued = false;
        editions = Button("切换审阅版本", "在当前草图和上次完整分析之间切换", navigation.SwitchFlowEdition);
        save = Button("保存图片", "导出当前阅读视图，可分页保存 PNG", Export);
        cancelExport = Button("取消导出", "停止读取和导出纹理预览", () => exportRequest?.Cancel());
        cancelExport.Visibility = Visibility.Collapsed;
        nextMatch = Button("下一处", "跳到下一个命中的阶段", () => FindNext(1));
        var toolbar = new DockPanel { Margin = new(9, 5, 9, 2), LastChildFill = true };
        readingView.ItemsSource = new[] { "画面流程", "完整技术", "效果专题" };
        readingView.SelectedIndex = 0;
        readingView.SelectionChanged += (_, _) =>
        {
            showReadingMode?.Invoke();
            if (InTopics) return;
            mode = readingView.SelectedIndex == 1 ? FrameFlowView.Full : FrameFlowView.Overview;
            if (syncing || diagram == null) return;
            var selected = (directory.SelectedItem as Row)?.Stage;
            RefreshRows();
            if (selected != null && rows.Any(r => ReferenceEquals(r.Stage, selected))) FocusStage(selected);
        };
        var controls = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var element in new UIElement[] { matches, nextMatch, readingView, editions, save, cancelExport,
            Button("适应宽度", "按当前画布宽度排版", () => { fit = true; ResizeCanvas(); }),
            Button("100%", "按标准宽度查看流程图", () => { fit = false; zoom = 1; ResizeCanvas(); }) })
            controls.Children.Add(element);
        DockPanel.SetDock(controls, Dock.Right);
        toolbar.Children.Add(controls);
        search.VerticalContentAlignment = VerticalAlignment.Center;
        search.MinWidth = 48;
        var searchField = new Grid();
        searchField.Children.Add(search);
        var prompt = Muted("搜索阶段、步骤或 Global ID（Ctrl+F）");
        prompt.Margin = new(11, 0, 4, 0);
        prompt.VerticalAlignment = VerticalAlignment.Center;
        prompt.IsHitTestVisible = false;
        searchField.Children.Add(prompt);
        search.TextChanged += (_, _) => prompt.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        toolbar.Children.Add(searchField);
        AutomationProperties.SetName(search, "搜索阶段或 Global ID");
        AutomationProperties.SetName(readingView, "阅读视图");
        AutomationProperties.SetName(directory, "渲染阶段目录");
        AutomationProperties.SetName(cards, "帧渲染阶段");
        search.TextChanged += (_, _) => Search();
        View.PreviewKeyDown += (_, e) =>
        {
            if (InTopics) return;
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                search.Focus();
                search.SelectAll();
                e.Handled = true;
            }
            else if (search.IsKeyboardFocusWithin && e.Key == Key.Enter)
            {
                FindNext(Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1);
                e.Handled = true;
            }
        };

        var header = new StackPanel { Margin = new(9, 3, 9, 6) };
        foreach (var label in new[] { title, summary, coverage, reviewStatus, gaps, analysisStatus, operationStatus }) header.Children.Add(label);
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(header, Dock.Top);
        View.Children.Add(toolbar);
        View.Children.Add(header);

        var body = new Grid();
        var tocColumn = new ColumnDefinition { Width = new GridLength(202) };
        body.ColumnDefinitions.Add(tocColumn);
        body.ColumnDefinitions.Add(new ColumnDefinition());
        var toc = new DockPanel { Margin = new(6, 3, 6, 3) };
        var tocTitle = Text("渲染目录", bold: true);
        tocTitle.Margin = new(4, 0, 2, 4);
        DockPanel.SetDock(tocTitle, Dock.Top);
        toc.Children.Add(tocTitle);
        toc.Children.Add(directory);
        body.Children.Add(toc);
        directory.ItemTemplate = new DataTemplate
        {
            VisualTree = new FrameworkElementFactory(typeof(TextBlock)),
        };
        directory.ItemTemplate.VisualTree.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Row.Label)));
        directory.ItemTemplate.VisualTree.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        directory.ItemContainerStyle = DirectoryStyle();
        ScrollViewer.SetHorizontalScrollBarVisibility(directory, ScrollBarVisibility.Disabled);
        directory.SelectionChanged += (_, _) =>
        {
            if (!syncing && directory.SelectedItem is Row row) FocusStage(row);
        };
        directory.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(directory, source) is ListBoxItem { Content: Row row } &&
                ReferenceEquals(directory.SelectedItem, row) && !ReferenceEquals(scrollingTo, row))
                FocusStage(row);
        };

        var cardStyle = new Style(typeof(ListBoxItem));
        cardStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        cardStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        cardStyle.Setters.Add(new Setter(UIElement.FocusableProperty, false));
        var itemTemplate = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
        cardStyle.Setters.Add(new Setter(Control.TemplateProperty, itemTemplate));
        cards.ItemContainerStyle = cardStyle;
        cards.ItemTemplate = new DataTemplate { VisualTree = new FrameworkElementFactory(typeof(StageVisual)) };
        ScrollViewer.SetHorizontalScrollBarVisibility(cards, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(cards, ScrollBarVisibility.Auto);
        ScrollViewer.SetCanContentScroll(cards, true);
        VirtualizingPanel.SetIsVirtualizing(cards, true);
        VirtualizingPanel.SetVirtualizationMode(cards, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(cards, ScrollUnit.Pixel);
        VirtualizingPanel.SetCacheLengthUnit(cards, VirtualizationCacheLengthUnit.Page);
        VirtualizingPanel.SetCacheLength(cards, new VirtualizationCacheLength(0.25));
        Grid.SetColumn(canvas, 1);
        body.Children.Add(canvas);
        var readingBody = new Grid();
        readingBody.Children.Add(body);
        View.Children.Add(readingBody);
        showReadingMode = () =>
        {
            var visible = InTopics ? Visibility.Collapsed : Visibility.Visible;
            header.Visibility = body.Visibility = searchField.Visibility = visible;
            foreach (UIElement child in controls.Children)
                if (child != readingView && child != editions && child != cancelExport) child.Visibility = visible;
            if (InTopics)
            {
                visibleRequest?.Cancel();
                if (topicPanel == null)
                {
                    topicPanel = new StudyTopicPanel(navigation);
                    readingBody.Children.Add(topicPanel.View);
                }
                topicPanel.View.Visibility = Visibility.Visible;
                topicPanel.Load();
            }
            else if (topicPanel != null)
            {
                topicPanel.View.Visibility = Visibility.Collapsed;
                topicPanel.Suspend();
            }
        };
        canvas.SizeChanged += (_, _) => { ResizeCanvas(); QueueViewportUpdate(); };
        cards.Loaded += (_, _) => QueueViewportUpdate();
        cards.Unloaded += (_, _) => { cardScroll = null; cardViewport = null; };
        canvas.PreviewMouseWheel += (_, e) =>
        {
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
            if (fit) zoom = Math.Clamp(cards.ActualWidth / ActualWidth, .45, 2.5);
            fit = false;
            zoom = Math.Clamp(zoom * Math.Pow(1.15, e.Delta / 120d), .45, 2.5);
            zoomAnchor = e.GetPosition(canvas);
            QueueGesture();
            e.Handled = true;
        };
        canvas.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is not DependencyObject source || IsCardControl(source)) return;
            var scroll = GetCardScroll();
            if (scroll == null || !canvas.CaptureMouse()) return;
            dragStart = e.GetPosition(canvas);
            dragX = canvas.HorizontalOffset;
            dragY = scroll.VerticalOffset;
            e.Handled = true;
        };
        canvas.PreviewMouseMove += (_, e) =>
        {
            if (dragStart is not { } start) return;
            dragDelta = e.GetPosition(canvas) - start;
            QueueGesture();
        };
        canvas.PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (dragStart != null) canvas.ReleaseMouseCapture();
        };
        canvas.LostMouseCapture += (_, _) => dragStart = null;
        body.SizeChanged += (_, e) => tocColumn.Width = new GridLength(e.NewSize.Width < 460 ? 0 : e.NewSize.Width < 720 ? 156 : 202);
        canvas.AddHandler(ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler((_, e) =>
            {
                if (ReferenceEquals(e.OriginalSource, canvas) && e.ViewportHeightChange != 0)
                    ResizeCanvas();
                QueueViewportUpdate();
            }));
        View.IsVisibleChanged += (_, _) =>
        {
            if (!View.IsVisible)
            {
                visibleRequest?.Cancel();
                zoomAnchor = null;
                dragDelta = null;
                if (gestureQueued) CompositionTarget.Rendering -= ApplyGesture;
                gestureQueued = false;
            }
            else
            {
                ResizeCanvas();
                QueueViewportUpdate();
            }
        };
        SetDocument(null);

        void ResizeCanvas()
        {
            var width = fit ? Math.Max(1, canvas.ActualWidth - canvas.BorderThickness.Left - canvas.BorderThickness.Right) : ActualWidth;
            if (cards.Width != width) cards.Width = width;
            double scale = fit ? 1 : zoom;
            // Keep the inner item panel bounded even while the outer horizontal
            // scroller is measuring a new layout or a different zoom level.
            double viewportHeight = canvas.ViewportHeight > 0 ? canvas.ViewportHeight : canvas.ActualHeight;
            double height = Math.Max(1, viewportHeight / scale);
            if (Math.Abs(cards.Height - height) > 0.25 || double.IsNaN(cards.Height)) cards.Height = height;
            if (appliedScale != scale)
            {
                cards.LayoutTransform = scale == 1 ? Transform.Identity : new ScaleTransform(scale, scale);
                appliedScale = scale;
            }
            if (fit) canvas.ScrollToHorizontalOffset(0);
        }

        void QueueGesture()
        {
            if (gestureQueued) return;
            gestureQueued = true;
            CompositionTarget.Rendering += ApplyGesture;
        }

        void ApplyGesture(object? sender, EventArgs args)
        {
            CompositionTarget.Rendering -= ApplyGesture;
            gestureQueued = false;
            if (closed || !View.IsVisible) return;
            var scroll = GetCardScroll();
            if (zoomAnchor is { } anchor)
            {
                zoomAnchor = null;
                double oldScale = appliedScale;
                double horizontal = (canvas.HorizontalOffset + anchor.X) *
                    (zoom * ActualWidth / Math.Max(1, cards.ActualWidth * oldScale)) - anchor.X;
                double vertical = (scroll?.VerticalOffset ?? 0) + anchor.Y / oldScale - anchor.Y / zoom;
                ResizeCanvas();
                canvas.ScrollToHorizontalOffset(horizontal);
                scroll?.ScrollToVerticalOffset(vertical);
            }
            if (dragDelta is { } delta)
            {
                dragDelta = null;
                canvas.ScrollToHorizontalOffset(dragX - delta.X);
                scroll?.ScrollToVerticalOffset(dragY - delta.Y / appliedScale);
            }
        }

        bool IsCardControl(DependencyObject source)
        {
            for (var item = source; item != null && item != canvas; item = item is Visual ?
                 VisualTreeHelper.GetParent(item) : LogicalTreeHelper.GetParent(item))
                if (item is ButtonBase or Slider or ScrollBar or Image or TextBlock or Expander or Thumb) return true;
            return false;
        }
    }

    internal void SetDocument(FrameFlowDocument? next)
    {
        CancelOperations(preserveTopic: true);
        diagram = next;
        visibleMedia = Array.Empty<Media>().ToLookup(m => m.Texture);
        previewCache.Clear();
        previewOrder.Clear();
        expanded.Clear();
        moreExpanded.Clear();
        moreCollapsedInFull.Clear();
        proofsExpanded.Clear();
        operationStatus.Text = "";
        title.Text = next?.Title ?? next?.Name ?? "帧渲染流程图";
        save.IsEnabled = next != null && exportRequest == null;
        bool topics = InTopics;
        readingView.IsEnabled = true;
        auxiliaryExpanded = false;
        syncing = true;
        try { if (!topics) readingView.SelectedIndex = 0; mode = FrameFlowView.Overview; }
        finally { syncing = false; }
        RefreshRows();
        Search(move: false);
        if (topics) topicPanel?.Load();
    }

    internal void RefreshFlowEditions()
    {
        editions.Content = navigation.FlowEditionLabel;
        editions.Visibility = navigation.CanSwitchFlowEdition ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshRows()
    {
        visibleRequest?.Cancel();
        scrollingTo = null;
        rows = [];
        summary.Text = "在 AI 对话中发送「绘制整帧渲染流程图」。";
        coverage.Text = reviewStatus.Text = gaps.Text = "";
        RefreshFlowEditions();
        if (diagram is { } current)
        {
            var display = current.Presentation;
            summary.Text = mode == FrameFlowView.Full ? current.Summary ?? "" : FrameFlowPresentation.Outcome(current);
            coverage.Text = "原生动作覆盖 · " + display.Coverage(current, mode, auxiliaryExpanded);
            coverage.ToolTip = string.Join("\n", current.PendingQueues.Select(q => $"队列 {q} · 待读取")
                .Concat(current.MissingRanges.Select(r => $"队列 {r.Queue} · 未覆盖原生行 {r.First}–{r.Last}（{r.Count} 个动作）"))
                .Concat((current.NativeAudit ?? []).Select(q =>
                    $"队列 {q.Queue} · 原生行 {q.NativeRows} · 原清点 {q.PreviousCount} · 复核 {q.AuditedCount} · 间接父行 {q.IndirectParents} · 间接子行 {q.IndirectChildren}")));
            reviewStatus.Text = current.ReviewLabel;
            gaps.Text = string.Join("  ·  ", display.Gaps);
            var projected = new List<Row>();
            uint? queue = null;
            int number = 0;
            foreach (var stage in display.Stages(current, mode, auxiliaryExpanded))
            {
                bool auxiliary = mode == FrameFlowView.Overview && display.IsAuxiliary(stage);
                if (auxiliary && !projected.Any(r => r.Stage == null))
                {
                    projected.Add(new(this, current, null, false));
                    queue = null;
                }
                projected.Add(new(this, current, stage, queue != stage.Queue, ++number, queue == stage.Queue));
                queue = stage.Queue;
            }
            if (mode == FrameFlowView.Overview && display.AuxiliaryStages > 0 && !auxiliaryExpanded)
                projected.Add(new(this, current, null, false));
            rows = projected.ToArray();
        }
        syncing = true;
        try
        {
            cards.ItemsSource = directory.ItemsSource = rows;
            directory.SelectedIndex = rows.Length == 0 ? -1 : 0;
        }
        finally { syncing = false; }
        QueueViewportUpdate();
    }

    internal void SetFlowStatus(string message)
    {
        analysisStatus.Text = message;
        analysisStatus.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void SetRestoring(bool restoring)
    {
        if (diagram == null)
            summary.Text = restoring ? "正在载入并核对已保存的流程图…" : "在 AI 对话中发送「绘制整帧渲染流程图」。";
    }

    internal void ReplayChanged()
    {
        ResumeTopics();
        visibleRequest?.Cancel();
        foreach (var pair in previewCache.Where(pair => pair.Value.Image == null).ToArray()) previewCache.Remove(pair.Key);
        foreach (var media in realized.SelectMany(v => v.Media))
            if (media.Painted?.Image == null) media.Painted = null;
        previewOrder.Clear();
        foreach (var key in previewCache.Keys) previewOrder.Enqueue(key);
        QueueViewportUpdate();
    }

    internal void Close()
    {
        closed = true;
        topicPanel?.Close();
        contextLifetime.Cancel();
        contextLifetime.Dispose();
    }

    internal void CancelOperations(bool preserveTopic = false)
    {
        topicPanel?.Suspend(preserveTopic);
        visibleRequest?.Cancel();
        contextLifetime.Cancel();
        contextLifetime.Dispose();
        contextLifetime = new();
    }

    private void Search(bool move = true)
    {
        string query = search.Text.Trim();
        if (query.StartsWith("Global ID ", StringComparison.OrdinalIgnoreCase)) query = query[10..].Trim();
        else if (query.StartsWith("EID ", StringComparison.OrdinalIgnoreCase)) query = query[4..].Trim();
        var stages = diagram?.Stages ?? [];
        searchResults = query.Length == 0 ? [] : uint.TryParse(query, NumberStyles.None, CultureInfo.InvariantCulture, out uint id)
            ? stages.Where(stage => stage.EventIds.Contains(id)).ToArray()
            : stages.Where(stage => stage.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                stage.Steps?.Any(step => step.Title.Contains(query, StringComparison.OrdinalIgnoreCase)) == true).ToArray();
        matchIndex = -1;
        nextMatch.IsEnabled = searchResults.Length > 0;
        matches.Text = query.Length == 0 ? "" : searchResults.Length == 0 ? "无匹配" : $"{searchResults.Length} 个匹配";
        if (move && searchResults.Length > 0) FindNext(1);
    }

    private void FocusStage(FrameFlowStage stage)
    {
        if (mode == FrameFlowView.Overview && !auxiliaryExpanded && diagram?.Presentation.IsAuxiliary(stage) == true)
        {
            auxiliaryExpanded = true;
            RefreshRows();
        }
        if (rows.FirstOrDefault(r => ReferenceEquals(r.Stage, stage)) is { } row) FocusStage(row);
    }

    private void ToggleAuxiliary()
    {
        auxiliaryExpanded = !auxiliaryExpanded;
        RefreshRows();
        if (rows.FirstOrDefault(r => r.Stage == null) is { } row) FocusStage(row);
    }

    private void FindNext(int direction)
    {
        if (searchResults.Length == 0) return;
        matchIndex = matchIndex < 0 ? (direction > 0 ? 0 : searchResults.Length - 1) :
            (matchIndex + direction + searchResults.Length) % searchResults.Length;
        FocusStage(searchResults[matchIndex]);
        matches.Text = $"{matchIndex + 1}/{searchResults.Length}";
    }

    private void FocusStage(Row row)
    {
        if (!ReferenceEquals(row.Document, diagram)) return;
        scrollingTo = row;
        syncing = true;
        try
        {
            directory.SelectedItem = row;
            directory.ScrollIntoView(row);
            cards.ScrollIntoView(row);
            _ = View.Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(scrollingTo, row) || !ReferenceEquals(diagram, row.Document)) return;
                if (cards.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement item &&
                    GetCardScroll() is { } scroll && GetCardViewport() is { } viewport &&
                    viewport.IsAncestorOf(item))
                {
                    var offset = item.TransformToAncestor(viewport).Transform(new Point()).Y;
                    scroll.ScrollToVerticalOffset(scroll.VerticalOffset + offset);
                }
                _ = View.Dispatcher.InvokeAsync(() =>
                {
                    if (ReferenceEquals(scrollingTo, row)) scrollingTo = null;
                    QueueViewportUpdate();
                }, DispatcherPriority.ContextIdle);
            }, DispatcherPriority.Loaded);
        }
        finally { syncing = false; }
    }

    private static T? FindVisual<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T target) return target;
            if (FindVisual<T>(child) is { } found) return found;
        }
        return null;
    }

    private ScrollViewer? GetCardScroll() => cardScroll ??= FindVisual<ScrollViewer>(cards);

    private ScrollContentPresenter? GetCardViewport() =>
        cardViewport ??= GetCardScroll() is { } scroll ? FindVisual<ScrollContentPresenter>(scroll) : null;

    private void SyncDirectory(Row? active)
    {
        if (syncing || scrollingTo != null || active == null || ReferenceEquals(active, directory.SelectedItem)) return;
        syncing = true;
        try { directory.SelectedItem = active; directory.ScrollIntoView(active); }
        finally { syncing = false; }
    }

    private FrameworkElement BuildStage(Row row, List<Media> media, StageVisual visual)
    {
        var section = StageSection();
        if (row.Stage is not { } stage)
        {
            var auxiliary = BuildAuxiliaryText(row.Document);
            auxiliary.Children.Add(Button(auxiliaryExpanded ? "收起辅助事件" : "展开辅助事件", "切换辅助事件详情", ToggleAuxiliary));
            section.Children.Add(Card(auxiliary));
            return section;
        }

        bool full = mode == FrameFlowView.Full;
        var display = row.Document.Presentation;
        if (row.Arrow) section.Children.Add(FlowArrow());
        if (row.QueueHeader) section.Children.Add(Text($"GPU 队列 {stage.Queue}", 13, bold: true));
        FrameworkElement ActionButton(FlowAction step, string title)
        {
            var button = Button(title, "定位步骤 · " + EvidenceActionLabel(step),
                () => navigation.GoToFlowAction(row.Document, step), isLink: true);
            if ((step.ReplayGlobalId ?? step.GlobalId) != null)
            {
                button.ContextMenu = FlowEvidenceMenu(() => navigation.ShareFlowEvidence(row.Document, stage, null));
                navigation.AppendStudyActions(button.ContextMenu,
                    () => navigation.IsCurrentFlow(row.Document) ? navigation.FromAction(step, title) : null, true);
            }
            return button;
        }
        var content = BuildStageText(row.Document, stage, full, row.Number, () => navigation.GoToFlowStage(row.Document, stage), ActionButton);
        content.ContextMenu = FlowEvidenceMenu(() => navigation.ShareFlowEvidence(row.Document, stage, null));
        if (display.NavigationAction(stage) is { } action)
            navigation.AppendStudyActions(content.ContextMenu,
                () => navigation.IsCurrentFlow(row.Document) ? navigation.FromAction(action, stage.Title) : null, true);
        var (main, more) = display.Media(stage);
        var process = BuildFlowProcess(stage);
        if (process != null) content.Children.Add(process);
        var transfer = process == null ? display.Transformation(row.Document, stage) : null;
        if (transfer is { } pair && main.Contains(pair.Output))
        {
            content.Children.Add(TransferGrid(Visualize(pair.Input, 218), Visualize(pair.Output, 218)));
            main = main.Where(t => t != pair.Output && t != pair.Input).ToArray();
            more = more.Where(t => t != pair.Input).ToArray();
        }
        AddMedia(content, main, Visualize);
        if (FrameFlowPresentation.AnimationFrames(stage) is { Length: > 0 } frames)
        {
            var play = new Button { Content = $"播放连续结果（{frames.Length}）", HorizontalAlignment = HorizontalAlignment.Left };
            play.Click += (_, _) => OpenFlowAnimation(row.Document, frames, play);
            content.Children.Add(play);
        }
        if (more.Length > 0)
        {
            var gallery = new StackPanel();
            var details = Expansion($"更多纹理（{more.Length}）", gallery,
                full ? !moreCollapsedInFull.Contains(stage) : moreExpanded.Contains(stage));
            bool built = false;
            void Populate()
            {
                if (built) return;
                AddMedia(gallery, more, Visualize);
                built = true;
            }
            details.Expanded += (_, e) =>
            {
                if (!ReferenceEquals(e.OriginalSource, details)) return;
                if (full) moreCollapsedInFull.Remove(stage);
                else moreExpanded.Add(stage);
                Populate();
                QueueViewportUpdate();
            };
            details.Collapsed += (_, e) =>
            {
                if (!ReferenceEquals(e.OriginalSource, details)) return;
                if (full) moreCollapsedInFull.Add(stage);
                else moreExpanded.Remove(stage);
                QueueViewportUpdate();
            };
            if (details.IsExpanded) Populate();
            content.Children.Add(details);
        }
        var technical = new StackPanel();
        void PopulateTechnical()
        {
            if (technical.Children.Count != 0) return;
            AddTechnicalText(technical, row.Document, stage, full, finding => navigation.GoToFlowReview(row.Document, finding), ActionButton);
            AddHandoffs(technical, row.Document, stage, link => navigation.GoToFlowFact(row.Document, link.Producer));
            if (display.EvidenceActions(stage) is { Length: > 0 } proofs)
            {
                var evidence = new StackPanel();
                string label = proofs.Length == stage.ActionCount ? $"原生调用（{proofs.Length}）" : $"原生调用（{proofs.Length}/{stage.ActionCount}）";
                var list = Expansion(label, evidence, proofsExpanded.Contains(stage));
                list.Expanded += (_, e) =>
                {
                    if (!ReferenceEquals(e.OriginalSource, list)) return;
                    proofsExpanded.Add(stage);
                    PopulateProofs();
                };
                list.Collapsed += (_, e) =>
                {
                    if (ReferenceEquals(e.OriginalSource, list)) proofsExpanded.Remove(stage);
                };
                if (list.IsExpanded) PopulateProofs();
                technical.Children.Add(list);

                void PopulateProofs()
                {
                    if (evidence.Children.Count != 0) return;
                    foreach (var proof in proofs)
                        evidence.Children.Add(ActionButton(proof, EvidenceActionLabel(proof)));
                }
            }
        }
        if (full || expanded.Contains(stage)) PopulateTechnical();
        if (full)
        {
            if (technical.Children.Count > 0) content.Children.Add(technical);
        }
        else
        {
            var details = Expansion("技术证据", technical, expanded.Contains(stage));
            details.Expanded += (_, e) => { if (ReferenceEquals(e.OriginalSource, details)) { PopulateTechnical(); expanded.Add(stage); } };
            details.Collapsed += (_, e) => { if (ReferenceEquals(e.OriginalSource, details)) expanded.Remove(stage); };
            content.Children.Add(details);
        }
        if (!full && transfer == null && process == null) AddHandoffs(content, row.Document, stage, showDetails: false);
        section.Children.Add(Card(content));
        return section;

        FrameworkElement Visualize(FrameFlowTexture texture, int height)
        {
            var card = TextureCard(texture, height,
                (snapshot, surface, image, status) =>
                {
                    var view = new Media(snapshot, surface, image, status);
                    if (previewCache.TryGetValue(snapshot, out var cached)) Paint(view, cached);
                    media.Add(view);
                },
                async snapshot =>
                {
                    if (!ReferenceEquals(visual.DataContext, row)) return;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(contextLifetime.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    interactivePreviewRequests++;
                    visibleRequest?.Cancel();
                    try
                    {
                        operationStatus.Text = "正在打开纹理…";
                        await navigation.OpenFlowTexture(row.Document, snapshot, timeout.Token);
                        if (ReferenceEquals(row.Document, diagram)) operationStatus.Text = "";
                    }
                    catch (OperationCanceledException)
                    { if (ReferenceEquals(row.Document, diagram)) operationStatus.Text = "打开纹理超时或已取消"; }
                    catch (Exception ex)
                    { if (ReferenceEquals(row.Document, diagram)) operationStatus.Text = ex.Message; }
                    finally
                    {
                        interactivePreviewRequests--;
                        QueueViewportUpdate();
                    }
                },
                (target, channels) => OpenChannels(row.Document, texture, target, channels),
                target => OpenVolume(row.Document, texture, target));
            card.ContextMenu = FlowEvidenceMenu(() => navigation.ShareFlowEvidence(row.Document, stage, texture));
            navigation.AppendStudyActions(card.ContextMenu, () => navigation.IsCurrentFlow(row.Document)
                ? StudyPlace.At(texture.Fact, texture.Point, row.Document.PublishedRevision) with { Title = texture.Name } : null, true);
            return card;
        }
    }

    private static ContextMenu FlowEvidenceMenu(Action share)
    {
        var entry = new MenuItem { Header = "将证据加入 AI 对话" };
        entry.Click += (_, _) => share();
        var menu = new ContextMenu();
        menu.Items.Add(entry);
        return menu;
    }

    private void OpenFlowAnimation(FrameFlowDocument current, FrameFlowTexture[] frames, FrameworkElement anchor)
    {
        if (!ReferenceEquals(current, diagram)) return;
        var panel = new StackPanel { Width = Math.Clamp(View.ActualWidth - 40, 270, 710) };
        ApplyFlowTheme(panel);
        var popup = new Popup { PlacementTarget = anchor, Placement = PlacementMode.Center, StaysOpen = false, AllowsTransparency = true };
        var title = Text("", 15, bold: true);
        var surface = PreviewSurface(320);
        var image = new Image { Stretch = Stretch.Uniform };
        var status = Text("");
        surface.Children.Add(image);
        panel.Children.Add(title);
        panel.Children.Add(surface);
        panel.Children.Add(status);
        int index = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        var toggle = new Button { Content = "暂停" };
        toggle.Click += (_, _) =>
        {
            timer.IsEnabled = !timer.IsEnabled;
            toggle.Content = timer.IsEnabled ? "暂停" : "播放";
        };
        panel.Children.Add(toggle);
        panel.Children.Add(Button("关闭", "关闭连续结果", () => popup.IsOpen = false));
        popup.Child = Card(panel);
        var request = CancellationTokenSource.CreateLinkedTokenSource(contextLifetime.Token);
        var cancellation = request.Token;
        var registration = cancellation.Register(() => _ = View.Dispatcher.BeginInvoke(() => popup.IsOpen = false));
        popup.Closed += (_, _) => { timer.Stop(); request.Cancel(); registration.Dispose(); request.Dispose(); };
        bool loading = false;
        timer.Tick += (_, _) => { if (!loading) { index = (index + 1) % frames.Length; ShowFrame(); } };
        popup.IsOpen = true;
        toggle.Focus();
        ShowFrame();
        timer.Start();

        async void ShowFrame()
        {
            loading = true;
            var frame = frames[index];
            title.Text = $"{frame.Name} · Global ID {frame.Fact.Global} · {index + 1}/{frames.Length}";
            try
            {
                var preview = previewCache.GetValueOrDefault(frame) ?? await GetPreview(current, frame, cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (preview.Image != null) Remember(frame, preview);
                image.Source = preview.Image;
                status.Text = preview.Status ?? "";
            }
            catch (OperationCanceledException) { }
            finally { loading = false; }
        }
    }

    private static StackPanel BuildAuxiliaryText(FrameFlowDocument document)
    {
        var stack = new StackPanel();
        var display = document.Presentation;
        stack.Children.Add(Text(display.AuxiliaryLabel, 16, bold: true));
        foreach (var group in document.Stages.Where(display.IsAuxiliary).GroupBy(s => (s.Queue, Reason: display.AuxiliaryReason(s))))
        {
            var ranges = group.Select(StageAnchor).ToArray();
            var visible = string.Join("、", ranges.Take(5)) + (ranges.Length > 5 ? $" 等 {ranges.Length} 段" : "");
            var detail = Text($"队列 {group.Key.Queue} · {visible} · {group.Key.Reason}");
            if (ranges.Length > 5) detail.ToolTip = string.Join("、", ranges);
            stack.Children.Add(detail);
        }
        return stack;
    }

    private static string StageAnchor(FrameFlowStage stage)
    {
        var ids = stage.FirstId == stage.LastId ? $"{stage.FirstId}" : $"{stage.FirstId}–{stage.LastId}";
        return stage.FirstId == uint.MaxValue ? $"原生行 {stage.First}–{stage.Last}" : $"Global ID {ids}";
    }

    private static string EvidenceActionLabel(FlowAction action) =>
        (action.GlobalId is uint id ? $"Global ID {id} · " : "") + $"原生行 {action.Index} · {action.Name}";

    private static StackPanel BuildStageText(FrameFlowDocument document, FrameFlowStage stage, bool full, int number,
        Action? jump = null, Func<FlowAction, string, FrameworkElement>? jumpStep = null)
    {
        var stack = new StackPanel();
        var heading = new DockPanel { Margin = new(0, 1, 0, 4) };
        heading.Children.Add(StageNumber(number));
        var name = jump == null ? (FrameworkElement)Text(stage.Title, 23, bold: true) : Button(stage.Title, "定位代表事件", jump, isLink: true, fontSize: 23);
        name.VerticalAlignment = VerticalAlignment.Center;
        heading.Children.Add(name);
        stack.Children.Add(heading);
        string anchor = $"{StageAnchor(stage)} · {stage.ActionCount} 个动作";
        var pending = StageFindings(document, stage).ToArray();
        if (pending.Length > 0) anchor += $" · {pending.Length} 项待核实";
        if (document.Presentation.EvidenceStatus(stage) is { } status) anchor += " · " + status;
        else if (stage.Steps is { Length: > 0 }) anchor += " · 已取证";
        stack.Children.Add(Muted(anchor, 13));
        var description = Text(full ? stage.Summary : FrameFlowPresentation.Description(stage), 15);
        description.Margin = new(0, 5, 0, 7);
        stack.Children.Add(description);
        if (full) AddStageAnalysis(stack, stage, jumpStep);
        return stack;
    }

    private static void AddStageAnalysis(StackPanel stack, FrameFlowStage stage, Func<FlowAction, string, FrameworkElement>? jumpStep = null)
    {
        if (stage.Algorithm is { } algorithm)
        {
            foreach (var input in algorithm.Inputs)
                stack.Children.Add(Muted($"输入 · {input.Purpose}（Global ID {input.Fact.Global}）", 13));
            foreach (var output in algorithm.Outputs)
            {
                string bytes = output.Fact.Binding.Bytes is { } range ? $" · 字节偏移 {range.Offset}，长度 {range.Length}" : "";
                stack.Children.Add(Muted($"产出 · {output.Purpose}（Global ID {output.Fact.Global}{bytes}）", 13));
                if (output.SampleHex is { } sample) stack.Children.Add(Muted($"绑定视图起始 {sample.Length / 2} 字节 · {sample}", 12));
            }
        }
        foreach (var step in stage.Steps ?? [])
        {
            var label = jumpStep?.Invoke(step.Action, step.Title) ?? Text(step.Title, 13, bold: true);
            stack.Children.Add(label);
            stack.Children.Add(Muted(step.Calculation, 13));
        }
    }

    private static IEnumerable<FrameFlowReview> StageFindings(FrameFlowDocument document, FrameFlowStage stage) =>
        (document.Review ?? []).Where(f => f.Queue == stage.Queue && f.Index >= stage.First && f.Index <= stage.Last);

    private static void AddTechnicalText(StackPanel stack, FrameFlowDocument document, FrameFlowStage stage, bool summaryShown,
        Action<FrameFlowReview>? visit = null, Func<FlowAction, string, FrameworkElement>? jumpStep = null)
    {
        if (!summaryShown && stage.Technical == null && stage.Steps == null) stack.Children.Add(Text(stage.Summary));
        if (stage.Technical is { Length: > 0 } technical) stack.Children.Add(Text(technical));
        if (!string.IsNullOrWhiteSpace(stage.Caveat)) stack.Children.Add(Text(stage.Caveat));
        if (!summaryShown) AddStageAnalysis(stack, stage, jumpStep);
        foreach (var step in stage.Steps ?? [])
            stack.Children.Add(Muted($"{step.Title} · {EvidenceActionLabel(step.Action)}" +
                (step.Anchor is { Length: > 0 } anchor ? $" · {anchor}" : "")));
        foreach (var group in StageFindings(document, stage).GroupBy(f => f.ResourceVersion))
        {
            var rows = new StackPanel();
            foreach (var finding in group)
            {
                string label = $"原生行 {finding.Index} · {finding.Slot} {finding.Message}";
                rows.Children.Add(visit == null ? Muted(label) : Button(label, "定位待核实事件", () => visit(finding), isLink: true));
                if (!string.IsNullOrWhiteSpace(finding.Impact)) rows.Children.Add(Muted(finding.Impact));
                if (!string.IsNullOrWhiteSpace(finding.NextAction)) rows.Children.Add(Muted(finding.NextAction));
            }
            var resource = group.Key.Resource is { } id ? $" · 资源 #{id}" : "";
            stack.Children.Add(group.Count() == 1 || visit == null ? rows : Expansion(
                $"原生行 {group.Key.Index}{resource} · {group.Count()} 项待核实", rows, false));
        }
        foreach (var omission in stage.Algorithm?.Omissions ?? [])
            stack.Children.Add(Muted($"附件省略 · Global ID {omission.Fact.Global} · {omission.Fact.Binding.Slot} · {omission.Reason}"));
    }

    private static void AddHandoffs(StackPanel stack, FrameFlowDocument document, FrameFlowStage stage,
        Action<PassHandoff>? visit = null, bool showDetails = true)
    {
        var groups = stage.Inputs.Distinct().GroupBy(link => new
        {
            link.Producer.Resource, link.Producer.Queue, link.Producer.Binding.View,
            link.Producer.Binding.Position, ReadPosition = link.Consumer.Binding.Position,
            Source = document.Stages.FirstOrDefault(s => FrameFlowPresentation.Contains(s, link.Producer)),
        });
        foreach (var group in groups)
        {
            var first = group.First();
            string resource = first.Producer.ResourceName ?? $"资源 #{first.Producer.Resource}";
            if (!showDetails)
            {
                stack.Children.Add(Text($"已核实交接 · {group.Key.Source?.Title ?? $"队列 {group.Key.Queue}"} → 本阶段 · {resource}"));
                continue;
            }
            stack.Children.Add(Text(resource, bold: true));
            foreach (var link in group)
            {
                string from = $"队列 {link.Producer.Queue} / Global ID {link.Producer.Global} / {link.Producer.Binding.Slot}";
                string to = $"队列 {link.Consumer.Queue} / Global ID {link.Consumer.Global} / {link.Consumer.Binding.Slot}";
                string range = link.Producer.Binding.View is { } view ? $" · Mip {view.Mip} / 切片 {view.Slice}" : "";
                string description = $"{from} → {to}{range}";
                stack.Children.Add(visit == null ? Text(description) : Button(description, "定位上游写入事件", () => visit(link), isLink: true));
            }
        }
    }

    internal void QueueViewportUpdate()
    {
        if (closed || InTopics || viewportQueued || !View.IsVisible) return;
        viewportQueued = true;
        _ = View.Dispatcher.InvokeAsync(() =>
        {
            viewportQueued = false;
            UpdateViewport();
        }, DispatcherPriority.Background);
    }

    private void UpdateViewport()
    {
        if (closed || InTopics || !View.IsVisible || GetCardViewport() is not { } viewport || !canvas.IsAncestorOf(viewport)) return;
        var bounds = new Rect(viewport.RenderSize);
        var visibleCanvas = new Rect(0, 0, canvas.ViewportWidth, canvas.ViewportHeight);
        bounds.Intersect(canvas.TransformToDescendant(viewport).TransformBounds(visibleCanvas));
        var stages = realized
            .Where(v => v.BoundRow != null && v.IsVisible && viewport.IsAncestorOf(v))
            .Select(v => (Stage: v, Bounds: BoundsOf(v)))
            .Where(v => v.Bounds.IntersectsWith(bounds))
            .OrderBy(v => v.Bounds.Top).ToArray();
        SyncDirectory(stages.FirstOrDefault(v => v.Bounds.Bottom > bounds.Top + 12).Stage?.BoundRow);
        visibleMedia = stages.SelectMany(v => v.Stage.Media)
            .Where(m => m.Element.IsVisible && viewport.IsAncestorOf(m.Element) && BoundsOf(m.Element).IntersectsWith(bounds))
            .ToLookup(m => m.Texture);
        if (requestedTexture is { } requested && !visibleMedia.Contains(requested)) visibleRequest?.Cancel();
        foreach (var group in visibleMedia)
        {
            var preview = previewCache.GetValueOrDefault(group.Key) ?? group.FirstOrDefault(m => m.Painted != null)?.Painted;
            if (preview != null)
                foreach (var media in group) Paint(media, preview);
        }
        LoadNextPreview();

        Rect BoundsOf(FrameworkElement element) =>
            element.TransformToAncestor(viewport).TransformBounds(new Rect(element.RenderSize));
    }

    private async void LoadNextPreview()
    {
        if (closed || InTopics || !View.IsVisible || !navigation.FlowDocumentActive || viewportQueued ||
            exportRequest != null || interactivePreviewRequests != 0 || visibleRequest != null ||
            diagram is not { } current || !navigation.IsCurrentFlow(current)) return;
        var pending = visibleMedia.FirstOrDefault(group => group.Any(m => m.Painted == null));
        if (pending == null) return;
        var texture = pending.Key;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(contextLifetime.Token);
        visibleRequest = request;
        requestedTexture = texture;
        foreach (var media in pending) media.Status.Text = "正在读取预览…";
        try
        {
            var answer = await GetPreview(current, texture, request.Token, background: true);
            if (!request.IsCancellationRequested && navigation.IsCurrentFlow(current))
            {
                Remember(texture, answer);
                foreach (var media in visibleMedia[texture]) Paint(media, answer);
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var media in pending)
                if (media.Painted == null) media.Status.Text = "等待预览";
        }
        finally
        {
            requestedTexture = null;
            visibleRequest = null;
            _ = View.Dispatcher.InvokeAsync(LoadNextPreview, DispatcherPriority.Background);
        }
    }

    private async Task<FrameFlowPreview> GetPreview(FrameFlowDocument current, FrameFlowTexture texture,
        CancellationToken token, bool background = false)
    {
        if (!background)
        {
            interactivePreviewRequests++;
            visibleRequest?.Cancel();
        }
        try
        {
            await previewGate.WaitAsync(token);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(18));
                try { return await navigation.ReadFlowPreview(current, texture, timeout.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
                { return new(null, "读取预览超时"); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { return new(null, FrameFlowText.Limit(ex.Message, 140)); }
            }
            finally { previewGate.Release(); }
        }
        finally
        {
            if (!background)
            {
                interactivePreviewRequests--;
                QueueViewportUpdate();
            }
        }
    }

    private void Remember(FrameFlowTexture texture, FrameFlowPreview result)
    {
        if (!previewCache.ContainsKey(texture)) previewOrder.Enqueue(texture);
        previewCache[texture] = result;
        while (previewOrder.Count > 48) previewCache.Remove(previewOrder.Dequeue());
    }

    private static void Paint(Media media, FrameFlowPreview preview)
    {
        if (ReferenceEquals(media.Painted, preview)) return;
        media.Painted = preview;
        media.Image.Source = preview.Image;
        media.Status.Text = preview.Status ?? "";
        media.Status.Visibility = preview.Image == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private static TextBlock Text(string value, double size = 12, bool bold = false) => new()
    {
        Text = value, TextWrapping = TextWrapping.Wrap, FontSize = size,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Margin = new(0, 2, 0, 2),
    };

    private static Button Button(string label, string hint, Action click, bool isLink = false, double fontSize = 14)
    {
        var button = OutputWorkbench.MakeButton(label, hint, click);
        if (isLink)
        {
            var text = Text(label, fontSize, bold: true);
            text.TextDecorations = TextDecorations.Underline;
            button.Content = text;
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.BorderThickness = new(0);
            button.Padding = new(0);
            button.Margin = new(0);
            button.Background = Brushes.Transparent;
            button.Cursor = Cursors.Hand;
        }
        return button;
    }
}
