using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using Microsoft.PIX;

namespace FrameWorkbench;

internal static class FrameFlowText
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static string Limit(string value, int length) => value.Length <= length ? value : value[..length];
    internal static string Hash(string value) => ChatStore.Hash(Encoding.UTF8.GetBytes(value));
}

internal sealed record PassFact(uint Queue, int Index, uint Global, ulong Resource, string ResourceName, SampleBinding Binding, ulong NativeObject = 0);
internal sealed record PassHandoff(PassFact Producer, PassFact Consumer, TextureViewRange? Subresources = null, BufferViewRange? Bytes = null);
internal sealed record FlowAction(uint Queue, int Index, uint? GlobalId, uint? LastGlobalId, uint? ReplayGlobalId,
    string Kind, string Name, string Marker,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    uint[]? AliasIds = null);
internal sealed record FlowCandidate(uint Queue, int FirstIndex, int LastIndex, int Count, string Name,
    FlowAction First, FlowAction Last, string? AttachmentBinding = null, string? Pipeline = null, int? AttachmentRow = null, string? RootUavs = null);
internal sealed record FlowInventory(string Id, string OutlineHash, FlowAction[] Actions, FlowCandidate[] Candidates, uint[] PendingQueues, FlowQueueAudit[]? Audit = null,
    FlowAction[]? LegacyActions = null, string? LegacyHash = null);
internal sealed record FlowRange(uint Queue, int FirstIndex, int LastIndex, string Title, string Summary,
    string? Gap, int[] Evidence, FlowMediaProposal[]? Images, string? Technical = null,
    FlowStepProposal[]? Steps = null, FlowAlgorithmProposal? Algorithm = null, FlowLocalGap[]? LocalGaps = null, FlowSampleComparison[]? Comparisons = null);
internal sealed record FlowMediaProposal(string EvidenceId, string? Title, string? Description, string? CompareWith,
    string? Presentation = null, FrameFlowChannel[]? Channels = null);
internal sealed record FlowLinkProposal(uint FromQueue, int FromIndex, uint ToQueue, int ToIndex, string ResourceId, string? ToResourceId = null);
internal sealed record FlowProposal(string Title, string Summary, FlowRange[] Stages, FlowLinkProposal[]? Links, string? Outcome = null);

internal sealed partial class EventNavigation
{
    private static readonly string FrameFlowRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PixFrameWorkbench", "FrameFlows", "v2");
    private readonly CancellationTokenSource flowLifetime = new();
    private CancellationTokenSource flowRequests = new();
    private readonly Dictionary<string, FrameFlowDraft> flowDrafts = [];
    private int flowEpoch;
    private int publishedGeneration;
    private bool flowRestored, flowRestoring;
    private string? captureStamp;
    private Task<string>? captureHashTask;

    private sealed class FrameFlowDraft(ChatTarget target, FlowInventory inventory, int modification, int? modId, int generation)
    {
        public ChatTarget Target { get; } = target;
        public FlowInventory Inventory { get; } = inventory;
        public int Modification { get; } = modification;
        public int? ModId { get; } = modId;
        public int BaseGeneration { get; set; } = generation;
        public int? CommittedGeneration { get; set; }
        public Dictionary<(uint Queue, int Index), PassFact[]> Bindings { get; } = [];
        public Dictionary<ulong, Usage[]> History { get; } = [];
        public Dictionary<PassFact, FlowPixelWrite> PixelWrites { get; } = [];
        public Dictionary<PassFact, string> BufferSamples { get; } = [];
        public HashSet<FlowTexel> Texels { get; } = [];
        public HashSet<PassFact> ProbedPixels { get; } = [];
        public Dictionary<string, FrameFlowTexture> Media { get; } = [];
        public HashSet<(uint Queue, int Index)> Shaders { get; } = [];
        public Dictionary<(uint Queue, int Index, string Stage, string Representation), FlowShaderText> ShaderText { get; } = [];
        public Dictionary<(uint Queue, int Index, string Stage, string Representation), FlowShaderFile> ShaderFiles { get; } = [];
        public HashSet<string> StoredShaders { get; } = [];
        public HashSet<int> ReadCards { get; } = [];
        public HashSet<(int Ordinal, string Hash)> ReadImages { get; } = [];
        public Dictionary<int, FlowCardReview> CardReviews { get; } = [];
        public bool Reanalysis { get; init; }
        public string? Revision { get; set; }
        public FrameFlowDocument? Validated { get; set; }
        public FlowProposal? Proposal { get; set; }
        public string? CaptureHash { get; set; }
        public bool InvestigationEnded { get; set; }
        public FlowValidation? Validation { get; set; }
    }

    private (int Number, int? Id) FlowBank()
    {
        var mod = document.ModManager.ActiveMod;
        int number = mod?.ApplicationNumber ?? 0;
        return (number, number == 0 ? null : mod?.Id);
    }

    private void InvalidateFlowRequests()
    {
        flowEpoch++;
        flowDrafts.Clear();
        checkpointOwner = null;
        flowRequests.Cancel();
        flowRequests.Dispose();
        flowRequests = new();
    }

    private void InvalidateFrameFlow()
    {
        InvalidateFlowRequests();
        flowRestored = false;
        flowDocument = null;
        lastCompleteFlow = latestPublishedFlow = latestPartialFlow = null;
        flow?.SetDocument(null);
        flow?.SetFlowStatus("已切换回放版本");
    }

    private JsonObject OpenPublishedFlow()
    {
        if (latestPublishedFlow is { } published && !ReferenceEquals(flowDocument, published)) InstallFlow(published);
        bool opened = RequestFlowWindow();
        return new() { ["state"] = opened ? "opened" : "unavailable", ["hasDiagram"] = flowDocument != null, ["windowOpened"] = opened };
    }

    internal void OpenChatPublishedFlow(FrameFlowPublishReceipt receipt)
    {
        var diagram = new[] { flowDocument, latestPublishedFlow, lastCompleteFlow }
            .FirstOrDefault(d => d?.PublishedRevision == receipt.RevisionId && (d.Modification, d.ModId) == FlowBank());
        if (diagram == null || closed || document.IsClosed)
            throw new IOException("当前回放未加载这版流程图。请检查捕获、回放版本和帧渲染流程图标签页。");
        if (!ReferenceEquals(flowDocument, diagram)) InstallFlow(diagram);
        if (!RequestFlowWindow()) throw new IOException("PIX 未能打开流程图面板。");
    }

    private FrameFlowDraft? ResumableDraft(ChatTurn turn, string id) =>
        flowDrafts.TryGetValue(id, out var draft) && draft.Target == turn.Target &&
        (draft.Modification, draft.ModId) == FlowBank() && draft.BaseGeneration == publishedGeneration &&
        draft.Inventory.PendingQueues.Length == 0 ? draft : null;

    internal string? ResumeFrameFlow(ChatTurn turn)
    {
        if (turn.FrameFlowRetryFrom is not { } source || ResumableDraft(turn, source) is not { } previous)
            return null;
        var draft = new FrameFlowDraft(turn.Target, previous.Inventory, previous.Modification, previous.ModId, previous.BaseGeneration)
        {
            Validated = previous.Validated,
            Revision = previous.Revision,
            Reanalysis = previous.Reanalysis,
            Proposal = previous.Proposal,
            CaptureHash = previous.CaptureHash,
        };
        foreach (var (key, binding) in previous.Bindings) draft.Bindings.Add(key, binding);
        foreach (var (key, usage) in previous.History) draft.History.Add(key, usage);
        foreach (var (key, write) in previous.PixelWrites) draft.PixelWrites.Add(key, write);
        foreach (var (key, bytes) in previous.BufferSamples) draft.BufferSamples.Add(key, bytes);
        draft.Texels.UnionWith(previous.Texels);
        foreach (var (key, media) in previous.Media) draft.Media.Add(key, media);
        draft.Shaders.UnionWith(previous.Shaders);
        draft.ReadCards.UnionWith(previous.ReadCards);
        draft.ReadImages.UnionWith(previous.ReadImages);
        foreach (var (ordinal, review) in previous.CardReviews) draft.CardReviews.Add(ordinal, review);
        foreach (var (key, listing) in previous.ShaderText) draft.ShaderText.Add(key, listing);
        foreach (var (key, file) in previous.ShaderFiles) draft.ShaderFiles.Add(key, file);
        draft.StoredShaders.UnionWith(previous.StoredShaders);
        SaveFlowDraft(turn, draft);
        PreviewFlowDraft(draft);
        return DescribeFlowDraft(draft, reused: true).ToJsonString();
    }

    private void SaveFlowDraft(ChatTurn turn, FrameFlowDraft draft)
    {
        if (!ReferenceEquals(checkpointOwner, draft)) checkpointOwner?.Validation?.Cancel();
        if (flowDrafts.Count >= 8 && !flowDrafts.ContainsKey(turn.Id)) flowDrafts.Remove(flowDrafts.Keys.First());
        flowDrafts[turn.Id] = draft;
        checkpointOwner = draft;
    }

    private async Task<JsonNode> PreparePublishedFlow(ChatTurn turn, bool reanalyze, CancellationToken token)
    {
        if (ResumableDraft(turn, turn.Id) is { } prepared &&
            (!reanalyze || prepared.Reanalysis || prepared.Validation?.Running == true))
            return DescribeFlowDraft(prepared, reused: true);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, flowRequests.Token);
        var bank = FlowBank();
        var hashTask = bank.Number == 0 ? CaptureDigest(linked.Token) : Task.FromResult<string?>(null);
        var inventory = await ReadFlowInventory(linked.Token);
        linked.Token.ThrowIfCancellationRequested();
        if (bank != FlowBank()) throw new InvalidOperationException("回放版本已切换。");
        string? hash = await hashTask;
        var draft = new FrameFlowDraft(turn.Target, inventory, bank.Number, bank.Id, publishedGeneration)
        { Reanalysis = reanalyze, CaptureHash = hash };
        if (inventory.PendingQueues.Length == 0) await RestoreFlowCheckpoint(draft, linked.Token);
        linked.Token.ThrowIfCancellationRequested();
        if (bank != FlowBank()) throw new InvalidOperationException("回放版本已切换。");
        SaveFlowDraft(turn, draft);
        await SaveFlowCheckpoint(draft, linked.Token);
        PreviewFlowDraft(draft);
        return DescribeFlowDraft(draft, reused: draft.Bindings.Count > 0 || draft.Media.Count > 0);
    }

    internal (string? Resume, string Blocker) FlowContinuation(ChatTurn turn, string? key = null)
    {
        if (ResumableDraft(turn, turn.Id) is not { } d) return (null, "捕获或队列清单尚未就绪。");
        var review = d.Validated?.Review?.Where(r => r.Blocking).ToArray() ?? [];
        var item = review.FirstOrDefault(r => r.Key == key) ?? review.FirstOrDefault();
        return (DescribeFlowDraft(d, true).ToJsonString(), item != null ? $"{item.Key} · {item.Message} {item.NextAction}" :
            d.Validation is { Running: true } validation ? validation.Status :
            d.Validation?.Error is { } error ? error :
            (d.Validated == null ? "等待校验阶段提案。" : "等待逐卡审阅或发布。"));
    }

    private JsonNode DescribeFlowDraft(FrameFlowDraft draft, bool reused)
    {
        var inventory = draft.Inventory;
        return JsonSerializer.SerializeToNode(new
        {
            flowId = inventory.Id, outlineHash = inventory.OutlineHash, totalActions = inventory.Actions.Length,
            candidateCount = inventory.Candidates.Length, queues = inventory.Actions.Select(a => a.Queue).Distinct(),
            exactReplayActions = inventory.Actions.Count(a => a.ReplayGlobalId.HasValue), replayReady = FlowReplayReady,
            sourceComplete = inventory.PendingQueues.Length == 0, pendingQueues = inventory.PendingQueues,
            hasPublishedBaseline = lastCompleteFlow != null || latestPartialFlow?.PublishedRevision != null,
            reused, evidenceCount = draft.Media.Count, inspectedEvents = draft.Bindings.Count, revisionId = draft.Revision,
            analysisComplete = draft.Validated?.AnalysisComplete == true, reviewCount = draft.Validated?.Review?.Length,
            blockers = draft.Validated?.Review?.Count(r => r.Blocking), localGaps = draft.Validated?.Review?.Count(r => !r.Blocking),
            needsCurrentValidation = draft.Validated?.ReviewVersion != FrameFlowDocument.CurrentReviewVersion,
            reanalysis = draft.Reanalysis, pendingValidation = draft.Proposal != null && draft.Validated == null,
            validationRunning = draft.Validation?.Running == true,
            nativeAudit = inventory.Audit?.Select(q => new { q.Queue, q.NativeRows, q.PreviousCount, q.AuditedCount,
                q.IndirectParents, q.IndirectChildren, added = q.Added.Length, removed = q.Removed.Length }),
            next = draft.Validation?.Running == true ? "validation" :
                draft.Validated?.AnalysisComplete == true ? "pix_publish_frame_render_flow" : "pix_get_frame_render_flow",
        }, FrameFlowText.Json)!;
    }

    private async Task<FlowInventory> ReadFlowInventory(CancellationToken token)
    {
        var active = document.EngineContexts.Where(c => c.IsGpuContext()).ToArray();
        var queues = active.Select(GetData).OfType<EventData>().ToArray();
        var pending = active.Where(c => GetData(c) == null).Select(c => c.Id).ToArray();
        if (queues.Length == 0) throw new InvalidOperationException("PIX 的 GPU 事件树正在准备，请稍后重试。");
        var actions = new List<FlowAction>();
        var legacy = new List<FlowAction>();
        var state = new Dictionary<(uint, int), FlowNativeState>();
        var audit = new List<FlowQueueAudit>();
        foreach (var data in queues)
        {
            var tree = TreeFor(data.EngineContext);
            var mappedIds = data.GpuIdMap.GpuIdToEventIndex.Where(p => p.Key != uint.MaxValue).ToLookup(p => p.Value, p => p.Key);
            int visited = 0;
            await Visit(tree.Roots, "");
            var original = actions.Where(a => a.Queue == data.EngineContext.Id).ToArray();
            legacy.AddRange(original);
            var result = await AuditFlowQueue(data, tree, original, token);
            audit.Add(result.Audit);
            var removed = result.Audit.Removed.Select(a => a.Index).ToHashSet();
            if (removed.Count > 0)
                actions.RemoveAll(a => a.Queue == data.EngineContext.Id && removed.Contains(a.Index));
            actions.AddRange(result.Added);
            foreach (var (index, native) in result.State) state[(data.EngineContext.Id, index)] = native;
            if (!tree.Matches(data) || !ReferenceEquals(data, GetData(data.EngineContext)))
                throw new InvalidOperationException("PIX 事件树在准备期间发生变化。");

            async Task Visit(IEnumerable<FrameEvents.Node> nodes, string marker)
            {
                foreach (var node in nodes)
                {
                    token.ThrowIfCancellationRequested();
                    if (++visited % 2048 == 0) await Dispatcher.Yield(DispatcherPriority.Background);
                    if (node.IsGroup)
                    {
                        bool scope = node.Kind == FrameEvents.Kind.ExplicitPass || node.Kind == FrameEvents.Kind.Marker && !node.IsStructural;
                        var label = node.Name.Replace("<deprecated - use pix3.h instead> ", "", StringComparison.Ordinal);
                        await Visit(node.Children, scope ? FrameFlowText.Limit(marker.Length == 0 ? label : marker + " / " + label, 240) : marker);
                        continue;
                    }
                    if (node.Index is not int row || data.GetEvent(row) is not { } evt) continue;
                    string api = FrameEvents.Api(evt.Name);
                    string? kind = node.IsAction ? node.Kind.ToString() :
                        api.StartsWith("Copy", StringComparison.Ordinal) && api is not ("CopyDescriptors" or "CopyDescriptorsSimple") ? "Copy" :
                        api.StartsWith("Resolve", StringComparison.Ordinal) ? "Resolve" : null;
                    if (kind == null) continue;
                    var explicitIds = tree.NativeIds(row);
                    FrameEvents.Bounds? within = FrameEvents.TryBounds(data, row, out var bounds) ? bounds : explicitIds;
                    uint? replay = explicitIds is { } mapped && Resolve(mapped.First) is { } loc &&
                        loc.Context.Id == data.EngineContext.Id && loc.Index == row ? mapped.First : null;
                    actions.Add(new(data.EngineContext.Id, row, within?.First, within?.Last, replay, kind,
                        FrameFlowText.Limit(node.Name, 180), marker, mappedIds[row].Order().ToArray()));
                }
            }
        }
        var ordered = actions.DistinctBy(a => (a.Queue, a.Index)).OrderBy(a => a.Queue).ThenBy(a => a.Index).ToArray();
        if (ordered.Length == 0) throw new InvalidOperationException("捕获中尚未找到 GPU 动作。");
        var candidates = new List<FlowCandidate>();
        foreach (var action in ordered)
        {
            var native = state.GetValueOrDefault((action.Queue, action.Index));
            string label = action.Marker.Length > 0 && action.Kind != "Present" ? action.Marker : action.Kind;
            var prior = candidates.LastOrDefault();
            if (prior != null && prior.Queue == action.Queue && prior.Name == label && prior.Last.Kind == action.Kind &&
                action.Kind != "Present" && prior.AttachmentBinding == native?.Attachments && prior.Pipeline == native?.Pipeline && prior.RootUavs == native?.RootUavs)
                candidates[^1] = prior with { LastIndex = action.Index, Count = prior.Count + 1, Last = action };
            else
                candidates.Add(new(action.Queue, action.Index, action.Index, 1, label, action, action,
                    native?.Attachments, native?.Pipeline, native?.AttachmentRow, native?.RootUavs));
        }
        var legacyOrdered = legacy.DistinctBy(a => (a.Queue, a.Index)).OrderBy(a => a.Queue).ThenBy(a => a.Index).ToArray();
        return new(Guid.NewGuid().ToString("N"), FlowOutlineHash(ordered), ordered, candidates.ToArray(), pending,
            audit.ToArray(), legacyOrdered, FlowOutlineHash(legacyOrdered));
    }

    private FrameFlowDraft Draft(ChatTurn turn, string? id)
    {
        if (!flowDrafts.TryGetValue(turn.Id, out var draft) || draft.Target != turn.Target || draft.Inventory.Id != id ||
            (draft.Modification, draft.ModId) != FlowBank())
            throw new ArgumentException("流程图快照已失效。请在当前对话回合重新准备捕获。");
        return draft;
    }

    private JsonNode ReadFrameFlow(ChatTurn turn, JsonObject args)
    {
        var draft = Draft(turn, args["flowId"]?.GetValue<string>());
        int offset = args["offset"]?.GetValue<int>() ?? 0;
        int count = args["count"]?.GetValue<int>() ?? 32;
        string section = args["section"]?.GetValue<string>() ?? "candidates";
        uint? queue = args["queue"]?.GetValue<uint>();
        return section switch
        {
            "cards" => ReadVisibleFlowCards(draft, offset, count, queue),
            "actions" => Page(draft.Inventory.Actions.Where(a => queue == null || a.Queue == queue)),
            "candidates" => Page(draft.Inventory.Candidates.Where(a => queue == null || a.Queue == queue)),
            "stages" when draft.Validated == null && draft.Proposal is { } pending => Page(pending.Stages.Index()
                .Where(p => queue == null || p.Item.Queue == queue).Select(p => new { ordinal = p.Index, stage = p.Item })),
            "stages" => Page((draft.Validated ?? flowDocument)?.Stages.Where(s => queue == null || s.Queue == queue)
                .Select(s => new { ordinal = Array.IndexOf((draft.Validated ?? flowDocument)!.Stages, s),
                    s.Queue, s.First, s.Last, s.Title, s.Summary, s.ActionCount, s.Steps, s.Algorithm,
                    images = draft.Proposal?.Stages.FirstOrDefault(p => p.Queue == s.Queue && p.FirstIndex == s.First)?.Images }) ?? []),
            "audit" => Page((draft.Inventory.Audit ?? []).Where(a => queue == null || a.Queue == queue)),
            "coverage" => Page((draft.Validated?.MissingRanges ?? []).Where(r => queue == null || r.Queue == queue)),
            "quality" => Page(draft.Inventory.Actions.Where(a => !a.ReplayGlobalId.HasValue && (queue == null || a.Queue == queue))),
            "review" => Page((draft.Validated?.Review ?? []).Where(r => queue == null || queue == r.Queue)),
            "review-groups" => Page((draft.Validated?.Review ?? []).Where(r => queue == null || queue == r.Queue)
                .GroupBy(r => r.ResourceVersion).Select(g => new
                {
                    g.Key.Queue, g.Key.Index, resourceId = g.Key.Resource, g.Key.View, g.Key.Blocking,
                    count = g.Count(), codes = g.Select(r => r.Code).Distinct(), findingKey = g.First().Key,
                })),
            "evidence" => Page(draft.Media.Where(pair => queue == null || pair.Value.Fact.Queue == queue).Select(pair => new
            {
                evidenceId = pair.Key, pair.Value.Fact.Queue, pair.Value.Fact.Index, globalId = pair.Value.Fact.Global,
                resourceId = pair.Value.Fact.Resource.ToString(System.Globalization.CultureInfo.InvariantCulture),
                pair.Value.Name, pair.Value.Binding.Slot, pair.Value.Point, pair.Value.Channel, pair.Value.Range,
            })),
            _ => throw new ArgumentException("未知流程图分区。"),
        };

        JsonNode Page<T>(IEnumerable<T> data)
        {
            var items = data.ToArray();
            return JsonSerializer.SerializeToNode(new
            {
                section, total = items.Length, offset, nextOffset = offset < items.Length - count ? (int?)offset + count : null,
                sourceComplete = draft.Inventory.PendingQueues.Length == 0, pendingQueues = draft.Inventory.PendingQueues,
                coverageComplete = draft.Validated?.CoverageComplete, coveredActions = draft.Validated?.Covered,
                totalActions = draft.Inventory.Actions.Length, items = items.Skip(offset).Take(count),
            }, FrameFlowText.Json)!;
        }
    }

    private async Task<JsonNode> ValidateFrameFlow(ChatTurn turn, JsonObject args, CancellationToken token)
    {
        var draft = Draft(turn, args["flowId"]?.GetValue<string>());
        if (draft.Validation is { Running: true })
            throw new InvalidOperationException("该草稿仍在校验，请读取 section=validation，校验结束后再提交修订。");
        if (args["cardReviews"] is JsonArray decisions)
            return await ReviewFlowCards(draft, args["baseRevision"]?.GetValue<string>(), decisions, token);
        FlowProposal proposal;
        try
        {
            proposal = UpdateFlowProposal(draft, args);
        }
        catch (JsonException ex) { throw new ArgumentException("流程图草稿字段格式有误。请检查 " + ex.Path, ex); }
        if (proposal.Stages is not { Length: > 0 } || proposal.Stages.Length > draft.Inventory.Actions.Length)
            throw new ArgumentException("阶段总数须介于 1 与捕获原生动作总数之间。");
        var actionSets = draft.Inventory.Actions.GroupBy(a => a.Queue).ToDictionary(g => g.Key, g => g.ToArray());
        var rows = BuildStages(proposal, actionSets, draft);
        token.ThrowIfCancellationRequested();
        var validation = new FlowValidation(rows.Length, flowRequests.Token);
        draft.Validation = validation;
        string revision = Guid.NewGuid().ToString("N");
        draft.Revision = revision;
        draft.Proposal = proposal;
        draft.Validated = null;
        draft.ReadCards.Clear();
        draft.ReadImages.Clear();
        draft.CardReviews.Clear();
        draft.CommittedGeneration = null;
        turn.PublishedFlow = null;
        validation.Work = RunFlowValidation(turn, draft, proposal, rows, revision, validation);
        return await ReadFlowValidation(draft, token, TimeSpan.FromSeconds(1));
    }

    private async Task<JsonNode> RunFlowValidation(ChatTurn turn, FrameFlowDraft draft, FlowProposal proposal,
        FrameFlowStage[] rows, string revision, FlowValidation validation)
    {
        var token = validation.Token;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            return await CheckFlowProposal(turn, draft, proposal, rows, revision, validation, token);
        }
        catch (OperationCanceledException)
        {
            return FlowValidationFailure("流程图校验已中断，可从保留的草稿重新校验。", state: "cancelled");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("PIX 流程图校验: {0}", ex);
            return FlowValidationFailure(ex is ArgumentException or InvalidOperationException or IOException
                ? FrameFlowText.Limit(ex.Message, 320) : "PIX 流程图校验失败。", state: "failed");
        }
        finally { validation.Dispose(); }

        JsonObject FlowValidationFailure(string message, string state)
        {
            validation.Error = message;
            return new() { ["state"] = state, ["flowId"] = draft.Inventory.Id, ["revisionId"] = revision,
                ["message"] = message };
        }
    }

    private async Task<JsonNode> CheckFlowProposal(ChatTurn turn, FrameFlowDraft draft, FlowProposal proposal,
        FrameFlowStage[] rows, string revision, FlowValidation validation, CancellationToken token)
    {
        await SaveFlowCheckpoint(draft, token);
        var linkReview = new List<FrameFlowReview>();
        await AttachOutputPreviews(rows, draft, linkReview, validation, token);
        validation.Step("核对资源交接");
        var links = await ValidateFlowLinks(draft, proposal.Links ?? [], rows, token, linkReview, validation);
        token.ThrowIfCancellationRequested();
        if (Draft(turn, draft.Inventory.Id) != draft || draft.Revision != revision || draft.BaseGeneration != publishedGeneration)
            throw new InvalidOperationException("流程图修订已变化。");
        var validated = new FrameFlowDocument(CaptureName(), null, draft.Modification, draft.ModId, rows.Sum(r => r.ActionCount),
            draft.Inventory.Actions.Length, 0, rows.Select(r => r with
            {
                Inputs = links.Where(l => l.Consumer.Queue == r.Queue && l.Consumer.Index >= r.First && l.Consumer.Index <= r.Last).ToArray()
            }).ToArray(), RequiredText(proposal.Title, 160), RequiredText(proposal.Summary, 2400), draft.Inventory.OutlineHash,
            OptionalText(proposal.Outcome, 240));
        var prepared = FrameFlowPresentation.Prepare(validated, draft.Inventory);
        var review = ClassifyFlowReview(prepared, draft, ReviewStages(prepared, draft).Concat(linkReview).Concat(CoverageReview(prepared)));
        bool machineComplete = review.All(r => !r.Blocking);
        draft.Validated = prepared with { Review = review, ReviewVersion = FrameFlowDocument.CurrentReviewVersion,
            AnalysisComplete = false, NativeAudit = draft.Inventory.Audit };
        await SaveFlowCheckpoint(draft, token);
        PreviewFlowDraft(draft);
        return JsonSerializer.SerializeToNode(new
        {
            state = "validated",
            flowId = draft.Inventory.Id, revisionId = draft.Revision, stages = rows.Length, actions = draft.Inventory.Actions.Length,
            images = rows.Sum(r => r.Textures.Length), verifiedLinks = links.Length, analysisComplete = false, machineComplete,
            blockers = review.Count(r => r.Blocking), localGaps = review.Count(r => !r.Blocking), next = machineComplete ? "cards" : "review",
            prepared.SourceComplete, prepared.CoverageComplete, coveredActions = prepared.Covered,
            pendingQueues = prepared.PendingQueues, missingRangeCount = prepared.MissingRanges.Length,
            reviewCount = review.Length, review = review.Take(16),
            gaps = rows.Where(r => !string.IsNullOrWhiteSpace(r.Caveat)).Select(r => new { r.Queue, r.First, r.Caveat }),
        }, FrameFlowText.Json)!;
    }

    private static async Task<JsonNode> ReadFlowValidation(FrameFlowDraft draft, CancellationToken token, TimeSpan wait)
    {
        if (draft.Validation is not { Work: { } work } validation)
            return new JsonObject { ["state"] = draft.Validated == null ? "idle" : "validated",
                ["flowId"] = draft.Inventory.Id, ["revisionId"] = draft.Revision,
                ["machineComplete"] = draft.Validated is { Review: { } review } && review.All(r => !r.Blocking),
                ["next"] = draft.Validated == null ? "proposal" : "review" };
        try { return (await work.WaitAsync(wait, token)).DeepClone(); }
        catch (TimeoutException)
        {
            return JsonSerializer.SerializeToNode(new
            {
                state = "running", flowId = draft.Inventory.Id, revisionId = draft.Revision,
                validation.CompletedStages, validation.TotalStages, validation.Status,
                next = "validation",
            }, FrameFlowText.Json)!;
        }
    }

    private static FrameFlowStage[] BuildStages(FlowProposal proposal, Dictionary<uint, FlowAction[]> queues,
        FrameFlowDraft draft)
    {
        var assets = draft.Media;
        if (proposal.Stages.Any(s => s == null || !queues.ContainsKey(s.Queue)))
            throw new ArgumentException("草稿包含未知队列或阶段。");
        var rows = new List<FrameFlowStage>();
        foreach (var (queue, actions) in queues.OrderBy(pair => pair.Key))
        {
            var offsets = actions.Index().ToDictionary(p => p.Item.Index, p => p.Index);
            int cursor = 0;
            foreach (var stage in proposal.Stages.Where(s => s.Queue == queue))
            {
                if (!offsets.TryGetValue(stage.FirstIndex, out int first) || !offsets.TryGetValue(stage.LastIndex, out int last) ||
                    first < cursor || last < first)
                    throw new ArgumentException($"阶段「{stage.Title}」需要有序、互不重叠的原生动作端点。");
                cursor = last + 1;
                var members = actions[first..cursor];
                if (stage.Evidence is not { Length: > 0 })
                    throw new ArgumentException($"阶段「{stage.Title}」缺少队列 {queue} 原生行 {stage.FirstIndex}–{stage.LastIndex} 的证据。");
                var indices = members.Select(a => a.Index).ToHashSet();
                foreach (int index in stage.Evidence.Where(i => !indices.Contains(i)))
                    throw new ArgumentException(FlowRowHint(queue, index, members));
                var textures = new List<FrameFlowTexture>();
                foreach (var image in stage.Images ?? [])
                {
                    if (image?.EvidenceId == null || !assets.TryGetValue(image.EvidenceId, out var texture) ||
                        texture.Fact.Queue != queue || !members.Any(a => a.Index == texture.Fact.Index))
                        throw new ArgumentException($"阶段「{stage.Title}」的图片需要来自该阶段的 PIX 取证回执。");
                    if (image.Presentation is not (null or "primary" or "detail"))
                        throw new ArgumentException("图片的 presentation 须为 primary 或 detail。");
                    if (image.Presentation == "primary" && texture.Binding.Role != "Output")
                        throw new ArgumentException("代表图需要来自该阶段的输出绑定。");
                    texture = texture with { Before = null };
                    if (image.CompareWith is { } before)
                    {
                        if (!assets.TryGetValue(before, out var baseline) || !FrameFlowPresentation.Comparable(baseline, texture))
                            throw new ArgumentException("前后对照需要同队列、同一子资源和显示方式的两个有序取证点。");
                        texture = texture with { Before = baseline };
                    }
                    textures.Add(texture with { Label = OptionalText(image.Title, 160), Description = OptionalText(image.Description, 600),
                        Presentation = image.Presentation, Channels = BuildFlowChannels(image.Channels) });
                }
                string gap = OptionalText(stage.Gap, 1000) ?? "";
                rows.Add(new(queue, stage.FirstIndex, members.Select(a => a.GlobalId).OfType<uint>().DefaultIfEmpty(uint.MaxValue).First(),
                    members.Select(a => a.LastGlobalId ?? a.GlobalId).OfType<uint>().DefaultIfEmpty(uint.MaxValue).Last(),
                    RequiredText(stage.Title, 160), RequiredText(stage.Summary, 1800), gap, "", members.Length,
                    members.SelectMany(a => new[] { a.GlobalId, a.LastGlobalId, a.ReplayGlobalId }).OfType<uint>().ToHashSet(),
                    textures.ToArray(), [], first == 0, stage.LastIndex,
                    members.Where(a => stage.Evidence.Contains(a.Index)).ToArray(), OptionalText(stage.Technical, 1800) ?? "",
                    BuildFlowSteps(stage, members, draft), BuildFlowAlgorithm(stage, draft), stage.LocalGaps, stage.Comparisons));
                foreach (var member in members)
                    rows[^1].EventIds.UnionWith(member.AliasIds ?? []);
            }
        }
        return rows.ToArray();
    }

    private static IEnumerable<FrameFlowReview> CoverageReview(FrameFlowDocument doc)
    {
        foreach (var range in doc.MissingRanges)
            yield return new(range.Queue, range.First, "coverage-range", $"原生行 {range.First}–{range.Last} 的 {range.Count} 个动作尚未覆盖。");
        foreach (var queue in doc.PendingQueues)
            yield return new(queue, 0, "coverage-source", "队列原生动作尚未读取完成，需重新准备。");
    }

    internal bool IsWholeFrameRequest(string question)
    {
        return Regex.IsMatch(question, @"帧渲染流程图|整[帧幀].{0,30}(流程|图)|全[帧幀].{0,30}(流程|图)|\bframe[- ]rendering[- ]flow\b|\bwhole[- ]frame\b.{0,40}\b(diagram|flow)\b|\bframe[- ]flow\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)) ||
            (flowDocument != null && Regex.IsMatch(question, @"重绘|重新绘制|重新生成|\bredraw\b|\bregenerate\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)) &&
                Regex.IsMatch(question, @"流程图|\bdiagram\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(100)));
    }

    internal static bool IsFrameFlowContinuation(string question) =>
        Regex.IsMatch(question, @"^(?:继续(?:提交|发布)|重试(?:提交|发布))[。！!\s]*$",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private async Task<JsonNode> PublishFrameFlow(ChatTurn turn, string id, string revision, CancellationToken token)
    {
        if (!IsWholeFrameRequest(turn.Question) &&
            !(turn.FrameFlowContinuation && IsFrameFlowContinuation(turn.Question)))
            throw new ArgumentException("发布整帧图需要本轮明确请求绘制整帧渲染流程图。局部说明可在对话中显示。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, flowRequests.Token);
        var draft = Draft(turn, id);
        if (draft.Revision != revision || draft.Validated is not { } prepared)
            throw new ArgumentException("需要本轮流程图校验返回的修订 ID。");
        if (draft.BaseGeneration != publishedGeneration)
            throw new InvalidOperationException("另一轮对话已发布新流程图。请重新准备后再发布。");
        string? hash = draft.Modification == 0 ? await CaptureDigest(linked.Token) : null;
        if (draft.CaptureHash != hash || (draft.Modification, draft.ModId) != FlowBank())
            throw new InvalidOperationException("捕获或回放版本已变化。请重新准备。");
        if (draft.CommittedGeneration == publishedGeneration && turn.PublishedFlow is { } committed)
            return JsonSerializer.SerializeToNode(committed, FrameFlowText.Json)!;
        var issues = await VerifyForPublication(draft, prepared, linked.Token);
        var state = FlowPublicationStatus(prepared, issues);
        if (state == "needs_review")
            return JsonSerializer.SerializeToNode(new { state = "needs_review", revisionId = revision,
                reviewCount = issues.Length, review = issues.Take(16), next = "pix_get_frame_render_flow" }, FrameFlowText.Json)!;
        bool complete = state == "complete";
        var result = prepared with
        {
            Hash = hash, PublishedRevision = revision, AnalysisComplete = complete, IsInvestigating = false,
            Review = complete ? prepared.Review : (prepared.Review ?? []).Concat(issues).Distinct().ToArray(),
        };
        string storage = "session";
        result = result with { MediaDetails = await PrecacheFlowMedia(result, linked.Token) };
        if (hash != null && prepared.Modification == 0)
        {
            (storage, result) = await SaveFlowPublication(result, hash, linked.Token, CanPublish);
        }
        linked.Token.ThrowIfCancellationRequested();
        if (!CanPublish()) throw new InvalidOperationException("草稿修订已经变化。");
        draft.BaseGeneration = ++publishedGeneration;
        draft.CommittedGeneration = publishedGeneration;
        latestPublishedFlow = result;
        if (complete) lastCompleteFlow = result;
        latestPartialFlow = null;
        InstallFlow(result);
        bool windowOpened = RequestFlowWindow();
        var receipt = turn.PublishedFlow = new(id, revision, result.Title ?? result.Name, result.Stages.Length, result.Total,
            storage != "session", result.AnalysisComplete, result.Review?.Length ?? 0, result.Covered, result.SourceComplete,
            result.CoverageComplete, result.MissingRanges, result.PendingQueues, result.Review?.Count(r => r.Blocking) ?? 0,
            storage, windowOpened, result.Review?.Where(r => r.Blocking).Take(16).ToArray());
        return JsonSerializer.SerializeToNode(receipt, FrameFlowText.Json)!;

        bool CanPublish() => draft.BaseGeneration == publishedGeneration && flowDrafts.TryGetValue(turn.Id, out var active) &&
            ReferenceEquals(active, draft) && (draft.Modification, draft.ModId) == FlowBank() && ReferenceEquals(active.Validated, prepared);
    }

    private static string FlowPublicationStatus(FrameFlowDocument prepared, FrameFlowReview[] issues)
    {
        if (issues.Any(r => r.Code is "revision" or "media-file" or "changed-links")) return "needs_review";
        return prepared.CoverageComplete && prepared.AnalysisComplete && issues.All(r => !r.Blocking) ? "complete" : "incomplete";
    }

    private async void RestorePublishedFlow()
    {
        if (closed || flowRestored || flowRestoring || FlowBank().Number != 0 || contexts.Length == 0) return;
        flowRestoring = true;
        flow?.SetRestoring(true);
        int epoch = flowEpoch;
        var token = flowRequests.Token;
        try
        {
            var hash = await CaptureDigest(token);
            if (hash == null || epoch != flowEpoch) return;
            string published = FlowFile(hash), partial = PartialFlowFile(hash), checkpoint = FlowCheckpointFile(hash);
            var publications = await ReadFlowPublications(hash, token);
            if (publications.Length == 0 && !File.Exists(published) && !File.Exists(partial) && !File.Exists(checkpoint)) return;
            var currentInventory = await ReadFlowInventory(token);
            if (currentInventory.PendingQueues.Length > 0) { epoch = -1; return; }
            var verifiedImages = new Dictionary<(string? Directory, string? Hash), bool>();

            FrameFlowDocument? latest = null, complete = null;
            DateTime publishedAt = File.GetLastWriteTimeUtc(published);
            foreach (var publication in publications)
            {
                if (latest == null && await RestoreDocument(publication.Latest) is { } restored)
                {
                    latest = restored;
                    publishedAt = publication.SavedAt.UtcDateTime;
                }
                if (complete == null && await RestoreDocument(publication.LastComplete) is { AnalysisComplete: true } accepted)
                    complete = accepted;
                if (latest != null && complete != null) break;
            }
            latest ??= await RestoreDocument(await ReadFlowStore<FrameFlowDocument>(published, token));
            if (latest is { AnalysisComplete: true }) complete = latest;
            var working = File.GetLastWriteTimeUtc(partial) > publishedAt ?
                await RestoreDocument(await ReadFlowStore<FrameFlowDocument>(partial, token)) : null;
            if (File.GetLastWriteTimeUtc(checkpoint) > new[] { publishedAt, File.GetLastWriteTimeUtc(partial) }.Max())
            {
                var saved = await ReadFlowStore<FlowCheckpoint>(checkpoint, token);
                if (saved is { } && saved.Hash == hash && saved.OutlineHash == currentInventory.OutlineHash)
                    working = saved.Document is { } ready && IsRestorable(ready, currentInventory) ?
                        FrameFlowPresentation.Prepare(ready with { Hash = hash, AnalysisComplete = false, IsInvestigating = false,
                            Name = CaptureName(), PublishedRevision = null }, currentInventory) :
                        NativeFlowDraft(currentInventory) with { Hash = hash, IsInvestigating = false };
            }
            if (epoch == flowEpoch && flowDocument == null && FlowBank().Number == 0)
            {
                lastCompleteFlow = complete;
                latestPublishedFlow = latest ?? complete;
                latestPartialFlow = working;
                flowRestored = true;
                if (latestPublishedFlow is { } selected) InstallFlow(selected);
                else flow?.RefreshFlowEditions();
            }

            async Task<FrameFlowDocument?> RestoreDocument(FrameFlowDocument? saved)
            {
                if (saved == null || saved.Hash != hash || saved.Modification != 0 || saved.ModId != null) return null;
                var inventory = saved.OutlineHash == currentInventory.OutlineHash || !saved.SourceComplete ? currentInventory :
                    saved.ReviewVersion == 0 && saved.OutlineHash == currentInventory.LegacyHash && currentInventory.LegacyActions is { } old
                        ? currentInventory with { Actions = old } : null;
                if (inventory == null) return null;
                if (!saved.SourceComplete) saved = saved with { Total = inventory.Actions.Length, AnalysisComplete = false };
                if (!IsRestorable(saved, inventory) ||
                    PublishedFlowImages(saved with { MediaDetails = null }).Any(t => ExactFlowLocation(t.Fact) == null)) return null;
                var input = saved with { Name = CaptureName(), IsInvestigating = false };
                var (restored, acceptedReview) = await Task.Run(() =>
                {
                    var prepared = FrameFlowPresentation.Prepare(input, inventory);
                    bool accepted = prepared.AnalysisComplete && prepared.CoverageComplete &&
                        prepared.ReviewVersion == FrameFlowDocument.CurrentReviewVersion &&
                        prepared.Review is { } review && !review.Any(r => r.Blocking) &&
                        prepared.PublishedRevision is { } revision && prepared.ReviewDigest == ReviewDigest(prepared, hash, revision) &&
                        prepared.CardReviews is { } receipts && AllVisibleCardsReviewed(prepared, receipts);
                    return (prepared, accepted);
                }, token);
                bool accepted = acceptedReview;
                var optional = new List<FrameFlowTexture>();
                foreach (var image in restored.MediaDetails ?? [])
                    if (ExactFlowLocation(image.Fact) != null &&
                        await VerifyImage(image, restored.PublishedMediaDirectory)) optional.Add(image);
                foreach (var image in PublishedFlowImages(restored with { MediaDetails = null }).DistinctBy(t => t.Sha256))
                    if (!await VerifyImage(image, restored.PublishedMediaDirectory))
                    {
                        if (restored.ReviewVersion == FrameFlowDocument.CurrentReviewVersion) return null;
                        accepted = false;
                        break;
                    }
                return restored with { AnalysisComplete = accepted, MediaDetails = optional.ToArray() };
            }

            async Task<bool> VerifyImage(FrameFlowTexture image, string? directory)
            {
                var key = (directory, image.Sha256);
                if (!verifiedImages.TryGetValue(key, out bool valid))
                    verifiedImages[key] = valid = await Task.Run(() => SoundFlowMedia(image, token, directory), token);
                return valid;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("PIX 流程图恢复: {0}", ex.Message);
        }
        finally
        {
            flowRestoring = false;
            flow?.SetRestoring(false);
            if (epoch == flowEpoch) flowRestored = true;
        }
    }

    private static Task<T?> ReadFlowStore<T>(string path, CancellationToken token) => Task.Run(async () =>
    {
        var info = new FileInfo(path);
        if (!info.Exists) return default;
        if (info.Length > 96 * 1024 * 1024) throw new IOException("流程图缓存超出大小限制。");
        return JsonSerializer.Deserialize<T>(await File.ReadAllBytesAsync(path, token).ConfigureAwait(false), FrameFlowText.Json);
    }, token);

    private FrameFlowDocument? NextFlowEdition
    {
        get
        {
            var options = new[] { latestPublishedFlow, lastCompleteFlow, latestPartialFlow }.OfType<FrameFlowDocument>()
                .Distinct().ToArray();
            if (options.Length == 0 || options.Length == 1 && ReferenceEquals(flowDocument, options[0])) return null;
            return options[(Array.IndexOf(options, flowDocument) + 1) % options.Length];
        }
    }
    internal bool CanSwitchFlowEdition => NextFlowEdition != null;
    internal string FlowEditionLabel => NextFlowEdition is { } next
        ? next.AnalysisComplete ? "查看完整图" : next.PublishedRevision != null ? "查看已发布图" : "查看草稿" : "";

    internal void SwitchFlowEdition()
    {
        if (NextFlowEdition is { } next) InstallFlow(next);
    }

    private static bool IsRestorable(FrameFlowDocument diagram, FlowInventory inventory)
    {
        return diagram.Stages is { Length: > 0 } && diagram.Total == inventory.Actions.Length &&
            diagram.Stages.All(s => s != null && s.EventIds != null && s.Textures != null && s.Inputs != null) &&
            diagram.Covered == diagram.Stages.Sum(s => s.ActionCount) &&
            FrameFlowPresentation.TryStageMembers(diagram.Stages, inventory.Actions, out _, out _);
    }

    private void InstallFlow(FrameFlowDocument result)
    {
        flowDocument = result;
        flowRestored = true;
        StudyDiagramChanged?.Invoke();
        flow?.SetDocument(result);
        flow?.SetFlowStatus("");
    }

    private string CapturePath() => File.Exists(document.FullPath) ? document.FullPath : document.FileName;
    private string CaptureName() => Path.GetFileName(CapturePath());
    private static string FlowFile(string hash) => Path.Combine(FrameFlowRoot, "Published", hash + ".json");
    private static string MediaFile(string hash, string? directory = null) =>
        Path.Combine(directory ?? Path.Combine(FrameFlowRoot, "Media"), hash + ".png");

    internal async Task<string> ResearchDigest(CancellationToken token) =>
        await CaptureDigest(token) ?? throw new IOException("请先保存 PIX 捕获。");

    private async Task<string?> CaptureDigest(CancellationToken token)
    {
        var path = CapturePath();
        if (!File.Exists(path)) return null;
        var file = new FileInfo(path);
        string stamp = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        if (stamp != captureStamp || captureHashTask == null || captureHashTask.IsFaulted || captureHashTask.IsCanceled)
        {
            captureStamp = stamp;
            captureHashTask = Task.Run(() => PixExportStore.CaptureHash(path, flowLifetime.Token), flowLifetime.Token);
        }
        var value = await captureHashTask.WaitAsync(token);
        file.Refresh();
        if (!file.Exists || stamp != captureStamp || stamp != $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}")
            throw new IOException("读取过程中捕获已变化，请重新打开。");
        return value;
    }

    private static async Task WriteFlowAtomic(string path, byte[] bytes, CancellationToken token, Func<bool>? current = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(staging, bytes, token);
            token.ThrowIfCancellationRequested();
            if (current?.Invoke() == false) throw new OperationCanceledException("流程图修订已失效。");
            File.Move(staging, path, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    private static string RequiredText(string? text, int length) => OptionalText(text, length) ??
        throw new ArgumentException("请填写流程图、阶段或证据的说明。");
    private static string? OptionalText(string? text, int length)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (text.Length > length || text.Any(c => char.IsControl(c) && c != '\n' && c != '\t'))
            throw new ArgumentException($"流程图文本须在 {length} 字以内，并使用可显示字符。");
        return text;
    }
}
