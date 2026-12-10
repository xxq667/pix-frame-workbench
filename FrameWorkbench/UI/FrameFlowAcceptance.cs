using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;

namespace FrameWorkbench;

internal sealed record FlowCardReview(int Ordinal, string Conclusion, int EvidenceIndex, string VisibleText, string EvidenceQuote,
    string? BlockingReason = null);

internal sealed partial class EventNavigation
{
    private static string FlowRowHint(uint queue, int index, IEnumerable<FlowAction> actions)
    {
        var mapped = actions.FirstOrDefault(a => a.Queue == queue && a.ReplayGlobalId == index);
        return mapped == null ? $"队列 {queue} 的原生行 {index} 不在所选动作范围内。请从 actions 读取 index。" :
            $"队列 {queue} 的 Global ID {index} 对应原生行 {mapped.Index}。请使用 index={mapped.Index}。";
    }

    private static string ReviewDigest(FrameFlowDocument doc, string? capture, string revision) =>
        FrameFlowText.Hash(JsonSerializer.Serialize(new { capture, revision, doc.Modification, doc.ModId,
            doc.OutlineHash, doc.ReviewVersion, doc.Title, doc.Summary, doc.Outcome, doc.Stages, doc.Review, doc.CardReviews }, FrameFlowText.Json));

    private static bool RequiresInspection(FlowAction a) => a.Kind is "Draw" or "Dispatch" or "Indirect" or
        "Acceleration" or "Copy" or "Clear" or "Write" or "Present" || a.Kind == "Resolve" && FrameEvents.Api(a.Name) != "ResolveQueryData";

    // Only observed inventories can establish a descriptor-table UAV change.
    private static IEnumerable<(int First, int Last)> ObservedUavRegions(FrameFlowDraft draft, FrameFlowStage stage)
    {
        string? previous = null;
        int first = 0, last = 0;
        foreach (var (key, facts) in draft.Bindings.Where(p => p.Key.Queue == stage.Queue &&
                     p.Key.Index >= stage.First && p.Key.Index <= stage.Last).OrderBy(p => p.Key.Index))
        {
            var signature = string.Join("|", facts.Where(f => f.Binding.Position?.Binding.Contains("UAV") == true)
                .OrderBy(f => f.Binding.Slot).ThenBy(f => f.Resource)
                .Select(f => $"{f.Binding.Slot}/{(f.NativeObject == 0 ? f.Resource : f.NativeObject)}/{f.Binding.View}/{f.Binding.Bytes}"));
            if (signature != previous)
            {
                if (previous is { Length: > 0 }) yield return (first, last);
                first = key.Index;
                previous = signature;
            }
            last = key.Index;
        }
        if (previous is { Length: > 0 }) yield return (first, last);
    }

    private static bool HasFlowAnchor(FrameFlowDraft draft, uint queue, int index, string anchor)
    {
        if (string.IsNullOrWhiteSpace(anchor)) return false;
        if (draft.ShaderText.Any(s => s.Key.Queue == queue && s.Key.Index == index && s.Value.Code.Contains(anchor, StringComparison.Ordinal)))
            return true;
        var native = draft.Inventory.Actions.FirstOrDefault(a => a.Queue == queue && a.Index == index);
        return native != null && (anchor == FrameEvents.Api(native.Name) || anchor == native.Name ||
            (draft.Bindings.GetValueOrDefault((queue, index)) ?? []).Any(f => anchor == f.Binding.Format ||
                anchor == $"{f.Binding.Slot} #{f.Resource}"));
    }

    internal static bool ValidOutputPoint(FrameFlowTexture t)
    {
        if (t.Point is not { } p || p.Mip < 0 || p.Slice < 0 || p.Sample < 0 || p.Depth < 0 ||
            t.Binding.Role != "Output" || t.Channel != (t.Binding.Slot == "Depth" ? "depth" : "rgba")) return false;
        // PIX selects indices relative to the bound view. A slice-3 DSV has relative index zero.
        return (t.Binding.View ?? t.ReplayedView) is { } v && p.Mip < v.Mips && p.Slice < v.Slices &&
            p.Sample < v.Samples && p.Depth < (t.VolumeDepth ?? 1) &&
            (t.Binding.View == null || t.ReplayedView == null || t.Binding.View == t.ReplayedView);
    }

    private static bool SupportedOmission(FrameFlowDraft draft, FrameFlowOmission omission)
    {
        var fact = omission.Fact;
        if (RecordedWrite(draft, fact) || draft.PixelWrites.ContainsKey(fact)) return false;
        if (draft.History.TryGetValue(fact.Resource, out var history) &&
            history.Any(a => a.Id == fact.Global && a.Target.Context.Id == fact.Queue && a.Target.Index == fact.Index &&
                a.Slot == fact.Binding.Slot && a.Kind == UsageKind.Read) &&
            !history.Any(a => a.Id == fact.Global && a.Slot == fact.Binding.Slot && a.Kind != UsageKind.Read)) return true;
        if (fact.Binding.Position is not { Binding: "PIX_BINDING_RTV" } slot || omission.Anchor is not { Length: > 0 } anchor) return false;
        return draft.ShaderText.Values.Any(s => s.Queue == fact.Queue && s.Index == fact.Index && s.Stage == "PS" &&
            s.Kind == "IL" && OmitsRenderTarget(s.Code, slot.Index, anchor));
    }

    private static bool OmitsRenderTarget(string code, long slot, string anchor)
    {
        var section = Regex.Match(code, @"(?im)^; Output signature:\r?\n;\r?\n; Name[^\n]*SysValue[^\n]*\n; [- ]+\r?\n(?<rows>(?:; [^\r\n]+\r?\n)+);\r?$");
        if (!section.Success || !section.Value.Contains(anchor, StringComparison.Ordinal)) return false;
        // Dual-source blending can route two semantic indices to a single RTV.
        // Prove absence only when neither the semantic index nor the register is the bound slot.
        var signatures = Regex.Matches(section.Groups["rows"].Value, @"(?im)^;\s+SV_Target\s+(\d+)\s+[xyzw]+\s+(\d+)\s+TARGET\b");
        return signatures.Count > 0 && signatures.All(m => long.Parse(m.Groups[1].Value) != slot && long.Parse(m.Groups[2].Value) != slot);
    }

    private static bool NoLaterReader(FrameFlowDraft draft, PassFact fact) => RecordedWrite(draft, fact) &&
        draft.History[fact.Resource].All(a => a.Kind is not (UsageKind.Read or UsageKind.ReadWrite) ||
            a.Target.Context.Id == fact.Queue && a.Target.Index <= fact.Index);

    private static bool WriteAt(FrameFlowDraft draft, PassFact fact, Usage usage)
    {
        if (usage.Id != fact.Global || usage.Target.Context.Id != fact.Queue || usage.Target.Index != fact.Index ||
            usage.Kind is not (UsageKind.Write or UsageKind.ReadWrite or UsageKind.Clear)) return false;
        if (usage.Slot == fact.Binding.Slot) return true;
        // PIX can report a Clear against the resource with no slot. Its native API names the exact target.
        return usage.Kind == UsageKind.Clear && draft.Inventory.Actions.Any(a => a.Queue == fact.Queue &&
            a.Index == fact.Index && a.Kind == "Clear" && IsFlowBinding(a, fact));
    }

    private static bool RecordedWrite(FrameFlowDraft draft, PassFact fact) =>
        draft.History.TryGetValue(fact.Resource, out var history) && history.Any(a => WriteAt(draft, fact, a));

    private static string? ObservedOutput(FrameFlowDraft draft, PassFact fact)
    {
        if (fact.Binding.Slot == "Depth" && draft.History.TryGetValue(fact.Resource, out var history) &&
            history.Any(u => u.Id == fact.Global && u.Target.Context.Id == fact.Queue && u.Target.Index == fact.Index &&
                u.Slot == "Depth" && u.Kind == UsageKind.Read))
            return "深度绑定快照 · 原生历史记录了深度读取";
        if (fact.Binding.Position is not { Binding: "PIX_BINDING_RTV" } slot) return null;
        return draft.ShaderText.Values.Any(s => s.Queue == fact.Queue && s.Index == fact.Index && s.Stage == "PS" &&
            s.Kind == "IL" && Regex.IsMatch(s.Code, $@"(?im)^;\s+SV_Target\s+{slot.Index}\s+[xyzw]+\s+\d+\s+TARGET\s+\w+\s+[xyzw]+\s*$"))
            ? "颜色绑定快照 · Shader 声明了该输出，像素写入待核实" : null;
    }

    // Pixel history establishes a write to the sampled subresource. Checking for
    // intervening writes to the whole view still requires resource history.
    private sealed record FlowPixelWrite(PassFact Fact, PixTexturePoint Point, string Before, string After);

    private static bool RememberPixelWrite(FrameFlowDraft draft, PassFact fact, PixTexturePoint point, PixelModificationRecord[] rows)
    {
        if (fact.Binding.View is not { Mips: 1, Slices: 1, Samples: 1 } v || fact.Binding.Role != "Output" ||
            point is not { Mip: 0, Slice: 0, Sample: 0, Depth: 0 }) return false;
        foreach (var r in rows)
        {
            if (r.GpuId != fact.Global || r.EngineContext != fact.Queue || r.TimelineIndex != fact.Index ||
                r.X != (ulong)point.X || r.Y != point.Y || r.Z != 0 || r.Sample != 0 || r.mipLevel != v.Mip || r.Slice != v.Slice ||
                r.KillReason != PixPixelKillReason.PIX_PIXEL_KILL_REASON_NONE ||
                r.ModType is not (PixelModType.PIX_PIXEL_MODIFICATION_TYPE_DRAW or PixelModType.PIX_PIXEL_MODIFICATION_TYPE_COPY or
                    PixelModType.PIX_PIXEL_MODIFICATION_TYPE_CLEAR or PixelModType.PIX_PIXEL_MODIFICATION_TYPE_RESOLVE) ||
                r.Before.hi == r.After.hi && r.Before.lo == r.After.lo ||
                fact.Binding.Position != new SlotPosition(r.Slot.Binding.ToString(), r.Slot.Stage.Type.ToString(),
                    (long)r.Slot.Space, (long)r.Slot.Index)) continue;
            return draft.PixelWrites.TryAdd(fact, new(fact, point, $"{r.Before.hi:X16}{r.Before.lo:X16}", $"{r.After.hi:X16}{r.After.lo:X16}"));
        }
        return false;
    }

    private async Task<Usage[]?> FlowHistory(FrameFlowDraft draft, ulong resource, CancellationToken token,
        FlowValidation? validation = null)
    {
        if (draft.History.TryGetValue(resource, out var retained)) return retained;
        if (validation?.UnavailableHistories.Contains(resource) == true) return null;
        var records = await ReadHistoryRecords(resource, token, frameFlow: validation == null);
        if (records == null || FlowUsage(records) is not { } history)
        {
            validation?.UnavailableHistories.Add(resource);
            return null;
        }
        draft.History[resource] = history;
        return history;
    }

    private static async Task<bool> SoundFlowMedia(FrameFlowTexture image, CancellationToken token, string? directory = null)
    {
        if (image.Sha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit)) return false;
        try
        {
            var bytes = await ReadVerifiedFlowMedia(MediaFile(hash, directory), hash, token);
            if (bytes == null) return false;
            using var stream = new MemoryStream(bytes, writable: false);
            var bitmap = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            return bitmap.Frames.Count == 1 && bitmap.Frames[0].PixelWidth > 0 && bitmap.Frames[0].PixelHeight > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or
            FormatException or ArgumentException or System.Runtime.InteropServices.COMException) { return false; }
    }

    private async Task AttachOutputPreviews(FrameFlowStage[] stages, FrameFlowDraft draft,
        List<FrameFlowReview> issues, FlowValidation validation, CancellationToken token)
    {
        var verifiedMedia = new Dictionary<string, bool>();
        for (int n = 0; n < stages.Length; n++)
        {
            var stage = stages[n];
            var declaredOutputs = stage.Algorithm?.Outputs.ToArray();
            var pictures = stage.Textures.ToList();
            var previewRows = (stage.Algorithm?.Outputs ?? []).Select(o => o.Fact.Index)
                .Concat((stage.Proofs ?? []).Where(RequiresInspection).Select(a => a.Index))
                .Concat(pictures.Select(t => t.Fact.Index)).ToHashSet();
            var indices = (stage.Steps ?? []).Select(s => s.Action.Index).Concat(previewRows).ToHashSet();
            foreach (var action in draft.Inventory.Actions.Where(a => a.Queue == stage.Queue && indices.Contains(a.Index)))
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                token.ThrowIfCancellationRequested();
                if (action.ReplayGlobalId is not uint id) continue;
                validation.Step($"阶段 {n + 1}/{stages.Length} · 队列 {action.Queue} · Global ID {id}");
                PipelineItem[]? items = null;
                async Task<PipelineItem[]> Bindings()
                {
                    if (items != null) return items;
                    if (!FlowReplayReady) return [];
                    var answer = await TryFlowReplay(ct =>
                        GpuResourceManager.GetInstance(document).GetPipelineResourcesAsync(id).WaitAsync(ct), token);
                    return items = answer?.Hr.Succeeded == true ? answer.Items.Where(i => i.Resource != null &&
                        i.ReferencePoint.EngineRecord.Bound != 0 && i.ReferencePoint.EngineRecord.Hr >= 0).ToArray() : [];
                }
                if (!draft.Bindings.TryGetValue((action.Queue, action.Index), out var facts) || facts.Length == 0)
                {
                    var inventory = await Bindings();
                    if (inventory.Length == 0) continue;
                    facts = RememberFlowBindings(draft, new(QueueContext(), action.Index, id), id, inventory);
                    await SaveFlowCheckpoint(draft, token);
                }
                if (declaredOutputs != null && FlowReplayReady)
                    foreach (var (i, output) in declaredOutputs.Index().Where(p => p.Item.Fact.Index == action.Index &&
                                 p.Item.Fact.Binding.Kind == "Buffer"))
                    {
                        await FlowHistory(draft, output.Fact.Resource, token, validation);
                        if (!RecordedWrite(draft, output.Fact)) continue;
                        if (!draft.BufferSamples.TryGetValue(output.Fact, out var sample))
                        {
                            var native = (await Bindings()).FirstOrDefault(item => item.Resource?.EngineId == output.Fact.Resource &&
                                output.Fact.Binding.Matches(item));
                            if (native == null) continue;
                            try
                            {
                                var data = await TryFlowReplay(ct => ReadBuffer(id, native, ct), token);
                                if (data == null) continue;
                                sample = Convert.ToHexString(data.AsSpan(0, Math.Min(32, data.Length)));
                                if (sample.Length == 0) continue;
                                draft.BufferSamples[output.Fact] = sample;
                                await SaveFlowCheckpoint(draft, token);
                            }
                            catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException)
                            { continue; }
                        }
                        declaredOutputs[i] = output with { SampleHex = sample };
                    }
                foreach (var fact in facts.Where(f => f.Binding is { Kind: "Texture", Role: "Output" }))
                {
                    if (action.Kind != "Present" && FlowReplayReady)
                        await FlowHistory(draft, fact.Resource, token, validation);
                    // Resource history is checked for every output. An automatic pixel-history fallback
                    // is useful for the stage's explicit evidence and deliverables.
                    if (previewRows.Contains(action.Index) && action.Kind == "Draw" && FlowReplayReady && !RecordedWrite(draft, fact) &&
                        !draft.PixelWrites.ContainsKey(fact) && fact.Binding.View is { Mips: 1, Slices: 1, Samples: 1 } &&
                        draft.ProbedPixels.Add(fact))
                    {
                        try
                        {
                            var native = (await Bindings()).FirstOrDefault(i => i.Resource?.EngineId == fact.Resource && fact.Binding.Matches(i));
                            if (native != null)
                            {
                                var point = new PixTexturePoint(0, 0, 0, 0, (int)(fact.Binding.Width / 2), (int)(fact.Binding.Height / 2));
                                validation.Step($"阶段 {n + 1}/{stages.Length} · Global ID {id} · {fact.Binding.Slot} 像素历史");
                                var records = await TryFlowReplay(async ct => (await ReadPixelHistory(id, native, point, ct)).Records, token);
                                if (records == null) draft.ProbedPixels.Remove(fact);
                                else if (RememberPixelWrite(draft, fact, point, records)) await SaveFlowCheckpoint(draft, token);
                            }
                        }
                        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or TimeoutException)
                        { System.Diagnostics.Trace.TraceInformation("PIX pixel history: {0}", e.Message); }
                        catch (OperationCanceledException) { draft.ProbedPixels.Remove(fact); throw; }
                    }
                    if ((stage.Algorithm?.Omissions ?? []).Any(o => Same(o.Fact, fact) && SupportedOmission(draft, o)) &&
                        ObservedOutput(draft, fact) == null) continue;
                    string? observation = null;
                    if (action.Kind != "Present" && !RecordedWrite(draft, fact) && !draft.PixelWrites.ContainsKey(fact))
                    {
                        observation = ObservedOutput(draft, fact);
                        if (observation == null || fact.Binding.Slot != "Depth")
                            issues.Add(new(action.Queue, action.Index, "output-write", $"{fact.Binding.Slot} 的实际写入待核实。",
                                "检查本事件的写入历史，或引用该输出未参与写入的证据。", fact.Resource.ToString(), fact.Binding.Slot, fact.Binding.View));
                        if (observation == null)
                        {
                            for (int i = 0; i < pictures.Count; i++)
                                if (Same(pictures[i].Fact, fact)) pictures[i] = pictures[i] with { Presentation = "detail" };
                            continue;
                        }
                    }
                    var old = pictures.FindIndex(t => Same(t.Fact, fact) && ValidOutputPoint(t));
                    if (old >= 0 && await VerifyMedia(pictures[old]))
                    {
                        pictures[old] = pictures[old] with { Presentation = "primary", Observation = observation };
                        continue;
                    }
                    try
                    {
                        var image = draft.Media.Values.FirstOrDefault(t => Same(t.Fact, fact) && ValidOutputPoint(t));
                        if (image == null || !await VerifyMedia(image))
                        {
                            var match = (await Bindings()).FirstOrDefault(i => i.Resource?.EngineId == fact.Resource && fact.Binding.Matches(i));
                            if (match == null) throw new InvalidOperationException("当前回放缺少匹配绑定");
                            var point = new PixTexturePoint(0, 0, 0, 0, 0, 0);
                            var view = await TryFlowReplay(ct => ReadTexture(id, match, point, ct), token)
                                ?? throw new InvalidOperationException("PIX 纹理回放超时");
                            string channel = fact.Binding.Slot == "Depth" ? "depth" : "rgba";
                            var bitmap = TextureBrowser.TextureReplay.RenderEvidence(view, 1200, 1200, channel, "auto", out var mapping)
                                ?? throw new InvalidOperationException("PIX 无法生成该格式的预览");
                            var evidence = await SaveFlowMedia(draft, new(QueueContext(), action.Index, id), id, match,
                                point, channel, "auto", mapping, view.SelectedSliceDesc.width, view.SelectedSliceDesc.height,
                                ChatAnnotation.Encode(bitmap), ReadFlowTextureView(view, match), token, FlowVolumeDepth(match, view, point.Mip));
                            image = draft.Media[evidence];
                        }
                        int replace = old >= 0 ? old : pictures.FindIndex(t => Same(t.Fact, fact) && t.Channel == image.Channel &&
                            t.Point == image.Point);
                        var authored = replace >= 0 ? pictures[replace] : null;
                        image = image with { Presentation = "primary", Observation = observation, Label = authored?.Label, Description = authored?.Description,
                            Channels = authored?.Channels, Before = authored?.Before };
                        if (replace >= 0) pictures[replace] = image; else pictures.Add(image);
                    }
                    catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
                    {
                        issues.Add(new(action.Queue, action.Index, "output-capture", $"{fact.Binding.Slot} · {e.Message}",
                            "在同一原生事件检查绑定及子资源后重新取证。", fact.Resource.ToString(), fact.Binding.Slot, fact.Binding.View));
                    }
                }
                EngineContext QueueContext() => document.GetEngineContextById(action.Queue);
            }
            stages[n] = stage with { Textures = pictures.ToArray(), Algorithm = stage.Algorithm == null ? null :
                stage.Algorithm with { Outputs = declaredOutputs! } };
            validation.CompletedStages = n + 1;
            validation.Step($"已检查 {n + 1}/{stages.Length} 个阶段。");
        }

        async Task<bool> VerifyMedia(FrameFlowTexture image)
        {
            if (image.Sha256 is not { } hash) return false;
            if (verifiedMedia.TryGetValue(hash, out bool verified)) return verified;
            return verifiedMedia[hash] = await SoundFlowMedia(image, token);
        }
    }

    private static async Task<T?> TryFlowReplay<T>(Func<CancellationToken, Task<T>> read, CancellationToken token)
        where T : class?
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        request.CancelAfter(TimeSpan.FromSeconds(20));
        try { return await read(request.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && request.IsCancellationRequested) { return default; }
    }

    private JsonNode ReadVisibleFlowCards(FrameFlowDraft draft, int offset, int count, uint? queue)
    {
        var doc = draft.Validated ?? throw new ArgumentException("请先校验草稿。");
        var rows = doc.Stages.Index().Where(p => queue == null || p.Item.Queue == queue).ToArray();
        var page = rows.Skip(offset).Take(count).Select(p =>
        {
            var (ordinal, stage) = p;
            var media = doc.Presentation.Media(stage);
            draft.ReadCards.Add(ordinal);
            return new { ordinal, stage.Queue, stage.First, stage.Last, stage.Title,
                summary = FrameFlowPresentation.Description(stage), stage.Steps, stage.Algorithm, stage.Inputs,
                findings = doc.Review?.Where(r => r.Queue == stage.Queue && r.Index >= stage.First && r.Index <= stage.Last),
                comparisons = stage.Comparisons?.Select(c => new { comparison = c, samples = draft.Texels.Where(t => t.Fact.Queue == stage.Queue &&
                    (t.Fact.Index == c.Index && t.Fact.Resource.ToString() == c.ResourceId && t.Fact.Binding.Slot == c.Slot ||
                     t.Fact.Index == c.SourceIndex && t.Fact.Resource.ToString() == c.SourceResourceId && t.Fact.Binding.Slot == c.SourceSlot)) }),
                primary = media.Main.Select(t => new { t.Fact.Index, t.Fact.Global, t.Fact.Resource, t.Binding.Slot,
                    t.Point, t.Name, t.Description, t.Channels, t.Observation, t.Sha256 }),
                details = media.More.Select(t => t.Name), evidence = doc.Presentation.EvidenceActions(stage).Select(a => a.Index) };
        }).ToArray();
        return JsonSerializer.SerializeToNode(new { revisionId = draft.Revision, section = "cards", offset,
            total = rows.Length, nextOffset = offset + page.Length < rows.Length ? (int?)(offset + page.Length) : null,
            items = page, previewSection = "card-media" }, FrameFlowText.Json)!;
    }

    private static IEnumerable<FrameFlowTexture> VisibleImages(FrameFlowDocument doc, FrameFlowStage stage)
    {
        var main = doc.Presentation.Media(stage).Main.AsEnumerable();
        if (doc.Presentation.Transformation(doc, stage) is { } comparison) main = main.Prepend(comparison.Input);
        return main.SelectMany(t => t.Before is { } before ? new[] { before, t } : [t]).Distinct();
    }

    private async Task<JsonNode> ReadCardMedia(FrameFlowDraft draft, int offset, int count, uint? queue,
        Action<byte[]>? deliver, CancellationToken token)
    {
        var doc = draft.Validated ?? throw new ArgumentException("请先校验草稿。");
        var all = doc.Stages.Index().Where(p => queue == null || p.Item.Queue == queue)
            .SelectMany(p => VisibleImages(doc, p.Item).Select(image => (Ordinal: p.Index, Image: image))).ToArray();
        var page = all.Skip(offset).Take(Math.Min(6, count)).ToArray();
        if (page.Length > 0)
        {
            if (deliver == null) throw new InvalidOperationException("逐图审阅需要支持图片输入的模型。");
            const int width = 336, height = 210;
            int columns = Math.Min(2, page.Length);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
                foreach (var (n, row) in page.Index())
                {
                    var file = MediaFile(row.Image.Sha256!);
                    var bytes = await File.ReadAllBytesAsync(file, token);
                    if (ChatStore.Hash(bytes) != row.Image.Sha256) throw new IOException("逐图审阅时发现纹理文件已变化。");
                    var source = ChatAnnotation.Decode(bytes);
                    double scale = Math.Min((width - 4d) / source.PixelWidth, (height - 4d) / source.PixelHeight);
                    double w = source.PixelWidth * scale, h = source.PixelHeight * scale;
                    dc.DrawImage(source, new Rect((n % columns) * width + (width - w) / 2,
                        (n / columns) * height + (height - h) / 2, w, h));
                }
            var sheet = new RenderTargetBitmap(columns * width, ((page.Length + columns - 1) / columns) * height, 96, 96, PixelFormats.Pbgra32);
            sheet.Render(visual);
            if (!ReferenceEquals(doc, draft.Validated)) throw new InvalidOperationException("卡片修订已变化。");
            deliver(ChatAnnotation.Encode(sheet));
            foreach (var row in page) draft.ReadImages.Add((row.Ordinal, row.Image.Sha256!));
        }
        return JsonSerializer.SerializeToNode(new { revisionId = draft.Revision, offset, total = all.Length,
            nextOffset = offset + page.Length < all.Length ? (int?)(offset + page.Length) : null,
            layout = "row-major", items = page.Select(r => new { r.Ordinal, r.Image.Fact.Queue, r.Image.Fact.Index,
                r.Image.Binding.Slot, r.Image.Point, r.Image.Name, r.Image.Description, r.Image.Channels, r.Image.Sha256 }) }, FrameFlowText.Json)!;
    }

    private async Task<JsonNode> ReviewFlowCards(FrameFlowDraft draft, string? revision, JsonArray decisions, CancellationToken token)
    {
        if (revision == null || draft.Revision != revision || draft.Validated is not { } doc ||
            doc.ReviewVersion != FrameFlowDocument.CurrentReviewVersion || doc.Review == null || doc.Review.Any(r => r.Blocking))
            throw new ArgumentException("请先完成当前版本的机器验收并阅读 cards。");
        var parsed = decisions.Deserialize<FlowCardReview[]>(FrameFlowText.Json) ?? [];
        foreach (var row in parsed) ValidateVisibleReview(draft, doc, row);
        var rejected = parsed.Where(r => !string.IsNullOrWhiteSpace(r.BlockingReason)).Select(r => new FrameFlowReview(
            doc.Stages[r.Ordinal].Queue, r.EvidenceIndex, "visible-purpose", RequiredText(r.BlockingReason, 900),
            "补证并修订可见说明，复核上下游。")).ToArray();
        if (rejected.Length > 0)
        {
            draft.CardReviews.Clear();
            draft.Validated = doc with { AnalysisComplete = false, Review = [..doc.Review!, ..rejected], CardReviews = null, ReviewDigest = null };
            await SaveFlowCheckpoint(draft, token);
            PreviewFlowDraft(draft);
            return JsonSerializer.SerializeToNode(new { state = "needs_review", revisionId = revision, review = rejected }, FrameFlowText.Json)!;
        }
        foreach (var row in parsed) draft.CardReviews[row.Ordinal] = row;
        bool ready = AllVisibleCardsReviewed(doc, draft.CardReviews.Values);
        draft.Validated = doc with { AnalysisComplete = ready, CardReviews = draft.CardReviews.Values.OrderBy(r => r.Ordinal).ToArray() };
        draft.Validated = draft.Validated with { ReviewDigest = ReviewDigest(draft.Validated, draft.CaptureHash, revision) };
        await SaveFlowCheckpoint(draft, token);
        return JsonSerializer.SerializeToNode(new { revisionId = revision, analysisComplete = ready,
            reviewed = draft.CardReviews.Count, total = doc.Stages.Length, next = ready ? "publish" : "cards" }, FrameFlowText.Json)!;
    }

    private static bool AllVisibleCardsReviewed(FrameFlowDocument doc, IEnumerable<FlowCardReview> receipts)
    {
        var ordinals = receipts.Select(r => r.Ordinal).ToHashSet();
        return doc.Stages.Index().All(p => doc.Presentation.IsAuxiliary(p.Item) || ordinals.Contains(p.Index));
    }

    private static void ValidateVisibleReview(FrameFlowDraft draft, FrameFlowDocument doc, FlowCardReview row)
    {
        if (row == null || row.Ordinal < 0 || row.Ordinal >= doc.Stages.Length || !draft.ReadCards.Contains(row.Ordinal))
            throw new ArgumentException("逐卡审阅必须对应当前修订已经读取的卡片。");
        var stage = doc.Stages[row.Ordinal];
        if (VisibleImages(doc, stage).Any(t => t.Sha256 == null || !draft.ReadImages.Contains((row.Ordinal, t.Sha256))))
            throw new ArgumentException("请分页阅读 card-media 中这张卡片的实际预览后提交审阅。");
        if (!(stage.Steps ?? []).Any(s => s.Action.Index == row.EvidenceIndex) &&
            !doc.Presentation.EvidenceActions(stage).Any(a => a.Index == row.EvidenceIndex))
            throw new ArgumentException("请引用该卡片上的原生证据行。");
        RequiredText(row.Conclusion, 900);
        var quote = RequiredText(row.VisibleText, 320);
        var processEvents = FrameFlowPresentation.ProcessEdges(stage).SelectMany(e => new[] { e.Producer.Index, e.Consumer.Index }).ToHashSet();
        var visible = new[] { stage.Title, FrameFlowPresentation.Description(stage) }
            .Concat((stage.Steps ?? []).Where(s => processEvents.Contains(s.Action.Index)).Select(s => s.Title))
            .Concat(VisibleImages(doc, stage).SelectMany(t => new[] { t.Name, t.Description ?? "" }));
        if (!visible.Any(v => v.Contains(quote, StringComparison.Ordinal)) ||
            !HasFlowAnchor(draft, stage.Queue, row.EvidenceIndex, RequiredText(row.EvidenceQuote, 320)))
            throw new ArgumentException("逐卡结论必须引用该卡片可见文字和定位事件的原生 API、格式、槽位与资源或 Shader 原文。");
    }

    private async Task<FrameFlowReview[]> VerifyForPublication(FrameFlowDraft draft, FrameFlowDocument doc, CancellationToken token)
    {
        var issues = (doc.Review ?? []).Where(r => r.Blocking).ToList();
        if (doc.ReviewVersion != FrameFlowDocument.CurrentReviewVersion || !IsRestorable(doc, draft.Inventory) ||
            doc.Review == null || draft.Proposal == null)
        {
            issues.Add(new(0, 0, "revision", "该版本需要重新校验。", "重新提交当前提案。"));
            return issues.ToArray();
        }
        if (!doc.AnalysisComplete || !AllVisibleCardsReviewed(doc, draft.CardReviews.Values) ||
            draft.Revision == null || doc.ReviewDigest != ReviewDigest(doc, draft.CaptureHash, draft.Revision))
            issues.Add(new(0, 0, "visible-review", "当前修订尚未完成逐卡审阅。", "先解决 review，再阅读 cards 并提交 cardReviews。"));
        var observed = ReviewStages(doc, draft).Concat(CoverageReview(doc)).ToList();
        var verified = await ValidateFlowLinks(draft, draft.Proposal!.Links ?? [], doc.Stages, token, observed);
        var refreshed = ClassifyFlowReview(doc, draft, observed);
        issues.AddRange(refreshed.Where(r => r.Blocking));
        if (refreshed.Any(r => !r.Blocking && !doc.Review!.Contains(r)))
            issues.Add(new(0, 0, "visible-review", "出现尚未在卡片上审阅的局部缺口。", "重新校验并审阅当前卡片。"));
        if (!verified.ToHashSet().SetEquals(doc.Stages.SelectMany(s => s.Inputs)))
            issues.Add(new(0, 0, "changed-links", "图中的资源连线与当前核验结果不同。", "重新校验本修订的资源版本。"));
        foreach (var image in doc.Stages.SelectMany(s => s.Textures).SelectMany(t =>
                     t.Before is { } before ? new[] { t, before } : [t]).Distinct())
            if (ExactFlowLocation(image.Fact) == null || !draft.Media.Values.Any(t => Same(t.Fact, image.Fact) &&
                    t.Sha256 == image.Sha256 && t.Point == image.Point && t.Channel == image.Channel && t.Mapping == image.Mapping) ||
                !await SoundFlowMedia(image, token))
                issues.Add(new(image.Fact.Queue, image.Fact.Index, "media-file", "纹理证据文件或事件锚点失效。",
                    "重新取证并校验该卡片。", image.Fact.Resource.ToString()));
        return issues.Distinct().ToArray();
    }
}
