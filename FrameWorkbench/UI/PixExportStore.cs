using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FrameWorkbench;

internal sealed record PixExportSource(string CaptureName, string CaptureSha256, int? ReplayModId, long ReplayVersion,
    uint GlobalId, uint Queue, string ResourceId, string Slot, string Format, string? Stage, PixTexturePoint? Subresource,
    string? OriginalShaderSha256 = null, string? EntryPoint = null, string? ParentJobId = null, bool? InterfaceMatches = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Index = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? NativeObject = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TextureViewRange? View = null);

internal sealed record PixExportReceipt(string JobId, string Kind, string FileName, long Bytes, string Sha256, PixExportSource Source);

internal static class PixExportStore
{
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PixFrameWorkbench", "Exports");

    internal static async Task<string> CaptureHash(string path, CancellationToken token)
    {
        var info = new FileInfo(path);
        long bytes = info.Length;
        DateTime modified = info.LastWriteTimeUtc;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(file, token);
        info.Refresh();
        if (info.Length != bytes || info.LastWriteTimeUtc != modified)
            throw new IOException("计算指纹时 PIX 捕获文件已变化。");
        return Convert.ToHexString(hash);
    }

    internal static async Task<PixExportReceipt> Publish(string kind, string extension, byte[] bytes,
        PixExportSource source, CancellationToken token)
    {
        string hash = ChatStore.Hash(bytes);
        string fileName = "event-" + source.GlobalId.ToString(CultureInfo.InvariantCulture) + extension;
        string job = ChatStore.Hash(JsonSerializer.SerializeToUtf8Bytes(new { kind, fileName, hash, source }));
        string folder = Folder(job);
        if (Directory.Exists(folder))
            return await Verify(job, source.CaptureSha256, token);
        var receipt = new PixExportReceipt(job, kind, fileName, bytes.LongLength, hash, source);
        Directory.CreateDirectory(Root);
        string staging = Path.Combine(Root, ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        string payload = Path.Combine(staging, fileName);
        string manifest = Path.Combine(staging, "manifest.json");
        try
        {
            await File.WriteAllBytesAsync(payload, bytes, token);
            await File.WriteAllBytesAsync(manifest, JsonSerializer.SerializeToUtf8Bytes(receipt), token);
            token.ThrowIfCancellationRequested();
            try { Directory.Move(staging, folder); }
            catch (IOException) when (Directory.Exists(folder)) { }
            return await Verify(job, source.CaptureSha256, token);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                File.Delete(payload);
                File.Delete(manifest);
                Directory.Delete(staging);
            }
        }
    }

    internal static async Task<PixExportReceipt> Verify(string job, string captureHash, CancellationToken token)
    {
        string folder = Folder(job);
        var path = Path.Combine(folder, "manifest.json");
        if (!File.Exists(path) || new FileInfo(path).Length > 32_768)
            throw new IOException("找不到该 PIX 导出回执。");
        var receipt = JsonSerializer.Deserialize<PixExportReceipt>(await File.ReadAllBytesAsync(path, token));
        if (receipt == null || receipt.JobId != job || receipt.Source.CaptureSha256 != captureHash ||
            Path.GetFileName(receipt.FileName) != receipt.FileName ||
            ChatStore.Hash(JsonSerializer.SerializeToUtf8Bytes(new
            {
                kind = receipt.Kind, fileName = receipt.FileName, hash = receipt.Sha256, source = receipt.Source,
            })) != job)
            throw new InvalidDataException("PIX 导出回执与当前捕获或作业 ID 不匹配。");
        await using var payload = new FileStream(Path.Combine(folder, receipt.FileName), FileMode.Open, FileAccess.Read,
            FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (payload.Length != receipt.Bytes ||
            Convert.ToHexString(await SHA256.HashDataAsync(payload, token)) != receipt.Sha256)
            throw new InvalidDataException("PIX 导出文件的字节数或哈希已变化。");
        return receipt;
    }

    internal static string Folder(string job)
    {
        if (job.Length != 64 || !job.All(Uri.IsHexDigit))
            throw new ArgumentException("PIX 导出作业 ID 无效。");
        return Path.Combine(Root, job);
    }

    internal static async Task CopyVerified(string sourcePath, string destination, PixExportReceipt receipt, CancellationToken token)
    {
        await using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true))
        await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true))
        {
            if (source.Length != receipt.Bytes) throw new InvalidDataException("资源长度与 PIX 导出回执不符。");
            await source.CopyToAsync(output, token).ConfigureAwait(false);
        }
        await using var staged = File.OpenRead(destination);
        if (staged.Length != receipt.Bytes ||
            Convert.ToHexString(await SHA256.HashDataAsync(staged, token).ConfigureAwait(false)) != receipt.Sha256)
            throw new InvalidDataException("资源字节与 PIX 导出回执不符。");
    }
}
