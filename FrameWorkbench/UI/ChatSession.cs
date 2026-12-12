using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FrameWorkbench;

internal sealed record ChatBinding(ulong Resource, string Slot, string Name, string Format);

internal sealed record ChatTarget(
    string Capture,
    uint? Event,
    uint? TreeEvent,
    uint? Queue,
    string Action,
    ChatBinding? Texture,
    int Mip,
    int Slice,
    int Depth,
    int Sample,
    long Modification,
    string Stage,
    string View = "",
    string Pixel = "",
    ChatBinding? SelectedBinding = null,
    int? ReplayModId = null
)
{
    internal bool MatchesReplay(long version, int? modId) =>
        Modification == version && (version == 0 || ReplayModId == null || ReplayModId == modId);

    public string Label =>
        string.Join(
            " · ",
            new[]
            {
                Queue is null ? null : $"队列 {Queue}",
                Event is null ? "未选择事件" : $"Global ID {Event}",
                TreeEvent != Event ? $"树选中 {TreeEvent}" : null,
                Texture is null
                    ? null
                    : $"{Texture.Slot} {Texture.Name} · Mip {Mip} / 切片 {Slice}",
            }.OfType<string>()
        );
}

internal sealed record ChatFile(
    string Id,
    string Name,
    string Mime,
    string Blob,
    long Bytes,
    string? Original = null,
    string? Marks = null,
    ChatTarget? Target = null
)
{
    public bool IsImage => Mime.StartsWith("image/", StringComparison.Ordinal);
}

internal sealed record ChatProof(ulong Resource, string Slot, string Name, string Format, string Kind, string Stage);

internal sealed class ChatTurn
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Question { get; set; } = "";
    public string Answer { get; set; } = "";
    public string State { get; set; } = "排队中";
    public string Error { get; set; } = "";
    public ChatTarget Target { get; set; } = null!;
    public string Evidence { get; set; } = "";
    public bool HistoryImages { get; set; }
    public string? ProjectId { get; set; }
    public string Model { get; set; } = "";
    public string Effort { get; set; } = "";
    public List<ChatFile> Files { get; set; } = [];
    public List<ChatFile> ToolFiles { get; set; } = [];
    public List<PixExportReceipt> Exports { get; set; } = [];
    public List<ChatUnrealCheckpoint> UnrealJobs { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? UnrealContinueFrom { get; set; }
    [JsonIgnore] internal bool UnrealResumed { get; set; }
    public List<PixProjectDeliveryReceipt> Deliveries { get; set; } = [];
    public List<string> Activities { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? RunSummary { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public FrameFlowPublishReceipt? PublishedFlow { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool FrameFlowAttempt { get; set; }
    [JsonIgnore] public string? FrameFlowRetryFrom { get; set; }
    [JsonIgnore] public bool FrameFlowContinuation { get; set; }
    public Dictionary<uint, List<ChatProof>> Proofs { get; set; } = [];
    public HashSet<uint> ProvenEvents { get; set; } = [];
    public PixProfile Profile { get; set; } = PixProfile.Legacy;

    internal void RetainProof(uint id, List<ChatProof> pending)
    {
        ProvenEvents.Add(id);
        if (pending.Count == 0) return;
        if (!Proofs.TryGetValue(id, out var marks))
        {
            // Retain IDs for the full outline. Only detailed bindings cost a slot.
            if (Proofs.Count >= 1024)
            {
                var evict = Proofs.Keys.First(k => k != Target.Event);
                ProvenEvents.Add(evict);
                Proofs.Remove(evict);
            }
            Proofs[id] = marks = [];
        }
        marks.AddRange(pending.Except(marks).OrderByDescending(m => m.Kind == "Shader").Take(96 - marks.Count));
    }
    public bool Expanded { get; set; }

    internal void FinishWithoutAnswer(string state, string message)
    {
        State = PublishedFlow == null ? state : "部分完成";
        Error = PublishedFlow == null ? message : "流程图已发布，聊天回复未完成。" + message;
    }
}

internal sealed class ChatThread
{
    public PixProfile? ToolProfile { get; set; }
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "新对话";
    public bool Pinned { get; set; }
    public string Draft { get; set; } = "";
    public string Model { get; set; } = "";
    public string Effort { get; set; } = "";
    public List<ChatFile> Files { get; set; } = [];
    public List<ChatTurn> Turns { get; set; } = [];

    public override string ToString() => (Pinned ? "★ " : "") + Title;
}

internal sealed class ChatStore
{
    private readonly string folder;
    public string Identity { get; }
    public string CapturePath { get; }
    public string Selected { get; set; } = "";
    internal PixProject? Project { get; private set; }
    public List<ChatThread> Threads { get; } = [];

    public ChatStore(string path)
    {
        CapturePath = path;
        var file = new FileInfo(path);
        Identity = file.Exists
            ? $"{file.FullName.ToUpperInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"
            : Guid.NewGuid().ToString("N");
        folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PixFrameWorkbench",
            "Chats",
            Hash(Encoding.UTF8.GetBytes(Identity))
        );
        Directory.CreateDirectory(folder);
        foreach (string entry in Directory.GetFiles(folder, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(entry), "N", out _))
                continue;
            ChatThread? thread;
            try
            {
                thread = JsonSerializer.Deserialize<ChatThread>(File.ReadAllBytes(entry));
            }
            catch (JsonException)
            {
                continue;
            }
            if (thread == null || thread.Id != Path.GetFileNameWithoutExtension(entry))
                continue;
            foreach (var turn in thread.Turns.Where(t => t.State is "排队中" or "运行中" or "等待回答"))
                turn.FinishWithoutAnswer("已中断", turn.Error);
            Threads.Add(thread);
        }
        if (File.Exists(Path.Combine(folder, "selected")))
            Selected = File.ReadAllText(Path.Combine(folder, "selected"));
        try
        {
            string config = Path.Combine(folder, "project.json");
            if (File.Exists(config))
                Project = JsonSerializer.Deserialize<PixProject>(File.ReadAllBytes(config));
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
    }

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static string CaptureId(string identity) => Hash(Encoding.UTF8.GetBytes(identity));

    internal void SelectProject(PixProject? project)
    {
        Write("project.json", JsonSerializer.SerializeToUtf8Bytes(project));
        Project = project;
    }

    private void Write(string name, byte[] data)
    {
        var temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temp, data);
            File.Move(temp, Path.Combine(folder, name), true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    public void Save(ChatThread thread)
    {
        Write(thread.Id + ".json", JsonSerializer.SerializeToUtf8Bytes(thread));
        Write("selected", Encoding.UTF8.GetBytes(Selected));
    }

    public void Delete(ChatThread thread)
    {
        File.Delete(Path.Combine(folder, thread.Id + ".json"));
        Threads.Remove(thread);
    }

    public string Blob(byte[] bytes)
    {
        string key = Hash(bytes);
        if (!File.Exists(Path.Combine(folder, key)))
            Write(key, bytes);
        return key;
    }

    public byte[] Read(string key)
    {
        if (key.Length != 64 || !key.All(Uri.IsHexDigit))
            throw new InvalidDataException("附件索引无效。");
        var bytes = File.ReadAllBytes(Path.Combine(folder, key));
        if (Hash(bytes) != key)
            throw new IOException("附件内容已变化。");
        return bytes;
    }
}
