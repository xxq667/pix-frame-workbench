using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    private sealed record FlowExportJob(string Kind, string View, FrameFlowDocument Diagram, Task<PixExportReceipt[]> Work);
    private readonly Dictionary<string, FlowExportJob> flowExports = [];

    private JsonNode QueueFlowExport(JsonObject args)
    {
        if (args["jobId"]?.GetValue<string>() is { } jobId)
        {
            if (!flowExports.TryGetValue(jobId, out var job) || !IsCurrentFlow(job.Diagram))
                throw new ArgumentException("找不到当前捕获和流程图的导出作业。");
            string state = job.Work.IsCompletedSuccessfully ? "completed" : job.Work.IsCanceled ? "cancelled" :
                job.Work.IsFaulted ? "failed" : "running";
            return JsonSerializer.SerializeToNode(new { jobId, kind = job.Kind, view = job.View, state,
                exports = job.Work.IsCompletedSuccessfully ? job.Work.Result : null,
                error = job.Work.IsFaulted ? job.Work.Exception?.GetBaseException().Message : null }, FrameFlowText.Json)!;
        }
        if (flowDocument is not { } diagram || !IsCurrentFlow(diagram))
            throw new InvalidOperationException("请先发布当前捕获的整帧流程图。");
        if (flowExports.Values.Any(x => !x.Work.IsCompleted))
            throw new InvalidOperationException("流程图已有一个正在运行的导出作业。");
        if (flowExports.Count >= 16) flowExports.Remove(flowExports.Keys.First());
        string kind = args["kind"]?.GetValue<string>() ?? "png";
        string view = kind == "pipeline-stage" ? "full" : args["view"]?.GetValue<string>() ?? "overview";
        var presentation = view switch
        {
            "overview" => FrameFlowView.Overview,
            "full" => FrameFlowView.Full,
            _ => throw new ArgumentException("导出视图须为 overview 或 full。"),
        };
        uint? id = args["globalId"]?.GetValue<uint>();
        if (kind == "pipeline-stage" && (id == null || Resolve(id.Value) == null))
            throw new ArgumentException("单事件管线图需要可回放的 Global ID。");
        string key = Guid.NewGuid().ToString("N");
        flowExports[key] = new(kind, view, diagram, ExportFlowArtifacts(diagram, kind, id, presentation, flowRequests.Token));
        return new JsonObject { ["jobId"] = key, ["kind"] = kind, ["view"] = view, ["state"] = "running" };
    }

    private async Task<PixExportReceipt[]> ExportFlowArtifacts(FrameFlowDocument diagram, string kind, uint? id,
        FrameFlowView view, CancellationToken token)
    {
        await Dispatcher.Yield(DispatcherPriority.Background);
        RequireCurrent(diagram, token);
        string hash = diagram.Hash ?? await CaptureDigest(token) ?? throw new IOException("请先保存 PIX 捕获。");
        var anchor = diagram.Stages.FirstOrDefault()?.FirstId ?? 0;
        uint queue = diagram.Stages.FirstOrDefault()?.Queue ?? 0;
        if (id is uint gid && Resolve(gid) is { } location)
        {
            anchor = gid;
            queue = location.Context.Id;
        }
        var source = new PixExportSource(diagram.Name, hash, diagram.ModId, diagram.Modification, anchor, queue, "0",
            "FrameFlow", kind == "png" ? "PNG" : "SVG", null, null);
        if (kind != "png")
        {
            byte[] svg = kind == "pipeline-stage" ? await PipelineFlowSvg(id!.Value, token) : RenderFlowSvg(diagram, kind, view);
            RequireCurrent(diagram, token);
            return [await PixExportStore.Publish("frame-flow-" + kind, ".svg", svg, source, token)];
        }
        string folder = Path.Combine(FrameFlowRoot, "ExportStaging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var paths = Array.Empty<string>();
        try
        {
            paths = await Flow.ExportToFile(diagram, Path.Combine(folder, "flow.png"), false, token, view);
            var receipts = new List<PixExportReceipt>();
            foreach (var (index, path) in paths.Index())
            {
                RequireCurrent(diagram, token);
                var bytes = await File.ReadAllBytesAsync(path, token);
                receipts.Add(await PixExportStore.Publish("frame-flow-png", $"-page-{index + 1:D3}.png", bytes, source, token));
            }
            return receipts.ToArray();
        }
        finally
        {
            foreach (string path in paths) File.Delete(path);
            Directory.Delete(folder);
        }
    }

    private async Task<byte[]> PipelineFlowSvg(uint id, CancellationToken token)
    {
        if (!FlowReplayReady) throw new InvalidOperationException("请先在 PIX 中开始回放。");
        var location = Resolve(id) ?? throw new ArgumentException("此 Global ID 无法定位。");
        var bindings = await GpuResourceManager.GetInstance(document).GetPipelineResourcesAsync(id).WaitAsync(token);
        if (bindings?.Hr.Succeeded != true) throw new InvalidOperationException("PIX 尚未提供管线绑定。");
        var labels = bindings.Items.Where(i => i.Resource != null && i.ReferencePoint.EngineRecord.Bound != 0 &&
                i.ReferencePoint.EngineRecord.Hr >= 0)
            .GroupBy(i => TextureBrowser.StageName(i.ReferencePoint.EngineSlot.Stage.Type))
            .Select(g => $"{g.Key} · {g.Count()} 个绑定").Take(24).ToArray();
        if (labels.Length == 0) labels = ["PIX 未返回可定位的管线绑定"];
        string action = GetData(location.Context)?.GetEvent(location.Index)?.Name ?? "";
        return DrawSvg($"Global ID {id} · {action}", labels, []);
    }

    private static byte[] RenderFlowSvg(FrameFlowDocument diagram, string kind, FrameFlowView view)
    {
        var stages = diagram.Presentation.Stages(diagram, view).ToArray();
        var labels = stages.Select(s => $"{s.Title} · 队列 {s.Queue} · {s.ActionCount} 个动作").ToArray();
        if (view == FrameFlowView.Overview && diagram.Presentation.AuxiliaryStages > 0)
            labels = [.. labels, diagram.Presentation.AuxiliaryLabel];
        var links = new List<(int From, int To, string Label)>();
        if (kind == "resource-flow")
        {
            foreach (var (to, stage) in stages.Index())
                foreach (var handoff in stage.Inputs)
                {
                    var from = Array.FindIndex(stages, s => FrameFlowPresentation.Contains(s, handoff.Producer));
                    if (from == to)
                    {
                        from = labels.Length;
                        labels = [.. labels, $"Global ID {handoff.Producer.Global} · {handoff.Producer.ResourceName}"];
                    }
                    if (from >= 0) links.Add((from, to, $"{handoff.Producer.Global} → {handoff.Consumer.Global} · {handoff.Producer.ResourceName}"));
                }
        }
        var drawnLinks = links.GroupBy(l => (l.From, l.To)).Select(g =>
            (g.Key.From, g.Key.To, Label: string.Join("\n", g.Select(l => l.Label).Distinct()))).ToArray();
        return DrawSvg(diagram.Title ?? diagram.Name, labels, drawnLinks,
            $"{diagram.AnalysisStatus} · {diagram.Presentation.Coverage(diagram, view)}");
    }

    private static byte[] DrawSvg(string title, string[] labels, IReadOnlyList<(int From, int To, string Label)> links,
        string? coverage = null)
    {
        XNamespace ns = "http://www.w3.org/2000/svg";
        int top = coverage == null ? 50 : 69;
        int height = Math.Max(120, top + 20 + labels.Length * 47);
        var svg = new XElement(ns + "svg", new XAttribute("width", 1030), new XAttribute("height", height),
            new XAttribute("viewBox", $"0 0 1030 {height}"), new XAttribute("font-family", "Segoe UI, Microsoft YaHei, sans-serif"),
            new XElement(ns + "rect", new XAttribute("width", "100%"), new XAttribute("height", "100%"), new XAttribute("fill", "#161c24")),
            new XElement(ns + "defs", new XElement(ns + "marker", new XAttribute("id", "arrow"), new XAttribute("markerWidth", 7),
                new XAttribute("markerHeight", 7), new XAttribute("refX", 6), new XAttribute("refY", 3), new XAttribute("orient", "auto"),
                new XElement(ns + "path", new XAttribute("d", "M0 0 L7 3 L0 6Z"), new XAttribute("fill", "#78a7d6")))),
            Text(24, 32, title, 19));
        if (coverage != null) svg.Add(Text(24, 53, coverage, 13));
        foreach (var (number, edge) in links.Distinct().Index())
        {
            int x = 760 + number % 12 * 22;
            int y0 = top + 16 + edge.From * 47, y1 = top + 16 + edge.To * 47;
            svg.Add(new XElement(ns + "path", new XAttribute("d", $"M724 {y0} H{x} V{y1} H724"),
                new XAttribute("stroke", "#78a7d6"), new XAttribute("stroke-width", "1.3"), new XAttribute("fill", "none"),
                new XAttribute("marker-end", "url(#arrow)"), new XElement(ns + "title", edge.Label)));
        }
        foreach (var (index, label) in labels.Index())
        {
            int y = top + index * 47;
            svg.Add(new XElement(ns + "rect", new XAttribute("x", 22), new XAttribute("y", y), new XAttribute("width", 702),
                new XAttribute("height", 32), new XAttribute("rx", 4), new XAttribute("fill", "#273544")),
                Text(34, y + 21, label, 13));
        }
        return Encoding.UTF8.GetBytes(svg.ToString(SaveOptions.DisableFormatting));

        XElement Text(int x, int y, string value, int size) => new(ns + "text", new XAttribute("x", x), new XAttribute("y", y),
            new XAttribute("fill", "#edf4fc"), new XAttribute("font-size", size), FrameFlowText.Limit(value, 85));
    }
}
