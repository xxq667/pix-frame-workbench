using System.Text.RegularExpressions;

namespace FrameWorkbench;

internal enum FrameFlowView { Overview, Full }

internal sealed class FrameFlowPresentation
{
    private const string DxgiProxy = "DXGI cross-adapter flip proxy (dGPU opened)";
    internal static readonly FrameFlowPresentation Empty = new([], [], [], [], []);

    private readonly Dictionary<FrameFlowStage, string> auxiliary;
    private readonly Dictionary<FrameFlowStage, FrameFlowTexture[]> galleries;
    private readonly Dictionary<FrameFlowStage, string> status;
    private readonly Dictionary<FrameFlowStage, ArraySegment<FlowAction>> members;
    internal string[] Gaps { get; }
    internal int AuxiliaryActions => auxiliary.Keys.Sum(s => s.ActionCount);
    internal int AuxiliaryStages => auxiliary.Count;
    internal string AuxiliaryLabel => $"辅助事件 · {AuxiliaryStages} 段 / {AuxiliaryActions} 个动作";

    private FrameFlowPresentation(Dictionary<FrameFlowStage, string> auxiliary,
        Dictionary<FrameFlowStage, FrameFlowTexture[]> galleries,
        Dictionary<FrameFlowStage, string> status, string[] gaps,
        Dictionary<FrameFlowStage, ArraySegment<FlowAction>> members)
    {
        this.auxiliary = auxiliary;
        this.galleries = galleries;
        this.status = status;
        this.members = members;
        Gaps = gaps;
    }

    internal static FrameFlowDocument Prepare(FrameFlowDocument document, FlowInventory inventory)
    {
        var stages = document.Stages;
        if (!TryStageMembers(stages, inventory.Actions, out var members, out var missing))
            throw new InvalidOperationException("阶段范围与捕获原生动作不一致。");
        var handoffs = stages.SelectMany(s => s.Inputs).ToArray();
        var linkedQueues = handoffs.SelectMany(h => new[] { h.Producer.Queue, h.Consumer.Queue }).ToHashSet();
        var presented = stages.SelectMany(s => s.Textures.Where(t => t.Binding.Position?.Binding == "PIX_BINDING_BACKBUFFER" &&
            members[s].Any(a => a.Index == t.Fact.Index && a.Kind == "Present"))).ToArray();
        var auxiliary = new Dictionary<FrameFlowStage, string>();
        foreach (var group in stages.GroupBy(s => s.Queue))
        {
            var groupStages = group.ToArray();
            // This exact DXGI proxy is an auxiliary path in captures with a separate Present queue.
            // General copies remain visible, including copies with incomplete evidence.
            bool proxyQueue = !linkedQueues.Contains(group.Key) &&
                presented.Any(t => t.Fact.Queue != group.Key && t.Fact.ResourceName != DxgiProxy) &&
                groupStages.All(IsProxyCopy);
            foreach (var stage in groupStages)
            {
                if (handoffs.Any(h => Contains(stage, h.Producer) || Contains(stage, h.Consumer))) continue;
                if (members[stage].All(a => a.Kind == "Resolve" && FrameEvents.Api(a.Name) == "ResolveQueryData"))
                    auxiliary.Add(stage, "查询结果读回");
                else if (proxyQueue)
                    auxiliary.Add(stage, $"复制目标 · {DxgiProxy}");
            }
        }
        var galleries = stages.ToDictionary(s => s, s => SelectGallery(document, s, handoffs));
        var status = new Dictionary<FrameFlowStage, string>();
        foreach (var stage in stages)
        {
            bool compute = members[stage].Any(a => a.Kind == "Dispatch");
            var hdr = galleries[stage].FirstOrDefault(t => t.Binding.Role == "Output" &&
                t.Fact.ResourceName?.Contains("HDR", StringComparison.OrdinalIgnoreCase) == true);
            bool missingConsumer = compute
                ? !handoffs.Any(h => Contains(stage, h.Producer))
                : hdr != null && !handoffs.Any(h => h.Producer.Resource == hdr.Fact.Resource && Contains(stage, h.Producer));
            if (missingConsumer)
                status.Add(stage, "中间结果 · 后续使用待核实");
            else if (!string.IsNullOrWhiteSpace(stage.Caveat))
                status.Add(stage, "存在取证缺口");
        }
        var gaps = stages.Where(s => !string.IsNullOrWhiteSpace(s.Caveat)).GroupBy(s => GapCategory(s.Caveat))
            .Select(g => $"{g.Key} · {g.Count()} 段").ToArray();
        return document with
        {
            Presentation = new(auxiliary, galleries, status, gaps, members),
            Covered = stages.Sum(s => s.ActionCount), MissingRanges = missing, PendingQueues = inventory.PendingQueues,
        };

        bool IsProxyCopy(FrameFlowStage stage)
        {
            var outputs = stage.Textures.Where(t => t.Binding.Role == "Output").ToArray();
            return outputs.Length > 0 && outputs.All(t => t.Fact.ResourceName == DxgiProxy &&
                t.Binding.Position?.Binding == "PIX_BINDING_COPY_DST" && presented.All(p => p.Fact.Resource != t.Fact.Resource))
                && members[stage].All(a => a.Kind == "Copy" && FrameEvents.Api(a.Name) is "CopyResource" or "CopyTextureRegion"
                    && outputs.Any(t => t.Fact.Index == a.Index && t.Fact.Queue == a.Queue));
        }
    }

    internal static bool TryStageMembers(FrameFlowStage[] stages, FlowAction[] actions,
        out Dictionary<FrameFlowStage, ArraySegment<FlowAction>> members, out FlowMissingRange[] missing)
    {
        members = [];
        missing = [];
        var offsets = actions.Index().ToDictionary(p => (p.Item.Queue, p.Item.Index), p => p.Index);
        var gaps = new List<FlowMissingRange>();
        int cursor = 0;
        foreach (var stage in stages)
        {
            if (stage == null || stage.ActionCount <= 0 || !offsets.TryGetValue((stage.Queue, stage.First), out int start) ||
                start < cursor || stage.ActionCount > actions.Length - start)
                return false;
            int end = start + stage.ActionCount - 1;
            if (actions[end].Queue != stage.Queue || actions[end].Index != stage.Last)
                return false;
            AddMissing(start);
            members.Add(stage, new(actions, start, stage.ActionCount));
            cursor = end + 1;
        }
        AddMissing(actions.Length);
        missing = gaps.ToArray();
        return true;

        void AddMissing(int end)
        {
            while (cursor < end)
            {
                int first = cursor++;
                while (cursor < end && actions[cursor].Queue == actions[first].Queue) cursor++;
                gaps.Add(new(actions[first].Queue, actions[first].Index, actions[cursor - 1].Index, cursor - first));
            }
        }
    }

    internal IEnumerable<FrameFlowStage> Stages(FrameFlowDocument document, FrameFlowView view, bool includeAuxiliary = false) =>
        view == FrameFlowView.Full ? document.Stages : document.Stages.Where(s => !IsAuxiliary(s))
            .Concat(includeAuxiliary ? document.Stages.Where(IsAuxiliary) : []);

    internal bool IsAuxiliary(FrameFlowStage stage) => auxiliary.ContainsKey(stage);
    internal string? AuxiliaryReason(FrameFlowStage stage) => auxiliary.GetValueOrDefault(stage);
    internal FrameFlowTexture[] Gallery(FrameFlowStage stage) => galleries.TryGetValue(stage, out var gallery)
        ? gallery : SelectGallery(null, stage, stage.Inputs);
    internal (FrameFlowTexture[] Main, FrameFlowTexture[] More) Media(FrameFlowStage stage)
    {
        var gallery = Gallery(stage);
        if (gallery.Length == 0) return ([], []);
        var outputs = gallery.Where(t => t.Binding.Role == "Output" && t.Presentation != "detail").ToArray();
        if (outputs.Length == 0) return ([], gallery);
        var declared = (stage.Algorithm?.Outputs ?? []).Select(r => r.Fact).ToHashSet();
        var provenProcess = ProcessEdges(stage).SelectMany(e => new[] { e.Producer.Index, e.Consumer.Index }).ToHashSet();
        int representative = NavigationAction(stage)?.Index ?? stage.Last;
        var requiredEvents = outputs.Where(t => t.Fact.Index == representative || t.Label != null ||
            t.Before != null || declared.Contains(t.Fact) || provenProcess.Contains(t.Fact.Index))
            .Select(t => t.Fact.Index).ToHashSet();
        if (requiredEvents.Count == 0) requiredEvents.Add(outputs.Max(t => t.Fact.Index));
        var main = outputs.Where(t => requiredEvents.Contains(t.Fact.Index)).OrderBy(t => t.Fact.Index).ToArray();
        return (main, gallery.Except(main).ToArray());
    }

    internal (FrameFlowTexture Input, FrameFlowTexture Output)? Transformation(FrameFlowDocument document, FrameFlowStage stage)
    {
        foreach (var output in Gallery(stage).Where(t => t.Before == null && t.Binding.Role == "Output" && t.Presentation != "detail"))
        {
            // The stage's displayed result must be written by the event which reads the incoming resource.
            var input = stage.Inputs.Where(link => link.Consumer.Queue == output.Fact.Queue && link.Consumer.Index == output.Fact.Index &&
                    link.Producer.Resource != output.Fact.Resource)
                .SelectMany(link => document.Stages.Where(s => Contains(s, link.Producer)).SelectMany(Gallery)
                    .Where(t => t.Fact == link.Producer && t.Before == null))
                .FirstOrDefault();
            if (input != null) return (input, output);
        }
        return null;
    }

    internal static PassHandoff[] ProcessEdges(FrameFlowStage stage) =>
        stage.Inputs.Where(link => Contains(stage, link.Producer) && Contains(stage, link.Consumer) &&
            link.Producer.Index < link.Consumer.Index)
            .Distinct().OrderBy(link => link.Consumer.Index).ThenBy(link => link.Producer.Index).ToArray();

    internal static FrameFlowTexture[] AnimationFrames(FrameFlowStage stage)
    {
        var pairs = stage.Textures.Where(t => t.Before is { } earlier && Comparable(earlier, t) &&
            t.Sha256 != null && earlier.Sha256 != null).OrderBy(t => t.Fact.Index).ToArray();
        var paths = new Dictionary<object, FrameFlowTexture[]>();
        FrameFlowTexture[] best = [];
        foreach (var next in pairs)
        {
            var before = next.Before!;
            var path = paths.GetValueOrDefault(MediaKey(before)) ?? [before];
            FrameFlowTexture[] frames = [..path, next with { Before = null }];
            var key = MediaKey(next);
            if (!paths.TryGetValue(key, out var previous) || previous.Length < frames.Length) paths[key] = frames;
            if (frames.Length > best.Length) best = frames;
        }
        return best.Length >= 3 && best.Select(t => t.Sha256).Distinct().Count() >= 3 ? best : [];
    }

    internal FlowAction? NavigationAction(FrameFlowStage stage)
    {
        if (!members.TryGetValue(stage, out var native)) return null;
        var replayable = native.Where(a => a.ReplayGlobalId.HasValue &&
            !Regex.IsMatch(a.Name, @"^Dispatch\(\s*(?:0\s*,|\d+\s*,\s*0\s*,|\d+\s*,\s*\d+\s*,\s*0\s*\))")).ToArray();
        return replayable.LastOrDefault(a => a.Kind == "Present") ??
            replayable.LastOrDefault(a => a.Kind == "Draw") ??
            replayable.LastOrDefault(a => a.Kind == "Dispatch") ?? replayable.LastOrDefault();
    }
    internal string? EvidenceStatus(FrameFlowStage stage) => status.GetValueOrDefault(stage);
    internal FlowAction[] EvidenceActions(FrameFlowStage stage)
    {
        if (stage.Proofs is { Length: > 0 } proofs) return proofs;
        if (!members.TryGetValue(stage, out var native)) return [];
        return native.Count <= 24 ? native.ToArray() : native.Take(12).Concat(native.TakeLast(12)).ToArray();
    }
    internal string Coverage(FrameFlowDocument document, FrameFlowView view, bool auxiliaryExpanded = false) =>
        $"{document.Coverage} · 已折叠 {(view == FrameFlowView.Overview && !auxiliaryExpanded ? AuxiliaryActions : 0)} 个辅助动作";

    internal static string Outcome(FrameFlowDocument document)
    {
        if (document.Outcome is { Length: > 0 } outcome) return outcome;
        var sentences = Regex.Split(document.Summary ?? "", @"(?<=[。！？；])|\r?\n")
            .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        return sentences.FirstOrDefault(s => s.StartsWith("最终", StringComparison.Ordinal) ||
            s.StartsWith("呈现", StringComparison.Ordinal))?.TrimEnd('；') ??
            sentences.FirstOrDefault(s => !Regex.IsMatch(s, @"^覆盖\s*\d")) ?? sentences.FirstOrDefault() ?? "";
    }

    internal static string Description(FrameFlowStage stage)
    {
        if (stage.Technical != null) return stage.Summary;
        // Legacy drafts mixed intent with API names and bindings. Keep their original wording in evidence.
        var sentence = Regex.Split(stage.Summary, @"(?<=[。！？；])|\r?\n").FirstOrDefault() ?? "";
        sentence = Regex.Replace(sentence, @"(?:在\s*)?\s*\[(?:纹理|资源|Global ID)\s*#?\d+(?:[–-]\d+)?\]", "");
        sentence = Regex.Replace(sentence, @"(?:\s*的)?\s*\b(?:RTV\d+|DXGI_FORMAT_\w+|[DR]\d+(?:G\d+)?(?:B\d+)?(?:A\d+)?_(?:FLOAT|UINT|UNORM|TYPELESS))\b\s*", "");
        sentence = Regex.Replace(sentence, @"\b\w+CS\b", "计算着色器");
        return Regex.Replace(sentence, @"\s*[；，]?\s*(?:Dispatch|DrawIndexedInstanced)\([^)]*\)[。.]?$", "。").TrimEnd('；');
    }

    internal static bool Contains(FrameFlowStage stage, PassFact fact) =>
        fact.Queue == stage.Queue && fact.Index >= stage.First && fact.Index <= stage.Last;

    private static string GapCategory(string gap)
    {
        if (Regex.IsMatch(gap, @"动态|bindless|描述符索引", RegexOptions.IgnoreCase)) return "动态描述符或 bindless 绑定待核实";
        if (gap.Contains("没有独立回放位置", StringComparison.Ordinal)) return "部分动作缺少独立回放位置";
        return "其他回放或资源证据缺口";
    }

    internal static bool Comparable(FrameFlowTexture a, FrameFlowTexture b) =>
        a.Fact.Queue == b.Fact.Queue && a.Fact.Index < b.Fact.Index && a.Fact.Resource == b.Fact.Resource &&
        a.Binding.Position != null && a.Binding.Position == b.Binding.Position &&
        (a.Binding.View ?? a.ReplayedView) is { } view && view == (b.Binding.View ?? b.ReplayedView) &&
        a.Binding.Format == b.Binding.Format && a.Point != null && a.Point == b.Point && a.Channel == b.Channel &&
        (a.Width ?? a.Binding.Width) == (b.Width ?? b.Binding.Width) &&
        (a.Height ?? a.Binding.Height) == (b.Height ?? b.Binding.Height) &&
        a.Range == b.Range && a.Mapping != null && a.Mapping == b.Mapping;

    private static FrameFlowTexture[] SelectGallery(FrameFlowDocument? document, FrameFlowStage stage, PassHandoff[] handoffs)
    {
        var candidates = stage.Textures.Select(t => t.Before is { } before && !Comparable(before, t) ? t with { Before = null } : t);
        var distinct = candidates.GroupBy(MediaKey).Select(group => group
            .OrderByDescending(t => t.Before != null).ThenByDescending(t => t.Presentation == "primary")
            .Select(t => group.Any(x => x.Presentation == "primary") ? t with { Presentation = "primary" } : t).First()).ToArray();
        var pairedBaselines = distinct.Select(t => t.Before).OfType<FrameFlowTexture>().Select(MediaKey).ToHashSet();
        var primaryBaselines = distinct.Where(t => t.Presentation == "primary").Select(MediaKey).ToHashSet();
        var gallery = distinct.Where(t => t.Before != null || !pairedBaselines.Contains(MediaKey(t)))
            .Select(t => t.Before is { } before && primaryBaselines.Contains(MediaKey(before)) ? t with { Presentation = "primary" } : t);
        var outcome = document == null ? "" : Outcome(document);
        return gallery.OrderByDescending(t => t.Presentation == "primary")
            .ThenByDescending(t => t.Binding.Role == "Output")
            .ThenByDescending(t => t.Presentation != "detail")
            // A legacy GBuffer draft can explicitly identify BaseColor in the displayed debug view.
            // The corresponding captured output illustrates it without creating a resource handoff.
            .ThenByDescending(t => outcome.Contains("GBuffer", StringComparison.OrdinalIgnoreCase) &&
                outcome.Contains("BaseColor", StringComparison.OrdinalIgnoreCase) &&
                t.Fact.ResourceName?.Contains("GBuffer", StringComparison.OrdinalIgnoreCase) == true &&
                t.Fact.ResourceName.Contains("BaseColor", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(t => handoffs.Any(h => h.Producer == t.Fact)).ToArray();
    }

    private static object MediaKey(FrameFlowTexture t) => new
    {
        t.Fact.Queue, t.Fact.Index, t.Fact.Global, t.Fact.Resource,
        t.Binding.Position, Slot = t.Binding.Position == null ? t.Binding.Slot : null,
        t.Binding.View, t.Binding.Format, t.Binding.Role, t.Point, t.Channel, t.Range, t.Mapping, t.Sha256,
    };
}
