using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    private async Task<JsonNode> CallShaderWorkspace(PixTool tool, ChatTurn turn, JsonObject arguments, CancellationToken token)
    {
        string? Text(string key) => arguments[key]?.GetValue<string>();
        if (tool == PixTool.OpenShaderWorkspace)
        {
            uint id = arguments["globalId"]?.GetValue<uint>() ?? turn.Target.Event ?? throw new ArgumentException("请先选择 PIX 捕获中的事件。");
            var opened = await OpenShaderWorkspace(id, Text("stage")!, arguments["queue"]?.GetValue<uint>(), arguments["index"]?.GetValue<int>(), token);
            if (arguments["show"]?.GetValue<bool>() == true) SelectShaderWorkspace(opened);
            return ShaderWorkspaceStatus(opened);
        }
        var workspace = ShaderWorkspace(Text("workspaceId")!);
        string? revision = Text("revision");
        if (tool == PixTool.WriteShaderWorkspace)
        {
            SaveShaderWorkspace(workspace, revision, Text("source")!);
            return ShaderWorkspaceStatus(workspace);
        }
        if (tool == PixTool.GetShaderWorkspace) return ReadShaderWorkspace(workspace, Text("section") ?? "status", arguments["offset"]?.GetValue<int>() ?? 0);
        if (tool == PixTool.PublishShaderWorkspaceReview)
        {
            PublishShaderWorkspaceReview(workspace, revision!, arguments["review"]!.AsObject());
            return ShaderWorkspaceStatus(workspace);
        }
        if (tool == PixTool.SetShaderWorkspaceWatch) return WatchShaderWorkspace(workspace, Text("action")!);
        if (tool == PixTool.ShaderDebugSnapshot) return await ShaderWorkspaceSnapshot(workspace, Text("action")!, Text("snapshotId"), token);
        return tool switch
        {
            PixTool.RecoverShaderWorkspace => QueueShaderWorkspaceJob(workspace, "recover", stopping => RecoverShaderWorkspace(workspace, revision, stopping)),
            PixTool.CompileShaderWorkspace => QueueShaderWorkspaceJob(workspace, "compile", stopping => CompileShaderWorkspaceRevision(workspace, revision!, stopping)),
            PixTool.ApplyShaderCandidate => QueueShaderWorkspaceJob(workspace, "apply",
                stopping => ApplyShaderWorkspaceCandidate(workspace, revision!, Text("candidateId")!, stopping), turn.Id, token),
            PixTool.RestoreShaderReplay => QueueShaderWorkspaceJob(workspace, "restore",
                stopping => RestoreShaderWorkspace(workspace, Text("scope") == "preview", stopping), turn.Id, token),
            PixTool.ShaderRtPreview => QueueShaderWorkspaceJob(workspace, "preview", stopping => PreviewShaderWorkspace(workspace, revision!,
                arguments["offset"]!.GetValue<int>(), arguments["length"]!.GetValue<int>(), arguments["slot"]!.GetValue<int>(), stopping), turn.Id, token),
            _ => throw new ArgumentException("未知的着色器工作区操作。"),
        };
    }

    private void PublishShaderWorkspaceReview(ShaderWorkspaceState workspace, string revision, JsonObject review)
    {
        string source = ReadShaderRevision(workspace, revision);
        if (workspace.CandidateRevision != revision || workspace.Candidate?.Source.InterfaceMatches != true)
            throw new InvalidOperationException("请先编译并核实这份源码版本的接口。");
        if (review.Any(field => field.Key is not ("summary" or "aliases" or "sections")) ||
            !ReadReviewText(review["summary"], 4000, out _) ||
            review["aliases"] is not (null or JsonArray { Count: <= 64 }) || review["sections"] is not (null or JsonArray { Count: <= 64 }))
            throw new ArgumentException("请提供语义摘要与可核实的资源别名。");
        var functions = PixShaderSource.Outline(source, false).GroupBy(function => function.Name, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var value in review["sections"]?.AsArray() ?? new JsonArray())
            if (value is not JsonObject part || part.Any(field => field.Key is not ("function" or "title" or "summary")) ||
                !ReadReviewText(part["function"], 128, out string function) || !functions.Remove(function) ||
                !ReadReviewText(part["title"], 120, out _) || !ReadReviewText(part["summary"], 500, out _))
                throw new ArgumentException("渲染目录的说明必须对应当前源码中可唯一定位的函数。");
        var seen = new HashSet<(string, string)>();
        foreach (var entry in review["aliases"]?.AsArray() ?? new JsonArray())
        {
            if (entry is not JsonObject alias || alias.Any(field => field.Key is not ("slot" or "resourceId" or "name" or "evidence")) ||
                !ReadReviewText(alias["slot"], 160, out string slot) || !ReadReviewText(alias["resourceId"], 20, out string resource) ||
                !ReadReviewText(alias["name"], 100, out _) || !ReadReviewText(alias["evidence"], 500, out _) ||
                !seen.Add((slot, resource)) || !workspace.Bindings.Concat(workspace.Targets).Any(item => item.Slot == slot && item.ResourceId == resource))
                throw new ArgumentException("资源别名必须对应当前已核实的绑定槽位与资源 ID，并附上依据。");
        }
        workspace.Manifest = PixShaderWorkspaceStore.Review(workspace.Manifest, revision, (JsonObject)review.DeepClone());
        ShaderWorkspaceChanged?.Invoke(workspace);

        static bool ReadReviewText(JsonNode? node, int max, out string text)
        {
            text = "";
            if (node is not JsonValue value || !value.TryGetValue<string>(out var candidate) ||
                string.IsNullOrWhiteSpace(candidate) || candidate.Length > max) return false;
            text = candidate;
            return true;
        }
    }

    internal async Task<JsonNode> ShaderWorkspaceSnapshot(ShaderWorkspaceState workspace, string action, string? id, CancellationToken token)
    {
        if (action == "list") return JsonSerializer.SerializeToNode(PixShaderWorkspaceStore.Snapshots(workspace.Id).Select(snapshot =>
            new { snapshot.Id, snapshot.Label, snapshot.Revision, snapshot.Slot, snapshot.ResourceId }).ToArray())!;
        if (action == "save")
        {
            var current = workspace.Preview ?? throw new InvalidOperationException("请先生成可验证的 RT 调试快照。");
            return JsonSerializer.SerializeToNode(PixShaderWorkspaceStore.SaveSnapshot(workspace.Id, current))!;
        }
        var snapshot = PixShaderWorkspaceStore.Snapshots(workspace.Id).SingleOrDefault(value => value.Id == id)
            ?? throw new ArgumentException("当前工作区没有该快照。");
        _ = await ReadShaderWorkspaceImage(workspace, snapshot.Before, token);
        _ = await ReadShaderWorkspaceImage(workspace, snapshot.Preview, token);
        workspace.Preview = snapshot;
        SelectShaderWorkspace(workspace);
        ShaderWorkspaceChanged?.Invoke(workspace);
        return JsonSerializer.SerializeToNode(snapshot)!;
    }
}
