using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FrameWorkbench;

internal sealed record ChannelView(ChannelRecipe Recipe, SampleArea? Area = null, int? X = null, int? Y = null,
    double Zoom = 1, double CenterX = .5, double CenterY = .5, int Exposure = 0);

// Always keep queue + native row. The same object may appear as several PIX resources,
// and a later draw may update it without changing the current binding.
internal sealed record StudyPlace(uint Queue, int Index, uint Global, string Title, PassFact? Texture = null,
    PixTexturePoint? Point = null, ChannelView? View = null, string? Revision = null)
{
    [JsonIgnore] internal string EventKey => $"{Queue}/{Index}/{Global}";
    [JsonIgnore] internal string TextureKey => Texture == null ? EventKey : EventKey + "/" +
        FrameFlowText.Hash(JsonSerializer.Serialize(new { Texture.Resource, Texture.NativeObject, Texture.Binding,
            Subresource = Point is null ? null : new { Point.Mip, Point.Slice, Point.Depth, Point.Sample } }));
    [JsonIgnore] internal string AliasKey => TextureKey + "/" + JsonSerializer.Serialize(View == null ? null : View.Recipe.Canonical with { Highlight = null });
    [JsonIgnore] internal string Key => View == null ? TextureKey : AliasKey + "/" +
        JsonSerializer.Serialize(new { View.Area, View.X, View.Y, View.Recipe.Highlight });
    [JsonIgnore] internal string Label => $"Q{Queue} · GID {Global}" +
        (Texture is { } f ? $" · {f.Binding.Slot}" : "") + (View is { } v ? $" · {v.Recipe.Swizzle}" : "");

    internal static StudyPlace At(PassFact fact, PixTexturePoint? point = null, string? revision = null) =>
        new(fact.Queue, fact.Index, fact.Global, fact.ResourceName, fact, point ?? new(0, 0, 0, 0, 0, 0), Revision: revision);

    internal string Question(string topic, ChannelNote? note)
    {
        var lines = new List<string> { $"请分析「{topic}」中的 {Label}（原生行 {Index}）。", $"观察点：{Title}" };
        if (Texture is { } t)
            lines.Add($"资源 #{t.Resource} · {t.Binding.Role} · {t.Binding.Format} · Mip {Point?.Mip} / 切片 {Point?.Slice} / Z {Point?.Depth} / 样本 {Point?.Sample}");
        if (View is { } v)
        {
            lines.Add($"查看方式：{v.Recipe.Label}。选区：{v.Area?.ToString() ?? "全图"}。");
            if (v.Exposure != 0) lines.Add($"显示亮度 {v.Exposure:+0;-0;0} EV，仅影响预览。");
            if (v.X != null) lines.Add($"取样点 ({v.X}, {v.Y})。");
        }
        if (note != null) lines.Add($"个人标注（{note.GradeLabel}）：{note.Name}。依据：{note.Evidence}。引用：{note.Anchor ?? "未记录"}。");
        lines.Add($"请以 [Global ID {Global}] 为准，只读取证。按已知事实、可能解释、下一步 UE 验证组织回答，引用可跳转的绑定和 Shader。把资源交接与实际像素贡献分开。");
        return string.Join(Environment.NewLine, lines);
    }
}

internal sealed record ChannelNote(StudyPlace Place, string Name, string Evidence, bool Verified, string? Signature,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Grade = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Anchor = null)
{
    internal static readonly string[] Grades = ["observation", "inference", "shader", "experiment"];
    internal static readonly string[] Labels = ["观测", "推断", "Shader 依据", "对照实验"];
    internal string EvidenceGrade => Grade ?? (Verified ? "legacy-manual" : "observation");
    internal string GradeLabel => EvidenceGrade switch
    {
        "legacy-manual" => "旧版手工标注 · 未分级",
        "inference" => Labels[1], "shader" => Labels[2], "experiment" => Labels[3], _ => Labels[0],
    };
    internal bool HasSource => Grade switch
    {
        "shader" => Regex.IsMatch(Anchor ?? "",
            @"^GID\s+[0-9]+\s+(PS|CS|VS|GS|DS|HS|MS|AS)\s+\S+\s+L[1-9][0-9]*(?:-[1-9][0-9]*)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        "experiment" => Regex.IsMatch(Anchor ?? "", @"^[0-9a-fA-F]{64}$"),
        _ => false,
    };
    internal void CheckGrade()
    {
        if (Grade != null && !Grades.Contains(Grade)) throw new ArgumentException("未知的证据等级。");
        if (Verified && Grade is not ("shader" or "experiment"))
            throw new ArgumentException("请按当前依据选择观测、推断、Shader 或对照实验。");
        if (Grade is "shader" or "experiment")
        {
            if (string.IsNullOrWhiteSpace(Evidence)) throw new ArgumentException("请说明观察到的运算或对照结果。");
            if (!HasSource) throw new ArgumentException(Grade == "shader" ?
                "请填写事件、阶段、槽位及代码行，例如 GID 1387 PS t10.A L321-368。" :
                "请填写对照图、实验记录或研究包的 64 位 SHA-256。");
        }
    }
}
internal sealed record ChannelSuggestion(string Capture, string Name, ChannelRecipe Recipe);
internal sealed record StudyTopic(string Name, List<StudyPlace> Pins, HashSet<string> Excluded,
    string Notes = "", string Experiment = "", string? Image = null);
internal sealed record StudyData(string Capture, List<StudyTopic> Topics, Dictionary<string, ChannelNote> Aliases,
    int Version = 1)
{
    internal static StudyData New(string hash) => new(hash, EffectIndex.Names.Select(n => new StudyTopic(n, [], [])).ToList(), []);
}

internal sealed class StudyJournal
{
    private static readonly string DefaultRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PixFrameWorkbench", "RenderStudies", "v1");
    private readonly string? folder;
    private readonly string root;
    private readonly Dictionary<string, ChannelNote?> undo = [];
    private string? savedHash;
    internal StudyData Data { get; private set; }
    internal bool Temporary => folder == null;
    internal event Action? Updated;
    internal string? SuggestionError { get; private set; }

    internal StudyJournal(string? hash, string? storage = null)
    {
        root = storage ?? DefaultRoot;
        Data = StudyData.New(hash ?? "");
        if (hash == null) return; // A modified replay never overwrites original observations.
        folder = Path.Combine(root, HashPart(hash));
        string file = Path.Combine(folder, "study.json");
        if (!File.Exists(file)) return;
        var bytes = File.ReadAllBytes(file);
        var data = JsonSerializer.Deserialize<StudyData>(bytes, FrameFlowText.Json);
        if (data is not { Version: 1, Topics.Count: > 0, Aliases: not null } || data.Capture != hash ||
            data.Topics.Any(t => t is not { Pins: not null, Excluded: not null } || string.IsNullOrWhiteSpace(t.Name) ||
                t.Pins.Any(p => p == null)) || data.Aliases.Values.Any(a => a?.Place == null))
            throw new InvalidDataException("专题文件与当前捕获或版本不匹配，已保留原文件。");
        Data = data;
        savedHash = ChatStore.Hash(bytes);
    }

    private static string HashPart(string text) => text is { Length: 64 } && text.All(Uri.IsHexDigit) ? text
        : throw new InvalidDataException("专题数据指纹无效。");

    private static void Atomic(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temp, bytes); File.Move(temp, path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void Save(StudyData next)
    {
        if (folder != null)
        {
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "study.json");
            using var held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if ((File.Exists(path) ? ChatStore.Hash(File.ReadAllBytes(path)) : null) != savedHash)
                throw new IOException("另一个窗口已修改专题，请重新打开捕获后合并。");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(next, FrameFlowText.Json);
            Atomic(path, bytes);
            savedHash = ChatStore.Hash(bytes);
        }
        Data = next;
        Updated?.Invoke();
    }

    internal StudyTopic Topic(string name) => Data.Topics.Single(t => t.Name == name);
    internal string Create(string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 48 || Data.Topics.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("请填写不重复的 1–48 字专题名。");
        Save(Data with { Topics = [.. Data.Topics, new(name, [], [])] });
        return name;
    }
    private void Edit(StudyTopic topic) =>
        Save(Data with { Topics = Data.Topics.Select(t => t.Name == topic.Name ? topic : t).ToList() });

    internal void SetPinned(string name, StudyPlace place, bool pin)
    {
        var topic = Topic(name);
        var pins = topic.Pins.Where(p => p.Key != place.Key).ToList();
        var excluded = new HashSet<string>(topic.Excluded);
        if (pin) { pins.Add(place); excluded.Remove(place.EventKey); }
        Edit(topic with { Pins = pins, Excluded = excluded });
    }

    internal void Exclude(string name, StudyPlace place, bool exclude)
    {
        var topic = Topic(name);
        var except = new HashSet<string>(topic.Excluded);
        if (exclude) except.Add(place.EventKey); else except.Remove(place.EventKey);
        Edit(topic with { Excluded = except });
    }

    internal void SaveNotes(string name, string notes, string experiment, string? image) =>
        Edit(Topic(name) with { Notes = notes, Experiment = experiment, Image = image });

    internal void AddCandidate(string name, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("请选择需要保留的回答片段。");
        var topic = Topic(name);
        string notes = (topic.Notes.Length > 0 ? topic.Notes + "\n\n" : "") + "AI 建议 · 待核实\n" + text.Trim();
        if (notes.Length > 16000) throw new ArgumentException("加入后超出笔记长度，请缩短选中的内容。");
        Edit(topic with { Notes = notes });
    }

    internal string SaveImage(byte[] png)
    {
        if (folder == null) throw new InvalidOperationException("只在原始回放中保存 UE 实验图。");
        string hash = ChatStore.Hash(png);
        Atomic(Path.Combine(folder, hash + ".png"), png);
        return hash;
    }
    internal byte[] Image(string hash)
    {
        if (folder == null) throw new InvalidOperationException("没有持久化实验图。");
        var bytes = File.ReadAllBytes(Path.Combine(folder, HashPart(hash) + ".png"));
        if (ChatStore.Hash(bytes) != hash) throw new InvalidDataException("实验图内容已变化。");
        return bytes;
    }

    internal ChannelNote? Annotation(StudyPlace place) => Data.Aliases.GetValueOrDefault(place.AliasKey);
    internal void SetAnnotation(StudyPlace place, ChannelNote? note) => WriteAnnotation(place, note, false);
    private void WriteAnnotation(StudyPlace place, ChannelNote? note, bool undoing)
    {
        if (!undoing) note?.CheckGrade();
        if (note != null && note.Place.AliasKey != place.AliasKey)
            throw new ArgumentException("通道标注与当前视图不一致。");
        if (note != null && string.IsNullOrWhiteSpace(note.Name)) throw new ArgumentException("请填写通道别名。");
        string key = place.AliasKey;
        var previous = Annotation(place);
        var next = new Dictionary<string, ChannelNote>(Data.Aliases);
        if (note == null) next.Remove(key); else next[key] = note;
        Save(Data with { Aliases = next });
        undo[key] = previous;
        SuggestionError = null;
        if (folder == null) return;
        // Suggestions are separate from evidence. Only names and recipes can be reused.
        try
        {
            foreach (string id in new[] { previous?.Signature, note?.Signature }.OfType<string>().Distinct())
            {
                var offers = next.Values.Where(n => n.Signature == id && n.Place.View != null)
                    .Select(n => new ChannelSuggestion(Data.Capture, n.Name, n.Place.View!.Recipe with { Highlight = null })).ToArray();
                Atomic(Path.Combine(root, "Suggestions", HashPart(id), Data.Capture + ".json"),
                    JsonSerializer.SerializeToUtf8Bytes(offers, FrameFlowText.Json));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { SuggestionError = ex.Message; }
    }
    internal void Undo(StudyPlace place)
    {
        if (!undo.TryGetValue(place.AliasKey, out var old)) throw new InvalidOperationException("当前通道没有可撤销的操作。");
        WriteAnnotation(place, old, true);
        undo.Remove(place.AliasKey);
    }
    internal ChannelSuggestion[] Suggestions(string signature)
    {
        string dir = Path.Combine(root, "Suggestions", HashPart(signature));
        if (!Directory.Exists(dir)) return [];
        var results = new List<ChannelSuggestion>();
        foreach (var path in Directory.EnumerateFiles(dir, "*.json").Where(p => Path.GetFileNameWithoutExtension(p) != Data.Capture).Take(40))
        {
            try
            {
                var items = JsonSerializer.Deserialize<ChannelSuggestion[]>(File.ReadAllBytes(path), FrameFlowText.Json);
                if (items != null) results.AddRange(items.Where(i => i is { Recipe: not null } && !string.IsNullOrEmpty(i.Name)));
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { continue; }
        }
        return results.DistinctBy(i => (i.Name, i.Recipe)).Take(16).ToArray();
    }
}
