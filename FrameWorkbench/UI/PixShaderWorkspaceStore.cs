using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FrameWorkbench;

internal sealed record PixShaderWorkspaceAnchor(string CaptureSha256, uint Queue, int Index, uint GlobalId,
    string Stage, string ResourceId, string ShaderSha256, string Profile, string? EntryPoint);

internal sealed record PixShaderWorkspaceManifest(string Id, PixShaderWorkspaceAnchor Anchor,
    string? Revision = null, string? Origin = null, string? SourceName = null, JsonObject? Review = null);

internal sealed record PixShaderSnapshot(string Id, string Revision, int Offset, int Length,
    string Slot, string ResourceId, PixTexturePoint Subresource, string Label, PixExportReceipt Before, PixExportReceipt Preview);

internal static class PixShaderWorkspaceStore
{
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PixFrameWorkbench", "ShaderWorkspaces");
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal const int MaxTextBytes = 512 * 1024;

    internal static PixShaderWorkspaceManifest Open(PixShaderWorkspaceAnchor anchor)
    {
        string id = ChatStore.Hash(JsonSerializer.SerializeToUtf8Bytes(anchor));
        string path = Path.Combine(Folder(id), "workspace.json");
        if (!File.Exists(path)) return new(id, anchor);
        var manifest = Read<PixShaderWorkspaceManifest>(path);
        if (manifest.Id != id || manifest.Anchor != anchor) throw new InvalidDataException("着色器工作区与捕获不匹配。");
        return manifest;
    }

    internal static string Source(PixShaderWorkspaceManifest manifest)
    {
        if (manifest.Revision == null) return "";
        string path = Path.Combine(Folder(manifest.Id), HashName(manifest.Revision) + ".hlsl");
        if (new FileInfo(path).Length > MaxTextBytes) throw new InvalidDataException("工作区源码超过大小上限。");
        byte[] bytes = File.ReadAllBytes(path);
        if (ChatStore.Hash(bytes) != manifest.Revision) throw new InvalidDataException("工作区源码指纹已变化。");
        return Utf8.GetString(bytes);
    }

    internal static PixShaderWorkspaceManifest Save(PixShaderWorkspaceManifest previous, string? expected, string source, string origin, string name)
    {
        byte[] bytes = Utf8.GetBytes(source);
        if (bytes.Length > MaxTextBytes || string.IsNullOrWhiteSpace(source))
            throw new ArgumentException("HLSL 草稿必须包含代码且不能超过 512 KiB。");
        using var lease = Lock(previous.Id);
        var stored = Open(previous.Anchor);
        if (stored.Revision != expected) throw new InvalidOperationException("源码版本已变化。请读取当前草稿后重试。");
        string revision = ChatStore.Hash(bytes);
        if (stored.Revision == revision) return stored;
        string path = Path.Combine(Folder(previous.Id), revision + ".hlsl");
        if (!File.Exists(path)) AtomicWrite(path, bytes);
        else if (new FileInfo(path).Length != bytes.Length || ChatStore.Hash(File.ReadAllBytes(path)) != revision)
            throw new InvalidDataException("工作区源码指纹已变化。");
        var next = stored with { Revision = revision, Origin = origin, SourceName = name, Review = null };
        AtomicWrite(Path.Combine(Folder(next.Id), "workspace.json"), JsonSerializer.SerializeToUtf8Bytes(next));
        return next;
    }

    internal static PixShaderWorkspaceManifest Review(PixShaderWorkspaceManifest previous, string revision, JsonObject review)
    {
        using var lease = Lock(previous.Id);
        var stored = Open(previous.Anchor);
        if (stored.Revision != revision) throw new InvalidOperationException("语义说明对应的源码版本已变化。");
        var next = stored with { Review = review };
        AtomicWrite(Path.Combine(Folder(previous.Id), "workspace.json"), JsonSerializer.SerializeToUtf8Bytes(next));
        return next;
    }

    internal static PixShaderSnapshot SaveSnapshot(string id, PixShaderSnapshot value)
    {
        using var lease = Lock(id);
        AtomicWrite(Path.Combine(Folder(id), "snapshot-" + HashName(value.Id) + ".json"), JsonSerializer.SerializeToUtf8Bytes(value));
        return value;
    }

    internal static PixShaderSnapshot[] Snapshots(string id) => Directory.Exists(Folder(id))
        ? Directory.EnumerateFiles(Folder(id), "snapshot-*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(128)
            .Select(Read<PixShaderSnapshot>).ToArray() : [];

    internal static string WatchFile(string id, string revision) => Path.Combine(Folder(id), "Edit", HashName(revision), "shader.hlsl");

    private static FileStream Lock(string id)
    {
        Directory.CreateDirectory(Folder(id));
        return new FileStream(Path.Combine(Folder(id), ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static string Folder(string id) => Path.Combine(Root, HashName(id));

    private static string HashName(string id) => id.Length == 64 && id.All(ch => char.IsAsciiHexDigitUpper(ch))
        ? id : throw new ArgumentException("工作区 ID 或源码版本无效。");

    private static T Read<T>(string path)
    {
        if (new FileInfo(path).Length > 128 * 1024) throw new InvalidDataException("工作区元数据超过大小上限。");
        return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("工作区元数据损坏。");
    }

    private static void AtomicWrite(string path, byte[] contents)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, contents);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
