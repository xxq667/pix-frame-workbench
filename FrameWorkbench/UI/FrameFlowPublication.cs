using System.IO;
using System.Text.Json;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    private sealed record FlowPublication(DateTimeOffset SavedAt, FrameFlowDocument Latest, FrameFlowDocument? LastComplete);
    private static readonly SemaphoreSlim FlowPublicationGate = new(1);
    private FrameFlowDocument? latestPublishedFlow;

    private string? FlowCompanion()
    {
        string path = CapturePath();
        return File.Exists(path) ? Path.GetFullPath(path) + ".frame-flow" : null;
    }

    private static string LocalPublication(string hash) => Path.Combine(FrameFlowRoot, "Publications", hash + ".json");

    private static IEnumerable<FrameFlowTexture> PublishedFlowImages(FrameFlowDocument doc) =>
        doc.Stages.SelectMany(s => s.Textures).SelectMany(t => t.Before is { } before ? new[] { t, before } : [t])
            .Concat(doc.MediaDetails ?? []);

    private async Task<FlowPublication[]> ReadFlowPublications(string hash, CancellationToken token)
    {
        var records = new List<FlowPublication>();
        var companion = FlowCompanion();
        if (companion != null) await Read(Path.Combine(companion, "current.json"), Path.Combine(companion, "media"));
        await Read(LocalPublication(hash), null);
        return records.OrderByDescending(r => r.SavedAt).ToArray();

        async Task Read(string path, string? media)
        {
            try
            {
                if (await ReadFlowStore<FlowPublication>(path, token) is { Latest: { } latest } record && latest.Hash == hash)
                    records.Add(record with
                    {
                        Latest = latest with { PublishedMediaDirectory = media },
                        LastComplete = record.LastComplete is { } complete ? complete with { PublishedMediaDirectory = media } : null,
                    });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                System.Diagnostics.Trace.TraceWarning("PIX 流程图发布记录: {0}", ex.Message);
            }
        }
    }

    private async Task<(string Storage, FrameFlowDocument Result)> SaveFlowPublication(FrameFlowDocument result, string hash,
        CancellationToken token, Func<bool> current)
    {
        await FlowPublicationGate.WaitAsync(token);
        try
        {
            var prior = await ReadFlowPublications(hash, token);
            var complete = result.AnalysisComplete ? result : lastCompleteFlow ??
                prior.Select(r => r.LastComplete).FirstOrDefault(d => d is { AnalysisComplete: true } && d.Hash == hash);
            if (complete == null && !result.AnalysisComplete)
            {
                // Keep the legacy file as a separately readable revision.
                try
                {
                    var legacy = await ReadFlowStore<FrameFlowDocument>(FlowFile(hash), token);
                    if (legacy is { AnalysisComplete: true } && legacy.Hash == hash) complete = legacy;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                { System.Diagnostics.Trace.TraceWarning("PIX 旧流程图发布记录: {0}", ex.Message); }
            }
            var record = new FlowPublication(DateTimeOffset.UtcNow, result, complete);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record, FrameFlowText.Json);
            if (bytes.Length > 96 * 1024 * 1024) throw new IOException("流程图发布记录超出缓存大小限制。");
            if (FlowCompanion() is { } companion)
            {
                string media = Path.Combine(companion, "media");
                try
                {
                    await CopyMedia(media);
                    await WriteFlowAtomic(Path.Combine(companion, "current.json"), bytes, token, current);
                    return ("companion", result with { PublishedMediaDirectory = media });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.TraceWarning("PIX 流程图伴随目录: {0}", ex.Message);
                }
            }
            await CopyMedia(Path.Combine(FrameFlowRoot, "Media"));
            await WriteFlowAtomic(LocalPublication(hash), bytes, token, current);
            return ("local", result);

            async Task CopyMedia(string target)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var doc in new[] { result, complete }.OfType<FrameFlowDocument>())
                {
                    foreach (var image in PublishedFlowImages(doc))
                    {
                        token.ThrowIfCancellationRequested();
                        if (image.Sha256 is not { Length: 64 } sha || !sha.All(Uri.IsHexDigit) || !seen.Add(sha)) continue;
                        string destination = Path.Combine(target, sha + ".png");
                        if (await ReadVerifiedFlowMedia(destination, sha, token) != null) continue;
                        var source = await ReadVerifiedFlowMedia(MediaFile(sha, doc.PublishedMediaDirectory), sha, token);
                        if (source != null) await WriteFlowAtomic(destination, source, token, current);
                        else if (ReferenceEquals(doc, result)) throw new IOException("本次发布的流程图证据文件已失效。");
                    }
                }
            }
        }
        finally { FlowPublicationGate.Release(); }
    }

    private static async Task<byte[]?> ReadVerifiedFlowMedia(string path, string hash, CancellationToken token)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length is < 1 or > 8 * 1024 * 1024) return null;
            using var stream = file.OpenRead();
            var bytes = new byte[(int)file.Length];
            await stream.ReadExactlyAsync(bytes, token);
            return stream.ReadByte() == -1 && ChatStore.Hash(bytes) == hash ? bytes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
