using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.PIX;

namespace FrameWorkbench;

internal sealed record FrameFlowTexture(PassFact Fact, SampleBinding Binding, PixTexturePoint? Point = null,
    string Channel = "rgba", string Range = "auto", string? Sha256 = null, string? Label = null, string? Description = null,
    string? Mapping = null, FrameFlowTexture? Before = null, long? Width = null, long? Height = null, int RendererVersion = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Presentation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FrameFlowChannel[]? Channels = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TextureViewRange? ReplayedView = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Observation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? VolumeDepth = null)
{
    public string Name => Label ?? Fact.ResourceName ?? $"资源 #{Fact.Resource}";
    public string Caption => $"Global ID {Fact.Global} · {Binding.Slot} · {Width ?? Binding.Width} × {Height ?? Binding.Height} · {Binding.Format}" +
        (Point is { } point ? $" · Mip {point.Mip} / 切片 {point.Slice} / 深度 {point.Depth} / 采样 {point.Sample}" : "");
}

internal sealed record FrameFlowStage(uint Queue, int First, uint FirstId, uint LastId, string Title, string Summary,
    string Caveat, string Confidence, int ActionCount, HashSet<uint> EventIds, FrameFlowTexture[] Textures, PassHandoff[] Inputs,
    bool FirstInQueue, int Last = 0, FlowAction[]? Proofs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Technical = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FrameFlowStep[]? Steps = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FrameFlowAlgorithm? Algorithm = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FlowLocalGap[]? LocalGaps = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FlowSampleComparison[]? Comparisons = null);

internal sealed record FrameFlowDocument(string Name, string? Hash, int Modification, int? ModId,
    int Covered, int Total, int CopyResolveCount, FrameFlowStage[] Stages, string? Title = null, string? Summary = null, string? OutlineHash = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Outcome = null)
{
    public const int Version = 2;
    public const int CurrentReviewVersion = 6;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ReviewDigest { get; init; }
    public FlowCardReview[]? CardReviews { get; init; }
    public int ReviewVersion { get; init; }
    public bool AnalysisComplete { get; init; }
    public bool IsInvestigating { get; init; }
    public FlowQueueAudit[]? NativeAudit { get; init; }
    public FlowMissingRange[] MissingRanges { get; init; } = [];
    public uint[] PendingQueues { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FrameFlowTexture[]? MediaDetails { get; init; }
    public bool SourceComplete => PendingQueues.Length == 0;
    public bool CoverageComplete => SourceComplete && Covered == Total && MissingRanges.Length == 0;
    [JsonIgnore] public string? PublishedMediaDirectory { get; init; }
    public string AnalysisStatus => IsInvestigating ? "分析中" : AnalysisComplete && ReviewVersion == CurrentReviewVersion
        ? "分析完成" : PublishedRevision != null ? "已发布 · 分析未完成" : "分析未完成";
    public string ReviewLabel => $"关键路径审阅 · {AnalysisStatus}" +
        (ReviewVersion < CurrentReviewVersion ? " · 旧图待复核" : Review is { Length: > 0 } gaps ? $" · {gaps.Length} 项待核实" : "");
    public string Coverage => $"{Stages.Length} 个阶段 · 覆盖 {Covered}/{Total} 个 GPU 动作" +
        (MissingRanges.Length > 0 ? $" · {MissingRanges.Length} 段未覆盖" : "") +
        (SourceComplete ? "" : $" · {PendingQueues.Length} 个队列待读取");
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PublishedRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FrameFlowReview[]? Review { get; init; }
    [JsonIgnore] public FrameFlowPresentation Presentation { get; init; } = FrameFlowPresentation.Empty;
}

internal sealed record FlowMissingRange(uint Queue, int First, int Last, int Count);

internal sealed record FrameFlowPublishReceipt(string FlowId, string RevisionId, string Title, int Stages, int TotalActions,
    bool Persisted, bool AnalysisComplete = false, int ReviewCount = 0, int CoveredActions = 0,
    bool SourceComplete = false, bool CoverageComplete = false, FlowMissingRange[]? MissingRanges = null,
    uint[]? PendingQueues = null, int Blockers = 0, string Storage = "session", bool WindowOpened = false,
    FrameFlowReview[]? Review = null)
{
    public string State => "published";
}

internal sealed record FrameFlowPreview(BitmapSource? Image, string? Status = null);

internal sealed partial class EventNavigation
{
    private FrameFlowPanel? flow;
    private FrameFlowDocument? flowDocument;
    internal bool FlowDocumentActive { get; private set; } = true;
    internal event Func<bool>? OpenFlowRequested;
    private bool RequestFlowWindow()
    {
        try { return OpenFlowRequested?.Invoke() == true; }
        catch (InvalidOperationException ex)
        {
            System.Diagnostics.Trace.TraceWarning("PIX 流程图面板: {0}", ex.Message);
            return false;
        }
    }
    internal event Action<PipelineItem, FrameFlowTexture>? OpenFlowTextureRequested;
    internal event Action<FrameFlowDocument, FrameFlowStage, FrameFlowTexture?>? ShareFlowEvidenceRequested;

    internal void ShareFlowEvidence(FrameFlowDocument diagram, FrameFlowStage stage, FrameFlowTexture? texture)
    {
        if (IsCurrentFlow(diagram)) ShareFlowEvidenceRequested?.Invoke(diagram, stage, texture);
    }

    internal async Task<byte[]?> ReadSharedFlowImage(FrameFlowDocument diagram, FrameFlowTexture texture)
    {
        var token = flowRequests.Token;
        RequireCurrent(diagram, token);
        if (texture.Sha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit)) return null;
        var bytes = await ReadVerifiedFlowMedia(MediaFile(hash, diagram.PublishedMediaDirectory), hash, token);
        RequireCurrent(diagram, token);
        return bytes;
    }

    internal FrameFlowPanel Flow
    {
        get
        {
            if (flow != null) return flow;
            var panel = flow = new FrameFlowPanel(this);
            panel.SetDocument(flowDocument);
            panel.SetRestoring(flowRestoring);
            return panel;
        }
    }

    internal bool FlowReplayReady => !closed && !document.IsClosed && document.IsAnalysisRunning;
    internal Func<bool>? StartFlowReplay { get; set; }
    internal event Action? FollowEventRequested;

    internal void FlowDocumentDeactivated()
    {
        FlowDocumentActive = false;
        InvalidateFlowRequests();
        flow?.CancelOperations();
    }

    internal void FlowDocumentActivated()
    {
        FlowDocumentActive = true;
        flow?.ResumeTopics();
        flow?.QueueViewportUpdate();
    }

    private static bool CompatibleViews(PassFact writer, PassFact reader)
    {
        if (writer.Resource != reader.Resource && (writer.NativeObject == 0 || writer.NativeObject != reader.NativeObject) ||
            writer.Binding.Role != "Output") return false;
        // A read/write target can consume the previous version (blend, depth test or UAV accumulation).
        // ValidateFlowLinks separately requires the reader's actual read at this precise slot.
        var output = writer.Binding;
        var input = reader.Binding;
        if (output.Kind == "Buffer" && input.Kind == "Buffer")
            return output.Bytes is { Length: > 0 } && input.Bytes is { Length: > 0 } && !Disjoint(output, input);
        if (output.Kind != "Texture" || input.Kind != "Texture" || output.View is not { } range ||
            input.View is not { } view || range.Samples != view.Samples || view.Mips == 0 || view.Slices == 0 ||
            range.Mips == 0 || range.Slices == 0 || Disjoint(output, input)) return false;
        var left = output.Format.Replace("DXGI_FORMAT_", "", StringComparison.Ordinal);
        var right = input.Format.Replace("DXGI_FORMAT_", "", StringComparison.Ordinal);
        if ((left is "R32_TYPELESS" or "D32_FLOAT" or "R32_FLOAT") && (right is "R32_TYPELESS" or "R32_FLOAT" or "D32_FLOAT")) return true;
        // Texture roles can reinterpret depth/stencil planes. Admit only formats with a single known plane.
        return left == right && (left.StartsWith("R32G", StringComparison.Ordinal) && !left.StartsWith("R32G8", StringComparison.Ordinal) ||
            left.StartsWith("R16", StringComparison.Ordinal) && !left.StartsWith("R16G8", StringComparison.Ordinal) ||
            left.StartsWith("R8", StringComparison.Ordinal) || left.StartsWith("B8G8R8", StringComparison.Ordinal) ||
            left.StartsWith("R10G10B10A2", StringComparison.Ordinal) || left.StartsWith("R11G11B10", StringComparison.Ordinal));
    }

    private Location? ExactFlowLocation(PassFact fact)
    {
        var context = contexts.FirstOrDefault(c => c.Id == fact.Queue);
        return context != null && GetData(context) is { } data && TryLocation(data, fact.Global, out var point) && point.Index == fact.Index
            ? point : null;
    }

    internal bool IsCurrentFlow(FrameFlowDocument diagram) => !closed && !document.IsClosed && ReferenceEquals(flowDocument, diagram) &&
        FlowBank() == (diagram.Modification, diagram.ModId);

    internal void GoToFlowStage(FrameFlowDocument diagram, FrameFlowStage stage)
    {
        if (!IsCurrentFlow(diagram)) return;
        if (diagram.Presentation.NavigationAction(stage) is { } action)
        {
            GoToFlowAction(diagram, action);
            return;
        }
        var context = contexts.FirstOrDefault(c => c.Id == stage.Queue);
        if (context == null || GetData(context)?.GetEvent(stage.First) == null) return;
        FollowEventRequested?.Invoke();
        GoTo(new(context, stage.First, stage.FirstId == uint.MaxValue ? null : stage.FirstId));
    }

    internal void GoToFlowReview(FrameFlowDocument diagram, FrameFlowReview finding)
    {
        if (!IsCurrentFlow(diagram)) return;
        var context = contexts.FirstOrDefault(c => c.Id == finding.Queue);
        if (context == null || GetData(context) is not { } data || data.GetEvent(finding.Index) == null) return;
        FollowEventRequested?.Invoke();
        GoTo(new(context, finding.Index, TreeFor(context).NativeIds(finding.Index)?.First));
    }

    internal void GoToFlowFact(FrameFlowDocument diagram, PassFact fact)
    {
        if (!IsCurrentFlow(diagram) || ExactFlowLocation(fact) is not { } point) return;
        FollowEventRequested?.Invoke();
        GoTo(point);
    }

    internal void GoToFlowAction(FrameFlowDocument diagram, FlowAction action)
    {
        if (!IsCurrentFlow(diagram)) return;
        var context = contexts.FirstOrDefault(c => c.Id == action.Queue);
        if (context == null || GetData(context)?.GetEvent(action.Index) == null) return;
        FollowEventRequested?.Invoke();
        GoTo(new(context, action.Index, action.ReplayGlobalId ?? action.GlobalId));
    }

    internal async Task OpenFlowTexture(FrameFlowDocument diagram, FrameFlowTexture texture, CancellationToken token)
    {
        if (!IsCurrentFlow(diagram) || ExactFlowLocation(texture.Fact) is not { } point) return;
        if (!FlowReplayReady)
        {
            GoToFlowFact(diagram, texture.Fact);
            if (document.AnalysisState == AnalysisState.NotRunning && StartFlowReplay?.Invoke() != true)
                throw new IOException("已定位事件。请在 PIX 中开始回放后打开纹理。");
            while (!FlowReplayReady)
            {
                if (!IsCurrentFlow(diagram)) return;
                await Task.Delay(150, token);
            }
        }
        var item = await ResolveFlowTexture(diagram, texture, token);
        if (!IsCurrentFlow(diagram)) return;
        GoTo(point);
        OpenFlowTextureRequested?.Invoke(item, texture);
    }

    internal async Task<FrameFlowPreview> ReadFlowPreview(FrameFlowDocument diagram, FrameFlowTexture texture, CancellationToken token)
    {
        RequireCurrent(diagram, token);
        if (texture.Sha256 == null)
            texture = (diagram.MediaDetails ?? []).FirstOrDefault(t => Same(t.Fact, texture.Fact) && t.Point == texture.Point &&
                t.Channel == texture.Channel && t.Range == texture.Range) ?? texture;
        string? provedPath = texture.Sha256 is { Length: 64 } hash && hash.All(Uri.IsHexDigit) ?
            MediaFile(hash, diagram.PublishedMediaDirectory) : null;
        string? imagePath = diagram.Hash == null || diagram.Modification != 0 ? null : Path.Combine(FrameFlowRoot, "Thumbnails", diagram.Hash,
            FrameFlowText.Hash(JsonSerializer.Serialize(new { Version = FrameFlowDocument.Version, texture.Fact.Queue, texture.Fact.Index,
                texture.Fact.Global, texture.Fact.Resource, texture.Binding, texture.Point, texture.Channel, texture.Range,
                texture.RendererVersion, Style = 3 }, FrameFlowText.Json)) + ".png");
        if (provedPath != null || imagePath != null)
        {
            var cached = await Task.Run(() => provedPath != null
                ? ReadCachedPreview(provedPath, texture.Sha256, texture, token)
                : ReadCachedPreview(imagePath, null, texture, token), token);
            RequireCurrent(diagram, token);
            if (cached != null) return new(cached);
        }
        if (!FlowReplayReady) return new(null, "等待 PIX 回放");
        var item = await ResolveFlowTexture(diagram, texture, token);
        var replay = await ReadTexture(texture.Fact.Global, item, texture.Point ?? new(0, 0, 0, 0, 0, 0), token);
        RequireCurrent(diagram, token);
        if (TextureBrowser.TextureReplay.RenderEvidence(replay, 640, 384, texture.Channel, texture.Range, out _,
                legacySrgb: texture.RendererVersion is > 0 and < 4) is not BitmapSource bitmap)
            return new(null, "PIX 无法生成此纹理的预览");
        if (imagePath != null)
        {
            try
            {
                await Task.Run(async () =>
                {
                    var bytes = ChatAnnotation.Encode(bitmap);
                    await WriteFlowAtomic(imagePath, bytes, token).ConfigureAwait(false);
                }, token);
                RequireCurrent(diagram, token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Trace.TraceWarning("PIX 流程图缩略图缓存: {0}", ex.Message); }
        }
        return new(bitmap);
    }

    private static async Task<BitmapSource?> ReadCachedPreview(string? path, string? hash,
        FrameFlowTexture texture, CancellationToken token)
    {
        if (path == null) return null;
        try
        {
            byte[]? bytes = hash != null
                ? await ReadVerifiedFlowMedia(path, hash, token).ConfigureAwait(false)
                : new FileInfo(path) is { Exists: true, Length: > 0 and <= 8 * 1024 * 1024 }
                    ? await File.ReadAllBytesAsync(path, token).ConfigureAwait(false) : null;
            if (bytes == null) return null;
            token.ThrowIfCancellationRequested();
            return hash == null ? ChatAnnotation.Decode(bytes) : DecodeFlowMedia(texture, bytes);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or
            UnauthorizedAccessException or FormatException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Trace.TraceWarning("PIX 流程图缩略图缓存: {0}", ex.Message);
            return null;
        }
    }

    private static BitmapSource DecodeFlowMedia(FrameFlowTexture texture, byte[] bytes)
    {
        var source = ChatAnnotation.Decode(bytes);
        return texture.RendererVersion == 0 && texture.Channel is "depth" or "r" or "g" or "b"
            ? TextureBrowser.TextureReplay.GrayChannel(source, texture.Channel) : source;
    }

    private void RequireCurrent(FrameFlowDocument diagram, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsCurrentFlow(diagram)) throw new OperationCanceledException("捕获或回放版本已变化。");
    }

    private async Task<PipelineItem> ResolveFlowTexture(FrameFlowDocument diagram, FrameFlowTexture texture, CancellationToken token)
    {
        RequireCurrent(diagram, token);
        if (ExactFlowLocation(texture.Fact) == null) throw new IOException("当前捕获无法定位该纹理的原生事件。");
        var result = await GpuResourceManager.GetInstance(document).GetPipelineResourcesAsync(texture.Fact.Global).WaitAsync(token);
        RequireCurrent(diagram, token);
        var matches = result?.Hr.Succeeded == true ? result.Items.Where(i => i.ReferencePoint.EngineRecord.Bound != 0 &&
            i.ReferencePoint.EngineRecord.Hr >= 0 && i.Resource?.EngineId == texture.Fact.Resource && TextureBrowser.IsImage(i) &&
            texture.Binding.Matches(i)).Take(2).ToArray() : [];
        return matches.Length == 1 ? matches[0] : throw new IOException("当前回放无法唯一匹配该纹理绑定。");
    }
}

internal sealed partial class OutputWorkbench
{
    private Window? flowWindow;
    private readonly IDocumentManager? flowDocuments;
    internal bool FlowFloating => flowWindow != null;

    private void OnFlowDocumentChanged(object? sender, ActiveDocumentChangedEventArgs change)
    {
        if (closed) return;
        if (OwnsChatDocument(change.NewDocument))
        {
            Navigation.FlowDocumentActivated();
            inspector?.Resume();
        }
        else if (OwnsChatDocument(change.OldDocument))
        {
            inspector?.Pause();
            Navigation.FlowDocumentDeactivated();
            Browser.CancelPreview();
        }
    }

    private void ShowFrameFlow() => ShowFrameFlowAndConfirm();

    private bool ShowFrameFlowAndConfirm()
    {
        if (closed) return false;
        if (flowWindow != null) { flowWindow.Activate(); return flowWindow.IsVisible; }
        if (ActivatePane("帧渲染流程图")) return true;
        var panel = Navigation.Flow.View;
        if (panel.Parent is Border holder) holder.Child = null;
        var window = flowWindow = new Window
        {
            Title = "帧渲染流程图", Owner = Window.GetWindow(view), Width = 960, Height = 760, Content = panel,
        };
        window.Closed += (_, _) => { window.Content = null; flowWindow = null; };
        window.Show();
        return window.IsVisible;
    }

    private bool ActivatePane(string title)
    {
        // Switching to a tab can unload both Output and Flow. Use the other panes
        // of this capture to reach the same dock before opening another window.
        foreach (var start in new DependencyObject[] { view, Navigation.Flow.View, ShaderWorkspacePanel,
            Browser.View, Navigation.EventView, Navigation.TimelineView })
            for (DependencyObject? parent = start; parent != null; parent = VisualTreeHelper.GetParent(parent))
                if (parent is Microsoft.PIX.Docking.PixDockingManager dock && dock.ContentElements.FirstOrDefault(p =>
                        p.Title == title || p.Content is PixViewFrame frame && frame.ViewSource?.Title == title) is { } pane)
                {
                    pane.IsSelected = true;
                    pane.IsActive = true;
                    return true;
                }
        return false;
    }
}
