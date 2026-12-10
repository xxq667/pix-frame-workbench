using System.IO;
using System.Security.Cryptography;

namespace FrameWorkbench;

internal sealed record PixUnrealImport(string Id, string ProjectId, string Source, string Name, string Sha256, long Bytes)
{
    internal static async Task<PixUnrealImport> Register(string projectId, string path, CancellationToken token)
    {
        var info = new FileInfo(path);
        if (info.Extension.ToLowerInvariant() is not (".png" or ".tga" or ".glb" or ".fbx") ||
            info.Length is <= 0 or > 512 * 1024 * 1024)
            throw new ArgumentException("请选择不超过 512 MiB 的 PNG、TGA、GLB 或 FBX 文件。");
        long bytes = info.Length;
        string hash = await PixExportStore.CaptureHash(info.FullName, token).ConfigureAwait(false);
        return new(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), projectId, info.FullName, info.Name, hash, bytes);
    }

    internal async Task<string> Stage(string folder, CancellationToken token)
    {
        string staged = Path.Combine(folder, "import" + Path.GetExtension(Name).ToLowerInvariant());
        await using var input = File.OpenRead(Source);
        if (input.Length != Bytes || Convert.ToHexString(await SHA256.HashDataAsync(input, token)) != Sha256)
            throw new IOException("导入文件已变化，请重新导出或登记。");
        input.Position = 0;
        await using var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        await input.CopyToAsync(output, token).ConfigureAwait(false);
        return staged;
    }
}
