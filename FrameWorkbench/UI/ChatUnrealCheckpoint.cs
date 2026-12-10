using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FrameWorkbench;

internal sealed record ChatUnrealCheckpoint(string Id, string ProjectId, string Kind, string Status, bool Watch,
    string? Level, string? ReferenceExportId, string[] WrittenPackages, string? Diagnostic)
{
    internal bool Pending => Status is "queued" or "running" or "cancelling";

    internal static bool Record(ChatTurn turn, PixUnrealJob job, bool submitted = false)
    {
        if (job.ProjectId != turn.ProjectId) return false;
        if (job.Origin is { } origin && (origin.CaptureId != ChatStore.CaptureId(turn.Target.Capture) ||
            origin.ReplayVersion != turn.Target.Modification || origin.ReplayModId != turn.Target.ReplayModId)) return false;
        int index = turn.UnrealJobs.FindIndex(item => item.Id == job.Id);
        var previous = index < 0 ? null : turn.UnrealJobs[index];
        string? level = (job.Result?["level"] as JsonValue)?.ToString() ?? job.TargetLevel ?? previous?.Level;
        string[] packages = job.Result?["writtenPackages"] is JsonArray paths
            ? paths.OfType<JsonValue>().Select(path => path.ToString()).ToArray() : previous?.WrittenPackages ?? [];
        var next = new ChatUnrealCheckpoint(job.Id, job.ProjectId, job.Kind, job.Status, submitted || previous?.Watch == true,
            level, job.ReferenceExportId ?? previous?.ReferenceExportId, packages, job.Diagnostic);
        if (previous != null && (previous with { WrittenPackages = packages }) == next && previous.WrittenPackages.SequenceEqual(packages))
            return false;
        if (index < 0) turn.UnrealJobs.Add(next); else turn.UnrealJobs[index] = next;
        return true;
    }

    internal static bool CanContinue(ChatTurn turn) => turn.UnrealJobs.Count != 0 || turn.ProjectId != null &&
        (turn.Exports.Count != 0 || turn.UnrealContinueFrom != null ||
         turn.Activities.Any(item => item.StartsWith("PIX MCP · pix_", StringComparison.Ordinal) &&
             item.Contains("unreal", StringComparison.Ordinal)));

    internal static async Task WaitAsync(Func<CancellationToken, Task<bool>> hasPending, CancellationToken token,
        TimeProvider? clock = null)
    {
        while (await hasPending(token))
            await Task.Delay(TimeSpan.FromSeconds(2), clock ?? TimeProvider.System, token);
    }

    internal static string? Input(ChatTurn turn, PixProject project)
    {
        if (turn.UnrealJobs.Count == 0 && turn.Exports.Count == 0) return null;
        var jobResults = turn.UnrealJobs.TakeLast(24).Select(job => new
        {
            job.Id, job.Kind, job.Status, job.Level, job.ReferenceExportId,
            writtenPackages = job.WrittenPackages.Select(package => new { package, exists = PackageExists(project, package) }),
            levelExists = job.Level == null ? (bool?)null : PackageExists(project, job.Level),
            diagnostic = job.Diagnostic is { } note ? FrameFlowText.Limit(note, 360) : null,
        });
        var exports = turn.Exports.TakeLast(24).Select(receipt => new
        {
            receipt.JobId, receipt.Kind, receipt.FileName, receipt.Sha256,
            receipt.Source.GlobalId, receipt.Source.Slot, receipt.Source.Format, receipt.Source.ReplayVersion, receipt.Source.ReplayModId,
        });
        return "以下是当前工程的 UE 作业和回放导出检查点。先继续未完成的步骤。已保存的目标先查询，未确认的写入先检查 UE。\n" +
            JsonSerializer.Serialize(new { project.Id, captureId = ChatStore.CaptureId(turn.Target.Capture),
                replayVersion = turn.Target.Modification, turn.Target.ReplayModId, jobs = jobResults, exports });
    }

    private static bool PackageExists(PixProject project, string package)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(package, @"\A/Game/(?:[\p{L}\p{N}_]+/)*[\p{L}\p{N}_]+\z")) return false;
        string path = Path.Combine(project.Root, "Content", package[6..].Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(path + ".umap") || File.Exists(path + ".uasset");
    }
}
