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

internal sealed partial class OutputWorkbench
{
    private readonly PipelineView view;
    private readonly GpuCaptureScreenshotView screenshot;
    private readonly WrapPanel tabs = new() { Margin = new Thickness(5, 1, 5, 1) };
    private readonly TextureControls textureControls = new();
    private readonly List<PreviewTab> previewTabs = [];
    private readonly Border fixedCanvas = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock status = new() { Margin = new Thickness(8, 3, 8, 4), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock placeholderText = new() { Margin = new Thickness(16), TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Image shot = new() { Stretch = Stretch.Uniform, Margin = new Thickness(16, 12, 16, 4) };
    private readonly Border placeholder;
    private readonly DockPanel chrome = new();
    private readonly Button pin;
    private readonly Button pixelHistory;
    private readonly Button resourceHistory;
    private readonly Button start;
    private readonly DispatcherTimer timer;
    private readonly ContentControl historyContent = new();
    private readonly DockPanel history = new() { Visibility = Visibility.Collapsed, MinHeight = 120 };
    private readonly TextBlock historyTitle = new() { Margin = new Thickness(8, 4, 8, 4) };
    private Grid? root;
    private RowDefinition? historyRow;
    private GridSplitter? historySplitter;
    private PixelHistoryView? pixelView;
    private GpuResourceHistoryView? resourceView;
    private uint eventId = uint.MaxValue;
    private uint resourcesEvent = uint.MaxValue;
    private PipelineItem[] available = [];
    private PixGpuResourceSlot? followedSlot;
    private PixGpuResourceSlot? destinationSlot;
    private GoToTextureParameters? finalLocation;
    private PipelineItem? current;
    private bool atFinal = true;
    private bool finalPending = true;
    private bool analysisAttempted;
    private bool autoReplayBlocked;
    private bool waitingForOutput;
    private DispatcherOperation? statusRefresh;
    private bool closed;
    private bool searchedForPresent;
    private bool navigatingFinal;
    private string? failure;
    private PreviewTab? activeTab;

    private sealed class PreviewTab(PipelineItem item, uint? eventId, int modification, string? caption)
    {
        public PipelineItem Item { get; } = item;
        public uint? Event { get; } = eventId;
        public int Modification { get; } = modification;
        public string? Caption { get; set; } = caption;
        public GpuResourceView? Viewer { get; set; }
    }

    public TextureBrowser Browser { get; }
    public EventNavigation Navigation { get; }
    private GpuResourceView ActiveViewer => activeTab?.Viewer ?? view.ResourceViewer;
    private uint CanvasEvent => activeTab?.Event ?? eventId;

    public OutputWorkbench(PipelineView view)
    {
        this.view = view;
        ResearchHost.ConfigurePresentation(CapturePath);
        Navigation = new EventNavigation(view.Document);
        ShaderWorkspacePanel = new ShaderWorkbenchPanel(Navigation);
        Navigation.ShaderWorkspaceSelected += _ => ShowShaderWorkspace();
        Navigation.OpenFlowRequested += ShowFrameFlowAndConfirm;
        Navigation.ShareFlowEvidenceRequested += (diagram, stage, texture) =>
        {
            ShowChat();
            ((ChatPanel)ChatPane).AddFlowEvidence(diagram, stage, texture);
        };
        Navigation.OpenFlowTextureRequested += (item, evidence) =>
        {
            HideStudy();
            ActivatePane("输出（Output）");
            uint id = evidence.Fact.Global;
            if (evidence.Point is { } point)
                restoreTarget = new(CapturePath, id, id, evidence.Fact.Queue, "", new(evidence.Fact.Resource, evidence.Binding.Slot,
                    evidence.Name, evidence.Binding.Format), point.Mip, point.Slice, point.Depth, point.Sample,
                    view.Document.ModManager.ActiveMod?.ApplicationNumber ?? 0, "");
            ShowPreview(item, id, $"流程图 · {evidence.Name} · Global ID {id}");
        };
        Navigation.Flow.View.IsVisibleChanged += (_, _) => UpdateTimerVisibility();
        Navigation.Flow.View.Loaded += (_, _) => { if (!closed) timer?.Start(); };
        Navigation.FollowEventRequested += () => SelectTab(null);
        Browser = new TextureBrowser(view.Document, item =>
        {
            if (inspector?.Opened == true && TextureBrowser.IsImage(item)) OpenChannelCard(item);
            else Follow(item.ReferencePoint.EngineSlot);
        }, OpenPreviewTab, () => Follow(null));
        ConnectStudy();
        Browser.View.IsVisibleChanged += (_, _) => UpdateTimerVisibility();
        Navigation.EventView.IsVisibleChanged += (_, _) => UpdateTimerVisibility();
        Navigation.TimelineView.IsVisibleChanged += (_, _) => UpdateTimerVisibility();
        view.IsVisibleChanged += (_, _) => UpdateTimerVisibility();
        fixedCanvas.SetResourceReference(Border.BackgroundProperty, SystemColors.WindowBrushKey);
        Panel.SetZIndex(fixedCanvas, 18);
        screenshot = new GpuCaptureScreenshotView(view.Document);
        shot.SetBinding(Image.SourceProperty, new Binding(nameof(ScreenshotViewBase.PrimaryImage)) { Source = screenshot });

        var placeholderBody = new DockPanel();
        DockPanel.SetDock(placeholderText, Dock.Bottom);
        placeholderBody.Children.Add(placeholderText);
        placeholderBody.Children.Add(shot);
        placeholder = new Border { Child = placeholderBody, Background = SystemColors.WindowBrush, Visibility = Visibility.Collapsed };
        placeholder.SetResourceReference(Border.BackgroundProperty, SystemColors.WindowBrushKey);
        Panel.SetZIndex(placeholder, 20);

        var buttons = new WrapPanel { Margin = new Thickness(5, 3, 5, 0) };
        buttons.Children.Add(MakeButton("最终画面", "定位捕获截图对应的 Present", ShowFinal));
        start = MakeButton("开始回放", "在 PIX 当前选择的设备上开始回放", StartAnalysis);
        buttons.Children.Add(start);
        buttons.Children.Add(MakeButton("AI 对话", "打开当前捕获的 AI 对话面板", ShowChat));
        buttons.Children.Add(MakeButton("帧渲染流程图", "查看整帧阶段、回放纹理和资源交接", ShowFrameFlow));
        buttons.Children.Add(MakeButton("着色器工作区", "打开选中事件的 Shader", () =>
        {
            if (inspector?.Opened == true) { inspector.OpenShader(); return; }
            ShowShaderWorkspace();
            ShaderWorkspacePanel.OpenCurrent(current?.ReferencePoint.EngineSlot.Stage.Type.ToString().Replace("PIX_PIPELINE_STAGE_", "", StringComparison.Ordinal));
        }));
        Navigation.StartFlowReplay = () =>
        {
            if (IsReplayDeviceOccupied() || !GpuCaptureCommands.StartAnalysisCommand.CanExecute(false, view)) return false;
            StartAnalysis();
            return true;
        };
        pin = MakeButton("固定此刻", "以当前事件和槽位打开一个固定标签", Pin);
        buttons.Children.Add(pin);
        pixelHistory = MakeButton("像素历史", "先在输出纹理上选取一个像素", OpenPixelHistory);
        buttons.Children.Add(pixelHistory);
        resourceHistory = MakeButton("资源历史", "需要当前事件上已绑定的资源", OpenResourceHistory);
        buttons.Children.Add(resourceHistory);
        buttons.Children.Add(MakeButton("绑定", "展开当前事件的原生管线绑定", ToggleBindings));
        DockPanel.SetDock(buttons, Dock.Top);
        DockPanel.SetDock(tabs, Dock.Top);
        DockPanel.SetDock(textureControls.Bar, Dock.Top);
        chrome.Children.Add(buttons);
        chrome.Children.Add(tabs);
        chrome.Children.Add(textureControls.Bar);
        chrome.Children.Add(status);
        RebuildTabs();
        AutomationProperties.SetName(chrome, "画面调试工具栏");
        Panel.SetZIndex(chrome, 21);

        var historyHeader = new DockPanel();
        var dismiss = MakeButton("收起", "收起历史面板", HideHistory);
        DockPanel.SetDock(dismiss, Dock.Right);
        historyHeader.Children.Add(dismiss);
        historyHeader.Children.Add(historyTitle);
        DockPanel.SetDock(historyHeader, Dock.Top);
        history.Children.Add(historyHeader);
        history.Children.Add(historyContent);

        timer = new DispatcherTimer(DispatcherPriority.Background, view.Dispatcher) { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += OnTick;
        view.Loaded += OnLoaded;
        view.Unloaded += OnUnloaded;
        view.Closed += OnClosed;
        _ = StartResearchSession();
        flowDocuments = ChatDocuments;
        if (flowDocuments != null) flowDocuments.ActiveDocumentChanged += OnFlowDocumentChanged;
        if (view.IsLoaded)
            timer.Start();
        QueueStatusRefresh();
    }

    public void InstallTemplate()
    {
        var grid = FindTemplateGrid(view);
        if (grid == null || ReferenceEquals(grid, root))
            return;

        root?.Children.Remove(chrome);
        root?.Children.Remove(placeholder);
        root?.Children.Remove(fixedCanvas);
        root?.Children.Remove(studyOverlay);
        root?.Children.Remove(textureControls.Pixel);
        root?.Children.Remove(history);
        if (historySplitter != null)
            root?.Children.Remove(historySplitter);
        root = grid;

        if (grid.RowDefinitions.Count == 0)
            grid.RowDefinitions.Add(new RowDefinition());
        var originalRows = grid.RowDefinitions.Count;
        foreach (UIElement child in grid.Children)
            Grid.SetRow(child, Grid.GetRow(child) + 1);

        grid.RowDefinitions.Insert(0, new RowDefinition { Height = GridLength.Auto });
        var splitterRow = new RowDefinition { Height = GridLength.Auto };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(splitterRow);
        historyRow = new RowDefinition { Height = new GridLength(0) };
        grid.RowDefinitions.Add(historyRow);

        var columns = Math.Max(1, grid.ColumnDefinitions.Count);
        AddToGrid(chrome, 0);
        AddToGrid(fixedCanvas, 1);
        Grid.SetRowSpan(fixedCanvas, originalRows);
        AddToGrid(placeholder, 1);
        Grid.SetRowSpan(placeholder, originalRows);
        AddToGrid(studyOverlay, 1);
        Grid.SetRowSpan(studyOverlay, originalRows);
        historySplitter = new GridSplitter
        {
            Height = 5, HorizontalAlignment = HorizontalAlignment.Stretch,
            ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            Visibility = Visibility.Collapsed
        };
        AddToGrid(textureControls.Pixel, originalRows + 1);
        AddToGrid(historySplitter, originalRows + 2);
        AddToGrid(history, originalRows + 3);
        if (history.Visibility == Visibility.Visible)
            RevealHistory();

        void AddToGrid(UIElement child, int row)
        {
            Grid.SetRow(child, row);
            Grid.SetColumnSpan(child, columns);
            grid.Children.Add(child);
        }
    }

    public void SelectionChanged()
    {
        Navigation.SetSelection(view.Selection);
        var next = view.Selection?.EffectiveGpuId ?? uint.MaxValue;
        if (next == eventId && next != uint.MaxValue)
            return;

        textureControls.SaveAndClear();
        eventId = next;
        var selectedEvent = view.Document.GetEventData(view.Selection?.EngineContext)?.GetEvent(view.Selection?.CurrentEventIndex ?? -1);
        var initialSyncEvent = atFinal && finalPending && selectedEvent?.Name is ("Signal" or "Wait") &&
            view.Document.GetEventData(view.Selection?.EngineContext)?.GpuIdMap?.FirstGpuId == next;
        if (!navigatingFinal && !initialSyncEvent && (!atFinal || (next != uint.MaxValue && next != (uint?)finalLocation?.GpuId)))
        {
            finalPending = false;
            atFinal = false;
            destinationSlot = null;
        }
        ClearCurrentOutput();
        if (inspector?.Opened == true && activeTab?.Event == null) FollowStudyEvent(next);
        QueueStatusRefresh();
    }

    public void ResourcesReady(ActiveResourceListRequest request)
    {
        var requestId = (uint)request.GpuId;
        if (closed || view.Document.IsClosed || requestId != view.Selection?.EffectiveGpuId ||
            !ReferenceEquals(request.Document, view.Document))
            return;

        eventId = requestId;
        resourcesEvent = requestId;
        Navigation.ConfirmSelected(request);
        failure = request.Result.Failed ? request.Result.DetailedMessage : null;
        available = request.Result.Succeeded && request.PipelineResources != null
            ? request.PipelineResources.Items.Where(IsBound).ToArray()
            : [];
        PresentOutput();
    }

    public void NavigateToSlot(PixGpuResourceSlot slot)
    {
        if (activeTab != null && !navigatingFinal)
            return;
        textureControls.SaveAndClear();
        destinationSlot = slot;
        if (resourcesEvent == eventId && resourcesEvent != uint.MaxValue)
            PresentOutput();
    }

    internal void NavigatePixelHistory(uint gpuId, PixGpuResourceSlot slot, Tuple<ulong, uint>? pixel)
    {
        view.Selection.SelectGpuEvent(gpuId);
        view.SetPixelOnNextTexture(pixel);
        NavigateToSlot(slot);
    }

    public void BindingSelected(PixGpuResourceSlot slot)
    {
        if (activeTab != null || resourcesEvent == uint.MaxValue || resourcesEvent != eventId)
            return;

        textureControls.SaveAndClear();
        atFinal = false;
        destinationSlot = slot;
        PresentOutput(updateNativeViewer: false);
    }

    private void PresentOutput(bool updateNativeViewer = true)
    {
        var outputs = available.Where(item => OutputRank(item) < int.MaxValue)
            .OrderBy(OutputRank).ThenBy(item => item.ReferencePoint.EngineSlot.Space)
            .ThenBy(item => item.ReferencePoint.EngineSlot.Index).ToArray();
        bool dispatch = view.Document.GetEventData(view.Selection.EngineContext)?.GetEvent(view.Selection.CurrentEventIndex)?.Name
            ?.Contains("Dispatch", StringComparison.OrdinalIgnoreCase) == true;
        Browser.SetEvent(resourcesEvent, available, dispatch);
        if (activeTab is { Event: not null } frozen)
        {
            current = frozen.Item;
            Browser.MarkSlot(null);
            RefreshStatus();
            return;
        }

        current = FindSlot(destinationSlot);
        if (activeTab is { } tracked)
            current = available.FirstOrDefault(item => item.ReferencePoint.EngineDesc.Id == tracked.Item.ReferencePoint.EngineDesc.Id &&
                Helpers.AreSameGpuResourceSlot(item.ReferencePoint.EngineSlot, tracked.Item.ReferencePoint.EngineSlot))
                ?? available.FirstOrDefault(item => item.ReferencePoint.EngineDesc.Id == tracked.Item.ReferencePoint.EngineDesc.Id)
                ?? tracked.Item;
        else if (current == null)
        {
            if (atFinal)
                current = outputs.FirstOrDefault(item => item.ReferencePoint.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_BACKBUFFER);
            else if (followedSlot.HasValue)
                current = FindSlot(followedSlot);
            else
                current = dispatch ? outputs.FirstOrDefault(item => OutputRank(item) is 2 or 3) : outputs.FirstOrDefault();
        }

        waitingForOutput = current != null;
        if (updateNativeViewer)
        {
            Browser.CancelPreview();
            WorkbenchHooks.TrackResource(view.ResourceViewer, activeTab != null ? current : null);
            if (activeTab != null && current?.Resource is { } resource && !available.Contains(current))
                view.ResourceViewer.ShowResourceItem(resource, view.ViewState);
            else
                view.ResourceViewer.ShowSlot(current?.ReferencePoint.EngineSlot, view.ViewState);
        }

        Browser.MarkSlot(current != null && available.Contains(current) ? current.ReferencePoint.EngineSlot : followedSlot);
        RefreshStatus();

        PipelineItem? FindSlot(PixGpuResourceSlot? slot) => slot.HasValue
            ? available.FirstOrDefault(item => Helpers.AreSameGpuResourceSlot(item.ReferencePoint.EngineSlot, slot))
            : null;
    }

    private void RebuildTabs()
    {
        tabs.Children.Clear();
        if (previewTabs.Count == 0)
            return;
        tabs.Children.Add(MakeSlot("当前事件", "跟随当前事件或槽位", activeTab == null, () => SelectTab(null)));
        foreach (var tab in previewTabs)
        {
            var title = tab.Caption ?? $"{(tab.Event is { } frozen ? $"固定 · {frozen}" : "追踪")} · {TextureBrowser.Name(tab.Item)}";
            var button = MakeSlot(title, title, ReferenceEquals(tab, activeTab), () => SelectTab(tab));
            button.Content = new TextBlock { Text = title, MaxWidth = 200, TextTrimming = TextTrimming.CharacterEllipsis };
            AutomationProperties.SetName(button, title);
            var close = new MenuItem { Header = "关闭标签" };
            close.Click += async (_, _) =>
            {
                previewTabs.Remove(tab);
                if (ReferenceEquals(tab, activeTab)) SelectTab(null);
                else RebuildTabs();
                if (tab.Viewer != null) await tab.Viewer.Close();
            };
            button.ContextMenu = new ContextMenu();
            button.ContextMenu.Items.Add(close);
            tabs.Children.Add(button);
        }
    }

    private void OpenPreviewTab(PipelineItem item, bool fixedEvent)
    {
        if (item.Resource == null || resourcesEvent != eventId || !available.Contains(item))
            return;
        HideStudy();
        ShowPreview(item, fixedEvent ? eventId : null, null);
    }

    private void ShowPreview(PipelineItem item, uint? sourceEvent, string? caption)
    {
        var modification = view.Document.ModManager.ActiveMod?.ApplicationNumber ?? 0;
        var existing = previewTabs.FirstOrDefault(tab => tab.Event == sourceEvent && tab.Modification == modification && tab.Item.Resource?.EngineId == item.Resource.EngineId &&
            TextureBrowser.Format(tab.Item) == TextureBrowser.Format(item) &&
            (!sourceEvent.HasValue || Helpers.AreSameGpuResourceSlot(tab.Item.ReferencePoint.EngineSlot, item.ReferencePoint.EngineSlot)));
        if (existing == null)
        {
            existing = new PreviewTab(item, sourceEvent, modification, caption);
            previewTabs.Add(existing);
        }
        if (caption != null) existing.Caption = caption;
        if (ReferenceEquals(activeTab, existing)) RebuildTabs();
        else SelectTab(existing);
    }

    private void SelectTab(PreviewTab? tab)
    {
        if (ReferenceEquals(tab, activeTab))
            return;
        HideStudy();
        textureControls.SaveAndClear();
        Browser.CancelPreview();
        activeTab = tab;
        if (tab != null) atFinal = finalPending = false;
        destinationSlot = null;
        waitingForOutput = true;
        if (tab?.Event is { } frozen)
        {
            if (tab.Viewer == null)
            {
                var source = new ViewSource<GpuBaseDocument, GpuResourceView> { SelectionContextName = view.SelectionContextName };
                var pinned = new GpuResourceView(view.Document) { ServiceProvider = view.ServiceProvider, ViewSource = source };
                tab.Viewer = pinned;
                var modification = view.Selection.ActiveMod;
                void Load(object sender, RoutedEventArgs args)
                {
                    pinned.Loaded -= Load;
                    var item = tab.Item;
                    var reference = new GpuResourceView.CurrentResource(GpuResourceManager.GetInstance(view.Document), item.ReferencePoint.EngineSlot, item.Resource);
                    pinned.SetTransientContext(source, new object[] { reference, view.Document, modification, frozen, view.ViewState });
                }
                pinned.Loaded += Load;
            }
            fixedCanvas.Child = tab.Viewer;
            fixedCanvas.Visibility = Visibility.Visible;
            current = tab.Item;
        }
        else
        {
            fixedCanvas.Child = null;
            fixedCanvas.Visibility = Visibility.Collapsed;
            if (resourcesEvent == eventId && eventId != uint.MaxValue) PresentOutput();
        }
        RebuildTabs();
        RefreshStatus();
    }

    private void Follow(PixGpuResourceSlot? slot)
    {
        HideStudy();
        textureControls.SaveAndClear();
        atFinal = finalPending = false;
        followedSlot = slot;
        if (activeTab != null)
        {
            SelectTab(null);
            return;
        }
        destinationSlot = null;
        if (resourcesEvent == eventId && resourcesEvent != uint.MaxValue)
            PresentOutput();
    }

    private void ShowFinal()
    {
        HideStudy();
        textureControls.SaveAndClear();
        if (activeTab != null) SelectTab(null);
        atFinal = true;
        finalPending = true;
        destinationSlot = null;
        analysisAttempted = view.Document.AnalysisState != AnalysisState.NotRunning;
        if (eventId != (uint?)finalLocation?.GpuId)
            ClearCurrentOutput();
        RefreshStatus();
        TryShowFinal();
    }

    private void TryShowFinal()
    {
        if (!finalPending || !view.Document.IsAnalysisRunning || view.Selection == null)
            return;

        if (screenshot.CanGoToPresent)
            finalLocation = screenshot.Test_Params();
        else if (!searchedForPresent)
            FindUniquePresent();

        if (finalLocation is not { } location)
            return;
        if (location.GpuId == GpuId.Invalid)
            return;

        finalPending = false;
        navigatingFinal = true;
        try
        {
            view.Selection.SelectGpuEvent((uint)location.GpuId);
            NavigateToSlot(location.Slot);
        }
        finally
        {
            navigatingFinal = false;
        }
    }

    private void FindUniquePresent()
    {
        // This build's screenshot API supplies pixels without a Global ID. Use the event map only when the capture has a unique Present.
        var lists = view.Document.EngineContexts.Select(view.Document.GetEventData).Where(data => data?.GpuIdMap != null).ToArray();
        if (lists.Length == 0)
            return;

        searchedForPresent = true;
        var presents = lists.SelectMany(data => data!.FlatEventList.Where(IsPresent).Select(evt => (data, evt))).Take(2).ToArray();
        if (presents.Length != 1)
            return;

        var (events, present) = presents[0];
        var range = events!.GpuIdMap.EventIndexToGpuIdRange[present.Index];
        if (range.First < 0 || range.First != range.Last || view.Document.GpuWorkCollection[(uint)range.First] == null)
            return;

        finalLocation = new GoToTextureParameters
        {
            GpuId = (GpuId)range.First,
            Slot = new PixGpuResourceSlot
            {
                Stage = Helpers.GetDefaultPipelineStageForType(PixPipelineStageType.PIX_PIPELINE_STAGE_API_PARAMETERS),
                Binding = PixBufferBinding.PIX_BINDING_BACKBUFFER
            }
        };
    }

    private static bool IsPresent(DxEvent evt) => evt.IsApiCall && (evt.Name == "Present" || evt.Name == "Present1" ||
        evt.Name.StartsWith("Present(", StringComparison.Ordinal) || evt.Name.StartsWith("Present1(", StringComparison.Ordinal));

    private void ClearCurrentOutput()
    {
        resourcesEvent = uint.MaxValue;
        available = [];
        current = activeTab?.Event != null ? activeTab.Item : null;
        waitingForOutput = true;
        failure = null;
        Browser.SetEvent(uint.MaxValue, available, false);
    }

    private void OnTick(object? sender, EventArgs args)
    {
        if (closed || view.Document.IsClosed)
            return;
        if (!view.IsVisible)
        {
            if (Navigation.Flow.View.IsVisible || Browser.View.IsVisible ||
                Navigation.EventView.IsVisible || Navigation.TimelineView.IsVisible)
                Navigation.Tick(view.Selection, false);
            Browser.SetPreviewAllowed(Navigation.FlowDocumentActive && Browser.View.IsVisible &&
                !view.IsWorkInProgress && resourcesEvent == eventId);
            return;
        }

        if (atFinal && finalPending && !analysisAttempted && view.Document.AnalysisState == AnalysisState.NotRunning)
        {
            autoReplayBlocked = IsReplayDeviceOccupied();
            if (!autoReplayBlocked)
                StartAnalysis();
        }
        TryShowFinal();
        RefreshStatus();
        Navigation.Tick(view.Selection, !view.IsWorkInProgress && (!waitingForOutput || current == null));
        Browser.SetPreviewAllowed(Navigation.FlowDocumentActive && !view.IsWorkInProgress &&
            resourcesEvent == eventId && (current == null || !waitingForOutput));
    }

    private void StartAnalysis()
    {
        if (GpuCaptureCommands.StartAnalysisCommand.CanExecute(false, view))
        {
            analysisAttempted = true;
            GpuCaptureCommands.StartAnalysisCommand.Execute(false, view);
        }
    }

    private bool IsReplayDeviceOccupied()
    {
        var document = view.Document;
        var address = document.AnalysisDevice?.Address;
        if (address == null)
            return false;

        return document.IsTitleAttachedOnAnalysisDevice || PIX.Instance.DocumentManager.Documents.Any(candidate => candidate switch
        {
            GpuBaseDocument capture => capture != document && capture.AnalysisState != AnalysisState.NotRunning &&
                string.Equals(capture.ActiveAnalysisDevice?.Address, address, StringComparison.OrdinalIgnoreCase),
            ConnectionDocument { IsLiveDebugSessionActive: true, Identity: PCConnectionIdentity identity } =>
                string.Equals(identity.ConnectionAddress, address, StringComparison.OrdinalIgnoreCase),
            _ => false
        });
    }

    internal void OnTexturePresented(TextureViewer texture)
    {
        if (!closed && waitingForOutput && current != null && WorkbenchHooks.IsCurrentTexture(texture, CanvasEvent, current))
            QueueStatusRefresh();
    }

    private void QueueStatusRefresh()
    {
        if (closed || statusRefresh != null) return;
        statusRefresh = view.Dispatcher.InvokeAsync(() =>
        {
            statusRefresh = null;
            if (!closed && !view.Document.IsClosed) RefreshStatus();
        }, DispatcherPriority.Background);
    }

    private void RefreshStatus()
    {
        statusRefresh?.Abort();
        statusRefresh = null;
        var document = view.Document;
        var resourceViewer = ActiveViewer;
        var viewer = resourceViewer.CurrentViewer;
        var texture = viewer as TextureViewerCtrl;
        var textureView = texture?.TextureViewer;
        if (textureView != null) WorkbenchHooks.WatchTexture(textureView, this);
        var actual = texture?.Test_PipelineItem?.ReferencePoint;
        bool textureMatches = current != null && actual != null && actual.EngineDesc.ApiRef == current.ReferencePoint.EngineDesc.ApiRef &&
            Helpers.AreSameGpuResourceSlot(actual.EngineSlot, current.ReferencePoint.EngineSlot);
        var nativeTextureError = textureMatches && resourceViewer.GpuIdText == $"Global ID {CanvasEvent}" &&
            textureView is { IsUpdateInProgress: false, IsWorkInProgress: false, ErrorStatus.Hr.Failed: true } ? textureView.ErrorStatus : null;
        if (current != null && viewer != null)
        {
            waitingForOutput = resourceViewer.GpuIdText != $"Global ID {CanvasEvent}" || viewer.IsWorkInProgress ||
                (textureView != null && (textureView.IsUpdateInProgress || textureView.IsWorkInProgress ||
                    !textureMatches || (nativeTextureError == null && !WorkbenchHooks.IsCurrentTexture(textureView, CanvasEvent, current))));
        }

        var viewerError = viewer is GraphicsResourceErrorView ? viewer.NotificationMessage : nativeTextureError?.Description ?? nativeTextureError?.Hr.DetailedMessage;
        bool ready = current != null && !waitingForOutput && document.IsAnalysisRunning && viewerError == null;
        if (ready && textureView != null && inspector?.Opened != true)
        {
            var desc = current!.ReferencePoint.EngineDesc;
            ready = textureControls.Update(textureView, new(desc.Id, desc.FormatX), CanvasEvent);
            if (ready) RestoreChatSlice(textureView);
            waitingForOutput = !ready;
        }
        var text = ready ? textureView : null;
        if (inspector?.Opened == true) Navigation.SetResource(null, inspector.ActiveBinding);
        else Navigation.SetResource(ready ? current : null);
        pin.IsEnabled = ready && activeTab?.Event == null && current != null && available.Contains(current);
        pixelHistory.IsEnabled = text != null && TextureViewer.GeneratePixelHistoryCommand.CanExecute(text, resourceViewer);
        resourceHistory.IsEnabled = ready && current?.Resource != null;
        pixelHistory.ToolTip = text != null ? "先在纹理上选取一个像素" : "此处需要回放中的纹理输出";
        resourceHistory.ToolTip = document.IsAnalysisRunning ? "需要当前事件上已绑定的资源" : "PIX 回放就绪后可查询资源历史";
        start.Visibility = document.IsAnalysisRunning || document.AnalysisState == AnalysisState.Starting ? Visibility.Collapsed : Visibility.Visible;
        start.IsEnabled = GpuCaptureCommands.StartAnalysisCommand.CanExecute(false, view);
        if (inspector?.Opened == true)
        {
            pin.IsEnabled = pixelHistory.IsEnabled = resourceHistory.IsEnabled = false;
            textureControls.SetHidden();
            return;
        }

        var summary = activeTab?.Event is { } pinnedEvent ? $"固定 · 事件 {pinnedEvent}"
            : activeTab != null ? $"追踪 · 事件 {eventId}"
            : atFinal ? (eventId == uint.MaxValue ? "最终画面" : $"最终画面 · 事件 {eventId}")
            : eventId == uint.MaxValue ? "当前事件" : $"事件 {eventId}";
        if (ready)
        {
            var info = current!.ReferencePoint;
            var image = text?.SelectedImageDesc;
            var name = !string.IsNullOrWhiteSpace(info.ApiName) ? info.ApiName : current.Resource is { } bound ? $"资源 #{bound.EngineId}" : info.Caption;
            string details = image is { width: > 0, height: > 0 } desc
                ? $" · {desc.width} × {desc.height} · {((DXGI_FORMAT)text!.SelectedFormat.format.dxgiFormat).ToString().Replace("DXGI_FORMAT_", "")}"
                : string.Empty;
            SetStatus($"{summary} · {SlotName(info.EngineSlot)} · {name}{details}");
            placeholder.Visibility = Visibility.Collapsed;
            if (text == null) textureControls.SetHidden();
            return;
        }

        var message = GetPendingStatus(viewerError);
        bool showShot = atFinal && screenshot.PrimaryImage != null;
        if (atFinal && !showShot && document.IsOpenRequestComplete && screenshot.ImageStatus != "Requesting image data...")
            message = $"捕获截图不可用。{message}";
        shot.Visibility = showShot ? Visibility.Visible : Visibility.Collapsed;
        placeholderText.Text = showShot ? $"捕获截图  ·  {message}" : message;
        placeholder.Visibility = Visibility.Visible;
        SetStatus(showShot ? $"{summary} · 捕获截图 · {screenshot.ImageDimensions}" : $"{summary} · {message}");
    }

    private string GetPendingStatus(string? viewerError)
    {
        var document = view.Document;
        if (document.AnalysisState == AnalysisState.Starting)
            return "正在启动 PIX 回放…";
        if (!document.IsAnalysisRunning)
        {
            if (analysisAttempted)
                return "回放未运行。可用「开始回放」重试。";
            return autoReplayBlocked ? "回放设备正在使用。可用「开始回放」切换。" : "等待捕获和回放设备就绪…";
        }
        if ((failure ?? viewerError) is { Length: > 0 } error)
            return error;
        if (resourcesEvent == eventId && eventId != uint.MaxValue)
        {
            if (current != null)
                return "正在加载输出…";
            return followedSlot is { } slot ? $"{SlotName(slot)} 未绑定。" : "该事件没有可预览的输出。";
        }
        if (atFinal && finalPending && searchedForPresent && finalLocation == null)
            return "没有可定位的 Present。请选择事件来预览输出。";
        return eventId == uint.MaxValue ? "请选择一个事件。" : "正在读取事件输出…";
    }

    private void SetStatus(string value)
    {
        if (status.Text != value)
        {
            status.Text = value;
            status.ToolTip = value;
        }
    }

    private void Pin()
    {
        if (current != null && activeTab?.Event == null)
            OpenPreviewTab(current, true);
    }

    private void ToggleBindings()
    {
        if (view.Panels.OfType<PipelineListPanel>().FirstOrDefault() is { } panel)
            panel.IsOpen = !panel.IsOpen;
    }

    private async void OpenPixelHistory()
    {
        if (current?.Resource is not { } resource || ActiveViewer.CurrentViewer is not TextureViewerCtrl texture)
            return;
        var selected = texture.TextureViewer;
        if (!TextureViewer.GeneratePixelHistoryCommand.CanExecute(selected, ActiveViewer))
            return;

        var location = selected.SelectedPixelAdjusted.Location;
        var parameters = new PixOpGetPixelHistory
        {
            GpuResourceId = resource.EngineId, X = (uint)location.X, Y = (uint)location.Y, Z = (uint)selected.SelectedDepth,
            mipLevel = (uint)selected.SelectedMip, Slice = (uint)selected.SelectedArray, Sample = (uint)selected.SelectedSample
        };
        var previous = pixelView;
        var source = new ViewSource<GpuBaseDocument, PixelHistoryView> { SelectionContextName = view.SelectionContextName };
        pixelView = new PixelHistoryView(view.Document) { ServiceProvider = view.ServiceProvider, ViewSource = source };
        WorkbenchHooks.RegisterPixelHistory(pixelView, this);
        pixelView.SetTransientContext(source, new object[]
        {
            view.Document, parameters, (DXGI_FORMAT)selected.SelectedFormat.format.dxgiFormat,
            selected.Caption, selected.ImageHistogram.HistogramParameters.Channels
        });
        ShowHistory(pixelView, $"像素历史 · ({location.X}, {location.Y}) · 事件 {CanvasEvent}");
        if (previous != null)
            await previous.Close();
    }

    private void OpenResourceHistory()
    {
        if (current?.Resource is not { } resource)
            return;
        resourceView ??= new GpuResourceHistoryView(view.Document) { ServiceProvider = view.ServiceProvider, ViewSource = view.ViewSource };
        resourceView.SetTransientContext(view.ViewSource, resource);
        ShowHistory(resourceView, $"资源历史 · {current.ReferencePoint.Caption} · 事件 {CanvasEvent}");
    }

    private void ShowHistory(PixViewBase content, string title)
    {
        historyTitle.Text = title;
        historyContent.Content = content;
        RevealHistory();
    }

    private void RevealHistory()
    {
        if (historyRow == null || historySplitter == null)
            return;
        history.Visibility = Visibility.Visible;
        historySplitter.Visibility = Visibility.Visible;
        if (historyRow.Height.Value == 0)
            historyRow.Height = new GridLength(190);
    }

    private void HideHistory()
    {
        history.Visibility = Visibility.Collapsed;
        if (historySplitter != null)
            historySplitter.Visibility = Visibility.Collapsed;
        if (historyRow != null)
            historyRow.Height = new GridLength(0);
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        InstallTemplate();
        timer.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        UpdateTimerVisibility();
        Browser.CancelPreview();
    }

    private void UpdateTimerVisibility()
    {
        if (closed || timer == null) return;
        if (view.IsLoaded && view.IsVisible || Navigation.Flow.View.IsVisible || Browser.View.IsVisible ||
            Navigation.EventView.IsVisible || Navigation.TimelineView.IsVisible) timer.Start();
        else timer.Stop();
    }

    private async void OnClosed(object? sender, EventArgs args)
    {
        closed = true;
        inspector?.Dispose();
        flowWindow?.Close();
        if (flowDocuments != null) flowDocuments.ActiveDocumentChanged -= OnFlowDocumentChanged;
        chatWindow?.Close();
        chat?.Close();
        shaderWorkspaceWindow?.Close();
        ShaderWorkspacePanel.Close();
        timer.Stop();
        Navigation.Close();
        if (researchSession != null) await researchSession.DisposeAsync();
        Browser.CancelPreview();
        WorkbenchHooks.DetachBrowser(view.Document, this);
        view.Loaded -= OnLoaded;
        view.Unloaded -= OnUnloaded;
        view.Closed -= OnClosed;
        historyContent.Content = null;
        fixedCanvas.Child = null;
        foreach (var tab in previewTabs.ToArray())
            if (tab.Viewer != null) await tab.Viewer.Close();
        await screenshot.Close();
        if (pixelView != null)
            await pixelView.Close();
        if (resourceView != null)
            await resourceView.Close();
    }

    internal static Grid? FindTemplateGrid(DependencyObject element)
    {
        if (element is Grid grid)
            return grid;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
        {
            if (FindTemplateGrid(VisualTreeHelper.GetChild(element, index)) is { } found)
                return found;
        }
        return null;
    }

    internal static Button MakeButton(string label, string tooltip, Action onClick)
    {
        var button = new Button { Content = label, ToolTip = tooltip, Margin = new Thickness(2), Padding = new Thickness(7, 2, 7, 2) };
        ToolTipService.SetShowOnDisabled(button, true);
        button.Click += (_, _) => onClick();
        return button;
    }

    private static ToggleButton MakeSlot(string label, string tooltip, bool selected, Action onClick)
    {
        var button = new ToggleButton { Content = label, ToolTip = tooltip, IsChecked = selected, Margin = new Thickness(2), Padding = new Thickness(6, 1, 6, 1) };
        button.Click += (_, _) => onClick();
        return button;
    }

    private static bool IsBound(PipelineItem item) =>
        item.ReferencePoint.EngineRecord.Bound != 0 && item.ReferencePoint.EngineRecord.Hr >= 0;

    internal static int OutputRank(PipelineItem item) => item.ReferencePoint.EngineSlot.Binding switch
    {
        PixBufferBinding.PIX_BINDING_RTV or PixBufferBinding.PIX_BINDING_BACKBUFFER => 0,
        PixBufferBinding.PIX_BINDING_DEPTH => 1,
        PixBufferBinding.PIX_BINDING_UAV or PixBufferBinding.PIX_BINDING_UAV_FROM_DESCRIPTOR_HEAP =>
            item.ReferencePoint.EngineDesc.Type == PixGpuResourceType.PIX_GPU_RESOURCE_IMAGE ? 2 : 3,
        _ => int.MaxValue
    };

    private static string SlotName(PixGpuResourceSlot slot) => TextureBrowser.SlotName(slot);
}
