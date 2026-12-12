namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    // A missing edge never proves that its source is auxiliary. Start at the
    // actual backbuffers, include earlier writes to their versions, and walk
    // verified incoming handoffs at the contributing events.
    private static FrameFlowReview[] ClassifyFlowReview(FrameFlowDocument doc, FrameFlowDraft draft,
        IEnumerable<FrameFlowReview> findings)
    {
        var edges = doc.Stages.SelectMany(s => s.Inputs).ToLookup(l => (l.Consumer.Queue, l.Consumer.Index));
        var critical = new HashSet<(uint Queue, int Index)>();
        var resources = new HashSet<ulong>();
        var objects = new HashSet<ulong>();
        var pending = new Queue<PassFact>(draft.Inventory.Actions.Where(a => a.Kind == "Present")
            .SelectMany(a => draft.Bindings.GetValueOrDefault((a.Queue, a.Index)) ?? [])
            .Where(f => f.Binding.Position?.Binding == "PIX_BINDING_BACKBUFFER"));
        var visited = new HashSet<PassFact>();
        while (pending.TryDequeue(out var read))
        {
            if (!visited.Add(read)) continue;
            resources.Add(read.Resource);
            if (read.NativeObject != 0) objects.Add(read.NativeObject);
            Mark(read.Queue, read.Index);
            if (draft.History.TryGetValue(read.Resource, out var history))
                foreach (var u in history.Where(u => u.Kind is UsageKind.Write or UsageKind.ReadWrite or UsageKind.Clear &&
                             (u.Target.Context.Id != read.Queue || u.Target.Index <= read.Index)))
                    Mark(u.Target.Context.Id, u.Target.Index);
        }
        void Mark(uint queue, int index)
        {
            if (!critical.Add((queue, index))) return;
            foreach (var edge in edges[(queue, index)]) pending.Enqueue(edge.Producer);
        }
        return findings.Concat(CheckSampledOrigins()).Select(Classify).Distinct().OrderByDescending(r => r.Blocking).ToArray();

        IEnumerable<FrameFlowReview> CheckSampledOrigins()
        {
            foreach (var stage in doc.Stages)
            {
                foreach (var step in (stage.Steps ?? []).Where(s => critical.Contains((stage.Queue, s.Action.Index))))
                {
                    int index = step.Action.Index;
                    if (step.Action.Kind is "Draw" or "Dispatch" && !(draft.ShaderText.Values.Any(s => s.Queue == stage.Queue && s.Index == index &&
                            s.Stage is "PS" or "CS")) && (draft.Bindings.GetValueOrDefault((stage.Queue, index)) ?? []).Any(f =>
                            f.Binding.Role == "Output" && f.Binding.Slot != "Depth" && (resources.Contains(f.Resource) || objects.Contains(f.NativeObject))))
                        yield return new(stage.Queue, index, "main-shader", "需核实此画面写入步骤如何生成颜色。",
                            "读取本事件实际执行的像素或计算 Shader，并在卡面说明已证实的计算。");
                    bool sampled = draft.ShaderText.Values.Any(s => s.Queue == stage.Queue && s.Index == index &&
                        s.Code.Contains("call %dx.types.Handle @dx.op.createHandleFromHeap", StringComparison.Ordinal) &&
                        (s.Code.Contains("@dx.op.textureLoad", StringComparison.Ordinal) || s.Code.Contains("@dx.op.sample", StringComparison.Ordinal)));
                    if (!sampled || (stage.Algorithm?.Inputs ?? []).Any(i => i.Fact.Index == index && i.Fact.Binding.Kind == "Texture")) continue;
                    var comparison = stage.Comparisons?.FirstOrDefault(c => c.Index == index && VerifiedComparison(stage, c));
                    yield return new(stage.Queue, index, comparison == null ? "main-sampled-input" : "sampled-identity",
                        comparison == null ? "最终画面的计算使用动态纹理，尚缺能解释其来源的证据。" :
                            "采样对照支持卡片上的计算说明，实际描述符身份待核实。",
                        comparison == null ? "核对实际读取，或在候选输入和本步输出的同一子资源读取多个有区分度的像素，并说明复算依据。" : null,
                        comparison?.SourceResourceId, comparison?.SourceSlot, Blocking: comparison == null, Impact: comparison?.Explanation);
                }
            }
        }

        bool VerifiedComparison(FrameFlowStage stage, FlowSampleComparison c)
        {
            if (c.SourceIndex >= c.Index || string.IsNullOrWhiteSpace(c.Explanation) || c.Explanation.Length > 600 ||
                !OperationAnchor(c.ShaderAnchor) ||
                !draft.ShaderText.Values.Any(s => s.Queue == stage.Queue && s.Index == c.Index && !string.IsNullOrWhiteSpace(c.ShaderAnchor) &&
                    s.Code.Contains(c.ShaderAnchor, StringComparison.Ordinal))) return false;
            var pairs = (from src in draft.Texels where Sample(src, c.SourceIndex, c.SourceResourceId, c.SourceSlot)
                from dst in draft.Texels where Sample(dst, c.Index, c.ResourceId, c.Slot) && src.Point == dst.Point &&
                    src.Fact.Binding.Role == "Output" && dst.Fact.Binding.Role == "Output"
                select (src, dst)).ToArray();
            return pairs.GroupBy(p => (p.src.Fact, p.dst.Fact, p.src.Point.Mip, p.src.Point.Slice, p.src.Point.Depth, p.src.Point.Sample))
                .Any(g => g.Select(p => p.src.RawBits).Distinct().Count() >= 2 && g.Select(p => p.dst.RawBits).Distinct().Count() >= 2);

            bool Sample(FlowTexel t, int index, string resource, string slot) => t.Fact.Queue == stage.Queue && t.Fact.Index == index &&
                t.Fact.Resource.ToString() == resource && t.Fact.Binding.Slot == slot;
        }

        FrameFlowReview Classify(FrameFlowReview finding)
        {
            var stage = doc.Stages.FirstOrDefault(s => s.Queue == finding.Queue && s.First <= finding.Index && s.Last >= finding.Index);
            if (stage == null) return finding;
            var key = (finding.Queue, finding.Index);
            var facts = draft.Bindings.GetValueOrDefault(key) ?? [];
            var bound = facts.FirstOrDefault(f => f.Resource.ToString() == finding.ResourceId &&
                (finding.Slot == null || f.Binding.Slot == finding.Slot));
            var row = finding with { Slot = finding.Slot ?? bound?.Binding.Slot };
            var note = stage.LocalGaps?.FirstOrDefault(g => g != null && g.Code == row.Code && g.Index == row.Index &&
                (row.ResourceId == null || g.ResourceId == row.ResourceId) && (g.Slot == null || row.Slot == null || g.Slot == row.Slot) &&
                !string.IsNullOrWhiteSpace(g.Reason) && g.Reason.Length <= 600 && HasFlowAnchor(draft, row.Queue, row.Index, g.Anchor));
            bool keyResource = bound != null && (resources.Contains(bound.Resource) ||
                bound.NativeObject != 0 && objects.Contains(bound.NativeObject));
            bool shaderStep = (stage.Steps ?? []).Any(s => s.Action.Index == row.Index && s.Source == "shader" &&
                s.Anchor != null && HasFlowAnchor(draft, row.Queue, row.Index, s.Anchor));
            bool hasOutput = facts.Any(f => f.Binding.Role == "Output" && (RecordedWrite(draft, f) || draft.PixelWrites.ContainsKey(f)));
            bool laterWrite = bound != null && RecordedWrite(draft, bound) && draft.History[bound.Resource].Any(u =>
                u.Target.Context.Id == bound.Queue && u.Target.Index > bound.Index &&
                u.Kind is UsageKind.Write or UsageKind.ReadWrite or UsageKind.Clear);
            string? local = row.Code switch
            {
                "shader-symbol-only" when !critical.Contains(key) => "已定位入口，局部算法尚待查证。",
                "output-use" when keyResource && laterWrite && note != null => note.Reason,
                "output-use" when !keyResource && bound != null && (RecordedWrite(draft, bound) || draft.PixelWrites.ContainsKey(bound)) &&
                    stage.Algorithm?.Outputs.Any(o => Same(o.Fact, bound) && !string.IsNullOrWhiteSpace(o.Purpose)) == true
                    => "本步产出和用途已定位，后续读者待核实。",
                "output-write" or "output-preview" or "omission-proof" when !keyResource && bound != null && hasOutput &&
                    !RecordedWrite(draft, bound) && !draft.PixelWrites.ContainsKey(bound) =>
                    "已核实本步骤的其他产出，此附件只确认了绑定。",
                "stage-outputs" or "step-bindings" when !critical.Contains(key) && shaderStep => note?.Reason,
                "resource-handoff" or "input-source" or "step-inputs" when !critical.Contains(key) && !keyResource &&
                    (shaderStep || hasOutput) => note?.Reason,
                "evidence-gap" when !critical.Any(a => a.Queue == stage.Queue && a.Index >= stage.First && a.Index <= stage.Last) => note?.Reason,
                "unused-channel" => "参与计算的通道已有依据，该未使用分量的含义待核实。",
                _ => null
            };
            return local == null ? row : row with { Blocking = false, Impact = local, Slot = row.Slot ?? note?.Slot };
        }
    }
}
