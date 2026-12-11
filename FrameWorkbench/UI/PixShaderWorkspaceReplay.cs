using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    internal bool WorkspaceApplied(ShaderWorkspaceState workspace) => IsolatedWorkspaceApplied(workspace) ||
        activeWorkspaceShader == workspace.Id && appliedChatShader is { } applied && WorkspaceShaderOwned(applied);

    internal bool WorkspacePreviewActive(ShaderWorkspaceState workspace) => activeWorkspacePreview == workspace.Id && WorkspaceApplied(workspace);

    internal bool WorkspaceAutoApplyEnabled(ShaderWorkspaceState workspace) => workspace.AutoMod != null &&
        ReferenceEquals(workspace.AutoMod, document.ModManager.ActiveMod);

    internal bool WorkspaceAutoApply(ShaderWorkspaceState workspace, bool enabled)
    {
        if (!enabled)
        {
            workspace.AutoMod = null;
            return false;
        }
        RequireWorkspaceApplyRoute(workspace);
        var mod = ShaderWorkspaceMod();
        if (!ConfirmWorkspace($"随保存应用此 {workspace.Anchor.Stage} 着色器？\n当前 PIX 回放中的使用事件数：{workspace.Uses.Length}。"))
            return false;
        workspace.AutoMod = mod;
        return true;
    }

    internal async Task<JsonNode> ApplyShaderWorkspaceCandidate(ShaderWorkspaceState workspace, string revision, string candidateId,
        CancellationToken token)
    {
        RequireWorkspaceApplyRoute(workspace);
        if (activeWorkspacePreview != null) throw new InvalidOperationException("请先恢复 RT 调试回放。");
        _ = ReadShaderRevision(workspace, revision);
        if (workspace.CandidateRevision != revision || workspace.Candidate is not { } candidate || candidate.JobId != candidateId ||
            candidate.Source.InterfaceMatches != true)
            throw new InvalidOperationException("请先编译这一源码版本，并通过接口兼容性检查。");
        if (UseIsolatedReplay(workspace))
        {
            var slot = workspace.Targets.FirstOrDefault() ?? throw new InvalidOperationException("找不到隔离回放需要的颜色 RT。");
            return await ApplyIsolatedWorkspace(workspace, revision, candidate, slot, null, token);
        }
        var mod = ShaderWorkspaceMod();
        int version = mod.ApplicationNumber;
        var target = workspace.Targets.Length == 1 ? workspace.Targets[0] : null;
        PixTexturePoint point = new(0, 0, 0, 0, 0, 0);
        PixExportReceipt? before = target == null ? null : await ShaderWorkspaceRt(workspace, target, point, "shader-replay-before", token);
        CheckShaderWorkspaceReplay(mod, version);
        _ = ReadShaderRevision(workspace, revision);
        if (!await ApplyWorkspaceReceipt(workspace, candidate, token))
            return JsonSerializer.SerializeToNode(new { replayApplied = false, cancelled = true })!;
        activeWorkspaceRevision = revision;
        PixExportReceipt? after = null;
        string? imageError = null;
        if (target != null)
        {
            try { after = await ShaderWorkspaceRt(workspace, target, point, "shader-replay-after", token); }
            catch (Exception error) when (error is InvalidOperationException or IOException or ArgumentException)
            { imageError = error.Message; }
        }
        return JsonSerializer.SerializeToNode(new { replayApplied = WorkspaceApplied(workspace), revision, candidateId,
            before, after, imageChanged = before != null && after != null ? before.Sha256 != after.Sha256 : (bool?)null, imageError })!;
    }

    private async Task<bool> ApplyWorkspaceReceipt(ShaderWorkspaceState workspace, PixExportReceipt candidate, CancellationToken token)
    {
        var mod = ShaderWorkspaceMod();
        bool authorized = ReferenceEquals(workspace.AutoMod, mod);
        if (activeWorkspaceShader == workspace.Id)
        {
            if (!authorized && !ConfirmWorkspace($"更新当前回放中的 {workspace.Anchor.Stage} 着色器？\n适用已确认的 {workspace.Uses.Length} 个使用事件。"))
                return false;
            await UpdateWorkspaceShader(candidate, token);
        }
        else
        {
            if (activeWorkspaceShader != null) throw new InvalidOperationException("请先恢复另一份已应用的着色器工作区。");
            if (!await ApplyChatShader(candidate, () => !closed && !document.IsClosed, message => authorized || ConfirmWorkspace(message), token))
                return false;
        }
        activeWorkspaceShader = workspace.Id;
        return true;
    }

    internal async Task<JsonNode> PreviewShaderWorkspace(ShaderWorkspaceState workspace, string revision, int offset, int length,
        int slot, CancellationToken token)
    {
        RequireWorkspaceApplyRoute(workspace);
        if (activeWorkspacePreview != null) throw new InvalidOperationException("请先恢复当前 RT 调试回放。");
        if (workspace.Anchor.Stage != "PS" || workspace.Targets.Where(item => item.Index == slot).ToArray() is not [var target])
            throw new ArgumentException("RT 预览需要唯一绑定的 PS 颜色输出槽。");
        string source = ReadShaderRevision(workspace, revision);
        string entry = workspace.Anchor.EntryPoint ?? throw new InvalidOperationException("PIX 未提供 PS 入口。");
        string instrumented = PixShaderSource.Preview(source, entry, offset, length, slot);
        var mod = ShaderWorkspaceMod();
        int version = mod.ApplicationNumber;
        if (UseIsolatedReplay(workspace))
        {
            var (isolatedResult, isolatedCandidate) = await BuildShaderCandidate(workspace, instrumented, mod, version, token);
            workspace.Diagnostics = isolatedResult.Diagnostics;
            if (isolatedCandidate == null || !isolatedResult.Compatible)
                throw new InvalidOperationException("RT 调试候选未通过编译和接口检查。" + isolatedResult.Diagnostics);
            return await ApplyIsolatedWorkspace(workspace, revision, isolatedCandidate, target, (offset, length, source.Substring(offset, length)), token);
        }
        PixTexturePoint point = new(0, 0, 0, 0, 0, 0);
        var before = await ShaderWorkspaceRt(workspace, target, point, "shader-preview-before", token);
        var (result, candidate) = await BuildShaderCandidate(workspace, instrumented, mod, version, token);
        workspace.Diagnostics = result.Diagnostics;
        if (candidate == null || !result.Compatible)
            throw new InvalidOperationException("RT 调试候选未通过编译和接口检查。" + result.Diagnostics);
        _ = ReadShaderRevision(workspace, revision);
        var previous = appliedChatShader;
        var previousReceipt = previous == null ? null : await PixExportStore.Verify(previous.Job, workspace.Anchor.CaptureSha256, token);
        if (!await ApplyWorkspaceReceipt(workspace, candidate, token))
            return JsonSerializer.SerializeToNode(new { replayApplied = false, cancelled = true })!;
        activeWorkspacePreview = workspace.Id;
        workspaceBeforePreview = previousReceipt;
        try
        {
            var preview = await ShaderWorkspaceRt(workspace, target, point, "shader-preview-after", token);
            string snapshotId = ChatStore.Hash(Encoding.UTF8.GetBytes($"{revision}:{offset}:{length}:{before.JobId}:{preview.JobId}"));
            var snapshot = new PixShaderSnapshot(snapshotId, revision, offset, length, target.Slot, target.ResourceId, point,
                source.Substring(offset, length) + " · RGB 0–1，保留 Alpha", before, preview);
            workspace.Preview = snapshot;
            return JsonSerializer.SerializeToNode(new { replayApplied = WorkspacePreviewActive(workspace), changed = before.Sha256 != preview.Sha256, snapshot })!;
        }
        catch
        {
            await RestoreShaderWorkspace(workspace, previewOnly: true, CancellationToken.None);
            throw;
        }
    }

    internal async Task<JsonNode> RestoreShaderWorkspace(ShaderWorkspaceState workspace, bool previewOnly, CancellationToken token)
    {
        if (IsolatedWorkspaceApplied(workspace)) return await RestoreIsolatedWorkspace(workspace, previewOnly, token);
        if (!WorkspaceApplied(workspace) || appliedChatShader is not { } current || previewOnly && !WorkspacePreviewActive(workspace))
            throw new InvalidOperationException("所选工作区没有可恢复的生效回放。");
        var snapshot = workspace.Preview;
        if (previewOnly && workspaceBeforePreview is { } before)
        {
            var old = await PixExportStore.Verify(before.JobId, workspace.Anchor.CaptureSha256, token);
            var parent = old.Source.ParentJobId ?? throw new InvalidDataException("找不到进入 RT 调试前的 HLSL 回执。");
            var draft = await PixExportStore.Verify(parent, workspace.Anchor.CaptureSha256, token);
            var origin = draft.Source with { ReplayVersion = current.Version };
            var rebound = await PixExportStore.Publish("shader-draft", ".hlsl", await ReadArtifact(draft, token), origin, token);
            var candidate = await PixExportStore.Publish("shader-candidate", Path.GetExtension(old.FileName), await ReadArtifact(old, token),
                origin with { ParentJobId = rebound.JobId, InterfaceMatches = true }, token);
            await UpdateWorkspaceShader(candidate, token);
        }
        else
        {
            token.ThrowIfCancellationRequested();
            await RollbackChatShader(current.Job, () => true);
            activeWorkspaceShader = null;
            activeWorkspaceRevision = null;
        }
        activeWorkspacePreview = null;
        workspaceBeforePreview = null;
        PixExportReceipt? restored = null;
        if (previewOnly && snapshot != null && workspace.Targets.FirstOrDefault(item => item.Slot == snapshot.Slot && item.ResourceId == snapshot.ResourceId) is { } target)
        {
            restored = await ShaderWorkspaceRt(workspace, target, snapshot.Subresource, "shader-preview-restored", token);
            workspace.Preview = snapshot with { Id = restored.JobId, Label = "PIX 回放已恢复", Offset = 0, Length = 0, Preview = restored };
        }
        else if (!previewOnly) workspace.Preview = null;
        return JsonSerializer.SerializeToNode(new { restored = true, replayApplied = WorkspaceApplied(workspace), evidence = restored,
            matchesBefore = restored != null ? restored.Sha256 == snapshot?.Before.Sha256 : (bool?)null })!;
    }

    private async Task<PixExportReceipt> ShaderWorkspaceRt(ShaderWorkspaceState workspace, ShaderWorkspaceSlot target,
        PixTexturePoint point, string kind, CancellationToken token)
    {
        var mod = ShaderWorkspaceMod();
        int version = mod.ApplicationNumber;
        var anchor = workspace.Anchor;
        _ = ShaderWorkspaceLocation(anchor.GlobalId, anchor.Queue, anchor.Index);
        var items = await ShaderWorkspaceBindings(anchor.GlobalId, token);
        if (items.Where(item => item.ReferencePoint.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_RTV && ShaderSlot(item) == target).ToArray() is not [var item])
            throw new InvalidOperationException("当前 PIX 回放中的目标 RT 绑定已变化。");
        var value = await ReadTexture(anchor.GlobalId, item, point, token);
        byte[] png = RenderTexturePng(value);
        CheckShaderWorkspaceReplay(mod, version);
        return await PixExportStore.Publish(kind, ".png", png, new(workspace.CaptureName, anchor.CaptureSha256, mod.Id, version,
            anchor.GlobalId, anchor.Queue, target.ResourceId, target.Slot, target.Format, anchor.Stage, point, anchor.ShaderSha256), token);
    }

    internal async Task<byte[]> ReadShaderWorkspaceImage(ShaderWorkspaceState workspace, PixExportReceipt image, CancellationToken token)
    {
        var verified = await PixExportStore.Verify(image.JobId, workspace.Anchor.CaptureSha256, token);
        if (verified != image || !verified.Kind.StartsWith("shader-preview-", StringComparison.Ordinal))
            throw new InvalidDataException("RT 快照回执已变化。");
        return await ReadArtifact(verified, token);
    }

    internal JsonNode WatchShaderWorkspace(ShaderWorkspaceState workspace, string action)
    {
        if (action == "stop")
        {
            workspace.Watch?.Dispose();
            workspace.Watch = null;
        }
        else if (action == "start" && workspace.Watch == null)
        {
            string expected = workspace.Manifest.Revision ?? throw new InvalidOperationException("请先保存一份 HLSL 草稿。");
            string source = ReadShaderRevision(workspace, expected);
            workspace.Watch = new PixShaderWatch(workspace.Id, PixShaderWorkspaceStore.WatchFile(workspace.Id, expected), Encoding.UTF8.GetBytes(source),
                PixShaderWorkspaceStore.MaxTextBytes, EventView.Dispatcher, async (edited, token) =>
                {
                    if (workspace.Manifest.Revision != expected)
                        throw new InvalidOperationException("工作区已在 PIX 中修改。外部编辑副本保留，请核对后重新启动监视。");
                    SaveShaderWorkspace(workspace, expected, edited);
                    expected = workspace.Manifest.Revision!;
                    while (workspace.Busy) await Task.Delay(100, token);
                    token.ThrowIfCancellationRequested();
                    string revision = expected;
                    _ = QueueShaderWorkspaceJob(workspace, "watch-compile", async stopping =>
                    {
                        var compiled = await CompileShaderWorkspaceRevision(workspace, revision, stopping);
                        if (!token.IsCancellationRequested && workspace.Candidate is { Source.InterfaceMatches: true } candidate &&
                            workspace.AutoMod != null && ReferenceEquals(workspace.AutoMod, ShaderWorkspaceMod()))
                            return await ApplyShaderWorkspaceCandidate(workspace, revision, candidate.JobId, stopping);
                        return compiled;
                    });
                }, error => { workspace.Diagnostics = error; ShaderWorkspaceChanged?.Invoke(workspace); });
        }
        ShaderWorkspaceChanged?.Invoke(workspace);
        return JsonSerializer.SerializeToNode(new { watching = workspace.Watch != null, file = workspace.Watch?.FilePath })!;
    }

    private void RequireWorkspaceApplyRoute(ShaderWorkspaceState workspace)
    {
        if (!workspace.SourceEditable && !CanUseIsolatedReplay(workspace))
            throw new InvalidOperationException("该着色器没有 PIX 原生可编辑源码，当前回放尚无已验证的字节码替换路径。草稿和编译候选可以继续使用。");
    }

    private bool ConfirmWorkspace(string message)
    {
        var owner = Window.GetWindow(EventView);
        var result = owner == null ? MessageBox.Show(message, "着色器工作区", MessageBoxButton.OKCancel, MessageBoxImage.Question)
            : MessageBox.Show(owner, message, "着色器工作区", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        return result == MessageBoxResult.OK;
    }
}
