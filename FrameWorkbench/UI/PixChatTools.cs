using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using System.Xml;
using System.Xml.Linq;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace FrameWorkbench;

internal sealed class PixChatToolPipe : IAsyncDisposable
{
    private readonly CancellationTokenSource stop;
    private readonly Task serving;
    internal string Name { get; } = PixMcpProtocol.PipePrefix + Guid.NewGuid().ToString("N");

    internal PixChatToolPipe(Dispatcher dispatcher, Func<JsonObject, CancellationToken, Task<JsonObject>> run, CancellationToken token)
    {
        stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        serving = Task.Run(async () =>
        {
            var cancel = stop.Token;
            while (!cancel.IsCancellationRequested)
            try
            {
                await using var pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancel);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                while (await reader.ReadLineAsync(cancel) is { } line)
                {
                    JsonObject reply;
                    try
                    {
                        if (line.Length > PixMcpProtocol.MaximumCallChars || JsonNode.Parse(line) is not JsonObject call)
                            throw new InvalidDataException("PIX 工具请求无效。");
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                        timeout.CancelAfter(TimeSpan.FromSeconds(PixMcpProtocol.HostTimeout(call)));
                        var pending = await dispatcher.InvokeAsync(() => run(call, timeout.Token), DispatcherPriority.Background, timeout.Token);
                        reply = await pending;
                        timeout.Token.ThrowIfCancellationRequested();
                    }
                    catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                    {
                        reply = PixMcpProtocol.ToolError("PIX 工具超时，未自动重试。写入状态请先查回执。");
                    }
                    catch (Exception ex) when (!cancel.IsCancellationRequested && ex is not OperationCanceledException)
                    {
                        reply = PixMcpProtocol.ToolError(ex is ArgumentException or InvalidOperationException or IOException
                            ? FrameFlowText.Limit(ex.Message, 320) : "PIX 无法读取此证据。");
                    }
                    await writer.WriteLineAsync(reply.ToJsonString().AsMemory(), cancel);
                }
            }
            catch (IOException) when (!cancel.IsCancellationRequested)
            {
                // Dispose the old stream before accepting the next client. Never reuse a partial reply.
                await Task.Delay(25);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { break; }
        });
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await serving; }
        finally { stop.Dispose(); }
    }
}

internal sealed partial class EventNavigation
{
    internal async Task<JsonNode> ChatTool(ChatTurn turn, JsonObject call, CancellationToken token,
        Func<bool>? captureCurrent = null, Func<ChatTarget, byte[], ChatFile>? saveTexture = null,
        Action<PixExportReceipt>? onExport = null, PixProject? project = null,
        Action<PixProjectDeliveryReceipt>? onDelivery = null, Action<byte[]>? reviewImage = null,
        PixUnrealScriptGrant? unrealGrant = null, Func<string, PixUnrealImport?>? unrealImport = null,
        Action<PixUnrealJob, bool>? onUnrealJob = null)
    {
        var target = turn.Target;
        var unrealOrigin = new PixUnrealJobOrigin(turn.Id, ChatStore.CaptureId(target.Capture), target.Modification, target.ReplayModId)
        {
            ResumeJobIds = turn.UnrealResumed ? turn.UnrealJobs.Where(job => job.ProjectId == turn.ProjectId).Select(job => job.Id).ToArray() : [],
        };
        var (tool, arguments) = PixMcpProtocol.Validate(call, turn.Profile);
        if (tool == PixTool.GetShaderWorkspaceJob)
        {
            if (closed || document.IsClosed) throw new InvalidOperationException("该轮对话的捕获已关闭。");
            return ShaderWorkspaceJobStatus(arguments["jobId"]!.GetValue<string>());
        }
        Check();
        if (ResumableDraft(turn, turn.Id)?.Validation?.Running == true &&
            tool is not (PixTool.GetFrameRenderFlow or PixTool.OpenFrameRenderFlow or PixTool.PrepareFrameRenderFlow
                or PixTool.ValidateFrameRenderFlow or PixTool.GetContext or PixTool.LoadSkill or PixTool.ListSkills or PixTool.ListCapabilities))
            throw new InvalidOperationException("整帧校验进行中，请先通过 section=validation 读取校验状态。");
        var proofs = new Dictionary<uint, List<ChatProof>>();
        var callBindings = new Dictionary<uint, PipelineItem[]>();
        uint? U32(string key) => arguments[key]?.GetValue<uint>();
        int Number(string key, int fallback = 0) => arguments[key]?.GetValue<int>() ?? fallback;
        string? Text(string key) => arguments[key]?.GetValue<string>();
        uint QueueId() => U32("queue") ?? throw new ArgumentException("需要 GPU 队列 ID。");
        uint EventId() => U32("globalId") ?? target.Event ?? throw new ArgumentException("请选择事件，或提供 Global ID。");
        var result = tool switch
        {
            PixTool.GetContext => JsonSerializer.SerializeToNode(new
            {
                selection = ContextSelection(),
                replayReady = document.IsAnalysisRunning,
                queues = document.EngineContexts.Where(q => q.IsGpuContext() && GetData(q) != null)
                    .Select(q => new { id = q.Id, events = GetData(q)!.EventCount }).ToArray(),
            }),
            PixTool.ListEvents => List(QueueId(), Number("startIndex"), Number("count", 48)),
            PixTool.GetFrameOutline => Outline(QueueId(), Number("offset"), Number("count", 32)),
            PixTool.OpenFrameRenderFlow when Text("action") == "show" => OpenPublishedFlow(),
            PixTool.OpenFrameRenderFlow or PixTool.PrepareFrameRenderFlow =>
                await PreparePublishedFlow(turn, arguments["reanalyze"]?.GetValue<bool>() == true, token),
            PixTool.GetFrameRenderFlow when Text("section") == "validation" =>
                await ReadFlowValidation(Draft(turn, Text("flowId")), token, TimeSpan.FromSeconds(8)),
            PixTool.GetFrameRenderFlow when Text("section") == "card-media" =>
                await ReadCardMedia(Draft(turn, Text("flowId")), Number("offset"), Number("count", 6), U32("queue"), reviewImage, token),
            PixTool.GetFrameRenderFlow => ReadFrameFlow(turn, arguments),
            PixTool.InspectFrameRenderStage => await InspectFrameFlow(),
            PixTool.ValidateFrameRenderFlow => await ValidateFrameFlow(turn, arguments, token),
            PixTool.PublishFrameRenderFlow => await PublishFrameFlow(turn, Text("flowId")!, Text("revisionId")!, token),
            PixTool.RenderFrameRenderFlowDiagram => QueueFlowExport(arguments),
            PixTool.GetEvent => await Event(U32("queue"), Number("index", -1), U32("globalId"), Number("offset")),
            PixTool.GetResourceHistory => await History(EventId(), Text("resourceId"), U32("queue"), Text("access"), Number("offset")),
            PixTool.GetShader => await Shader(EventId(), Text("stage"), Text("representation") ?? "auto", Number("offset")),
            PixTool.ListSkills => JsonSerializer.SerializeToNode(PixChatSkills.Catalog(turn.Profile)),
            PixTool.LoadSkill when Text("id")?.StartsWith("re9-", StringComparison.Ordinal) == true
                => await ResearchCall(),
            PixTool.LoadSkill => LoadSkill(Text("id"), Text("reference")),
            >= PixTool.SearchSkills and <= PixTool.MeasureTextureRegions => await ResearchCall(),
            PixTool.ListCapabilities => Capabilities(),
            PixTool.GetPixelHistory => await PixelHistory(),
            PixTool.GetTextureEvidence => await TextureEvidence(),
            PixTool.GetPixel => await Pixel(),
            PixTool.GetBufferData => await BufferData(),
            PixTool.ExportResource => await ResourceExport(),
            PixTool.GetExportStatus => await ExportStatus(),
            PixTool.GetPipelineState => await PipelineState(),
            PixTool.GetConstantBuffer => await ConstantBuffer(),
            PixTool.GetProject => await ProjectInfo(),
            PixTool.IndexProjectAssets => await IndexProject(),
            PixTool.QueryProjectAssets => await QueryProject(),
            PixTool.GetShaderMetadata => await ShaderMetadata(),
            PixTool.PrepareShaderWorkspace => await PrepareShaderWorkspace(),
            PixTool.CompileShaderWorkspace when arguments.ContainsKey("jobId") => await CompileShaderWorkspace(),
            PixTool.CompileShaderWorkspace or >= PixTool.OpenShaderWorkspace => await CallShaderWorkspace(tool, turn, arguments, token),
            PixTool.GetMeshInput => await MeshInput(),
            PixTool.GetEventTiming => EventTiming(),
            PixTool.GetDebugMessages => DebugMessages(),
            PixTool.DeliverProjectExport => await ProjectDelivery(publish: true),
            PixTool.GetProjectDelivery => await ProjectDelivery(publish: false),
            PixTool.ListGpuCounters => GpuCounters(),
            PixTool.GetEventCounter => EventCounter(),
            PixTool.GetShaderDebugSession => ShaderDebugSession(),
            PixTool.StepShaderDebugSession => await StepShaderDebugSession(),
            PixTool.FindEventBindings => await FindEventBindings(),
            PixTool.ListQueueSync => ListQueueSync(),
            PixTool.CompileDxilCandidate => await CompileDxilCandidate(),
            PixTool.CreateRestorationBundle => await CreateRestorationBundle(),
            PixTool.InspectUnrealProject => await InspectUnrealProject(),
            PixTool.InspectUnrealLevelMaterials or PixTool.CopyUnrealLevelMaterials => await LiveUnreal(),
            PixTool.RunUnrealPython or PixTool.QueryUnrealEditor or PixTool.EditUnrealEditor => await EditUnreal(),
            PixTool.CompareUnrealRender => await CompareUnrealRender(),
            PixTool.GetUnrealRecipe => PixUnrealRecipe.Describe(),
            PixTool.SubmitUnrealRestoration => await SubmitUnrealRestoration(),
            PixTool.GetUnrealJob => await UnrealJob(cancel: false),
            PixTool.CancelUnrealJob => await UnrealJob(cancel: true),
            PixTool.RenderUnrealRestoration => await RenderUnrealRestoration(),
            _ => throw new InvalidOperationException("该 PIX 工具没有处理程序。"),
        };
        Check();
        if (result is JsonObject evidence && tool is not (PixTool.ListCapabilities or PixTool.LoadSkill or PixTool.GetUnrealRecipe
            or PixTool.InspectUnrealProject or PixTool.GetUnrealJob or PixTool.CancelUnrealJob or PixTool.RenderUnrealRestoration))
            evidence[tool is >= PixTool.SearchSkills and <= PixTool.ReadKnowledge ? "activePixContext" : "captureContext"] =
                JsonSerializer.SerializeToNode(new
            {
                name = Path.GetFileName(document.FullPath),
                replayVersion = target.Modification,
                replayModId = target.ReplayModId,
                captureId = ChatStore.CaptureId(target.Capture),
            });
        foreach (var (id, pending) in proofs)
        {
            turn.RetainProof(id, pending);
        }
        return result!;

        async Task<JsonNode> ResearchCall()
        {
            var host = ResearchHost.For(document.FullPath) ?? throw new InvalidOperationException("未为此捕获配置 RE9 研究工具。");
            if (turn.Profile == PixProfile.Legacy)
                throw new InvalidOperationException("本轮未启用 RE9 研究。");
            string name = call["name"]!.ToString();
            if (tool == PixTool.GetRenderStudy)
                return StudyEvidencePage((await StudyAsync(token)).Data, Text("topic"), Number("offset"), Number("count", 16));
            if (tool is PixTool.LoadSkill or PixTool.ActivateSkills or PixTool.DescribeSkill)
            {
                var selected = PixChatSkills.Available(turn.Profile).Select(x => x.Id).ToHashSet();
                if (Text("id") is { } asked && !selected.Contains(asked) ||
                    arguments["ids"] is JsonArray ids && ids.Any(x => !selected.Contains(x!.ToString())))
                    throw new ArgumentException("该专项在当前模式不可用。");
            }
            if (tool is PixTool.LoadSkill or PixTool.SearchSkills or PixTool.ActivateSkills or PixTool.DescribeSkill)
                return await host.Analyze(name, arguments, PixChatSkills.WorkerScope(turn.Profile), token);
            if (tool is not (PixTool.TraceShaderValue or PixTool.TraceResourceChain or PixTool.MeasureTextureRegions))
                return await host.Analyze(name, arguments, new { }, token);

            uint id = EventId();
            var loc = RequireExactToolAnchor(id);
            if (tool == PixTool.MeasureTextureRegions)
            {
                var item = await FindBinding(id, Text("resourceId"), Text("slot"), true);
                var place = StudyTexture(id, item);
                var surface = await StudySurface(place, token);
                Check();
                Proven(id, item);
                return await host.Analyze(name, arguments, new
                {
                    dds = surface.NativeDds,
                    source = new { globalId = id, queue = loc.Context.Id, index = loc.Index, format = surface.Format,
                        mip = surface.ResourceMip, slot = Text("slot"), resourceId = Text("resourceId"),
                        nativeObject = place.Texture!.NativeObject, view = place.Texture.Binding.View },
                }, token);
            }
            if (tool == PixTool.TraceShaderValue)
            {
                var shader = await Shader(id, Text("stage"), "il", 0, full: true);
                var il = shader["code"]?.GetValue<string>() ?? throw new InvalidOperationException("当前事件未返回完整 IL。");
                var trace = (await host.Analyze(name, arguments, new { il }, token)).AsObject();
                trace["queue"] = loc.Context.Id;
                trace["index"] = loc.Index;
                trace["reused"] = shader["reused"]?.DeepClone();
                var rows = trace["items"]!.AsArray().OfType<JsonObject>().ToArray();
                var bindings = await Bindings(id) ?? throw BindingUnavailable();
                var diagnostic = new Dictionary<PipelineItem, byte[]>();
                bool readValues = arguments["readConstants"]?.GetValue<bool>() == true;
                foreach (var row in rows)
                {
                    if (row["slot"]?.ToString() is not { } register) continue;
                    var found = bindings.Where(b => ResearchSlotMatches(SampleBinding.From(b), register,
                        Text("stage"), row["space"]?.GetValue<uint>() ?? 0)).Take(2).ToArray();
                    if (found is not [var bound]) continue;
                    var resolved = DescribeFlowBinding(loc, id, bound);
                    row["binding"] = JsonSerializer.SerializeToNode(new { resourceId = resolved.Resource.ToString(CultureInfo.InvariantCulture),
                        nativeObject = resolved.NativeObject, slot = resolved.Binding.Slot, format = resolved.Binding.Format, view = resolved.Binding.View });
                    Proven(id, bound);
                    if (!readValues || row["op"]?.ToString() != "extractvalue" ||
                        row["viewByteOffset"] is not JsonValue offset || !offset.TryGetValue<int>(out int at) ||
                        row["scalar"]?.ToString() is not { } scalar ||
                        bound.ReferencePoint.EngineSlot.Binding != PixBufferBinding.PIX_BINDING_CONSTANT) continue;
                    if (!diagnostic.TryGetValue(bound, out var bytes))
                    {
                        if (diagnostic.Count >= 4)
                        {
                            row["constantUnavailable"] = "每页最多读取四个不同 CBV，请按寄存器缩小范围。";
                            continue;
                        }
                        try { bytes = await ReadBuffer(id, bound, token); }
                        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
                        {
                            row["constantUnavailable"] = FrameFlowText.Limit(ex.Message, 200);
                            continue;
                        }
                        Check();
                        diagnostic[bound] = bytes;
                    }
                    var word = ReadScalar(bytes, at, scalar);
                    word["bindingOffsetBytes"] = bound.ReferencePoint.EngineDesc.Buffer.OffsetBytes.ToString(CultureInfo.InvariantCulture);
                    row["constant"] = word;
                }
                trace["constantReadCount"] = diagnostic.Count;
                return trace;
            }

            var items = await Bindings(id) ?? throw BindingUnavailable();
            var matches = items.Where(item => item.Resource != null &&
                (Text("resourceId") == null || item.Resource.EngineId.ToString(CultureInfo.InvariantCulture) == Text("resourceId")) &&
                ResearchSlotMatches(SampleBinding.From(item), Text("slot")!, Text("stage"), U32("space") ?? 0)).Take(2).ToArray();
            if (matches is not [var anchor]) throw new ArgumentException("请提供唯一的完整槽位、阶段及资源 ID。");
            var fact = DescribeFlowBinding(loc, id, anchor);
            Proven(id, anchor);
            var raw = await ReadHistoryRecords(fact.Resource, token);
            Check();
            if (raw == null || FlowUsage(raw) is not { } history)
                throw new InvalidOperationException("历史不可用或存在未定位读写，请查询原生资源历史。");
            var visits = history.Select(u => new FlowUsageObservation(u.Target.Context.Id, u.Target.Index,
                u.Id, u.Kind, u.Name, u.Slot)).ToArray();
            var links = StudyDocument?.Stages.SelectMany(s => s.Inputs)
                .Where(e => e.Producer == fact || e.Consumer == fact).ToArray() ?? [];
            var facts = new HashSet<PassFact> { fact };
            foreach (var link in links) { facts.Add(link.Producer); facts.Add(link.Consumer); }
            bool before = Text("direction") != "after";
            var nearby = visits.Where(v => v.Queue == fact.Queue && (before ? v.Index < fact.Index : v.Index > fact.Index) &&
                    v.Kind != UsageKind.Barrier && (!before || v.Kind != UsageKind.Read))
                .OrderBy(v => before ? -v.Index : v.Index).ToArray();
            var remoteVisits = visits.Where(v => v.Queue != fact.Queue && v.Kind != UsageKind.Barrier && (!before || v.Kind != UsageKind.Read));
            foreach (var v in nearby.Take(2).Concat(nearby.Skip(Number("offset")).Take(10))
                .Concat(remoteVisits.TakeLast(6)).Distinct())
            {
                if (Resolve(v.GlobalId) is not { } where || where.Context.Id != v.Queue || where.Index != v.Index) continue;
                var nearItems = await Bindings(v.GlobalId);
                if (nearItems == null) continue;
                foreach (var row in nearItems.Where(x => x.Resource?.EngineId == fact.Resource ||
                             fact.NativeObject != 0 && x.ReferencePoint.EngineDesc.ApiRef == fact.NativeObject))
                {
                    facts.Add(DescribeFlowBinding(where, v.GlobalId, row));
                    Proven(v.GlobalId, row);
                }
            }
            var foreign = visits.Where(v => v.Queue != fact.Queue && v.Kind != UsageKind.Barrier)
                .Select(v => (v.Queue, v.Index)).Distinct().ToArray();
            var fences = foreign.Length == 0 ? [] : ReadFrameFences(token);
            var here = (fact.Queue, fact.Index);
            var ordering = foreign.Select(remote =>
            {
                var prior = FenceProof(fences, remote, here);
                var next = FenceProof(fences, here, remote);
                var proof = (prior == null) != (next == null) ? prior ?? next : null;
                return new { remote.Queue, remote.Index, proof, state = proof == null ? "sync-required" : prior != null ? "before" : "after" };
            }).ToArray();
            var result = await host.Analyze(name, arguments, new
            {
                capture = target.Modification == 0 ? await ResearchDigest(token) : null,
                anchor = fact, facts = facts.ToArray(), history = new[] { new FlowResourceHistory(fact.Resource, visits) }, links, ordering,
            }, token);
            result["bindingInspection"] = "实时补查最近 2 行、本页前 10 行及最多 6 条外队列行。原始回放可复用同帧且匹配历史行的已保存视图。未知视图需按原生行另查。";
            return result;
        }

        JsonObject ContextSelection()
        {
            var selection = JsonSerializer.SerializeToNode(target with { Capture = Path.GetFileName(document.FullPath) })!.AsObject();
            if (target.Texture is { } texture) SetResourceId("Texture", texture);
            if (target.SelectedBinding is { } selected) SetResourceId("SelectedBinding", selected);
            return selection;

            void SetResourceId(string key, ChatBinding binding) =>
                selection[key]!["Resource"] = binding.Resource.ToString(CultureInfo.InvariantCulture);
        }

        JsonObject Capabilities()
        {
            var result = PixMcpProtocol.ToolList(turn.Profile);
            result["skills"] = JsonSerializer.SerializeToNode(PixChatSkills.Catalog(turn.Profile));
            return result;
        }

        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (closed || document.IsClosed || !ReferenceEquals(target, turn.Target) ||
                !target.MatchesReplay(document.ModManager.ActiveMod?.ApplicationNumber ?? 0, document.ModManager.ActiveMod?.Id) ||
                captureCurrent?.Invoke() == false)
                throw new InvalidOperationException("该轮对话的捕获已关闭、已切换或回放版本已变化。");
        }

        Location Locate(uint id) => Resolve(id) ?? throw new ArgumentException($"当前捕获中没有 Global ID {id}。");

        void Proven(uint globalId, PipelineItem? item = null)
        {
            if (!proofs.TryGetValue(globalId, out var marks))
                proofs[globalId] = marks = [];
            if (item?.Resource == null)
                return;
            var binding = SampleBinding.From(item);
            string kind = binding.Position?.Binding == "PIX_BINDING_SHADER" ? "Shader" : binding.Kind;
            var proof = new ChatProof(item.Resource.EngineId, binding.Slot, FrameFlowText.Limit(TextureBrowser.Name(item), 160), binding.Format,
                kind, binding.Position?.Stage ?? "");
            marks.Add(proof);
        }

        JsonNode LoadSkill(string? id, string? reference)
        {
            var skill = PixChatSkills.Available(turn.Profile).FirstOrDefault(skill => skill.Id == id && skill.ExternalReferences == null)
                ?? throw new ArgumentException("未知的 PIX Skill。");
            return JsonSerializer.SerializeToNode(new { skill.Id, skill.Title, Reference = reference,
                Instructions = reference == null ? skill.Instructions : skill.Reference(reference) })!;
        }

        EngineContext Queue(uint id) => document.EngineContexts.FirstOrDefault(q => q.IsGpuContext() && q.Id == id)
            ?? throw new ArgumentException("当前捕获中没有该 GPU 队列。");

        bool CanReplay(uint id, EngineContext context, int index) =>
            Resolve(id) is { } mapped && mapped.Context.Id == context.Id && mapped.Index == index;

        uint? ReplayId(FrameEvents tree, int index, bool last = false)
        {
            if (tree.NativeIds(index) is not { } ids)
                return null;
            uint id = last ? ids.Last : ids.First;
            return CanReplay(id, tree.Data.EngineContext, index) ? id : null;
        }

        JsonNode Outline(uint queue, int offset, int count)
        {
            var tree = TreeFor(Queue(queue));
            var outline = tree.Outline(token);
            var page = outline.Skip(offset).Take(count).Select(group => new
            {
                kind = group.Kind, name = group.Name, depth = group.Depth, count = group.Count > 0 ? (int?)group.Count : null,
                firstIndex = group.FirstIndex, lastIndex = group.LastIndex,
                firstGlobalId = Boundary(group.FirstIndex, group.LastIndex, 1),
                lastGlobalId = Boundary(group.LastIndex, group.FirstIndex, -1),
            }).ToArray();
            var stages = page.Length == 0 ? [] : Stages(queue, page.Min(g => g.firstIndex), page.Max(g => g.lastIndex));
            return JsonSerializer.SerializeToNode(new { queue, total = outline.Count, nextOffset = offset < outline.Count - count ? (int?)offset + count : null,
                groups = page, stages })!;

            uint? Boundary(int start, int end, int step)
            {
                if (start < 0 || end < 0 || (step > 0 ? start > end : start < end))
                    return null;
                for (int row = start; row != end + step; row += step)
                {
                    token.ThrowIfCancellationRequested();
                    if (ReplayId(tree, row, step < 0) is not { } id)
                        continue;
                    Proven(id);
                    return id;
                }
                return null;
            }
        }

        object[] Stages(uint queue, int first, int last) =>
            flowDocument?.Stages.Where(stage => stage.Queue == queue && stage.Last >= first && stage.First <= last)
                .Take(12).Select(stage => new { stage.First, stage.Last, name = stage.Title, source = "publishedFrameFlow" }).ToArray() ?? [];

        JsonNode List(uint queue, int start, int count)
        {
            var tree = TreeFor(Queue(queue));
            var data = tree.Data;
            var events = new List<object>();
            int end = start >= data.EventCount ? data.EventCount : start + Math.Min(count, data.EventCount - start);
            for (int i = start; i < end; i++)
            {
                if (data.GetEvent(i) is not { } evt)
                    continue;
                var replayGlobalId = ReplayId(tree, i);
                if (replayGlobalId is uint id) Proven(id);
                bool hasBounds = FrameEvents.TryBounds(data, i, out var bounds);
                events.Add(new { index = i, globalId = hasBounds ? (uint?)bounds.First : replayGlobalId,
                    lastGlobalId = hasBounds ? (uint?)bounds.Last : ReplayId(tree, i, last: true),
                    replayGlobalId, name = FrameFlowText.Limit(evt.Name, 160),
                    eventType = tree.NativeKind(evt), parentIndex = Parent(data, evt), parameters = Parameters(evt), isSubdraw = evt.IsSubdraw });
            }
            var stages = start < end ? Stages(queue, start, end - 1) : [];
            return JsonSerializer.SerializeToNode(new { queue, total = data.EventCount, nextIndex = end < data.EventCount ? (int?)end : null, events, stages })!;
        }

        static int? Parent(EventData data, DxEvent evt) =>
            evt.ParentIndex >= 0 && evt.ParentIndex < data.EventCount && evt.ParentIndex != evt.Index ? evt.ParentIndex : null;

        static string? Parameters(DxEvent evt) =>
            string.IsNullOrWhiteSpace(evt.ShortParams) ? null : FrameFlowText.Limit(evt.ShortParams, 480);

        async Task<PipelineItem[]?> Bindings(uint id)
        {
            if (!document.IsAnalysisRunning)
                return null;
            if (callBindings.TryGetValue(id, out var cached)) return cached;
            var result = await GpuResourceManager.GetInstance(document).GetPipelineResourcesAsync(id).WaitAsync(token);
            Check();
            if (result?.Hr.Succeeded != true) return null;
            var bound = result.Items.Where(item => item.Resource != null && item.ReferencePoint.EngineRecord.Bound != 0 &&
                item.ReferencePoint.EngineRecord.Hr >= 0).ToArray();
            if (callBindings.Count < 20) callBindings[id] = bound;
            return bound;
        }

        object Bound(PipelineItem item) => new
        {
            resourceId = item.Resource!.EngineId.ToString(CultureInfo.InvariantCulture),
            nativeObject = item.ReferencePoint.EngineDesc.ApiRef.ToString(CultureInfo.InvariantCulture),
            name = FrameFlowText.Limit(TextureBrowser.Name(item), 160),
            binding = SampleBinding.From(item),
            nativeResourceType = item.ReferencePoint.EngineDesc.Type.ToString(),
            rootBinding = RootBinding(item),
        };

        async Task<JsonNode> FindEventBindings()
        {
            uint queue = QueueId();
            var tree = TreeFor(Queue(queue));
            var data = tree.Data;
            ulong resource = ulong.Parse(Text("resourceId")!, CultureInfo.InvariantCulture);
            string? stage = Text("stage");
            int start = Math.Min(Number("startIndex"), data.EventCount);
            int end = start + Math.Min(Number("count", 64), data.EventCount - start);
            var matches = new List<object>();
            int inspected = 0, unavailable = 0, withoutReplayId = 0, index = start;
            if (!document.IsAnalysisRunning) throw BindingUnavailable();
            for (; index < end && inspected < 24; index++)
            {
                token.ThrowIfCancellationRequested();
                var row = data.GetEvent(index);
                if (row == null || tree.NativeKind(row) is not ("Draw" or "Dispatch")) continue;
                if (ReplayId(tree, index) is not uint id)
                {
                    withoutReplayId++;
                    continue;
                }
                inspected++;
                if (await Bindings(id) is not { } bindings)
                {
                    unavailable++;
                    continue;
                }
                var found = bindings.Where(item => item.Resource?.EngineId == resource &&
                    (stage == null || StageName(item.ReferencePoint.EngineSlot.Stage.Type.ToString())
                        .Equals(StageName(stage), StringComparison.OrdinalIgnoreCase))).ToArray();
                if (found.Length == 0) continue;
                foreach (var item in found.Take(16)) Proven(id, item);
                matches.Add(new { globalId = id, index, name = FrameFlowText.Limit(row.Name, 160),
                    bindingCount = found.Length, bindings = found.Take(16).Select(Bound).ToArray() });
            }
            return JsonSerializer.SerializeToNode(new
            {
                queue, matches, inspected, unavailable, withoutReplayId, startIndex = start,
                nextIndex = index < data.EventCount ? (int?)index : null,
            })!;
        }

        JsonNode ListQueueSync()
        {
            uint queue = QueueId();
            var tree = TreeFor(Queue(queue));
            var data = tree.Data;
            ulong? filter = Text("fenceId") is { } fence ? ulong.Parse(fence, CultureInfo.InvariantCulture) : null;
            int start = Math.Min(Number("startIndex"), data.EventCount);
            int end = start + Math.Min(Number("count", 1024), data.EventCount - start);
            var rows = new List<object>();
            int index = start;
            for (; index < end && rows.Count < 64; index++)
            {
                token.ThrowIfCancellationRequested();
                if (data.GetEvent(index) is not { } row) continue;
                if (ReadFenceRow(queue, index, row) is not { } sync || sync.Kind.StartsWith("CreateFence", StringComparison.Ordinal))
                    continue;
                var (kind, id, value) = (sync.Kind, sync.Fence, sync.Value);
                if (filter != null && id != filter) continue;
                uint? globalId = ReplayId(tree, index);
                if (globalId is uint replayId) Proven(replayId);
                rows.Add(new { index, globalId, kind, fenceId = id?.ToString(CultureInfo.InvariantCulture),
                    value = value?.ToString(CultureInfo.InvariantCulture), parameters = Parameters(row) });
            }
            return JsonSerializer.SerializeToNode(new
            {
                queue, events = rows, nextIndex = index < data.EventCount ? (int?)index : null, order = "queue-local",
            })!;
        }

        async Task<PipelineItem> FindBinding(uint id, string? resourceId, string? slot, bool isTexture)
        {
            Locate(id);
            if (resourceId == null && target.Event == id && target.Texture is { } selected && isTexture)
            {
                resourceId = selected.Resource.ToString(CultureInfo.InvariantCulture);
                slot ??= selected.Slot;
            }
            if (!ulong.TryParse(resourceId, NumberStyles.None, CultureInfo.InvariantCulture, out var resource))
                throw new ArgumentException("请从 pix_get_event 选择已绑定资源。");
            var bindings = await Bindings(id) ?? throw BindingUnavailable();
            var type = isTexture ? PixGpuResourceType.PIX_GPU_RESOURCE_IMAGE : PixGpuResourceType.PIX_GPU_RESOURCE_BUFFER;
            var matches = bindings.Where(item => item.Resource!.EngineId == resource &&
                item.ReferencePoint.EngineDesc.Type == type &&
                (slot == null || TextureBrowser.SlotName(item.ReferencePoint.EngineSlot) == slot)).Take(2).ToArray();
            if (matches.Length != 1)
                throw new ArgumentException(matches.Length == 0 ? "该事件没有匹配的绑定。" : "资源有多个匹配绑定，请提供唯一槽位。");
            return matches[0];
        }

        PixTexturePoint TexturePoint(uint id, PipelineItem item)
        {
            bool selected = id == target.Event && target.Texture is { } texture && item.Resource!.EngineId == texture.Resource &&
                TextureBrowser.SlotName(item.ReferencePoint.EngineSlot) == texture.Slot;
            return new PixTexturePoint(Number("mip", selected ? target.Mip : 0), Number("slice", selected ? target.Slice : 0),
                Number("depth", selected ? target.Depth : 0), Number("sample", selected ? target.Sample : 0),
                Number("x"), Number("y"));
        }

        async Task<JsonNode> PixelHistory()
        {
            uint id = EventId();
            var item = await FindBinding(id, Text("resourceId"), Text("slot"), true);
            var loc = Locate(id);
            var point = TexturePoint(id, item);
            var (status, records) = await ReadPixelHistory(id, item, point, token);
            Check();
            if (ResumableDraft(turn, turn.Id) is { } draft && RememberPixelWrite(draft, DescribeFlowBinding(loc, id, item), point, records))
                await SaveFlowCheckpoint(draft, token);
            int offset = Number("offset");
            var history = records.Skip(offset).Take(32).Select(row =>
            {
                uint? verified = row.TimelineIndex <= int.MaxValue && Resolve(row.GpuId) is { } mapped &&
                    mapped.Context.Id == row.EngineContext && mapped.Index == row.TimelineIndex ? row.GpuId : null;
                if (verified is uint replay) Proven(replay);
                return new
                {
                    globalId = row.GpuId == uint.MaxValue ? (uint?)null : row.GpuId,
                    replayGlobalId = verified, queue = row.EngineContext, index = row.TimelineIndex,
                    type = row.ModType.ToString(), killReason = row.KillReason.ToString(), formatX = row.PixelFormatX,
                    beforeBits = $"{row.Before.hi:X16}{row.Before.lo:X16}", afterBits = $"{row.After.hi:X16}{row.After.lo:X16}",
                };
            }).ToArray();
            Proven(id, item);
            return JsonSerializer.SerializeToNode(new
            {
                globalId = id, queue = loc.Context.Id, resource = Bound(item), subresource = point,
                status = status.ToString(), total = records.Length, history,
                nextOffset = offset < records.Length - 32 ? (int?)offset + 32 : null,
            })!;
        }

        async Task<JsonNode> InspectFrameFlow()
        {
            var draft = Draft(turn, Text("flowId"));
            uint queue = QueueId();
            if (arguments["indices"] is JsonArray batch)
            {
                var actions = draft.Inventory.Actions.Where(a => a.Queue == queue).ToDictionary(a => a.Index);
                var results = new List<object>();
                foreach (var entry in batch)
                {
                    token.ThrowIfCancellationRequested();
                    int index = entry!.GetValue<int>();
                    if (!actions.TryGetValue(index, out var action))
                        throw new ArgumentException(FlowRowHint(queue, index, actions.Values));
                    var items = action.ReplayGlobalId is uint replay ? await Bindings(replay) : null;
                    var location = new Location(Queue(queue), index, action.ReplayGlobalId);
                    var facts = items == null ? draft.Bindings.GetValueOrDefault((queue, index)) :
                        RememberFlowBindings(draft, location, action.ReplayGlobalId!.Value, items);
                    if (facts?.Length > 0 || items != null)
                        await SaveFlowCheckpoint(draft, token);
                    results.Add(new { action,
                        inputs = facts?.Where(f => f.Binding.Role == "Input").Take(32).Select(Describe),
                        outputs = facts?.Where(f => f.Binding.Role == "Output").Select(Describe),
                        shaderIds = items?.Where(i => i.ReferencePoint.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_SHADER)
                            .Select(i => new { id = i.Resource!.EngineId, stage = i.ReferencePoint.EngineSlot.Stage.Type.ToString() }),
                        inputCount = facts?.Count(f => f.Binding.Role == "Input"),
                        source = items != null ? "native" : facts != null ? "retained" : "unavailable",
                    });
                }
                return JsonSerializer.SerializeToNode(new { flowId = draft.Inventory.Id, queue, observations = results }, FrameFlowText.Json)!;
            }
            int rowIndex = Number("index");
            var row = draft.Inventory.Actions.FirstOrDefault(a => a.Queue == queue && a.Index == rowIndex)
                ?? throw new ArgumentException("该队列和行不属于整帧动作快照。");
            uint? id = U32("globalId") ?? row.ReplayGlobalId;
            var result = await Event(queue, rowIndex, id, Number("offset"), draft);
            result["flowId"] = draft.Inventory.Id;
            result["marker"] = row.Marker;
            if (draft.Bindings.TryGetValue((queue, rowIndex), out var retained))
            {
                result["flowBindings"] = JsonSerializer.SerializeToNode(retained.Take(80).Select(Describe), FrameFlowText.Json);
                result["flowBindingCount"] = retained.Length;
                await SaveFlowCheckpoint(draft, token);
            }
            return result;

            static object Describe(PassFact fact) => new { resourceId = fact.Resource.ToString(CultureInfo.InvariantCulture),
                name = fact.ResourceName, fact.Binding, nativeObject = fact.NativeObject == 0 ? null :
                    fact.NativeObject.ToString(CultureInfo.InvariantCulture) };

        }

        Location RequireExactToolAnchor(uint id)
        {
            var location = Locate(id);
            if ((U32("queue") is uint q && q != location.Context.Id) ||
                (arguments.ContainsKey("index") && Number("index") != location.Index))
                throw new ArgumentException("Global ID 与指定的原生事件行不匹配。");
            return location;
        }

        async Task<JsonNode> TextureEvidence()
        {
            uint id = EventId();
            var location = RequireExactToolAnchor(id);
            var flowId = Text("flowId");
            var draft = flowId == null ? null : Draft(turn, flowId);
            var item = await FindBinding(id, Text("resourceId"), Text("slot"), true);
            var point = TexturePoint(id, item);
            var binding = new ChatBinding(item.Resource!.EngineId, TextureBrowser.SlotName(item.ReferencePoint.EngineSlot),
                TextureBrowser.Name(item), TextureBrowser.Format(item));
            string channel = Text("channel") ?? (draft != null && binding.Slot == "Depth" ? "depth" : "rgba");
            string range = Text("range") ?? (draft != null ? "auto" : "unit");
            var reuse = draft == null ? null : await ReuseFlowMedia(draft, location, id, item, point, channel, range, token);
            byte[] png;
            string mapping;
            long width, height;
            TextureViewRange? replayedView;
            uint? volumeDepth;
            if (reuse is { } retained)
            {
                png = retained.Png;
                mapping = retained.Texture.Mapping!;
                width = retained.Texture.Width ?? retained.Texture.Binding.Width;
                height = retained.Texture.Height ?? retained.Texture.Binding.Height;
                replayedView = retained.Texture.ReplayedView;
                volumeDepth = retained.Texture.VolumeDepth;
            }
            else
            {
                var texture = await ReadTexture(id, item, point, token);
                if (TextureBrowser.TextureReplay.RenderEvidence(texture, 1200, 1200, channel, range, out mapping, legacySrgb: draft == null)
                    is not System.Windows.Media.Imaging.BitmapSource image)
                    throw new InvalidOperationException("PIX 无法渲染该纹理格式的预览。");
                png = ChatAnnotation.Encode(image);
                width = texture.SelectedSliceDesc.width;
                height = texture.SelectedSliceDesc.height;
                replayedView = ReadFlowTextureView(texture, item);
                volumeDepth = FlowVolumeDepth(item, texture, point.Mip);
            }
            Check();
            var anchored = target with { Event = id, TreeEvent = id, Queue = location.Context.Id, Texture = binding,
                Mip = point.Mip, Slice = point.Slice, Depth = point.Depth, Sample = point.Sample,
                View = $"{channel} · {mapping}", Action = "", Pixel = "", Stage = "", SelectedBinding = binding };
            var evidenceId = draft == null ? null : await SaveFlowMedia(draft, location, id, item, point, channel, range, mapping,
                width, height, png, replayedView, token, volumeDepth);
            ChatFile? saved = null;
            if (Text("delivery") == "inline" || (draft == null && Text("delivery") != "managed"))
            {
                if (draft == null || turn.ToolFiles.Count < 8 && turn.ToolFiles.Sum(f => f.Bytes) + png.Length <= 12 * 1024 * 1024)
                    saved = saveTexture?.Invoke(anchored, png);
            }
            Proven(id, item);
            return JsonSerializer.SerializeToNode(new
            {
                globalId = id, queue = location.Context.Id, index = location.Index, resource = Bound(item), subresource = point,
                format = binding.Format, width, height, channel, range, reused = reuse.HasValue, view = anchored.View,
                representation = "PIX replay preview", evidenceId, attachmentId = saved?.Id, sha256 = ChatStore.Hash(png),
            })!;
        }

        async Task<JsonNode> Pixel()
        {
            uint id = EventId();
            var item = await FindBinding(id, Text("resourceId"), Text("slot"), true);
            var point = TexturePoint(id, item);
            var texture = await ReadTexture(id, item, point, token);
            Check();
            var desc = texture.SelectedSliceDesc;
            if (point.X >= desc.width || point.Y >= desc.height)
                throw new ArgumentException("像素坐标超出选中子资源。");
            if (texture.ReadRawTexelString(point.X, point.Y, out var value).Failed)
                throw new InvalidOperationException("PIX 无法读取该格式的像素值。");
            var bits = texture.ReadRawTexelValue(point.X, point.Y).RawBits;
            if (ResumableDraft(turn, turn.Id) is { } draft && draft.Inventory.Actions.Any(a => a.ReplayGlobalId == id) &&
                draft.Texels.Add(new(DescribeFlowBinding(Locate(id), id, item), point, value, $"{bits.hi:X16}{bits.lo:X16}")))
                await SaveFlowCheckpoint(draft, token);
            Proven(id, item);
            return JsonSerializer.SerializeToNode(new
            {
                globalId = id, queue = Locate(id).Context.Id, resource = Bound(item), subresource = point,
                width = desc.width, height = desc.height, value, rawBits = $"{bits.hi:X16}{bits.lo:X16}",
            })!;
        }

        async Task<JsonNode> BufferData()
        {
            uint id = EventId();
            var item = await FindBinding(id, Text("resourceId"), Text("slot"), false);
            ulong offset = Text("byteOffset") is { } text ? ulong.Parse(text, CultureInfo.InvariantCulture) : 0;
            int count = Number("byteCount", 256);
            var bytes = await ReadBuffer(id, item, token);
            Check();
            if (offset > (ulong)bytes.Length)
                throw new ArgumentException("偏移超出 PIX 返回的字节范围。");
            int length = Math.Min(count, bytes.Length - (int)offset);
            Proven(id, item);
            return JsonSerializer.SerializeToNode(new
            {
                globalId = id, queue = Locate(id).Context.Id, resource = Bound(item),
                byteOffset = offset.ToString(CultureInfo.InvariantCulture), byteCount = length,
                returnedBytes = bytes.Length, bytesBase64 = Convert.ToBase64String(bytes, (int)offset, length),
                nextByteOffset = offset + (ulong)length < (ulong)bytes.Length ? (offset + (ulong)length).ToString(CultureInfo.InvariantCulture) : null,
            })!;
        }

        async Task<JsonNode> ConstantBuffer()
        {
            uint id = EventId();
            var item = await FindBinding(id, Text("resourceId"), Text("slot"), false);
            if (item.ReferencePoint.EngineSlot.Binding != PixBufferBinding.PIX_BINDING_CONSTANT)
                throw new ArgumentException("该槽位不是 PIX 常量缓冲区绑定。");
            int offset = Number("byteOffset"), count = Number("wordCount", 16);
            string type = Text("scalarType") ?? "uint32";
            if (offset % 4 != 0)
                throw new ArgumentException("常量的字节偏移必须按 4 字节对齐。");
            var bytes = await ReadBuffer(id, item, token);
            Check();
            if (offset >= bytes.Length)
                throw new ArgumentException("偏移超出常量缓冲区的已捕获范围。");
            int end = offset + 4 * Math.Min(count, (bytes.Length - offset) / 4);
            var values = new List<object>();
            for (int i = offset; i < end; i += 4)
            {
                uint bits = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i, 4));
                object value = type switch
                {
                    "float32" => BitConverter.UInt32BitsToSingle(bits).ToString("R", CultureInfo.InvariantCulture),
                    "int32" => unchecked((int)bits),
                    _ => bits,
                };
                values.Add(new { byteOffset = i, rawBits = bits.ToString("X8", CultureInfo.InvariantCulture), value });
            }
            Proven(id, item);
            return JsonSerializer.SerializeToNode(new
            {
                globalId = id, queue = Locate(id).Context.Id, resource = Bound(item), scalarType = type, words = values,
                bindingOffsetBytes = item.ReferencePoint.EngineDesc.Buffer.OffsetBytes.ToString(CultureInfo.InvariantCulture),
                returnedBytes = bytes.Length, nextByteOffset = end <= bytes.Length - 4 ? (int?)end : null,
            })!;
        }

        async Task<JsonNode> PipelineState()
        {
            uint id = EventId();
            var loc = Locate(id);
            var bindings = await Bindings(id) ?? throw BindingUnavailable();
            int offset = Number("offset");
            var page = bindings.OrderBy(item => item.ReferencePoint.EngineSlot.Binding != PixBufferBinding.PIX_BINDING_SHADER)
                .ThenBy(OutputWorkbench.OutputRank).Skip(offset).Take(40).ToArray();
            var mod = document.ModManager.ActiveMod;
            var manager = document.ModManager.PsoManager;
            await WaitForPipelineStates(manager, token);
            Check();
            var matches = manager.HasPipelineStates && mod != null && manager.GetPsos(mod, out var pipelineStates)
                ? pipelineStates.Where(state => state.GpuIds?.Contains((GpuId)id) == true).Take(2).ToArray() : [];
            object? state = matches.Length == 1 && mod != null ? DescribePipelineState(matches[0], mod, id) : null;
            Proven(id);
            foreach (var item in page) Proven(id, item);
            return JsonSerializer.SerializeToNode(new
            {
                globalId = id, queue = loc.Context.Id, pso = state,
                psoStatus = state != null ? "available" : matches.Length > 1 ? "ambiguous" : "unavailable",
                bindings = page.Select(Bound).ToArray(), nextOffset = offset < bindings.Length - 40 ? (int?)offset + 40 : null,
            })!;
        }

        async Task<JsonNode> ProjectInfo()
        {
            if (project == null)
                return JsonSerializer.SerializeToNode(new { projectId = (string?)null, missing = "请在 PIX AI 对话设置中选择项目文件夹。" })!;
            var snapshot = await project.Snapshot(token);
            return JsonSerializer.SerializeToNode(new
            {
                projectId = project.Id, project.Name, project.Editor, project.Descriptor, snapshotId = snapshot?.Id,
                assets = snapshot?.Assets.Length, truncated = snapshot?.Truncated, inaccessible = snapshot?.Inaccessible,
            })!;
        }

        PixProject Project() => project is { } selected && selected.Id == Text("projectId") ? selected
            : throw new ArgumentException("工程 ID 与本轮在 PIX 中选定的工程不符。");

        async Task<JsonNode> CreateRestorationBundle()
        {
            string signature = await ResearchDigest(token);
            Check();
            var exports = arguments["exportIds"]!.AsArray().Select(node => node!.GetValue<string>());
            var missing = (arguments["missing"] as JsonArray)?.Select(node => node!.GetValue<string>()).ToArray() ?? [];
            var bundle = await PixRestorationBundle.Create(signature, target.ReplayModId, target.Modification, exports, missing, token);
            return JsonSerializer.SerializeToNode(new
            {
                bundleId = bundle.Id, artifactDirectory = PixRestorationBundle.Folder(bundle.Id),
                bundle.CaptureSha256, bundle.ReplayVersion, bundle.ReplayModId, bundle.Missing,
                exports = bundle.Exports,
            })!;
        }

        async Task<JsonNode> InspectUnrealProject()
        {
            var selected = Project();
            var editor = await Task.Run(() => PixUnrealEditor.Resolve(selected), token);
            Check();
            return Text("mode") == "probe" ? ReportUnrealJob(selected, PixUnrealJobs.Probe(selected, editor, unrealOrigin))
                : JsonSerializer.SerializeToNode(new
                {
                    projectId = selected.Id, descriptor = Path.GetFileName(editor.ProjectFile),
                    editor.Association, editor.Version, editor.Plugins, editor.BatchAvailable, editor.ConfiguredRhi,
                    observedRhi = (string?)null,
                })!;
        }

        async Task<JsonNode> SubmitUnrealRestoration()
        {
            var selected = Project();
            string capture = await ResearchDigest(token);
            var editor = await Task.Run(() => PixUnrealEditor.Resolve(selected), token);
            Check();
            var job = await PixUnrealJobs.Restore(selected, editor, Text("bundleId")!, capture, arguments["recipe"]!.AsObject(), token, unrealOrigin);
            return ReportUnrealJob(selected, job);
        }

        async Task<JsonNode> LiveUnreal()
        {
            var selected = Project();
            var editor = await Task.Run(() => PixUnrealEditor.Resolve(selected), token);
            Check();
            if (tool == PixTool.CopyUnrealLevelMaterials && Text("mode") == "apply")
                return ReportUnrealJob(selected, PixUnrealJobs.CopyLevelMaterials(selected, editor, arguments, unrealOrigin));
            return await PixUnrealLive.Read(editor, arguments, tool == PixTool.InspectUnrealLevelMaterials, token);
        }

        async Task<JsonNode> CompareUnrealRender()
        {
            var selected = Project();
            var editor = await Task.Run(() => PixUnrealEditor.Resolve(selected), token);
            string capture = await ResearchDigest(token);
            var reference = await PixExportStore.Verify(Text("referenceExportId")!, capture, token);
            Check();
            if (reference.Source.ReplayModId != target.ReplayModId || reference.Source.ReplayVersion != target.Modification)
                throw new ArgumentException("对比参考必须来自当前 PIX 回放版本。请重新导出对应纹理。");
            return ReportUnrealJob(selected, PixUnrealJobs.CompareRender(selected, editor, reference, arguments, unrealOrigin));
        }

        async Task<JsonNode> EditUnreal()
        {
            var selected = Project();
            if (tool == PixTool.RunUnrealPython && unrealGrant == null)
                throw new InvalidOperationException("本会话没有 UE Python 授权，请在 PIX 对话设置中开启。");
            var editor = await Task.Run(() => PixUnrealEditor.Resolve(selected), token);
            Check();
            if (tool == PixTool.RunUnrealPython)
                return ReportUnrealJob(selected, PixUnrealJobs.RunPython(selected, editor, arguments, unrealGrant!, unrealOrigin));
            if (tool == PixTool.QueryUnrealEditor)
            {
                var query = await PixUnrealLive.Read(editor, arguments, "query", token);
                if (Text("section") == "capabilities") query["pythonAuthorized"] = unrealGrant?.Allows(selected.Id) == true;
                return query;
            }

            bool apply = Text("mode") == "apply";
            if (apply && Text("previewToken") == null) throw new ArgumentException("应用 UE 编辑前请获取写入预览。");
            PixUnrealImport? source = null;
            if (Text("operation") == "import_asset")
            {
                var fields = arguments["parameters"]!.AsObject();
                string id = fields["sourceId"]?.GetValue<string>() ?? throw new ArgumentException("提供导出或登记编号。");
                switch (fields["source"]?.GetValue<string>())
                {
                    case "local":
                        source = unrealImport?.Invoke(id);
                        if (source?.ProjectId != selected.Id) throw new ArgumentException("本工程中找不到该本地资源登记。");
                        break;
                    case "pix":
                        var export = await PixExportStore.Verify(id, await ResearchDigest(token), token);
                        bool png = export.Kind == "texture" && Path.GetExtension(export.FileName) == ".png" &&
                            export.Source.Format.EndsWith(" · native PNG", StringComparison.Ordinal);
                        bool glb = export.Kind == "mesh" && Path.GetExtension(export.FileName) == ".glb";
                        if (export.Source.ReplayModId != target.ReplayModId || export.Source.ReplayVersion != target.Modification || !(png || glb))
                            throw new ArgumentException("请使用当前 PIX 回放的原生 PNG 或 GLB 导出。");
                        source = new PixUnrealImport(id, selected.Id, Path.Combine(PixExportStore.Folder(id), export.FileName),
                            export.FileName, export.Sha256, export.Bytes);
                        break;
                    default: throw new ArgumentException("导入来源应为 pix 或 local。");
                }
            }
            Check();
            return apply ? ReportUnrealJob(selected, PixUnrealJobs.ApplyEditorEdit(selected, editor, arguments, source, unrealOrigin))
                : await PixUnrealLive.Read(editor, arguments, "edit-preview", token, source);
        }

        async Task<JsonNode> UnrealJob(bool cancel)
        {
            var selected = Project();
            string jobId = Text("jobId")!;
            var job = cancel ? PixUnrealJobs.Cancel(selected, jobId) : PixUnrealJobs.Read(selected, jobId);
            var result = ReportUnrealJob(selected, job, submitted: false);
            if (Text("image") is { } image && job is { Kind: "compare-render", Status: "completed" })
            {
                byte[] preview = await PixUnrealJobs.ComparisonPreview(selected, job, image, token);
                reviewImage?.Invoke(preview);
            }
            return result;
        }

        async Task<JsonNode> RenderUnrealRestoration()
        {
            var selected = Project();
            var editor = await Task.Run(() => PixUnrealEditor.Resolve(selected), token);
            Check();
            return ReportUnrealJob(selected, PixUnrealJobs.Render(selected, editor, Text("jobId")!, unrealOrigin));
        }

        JsonNode ReportUnrealJob(PixProject selected, PixUnrealJob job, bool submitted = true)
        {
            onUnrealJob?.Invoke(job, submitted);
            return PixUnrealJobs.Result(selected, job);
        }

        async Task<JsonNode> IndexProject()
        {
            var selected = Project();
            var snapshot = await selected.Index(token);
            return JsonSerializer.SerializeToNode(new { projectId = selected.Id, snapshotId = snapshot.Id,
                assets = snapshot.Assets.Length, truncated = snapshot.Truncated, inaccessible = snapshot.Inaccessible })!;
        }

        async Task<JsonNode> QueryProject()
        {
            var selected = Project();
            var snapshot = await selected.Snapshot(token);
            if (snapshot == null || snapshot.Id != Text("snapshotId"))
                throw new ArgumentException("资产快照已变化，请使用 pix_get_project 查看当前快照。");
            string? query = Text("query"), extension = Text("extension");
            int offset = Number("offset"), count = Number("count", 32);
            var assets = snapshot.Assets.Where(asset => (query == null || asset.Path.Contains(query, StringComparison.OrdinalIgnoreCase))
                && (extension == null || asset.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase))).ToArray();
            return JsonSerializer.SerializeToNode(new
            {
                projectId = selected.Id, snapshotId = snapshot.Id, truncated = snapshot.Truncated, total = assets.Length,
                assets = assets.Skip(offset).Take(count).ToArray(), nextOffset = offset < assets.Length - count ? (int?)offset + count : null,
            })!;
        }

        async Task<(PipelineItem Shader, PipelineItem[] Stage, PipelineItem[] All)> ShaderBindings(uint id, string stage)
        {
            Locate(id);
            var bindings = await Bindings(id) ?? throw BindingUnavailable();
            var sameStage = bindings.Where(item => StageName(item.ReferencePoint.EngineSlot.Stage.Type.ToString())
                .Equals(StageName(stage.Trim()), StringComparison.OrdinalIgnoreCase)).ToArray();
            var shaders = sameStage.Where(item => item.ReferencePoint.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_SHADER).Take(2).ToArray();
            if (shaders.Length != 1)
                throw new ArgumentException(shaders.Length == 0 ? "该事件没有指定阶段的 Shader 绑定。" : "该阶段有多个 Shader 绑定，无法确定唯一 Shader。");
            return (shaders[0], sameStage, bindings);
        }

        async Task<JsonNode> ShaderMetadata()
        {
            uint id = EventId();
            RequireExactToolAnchor(id);
            var (shader, _, _) = await ShaderBindings(id, Text("stage")!);
            var mod = document.ModManager.ActiveMod ?? throw BindingUnavailable();
            var data = await ReadShaderData(id, shader, mod, token);
            Check();
            Proven(id, shader);
            return JsonSerializer.SerializeToNode(new
            {
                globalId = id, queue = Locate(id).Context.Id, shader = Bound(shader), ilType = data.ILType.ToString(),
                profile = string.IsNullOrWhiteSpace(data.CompileOptions.HlslTarget) && data.ShaderBlob is { Length: > 0 } captureBytes
                    ? PixDxbcCompiler.CapturedProfile(captureBytes) : data.CompileOptions.HlslTarget,
                entryPoint = data.CompileOptions.HlslEntry,
                compiler = data.CompileOptions.GetFrontEndCompilerName(),
                compilerFlags = FrameFlowText.Limit(data.CompileOptions.HlslFlags ?? "", 4000),
                defines = data.CompileOptions.Defines?.Take(128).Select(define => new { define.Name, define.Value }).ToArray(),
                dxil = data.ShaderBlob is { Length: > 0 } container && PixDxbcCompiler.CapturedProfile(container) is { } profile &&
                    profile.Contains("_6_", StringComparison.Ordinal),
                fullPdb = data.IsFullPdb,
                bytecodeSha256 = data.ShaderBlob is { Length: > 0 } blob ? ChatStore.Hash(blob) : null,
                rootSignatureSha256 = data.RootSignatureBlob is { Length: > 0 } root ? ChatStore.Hash(root) : null,
                resourceUses = data.ResourceShaderUses?.Take(96).Select(use => new
                {
                    slot = TextureBrowser.SlotName(use.Slot), count = use.GpuInstructionOffsets?.Count,
                }).ToArray(),
            })!;
        }

        async Task<JsonNode> CompileDxilCandidate()
        {
            uint id = EventId();
            var location = Locate(id);
            string stage = StageName(Text("stage")!.Trim());
            var (shader, _, _) = await ShaderBindings(id, stage);
            var mod = document.ModManager.ActiveMod ?? throw BindingUnavailable();
            var data = await ReadShaderData(id, shader, mod, token);
            Check();
            if (data.ShaderBlob is not { Length: > 0 } original)
                throw new InvalidOperationException("PIX 未提供回放字节码。");
            string? source = Text("source");
            if (source == null)
                source = (await Shader(id, stage, "source", 0, full: true))["code"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(source) || Encoding.UTF8.GetByteCount(source) > 256 * 1024)
                throw new ArgumentException("请提供 256 KiB 内的完整自包含 HLSL。");
            var compiled = await PixDxilCompiler.Compile(original, data.CompileOptions, source, token);
            Check();
            PixExportReceipt? candidate = null, draft = null;
            Proven(id, shader);
            if (compiled.Bytecode is { } bytes)
            {
                string capture = await ResearchDigest(token);
                Check();
                var origin = new PixExportSource(Path.GetFileName(document.FullPath), capture, mod.Id, target.Modification,
                    id, location.Context.Id, shader.Resource!.EngineId.ToString(CultureInfo.InvariantCulture),
                    TextureBrowser.SlotName(shader.ReferencePoint.EngineSlot), data.CompileOptions.HlslTarget, stage,
                    null, ChatStore.Hash(original), data.CompileOptions.HlslEntry);
                draft = await PixExportStore.Publish("dxil-source", ".hlsl", Encoding.UTF8.GetBytes(source), origin, token);
                candidate = await PixExportStore.Publish("dxil-candidate", ".dxil", bytes, origin with { ParentJobId = draft.JobId }, token);
                onExport?.Invoke(draft);
                onExport?.Invoke(candidate);
            }
            return JsonSerializer.SerializeToNode(new
            {
                globalId = id, queue = location.Context.Id, stage, compiled = candidate != null, compiler = compiled.CompilerVersion,
                diagnostics = compiled.Diagnostics, replayApplied = false, source = draft, candidate,
            })!;
        }

        async Task<JsonNode> PrepareShaderWorkspace()
        {
            uint id = EventId();
            var location = Locate(id);
            string stage = StageName(Text("stage")!.Trim());
            var (shader, _, _) = await ShaderBindings(id, stage);
            var mod = document.ModManager.ActiveMod ?? throw BindingUnavailable();
            var data = await ReadShaderData(id, shader, mod, token);
            Check();
            if (data.ShaderBlob is not { Length: > 0 } original)
                throw new InvalidOperationException("PIX 未提供此 Shader 的回放字节码。");
            string profile = PixDxbcCompiler.Profile(original);
            string entry = Text("entryPoint") ?? data.CompileOptions.HlslEntry;
            if (string.IsNullOrWhiteSpace(entry))
                throw new ArgumentException("PIX 未记录 HLSL 入口函数，请提供 entryPoint。");
            string? draft = Text("source");
            if (draft == null)
            {
                var source = await Shader(id, stage, "source", 0, full: true);
                draft = source["code"]?.GetValue<string>();
            }
            if (string.IsNullOrWhiteSpace(draft))
                throw new InvalidOperationException("PIX 未提供捕获源码，请提供自包含 HLSL 草稿。");
            if (Encoding.UTF8.GetByteCount(draft) > 256 * 1024)
                throw new ArgumentException("Shader 草稿超过 256 KiB。");
            string signature = await ResearchDigest(token);
            Check();
            var origin = new PixExportSource(Path.GetFileName(document.FullPath), signature, mod.Id, target.Modification,
                id, location.Context.Id, shader.Resource!.EngineId.ToString(CultureInfo.InvariantCulture),
                TextureBrowser.SlotName(shader.ReferencePoint.EngineSlot), profile, stage, null, ChatStore.Hash(original), entry);
            var receipt = await PixExportStore.Publish("shader-draft", ".hlsl", Encoding.UTF8.GetBytes(draft), origin, token);
            Check();
            Proven(id, shader);
            onExport?.Invoke(receipt);
            return JsonSerializer.SerializeToNode(receipt)!;
        }

        async Task<JsonNode> CompileShaderWorkspace()
        {
            string job = Text("jobId")!;
            string signature = await ResearchDigest(token);
            var draft = await PixExportStore.Verify(job, signature, token);
            Check();
            var origin = draft.Source;
            var mod = document.ModManager.ActiveMod ?? throw BindingUnavailable();
            if (draft.Kind != "shader-draft" || origin.Stage == null || origin.EntryPoint == null ||
                origin.ReplayVersion != target.Modification || origin.ReplayModId != mod.Id)
                throw new InvalidOperationException("Shader 草稿和当前捕获的回放版本不对应。");
            var (shader, _, _) = await ShaderBindings(origin.GlobalId, origin.Stage);
            if (shader.Resource!.EngineId.ToString(CultureInfo.InvariantCulture) != origin.ResourceId ||
                TextureBrowser.SlotName(shader.ReferencePoint.EngineSlot) != origin.Slot)
                throw new InvalidOperationException("Shader 草稿对应的绑定已变化。");
            var data = await ReadShaderData(origin.GlobalId, shader, mod, token);
            Check();
            if (data.ShaderBlob is not { Length: > 0 } original || ChatStore.Hash(original) != origin.OriginalShaderSha256)
                throw new InvalidOperationException("Shader 草稿对应的回放字节码已变化。");
            var bytes = await File.ReadAllBytesAsync(Path.Combine(PixExportStore.Folder(job), draft.FileName), token);
            if (ChatStore.Hash(bytes) != draft.Sha256)
                throw new InvalidDataException("Shader 草稿已被修改，请为新内容生成工作区。");
            var candidate = await Task.Run(() => PixDxbcCompiler.Compile(original, origin.EntryPoint, Encoding.UTF8.GetString(bytes)), token)
                .WaitAsync(token);
            Check();
            PixExportReceipt? receipt = null;
            if (candidate.Bytecode != null)
            {
                var candidateOrigin = origin with { ParentJobId = job, InterfaceMatches = candidate.InterfaceMatches };
                receipt = await PixExportStore.Publish("shader-candidate", ".cso", candidate.Bytecode, candidateOrigin, token);
                Check();
                onExport?.Invoke(receipt);
            }
            Proven(origin.GlobalId, shader);
            return JsonSerializer.SerializeToNode(new
            {
                draftJobId = job, compiled = candidate.Bytecode != null, candidate.Diagnostics,
                interfaceMatches = candidate.InterfaceMatches, validation = "DXBC resource layout and signature chunks",
                replayApplied = false, candidate = receipt,
            })!;
        }

        async Task<JsonNode> MeshInput()
        {
            uint id = EventId();
            var loc = Locate(id);
            if (!document.IsAnalysisRunning) throw BindingUnavailable();
            bool unrealLocal = Text("meshLayout") == "ue-local";
            var mesh = await ReadMeshInfo(id, unrealLocal ? "ATTRIBUTE" : "POSITION", token);
            Check();
            Proven(id);
            return JsonSerializer.SerializeToNode(new
            {
                globalId = id, queue = loc.Context.Id, layout = unrealLocal ? "ue-local" : "standard",
                mesh.VertexCount, mesh.IndexCount, mesh.IndexStride,
                indexBuffer = mesh.IndexBuffer == 0 ? null : mesh.IndexBuffer.ToString(CultureInfo.InvariantCulture),
                vertices = mesh.VertexBuffers.Select((resource, slot) => new
                {
                    slot, resourceId = resource.ToString(CultureInfo.InvariantCulture), stride = mesh.VertexBufferStrides[slot],
                }).Where(stream => stream.resourceId != "0").ToArray(),
                semantic = Encoding.ASCII.GetString(mesh.PositionSemanticName).TrimEnd('\0'), mesh.PositionSemanticIndex,
                mesh.PositionSlot, mesh.PositionOffset, positionFormat = ((DXGI_FORMAT)mesh.PositionFormat).ToString(), mesh.Primitive,
            })!;
        }

        JsonNode EventTiming()
        {
            uint id = EventId();
            var loc = Locate(id);
            var evt = GetData(loc.Context)?.GetEvent(loc.Index) ?? throw new InvalidOperationException("PIX 事件行已不可用。");
            int bank = document.ModManager.ActiveMod?.Id ?? 0;
            string? top = Display(EventData.PIX_COLUMNID_TOP_TO_EOP_DURATION, evt.GetTopDurationString);
            string? eop = Display(EventData.PIX_COLUMNID_EOP_TO_EOP_DURATION, evt.GetEopDurationString);
            Proven(id);
            return JsonSerializer.SerializeToNode(new
            {
                globalId = id, queue = loc.Context.Id, index = loc.Index, topToEop = top, eopToEop = eop,
                status = top == null && eop == null ? "PIX 尚未为此事件和回放版本提供已采集的计时。" : "available",
            })!;

            string? Display(uint column, Func<int, string> format) =>
                evt.TryGetColumnValue(column, bank, out var value) && value is ulong valid && valid <= long.MaxValue
                    ? format(bank) : null;
        }

        JsonNode DebugMessages()
        {
            int offset = Number("offset"), count = Number("count", 32);
            var warnings = document.DetectedTitleWarnings;
            var page = warnings.Skip(offset).Take(count).Select(warning => new
            {
                id = warning.Id.ToString(), priority = warning.Priority.ToString(), category = warning.Category.ToString(),
                description = FrameFlowText.Limit(warning.Description, 600), sdkLayer = warning.IsSdkLayerWarning,
            }).ToArray();
            return JsonSerializer.SerializeToNode(new
            {
                messages = page, total = warnings.Count, nextOffset = offset < warnings.Count - count ? (int?)offset + count : null,
                sdkLayerWarningsRequested = document.SdkLayerWarningsRequested, gpuValidationWarningsRequested = document.GpuValidationWarningsRequested,
            })!;
        }

        JsonNode GpuCounters()
        {
            var provider = document.CounterProvider;
            var counters = provider?.AllCounters.OfType<GpuCounterDescriptor>().OrderBy(counter => counter.Id).ToArray() ?? [];
            int offset = Number("offset"), count = Number("count", 32);
            return JsonSerializer.SerializeToNode(new
            {
                provider = provider?.ProviderClass,
                counters = counters.Skip(offset).Take(count).Select(counter => new
                {
                    id = counter.Id, name = counter.Name, description = FrameFlowText.Limit(counter.Description, 400),
                }).ToArray(),
                total = counters.Length, nextOffset = offset < counters.Length - count ? (int?)offset + count : null,
            })!;
        }

        JsonNode EventCounter()
        {
            uint id = EventId(), counterId = U32("counterId")!.Value;
            var loc = Locate(id);
            var counter = document.CounterProvider?.AllCounters.OfType<GpuCounterDescriptor>().FirstOrDefault(c => c.Id == counterId)
                ?? throw new ArgumentException("当前 PIX GPU 计数器列表中没有此 ID。");
            var row = GetData(loc.Context)?.GetEvent(loc.Index) ?? throw new InvalidOperationException("PIX 事件行已不可用。");
            int bank = document.ModManager.ActiveMod?.Id ?? 0;
            string? value = !document.IsCounterStale(counterId) && row.TryGetColumnValue(counterId, bank, out var raw)
                && raw is IFormattable scalar ? scalar.ToString(null, CultureInfo.InvariantCulture) : null;
            Proven(id);
            return JsonSerializer.SerializeToNode(new
            {
                globalId = id, queue = loc.Context.Id, counterId, counter.Name, counter.Description, value,
                status = value == null ? "PIX 尚未为当前版本采集此事件的计数器值。" : "available",
            })!;
        }

        JsonNode ShaderDebugSession()
        {
            if (document.ShaderDebugController is not ShaderDebugController { IsSessionActive: true } debugger ||
                debugger.DebuggingParameters is not { } parameters)
                return JsonSerializer.SerializeToNode(new { active = false, status = "请在 PIX 打开对应事件的 Shader 调试会话。" })!;
            uint id = parameters.GpuId;
            var loc = Locate(id);
            Proven(id);
            return JsonSerializer.SerializeToNode(new
            {
                active = true, globalId = id, queue = loc.Context.Id, stage = StageName(parameters.PipelineStage.Type.ToString()),
                invocation = debugger.InvocationIndex.ToString(), sourceLevel = debugger.SourceLevel.ToString(),
                instructionOffset = debugger.CurrentInstructionOffset.ToString(CultureInfo.InvariantCulture),
                executionState = debugger.ExecutionState.ToString(), debugger.IsCurrentInstructionLive,
                debugger.CanStepForward, debugger.CanStepBackward,
            })!;
        }

        async Task<JsonNode> StepShaderDebugSession()
        {
            if (document.ShaderDebugController is not ShaderDebugController { IsSessionActive: true } debugger ||
                debugger.DebuggingParameters is not { } parameters)
                throw new InvalidOperationException("请先在 PIX 中启动 Shader 调试。");
            if (parameters.GpuId != EventId() || debugger.InvocationIndex.ToString() != Text("invocation") ||
                debugger.CurrentInstructionOffset != ulong.Parse(Text("instructionOffset")!, CultureInfo.InvariantCulture))
                throw new InvalidOperationException("PIX 调试位置已变化，请重读当前调试会话。");
            var direction = Text("direction") switch
            {
                "in" => StepType.StepIn,
                "over" => StepType.StepOver,
                "out" => StepType.StepOut,
                _ => StepType.StepBackOver,
            };
            if (direction == StepType.StepBackOver ? !debugger.CanStepBackward : !debugger.CanStepForward)
                throw new InvalidOperationException("PIX 在当前指令处无法向此方向步进。");
            var result = await debugger.Step(direction).WaitAsync(token);
            Check();
            if (result.Failed || !debugger.IsSessionActive || !ReferenceEquals(debugger.DebuggingParameters, parameters))
                throw new InvalidOperationException("PIX Shader 调试步进失败或调试会话已变化。");
            return ShaderDebugSession();
        }

        async Task<JsonNode> ResourceExport()
        {
            uint id = EventId();
            var loc = Locate(id);
            string kind = Text("kind")!;
            string extension, resourceId, slot, format;
            TextureViewRange? sourceView = null;
            ulong? nativeObject = null;
            string? stage = null;
            PixTexturePoint? subresource = null;
            string[]? attributes = null, missingAttributes = null;
            byte[] bytes;
            if (kind == "mesh")
            {
                if (!document.IsAnalysisRunning) throw BindingUnavailable();
                bool unrealLocal = Text("meshLayout") == "ue-local";
                string positionSemantic = unrealLocal ? "ATTRIBUTE" : "POSITION";
                var info = await ReadMeshInfo(id, positionSemantic, token);
                if (info.VertexCount is 0 or > 500_000)
                    throw new ArgumentException("当前网格导出支持 1 至 500,000 个顶点。");
                var mesh = await ReadMesh(id, positionSemantic, 0, token);
                var mod = document.ModManager.ActiveMod ?? throw BindingUnavailable();
                var streams = await ReadMeshAttributes(id, mod, unrealLocal, token);
                Check();
                (bytes, attributes, missingAttributes) = await Task.Run(() => PixMeshExport.CreateGlb(mesh, streams, token), token);
                var input = mesh.VSInputMeshInfo;
                resourceId = input.VertexBuffers[input.PositionSlot].ToString(CultureInfo.InvariantCulture);
                slot = $"VB {input.PositionSlot}";
                format = "GLB 2.0 " + string.Join(' ', attributes);
                if (unrealLocal) format += " · UE Local Vertex Factory";
                extension = ".glb";
                stage = "IA";
                Proven(id);
            }
            else if (kind == "shader" && Text("representation") == "binary")
            {
                stage = StageName(Text("stage") ?? throw new ArgumentException("请提供 Shader 阶段。"));
                var (shader, _, _) = await ShaderBindings(id, stage);
                var mod = document.ModManager.ActiveMod ?? throw BindingUnavailable();
                var data = await ReadShaderData(id, shader, mod, token);
                Check();
                bytes = data.ShaderBlob is { Length: > 0 } binary ? binary :
                    throw new InvalidOperationException("PIX 尚未提供该 Shader 的字节码。");
                resourceId = shader.Resource!.EngineId.ToString(CultureInfo.InvariantCulture);
                slot = TextureBrowser.SlotName(shader.ReferencePoint.EngineSlot);
                format = data.ILType.ToString();
                extension = ".cso";
                Proven(id, shader);
            }
            else if (kind == "shader")
            {
                var shader = await Shader(id, Text("stage"), Text("representation") ?? "auto", 0, full: true);
                string code = shader["code"]?.GetValue<string>() ??
                    throw new InvalidOperationException(shader["missing"]!.GetValue<string>());
                var binding = shader["shader"]!;
                resourceId = binding["resourceId"]!.GetValue<string>();
                slot = binding["binding"]!["Slot"]!.GetValue<string>();
                format = shader["codeKind"]!.GetValue<string>();
                stage = shader["stage"]!.GetValue<string>();
                extension = format == "source" ? ".hlsl" : ".il.txt";
                bytes = Encoding.UTF8.GetBytes(code);
            }
            else
            {
                bool image = kind == "texture";
                var item = await FindBinding(id, Text("resourceId"), Text("slot"), image);
                resourceId = item.Resource!.EngineId.ToString(CultureInfo.InvariantCulture);
                slot = TextureBrowser.SlotName(item.ReferencePoint.EngineSlot);
                format = TextureBrowser.Format(item);
                if (image)
                {
                    subresource = TexturePoint(id, item);
                    var texture = await ReadTexture(id, item, subresource, token);
                    Check();
                    if (item.ReferencePoint.EngineDesc.ApiRef is > 0) nativeObject = item.ReferencePoint.EngineDesc.ApiRef;
                    sourceView = ReadFlowTextureView(texture, item);
                    if (Text("textureFormat") == "dds")
                    {
                        bytes = await SaveNativeTexture(texture, png: false, token);
                        subresource = null; // The native DDS export contains the readable view.
                        extension = ".dds";
                    }
                    else
                    {
                        bool native = Text("textureFormat") == "png-native";
                        bytes = native ? await SaveNativeTexture(texture, png: true, token) : RenderTexturePng(texture);
                        format += native ? " · native PNG" : " · preview PNG";
                        extension = ".png";
                    }
                }
                else
                {
                    bytes = await ReadBuffer(id, item, token);
                    extension = ".bin";
                }
                Proven(id, item);
            }
            Check();
            string signature = await ResearchDigest(token);
            Check();
            var origin = new PixExportSource(Path.GetFileName(document.FullPath), signature, target.ReplayModId, target.Modification,
                id, loc.Context.Id, resourceId, slot, format, stage, subresource,
                Index: kind == "texture" ? loc.Index : null, NativeObject: nativeObject, View: sourceView);
            var receipt = await PixExportStore.Publish(kind, extension, bytes, origin, token);
            Check();
            onExport?.Invoke(receipt);
            var result = JsonSerializer.SerializeToNode(receipt)!.AsObject();
            if (attributes != null)
            {
                result["attributes"] = JsonSerializer.SerializeToNode(attributes);
                result["missingAttributes"] = JsonSerializer.SerializeToNode(missingAttributes);
            }
            return result;
        }

        async Task<JsonNode> ExportStatus()
        {
            var receipt = await PixExportStore.Verify(Text("jobId")!, await ResearchDigest(token), token);
            Check();
            onExport?.Invoke(receipt);
            return JsonSerializer.SerializeToNode(receipt)!;
        }

        async Task<JsonNode> ProjectDelivery(bool publish)
        {
            var selected = Project();
            var receipt = await PixExportStore.Verify(Text("jobId")!, await ResearchDigest(token), token);
            Check();
            var delivery = publish ? await PixProjectDelivery.Deliver(selected, receipt, token)
                : await PixProjectDelivery.Verify(selected, receipt, token);
            Check();
            onDelivery?.Invoke(delivery);
            return JsonSerializer.SerializeToNode(delivery)!;
        }

        async Task<JsonNode> Event(uint? queue, int index, uint? requestedId, int offset, FrameFlowDraft? draft = null)
        {
            if (queue.HasValue != (index >= 0))
                throw new ArgumentException("请同时提供 GPU 队列 ID 和事件索引。");

            if (queue == null)
                requestedId ??= EventId();
            var location = queue is uint queueId ? new Location(Queue(queueId), index, null)
                : Locate(requestedId!.Value);
            var tree = TreeFor(location.Context);
            var data = tree.Data;
            if (location.Index >= data.EventCount || data.GetEvent(location.Index) is not { } evt)
                throw new ArgumentException("该 GPU 队列没有此事件索引。");
            bool hasBounds = FrameEvents.TryBounds(data, location.Index, out var bounds);
            uint? replayGlobalId = ReplayId(tree, location.Index);
            if (requestedId is uint id)
            {
                bool exact = CanReplay(id, location.Context, location.Index);
                if (!exact && (!hasBounds || id < bounds.First || id > bounds.Last))
                    throw new ArgumentException("Global ID 不在该原生事件行的范围内。");
                replayGlobalId = exact ? id : null;
            }
            var stage = flowDocument?.Stages.FirstOrDefault(s => s.Queue == location.Context.Id && location.Index >= s.First && location.Index <= s.Last);
            var bindings = replayGlobalId is uint replay ? await Bindings(replay) : null;
            if (draft != null && replayGlobalId is uint inspectedId && bindings != null)
                RememberFlowBindings(draft, location, inspectedId, bindings);
            var page = bindings?.OrderBy(item => item.ReferencePoint.EngineSlot.Binding != PixBufferBinding.PIX_BINDING_SHADER)
                .ThenBy(OutputWorkbench.OutputRank).Skip(offset).Take(40).ToArray();
            if (replayGlobalId is uint proved)
            {
                Proven(proved);
                foreach (var item in page ?? []) Proven(proved, item);
            }
            return JsonSerializer.SerializeToNode(new
            {
                globalId = requestedId ?? replayGlobalId ?? (hasBounds ? bounds.First : null),
                lastGlobalId = hasBounds ? (uint?)bounds.Last : replayGlobalId, replayGlobalId,
                queue = location.Context.Id, index = location.Index, parentIndex = Parent(data, evt),
                action = FrameFlowText.Limit(evt.Name, 200), eventType = tree.NativeKind(evt),
                parameters = Parameters(evt), isSubdraw = evt.IsSubdraw,
                stage = stage == null ? "" : $"{stage.Title} · {stage.Summary}",
                stageInferred = stage != null, bindings = page?.Select(Bound).ToArray(),
                nextOffset = bindings != null && offset < bindings.Length - 40 ? (int?)offset + 40 : null,
                missing = replayGlobalId == null ? "此原生事件行没有与之精确对应的 PIX 回放位置。"
                    : bindings == null ? "PIX 回放尚未提供此事件的资源绑定。" : null,
            })!;
        }

        async Task<JsonNode> History(uint id, string? resourceId, uint? queue, string? access, int offset)
        {
            Locate(id);
            if (queue is uint q) Queue(q);
            if (access is not (null or "Clear" or "Barrier" or "Read" or "Write" or "ReadWrite"))
                throw new ArgumentException("未知的资源访问类型。");
            ulong resource;
            if (resourceId == null && id == target.Event && target.Texture is { } texture)
                resource = texture.Resource;
            else if (!ulong.TryParse(resourceId, NumberStyles.None, CultureInfo.InvariantCulture, out resource))
                throw new ArgumentException("请提供 pix_get_event 返回的资源 ID。");
            var bindings = await Bindings(id) ?? throw BindingUnavailable();
            var binding = bindings.FirstOrDefault(item => item.Resource?.EngineId == resource)
                ?? throw new ArgumentException("该资源在指定事件未绑定，请核对事件与资源 ID。");
            Proven(id, binding);
            var records = await ReadHistoryRecords(resource, token, frameFlow: Text("flowId") != null);
            Check();
            string direction = Text("direction") ?? "all";
            bool nearest = Text("order") == "nearest";
            var anchor = Locate(id);
            if (arguments.ContainsKey("anchorIndex") && (Number("anchorIndex") != anchor.Index ||
                (U32("anchorQueue") ?? anchor.Context.Id) != anchor.Context.Id))
                throw new ArgumentException("资源历史锚点与指定 Global ID 不匹配。");
            if (direction != "all" && queue.HasValue && queue != anchor.Context.Id)
                throw new ArgumentException("前后追溯只比较锚点所在队列；跨队列请分别读取历史和 fence。");
            if (Text("flowId") is { } flowId && records != null && FlowUsage(records) is { } verified)
            {
                var draft = Draft(turn, flowId);
                if (draft.History.TryAdd(resource, verified))
                    await SaveFlowCheckpoint(draft, token);
            }
            var history = records?.Where(record => queue == null || record.EngineContext == queue)
                .Select(HistoryRow).OfType<ChatHistoryRow>().Where(row => access == null || row.Access == access)
                .Where(row => direction == "all" || row.Queue == anchor.Context.Id &&
                    (direction == "before" ? row.Index < anchor.Index : row.Index > anchor.Index))
                .OrderBy(row => row.Queue).ThenBy(row => nearest && direction == "before" ? -row.Index : row.Index).ToArray();
            var page = history?.Skip(offset).Take(48).Select(row =>
            {
                var context = Queue(row.Queue);
                uint? replayGlobalId = row.GlobalId is uint native && CanReplay(native, context, row.Index)
                    ? native : ReplayId(TreeFor(context), row.Index);
                if (replayGlobalId is uint verified) Proven(verified);
                return new { globalId = row.GlobalId, replayGlobalId, queue = row.Queue, index = row.Index,
                    access = row.Access, slot = row.Slot, name = row.Name, barrierSubresources = row.BarrierSubresources };
            }).ToArray();
            return JsonSerializer.SerializeToNode(new { globalId = id, resource = Bound(binding), accesses = page,
                queue, access, total = history?.Length, accessScope = "resource",
                nextOffset = history != null && offset < history.Length - 48 ? (int?)offset + 48 : null,
                missing = history == null ? "PIX 资源历史不可用。" : null })!;
        }

        ChatHistoryRow? HistoryRow(PixGpuResourceReadWriteRecord record)
        {
            token.ThrowIfCancellationRequested();
            var context = document.GetEngineContextById(record.EngineContext);
            var data = context != null && context.IsGpuContext() ? GetData(context) : null;
            if (data == null)
                return null;

            var index = record.EventIndex < data.EventCount ? (int)record.EventIndex : -1;
            uint? globalId = record.GpuId == uint.MaxValue ? null : record.GpuId;
            var barrier = Helpers.IsBarrierBinding(record.Slot.Binding);
            if (globalId is uint id && TryLocation(data, id, out var mapped) &&
                (index < 0 || (!barrier && (!FrameEvents.TryBounds(data, index, out var range) || id < range.First || id > range.Last))))
                index = mapped.Index;
            if (index < 0 || data.GetEvent(index) is not { } evt)
                return null;
            if (globalId == null && FrameEvents.TryBounds(data, index, out var bounds))
                globalId = bounds.First;

            string api = FrameEvents.Api(evt.Name);
            string? kind = api.StartsWith("Clear", StringComparison.Ordinal) ? "Clear"
                : barrier || api is "Barrier" or "ResourceBarrier" ? "Barrier"
                : record.Read != 0 && record.Written != 0 ? "ReadWrite"
                : record.Written != 0 ? "Write" : record.Read != 0 ? "Read" : null;
            return kind == null ? null : new(record.EngineContext, index, globalId, kind,
                TextureBrowser.SlotName(record.Slot), FrameFlowText.Limit(evt.Name, 160), ReadBarrierSubresources(record));
        }

        async Task<JsonNode> Shader(uint id, string? stage, string representation, int offset, bool full = false)
        {
            var location = RequireExactToolAnchor(id);
            var draft = Text("flowId") is { } flowId ? Draft(turn, flowId) : null;
            if (string.IsNullOrWhiteSpace(stage)) throw new ArgumentException("请提供像素、顶点、计算等 Shader 阶段缩写，例如 PS。");
            if (representation is not ("auto" or "source" or "il"))
                throw new ArgumentException("representation 必须是 auto、source 或 il。");
            string match = StageName(stage.Trim()).ToUpperInvariant();
            var (shader, sameStage, bindings) = await ShaderBindings(id, stage);
            Proven(id, shader);
            var mod = document.ModManager.ActiveMod;
            var record = document.ShaderManager.GetShaderRecord((GpuId)id, shader.ReferencePoint.EngineSlot.Stage);
            var retained = draft?.ShaderText.GetValueOrDefault((location.Context.Id, location.Index, match, representation));
            if (retained?.Resource != shader.Resource.EngineId) retained = null;
            string? code = retained?.Code, codeKind = retained?.Kind, sourceName = retained?.SourceName;
            var key = (target.ReplayModId, id, shader.Resource!.EngineId, match);
            bool cached = false;
            if (code == null && representation == "il" && target.Modification == 0 && researchIL.TryGetValue(key, out var prior))
            {
                code = prior;
                codeKind = "IL";
                cached = true;
            }
            if (code == null && record != null && mod != null)
            {
                if (representation != "il")
                {
                    foreach (var source in record.ShaderTextRecords.OfType<ShaderSourceFileRecord>())
                    {
                        if (!source.TryGetShaderBufferSet<ShaderBufferSet>(mod, out var buffer) ||
                            buffer?.OriginalBuffer?.Buffer is not { } text)
                            continue;
                        string listing = text.TextData.ToString();
                        if (string.IsNullOrWhiteSpace(listing))
                            continue;
                        code = listing;
                        codeKind = "source";
                        sourceName = Path.GetFileName(source.Path);
                        break;
                    }
                }
                if (codeKind == null && representation != "source")
                {
                    var request = new ShaderILDisassemblyRequest(document, record, (GpuId)id, mod);
                    document.RequestProcessor.Enqueue(request);
                    try { await request.Task.WaitAsync(token); }
                    finally { if (!request.Task.IsCompleted) request.Cancel(); }
                    Check();
                    if (request.Result.Succeeded && !string.IsNullOrWhiteSpace(request.ILDisassembly))
                    {
                        code = request.ILDisassembly;
                        codeKind = "IL";
                        if (target.Modification == 0 && code.Length <= 8 * 1024 * 1024)
                        {
                            while (researchIL.Count >= 12 || researchIL.Values.Sum(s => s.Length) + code.Length > 8 * 1024 * 1024)
                                researchIL.Remove(researchIL.Keys.First());
                            researchIL[key] = code;
                        }
                    }
                }
            }
            int pageSize = full ? int.MaxValue : 8000;
            int start = Math.Min(offset, code?.Length ?? 0);
            int length = Math.Min(pageSize, (code?.Length ?? 0) - start);
            if (code != null && length > 0 && start + length < code.Length && char.IsHighSurrogate(code[start + length - 1]))
                length--;
            string? excerpt = code?.Substring(start, length);
            if (draft != null && code != null && codeKind != null && length > 0 &&
                draft.Inventory.Actions.Any(a => a.Queue == location.Context.Id && a.Index == location.Index))
            {
                bool observed = draft.Shaders.Add((location.Context.Id, location.Index));
                bool saved = retained == null && RetainFlowShader(draft, new(location.Context.Id, location.Index,
                    match, representation, shader.Resource.EngineId, code, codeKind, sourceName));
                if (observed || saved) await SaveFlowCheckpoint(draft, token);
            }
            var stageBindings = sameStage.Where(item => !ReferenceEquals(item, shader)).Take(32).ToArray();
            var outputs = bindings.Where(item => OutputWorkbench.OutputRank(item) < int.MaxValue).Take(12).ToArray();
            foreach (var item in stageBindings.Concat(outputs)) Proven(id, item);
            return JsonSerializer.SerializeToNode(new { globalId = id, queue = location.Context.Id, stage = match, shader = Bound(shader),
                bindings = stageBindings.Select(Bound).ToArray(), outputs = outputs.Select(Bound).ToArray(),
                representation, codeKind, sourceName, reused = retained != null || cached, code = excerpt,
                nextOffset = code != null && start + length < code.Length ? (int?)start + length : null,
                missing = codeKind == null ? representation switch
                {
                    "source" => "PIX 尚未提供该 Shader 的捕获源码。",
                    "il" => "PIX 尚未提供该 Shader 的 IL 反汇编。",
                    _ => "PIX 尚未提供该 Shader 的源码或 IL。",
                } : null })!;
        }

        static string StageName(string stage) => stage.StartsWith("PIX_PIPELINE_STAGE_", StringComparison.OrdinalIgnoreCase)
            ? stage["PIX_PIPELINE_STAGE_".Length..]
            : stage.StartsWith("PIX_STAGE_", StringComparison.OrdinalIgnoreCase) ? stage["PIX_STAGE_".Length..] : stage;

        InvalidOperationException BindingUnavailable() => new(document.IsAnalysisRunning
            ? "PIX 未能读取该事件的资源绑定。" : "请先在 PIX 开始 GPU 回放。");
    }

    private static object? ReadBarrierSubresources(PixGpuResourceReadWriteRecord record)
    {
        if (record.ApiRef == 0)
            return null;
        if (record.Slot.Binding == PixBufferBinding.PIX_BINDING_TRANSITION_BARRIER)
        {
            var transition = record.Barrier.TransitionBarrier;
            return transition.ApiRef == record.ApiRef ? Subresource(transition.subresource) : null;
        }
        if (record.Slot.Binding != PixBufferBinding.PIX_BINDING_TEXTURE_BARRIER ||
            record.Barrier.TextureBarrier.ApiRef != record.ApiRef)
            return null;

        var range = record.Barrier.TextureBarrier.Subresources;
        return range.NumMipLevels == 0 ? Subresource(range.IndexOrFirstMipLevel) : new
        {
            kind = "range", firstMip = range.IndexOrFirstMipLevel, mipCount = range.NumMipLevels,
            firstSlice = range.FirstArraySlice, sliceCount = range.NumArraySlices, firstPlane = range.FirstPlane, planeCount = range.NumPlanes,
        };

        static object Subresource(uint index) => new { kind = index == uint.MaxValue ? "all" : "index", index = index != uint.MaxValue ? (uint?)index : null };
    }

    private sealed record ChatHistoryRow(uint Queue, int Index, uint? GlobalId, string Access, string Slot, string Name, object? BarrierSubresources);
}
