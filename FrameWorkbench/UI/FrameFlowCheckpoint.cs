using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    private sealed record FlowObservation(uint Queue, int Index, PassFact[] Facts);
    private sealed record FlowShaderObservation(uint Queue, int Index);
    private sealed record FlowShaderText(uint Queue, int Index, string Stage, string Representation, ulong Resource,
        string Code, string Kind, string? SourceName);
    private sealed record FlowUsageObservation(uint Queue, int Index, uint GlobalId, UsageKind Kind, string Name, string Slot);
    private sealed record FlowResourceHistory(ulong Resource, FlowUsageObservation[] Events);
    private sealed record FlowShaderFile(uint Queue, int Index, string Stage, string Representation, ulong Resource,
        string Hash, string Kind, string? SourceName);
    private sealed record FlowCheckpoint(string Hash, string OutlineHash, int Version, string? Revision, FlowProposal? Proposal,
        FrameFlowDocument? Document, FlowObservation[] Bindings, FlowShaderObservation[] Shaders,
        Dictionary<string, FrameFlowTexture> Media, FlowResourceHistory[]? History = null, FlowShaderText[]? ShaderText = null,
        FlowPixelWrite[]? PixelWrites = null, FlowShaderFile[]? ShaderFiles = null, FlowBufferSample[]? BufferSamples = null,
        FlowTexel[]? Texels = null);
    private sealed record FlowBufferSample(PassFact Fact, string Hex);
    private static string ShaderFile(string hash) => Path.Combine(FrameFlowRoot, "Shaders", hash + ".txt");
    private readonly SemaphoreSlim checkpointGate = new(1);
    private FrameFlowDraft? checkpointOwner;
    private FrameFlowDocument? lastCompleteFlow;
    private FrameFlowDocument? latestPartialFlow;
    private static string PartialFlowFile(string hash) => Path.Combine(FrameFlowRoot, "Partial", hash + ".json");
    private static string FlowCheckpointFile(string hash) => Path.Combine(FrameFlowRoot, "Drafts", hash + ".json");

    private async Task RestoreFlowCheckpoint(FrameFlowDraft draft, CancellationToken token)
    {
        if (draft.CaptureHash is not { } hash || draft.Modification != 0) return;
        var file = new FileInfo(FlowCheckpointFile(hash));
        if (!file.Exists || file.Length > 96 * 1024 * 1024) return;
        try
        {
            var saved = JsonSerializer.Deserialize<FlowCheckpoint>(await File.ReadAllBytesAsync(file.FullName, token), FrameFlowText.Json);
            if (saved == null || saved.Version is < 1 or > FrameFlowDocument.CurrentReviewVersion || saved.Hash != hash ||
                saved.OutlineHash != draft.Inventory.OutlineHash) return;
            var actions = draft.Inventory.Actions.Select(a => (a.Queue, a.Index)).ToHashSet();
            draft.Texels.UnionWith((saved.Texels ?? []).Where(s => actions.Contains((s.Fact.Queue, s.Fact.Index)) && s.RawBits is { Length: 32 }));
            foreach (var part in saved.Bindings)
                if (actions.Contains((part.Queue, part.Index)) && part.Facts.All(f => f.Queue == part.Queue && f.Index == part.Index))
                    draft.Bindings[(part.Queue, part.Index)] = part.Facts;
            foreach (var shader in saved.Shaders)
                if (actions.Contains((shader.Queue, shader.Index))) draft.Shaders.Add((shader.Queue, shader.Index));
            foreach (var shader in saved.ShaderText ?? [])
                if (actions.Contains((shader.Queue, shader.Index))) RetainFlowShader(draft, shader);
            foreach (var group in (saved.ShaderFiles ?? []).Where(s => s.Hash is { Length: 64 } && s.Hash.All(Uri.IsHexDigit))
                         .GroupBy(s => s.Hash))
            {
                if (!File.Exists(ShaderFile(group.Key))) continue;
                var bytes = await File.ReadAllBytesAsync(ShaderFile(group.Key), token);
                if (ChatStore.Hash(bytes) != group.Key) continue;
                var code = Encoding.UTF8.GetString(bytes);
                foreach (var s in group.Where(s => actions.Contains((s.Queue, s.Index))))
                    RetainFlowShader(draft, new(s.Queue, s.Index, s.Stage, s.Representation, s.Resource, code, s.Kind, s.SourceName), group.Key);
                draft.StoredShaders.Add(group.Key);
            }
            foreach (var history in saved.Version >= 2 ? saved.History ?? [] : [])
            {
                var usages = new List<Usage>();
                foreach (var row in history.Events)
                {
                    if (document.GetEngineContextById(row.Queue) is not { } context ||
                        GetData(context)?.GetEvent(row.Index) == null)
                        break;
                    usages.Add(new(row.GlobalId, row.Kind, new(context, row.Index, row.GlobalId), row.Name, row.Slot));
                }
                if (usages.Count == history.Events.Length) draft.History[history.Resource] = usages.ToArray();
            }
            foreach (var (id, image) in saved.Media)
                if (id.Length == 64 && actions.Contains((image.Fact.Queue, image.Fact.Index)) && image.Sha256 is { Length: 64 } sha &&
                    sha.All(Uri.IsHexDigit) && File.Exists(MediaFile(sha)))
                    draft.Media[id] = image;
            foreach (var observation in saved.PixelWrites ?? [])
                if ((draft.Bindings.GetValueOrDefault((observation.Fact.Queue, observation.Fact.Index)) ?? []).Contains(observation.Fact)
                    && observation.Before != observation.After && observation.Before.Length == 32 && observation.After.Length == 32)
                    draft.PixelWrites.TryAdd(observation.Fact, observation);
            foreach (var sample in saved.BufferSamples ?? [])
                if (sample.Hex is { Length: > 0 and <= 64 } && sample.Hex.Length % 2 == 0 && sample.Hex.All(Uri.IsHexDigit) &&
                    (draft.Bindings.GetValueOrDefault((sample.Fact.Queue, sample.Fact.Index)) ?? []).Contains(sample.Fact))
                    draft.BufferSamples.TryAdd(sample.Fact, sample.Hex);
            // A redraw keeps capture-bound evidence and starts a new proposal.
            if (draft.Reanalysis) return;
            var published = (await ReadFlowPublications(hash, token)).FirstOrDefault();
            if (published != null && published.SavedAt.UtcDateTime >= file.LastWriteTimeUtc &&
                published.Latest.PublishedRevision != saved.Revision) return;
            var legacy = FlowFile(hash);
            if (published == null && File.Exists(legacy) && File.GetLastWriteTimeUtc(legacy) >= file.LastWriteTimeUtc &&
                (await ReadFlowStore<FrameFlowDocument>(legacy, token))?.PublishedRevision != saved.Revision) return;
            if (saved.Document == null && saved.Proposal != null && saved.Revision != null)
            {
                draft.Revision = saved.Revision;
                draft.Proposal = saved.Proposal;
            }
            if (saved.Document is { } validated && saved.Proposal != null && saved.Revision != null &&
                validated.OutlineHash == draft.Inventory.OutlineHash && IsRestorable(validated, draft.Inventory))
            {
                draft.Proposal = saved.Proposal;
                draft.Validated = FrameFlowPresentation.Prepare(validated with { Name = CaptureName(),
                    AnalysisComplete = false, CardReviews = null }, draft.Inventory);
                draft.Revision = saved.Revision;
                if (validated.ReviewVersion == FrameFlowDocument.CurrentReviewVersion && validated.CardReviews is { } reviews &&
                    validated.ReviewDigest == ReviewDigest(validated, hash, saved.Revision))
                {
                    foreach (var review in reviews.Where(r => r.Ordinal >= 0 && r.Ordinal < validated.Stages.Length))
                    {
                        draft.ReadCards.Add(review.Ordinal);
                        foreach (var t in VisibleImages(draft.Validated, draft.Validated.Stages[review.Ordinal]))
                            if (t.Sha256 != null) draft.ReadImages.Add((review.Ordinal, t.Sha256));
                        try { ValidateVisibleReview(draft, draft.Validated, review); draft.CardReviews[review.Ordinal] = review; }
                        catch (ArgumentException) { draft.ReadCards.Remove(review.Ordinal); }
                    }
                    draft.Validated = draft.Validated with { CardReviews = draft.CardReviews.Values.ToArray(),
                        AnalysisComplete = validated.CoverageComplete && validated.Review != null &&
                            !validated.Review.Any(r => r.Blocking) && AllVisibleCardsReviewed(draft.Validated, draft.CardReviews.Values) };
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceWarning("PIX 流程图调查进度: {0}", ex.Message); }
    }

    private async Task SaveFlowCheckpoint(FrameFlowDraft draft, CancellationToken token)
    {
        if (draft.CaptureHash is not { } hash || draft.Modification != 0 || draft.Inventory.PendingQueues.Length > 0) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, flowRequests.Token);
        await checkpointGate.WaitAsync(linked.Token);
        try
        {
            if (!Current()) return;
            var files = draft.ShaderFiles.Values.ToArray();
            foreach (var s in files.DistinctBy(s => s.Hash).Where(s => !draft.StoredShaders.Contains(s.Hash)))
            {
                var code = draft.ShaderText[(s.Queue, s.Index, s.Stage, s.Representation)].Code;
                await WriteFlowAtomic(ShaderFile(s.Hash), Encoding.UTF8.GetBytes(code), linked.Token, Current);
                draft.StoredShaders.Add(s.Hash);
            }
            var snapshot = new FlowCheckpoint(hash, draft.Inventory.OutlineHash, FrameFlowDocument.CurrentReviewVersion,
                draft.Revision, draft.Proposal, draft.Validated,
                draft.Bindings.Select(b => new FlowObservation(b.Key.Queue, b.Key.Index, b.Value)).ToArray(),
                draft.Shaders.Select(s => new FlowShaderObservation(s.Queue, s.Index)).ToArray(), new(draft.Media),
                draft.History.Select(h => new FlowResourceHistory(h.Key, h.Value.Select(u =>
                    new FlowUsageObservation(u.Target.Context.Id, u.Target.Index, u.Id, u.Kind, u.Name, u.Slot)).ToArray())).ToArray(),
                null, draft.PixelWrites.Values.ToArray(), files, draft.BufferSamples.Select(p => new FlowBufferSample(p.Key, p.Value)).ToArray(), draft.Texels.ToArray());
            var bytes = await Task.Run(() => JsonSerializer.SerializeToUtf8Bytes(snapshot, FrameFlowText.Json), linked.Token);
            await WriteFlowAtomic(FlowCheckpointFile(hash), bytes, linked.Token, Current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceWarning("PIX 流程图调查进度: {0}", ex.Message); }
        finally { checkpointGate.Release(); }

        bool Current() => (draft.Modification, draft.ModId) == FlowBank() && draft.BaseGeneration == publishedGeneration &&
            ReferenceEquals(checkpointOwner, draft);
    }

    private static bool RetainFlowShader(FrameFlowDraft draft, FlowShaderText listing, string? hash = null)
    {
        var key = (listing.Queue, listing.Index, listing.Stage, listing.Representation);
        if (listing.Code.Length == 0 || !draft.ShaderText.TryAdd(key, listing)) return false;
        draft.ShaderFiles[key] = new(listing.Queue, listing.Index, listing.Stage, listing.Representation, listing.Resource,
            hash ?? FrameFlowText.Hash(listing.Code), listing.Kind, listing.SourceName);
        return true;
    }

    private void PreviewFlowDraft(FrameFlowDraft draft)
    {
        if (draft.Inventory.PendingQueues.Length > 0) return;
        int generation = draft.BaseGeneration;
        _ = Dispatcher.CurrentDispatcher.InvokeAsync(() =>
        {
            if (closed || !ReferenceEquals(checkpointOwner, draft) || generation != publishedGeneration ||
                (draft.Modification, draft.ModId) != FlowBank()) return;
            if (flowDocument is { AnalysisComplete: true } complete)
                lastCompleteFlow = complete;
            var working = draft.Validated ?? NativeFlowDraft(draft.Inventory);
            bool viewingDraft = latestPartialFlow != null && ReferenceEquals(flowDocument, latestPartialFlow);
            latestPartialFlow = working with
            { Hash = draft.CaptureHash, IsInvestigating = !draft.InvestigationEnded, AnalysisComplete = false };
            if (viewingDraft) InstallFlow(latestPartialFlow);
            else flow?.RefreshFlowEditions();
        }, DispatcherPriority.Background);
    }

    internal void FinishFlowInvestigation(ChatTurn turn)
    {
        if (!flowDrafts.TryGetValue(turn.Id, out var draft) || !ReferenceEquals(draft, checkpointOwner)) return;
        draft.Validation?.Cancel();
        draft.InvestigationEnded = true;
        if (latestPartialFlow is not { IsInvestigating: true } working) return;
        latestPartialFlow = working with { IsInvestigating = false };
        if (ReferenceEquals(flowDocument, working)) InstallFlow(latestPartialFlow);
    }

    private FrameFlowDocument NativeFlowDraft(FlowInventory inventory)
    {
        var stages = new List<FrameFlowStage>();
        var findings = new List<FrameFlowReview>();
        foreach (var queue in inventory.Actions.GroupBy(a => a.Queue))
        {
            int size = Math.Max(32, (queue.Count() + 95) / 96);
            var candidates = inventory.Candidates.Where(c => c.Queue == queue.Key).ToArray();
            var ranges = candidates.Length <= 96
                ? candidates.Select(c => (c.FirstIndex, c.LastIndex, c.Name)).ToArray()
                : queue.Chunk(size).Select(c => (c[0].Index, c[^1].Index, c[0].Kind)).ToArray();
            foreach (var (first, last, name) in ranges)
            {
                var members = queue.Where(a => a.Index >= first && a.Index <= last).ToArray();
                var ids = members.SelectMany(a => new[] { a.GlobalId, a.LastGlobalId }.OfType<uint>()).ToHashSet();
                string title = $"调查 {name}";
                stages.Add(new(queue.Key, first, ids.DefaultIfEmpty(uint.MaxValue).Min(), ids.DefaultIfEmpty(uint.MaxValue).Max(),
                    title, "", "", "unknown", members.Length, ids, [], [], first == queue.First().Index, last));
                findings.Add(new(queue.Key, first, "candidate-pending", $"原生行 {first}–{last} 用途待调查。",
                    "检查附件、Shader、生产者及后续读者。"));
            }
        }
        var document = new FrameFlowDocument(CaptureName(), null, FlowBank().Number, FlowBank().Id, inventory.Actions.Length,
            inventory.Actions.Length, 0, stages.ToArray(), "整帧渲染流程", null, inventory.OutlineHash)
        {
            NativeAudit = inventory.Audit, Review = findings.ToArray(), ReviewVersion = FrameFlowDocument.CurrentReviewVersion,
            IsInvestigating = true,
        };
        return FrameFlowPresentation.Prepare(document, inventory);
    }

    private static FlowProposal UpdateFlowProposal(FrameFlowDraft draft, JsonObject arguments)
    {
        if (arguments["proposal"] is { } proposal)
        {
            if (arguments["stageUpdates"] != null) throw new ArgumentException("请提交整份 proposal，或提交基于已有修订的 stageUpdates。");
            return proposal.Deserialize<FlowProposal>(FrameFlowText.Json) ?? throw new ArgumentException("需要提交阶段草稿。");
        }
        if (arguments["stageUpdates"] is not JsonObject updates || draft.Proposal == null || draft.Revision == null ||
            arguments["baseRevision"]?.GetValue<string>() != draft.Revision)
            throw new ArgumentException("局部修订需要 stageUpdates 和匹配的 baseRevision。");
        var patched = JsonSerializer.SerializeToNode(draft.Proposal, FrameFlowText.Json)!.AsObject();
        var rows = patched["stages"]!.AsArray();
        foreach (var (key, value) in updates)
        {
            if (!int.TryParse(key, out int index) || index < 0 || index >= rows.Count || value is not JsonObject replacement)
                throw new ArgumentException("stageUpdates 使用现有阶段的从零开始序号。");
            var row = rows[index]!.AsObject();
            foreach (var (field, content) in replacement)
                row[field] = content?.DeepClone();
        }
        if (arguments["links"] is { } links) patched["links"] = links.DeepClone();
        if (arguments["addLinks"] is JsonArray additions)
        {
            var existing = patched["links"]?.Deserialize<FlowLinkProposal[]>(FrameFlowText.Json) ?? [];
            var added = additions.Deserialize<FlowLinkProposal[]>(FrameFlowText.Json) ?? [];
            patched["links"] = JsonSerializer.SerializeToNode(existing.Concat(added).Distinct(), FrameFlowText.Json);
        }
        return patched.Deserialize<FlowProposal>(FrameFlowText.Json)!;
    }
}
