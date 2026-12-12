using System.Text.RegularExpressions;

namespace FrameWorkbench;

internal sealed record StudyStep(StudyPlace Place, string Reason, bool Pinned = false, bool Excluded = false, bool Stale = false)
{
    public string Caption => $"{(Stale ? "待定位" : Excluded ? "已排除" : Pinned ? "已固定" : "候选")}  ·  {Place.Label}";
    public string Purpose { get; init; } = "";
    public string BindingSummary { get; init; } = "";
    public override string ToString() => $"{Caption}\n{Place.Title} · {Purpose}\n{Reason} · {BindingSummary}";
}

// Classify individual native actions. A stage is useful context for locating the
// neighbours of a known shader, but it is not itself a list of effect participants.
internal sealed class EffectIndex
{
    internal static readonly string[] Names = ["皮肤", "头发", "阴影", "AO", "Bloom / 眩光"];
    internal static readonly string[] Experiments =
    [
        "固定相机与曝光，分别改变主光方向和 SSS，观察脸颊反差与鼻影边缘。",
        "分开测试发片可见性、投影与 Alpha 的 Mip 覆盖，移动灯光观察切线高光。",
        "固定方向，逐灯查看投影覆盖、接触阴影与边缘软硬。不要仅凭轮廓分配阴影切片。",
        "固定光照，单独开关短程 AO。观察眼窝、鼻翼和发际线，控制时域波动。",
        "固定曝光，分别开关 Bloom 和镜头光斑，检查高亮周围的扩散宽度。"
    ];
    private readonly Dictionary<string, List<StudyStep>> candidates = [];
    private readonly Dictionary<string, List<PassFact>> facts = [];
    private readonly Dictionary<string, List<FrameFlowTexture>> textures = [];
    private readonly Dictionary<string, List<PassHandoff>> links = [];
    private readonly Dictionary<string, FrameFlowStep> steps = [];
    private readonly HashSet<string> actions = [];
    private readonly HashSet<(uint Queue, int Index)> pending = [];
    private readonly string? revision;
    // Shader names are commonly PascalCase, snake_case or prefixed by a stage.
    // A substring such as the end of "Chair" or "Crosshair" is not a hair pass.
    internal static bool HairMarker(string name) => Regex.IsMatch(name,
        @"发片|头发|发丝|(?<![A-Za-z])(?i:hair|strand|furcard)|(?<!(?i:cross))Hair|Strand|FurCard",
        RegexOptions.CultureInvariant);
    internal static string Key(uint queue, int index, uint global) => $"{queue}/{index}/{global}";
    private static string Key(PassFact fact) => Key(fact.Queue, fact.Index, fact.Global);
    private static void Add<T>(Dictionary<string, List<T>> map, string id, T item)
    {
        if (!map.TryGetValue(id, out var list)) map[id] = list = [];
        list.Add(item);
    }

    internal EffectIndex(FrameFlowDocument? document)
    {
        if (document == null) return;
        revision = document.PublishedRevision;
        foreach (var issue in document.Review ?? []) pending.Add((issue.Queue, issue.Index));
        foreach (var stage in document.Stages)
        {
            foreach (var t in stage.Textures)
            {
                Add(textures, Key(t.Fact), t);
                Add(facts, Key(t.Fact), t.Fact);
            }
            if (stage.Algorithm != null)
                foreach (var r in stage.Algorithm.Inputs.Concat(stage.Algorithm.Outputs))
                    Add(facts, Key(r.Fact), r.Fact);
            // The frame-flow publisher already validated these exact input/output pairs
            // (native usage, overlapping ranges, intervening writes and fence order).
            foreach (var edge in stage.Inputs)
                foreach (var endpoint in new[] { edge.Producer, edge.Consumer })
                {
                    Add(links, Key(endpoint), edge);
                    Add(facts, Key(endpoint), endpoint);
                }
            var group = stage.Steps ?? [];
            int ao = Array.FindIndex(group, s => Match(Name(s), "gtao|ssao|ambientocclusion|环境遮蔽"));
            int skin = Array.FindIndex(group, s => Match(Name(s), "subsurfacescattering|sss+convolution|皮肤散射|次表面散射"));
            int glow = Array.FindIndex(group, s => Match(Name(s), "extracthighlight|bloom|glare|眩光"));
            for (int i = 0; i < group.Length; i++)
            {
                var step = group[i];
                var a = step.Action;
                if ((a.ReplayGlobalId ?? a.GlobalId) is not uint id || a.Kind is "Clear" or "Discard") continue;
                var place = new StudyPlace(a.Queue, a.Index, id, step.Title, Revision: revision);
                actions.Add(place.EventKey);
                steps[place.EventKey] = step;
                string code = Name(step);
                string label = step.Anchor ?? step.Title;
                void Propose(int topic, string reason) => Add(candidates, Names[topic], new(place, reason));
                if (Match(code, "subsurface|sss+convolution|(?:^|[^a-z])sss(?:[^a-z]|$)|skinshading|skinlighting|皮肤|次表面散射"))
                    Propose(0, $"散射或皮肤标记 · {label}");
                else if (skin >= 0 && Math.Abs(i - skin) <= 12 && Match(code, @"deferredps|cs_apply\b"))
                    Propose(0, "同段存在散射计算 · 核对光照输入或合成结果");
                else if (skin > 0 && i == skin - 1 && a.Kind == "Dispatch" && step.Source == "api" &&
                    Match(Name(group[skin]), "convolution|卷积"))
                    Propose(0, "散射前相邻分派 · 分量与实际依赖待核实");
                if (HairMarker(code)) Propose(1, $"头发标记 · {label}");
                if (Match(code, "shadow|阴影|投影遮罩")) Propose(2, $"阴影标记 · {label}");
                else if (a.Kind == "Draw" && Match(stage.Title, "shadow|阴影") &&
                    Facts(place).Any(f => f.Binding.Slot == "Depth") && !Facts(place).Any(f => f.Binding.Slot.StartsWith("RTV")))
                    Propose(2, "阴影阶段的深度附件 · 投影归属待核实");
                if (Match(code, @"gtao|ssao|ambientocclusion|(?:^|[^a-z])ao(?:[^a-z]|$)|环境遮蔽"))
                    Propose(3, $"遮蔽标记 · {label}");
                else if (ao >= 0 && i >= ao - 1 && i <= ao + 3 && Match(code, "prefilterdepth|denoise|cstaa|cscombine"))
                    Propose(3, "与遮蔽步骤相邻 · 需核实输入输出");
                if (Match(code, "bloom|glare|extracthighlight|高亮提取|眩光"))
                    Propose(4, $"高亮或眩光标记 · {label}");
                else if (glow >= 0 && i >= glow && Match(code, "blur|streak|starfilter|横向滤波|纵向滤波"))
                    Propose(4, "高亮处理中的滤波候选");
                else if (glow >= 0 && Match(code, "lensflare|镜头光斑"))
                    Propose(4, "独立镜头光斑 · 与 Bloom 分开验证");
            }
        }
        static string Name(FrameFlowStep s) => string.Join(" ", s.Title, s.Anchor, s.Action.Marker, s.Action.Name);
        static bool Match(string s, string pattern) => Regex.IsMatch(s, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    internal FrameFlowStep? Step(StudyPlace place) => steps.GetValueOrDefault(place.EventKey);
    internal bool NeedsReview(StudyPlace place) => pending.Contains((place.Queue, place.Index));
    internal PassFact[] Facts(StudyPlace place) => (facts.GetValueOrDefault(place.EventKey) ?? []).Distinct().ToArray();
    internal FrameFlowTexture? Preview(StudyPlace place) =>
        textures.GetValueOrDefault(place.EventKey)?.Where(t => place.Texture == null ||
            Same(t.Fact, place.Texture) &&
            (place.Point == null || t.Point is { } p && p.Index.Equals(place.Point.Index)))
            .OrderByDescending(t => t.Binding.Role == "Output" && t.Binding.Format is "R8_UNORM" or "R8G8_UNORM")
            .ThenByDescending(t => t.Binding.Role == "Output").FirstOrDefault();
    internal StudyPlace Representative(StudyPlace place) =>
        place.Texture != null || Preview(place) is not { } preview ? place :
        StudyPlace.At(preview.Fact, preview.Point, place.Revision) with { Title = place.Title };
    internal IEnumerable<PassHandoff> Links(StudyPlace place) =>
        (links.GetValueOrDefault(place.EventKey) ?? []).Where(l => place.Texture == null || Same(place.Texture, l.Producer) || Same(place.Texture, l.Consumer));
    internal static bool Same(PassFact left, PassFact right) => Key(left) == Key(right) && left.Resource == right.Resource &&
        left.Binding == right.Binding && (left.NativeObject == 0 || right.NativeObject == 0 || left.NativeObject == right.NativeObject);

    internal StudyStep[] Rows(StudyTopic topic, IEnumerable<ChannelNote> notes)
    {
        var rows = new List<StudyStep>();
        foreach (var p in topic.Pins)
        {
            bool stale = p.Revision != null && revision != null && p.Revision != revision &&
                (!actions.Contains(p.EventKey) || p.Texture != null && !Facts(p).Any(f => Same(f, p.Texture)));
            rows.Add(new(p, stale ? "帧图已更新 · 请核对原生事件" : p.View?.Recipe.Label ?? "手动收录", true, Stale: stale));
        }
        var added = rows.Select(r => r.Place.EventKey).ToHashSet();
        foreach (var n in notes.Where(n => n.Name.Contains(topic.Name, StringComparison.OrdinalIgnoreCase)))
            if (added.Add(n.Place.EventKey))
                rows.Add(new(n.Place, $"个人标注 · {n.Name}", Excluded: topic.Excluded.Contains(n.Place.EventKey)));
        foreach (var r in candidates.GetValueOrDefault(topic.Name) ?? [])
            if (added.Add(r.Place.EventKey)) rows.Add(r with { Excluded = topic.Excluded.Contains(r.Place.EventKey) });
        var labels = notes.ToLookup(n => n.Place.AliasKey);
        return rows.OrderBy(r => r.Place.Queue).ThenBy(r => r.Place.Index).Select(row =>
        {
            var p = row.Place;
            var primary = p.Texture ?? Preview(p)?.Fact;
            var purpose = labels[p.AliasKey].FirstOrDefault()?.Name ?? Step(p)?.Calculation;
            var sources = Facts(p).Where(f => f.Binding.Role == "Input").Select(f => f.Binding.Slot.Split(',')[0]).Distinct().ToArray();
            string inputs = sources.Length == 0 ? "输入待核对" :
                "输入 " + string.Join("、", sources.Take(2)) + (sources.Length > 2 ? $" 等 {sources.Length} 项" : "");
            string binding = primary == null ? "" : $" · {(primary.Binding.Role == "Input" ? "选中" : "输出")} {primary.Binding.Slot.Split(',')[0]}";
            return row with { Purpose = string.IsNullOrWhiteSpace(purpose) ? p.Title : purpose,
                BindingSummary = inputs + binding };
        }).ToArray();
    }
}
