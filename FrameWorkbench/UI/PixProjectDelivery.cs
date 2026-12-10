using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace FrameWorkbench;

internal sealed record PixProjectDeliveryReceipt(string ProjectId, string JobId, string Editor, string RelativeDirectory,
    string FileName, string Sha256, long Bytes);

internal static class PixProjectDelivery
{
    internal static async Task<PixProjectDeliveryReceipt> Deliver(PixProject project, PixExportReceipt export, CancellationToken token)
    {
        var receipt = Expected(project, export);
        var folder = Folder(project, receipt);
        if (Directory.Exists(folder))
            return await Verify(project, export, token);
        string parent = Path.GetDirectoryName(folder)!;
        Directory.CreateDirectory(parent);
        string staging = Path.Combine(parent, ".pix-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        string stagedFile = Path.Combine(staging, receipt.FileName);
        string stagedManifest = Path.Combine(staging, "pix-manifest.json");
        try
        {
            await using (var input = new FileStream(Path.Combine(PixExportStore.Folder(export.JobId), export.FileName),
                FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous))
            await using (var output = new FileStream(stagedFile, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous))
                await input.CopyToAsync(output, token);
            await VerifyFile(stagedFile, receipt, token);
            await File.WriteAllBytesAsync(stagedManifest, JsonSerializer.SerializeToUtf8Bytes(export), token);
            token.ThrowIfCancellationRequested();
            try { Directory.Move(staging, folder); }
            catch (IOException) when (Directory.Exists(folder)) { }
            return await Verify(project, export, token);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                File.Delete(stagedFile);
                File.Delete(stagedManifest);
                Directory.Delete(staging);
            }
        }
    }

    internal static async Task<PixProjectDeliveryReceipt> Verify(PixProject project, PixExportReceipt export, CancellationToken token)
    {
        var receipt = Expected(project, export);
        string folder = Folder(project, receipt);
        await VerifyFile(Path.Combine(folder, receipt.FileName), receipt, token);
        var path = Path.Combine(folder, "pix-manifest.json");
        if (new FileInfo(path).Length > 32_768 ||
            JsonSerializer.Deserialize<PixExportReceipt>(await File.ReadAllBytesAsync(path, token)) != export)
            throw new InvalidDataException("项目中的 PIX 交付清单已变化。");
        return receipt;
    }

    internal static string Folder(PixProject project, PixProjectDeliveryReceipt receipt)
    {
        if (project.Id != receipt.ProjectId || receipt.JobId.Length != 64 || !receipt.JobId.All(Uri.IsHexDigit))
            throw new ArgumentException("此交付不属于当前选择的工程。");
        string folder = Path.GetFullPath(Path.Combine(project.Root, RelativeDirectory(project.Editor, receipt.JobId)));
        for (string? current = folder; current != null; current = Path.GetDirectoryName(current))
        {
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("PIX 工程交付目录包含重解析点。");
            if (string.Equals(current, project.Root, StringComparison.OrdinalIgnoreCase))
                return folder;
        }
        throw new IOException("PIX 工程交付目录超出项目根目录。");
    }

    private static PixProjectDeliveryReceipt Expected(PixProject project, PixExportReceipt export)
    {
        PixProject.Create(project.Root, project.Editor);
        if (export.Kind is not ("mesh" or "texture" or "buffer" or "shader"))
            throw new ArgumentException("请选择已导出的捕获资源。");
        if (project.Editor == "Unity" && !Directory.Exists(Path.Combine(project.Root, "Assets")))
            throw new ArgumentException("所选 Unity 工程没有 Assets 目录。");
        if (project.Editor == "Unreal" && !Directory.EnumerateFiles(project.Root, "*.uproject").Any())
            throw new ArgumentException("所选 Unreal 工程根目录没有 .uproject 文件。");
        return new PixProjectDeliveryReceipt(project.Id, export.JobId, project.Editor,
            RelativeDirectory(project.Editor, export.JobId).Replace('\\', '/'), export.FileName, export.Sha256, export.Bytes);
    }

    private static string RelativeDirectory(string editor, string job) => editor == "Unity"
        ? Path.Combine("Assets", "PIX Frame Workbench", job) : Path.Combine("PIX Imports", job);

    private static async Task VerifyFile(string path, PixProjectDeliveryReceipt receipt, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length != receipt.Bytes ||
            Convert.ToHexString(await SHA256.HashDataAsync(file, token)) != receipt.Sha256)
            throw new InvalidDataException("项目中的 PIX 交付文件已变化。");
    }
}
