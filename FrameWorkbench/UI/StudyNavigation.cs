using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    private Task<StudyJournal>? studyOriginal;
    private StudyJournal? studyModified;
    private readonly Dictionary<string, ChannelSurface> studySurfaces = [];
    private readonly Queue<string> studyOrder = [];
    private long studyBytes;
    private FrameFlowDocument? studySource;
    private EffectIndex? studyIndex;
    internal event Action<StudyPlace>? AnalyzeRequested;
    internal event Action<StudyPlace, string>? StudyQuestionRequested;
    internal event Action? StudyOutputRequested;
    internal event Action? StudyReset;
    internal void ResetStudy() => ClearStudyReplay(true);
    internal event Action? StudyDiagramChanged;
    internal FrameFlowDocument? StudyDocument => flowDocument is { } doc && IsCurrentFlow(doc) ? doc : null;
    internal EffectIndex Studies
    {
        get
        {
            var doc = StudyDocument;
            if (studyIndex == null || !ReferenceEquals(studySource, doc))
                studyIndex = new EffectIndex(studySource = doc);
            return studyIndex;
        }
    }
    internal (int, int?) StudyBank => FlowBank();
    internal bool StudyActive => !closed && !document.IsClosed && FlowDocumentActive;
    internal bool CurrentStudy(StudyJournal journal) => StudyActive && (FlowBank().Number == 0
        ? studyOriginal?.IsCompletedSuccessfully == true && journal == studyOriginal.Result
        : journal == studyModified && FlowBank() == (modification, modificationId));

    internal async Task<StudyJournal> StudyAsync(CancellationToken token)
    {
        var bank = FlowBank();
        if (!StudyActive) throw new OperationCanceledException();
        if (bank.Number != 0)
        {
            if (bank != (modification, modificationId)) throw new InvalidOperationException("回放正在切换，请稍后重试。");
            return studyModified ??= new StudyJournal(null);
        }
        if (studyOriginal == null || studyOriginal.IsFaulted || studyOriginal.IsCanceled)
            studyOriginal = Load();
        var result = await studyOriginal.WaitAsync(token);
        if (!CurrentStudy(result) || bank != FlowBank()) throw new OperationCanceledException();
        return result;

        async Task<StudyJournal> Load()
        {
            var lifetime = flowLifetime.Token;
            string? hash = await CaptureDigest(lifetime);
            return await Task.Run(() => new StudyJournal(hash), lifetime);
        }
    }

    private void ClearStudyReplay(bool changed)
    {
        researchIL.Clear();
        studySurfaces.Clear();
        studyOrder.Clear();
        studyBytes = 0;
        if (changed) studyModified = null;
        StudyReset?.Invoke();
    }

    internal StudyPlace StudyEvent(uint id)
    {
        var point = Resolve(id) ?? throw new ArgumentException("找不到对应的 PIX 事件。");
        return new(point.Context.Id, point.Index, id, GetData(point.Context)?.GetEvent(point.Index)?.Name ?? $"GID {id}");
    }

    internal StudyPlace StudyTexture(uint id, PipelineItem item, PixTexturePoint? point = null)
    {
        if (item.Resource == null || !TextureBrowser.IsImage(item)) throw new ArgumentException("请选择已绑定的二维纹理。");
        var location = Resolve(id) ?? throw new ArgumentException("找不到纹理对应的原生事件。");
        return StudyPlace.At(DescribeFlowBinding(location, id, item), point);
    }

    internal StudyPlace? FromAction(FlowAction action, string title) =>
        (action.ReplayGlobalId ?? action.GlobalId) is uint global
            ? new(action.Queue, action.Index, global, title, Revision: flowDocument?.PublishedRevision) : null;

    private Location CheckStudyPlace(StudyPlace place)
    {
        if (!StudyActive) throw new OperationCanceledException();
        if (Resolve(place.Global) is not { } target || target.Index != place.Index || target.Context.Id != place.Queue ||
            place.Texture is { } f && (f.Queue != place.Queue || f.Index != place.Index || f.Global != place.Global))
            throw new InvalidOperationException("待定位 · 队列、事件行或 Global ID 不匹配。");
        return target;
    }

    private void CheckStudyRequest(StudyPlace place, (int, int?) bank, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bank != StudyBank || !FlowReplayReady) throw new OperationCanceledException();
        CheckStudyPlace(place);
    }

    internal void StudyGo(StudyPlace place)
    {
        var location = CheckStudyPlace(place);
        FollowEventRequested?.Invoke();
        GoTo(location);
        StudyOutputRequested?.Invoke();
    }

    internal void AnalyzeStudy(StudyPlace place)
    {
        CheckStudyPlace(place);
        AnalyzeRequested?.Invoke(place);
    }

    internal void ShowStudy(string? name = null, string? key = null)
    {
        if (!StudyActive) return;
        RequestFlowWindow();
        Flow.ShowTopics(name, key);
    }

    internal void AskStudy(StudyPlace place, string topic, StudyJournal journal, string? sample = null)
    {
        if (!CurrentStudy(journal)) return;
        var text = place.Question(topic, journal.Annotation(place));
        if (sample != null) text += "\n锁定像素 · " + sample;
        if (MessageBox.Show(text + "\n\n将问题和定位信息加入对话草稿？可继续编辑，发送前不会调用模型。", "询问 AI · 预览引用",
            MessageBoxButton.OKCancel, MessageBoxImage.Information) == MessageBoxResult.OK && CurrentStudy(journal))
            StudyQuestionRequested?.Invoke(place, text);
    }

    internal event Action<StudyPlace, string?, string[]>? StudyShaderReady;

    internal async Task OpenStudyShader(StudyPlace place, CancellationToken token, string? topic = null, string? requestedStage = null)
    {
        var bank = StudyBank;
        CheckStudyPlace(place);
        if (!FlowReplayReady) throw new InvalidOperationException("请先在输出中开始 PIX 回放。");
        var stages = await ShaderWorkspaceStages(place.Global, token);
        CheckStudyRequest(place, bank, token);
        var specific = Studies.Representative(place).Texture?.Binding.Position?.Stage.Replace("PIX_PIPELINE_STAGE_", "");
        if (requestedStage != null && !stages.Contains(requestedStage)) throw new InvalidOperationException("该事件没有此着色器阶段。");
        var stage = requestedStage ?? new[] { specific, "PS", "CS", "VS" }.OfType<string>().FirstOrDefault(stages.Contains) ??
            stages.FirstOrDefault() ?? throw new InvalidOperationException("这个事件没有可读的 Shader。");
        var shader = await OpenShaderWorkspace(place.Global, stage, place.Queue, place.Index, token);
        CheckStudyRequest(place, bank, token);
        SelectShaderWorkspace(shader);
        StudyShaderReady?.Invoke(place, topic, stages);
    }

    internal async Task<PassFact[]> StudyBindings(StudyPlace place, CancellationToken token)
    {
        var bank = StudyBank;
        var location = CheckStudyPlace(place);
        if (!FlowReplayReady) throw new InvalidOperationException("仅预览 · 请在输出里开始 PIX 回放以读取纹理原值。");
        var items = await ShaderWorkspaceBindings(place.Global, token);
        CheckStudyRequest(place, bank, token);
        var action = Studies.Step(place)?.Action;
        bool dispatch = action?.Kind == "Dispatch" || GetData(location.Context)?.GetEvent(location.Index)?.Name?.StartsWith("Dispatch", StringComparison.Ordinal) == true;
        return items.Where(i => TextureBrowser.IsImage(i) && (SampleBinding.IsInput(i) ||
                SampleBinding.IsOutput(i.ReferencePoint.EngineSlot.Binding)))
            .Select(i => DescribeFlowBinding(location, place.Global, i, action))
            .Where(f => IsFlowBinding(action, f) && (!dispatch || f.Binding.Position?.Stage != "PIX_PIPELINE_STAGE_OM")).Distinct()
            .OrderBy(f => f.Binding.Role == "Input").ThenBy(f => f.Binding.Position?.Binding switch
            {
                "PIX_BINDING_RTV" => 0, "PIX_BINDING_DEPTH" => 1, "PIX_BINDING_STENCIL" => 2, _ => 3
            }).ThenBy(f => f.Binding.Position?.Index).ToArray();
    }

    private async Task<(PipelineItem Item, PipelineItem[] Items)> ResolveStudyItem(StudyPlace place, CancellationToken token)
    {
        var bank = StudyBank;
        CheckStudyPlace(place);
        if (place.Texture is not { } fact || !FlowReplayReady) throw new InvalidOperationException("请先选择回放纹理。");
        var items = await ShaderWorkspaceBindings(place.Global, token);
        CheckStudyRequest(place, bank, token);
        var matches = items.Where(i => i.Resource.EngineId == fact.Resource && TextureBrowser.IsImage(i) && fact.Binding.Matches(i) &&
            (fact.NativeObject == 0 || i.ReferencePoint.EngineDesc.ApiRef == fact.NativeObject)).Take(2).ToArray();
        if (matches is not [var item]) throw new InvalidOperationException("待定位 · 该回放无法唯一确认原纹理视图。");
        return (item, items);
    }

    internal async Task<ChannelSurface> StudySurface(StudyPlace place, CancellationToken token)
    {
        if (!FlowReplayReady) throw new InvalidOperationException("请开始回放后读取原始数据。");
        var bank = StudyBank;
        CheckStudyRequest(place, bank, token);
        var f = place.Texture ?? throw new ArgumentException("请先选择纹理。");
        if (place.Point is not { Mip: 0, Slice: 0, Sample: 0, Depth: 0 } point ||
            f.Binding.View is { } v && v is not { Mips: 1, Slice: 0, Slices: 1, Samples: 1 })
            throw new ArgumentException("仅预览 · 当前 Mip、切片或样本无法唯一导出。请用 PIX 原生查看。");
        string key = $"{bank}/{place.TextureKey}";
        if (studySurfaces.TryGetValue(key, out var cached)) return cached;
        var (item, _) = await ResolveStudyItem(place, token);
        var texture = await ReadTexture(place.Global, item, point, token);
        CheckStudyRequest(place, bank, token);
        var range = f.Binding.View ?? ReadFlowTextureView(texture, item);
        var input = item.ReferencePoint.EngineDesc.Image;
        // Some UAV views of the depth pyramid omit the dimension enum. Require
        // both descriptors, the exact mip dimensions, and one visible plane.
        if (range == null || range.Mip != 0)
        {
            range = null;
            if (input is { Dimension: ImageDimension.IMAGE_DIMENSION_2D or ImageDimension.IMAGE_DIMENSION_UNKNOWN,
                    ViewDimension: ImageDimension.IMAGE_DIMENSION_2D or ImageDimension.IMAGE_DIMENSION_UNKNOWN,
                    Width: > 0, Height: > 0, Depth: 1, ViewDepth: 1, VisibleMipCount: 1,
                    VisibleArraySize: 1, FirstArraySlice: 0, MultisampleFragments: 1 } &&
                texture.GpuResourceDesc?.Image is { } resource && resource.Depth == 1 &&
                input.MostDetailedMip < input.MaxMipLevelCount && input.MostDetailedMip < 32 &&
                input.Width == resource.Width && input.Height == resource.Height &&
                resource.MostDetailedMip == input.MostDetailedMip && resource.MaxMipLevelCount == input.MaxMipLevelCount &&
                resource is { VisibleMipCount: 1, VisibleArraySize: 1, FirstArraySlice: 0 } &&
                Math.Max(1u, input.Width >> (int)input.MostDetailedMip) == f.Binding.Width &&
                Math.Max(1u, input.Height >> (int)input.MostDetailedMip) == f.Binding.Height)
                range = new(input.MostDetailedMip, 1, 0, 1, 1);
        }
        if (texture.Descriptor is not { VisibleMipCount: 1, VisibleArraySize: 1, FirstArraySlice: 0, SampleCount: <= 1 } ||
            range is not { Mips: 1, Slice: 0, Slices: 1, Samples: 1 } ||
            FlowVolumeDepth(item, texture, 0) != null)
            throw new ArgumentException("仅预览 · PIX 无法确认二维单采样视图，已保留原生查看。");
        var bytes = await SaveNativeTexture(texture, false, token);
        CheckStudyRequest(place, bank, token);
        // A combined D32/S8 attachment is exported by PIX as two distinct views.
        // Require the exact plane and its matching native file format.
        var expected = (f.Binding.Format, f.Binding.Position?.Binding) switch
        {
            ("D32_FLOAT_S8X24_UINT", "PIX_BINDING_DEPTH") => "D32_FLOAT",
            ("D32_FLOAT_S8X24_UINT", "PIX_BINDING_STENCIL") => "R8_UINT",
            _ => f.Binding.Format
        };
        var surface = new ChannelSurface(bytes, expected, f.Binding.Width, f.Binding.Height) { ResourceMip = range.Mip };
        if (studySurfaces.TryAdd(key, surface))
        {
            studyOrder.Enqueue(key);
            studyBytes += surface.ByteCount;
            while (studyBytes > 192L * 1024 * 1024 || studySurfaces.Count > 12)
                if (studySurfaces.Remove(studyOrder.Dequeue(), out var old)) studyBytes -= old.ByteCount;
        }
        return surface;
    }

    internal async Task<ImageSource?> StudyPreview(StudyPlace place, CancellationToken token)
    {
        if (StudyDocument is { } doc && Studies.Preview(place) is { } preview)
        {
            var image = (await ReadFlowPreview(doc, preview, token)).Image;
            token.ThrowIfCancellationRequested();
            return image != null && GrayStudyPreview(preview)
                ? TextureBrowser.TextureReplay.GrayChannel(image, "r") : image;
        }
        if (!FlowReplayReady || place.Texture == null) return null;
        var bank = StudyBank;
        var (item, _) = await ResolveStudyItem(place, token);
        var texture = await ReadTexture(place.Global, item, place.Point ?? new(0, 0, 0, 0, 0, 0), token);
        CheckStudyRequest(place, bank, token);
        return TextureBrowser.TextureReplay.RenderEvidence(texture, 480, 270,
            SingleChannel(place.Texture.Binding.Format) ? "r" : "rgba", "auto", out _);
    }

    private static bool SingleChannel(string format) => format.StartsWith("R8_", StringComparison.Ordinal) ||
        format.StartsWith("R16_", StringComparison.Ordinal) || format.StartsWith("R32_", StringComparison.Ordinal);
    internal static bool GrayStudyPreview(FrameFlowTexture preview) =>
        preview.Channel == "rgba" && SingleChannel(preview.Binding.Format);

    internal async Task<string?> StudySignature(StudyPlace place, CancellationToken token)
    {
        if (place.Texture is not { } texture || document.ModManager.ActiveMod is not { } mod || mod.ApplicationNumber != 0) return null;
        var bank = StudyBank;
        var (_, items) = await ResolveStudyItem(place, token);
        string stage = texture.Binding.Position?.Stage ?? "";
        if (stage is "PIX_PIPELINE_STAGE_OM" or "") stage = "PIX_PIPELINE_STAGE_PS";
        var shaders = items.Where(i => i.ReferencePoint.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_SHADER &&
            i.ReferencePoint.EngineSlot.Stage.Type.ToString() == stage).ToArray();
        if (shaders is not [var shader]) return null;
        var data = await ReadShaderData(place.Global, shader, mod, token);
        CheckStudyRequest(place, bank, token);
        if (data.ShaderBlob is not { Length: > 0 } blob) return null;
        var layout = items.Where(i => i.ReferencePoint.EngineSlot.Stage.Type.ToString() == stage ||
            SampleBinding.IsOutput(i.ReferencePoint.EngineSlot.Binding)).Select(i =>
            $"{i.ReferencePoint.EngineSlot.Stage.Type}:{i.ReferencePoint.EngineSlot.Binding}:{i.ReferencePoint.EngineSlot.Space}:" +
            $"{i.ReferencePoint.EngineSlot.Index}:{(TextureBrowser.IsImage(i) ? TextureBrowser.Format(i) : "")}").Order(StringComparer.Ordinal);
        return FrameFlowText.Hash(JsonSerializer.Serialize(new { Shader = ChatStore.Hash(blob), stage, layout,
            texture.Binding.Position, texture.Binding.Format, texture.Binding.Slot }));
    }

    internal async Task<(string Label, StudyPlace Place)[]> StudyNeighbours(StudyPlace place, CancellationToken token)
    {
        var bank = StudyBank;
        if (place.Texture is not { } f) return [];
        var entries = await ReadUsageHistory(f.Resource, token);
        CheckStudyRequest(place, bank, token);
        if (entries == null) return [];
        var same = entries.Where(e => e.Target.Context.Id == f.Queue).ToArray();
        var writes = same.Where(e => e.Target.Index < f.Index && e.Kind is UsageKind.Write or UsageKind.ReadWrite or UsageKind.Clear)
            .OrderByDescending(e => e.Target.Index).Take(1);
        var reads = same.Where(e => e.Target.Index > f.Index && e.Kind is UsageKind.Read or UsageKind.ReadWrite)
            .OrderBy(e => e.Target.Index).Take(3);
        var others = entries.Where(e => e.Target.Context.Id != f.Queue && e.Kind != UsageKind.Barrier).Take(2);
        return writes.Concat(reads).Concat(others).Select(e =>
        {
            var tag = e.Target.Context.Id != f.Queue ? "跨队列待核实" : e.Target.Index < f.Index ? "前写" : "后读";
            return ($"{tag} · Q{e.Target.Context.Id} · {e.Id} · {e.Slot}",
                new StudyPlace(e.Target.Context.Id, e.Target.Index, e.Id, e.Name));
        }).ToArray();
    }
}
