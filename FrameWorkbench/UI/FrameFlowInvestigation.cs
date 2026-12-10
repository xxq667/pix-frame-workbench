using System.Text.Json.Nodes;

namespace FrameWorkbench;

internal sealed class FlowValidation(int totalStages, CancellationToken captureToken)
{
    private readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(captureToken);
    internal CancellationToken Token => stop.Token;
    internal Task<JsonNode>? Work { get; set; }
    internal bool Running => Work is { IsCompleted: false };
    internal int CompletedStages { get; set; }
    internal int TotalStages { get; } = totalStages;
    internal int Progress { get; private set; }
    internal string Status { get; private set; } = "正在保存流程图提案。";
    internal string? Error { get; set; }
    internal HashSet<ulong> UnavailableHistories { get; } = [];

    internal void Step(string status)
    {
        Status = status;
        Progress++;
    }

    internal void Cancel()
    {
        if (Running) stop.Cancel();
    }

    internal void Dispose() => stop.Dispose();
}

// Owned by one whole-frame request. A different issue cannot move this one's clock.
internal sealed class FlowIssueWatch(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private sealed class Entry(int evidence, long checkedAt)
    {
        internal int Evidence = evidence, Missed;
        internal long CheckedAt = checkedAt;
        internal readonly HashSet<string> Paths = [];
        internal readonly Dictionary<string, int> Queries = [];
    }
    private readonly Dictionary<string, Entry> watched = [];
    private (string Key, string Query)? last;
    internal string? LastKey => last?.Key;
    internal void EndQuery(int evidence)
    {
        if (last is { } q && watched.TryGetValue(q.Key, out var entry))
            entry.Queries[q.Query] = Math.Max(entry.Queries[q.Query], evidence);
        last = null;
    }

    internal void Attempt(string key, int evidence, string path, string query)
    {
        if (!watched.TryGetValue(key, out var entry)) watched[key] = entry = new(evidence, clock.GetTimestamp());
        if (entry.Queries.TryGetValue(query, out int previous) && evidence <= previous)
            throw new ArgumentException($"待办 {key} 没有新线索，已有相同查询。请使用已存证据或修订卡片。");
        if (!entry.Paths.Contains(path) && entry.Paths.Count >= 2)
            throw new ArgumentException($"待办 {key} 已尝试两种补证路径。请根据现有证据修订、标注局部缺口或保留阻塞。");
        entry.Paths.Add(path);
        entry.Queries[query] = evidence;
        last = (key, query);
    }

    internal string? Check(IReadOnlyDictionary<string, int> open)
    {
        foreach (var key in watched.Keys.Except(open.Keys).ToArray()) watched.Remove(key);
        foreach (var (key, value) in open)
        {
            if (!watched.TryGetValue(key, out var entry) ||
                clock.GetElapsedTime(entry.CheckedAt) < TimeSpan.FromMinutes(3)) continue;
            entry.CheckedAt = clock.GetTimestamp();
            entry.Missed = value <= entry.Evidence ? entry.Missed + 1 : 0;
            entry.Evidence = Math.Max(entry.Evidence, value);
            if (entry.Missed >= 2) return key;
        }
        return null;
    }

    internal void Start(string key, int evidence) => watched.TryAdd(key, new(evidence, clock.GetTimestamp()));
}

internal sealed partial class EventNavigation
{
    private static int FindingEvidence(FrameFlowDraft d, FrameFlowReview r)
    {
        var key = (r.Queue, r.Index);
        var facts = d.Bindings.GetValueOrDefault(key) ?? [];
        bool Matches(PassFact f) => (r.ResourceId == null || f.Resource.ToString() == r.ResourceId) &&
            (r.Slot == null || f.Binding.Slot == r.Slot);
        var matched = facts.Where(Matches).ToArray();
        var history = matched.Select(f => f.Resource).Distinct().Where(d.History.ContainsKey).Count();
        var shaders = d.ShaderText.Values.Where(s => s.Queue == r.Queue && s.Index == r.Index);
        int shaderCount = shaders.Select(s => s.Resource).Distinct().Count();
        return r.Code switch
        {
            "main-sampled-input" => shaders.Where(s => s.Stage is "CS" or "PS" &&
                s.Code.Contains("@dx.op.createHandleFromHeap", StringComparison.Ordinal) &&
                (s.Code.Contains("@dx.op.textureLoad", StringComparison.Ordinal) || s.Code.Contains("@dx.op.sample", StringComparison.Ordinal)))
                .Select(s => s.Resource).Distinct().Count() +
                Math.Min(2, d.Texels.Where(t => (t.Fact.Queue, t.Fact.Index) == key && Matches(t.Fact) &&
                    (d.Validated?.Stages.Any(stage => (stage.Algorithm?.Outputs ?? []).Any(o => Same(o.Fact, t.Fact)) ||
                        stage.Inputs.Any(l => Same(l.Producer, t.Fact))) ?? false))
                .Select(t => t.RawBits).Distinct().Count()),
            "texture-channels" or "texture-purpose" or "omission-proof" => shaderCount + history,
            "output-capture" or "output-preview" or "present-preview" or "media-file" =>
                d.Media.Values.Where(t => (t.Fact.Queue, t.Fact.Index) == key && Matches(t.Fact) && ValidOutputPoint(t))
                    .Select(t => (t.Fact, t.Point)).Distinct().Count(),
            "resource-handoff" or "present-source" or "output-use" or "input-source" => history +
                (d.Validated?.Stages.SelectMany(s => s.Inputs).Count(l => ((l.Consumer.Queue, l.Consumer.Index) == key && Matches(l.Consumer)) ||
                    ((l.Producer.Queue, l.Producer.Index) == key && Matches(l.Producer))) ?? 0),
            "output-write" or "buffer-output" => history + matched.Count(f => d.PixelWrites.ContainsKey(f) || d.BufferSamples.ContainsKey(f)),
            _ => matched.Length + shaderCount
        };
    }

    internal Dictionary<string, int> InvestigationState(ChatTurn turn)
    {
        if (ResumableDraft(turn, turn.Id) is not { } d) return new() { ["inventory"] = 0 };
        if (d.Validation is { Running: true } validation) return new() { ["validation"] = validation.Progress };
        if (d.Validated?.ReviewVersion != FrameFlowDocument.CurrentReviewVersion)
            return new() { ["proposal"] = d.Bindings.Count + d.Shaders.Count };
        var blockers = (d.Validated.Review ?? []).Where(r => r.Blocking).DistinctBy(r => r.Key).ToArray();
        if (blockers.Length == 0) return new() { ["cards"] = d.ReadCards.Count + d.ReadImages.Count + d.CardReviews.Count };
        return blockers.ToDictionary(r => r.Key, r => FindingEvidence(d, r));
    }

    internal void FinishEvidenceAttempt(ChatTurn turn, FlowIssueWatch watch)
    {
        if (watch.LastKey is not { } key) return;
        var d = ResumableDraft(turn, turn.Id);
        var finding = d?.Validated?.Review?.FirstOrDefault(r => r.Key == key);
        watch.EndQuery(finding == null ? 0 : FindingEvidence(d!, finding));
    }

    internal void CheckEvidenceAttempt(ChatTurn turn, FlowIssueWatch watch, JsonObject call)
    {
        if (ResumableDraft(turn, turn.Id) is not { Validated.ReviewVersion: FrameFlowDocument.CurrentReviewVersion } d ||
            call["arguments"] is not JsonObject args) return;
        var name = call["name"]!.ToString();
        string? path = name switch
        {
            "pix_inspect_frame_render_stage" or "pix_get_event" or "pix_get_pipeline_state" or "pix_find_event_bindings" => "bindings",
            "pix_get_shader" or "pix_get_shader_metadata" => "shader",
            "pix_get_resource_history" => "history", "pix_list_queue_sync" => "fence",
            "pix_get_texture_evidence" => "texture", "pix_get_pixel" => "texel",
            "pix_get_pixel_history" => "pixel-history", "pix_get_buffer_data" or "pix_get_constant_buffer" => "buffer",
            _ => null
        };
        if (path == null) return;
        var blockers = (d.Validated.Review ?? []).Where(r => r.Blocking);
        var requested = args["findingKey"]?.ToString();
        if (requested != null) blockers = blockers.Where(r => r.Key == requested);
        else
        {
            uint? global = args["globalId"]?.GetValue<uint>();
            var at = global == null ? null : d.Inventory.Actions.FirstOrDefault(a => a.ReplayGlobalId == global);
            uint? queue = args["queue"]?.GetValue<uint>() ?? at?.Queue;
            var indices = args["indices"] is JsonArray batch ? batch.Select(i => i!.GetValue<int>()).ToHashSet() :
                new HashSet<int> { args["index"]?.GetValue<int>() ?? at?.Index ?? -1 };
            blockers = blockers.Where(r => r.Queue == queue && indices.Contains(r.Index) &&
                (r.ResourceId == null || args["resourceId"] == null || r.ResourceId == args["resourceId"]!.ToString()) &&
                Relevant(r.Code, path));
        }
        var query = name + "/" + string.Join("/", args.Where(p => p.Key is not ("findingKey" or "flowId")).OrderBy(p => p.Key)
            .Select(p => p.Key + "=" + p.Value?.ToJsonString()));
        var finding = blockers.FirstOrDefault();
        if (requested != null && finding == null) throw new ArgumentException("此待办已关闭或版本已变化。请读取当前 review。");
        if (finding != null) watch.Attempt(finding.Key, FindingEvidence(d, finding), path, query);

        static bool Relevant(string code, string path) => code switch
        {
            "output-use" or "input-source" or "present-source" or "resource-handoff" => path is "history" or "bindings" or "fence",
            "output-write" or "buffer-output" => path is "history" or "pixel-history" or "buffer",
            "texture-channels" or "texture-purpose" => path is "texture" or "shader",
            "main-sampled-input" => path is "bindings" or "texel" or "shader",
            "step-bindings" or "boundary-inspection" or "stage-outputs" => path is "bindings" or "shader",
            _ => path is "texture" or "bindings"
        };
    }
}
