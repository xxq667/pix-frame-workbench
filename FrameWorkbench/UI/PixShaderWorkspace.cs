using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    internal sealed record ShaderWorkspaceSlot(string Slot, string ResourceId, string Name, string Format, int Index);
    internal sealed record ShaderWorkspaceFile(string Name, string Text);
    internal sealed class ShaderWorkspaceState(PixShaderWorkspaceManifest manifest, string captureName, PipelineItem shader,
        ShaderDataRequest data, string il, ShaderWorkspaceFile[] files, bool sourceEditable, ShaderWorkspaceSlot[] bindings,
        ShaderWorkspaceSlot[] targets, Location[] uses, byte[]? vertexShader)
    {
        internal PixShaderWorkspaceManifest Manifest { get; set; } = manifest;
        internal string CaptureName { get; } = captureName;
        internal PipelineItem Shader { get; } = shader;
        internal ShaderDataRequest Data { get; } = data;
        internal string Il { get; } = il;
        internal ShaderWorkspaceFile[] Files { get; } = files;
        internal bool SourceEditable { get; } = sourceEditable;
        internal ShaderWorkspaceSlot[] Bindings { get; } = bindings;
        internal ShaderWorkspaceSlot[] Targets { get; } = targets;
        internal Location[] Uses { get; } = uses;
        internal byte[]? VertexShader { get; } = vertexShader;
        internal PixShaderSnapshot? Preview { get; set; }
        internal PixShaderWatch? Watch { get; set; }
        internal string? CandidateRevision { get; set; }
        internal PixExportReceipt? Candidate { get; set; }
        internal string Diagnostics { get; set; } = "";
        internal Mod? AutoMod { get; set; }
        internal bool Busy { get; set; }
        internal string Id => Manifest.Id;
        internal PixShaderWorkspaceAnchor Anchor => Manifest.Anchor;
    }

    private sealed class ShaderWorkspaceJob(string id, string workspaceId, string operation, string? turnId, Mod? mod)
    {
        internal string? TurnId { get; } = turnId;
        internal Mod? Mod { get; } = mod;
        internal int? StartVersion { get; } = mod?.ApplicationNumber;
        internal int? FinishedVersion { get; set; }
        internal string Status { get; set; } = "running";
        internal JsonNode? Result { get; set; }
        internal string? Error { get; set; }
        internal JsonNode Read() => JsonSerializer.SerializeToNode(new { jobId = id, workspaceId, operation, status = Status, result = Result, error = Error })!;
    }

    private readonly Dictionary<string, ShaderWorkspaceState> shaderWorkspaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ShaderWorkspaceJob> shaderWorkspaceJobs = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource shaderWorkspaceLifetime = new();
    private (string Path, long Bytes, DateTime WriteTime, string Hash)? shaderCaptureHash;
    private string? activeWorkspaceShader;
    private string? activeWorkspaceRevision;
    private string? activeWorkspacePreview;
    private PixExportReceipt? workspaceBeforePreview;
    internal event Action<ShaderWorkspaceState>? ShaderWorkspaceChanged;
    internal event Action<ShaderWorkspaceState>? ShaderWorkspaceSelected;

    internal async Task<ShaderWorkspaceState> OpenShaderWorkspace(uint id, string stage, uint? queue, int? index, CancellationToken token)
    {
        if (closed || document.IsClosed || !document.IsAnalysisRunning || document.ModManager.ActiveMod is not { } mod)
            throw new InvalidOperationException("打开着色器工作区需要正在分析的 PIX 捕获。");
        stage = stage.Trim().Replace("PIX_PIPELINE_STAGE_", "", StringComparison.OrdinalIgnoreCase)
            .Replace("PIX_STAGE_", "", StringComparison.OrdinalIgnoreCase).ToUpperInvariant();
        var anchorLocation = ShaderWorkspaceLocation(id, queue, index);
        int version = mod.ApplicationNumber;
        string path = document.FullPath;
        var items = await ShaderWorkspaceBindings(id, token);
        var stageItems = items.Where(item => item.ReferencePoint.EngineSlot.Stage.Type.ToString() == "PIX_PIPELINE_STAGE_" + stage).ToArray();
        if (stageItems.Where(item => item.ReferencePoint.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_SHADER).ToArray() is not [var shader])
            throw new ArgumentException("所选事件和阶段没有唯一的 Shader 绑定。");
        string resourceId = shader.Resource.EngineId.ToString(CultureInfo.InvariantCulture);
        var existing = shaderWorkspaces.Values.FirstOrDefault(workspace => workspace.Anchor is var known && known.GlobalId == id &&
            known.Queue == anchorLocation.Context.Id && known.Index == anchorLocation.Index && known.Stage == stage && known.ResourceId == resourceId);
        if (existing != null && WorkspaceApplied(existing))
        {
            CheckShaderWorkspaceReplay(mod, version);
            return existing;
        }
        var data = await ReadShaderData(id, shader, mod, token);
        if (data.ShaderBlob is not { Length: > 0 } bytes)
            throw new InvalidOperationException("PIX 尚未提供该着色器的捕获字节码。");
        string bytecodeHash = ChatStore.Hash(bytes);
        string capture = await ShaderWorkspaceCaptureHash(path, token);
        if (existing?.Anchor.CaptureSha256 == capture && existing.Anchor.ShaderSha256 == bytecodeHash)
        {
            CheckShaderWorkspaceReplay(mod, version);
            ReloadShaderWorkspace(existing);
            return existing;
        }
        var record = document.ShaderManager.GetShaderRecord((GpuId)id, shader.ReferencePoint.EngineSlot.Stage);
        string il = "";
        if (record != null)
        {
            var request = new ShaderILDisassemblyRequest(document, record, (GpuId)id, mod);
            document.RequestProcessor.Enqueue(request);
            try
            {
                await request.Task.WaitAsync(token);
                if (request.Result.Succeeded && request.ILDisassembly is { Length: > 0 } listing)
                    il = listing.Length <= PixShaderWorkspaceStore.MaxTextBytes ? listing : listing[..PixShaderWorkspaceStore.MaxTextBytes];
            }
            finally { if (!request.Task.IsCompleted) request.Cancel(); }
        }
        var fileRecords = record?.ShaderTextRecords.OfType<ShaderSourceFileRecord>().ToArray() ?? [];
        var files = fileRecords.Take(32).Select(file => new ShaderWorkspaceFile(Path.GetFileName(file.Path),
            file.GetShaderBufferSet(mod)?.OriginalBuffer?.Buffer?.TextData.ToString() ?? ""))
            .Where(file => file.Text.Length is > 0 and <= PixShaderWorkspaceStore.MaxTextBytes && Encoding.UTF8.GetByteCount(file.Text) <= PixShaderWorkspaceStore.MaxTextBytes)
            .ToArray();
        bool sourceEditable = fileRecords is [var source] && source.GetShaderBufferSet(mod)?.EditableBuffer is { IsReadOnly: false } &&
            !document.ShaderManager.ShaderRecords.Any(other => other != record &&
                other.ShaderTextRecords.OfType<ShaderSourceFileRecord>().Any(file => source.Id == file.Id));
        string profile = PixDxbcCompiler.CapturedProfile(bytes) ?? "unknown";
        string? entry = string.IsNullOrWhiteSpace(data.CompileOptions.HlslEntry) ? PixShaderSource.EntryFromIl(il) : data.CompileOptions.HlslEntry;
        var anchor = new PixShaderWorkspaceAnchor(capture, anchorLocation.Context.Id, anchorLocation.Index, id, stage, resourceId, bytecodeHash, profile, entry);
        var manifest = PixShaderWorkspaceStore.Open(anchor);
        byte[]? vertexShader = null;
        if (stage == "PS" && PixIsolatedShaderReplay.Installed && items.Where(item =>
            item.ReferencePoint.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_SHADER &&
            item.ReferencePoint.EngineSlot.Stage.Type.ToString() == "PIX_PIPELINE_STAGE_VS").ToArray() is [var vertex])
        {
            try { vertexShader = (await ReadShaderData(id, vertex, mod, token)).ShaderBlob; }
            catch (InvalidOperationException) { }
        }
        CheckShaderWorkspaceReplay(mod, version);
        token.ThrowIfCancellationRequested();
        if (manifest.Revision == null && files is [var original] && fileRecords.Length == 1)
            manifest = PixShaderWorkspaceStore.Save(manifest, null, original.Text, "capture-source", original.Name);
        var uses = (record?.GpuIds ?? []).Select(gpu => Resolve((uint)gpu)).OfType<Location>().Distinct().ToArray();
        var workspace = new ShaderWorkspaceState(manifest, Path.GetFileName(path), shader, data, il, files, sourceEditable,
            stageItems.Where(item => !ReferenceEquals(item, shader)).Select(ShaderSlot).ToArray(),
            items.Where(item => item.ReferencePoint.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_RTV && TextureBrowser.IsImage(item))
                .Select(ShaderSlot).Distinct().ToArray(), uses, vertexShader);
        shaderWorkspaces[workspace.Id] = workspace;
        return workspace;
    }

    internal void SelectShaderWorkspace(ShaderWorkspaceState workspace) => ShaderWorkspaceSelected?.Invoke(workspace);

    internal (uint Id, uint Queue, int Index)? SelectedShaderWorkspaceEvent() => location is { GlobalId: uint id } selected
        ? (id, selected.Context.Id, selected.Index) : null;

    internal async Task<string[]> ShaderWorkspaceStages(uint id, CancellationToken token) => (await ShaderWorkspaceBindings(id, token))
        .Where(item => item.ReferencePoint.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_SHADER)
        .Select(item => item.ReferencePoint.EngineSlot.Stage.Type.ToString().Replace("PIX_PIPELINE_STAGE_", "", StringComparison.Ordinal))
        .Distinct().ToArray();

    private Location ShaderWorkspaceLocation(uint id, uint? queue, int? index)
    {
        if (Resolve(id) is not { } exact || (queue != null && exact.Context.Id != queue) || (index != null && exact.Index != index))
            throw new ArgumentException("Shader 的 Global ID、队列与原生事件行不匹配。");
        if (queue == null && document.EngineContexts.Where(context => context.IsGpuContext())
            .Count(context => GetData(context) is { } data && TryLocation(data, id, out _)) > 1)
            throw new ArgumentException("该 Global ID 可映射到多个队列。请指定 queue 和 index。");
        return exact;
    }

    private async Task<PipelineItem[]> ShaderWorkspaceBindings(uint id, CancellationToken token)
    {
        var result = await GpuResourceManager.GetInstance(document).GetPipelineResourcesAsync(id).WaitAsync(token);
        if (result?.Hr.Succeeded != true) throw new InvalidOperationException("PIX 尚未提供该事件的管线绑定。");
        return result.Items.Where(item => item.Resource != null && item.ReferencePoint.EngineRecord.Bound != 0 && item.ReferencePoint.EngineRecord.Hr >= 0).ToArray();
    }

    private static ShaderWorkspaceSlot ShaderSlot(PipelineItem item) => new(TextureBrowser.SlotName(item.ReferencePoint.EngineSlot),
        item.Resource.EngineId.ToString(CultureInfo.InvariantCulture), TextureBrowser.Name(item), TextureBrowser.Format(item),
        checked((int)item.ReferencePoint.EngineSlot.Index));

    private async Task<string> ShaderWorkspaceCaptureHash(string path, CancellationToken token)
    {
        var info = new FileInfo(path);
        long length = info.Length;
        var write = info.LastWriteTimeUtc;
        if (shaderCaptureHash is { } cached && cached.Path == path && cached.Bytes == length && cached.WriteTime == write)
            return cached.Hash;
        string hash = await PixExportStore.CaptureHash(path, token);
        shaderCaptureHash = (path, length, write, hash);
        return hash;
    }

    private void CheckShaderWorkspaceReplay(Mod mod, int version)
    {
        if (closed || document.IsClosed || !document.IsAnalysisRunning || !ReferenceEquals(mod, document.ModManager.ActiveMod) || mod.ApplicationNumber != version)
            throw new InvalidOperationException("PIX 捕获或回放版本已变化。");
    }

    private Mod ShaderWorkspaceMod() => document.ModManager.ActiveMod ?? throw new InvalidOperationException("PIX 回放尚未就绪。");

    private ShaderWorkspaceState ShaderWorkspace(string id) => shaderWorkspaces.GetValueOrDefault(id)
        ?? throw new ArgumentException("请先在当前捕获中打开这份着色器工作区。");

    private static void ReloadShaderWorkspace(ShaderWorkspaceState workspace)
    {
        var manifest = PixShaderWorkspaceStore.Open(workspace.Anchor);
        if (manifest.Revision != workspace.Manifest.Revision)
        {
            workspace.CandidateRevision = null;
            workspace.Candidate = null;
        }
        workspace.Manifest = manifest;
    }

    internal void SaveShaderWorkspace(ShaderWorkspaceState workspace, string? revision, string source)
    {
        var previous = workspace.Manifest;
        workspace.Manifest = PixShaderWorkspaceStore.Save(previous, revision, source, previous.Origin ?? "user-draft", previous.SourceName ?? "shader.hlsl");
        if (workspace.Manifest.Revision != previous.Revision)
        {
            workspace.Candidate = null;
            workspace.CandidateRevision = null;
            workspace.Diagnostics = "";
        }
        ShaderWorkspaceChanged?.Invoke(workspace);
    }

    internal JsonNode ShaderWorkspaceStatus(ShaderWorkspaceState workspace) => JsonSerializer.SerializeToNode(new
    {
        workspaceId = workspace.Id, anchor = workspace.Anchor, revision = workspace.Manifest.Revision, origin = workspace.Manifest.Origin,
        files = workspace.Files.Select(file => file.Name), sourceName = workspace.Manifest.SourceName, hasIl = workspace.Il.Length > 0,
        rootSignatureSha256 = workspace.Data.RootSignatureBlob is { Length: > 0 } root ? ChatStore.Hash(root) : null,
        replay = new { modId = document.ModManager.ActiveMod?.Id, version = document.ModManager.ActiveMod?.ApplicationNumber,
            applied = WorkspaceApplied(workspace), appliedRevision = WorkspaceApplied(workspace) ? activeWorkspaceRevision : null,
            location = IsolatedWorkspaceApplied(workspace) ? "isolated-pix" : "active-document",
            preview = WorkspacePreviewActive(workspace), autoApply = WorkspaceAutoApplyEnabled(workspace) },
        capabilities = new { recovery = workspace.Anchor.Profile.Contains("_6_", StringComparison.Ordinal) && PixShaderWorkspaceCompiler.RecoveryInstalled,
            dxCompilerInstalled = PixShaderWorkspaceCompiler.DxcInstalled, nativeApply = workspace.SourceEditable, isolatedApply = CanUseIsolatedReplay(workspace),
            rtPreview = (workspace.SourceEditable || CanUseIsolatedReplay(workspace)) && workspace.Anchor.Stage == "PS" && workspace.Targets.Length > 0 },
        candidate = workspace.Candidate, diagnostics = workspace.Diagnostics, watching = workspace.Watch != null, busy = workspace.Busy,
    })!;

    internal JsonNode ReadShaderWorkspace(ShaderWorkspaceState workspace, string section, int offset = 0)
    {
        ReloadShaderWorkspace(workspace);
        string Page(string value, out int? next)
        {
            int start = Math.Min(value.Length, offset), length = Math.Min(8000, value.Length - start);
            if (length > 0 && start + length < value.Length && char.IsHighSurrogate(value[start + length - 1])) length--;
            next = start + length < value.Length ? start + length : null;
            return value.Substring(start, length);
        }
        string source = section is "source" or "outline" or "flow" ? PixShaderWorkspaceStore.Source(workspace.Manifest) : "";
        if (section is "source" or "il")
        {
            string code = Page(section == "source" ? source : workspace.Il, out int? next);
            return JsonSerializer.SerializeToNode(new { workspaceId = workspace.Id, revision = workspace.Manifest.Revision, code,
                representation = section, origin = workspace.Manifest.Origin, nextOffset = next })!;
        }
        if (section is "outline" or "flow")
            return JsonSerializer.SerializeToNode(new { revision = workspace.Manifest.Revision, representation = source.Length > 0 ? "source" : "il",
                entry = workspace.Anchor.EntryPoint, functions = PixShaderSource.Outline(source.Length > 0 ? source : workspace.Il, source.Length == 0),
                review = workspace.Manifest.Review })!;
        return section switch
        {
            "bindings" => JsonSerializer.SerializeToNode(new { bindings = workspace.Bindings, targets = workspace.Targets, review = workspace.Manifest.Review })!,
            "uses" => JsonSerializer.SerializeToNode(new { uses = workspace.Uses.Skip(offset).Take(64).Select(point => new
                { queue = point.Context.Id, index = point.Index, globalId = point.GlobalId }), nextOffset = offset + 64 < workspace.Uses.Length ? offset + 64 : (int?)null })!,
            "snapshots" => JsonSerializer.SerializeToNode(PixShaderWorkspaceStore.Snapshots(workspace.Id))!,
            _ => ShaderWorkspaceStatus(workspace),
        };
    }

    internal JsonNode QueueShaderWorkspaceJob(ShaderWorkspaceState workspace, string operation, Func<CancellationToken, Task<JsonNode>> run,
        string? replayTurnId = null, CancellationToken requestToken = default)
    {
        if (workspace.Busy) throw new InvalidOperationException("这个着色器工作区已有操作在运行。");
        if (shaderWorkspaceJobs.Count >= 128)
            foreach (string past in shaderWorkspaceJobs.Where(item => item.Value.Status != "running").Take(32).Select(item => item.Key).ToArray())
                shaderWorkspaceJobs.Remove(past);
        string id = Guid.NewGuid().ToString("N");
        var job = new ShaderWorkspaceJob(id, workspace.Id, operation, replayTurnId, replayTurnId == null ? null : document.ModManager.ActiveMod);
        shaderWorkspaceJobs.Add(id, job);
        workspace.Busy = true;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(shaderWorkspaceLifetime.Token, requestToken);
        var token = linked.Token;
        _ = EventView.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                job.Result = await run(token);
                if (job.Mod != null && ReferenceEquals(job.Mod, document.ModManager.ActiveMod) &&
                    (job.Result["replayApplied"]?.GetValue<bool>() == true || job.Result["restored"]?.GetValue<bool>() == true))
                    job.FinishedVersion = job.Mod.ApplicationNumber;
                job.Status = "succeeded";
            }
            catch (OperationCanceledException) { job.Status = "cancelled"; }
            catch (Exception error)
            {
                job.Status = "failed";
                job.Error = FrameFlowText.Limit(error.Message, 4000);
                workspace.Diagnostics = job.Error;
            }
            finally
            {
                workspace.Busy = false;
                linked.Dispose();
                if (!closed) ShaderWorkspaceChanged?.Invoke(workspace);
            }
        }, System.Windows.Threading.DispatcherPriority.Background);
        return job.Read();
    }

    internal JsonNode ShaderWorkspaceJobStatus(string id) => shaderWorkspaceJobs.TryGetValue(id, out var job) ? job.Read()
        : throw new ArgumentException("当前捕获中不存在该着色器工作区作业。");

    internal bool ShaderWorkspaceContinuation(ChatTurn turn, string? jobId)
    {
        if (closed || document.IsClosed || jobId == null || !shaderWorkspaceJobs.TryGetValue(jobId, out var job) ||
            job.TurnId != turn.Id || job.Mod == null || !ReferenceEquals(job.Mod, document.ModManager.ActiveMod) ||
            !turn.Target.MatchesReplay(job.StartVersion ?? -1, job.Mod.Id)) return false;
        if (job.FinishedVersion is int version && job.Mod.ApplicationNumber == version)
        {
            turn.Target = turn.Target with { Modification = version, ReplayModId = job.Mod.Id };
            return true;
        }
        return job.Status == "running";
    }

    internal async Task<JsonNode> RecoverShaderWorkspace(ShaderWorkspaceState workspace, string? revision, CancellationToken token)
    {
        if (workspace.Manifest.Revision != revision) throw new InvalidOperationException("恢复稿的目标版本已变化。");
        var mod = ShaderWorkspaceMod();
        int version = mod.ApplicationNumber;
        var (source, diagnostics) = await PixShaderWorkspaceCompiler.Recover(workspace.Data.ShaderBlob, workspace.Anchor.Profile,
            workspace.Anchor.EntryPoint ?? throw new InvalidOperationException("PIX 无法核实 DXIL 的入口函数。"), token);
        CheckShaderWorkspaceReplay(mod, version);
        token.ThrowIfCancellationRequested();
        workspace.Manifest = PixShaderWorkspaceStore.Save(workspace.Manifest, revision, source, "recovered-renodx", "recovered.hlsl");
        workspace.Diagnostics = diagnostics;
        workspace.Candidate = null;
        workspace.CandidateRevision = null;
        return ShaderWorkspaceStatus(workspace);
    }

    internal async Task<JsonNode> CompileShaderWorkspaceRevision(ShaderWorkspaceState workspace, string revision, CancellationToken token)
    {
        string source = ReadShaderRevision(workspace, revision);
        var mod = ShaderWorkspaceMod();
        int version = mod.ApplicationNumber;
        var (result, receipt) = await BuildShaderCandidate(workspace, source, mod, version, token);
        _ = ReadShaderRevision(workspace, revision);
        workspace.Diagnostics = result.Diagnostics;
        workspace.Candidate = receipt;
        workspace.CandidateRevision = receipt == null ? null : revision;
        return JsonSerializer.SerializeToNode(new { compiled = result.Binary != null, interfaceMatches = result.Compatible,
            result.Compiler, result.Diagnostics, revision, candidate = receipt, replayApplied = false })!;
    }

    private static string ReadShaderRevision(ShaderWorkspaceState workspace, string revision)
    {
        ReloadShaderWorkspace(workspace);
        if (workspace.Manifest.Revision != revision) throw new InvalidOperationException("待处理的源码版本已经变化。");
        return PixShaderWorkspaceStore.Source(workspace.Manifest);
    }

    private async Task<(PixShaderWorkspaceCompiler.Result Result, PixExportReceipt? Receipt)> BuildShaderCandidate(
        ShaderWorkspaceState workspace, string source, Mod mod, int version, CancellationToken token)
    {
        var anchor = workspace.Anchor;
        string entry = anchor.EntryPoint ?? throw new InvalidOperationException("PIX 尚未确认该 Shader 的入口函数。");
        var result = await PixShaderWorkspaceCompiler.Compile(workspace.Data.ShaderBlob, anchor.Profile, entry,
            workspace.Data.CompileOptions, source, workspace.Manifest.Origin != "capture-source", token);
        CheckShaderWorkspaceReplay(mod, version);
        if (result.Binary == null) return (result, null);
        var origin = new PixExportSource(workspace.CaptureName, anchor.CaptureSha256, mod.Id, version, anchor.GlobalId, anchor.Queue,
            anchor.ResourceId, TextureBrowser.SlotName(workspace.Shader.ReferencePoint.EngineSlot), anchor.Profile, anchor.Stage,
            null, anchor.ShaderSha256, entry);
        var draft = await PixExportStore.Publish("shader-draft", ".hlsl", Encoding.UTF8.GetBytes(source), origin, token);
        var receipt = await PixExportStore.Publish("shader-candidate", anchor.Profile.Contains("_6_", StringComparison.Ordinal) ? ".dxil" : ".cso",
            result.Binary, origin with { ParentJobId = draft.JobId, InterfaceMatches = result.Compatible }, token);
        return (result, receipt);
    }

    private void CloseShaderWorkspaces()
    {
        shaderWorkspaceLifetime.Cancel();
        foreach (var workspace in shaderWorkspaces.Values) workspace.Watch?.Dispose();
        shaderWorkspaceLifetime.Dispose();
    }
}
