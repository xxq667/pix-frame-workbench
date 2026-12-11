using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.PIX;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    private sealed record IsolatedTarget(PixExportReceipt Image, string TargetSha256, string? CandidateSha256, int Hits);
    private sealed record IsolatedWorkspaceState(string Workspace, Mod Mod, int Version, ShaderWorkspaceSlot Slot,
        IsolatedTarget Original, IsolatedTarget Current, PixExportReceipt Candidate, string Revision, IsolatedWorkspaceState? Previous);

    private IsolatedWorkspaceState? isolatedWorkspace;

    internal static bool CanUseIsolatedReplay(ShaderWorkspaceState workspace) => workspace.Anchor.Stage == "PS" &&
        workspace.Anchor.Profile.Contains("_6_", StringComparison.Ordinal) && workspace.VertexShader is { Length: > 0 } &&
        workspace.Targets.Length > 0 && PixIsolatedShaderReplay.Installed;

    private bool UseIsolatedReplay(ShaderWorkspaceState workspace) => IsolatedWorkspaceApplied(workspace) ||
        CanUseIsolatedReplay(workspace) && (!workspace.SourceEditable || document.ModManager.ActiveMod?.IsOriginal == true);

    internal bool IsolatedWorkspaceApplied(ShaderWorkspaceState workspace) => isolatedWorkspace is { } applied && applied.Workspace == workspace.Id &&
        !closed && !document.IsClosed && document.IsAnalysisRunning && ReferenceEquals(applied.Mod, document.ModManager.ActiveMod) &&
        applied.Version == applied.Mod.ApplicationNumber;

    internal bool HasShaderWorkspacePreviewCandidate(ShaderWorkspaceState workspace, string revision) =>
        workspace.CandidateRevision == revision && workspace.Candidate is { Source.InterfaceMatches: true } candidate &&
        document.ModManager.ActiveMod is { } mod && candidate.Source.ReplayModId == mod.Id &&
        candidate.Source.ReplayVersion == mod.ApplicationNumber;

    internal async Task<PixShaderSnapshot> RenderShaderWorkspacePreview(ShaderWorkspaceState workspace, string revision,
        ShaderWorkspaceSlot slot, PixShaderSource.ValueSelection? selection, Action<string> progress, CancellationToken token)
    {
        if (!CanUseIsolatedReplay(workspace) || workspace.Targets.Count(target => target.Index == slot.Index) != 1 ||
            !workspace.Targets.Contains(slot))
            throw new InvalidOperationException("右侧预览需要支持隔离回放的 DXIL 像素着色器和唯一的颜色 RT。");
        string source = ReadShaderRevision(workspace, revision);
        if (!HasShaderWorkspacePreviewCandidate(workspace, revision))
            throw new InvalidOperationException("请先编译当前草稿并通过接口检查。");
        var candidate = workspace.Candidate!;
        var mod = ShaderWorkspaceMod();
        int version = mod.ApplicationNumber;
        PixExportReceipt? baseline = null;
        string label = "修改效果";
        if (selection is { } value)
        {
            string entry = workspace.Anchor.EntryPoint ?? throw new InvalidOperationException("PIX 尚未确认 PS 入口。");
            string instrumented = PixShaderSource.Preview(source, entry, value.Offset, value.Length, slot.Index);
            progress("正在编译变量预览…");
            var (result, receipt) = await BuildShaderCandidate(workspace, instrumented, mod, version, token);
            if (receipt == null || !result.Compatible)
                throw new InvalidOperationException("变量预览未通过编译和接口检查。 " + result.Diagnostics);
            baseline = candidate;
            candidate = receipt;
            label = source.Substring(value.Offset, value.Length) + " · RGB 0–1";
        }
        _ = ReadShaderRevision(workspace, revision);
        progress(baseline == null ? "正在回放原始画面…" : "正在回放同一版 HLSL 的正常输出…");
        var before = await ReadIsolatedTarget(workspace, mod, version, slot, baseline, "shader-preview-before", token);
        progress(selection.HasValue ? "正在回放变量分布…" : "正在回放修改效果…");
        var after = await ReadIsolatedTarget(workspace, mod, version, slot, candidate, "shader-preview-after", token);
        token.ThrowIfCancellationRequested();
        _ = ReadShaderRevision(workspace, revision);

        string id = ChatStore.Hash(Encoding.UTF8.GetBytes($"side:{revision}:{selection?.Offset}:{selection?.Length}:{before.Image.JobId}:{after.Image.JobId}"));
        return new(id, revision, selection?.Offset ?? 0, selection?.Length ?? 0, slot.Slot, slot.ResourceId,
            new(0, 0, 0, 0, 0, 0), label, before.Image, after.Image);
    }

    private async Task<JsonNode> ApplyIsolatedWorkspace(ShaderWorkspaceState workspace, string revision, PixExportReceipt candidate,
        ShaderWorkspaceSlot slot, (int Offset, int Length, string Value)? preview, CancellationToken token)
    {
        if (!CanUseIsolatedReplay(workspace)) throw new InvalidOperationException("无法在本机隔离回放中定位相同的 D3D12 图形管线。");
        if (appliedChatShader != null || activeWorkspaceShader != null && activeWorkspaceShader != workspace.Id)
            throw new InvalidOperationException("请先恢复另一份已应用的着色器工作区。");
        var previous = IsolatedWorkspaceApplied(workspace) ? isolatedWorkspace : null;
        if (previous != null && previous.Slot != slot) throw new InvalidOperationException("请先恢复当前隔离回放，再切换到另一个颜色 RT 槽。");
        var mod = ShaderWorkspaceMod();
        int version = mod.ApplicationNumber;
        if (candidate.Source.ReplayModId != mod.Id || candidate.Source.ReplayVersion != version)
            throw new InvalidOperationException("候选对应的 PIX 回放版本已变化，请重新编译。");
        if (!WorkspaceAutoApplyEnabled(workspace) && !ConfirmWorkspace($"在独立 PIX 回放中应用候选？\n队列 {workspace.Anchor.Queue}，Global ID {workspace.Anchor.GlobalId}，{slot.Slot}。\n目标 PSO 必须恰好命中一次。"))
            return JsonSerializer.SerializeToNode(new { replayApplied = false, cancelled = true })!;
        CheckShaderWorkspaceReplay(mod, version);
        _ = ReadShaderRevision(workspace, revision);
        var original = previous?.Original ?? await ReadIsolatedTarget(workspace, mod, version, slot, null, "shader-preview-before", token);
        var before = previous?.Current ?? original;
        var after = await ReadIsolatedTarget(workspace, mod, version, slot, candidate, "shader-preview-after", token);
        _ = ReadShaderRevision(workspace, revision);
        var difference = await CompareReplayDisplays(workspace, before, after, token);
        bool changed = !difference.DisplayMatches;
        if (preview != null && !changed)
            throw new InvalidOperationException("调试候选命中了目标管线，所选 RT 像素与调试前一致，无法确认变量可视化结果。");
        isolatedWorkspace = new(workspace.Id, mod, version, slot, original, after, candidate, revision, preview == null ? null : previous);
        activeWorkspaceShader = workspace.Id;
        activeWorkspaceRevision = preview == null ? revision : previous?.Revision;
        activeWorkspacePreview = preview == null ? null : workspace.Id;
        string snapshotId = ChatStore.Hash(Encoding.UTF8.GetBytes($"{revision}:{preview?.Offset}:{before.Image.JobId}:{after.Image.JobId}"));
        workspace.Preview = new(snapshotId, revision, preview?.Offset ?? 0, preview?.Length ?? 0, slot.Slot, slot.ResourceId,
            new(0, 0, 0, 0, 0, 0), preview is { } value ? value.Value + " · RGB 0–1" : "隔离回放替换", before.Image, after.Image);
        return JsonSerializer.SerializeToNode(new { replayApplied = true, location = "isolated-pix", revision, candidateId = candidate.JobId,
            imageChanged = changed, displayDifference = difference, originalTargetSha256 = before.TargetSha256, replayTargetSha256 = after.TargetSha256,
            candidateSha256 = after.CandidateSha256, pipelineHits = after.Hits, snapshot = workspace.Preview })!;
    }

    private async Task<JsonNode> RestoreIsolatedWorkspace(ShaderWorkspaceState workspace, bool previewOnly, CancellationToken token)
    {
        var active = isolatedWorkspace ?? throw new InvalidOperationException("当前没有隔离回放可恢复。");
        if (previewOnly && activeWorkspacePreview != workspace.Id) throw new InvalidOperationException("当前没有活动的 RT 调试。");
        var previous = previewOnly ? active.Previous : null;
        var restored = await ReadIsolatedTarget(workspace, active.Mod, active.Version, active.Slot, previous?.Candidate,
            "shader-preview-restored", token);
        var expected = previous?.Current ?? active.Original;
        bool exact = restored.TargetSha256 == expected.TargetSha256;
        var difference = await CompareReplayDisplays(workspace, expected, restored, token);
        if (!difference.DisplayMatches)
            throw new InvalidOperationException($"恢复后的隔离 PIX 回放偏离已验证的 RT。相差 {difference.ChangedPixels} 像素，最大通道差 {difference.MaxRgbCodeDelta}/255。");
        isolatedWorkspace = previous;
        activeWorkspaceShader = previous?.Workspace;
        activeWorkspaceRevision = previous?.Revision;
        activeWorkspacePreview = null;
        if (workspace.Preview is { } snapshot)
            workspace.Preview = snapshot with { Id = restored.Image.JobId, Label = "隔离回放已恢复", Length = 0, Offset = 0,
                Before = expected.Image, Preview = restored.Image };
        return JsonSerializer.SerializeToNode(new { restored = true, location = "isolated-pix", matchesBefore = true,
            replayApplied = previous != null, exactNativeTarget = exact, displayDifference = difference,
            targetSha256 = restored.TargetSha256, evidence = restored.Image })!;
    }

    private async Task<PixRenderComparison.TargetDelta> CompareReplayDisplays(ShaderWorkspaceState workspace, IsolatedTarget before,
        IsolatedTarget after, CancellationToken token)
    {
        byte[] a = await ReadShaderWorkspaceImage(workspace, before.Image, token);
        byte[] b = await ReadShaderWorkspaceImage(workspace, after.Image, token);
        return await Task.Run(() => PixRenderComparison.CompareTargetPreviews(a, b, token), token);
    }

    private async Task<IsolatedTarget> ReadIsolatedTarget(ShaderWorkspaceState workspace, Mod mod, int version, ShaderWorkspaceSlot slot,
        PixExportReceipt? candidate, string kind, CancellationToken token)
    {
        CheckShaderWorkspaceReplay(mod, version);
        var anchor = workspace.Anchor;
        PixIsolatedShaderReplay.Variant? variant = null;
        if (candidate != null)
        {
            var verified = await PixExportStore.Verify(candidate.JobId, anchor.CaptureSha256, token);
            if (verified != candidate || verified.Source.InterfaceMatches != true || verified.Source.GlobalId != anchor.GlobalId ||
                verified.Source.Queue != anchor.Queue || verified.Source.ResourceId != anchor.ResourceId || verified.Source.Stage != anchor.Stage ||
                verified.Source.OriginalShaderSha256 != anchor.ShaderSha256)
                throw new InvalidDataException("隔离回放候选与选择的管线和捕获不匹配。");
            variant = new(workspace.Data.ShaderBlob, workspace.VertexShader!, await ReadArtifact(verified, token));
        }
        var result = await PixIsolatedShaderReplay.ReadTarget(document.FullPath, anchor, slot.Index, variant, token);
        CheckShaderWorkspaceReplay(mod, version);
        var origin = new PixExportSource(workspace.CaptureName, anchor.CaptureSha256, mod.Id, version, anchor.GlobalId,
            anchor.Queue, slot.ResourceId, slot.Slot, slot.Format, anchor.Stage, new(0, 0, 0, 0, 0, 0), anchor.ShaderSha256,
            ParentJobId: candidate?.JobId);
        var image = await PixExportStore.Publish(kind, ".png", result.Png, origin, token);
        return new(image, result.TargetSha256, result.CandidateSha256, result.PipelineHits);
    }
}
