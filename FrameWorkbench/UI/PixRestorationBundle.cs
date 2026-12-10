using System.IO;
using System.Text.Json;
using System.Buffers.Binary;

namespace FrameWorkbench;

internal sealed record PixRestorationBundle(string Id, string CaptureSha256, int? ReplayModId, long ReplayVersion,
    PixExportReceipt[] Exports, string[] Missing)
{
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PixFrameWorkbench", "RestorationBundles");

    internal static async Task<PixRestorationBundle> Create(string capture, int? mod, long version,
        IEnumerable<string> exportIds, string[] missing, CancellationToken token)
    {
        var exports = new List<PixExportReceipt>();
        foreach (string id in exportIds.Distinct(StringComparer.Ordinal))
        {
            var export = await PixExportStore.Verify(id, capture, token).ConfigureAwait(false);
            if (export.Source.ReplayModId != mod || export.Source.ReplayVersion != version)
                throw new ArgumentException("还原包中的导出必须来自同一 PIX 回放版本。");
            exports.Add(export);
        }

        var gaps = missing.ToList();
        foreach (var mesh in exports.Where(export => export.Kind == "mesh"))
        {
            var attributes = await MeshAttributes(mesh, token).ConfigureAwait(false);
            foreach (string name in new[] { "NORMAL", "TANGENT", "TEXCOORD_0" }.Where(name => !attributes.Contains(name)))
                gaps.Add($"Global ID {mesh.Source.GlobalId} · {mesh.Source.Slot} · 缺少 {name}");
        }
        var bundle = new PixRestorationBundle("", capture, mod, version, exports.ToArray(), gaps.Distinct().ToArray());
        bundle = bundle with { Id = bundle.Fingerprint() };
        Directory.CreateDirectory(Root);
        return await Publish(bundle, token).ConfigureAwait(false);
    }

    internal static async Task<PixRestorationBundle> Read(string id, CancellationToken token)
    {
        string path = Path.Combine(Folder(id), "manifest.json");
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > 512 * 1024)
            throw new IOException("找不到还原包清单。");
        var bundle = JsonSerializer.Deserialize<PixRestorationBundle>(
            await File.ReadAllBytesAsync(path, token).ConfigureAwait(false));
        if (bundle == null || bundle.Id != id || bundle.Fingerprint() != id)
            throw new InvalidDataException("还原包清单已变化。");
        return bundle;
    }

    private static async Task<PixRestorationBundle> Publish(PixRestorationBundle bundle, CancellationToken token)
    {
        string folder = Folder(bundle.Id);
        if (!Directory.Exists(folder))
        {
            string staging = Path.Combine(Root, ".staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            var payloads = new List<string>();
            string manifest = Path.Combine(staging, "manifest.json");
            try
            {
                foreach (var receipt in bundle.Exports)
                {
                    string payload = Path.Combine(staging, PayloadName(receipt));
                    payloads.Add(payload);
                    await PixExportStore.CopyVerified(Path.Combine(PixExportStore.Folder(receipt.JobId), receipt.FileName),
                        payload, receipt, token).ConfigureAwait(false);
                }
                await File.WriteAllBytesAsync(manifest, JsonSerializer.SerializeToUtf8Bytes(bundle), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                try { Directory.Move(staging, folder); }
                catch (IOException) when (Directory.Exists(folder)) { }
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    foreach (string payload in payloads) File.Delete(payload);
                    File.Delete(manifest);
                    Directory.Delete(staging);
                }
            }
        }
        return await Read(bundle.Id, token).ConfigureAwait(false);
    }

    private static async Task<HashSet<string>> MeshAttributes(PixExportReceipt receipt, CancellationToken token)
    {
        await using var file = File.OpenRead(Path.Combine(PixExportStore.Folder(receipt.JobId), receipt.FileName));
        byte[] header = new byte[20];
        await file.ReadExactlyAsync(header, token).ConfigureAwait(false);
        uint jsonBytes = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
        if (!header.AsSpan(0, 4).SequenceEqual("glTF"u8) || jsonBytes is 0 or > 64 * 1024 ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16)) != 0x4E4F534A)
            throw new InvalidDataException("还原包中的 GLB 头无效。");
        byte[] json = new byte[jsonBytes];
        await file.ReadExactlyAsync(json, token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("meshes")[0].GetProperty("primitives")[0]
            .GetProperty("attributes").EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
    }

    private string Fingerprint() => ChatStore.Hash(JsonSerializer.SerializeToUtf8Bytes(this with { Id = "" }));

    internal static string PayloadName(PixExportReceipt receipt) =>
        receipt.JobId + Path.GetExtension(receipt.FileName);

    internal static string Folder(string id)
    {
        if (id.Length != 64 || !id.All(Uri.IsHexDigit))
            throw new ArgumentException("无效的 PIX 还原包 ID。");
        return Path.Combine(Root, id);
    }
}
