using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    private static PassFact DescribeFlowBinding(Location location, uint id, PipelineItem item, FlowAction? action = null)
    {
        var fact = new PassFact(location.Context.Id, location.Index, id, item.Resource.EngineId,
            FrameFlowText.Limit(TextureBrowser.Name(item), 160), SampleBinding.From(item), item.ReferencePoint.EngineDesc.ApiRef);
        return action?.Kind == "Clear" && fact.Binding.Position?.Binding == nameof(PixBufferBinding.PIX_BINDING_NONE) &&
            IsClearTarget(action.Name, fact) ? fact with { Binding = fact.Binding with { Role = "Output" } } : fact;
    }

    private PassFact[] RememberFlowBindings(FrameFlowDraft draft, Location location, uint id, PipelineItem[] items)
    {
        var action = draft.Inventory.Actions.FirstOrDefault(a => a.Queue == location.Context.Id && a.Index == location.Index);
        var facts = items.Where(i => i.Resource != null &&
                (SampleBinding.IsInput(i) || SampleBinding.IsOutput(i.ReferencePoint.EngineSlot.Binding) ||
                 action?.Kind == "Clear" && i.ReferencePoint.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_NONE))
            .Select(i => DescribeFlowBinding(location, id, i, action)).Where(f => IsFlowBinding(action, f)).Distinct().ToArray();
        if (action?.Kind == "Clear" && facts.Any(f => f.Binding.Position?.Binding != nameof(PixBufferBinding.PIX_BINDING_NONE)))
            facts = facts.Where(f => f.Binding.Position?.Binding != nameof(PixBufferBinding.PIX_BINDING_NONE)).ToArray();
        draft.Bindings[(location.Context.Id, location.Index)] = facts;
        return facts;
    }

    private static bool IsFlowBinding(FlowAction? action, PassFact fact)
    {
        var slot = fact.Binding.Position?.Binding;
        return action?.Kind switch
        {
            "Present" => slot == nameof(PixBufferBinding.PIX_BINDING_BACKBUFFER),
            "Copy" => slot is nameof(PixBufferBinding.PIX_BINDING_COPY_SRC) or nameof(PixBufferBinding.PIX_BINDING_COPY_DST),
            "Resolve" => slot is nameof(PixBufferBinding.PIX_BINDING_RESOLVE_SRC) or nameof(PixBufferBinding.PIX_BINDING_RESOLVE_DST),
            "Clear" => fact.Binding.Role == "Output" && IsClearTarget(action.Name, fact),
            "Discard" => false,
            "Dispatch" when !action.Name.StartsWith("DispatchRays", StringComparison.Ordinal) =>
                slot is not (nameof(PixBufferBinding.PIX_BINDING_RTV) or nameof(PixBufferBinding.PIX_BINDING_DEPTH)
                    or nameof(PixBufferBinding.PIX_BINDING_STENCIL)),
            _ => true,
        };

    }

    private static bool IsClearTarget(string name, PassFact fact)
    {
        var targetArgument = name.StartsWith("ClearUnorderedAccessView", StringComparison.Ordinal)
            ? @"\([^,]*,[^,]*,\s*(res|obj)#(\d+)" : @"\(\s*(res|obj)#(\d+)";
        var match = System.Text.RegularExpressions.Regex.Match(name, targetArgument);
        return match.Success && ulong.TryParse(match.Groups[2].Value, out ulong target) &&
            (match.Groups[1].Value == "res" ? fact.Resource : fact.NativeObject) == target;
    }

    private async Task<string> SaveFlowMedia(FrameFlowDraft draft, Location location, uint id, PipelineItem item,
        PixTexturePoint point, string channel, string range, string mapping, long width, long height, byte[] png,
        TextureViewRange? replayedView, CancellationToken token, uint? volumeDepth = null)
    {
        var action = draft.Inventory.Actions.FirstOrDefault(a => a.Queue == location.Context.Id && a.Index == location.Index);
        var fact = DescribeFlowBinding(location, id, item, action);
        if (action == null || ExactFlowLocation(fact) == null)
            throw new ArgumentException("纹理取证需要流程图快照中的精确原生动作。");
        if (!IsFlowBinding(action, fact))
            throw new ArgumentException("此资源是保留的管线状态，当前原生动作没有访问该槽位的证据。");
        string hash = ChatStore.Hash(png);
        var image = new FrameFlowTexture(fact, fact.Binding, point, channel, range, hash, Mapping: mapping, Width: width,
            Height: height, RendererVersion: 4, ReplayedView: replayedView, VolumeDepth: volumeDepth);
        string evidenceId = FrameFlowText.Hash(JsonSerializer.Serialize(image, FrameFlowText.Json));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, flowRequests.Token);
        var path = MediaFile(hash);
        await WriteFlowAtomic(path, png, linked.Token, () => (draft.Modification, draft.ModId) == FlowBank());
        linked.Token.ThrowIfCancellationRequested();
        draft.Media[evidenceId] = image;
        await SaveFlowCheckpoint(draft, linked.Token);
        return evidenceId;
    }

    private async Task<(FrameFlowTexture Texture, byte[] Png)?> ReuseFlowMedia(FrameFlowDraft draft, Location location,
        uint id, PipelineItem item, PixTexturePoint point, string channel, string range, CancellationToken token)
    {
        var fact = DescribeFlowBinding(location, id, item);
        var existing = draft.Media.Values.FirstOrDefault(Matches);
        if (existing == null && flowDocument is { } diagram && IsCurrentFlow(diagram))
            existing = diagram.Stages.SelectMany(s => s.Textures)
                .SelectMany(t => t.Before is { } before ? new[] { t, before } : [t]).FirstOrDefault(Matches);
        if (existing?.Sha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit)) return null;
        var file = new FileInfo(MediaFile(hash));
        if (!file.Exists || file.Length > 8 * 1024 * 1024) return null;
        try
        {
            var bytes = await File.ReadAllBytesAsync(file.FullName, token);
            return ChatStore.Hash(bytes) == hash && ChatAnnotation.Decode(bytes).PixelWidth > 0 ? (existing, bytes) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FormatException or ArgumentException) { return null; }

        bool Matches(FrameFlowTexture texture) => texture.Fact with { NativeObject = fact.NativeObject } == fact &&
            (texture.Fact.NativeObject == 0 || texture.Fact.NativeObject == fact.NativeObject) && texture.Point == point &&
            texture.Channel == channel && texture.Range == range && texture.Mapping != null &&
            texture.RendererVersion >= 4;
    }

    private static TextureViewRange? ReadFlowTextureView(TextureObject3 texture, PipelineItem? item = null)
    {
        // Native RTV records sometimes omit their view. A replay descriptor for a
        // resource with exactly one physical subresource still gives an exact anchor.
        var view = texture.Descriptor;
        var resource = texture.GpuResourceDesc?.Image;
        if (item != null && FlowVolumeDepth(item, texture, texture.SelectedSliceIndex.mipmapLevel) != null &&
            item.ReferencePoint.EngineDesc.Image is { } volume && view.VisibleMipCount > 0 &&
            view is { VisibleArraySize: 1, FirstArraySlice: 0, SampleCount: <= 1 })
            return new(volume.MostDetailedMip, (uint)view.VisibleMipCount, 0, 1, 1);
        if (resource is not { Dimension: ImageDimension.IMAGE_DIMENSION_2D or ImageDimension.IMAGE_DIMENSION_UNKNOWN,
                MaxMipLevelCount: 1, Depth: 1, Width: > 0, Height: > 0 } ||
            view is not { VisibleMipCount: 1, VisibleArraySize: 1, FirstArraySlice: 0, SampleCount: <= 1 })
            return null;
        return new(0, 1, 0, 1, 1);
    }

    private static uint? FlowVolumeDepth(PipelineItem item, TextureObject3 texture, int mip)
    {
        var view = item.ReferencePoint.EngineDesc.Image;
        int replayDepth = texture.Descriptor.Depth;
        // PIX can leave both dimension enums unset for a D3D12 volume UAV.
        if (mip < 0 || replayDepth <= 1 || view.ViewDepth == 0 ||
            view.Dimension != ImageDimension.IMAGE_DIMENSION_3D &&
            (view.Dimension != ImageDimension.IMAGE_DIMENSION_UNKNOWN || view.Depth <= 1)) return null;
        return Math.Max(1u, Math.Min(view.ViewDepth, (uint)replayDepth) >> Math.Min(31, mip));
    }

    private async Task<PassHandoff[]> ValidateFlowLinks(FrameFlowDraft draft, FlowLinkProposal[] proposals,
        FrameFlowStage[] stages, CancellationToken token, List<FrameFlowReview>? review = null, FlowValidation? validation = null)
    {
        var links = new List<PassHandoff>();
        FenceRow[]? synchronization = null;
        foreach (var edge in proposals.Distinct())
        {
            token.ThrowIfCancellationRequested();
            if (edge != null) validation?.Step($"核对资源 #{edge.ResourceId} 的交接");
            try { await CheckLink(edge); }
            catch (ArgumentException ex) when (review != null && edge != null)
            {
                review.Add(new(edge.ToQueue, edge.ToIndex, "resource-handoff",
                    $"队列 {edge.FromQueue} 行 {edge.FromIndex} → 队列 {edge.ToQueue} 行 {edge.ToIndex}。{ex.Message}",
                    "核对两端绑定、子资源、实际访问和队列顺序。", edge.ResourceId));
            }
        }

        async Task CheckLink(FlowLinkProposal? edge)
        {
            if (edge == null || !ulong.TryParse(edge.ResourceId, NumberStyles.None, CultureInfo.InvariantCulture, out var resource))
                throw new ArgumentException("资源连线须引用经过取证的 PIX 资源 ID。");
            ulong targetResource = resource;
            if (edge.ToResourceId != null && !ulong.TryParse(edge.ToResourceId, NumberStyles.None, CultureInfo.InvariantCulture, out targetResource))
                throw new ArgumentException("消费端资源 ID 须为十进制。");
            var source = stages.SingleOrDefault(s => s.Queue == edge.FromQueue && s.First <= edge.FromIndex && s.Last >= edge.FromIndex);
            var destination = stages.SingleOrDefault(s => s.Queue == edge.ToQueue && s.First <= edge.ToIndex && s.Last >= edge.ToIndex);
            if (source == null || destination == null)
                throw new ArgumentException("资源连线的两端须对应本图中的原生事件。");
            var producers = draft.Bindings.GetValueOrDefault((edge.FromQueue, edge.FromIndex)) ?? [];
            var consumers = draft.Bindings.GetValueOrDefault((edge.ToQueue, edge.ToIndex)) ?? [];
            var present = draft.Inventory.Actions.FirstOrDefault(a => a.Queue == edge.ToQueue &&
                a.Index == edge.ToIndex && a.Kind == "Present")?.ReplayGlobalId;
            var writes = await GetHistory(resource);
            var reads = resource == targetResource ? writes : await GetHistory(targetResource);
            var pairs = producers.Where(f => f.Resource == resource && writes.Any(a => WriteAt(draft, f, a))).SelectMany(p => consumers
                .Where(c => c.Resource == targetResource && CompatibleViews(p, c) && (ReadsBackbuffer(c) ||
                    reads.Any(a => At(a, c) && a.Kind is UsageKind.Read or UsageKind.ReadWrite)))
                .Select(c => new PassHandoff(p, c))).Take(2).ToArray();
            if (pairs.Length != 1)
                throw new ArgumentException($"资源 #{resource} 的连线需要两端已取证且可唯一匹配的子资源绑定。请用阶段取证检查两端。");
            var pair = pairs[0];
            var portion = SharedRange(pair.Producer.Binding, pair.Consumer.Binding);
            pair = pair with { Subresources = portion.View, Bytes = portion.Bytes };
            var accesses = resource == targetResource ? writes : writes.Concat(reads).Distinct().ToArray();
            var from = (edge.FromQueue, edge.FromIndex);
            var to = (edge.ToQueue, edge.ToIndex);
            if (from.FromQueue != to.ToQueue || accesses.Any(a => IsWrite(a) && a.Target.Context.Id != edge.FromQueue))
                synchronization ??= ReadFrameFences(token);
            bool ordered = Before(from, to);
            bool blocked = accesses.Where(IsWrite).Any(a =>
            {
                var at = (a.Target.Context.Id, a.Target.Index);
                if (at == from || at == to || Before(at, from) || Before(to, at)) return false;
                var matching = (draft.Bindings.GetValueOrDefault(at) ?? []).Where(f =>
                    (f.Resource == resource || f.Resource == targetResource ||
                        f.NativeObject != 0 && f.NativeObject == pair.Producer.NativeObject) &&
                    f.Binding.Role == "Output" && f.Binding.Slot == a.Slot).ToArray();
                return MayOverwrite(matching, portion);
            });
            if (!ordered || blocked)
                throw new ArgumentException($"资源 #{resource} 的写入顺序无法确认，或存在可能覆盖的写入。请核对资源历史与 D3D12 fence。");
            links.Add(pair);

            bool ReadsBackbuffer(PassFact fact) => present == fact.Global &&
                fact.Binding.Position?.Binding == nameof(PixBufferBinding.PIX_BINDING_BACKBUFFER);
        }

        async Task<Usage[]> GetHistory(ulong resource)
        {
            return await FlowHistory(draft, resource, token, validation) ??
                throw new ArgumentException($"资源 #{resource} 缺少可定位的 PIX 读写历史。");
        }

        // A resource handoff points from a native write to a later read. Keep the presentation graph acyclic as well.
        if (!Acyclic(links)) throw new ArgumentException("流程图资源连线存在循环，请检查同步记录。");
        return links.ToArray();

        static bool At(Usage a, PassFact b) => a.Target.Context.Id == b.Queue && a.Target.Index == b.Index &&
            a.Id == b.Global && a.Slot == b.Binding.Slot;
        static bool IsWrite(Usage a) => a.Kind is UsageKind.Write or UsageKind.ReadWrite or UsageKind.Clear;
        bool Before((uint Queue, int Index) a, (uint Queue, int Index) b) => a.Queue == b.Queue ? a.Index < b.Index
            : HasFenceOrder(synchronization ?? [], a, b);
    }

    private static SampleBinding SharedRange(SampleBinding a, SampleBinding b)
    {
        static ulong Length(ulong x, ulong nx, ulong y, ulong ny)
        {
            ulong start = Math.Max(x, y);
            return Math.Min(nx - (start - x), ny - (start - y));
        }
        if (a.Bytes is { } ab && b.Bytes is { } bb)
            return b with { Bytes = new(Math.Max(ab.Offset, bb.Offset), Length(ab.Offset, ab.Length, bb.Offset, bb.Length)) };
        var av = a.View!;
        var bv = b.View!;
        return b with { View = new(Math.Max(av.Mip, bv.Mip), (uint)Length(av.Mip, av.Mips, bv.Mip, bv.Mips),
            Math.Max(av.Slice, bv.Slice), (uint)Length(av.Slice, av.Slices, bv.Slice, bv.Slices), bv.Samples) };
    }

    // Check the union of proved contributions. Separate slices/mips can come from different writes.
    internal static bool CoversRead(PassFact input, IEnumerable<PassHandoff> links)
    {
        var incoming = links.Where(l => Same(l.Consumer, input)).ToArray();
        static bool Cover(ulong start, ulong length, IEnumerable<(ulong First, ulong Count)> intervals)
        {
            ulong remaining = length;
            foreach (var (first, count) in intervals.OrderBy(v => v.First))
            {
                if (first > start) break;
                ulong skip = start - first;
                if (skip >= count) continue;
                ulong take = count - skip;
                if (take >= remaining) return true;
                remaining -= take;
                start += take;
            }
            return false;
        }
        if (input.Binding.Bytes is { Length: > 0 } bytes)
            return Cover(bytes.Offset, bytes.Length, incoming.Select(l => l.Bytes).OfType<BufferViewRange>().Select(b => (b.Offset, b.Length)));
        if (input.Binding.View is not { Mips: > 0, Slices: > 0 } view) return false;
        var ranges = incoming.Select(l => l.Subresources).OfType<TextureViewRange>().ToArray();
        var boundaries = ranges.SelectMany(v => new[] { (ulong)v.Mip, (ulong)v.Mip + v.Mips })
            .Append(view.Mip).Where(m => m >= view.Mip && m < (ulong)view.Mip + view.Mips).Distinct();
        return boundaries.All(m => Cover(view.Slice, view.Slices, ranges.Where(v => v.Mip <= m && m < (ulong)v.Mip + v.Mips)
            .Select(v => ((ulong)v.Slice, (ulong)v.Slices))));
    }

    internal static bool Disjoint(SampleBinding a, SampleBinding b)
    {
        static bool Separate(ulong x, ulong nx, ulong y, ulong ny) =>
            nx > 0 && ny > 0 && (x <= y ? y - x >= nx : x - y >= ny);
        if (a.View is { } left && b.View is { } right)
            return Separate(left.Mip, left.Mips, right.Mip, right.Mips) ||
                Separate(left.Slice, left.Slices, right.Slice, right.Slices);
        return a.Bytes is { } ab && b.Bytes is { } bb && Separate(ab.Offset, ab.Length, bb.Offset, bb.Length);
    }

    private static bool MayOverwrite(PassFact[] writes, SampleBinding consumed) =>
        writes.Length == 0 || writes.Any(f => !Disjoint(f.Binding, consumed));

    private Usage[]? FlowUsage(IEnumerable<PixGpuResourceReadWriteRecord> records)
    {
        var rows = new List<Usage>();
        foreach (var record in records)
        {
            if (ParseUsage(record) is { } mark && mark.Target.Context.Id == record.EngineContext)
                rows.Add(mark);
            else if (record.Written != 0 || record.Read != 0)
                // Preserve the uncertainty of a recorded write that cannot be anchored to its queue.
                return null;
        }
        return rows.ToArray();
    }

    private static bool Acyclic(IEnumerable<PassHandoff> links)
    {
        var edges = links.ToLookup(l => (l.Producer.Queue, l.Producer.Index), l => (l.Consumer.Queue, l.Consumer.Index));
        var visiting = new HashSet<(uint Queue, int Index)>();
        var finished = new HashSet<(uint Queue, int Index)>();
        return edges.Select(group => group.Key).All(Visit);

        bool Visit((uint Queue, int Index) key)
        {
            if (finished.Contains(key)) return true;
            if (!visiting.Add(key) || !edges[key].All(Visit)) return false;
            visiting.Remove(key);
            finished.Add(key);
            return true;
        }
    }

    private sealed record FenceRow(uint Queue, int Index, string Kind, ulong? Fence, ulong? Value);

    private static FenceRow? ReadFenceRow(uint queue, int index, DxEvent row)
    {
        var kind = FrameEvents.Api(row.Name);
        if (kind is not ("Signal" or "SignalX" or "Signal2X" or "Wait" or "CreateFence" or "CreateFence1")) return null;
        ulong? id = null, value = null;
        if (row.GetColumnValue<string>(256) is { Length: > 0 and < 65536 } xml)
        {
            try
            {
                var root = XDocument.Parse(xml).Root;
                string? reference = root?.Element("pFence")?.Value ?? root?.Element("ppFence")?.Value;
                if (reference?.StartsWith("obj#", StringComparison.Ordinal) == true &&
                    ulong.TryParse(reference.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) id = parsed;
                if (ulong.TryParse(root?.Element("Value")?.Value ?? root?.Element("InitialValue")?.Value,
                    NumberStyles.None, CultureInfo.InvariantCulture, out var number)) value = number;
            }
            catch (XmlException) { }
        }
        return new(queue, index, kind, id, value);
    }

    private FenceRow[] ReadFrameFences(CancellationToken token)
    {
        var rows = new List<FenceRow>();
        foreach (var context in document.EngineContexts)
        {
            if (document.GetEventData(context) is not { FlatEventList: { } native }) continue;
            foreach (var row in native)
            {
                token.ThrowIfCancellationRequested();
                if (ReadFenceRow(context.Id, row.Index, row) is { } match) rows.Add(match);
            }
        }
        return rows.ToArray();
    }

    private static bool HasFenceOrder(FenceRow[] rows, (uint Queue, int Index) from, (uint Queue, int Index) to) =>
        FenceProof(rows, from, to) != null;

    private static object? FenceProof(FenceRow[] rows, (uint Queue, int Index) from, (uint Queue, int Index) to)
    {
        // A wait may already be satisfied by the initial value or a different signal. Accept only a unique satisfying producer.
        if (rows.Any(r => r.Fence == null && r.Kind.StartsWith("Signal", StringComparison.Ordinal))) return null;
        foreach (var wait in rows.Where(w => w.Kind == "Wait" && w.Queue == to.Queue && w.Index < to.Index && w.Fence.HasValue && w.Value.HasValue))
        {
            if (!rows.Any(r => r.Fence == wait.Fence && r.Kind.StartsWith("CreateFence", StringComparison.Ordinal) &&
                r.Value is { } initial && initial < wait.Value)) continue;
            var signals = rows.Where(s => s.Fence == wait.Fence && s.Kind.StartsWith("Signal", StringComparison.Ordinal) &&
                (s.Value == null || s.Value >= wait.Value)).Take(2).ToArray();
            if (signals.Length == 1 && signals[0].Queue == from.Queue && signals[0].Index > from.Index && signals[0].Value.HasValue)
                return new { fenceId = wait.Fence.ToString(), signalQueue = from.Queue, signalIndex = signals[0].Index,
                    signalValue = signals[0].Value.ToString(), waitQueue = to.Queue, waitIndex = wait.Index, waitValue = wait.Value.ToString() };
        }
        return null;
    }
}
