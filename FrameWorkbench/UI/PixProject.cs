using System.IO;
using System.Text;
using System.Text.Json;

namespace FrameWorkbench;

internal sealed record PixProject(string Root, string Editor, string? Descriptor = null, string? EditorExecutable = null)
{
    internal string Id => ChatStore.Hash(Encoding.UTF8.GetBytes(Root.ToUpperInvariant() + "\n" + Editor +
        (Descriptor == null ? "" : "\n" + Descriptor.ToUpperInvariant())));
    internal string Name => Descriptor == null ? Path.GetFileName(Path.TrimEndingDirectorySeparator(Root))
        : Path.GetFileNameWithoutExtension(Descriptor);

    internal static readonly string[] Editors = ["Blender", "Unity", "Unreal"];
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".blend", ".fbx", ".gltf", ".glb", ".obj", ".uasset", ".umap", ".unity", ".prefab", ".mat",
        ".dds", ".png", ".jpg", ".jpeg", ".tga", ".exr", ".hlsl", ".shader", ".shadergraph", ".ush", ".usf",
    };
    private static readonly HashSet<string> GeneratedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Binaries", "DerivedDataCache", "Intermediate", "Library", "Logs", "Temp", "node_modules",
    };

    internal static PixProject Create(string path, string editor)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Directory.Exists(root) || root == Path.GetPathRoot(root) ||
            (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0 || !Editors.Contains(editor, StringComparer.Ordinal))
            throw new ArgumentException("请选择有效的项目目录和目标编辑器。");
        return new PixProject(root, editor);
    }

    internal static PixProject CreateUnreal(string path)
    {
        string descriptor = Path.GetFullPath(path);
        var project = Create(Path.GetDirectoryName(descriptor)!, "Unreal") with { Descriptor = Path.GetFileName(descriptor) };
        project.UnrealDescriptor();
        return project;
    }

    internal string UnrealDescriptor()
    {
        if (Editor != "Unreal")
            throw new ArgumentException("请在 PIX 设置中选择 Unreal .uproject。");
        Create(Root, Editor);
        string[] matches = Descriptor == null
            ? Directory.EnumerateFiles(Root, "*.uproject").Take(2).ToArray()
            : Path.GetFileName(Descriptor) == Descriptor && Path.GetExtension(Descriptor).Equals(".uproject", StringComparison.OrdinalIgnoreCase)
                ? [Path.Combine(Root, Descriptor)] : [];
        if (matches.Length != 1 || !File.Exists(matches[0]))
            throw new ArgumentException("请选择一个有效的 Unreal .uproject。");
        RejectRedirected(matches[0]);
        return matches[0];
    }

    internal static void RejectRedirected(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unreal 工作路径包含重解析点。");
        }
    }

    internal Task<PixAssetSnapshot> Index(CancellationToken token) => Task.Run(() =>
    {
        Create(Root, Editor);
        var assets = new List<PixProjectAsset>();
        var pending = new Stack<string>();
        pending.Push(Root);
        const int limit = 100_000;
        int visited = 0, inaccessible = 0;
        while (pending.TryPop(out var folder) && visited < limit)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var directory = new DirectoryInfo(folder);
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (++visited > limit)
                        break;
                    if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0
                        || entry.Name.StartsWith('.'))
                        continue;
                    if (entry is DirectoryInfo subdirectory)
                    {
                        if (!GeneratedDirectories.Contains(subdirectory.Name)) pending.Push(subdirectory.FullName);
                    }
                    else if (entry is FileInfo file && Extensions.Contains(file.Extension))
                        assets.Add(new PixProjectAsset(Path.GetRelativePath(Root, file.FullName).Replace('\\', '/'),
                            file.Extension.ToLowerInvariant(), file.Length, file.LastWriteTimeUtc));
                }
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException)
            {
                inaccessible++;
            }
        }
        var manifest = assets.OrderBy(asset => asset.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(asset => asset.Path, StringComparer.Ordinal).ToArray();
        string snapshotId = ChatStore.Hash(JsonSerializer.SerializeToUtf8Bytes(manifest));
        var snapshot = new PixAssetSnapshot(snapshotId, visited >= limit, inaccessible, manifest);
        string path = CatalogFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.OpenWrite(temporary))
                JsonSerializer.Serialize(stream, snapshot);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
        return snapshot;
    }, token);

    internal async Task<PixAssetSnapshot?> Snapshot(CancellationToken token)
    {
        var file = new FileInfo(CatalogFile);
        if (!file.Exists) return null;
        if (file.Length > 96 * 1024 * 1024)
            throw new InvalidDataException("PIX 工程资产目录超过读取上限。");
        await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await JsonSerializer.DeserializeAsync<PixAssetSnapshot>(stream, cancellationToken: token);
    }

    private string CatalogFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PixFrameWorkbench", "Projects", Id, "assets.json");
}

internal sealed record PixProjectAsset(string Path, string Extension, long Bytes, DateTime LastWriteUtc);
internal sealed record PixAssetSnapshot(string Id, bool Truncated, int Inaccessible, PixProjectAsset[] Assets);
