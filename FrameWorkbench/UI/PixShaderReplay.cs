using System.Globalization;
using System.IO;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;
using Microsoft.PIX.Text;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    private bool changingChatShader;
    private AppliedChatShader? appliedChatShader;
    internal string? AppliedChatShaderJob => appliedChatShader?.Job;

    private sealed record AppliedChatShader(string Job, uint Event, Mod Mod, int Version, PipelineItem Binding,
        TextBuffer Editor, string PreviousSource, string CandidateSource, byte[] OriginalBytecode, byte[] CandidateBytecode,
        HashSet<(uint Queue, int Index)> AllowedRows);

    internal async Task<bool> ApplyChatShader(PixExportReceipt expected, Func<bool> active, Func<string, bool> confirm, CancellationToken token)
    {
        if (changingChatShader || appliedChatShader != null)
            throw new InvalidOperationException("请先结束当前 Shader 修改或撤销已应用的候选。");
        changingChatShader = true;
        try
        {
            string captureHash = await ShaderWorkspaceCaptureHash(document.FullPath, token);
            var candidate = await PixExportStore.Verify(expected.JobId, captureHash, token);
            var origin = candidate.Source;
            var mod = document.ModManager.ActiveMod;
            if (candidate.Kind != "shader-candidate" || origin.InterfaceMatches != true ||
                origin.ParentJobId == null || origin.Stage == null || mod == null || mod.IsOriginal ||
                !mod.IsUntouched || mod.ApplicationNumber != origin.ReplayVersion || mod.Id != origin.ReplayModId)
                throw new InvalidOperationException("应用需要匹配此回执的未修改 PIX 回放版本和已通过接口检查的候选。");
            Check(mod);

            var draft = await PixExportStore.Verify(origin.ParentJobId, captureHash, token);
            if (draft.Kind != "shader-draft" || draft.Source != origin with { ParentJobId = null, InterfaceMatches = null })
                throw new InvalidDataException("Shader 候选与草稿的捕获证据不匹配。");
            byte[] binary = await ReadArtifact(candidate, token);
            string source = new System.Text.UTF8Encoding(false, true).GetString(await ReadArtifact(draft, token));
            var pipeline = await GpuResourceManager.GetInstance(document).GetPipelineResourcesAsync(origin.GlobalId).WaitAsync(token);
            Check(mod);
            var matching = pipeline?.Items.Where(item => item.ReferencePoint.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_SHADER
                && item.ReferencePoint.EngineRecord.Bound != 0 && item.ReferencePoint.EngineRecord.Hr >= 0
                && item.ReferencePoint.EngineSlot.Stage.Type.ToString().Equals("PIX_PIPELINE_STAGE_" + origin.Stage, StringComparison.OrdinalIgnoreCase)
                && item.Resource?.EngineId.ToString(CultureInfo.InvariantCulture) == origin.ResourceId).Take(2).ToArray();
            if (Resolve(origin.GlobalId) is not { } location || location.Context.Id != origin.Queue || matching is not [var binding])
                throw new InvalidOperationException("PIX 事件或 Shader 绑定已变化。");
            var native = await ReadShaderData(origin.GlobalId, binding, mod, token);
            Check(mod);
            if (native.ShaderBlob is not { Length: > 0 } original || ChatStore.Hash(original) != origin.OriginalShaderSha256)
                throw new InvalidOperationException("回放中的 Shader 字节码与草稿的原始字节码不匹配。");
            var record = document.ShaderManager.GetShaderRecord((GpuId)origin.GlobalId, binding.ReferencePoint.EngineSlot.Stage);
            if (record?.ShaderTextRecords.OfType<ShaderSourceFileRecord>().ToArray() is not [var file]
                || document.ShaderManager.ShaderRecords.Any(other =>
                    other != record && other.ShaderTextRecords.OfType<ShaderSourceFileRecord>().Any(sourceFile => sourceFile.Id == file.Id))
                || file.GetShaderBufferSet(mod) is not { EditableBuffer: { IsReadOnly: false } editable, OriginalBuffer: { } originalBuffer })
                throw new InvalidOperationException("PIX 需要归属该 Shader 的单份可编辑捕获源码。");
            var events = record.GpuIds.Select(id => (uint)id).ToHashSet();
            if (!events.Contains(origin.GlobalId))
                throw new InvalidOperationException("PIX 无法确认此 Shader 的回放使用范围。");
            var allowedRows = new HashSet<(uint Queue, int Index)>();
            foreach (uint id in events)
            {
                token.ThrowIfCancellationRequested();
                if (Resolve(id) is not { } use || GetData(use.Context) is not { } queue)
                    throw new InvalidOperationException("PIX 无法定位该 Shader 的所有使用事件。");
                for (int index = use.Index; index >= 0 && index < queue.EventCount && allowedRows.Add((use.Context.Id, index));)
                    index = queue.GetEvent(index)?.ParentIndex ?? -1;
            }
            string previous = originalBuffer.Buffer.TextData.ToString();
            if (previous == source || editable.Buffer.TextData.ToString() != previous)
                throw new InvalidOperationException("应用需要有改动的候选和未编辑的 PIX 原始源码。");
            if (!confirm($"将候选应用到 Global ID {origin.GlobalId} 的 {origin.Stage} Shader？\n\n"
                + $"源码 {Path.GetFileName(file.Path)}\n影响范围为当前回放中此 Shader 的 {events.Count} 个事件\n候选 SHA-256 {candidate.Sha256}"))
                return false;
            Check(mod);
            if (!mod.IsUntouched || mod.ApplicationNumber != origin.ReplayVersion ||
                editable.Buffer.TextData.ToString() != previous)
                throw new InvalidOperationException("确认期间 PIX 回放或源码已变化。");

            var change = new AppliedChatShader(candidate.JobId, origin.GlobalId, mod, mod.ApplicationNumber,
                binding, editable.Buffer, previous, source, original, binary, allowedRows);
            try
            {
                await ApplyNative(change, source);
                await VerifyWorkspaceShader(change, binary);
                appliedChatShader = change with { Version = mod.ApplicationNumber };
                return true;
            }
            catch
            {
                if (!closed && !document.IsClosed && ReferenceEquals(document.ModManager.ActiveMod, mod)
                    && change.Editor.TextData.ToString() == source)
                {
                    appliedChatShader = change with { Version = mod.ApplicationNumber };
                    await RestoreChatShader(appliedChatShader);
                }
                throw;
            }
        }
        finally { changingChatShader = false; }

        void Check(Mod mod)
        {
            token.ThrowIfCancellationRequested();
            if (closed || document.IsClosed || !document.IsAnalysisRunning || !active() ||
                !ReferenceEquals(document.ModManager.ActiveMod, mod) ||
                document.ShaderDebugController?.SessionState == ShaderDebugSessionState.Active)
                throw new InvalidOperationException("当前 PIX 捕获、回放或调试状态已变化。");
        }
    }

    private async Task UpdateWorkspaceShader(PixExportReceipt receipt, CancellationToken token)
    {
        if (changingChatShader || appliedChatShader is not { } prior || !WorkspaceShaderOwned(prior))
            throw new InvalidOperationException("回放中的着色器版本或编辑缓冲区已变化。");
        changingChatShader = true;
        try
        {
            string hash = await ShaderWorkspaceCaptureHash(document.FullPath, token);
            var candidate = await PixExportStore.Verify(receipt.JobId, hash, token);
            var origin = candidate.Source;
            if (!WorkspaceShaderOwned(prior) || candidate.Kind != "shader-candidate" || origin.ParentJobId == null ||
                origin.InterfaceMatches != true || origin.GlobalId != prior.Event || origin.ReplayModId != prior.Mod.Id ||
                origin.ReplayVersion != prior.Version || origin.OriginalShaderSha256 != ChatStore.Hash(prior.OriginalBytecode) ||
                origin.Slot != TextureBrowser.SlotName(prior.Binding.ReferencePoint.EngineSlot) ||
                origin.ResourceId != prior.Binding.Resource.EngineId.ToString(CultureInfo.InvariantCulture))
                throw new InvalidOperationException("候选与当前生效的着色器及回放版本不匹配。");
            var draft = await PixExportStore.Verify(origin.ParentJobId, hash, token);
            if (draft.Kind != "shader-draft" || draft.Source != origin with { ParentJobId = null, InterfaceMatches = null })
                throw new InvalidDataException("候选与当前草稿不匹配。");
            var bytes = await ReadArtifact(candidate, token);
            string source = new System.Text.UTF8Encoding(false, true).GetString(await ReadArtifact(draft, token));
            if (!WorkspaceShaderOwned(prior)) throw new InvalidOperationException("验证候选时回放已变化。");
            var next = prior with { Job = candidate.JobId, CandidateSource = source, CandidateBytecode = bytes };
            try
            {
                await ApplyNative(next, source);
                await VerifyWorkspaceShader(next, bytes);
                appliedChatShader = next with { Version = prior.Mod.ApplicationNumber };
            }
            catch
            {
                if (!closed && !document.IsClosed && ReferenceEquals(prior.Mod, document.ModManager.ActiveMod) &&
                    next.Editor.TextData.ToString() == source)
                {
                    appliedChatShader = next with { Version = prior.Mod.ApplicationNumber };
                    await ApplyNative(prior, prior.CandidateSource);
                    await VerifyWorkspaceShader(prior, prior.CandidateBytecode);
                    appliedChatShader = prior with { Version = prior.Mod.ApplicationNumber };
                }
                throw;
            }
        }
        finally { changingChatShader = false; }
    }

    private bool WorkspaceShaderOwned(AppliedChatShader change) => !closed && !document.IsClosed && document.IsAnalysisRunning &&
        ReferenceEquals(change.Mod, document.ModManager.ActiveMod) && change.Version == change.Mod.ApplicationNumber &&
        !change.Mod.HasUnappliedChanges && change.Editor.TextData.ToString() == change.CandidateSource &&
        document.ShaderDebugController?.SessionState != ShaderDebugSessionState.Active;

    private async Task VerifyWorkspaceShader(AppliedChatShader change, byte[] expected)
    {
        var replay = await ReadShaderData(change.Event, change.Binding, change.Mod, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        if (change.Mod.AffectedEvents.Keys.Any(row => !change.AllowedRows.Contains((row.Item1, row.Item2))) ||
            replay.ShaderBlob is not { Length: > 0 } applied || !PixShaderWorkspaceCompiler.MatchesCode(expected, applied))
            throw new InvalidOperationException("PIX 回放中的实际指令或影响范围与已核验的候选不匹配。");
    }

    internal async Task RollbackChatShader(string job, Func<bool> active)
    {
        if (changingChatShader || appliedChatShader is not { } change || change.Job != job || !active() ||
            closed || document.IsClosed || !document.IsAnalysisRunning || !ReferenceEquals(document.ModManager.ActiveMod, change.Mod)
            || change.Mod.ApplicationNumber != change.Version || change.Mod.HasUnappliedChanges
            || change.Editor.TextData.ToString() != change.CandidateSource
            || document.ShaderDebugController?.SessionState == ShaderDebugSessionState.Active)
            throw new InvalidOperationException("当前 PIX 回放已变化，无法自动撤销此候选。");
        changingChatShader = true;
        try { await RestoreChatShader(change); }
        finally { changingChatShader = false; }
    }

    private async Task RestoreChatShader(AppliedChatShader change)
    {
        await ApplyNative(change, change.PreviousSource);
        var replay = await ReadShaderData(change.Event, change.Binding, change.Mod, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        if (replay.ShaderBlob is not { Length: > 0 } restored ||
            !PixShaderWorkspaceCompiler.MatchesCode(change.OriginalBytecode, restored))
            throw new InvalidOperationException("PIX 未能核实 Shader 已恢复到原始指令。");
        appliedChatShader = null;
    }

    private async Task ApplyNative(AppliedChatShader change, string source)
    {
        using (var pencil = change.Editor.GetPencil())
            pencil.Write(default, change.Editor.TextData.End, TextData.FromString(source));
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Applied(object? sender, EventArgs args) => applied.TrySetResult();
        change.Mod.Applied += Applied;
        try
        {
            var request = change.Mod.ModManager.ApplyMod(change.Mod);
            await request.Task.WaitAsync(TimeSpan.FromSeconds(25));
            if (request.Result.Failed || request.ErrorsDetected)
                throw new InvalidOperationException("PIX 原生回放应用失败。请查看 Shader 诊断。");
            await applied.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { change.Mod.Applied -= Applied; }
    }

    private static async Task<byte[]> ReadArtifact(PixExportReceipt receipt, CancellationToken token)
    {
        string path = Path.Combine(PixExportStore.Folder(receipt.JobId), receipt.FileName);
        var bytes = await File.ReadAllBytesAsync(path, token);
        if (ChatStore.Hash(bytes) != receipt.Sha256)
            throw new InvalidDataException("Shader 文件的哈希已变化。");
        return bytes;
    }
}
