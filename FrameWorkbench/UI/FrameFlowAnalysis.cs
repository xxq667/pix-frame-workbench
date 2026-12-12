using System.Text.RegularExpressions;

namespace FrameWorkbench;

internal sealed record FlowStepProposal(int Index, string Title, string Calculation, string Source, string? Anchor);
internal sealed record FrameFlowStep(FlowAction Action, string Title, string Calculation, string Source, string? Anchor);
internal sealed record FrameFlowChannel(string Channel, string? Label = null, string? Description = null, int? EvidenceIndex = null, string? Anchor = null, uint? EvidenceQueue = null, bool? Participates = null);
internal sealed record FrameFlowReview(uint Queue, int Index, string Code, string Message,
    string? NextAction = null, string? ResourceId = null, string? Slot = null, TextureViewRange? View = null, int? LastIndex = null,
    bool Blocking = true, string? Impact = null)
{
    public string Key => $"{Queue}/{Index}/{Code}/{ResourceId}/{Slot}";
    internal (uint Queue, int Index, string? Resource, TextureViewRange? View, bool Blocking) ResourceVersion =>
        (Queue, Index, ResourceId, View, Blocking);
}
internal sealed record FlowLocalGap(int Index, string Code, string Reason, string Anchor, string? ResourceId = null, string? Slot = null);
internal sealed record FlowSampleComparison(int Index, string ResourceId, string Slot, int SourceIndex, string SourceResourceId,
    string SourceSlot, string ShaderAnchor, string Explanation);
internal sealed record FlowTexel(PassFact Fact, PixTexturePoint Point, string Value, string RawBits);
internal sealed record FlowResourceProposal(int Index, string ResourceId, string Slot, string Purpose, string? Use = null);
internal sealed record FlowOmissionProposal(int Index, string ResourceId, string Slot, string Reason, string? Anchor = null);
internal sealed record FlowAlgorithmProposal(FlowResourceProposal[]? Inputs, FlowResourceProposal[]? Outputs,
    FlowOmissionProposal[]? Omissions = null);
internal sealed record FrameFlowResource(PassFact Fact, string Purpose, string? Use, string? SampleHex = null);
internal sealed record FrameFlowOmission(PassFact Fact, string Reason, string? Anchor = null);
internal sealed record FrameFlowAlgorithm(FrameFlowResource[] Inputs, FrameFlowResource[] Outputs, FrameFlowOmission[] Omissions);

internal sealed partial class EventNavigation
{
    // An entry point locates the pass but cannot establish the operation executed by it.
    internal static bool OperationAnchor(string? anchor)
    {
        if (string.IsNullOrWhiteSpace(anchor)) return false;
        string part = anchor.Trim();
        return !Regex.IsMatch(part, @"^(?:;|//|/\*|declare\b|define\b|EntryFunctionName\b|shader hash\b)") &&
            !Regex.IsMatch(part, @"^[@%]?[A-Za-z_][A-Za-z_0-9.$:]*\s*(?:\(\s*\))?$") &&
            Regex.IsMatch(part, @"(?:[=+*/<>()[\]&|]|(?:\b(?:call|extractvalue|store|load|br|fcmp|icmp|mul|return|select|phi)\b\s+))");
    }

    private static FrameFlowStep[]? BuildFlowSteps(FlowRange stage, FlowAction[] members, FrameFlowDraft draft)
    {
        if (stage.Steps is not { Length: > 0 } steps) return null;
        var local = members.ToDictionary(a => a.Index);
        return steps.Select(step =>
        {
            if (step == null || !local.TryGetValue(step.Index, out var action))
                throw new ArgumentException("算法步骤必须引用所属阶段的原生事件行。");
            string source = step.Source ?? "";
            string? anchor = OptionalText(step.Anchor, 320);
            bool proved = source switch
            {
                "api" => true,
                "shader" => anchor != null && draft.ShaderText.Any(s => s.Key.Queue == action.Queue && s.Key.Index == action.Index && s.Value.Code.Contains(anchor, StringComparison.Ordinal)),
                "pipeline" => draft.Bindings.TryGetValue((action.Queue, action.Index), out var bindings) && bindings.Length > 0,
                "preview" => draft.Media.Values.Any(t => t.Fact.Queue == action.Queue && t.Fact.Index == action.Index),
                _ => false,
            };
            if (!proved)
                throw new ArgumentException($"步骤「{step.Title}」缺少队列 {action.Queue} / 原生行 {action.Index} 的 {source} 证据。");
            return new FrameFlowStep(action, RequiredText(step.Title, 120), RequiredText(step.Calculation, 520), source, anchor);
        }).OrderBy(s => s.Action.Index).ToArray();
    }

    private static FrameFlowAlgorithm? BuildFlowAlgorithm(FlowRange stage, FrameFlowDraft draft)
    {
        if (stage.Algorithm is not { } algorithm) return null;
        var inputs = (algorithm.Inputs ?? []).Select(r => Resource(r, output: false)).ToArray();
        var outputs = (algorithm.Outputs ?? []).Select(r => Resource(r, output: true)).ToArray();
        var omissions = (algorithm.Omissions ?? []).Select(r =>
        {
            if (r == null) throw new ArgumentException("附件省略须引用已观察的绑定。");
            return new FrameFlowOmission(Fact(r.Index, r.ResourceId, r.Slot, output: true), RequiredText(r.Reason, 500), OptionalText(r.Anchor, 320));
        }).ToArray();
        return new(inputs.Distinct().ToArray(), outputs.Distinct().ToArray(), omissions.Distinct().ToArray());

        FrameFlowResource Resource(FlowResourceProposal proposal, bool output)
        {
            if (proposal == null) throw new ArgumentException("输入或输出须引用已观察的绑定。");
            if (proposal.Use is not (null or "external" or "terminal" or "downstream" or "frame-end" or "unresolved"))
                throw new ArgumentException("资源用途类型须为 external、terminal、downstream、frame-end 或 unresolved。");
            return new(Fact(proposal.Index, proposal.ResourceId, proposal.Slot, output),
                RequiredText(proposal.Purpose, 520), proposal.Use);
        }

        PassFact Fact(int index, string resource, string slot, bool output)
        {
            if (index < stage.FirstIndex || index > stage.LastIndex ||
                !ulong.TryParse(resource, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id))
                throw new ArgumentException("算法资源须引用阶段内的原生行和十进制资源 ID。");
            var matching = (draft.Bindings.GetValueOrDefault((stage.Queue, index)) ?? [])
                .Where(f => f.Resource == id && f.Binding.Slot == slot &&
                    (output ? f.Binding.Role == "Output" : f.Binding.Role == "Input" || f.Binding.Slot.Contains("读写", StringComparison.Ordinal) ||
                        draft.History.TryGetValue(f.Resource, out var history) && history.Any(a => a.Id == f.Global &&
                            a.Slot == f.Binding.Slot && a.Kind == UsageKind.ReadWrite)))
                .Take(2).ToArray();
            return matching.Length == 1 ? matching[0] :
                throw new ArgumentException($"队列 {stage.Queue} 行 {index} 资源 #{id} 的槽位「{slot}」缺少唯一取证，请先检查该事件。");
        }
    }

    private static FrameFlowReview[] ReviewStages(FrameFlowDocument document, FrameFlowDraft draft)
    {
        var review = new List<FrameFlowReview>();
        var links = document.Stages.SelectMany(s => s.Inputs).ToArray();
        var actions = draft.Inventory.Actions.ToLookup(a => a.Queue);
        var candidates = draft.Inventory.Candidates.ToLookup(c => c.Queue);
        foreach (var stage in document.Stages)
        {
            if (document.Presentation.IsAuxiliary(stage)) continue;
            var members = actions[stage.Queue].Where(a => a.Index >= stage.First && a.Index <= stage.Last).ToArray();
            var workload = members.Where(a => a.Kind is "Draw" or "Dispatch" or "Indirect" or "Acceleration").ToArray();
            var algorithm = stage.Algorithm;
            if (Regex.IsMatch(stage.Title, @"^(?:Global ID|EID|Pass\s*\d|Draw\w*\s*\(|Dispatch\w*\s*\(|绘制大量几何|待调查)"))
                Add(stage.First, "stage-title", "阶段用途仍需说明。", "用已核实的画面或数据贡献命名。");
            if (workload.Length > 0 && stage.Steps is not { Length: > 0 })
                Add(stage.First, "stage-steps", "本段缺少关键计算或绘制步骤。", "检查代表事件的 Shader 和绑定。");
            foreach (var step in (stage.Steps ?? []).Where(s => s.Source == "shader" && !OperationAnchor(s.Anchor)))
                Add(step.Action.Index, "shader-symbol-only", $"「{step.Title}」只定位了 Shader，计算逻辑待核实。",
                    "引用实际加载、分量提取、比较、运算或写出指令，并核对所在分支与绑定。");
            if (workload.Length > 0 && algorithm?.Outputs is not { Length: > 0 })
                Add(stage.First, "stage-outputs", "核心工作缺少已定位的关键产出。", "检查关键 Draw/Dispatch 的 RTV、DSV、UAV 或缓冲区。");

            foreach (var candidate in candidates[stage.Queue].Where(c => c.LastIndex >= stage.First &&
                         c.FirstIndex <= stage.Last && RequiresInspection(c.First)))
            {
                int first = Math.Max(stage.First, candidate.FirstIndex), last = Math.Min(stage.Last, candidate.LastIndex);
                var steps = (stage.Steps ?? []).Where(s => s.Action.Index >= first && s.Action.Index <= last).ToArray();
                if (!steps.Any(s => draft.Bindings.GetValueOrDefault((stage.Queue, s.Action.Index)) is { Length: > 0 } ||
                        s.Source == "shader" && s.Anchor != null && HasFlowAnchor(draft, stage.Queue, s.Action.Index, s.Anchor)))
                    review.Add(new(stage.Queue, first, "boundary-inspection", $"原生行 {first}–{last} 的 {candidate.First.Kind} 需要独立代表步骤和有效绑定。",
                        "在此连续范围内检查代表行，并把执行用途写入可跳转的步骤。", LastIndex: last));
            }
            foreach (var region in ObservedUavRegions(draft, stage))
                if (!(stage.Steps ?? []).Any(s => s.Action.Index >= region.First && s.Action.Index <= region.Last))
                    Add(region.First, "uav-boundary", $"行 {region.First}–{region.Last} 的 UAV 绑定发生变化。",
                        "检查变化后的 UAV 写入，并在这个范围内记录步骤。");

            if (algorithm != null)
            {
                foreach (var input in algorithm.Inputs)
                    if (!(input.Use == "external" && HasExternalInputHistory(input.Fact)) &&
                        !CoversRead(input.Fact, links))
                        Add(input.Fact.Index, "input-source", $"输入 #{input.Fact.Resource} 的来源待核实。",
                            "查当前子资源的最近写入，或说明可证实的外部/历史输入。", input.Fact.Resource);
                foreach (var output in algorithm.Outputs)
                {
                    if (output.Fact.Binding.Kind == "Buffer" && (!RecordedWrite(draft, output.Fact) ||
                        output.SampleHex == null && output.Fact.Binding.Bytes == null))
                        Add(output.Fact.Index, "buffer-output", $"缓冲区 #{output.Fact.Resource} 需要实际写入与数据依据。",
                            "核对资源历史及输出数据或原生字节范围。", output.Fact.Resource);
                    if (!(output.Use == "terminal" && members.Any(a => a.Index == output.Fact.Index && a.Kind == "Present")) &&
                        !(output.Use == "frame-end" && NoLaterReader(draft, output.Fact)) &&
                        !links.Any(link => Same(link.Producer, output.Fact)))
                        Add(output.Fact.Index, "output-use", $"产出 #{output.Fact.Resource} 的下游用途待核实。",
                            "追踪读者及可能的覆盖写入，必要时核对队列 fence。", output.Fact.Resource);
                }
            }

            foreach (var step in stage.Steps ?? [])
            {
                var facts = draft.Bindings.GetValueOrDefault((stage.Queue, step.Action.Index)) ?? [];
                if (RequiresInspection(step.Action) && facts.Any(f => f.Binding.Role == "Output" &&
                        RecordedWrite(draft, f)) && !(algorithm?.Outputs.Any(o => o.Fact.Index == step.Action.Index) ?? false))
                    Add(step.Action.Index, "step-output", $"「{step.Title}」需要说明实际产出及用途。", "定位该步骤的输出和实际消费者。");
            }
            if (stage.Steps is { Length: > 0 })
                foreach (var step in stage.Steps.Where(s => s.Action.Kind is "Draw" or "Dispatch" or "Indirect"))
                {
                    var facts = draft.Bindings.GetValueOrDefault((stage.Queue, step.Action.Index)) ?? [];
                    if (facts.Length == 0)
                        Add(step.Action.Index, "step-bindings", $"「{step.Title}」的有效绑定待核实。", "核对该事件的实际输入与输出。");
                    else if (facts.Any(f => f.Binding.Role == "Input" && f.Binding.Kind == "Texture") &&
                        !(algorithm?.Inputs.Any(r => r.Fact.Index == step.Action.Index) ?? false))
                        Add(step.Action.Index, "step-inputs", $"「{step.Title}」的关键纹理输入待说明。", "按实际用途声明关键输入并追踪其来源。");
                }

            var outputEvents = (algorithm?.Outputs ?? []).Select(r => r.Fact.Index)
                .Concat(stage.Steps?.Select(s => s.Action.Index) ?? [])
                .Concat(stage.Textures.Where(t => t.Binding.Role == "Output").Select(t => t.Fact.Index)).Distinct();
            foreach (int index in outputEvents)
                foreach (var output in (draft.Bindings.GetValueOrDefault((stage.Queue, index)) ?? [])
                    .Where(f => f.Binding is { Kind: "Texture", Role: "Output" }))
                {
                    bool imaged = stage.Textures.Any(t => Same(t.Fact, output) && ValidOutputPoint(t) &&
                        t.Presentation == "primary");
                    if (!imaged && !(algorithm?.Omissions.Any(o => Same(o.Fact, output) && SupportedOmission(draft, o)) ?? false))
                        review.Add(new(stage.Queue, index, "output-preview", $"缺少 #{output.Resource} · {output.Binding.Slot} 的回放图。",
                            "按实际槽位和子资源取图，或解释该附件为何无需展示。", output.Resource.ToString(), output.Binding.Slot, output.Binding.View));
                }

            foreach (var omission in algorithm?.Omissions ?? [])
                if (!SupportedOmission(draft, omission))
                    Add(omission.Fact.Index, "omission-proof", $"省略 {omission.Fact.Binding.Slot} 需要绑定到该事件的证据。",
                        "引用实际 Shader 片段，或检查该资源完整历史的写入记录。", omission.Fact.Resource);
            var visible = document.Presentation.Media(stage).Main;
            foreach (var image in stage.Textures.Where(t => t.Presentation == "primary"))
            {
                if (!ValidOutputPoint(image) || !draft.Media.Values.Any(m => Same(m.Fact, image.Fact) && m.Point == image.Point &&
                        m.Channel == image.Channel && m.Sha256 == image.Sha256))
                    review.Add(new(stage.Queue, image.Fact.Index, "subresource-preview", "主图与该事件、槽位和子资源的原始取图回执不符。",
                        "重新获取对应子资源的预览。", image.Fact.Resource.ToString(), image.Binding.Slot));
                if (!visible.Any(t => Same(t.Fact, image.Fact) && t.Point == image.Point && t.Sha256 == image.Sha256)) continue;
                var channels = image.Channels ?? [];
                var supported = FrameFlowPanel.ChannelGroups(image);
                if (!channels.Any(c => c.Participates != false) ||
                    channels.Any(c => !supported.Contains(c) || !ChannelEvidence(image, c)))
                    review.Add(new(stage.Queue, image.Fact.Index, "texture-channels", $"请解释 {image.Binding.Slot} 用到的分量及其依据。",
                        "为该图填写与生产或消费步骤对应的通道说明。", image.Fact.Resource.ToString(), image.Binding.Slot));
                else foreach (var c in channels.Where(c => c.Participates == false && string.IsNullOrWhiteSpace(c.Description)))
                    review.Add(new(stage.Queue, image.Fact.Index, "unused-channel", $"{c.Channel} 未参与该计算，其存储含义待核实。",
                        ResourceId: image.Fact.Resource.ToString(), Slot: image.Binding.Slot));
            }
            foreach (var image in visible)
                if (string.IsNullOrWhiteSpace(image.Label) || string.IsNullOrWhiteSpace(image.Description))
                    Add(image.Fact.Index, "texture-purpose", $"Global ID {image.Fact.Global} 的纹理用途待说明。",
                        "说明实际内容、分量含义或用途。", image.Fact.Resource);
            if (!string.IsNullOrWhiteSpace(stage.Caveat))
                Add(stage.First, "evidence-gap", stage.Caveat, "核对这项观察后修订阶段。");

            void Add(int index, string code, string message, string next, ulong? rid = null) =>
                review.Add(new(stage.Queue, index, code, message, next,
                    rid?.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        foreach (var action in draft.Inventory.Actions.Where(a => a.Kind == "Present"))
        {
            var backbuffer = document.Stages.SelectMany(s => s.Textures).FirstOrDefault(t => t.Fact.Queue == action.Queue &&
                t.Fact.Index == action.Index && t.Binding.Position?.Binding == "PIX_BINDING_BACKBUFFER" && t.Presentation == "primary");
            if (backbuffer == null)
                review.Add(new(action.Queue, action.Index, "present-preview", "缺少实际 Present 的后备缓冲预览。",
                    "在这个 Present 回放点核对对应交换链与后备缓冲。"));
            else if (!CoversRead(backbuffer.Fact, links) && !document.Stages.SelectMany(s => s.Algorithm?.Inputs ?? [])
                         .Any(r => Same(r.Fact, backbuffer.Fact) && r.Use == "external" && HasExternalInputHistory(r.Fact)))
                review.Add(new(action.Queue, action.Index, "present-source", "尚未核实 Present 后缓冲的来源。",
                    "反查最后一次写入、子资源及可能的覆盖写，或核对外部输入边界。", backbuffer.Fact.Resource.ToString()));
        }
        return review.Distinct().ToArray();

        bool ChannelEvidence(FrameFlowTexture image, FrameFlowChannel channel)
        {
            if ((channel.Participates != false && string.IsNullOrWhiteSpace(channel.Description)) || channel.Anchor is not { Length: > 0 } anchor ||
                channel.EvidenceIndex is not int index) return false;
            var queue = channel.EvidenceQueue ?? image.Fact.Queue;
            bool related = (queue, index) == (image.Fact.Queue, image.Fact.Index) ||
                links.Any(l => Same(l.Producer, image.Fact) && (l.Consumer.Queue, l.Consumer.Index) == (queue, index));
            return related && HasFlowAnchor(draft, queue, index, anchor) && (channel.Participates != false ||
                draft.ShaderText.Values.Any(s => s.Queue == queue && s.Index == index && s.Code.Contains(anchor, StringComparison.Ordinal)));
        }

        bool HasExternalInputHistory(PassFact input) =>
            draft.History.TryGetValue(input.Resource, out var history) &&
            history.Any(a => a.Target.Context.Id == input.Queue && a.Target.Index == input.Index &&
                a.Slot == input.Binding.Slot && a.Kind is UsageKind.Read or UsageKind.ReadWrite) &&
            !history.Any(a => a.Kind is UsageKind.Write or UsageKind.ReadWrite or UsageKind.Clear &&
                (a.Target.Context.Id != input.Queue || a.Target.Index < input.Index));

    }

    private static bool Same(PassFact a, PassFact b) => a.Queue == b.Queue && a.Index == b.Index &&
            a.Resource == b.Resource && a.Binding.Position == b.Binding.Position && a.Binding.Slot == b.Binding.Slot &&
            a.Binding.View == b.Binding.View && a.Binding.Bytes == b.Binding.Bytes;

    private static FrameFlowChannel[]? BuildFlowChannels(FrameFlowChannel[]? channels)
    {
        if (channels == null) return null;
        if (channels.Length > 5 || channels.Any(c => string.IsNullOrWhiteSpace(c?.Channel)))
            throw new ArgumentException("纹理通道组需要使用 rgb、rg、ba、r、g、b、a 或 depth。");
        var normalized = channels.Select(c => new FrameFlowChannel(Normalize(c.Channel),
            OptionalText(c.Label, 100), OptionalText(c.Description, 320), c.EvidenceIndex, OptionalText(c.Anchor, 320), c.EvidenceQueue, c.Participates)).ToArray();
        int used = 0;
        foreach (var channel in normalized)
        {
            int mask = channel.Channel switch { "r" => 1, "g" => 2, "b" => 4, "a" => 8, "depth" => 16,
                "rg" => 3, "ba" => 12, "rgb" => 7, _ => 0 };
            if (mask == 0 || (used & mask) != 0)
                throw new ArgumentException("纹理通道组须使用已支持且互不重叠的分量。");
            used |= mask;
        }
        return normalized;

        static string Normalize(string channel) => channel.Trim().ToLowerInvariant() switch
        {
            "rgba" => "rgb", "alpha" => "a", var value => value,
        };
    }
}
