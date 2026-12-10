using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace FrameWorkbench;

internal sealed partial class FrameEvents
{
    internal enum Kind { Api, Draw, Dispatch, Clear, Present, Marker, ExplicitPass, Candidate }

    internal sealed class Node(string key, string name, Kind kind, int? index = null, uint? first = null, uint? last = null)
    {
        public string Key { get; } = key;
        public string Name { get; } = name;
        public Kind Kind { get; } = kind;
        public int? Index { get; } = index;
        public uint? First { get; } = first;
        public uint? Last { get; } = last;
        public List<Node> Children { get; } = [];
        public bool IsStructural { get; set; }
        public bool IsGroup => Kind is Kind.Marker or Kind.ExplicitPass or Kind.Candidate;
        public bool IsAction => Kind is Kind.Draw or Kind.Dispatch or Kind.Clear or Kind.Present;
        public IEnumerable<Node> Descendants()
        {
            yield return this;
            foreach (var child in Children)
                foreach (var descendant in child.Descendants())
                    yield return descendant;
        }
    }

    internal readonly record struct Attachments(int Color, bool Depth)
    {
        public string? Label => Color > 0 ? $"颜色 Pass · {Color} RTV{(Depth ? " + Depth" : "")}" : Depth ? "仅深度 Pass" : null;
    }

    public readonly record struct Bounds(uint First, uint Last);

    private readonly Dictionary<int, List<DxEvent>> levels = new();
    private readonly Dictionary<uint, Attachments> inferred = new();
    private readonly GpuBaseDocument document;
    private readonly GpuIdMapInfo map;
    private readonly int eventCount;
    private readonly int mappedCount;
    private readonly HashSet<uint> candidateIds;
    private int candidateCursor;
    private Dictionary<int, (Node? Parent, int Depth)>? eventParents;
    private Dictionary<Node, (Node? Parent, int Depth)>? groupParents;

    public FrameEvents(GpuBaseDocument document, EventData data)
    {
        this.document = document;
        Data = data;
        map = data.GpuIdMap;
        eventCount = data.EventCount;
        mappedCount = map.GpuIdToEventIndex.Count;
        var events = data.FlatEventList.ToArray();
        var indices = events.Select(evt => evt.Index).ToHashSet();
        foreach (var evt in events)
        {
            var parent = indices.Contains(evt.ParentIndex) && evt.ParentIndex != evt.Index ? evt.ParentIndex : -1;
            if (!levels.TryGetValue(parent, out var list)) levels.Add(parent, list = []);
            list.Add(evt);
        }
        Roots = BuildLevel(-1, false);
        Candidates = Roots.SelectMany(root => root.Descendants()).Where(node => node.Kind == Kind.Candidate && node.First.HasValue)
            .Select(node => (node.First!.Value, node.Last!.Value, node.Children.First(child => child.Kind == Kind.Draw))).ToArray();
        candidateIds = Candidates.Select(candidate => candidate.First).ToHashSet();
    }

    public EventData Data { get; }
    public List<Node> Roots { get; }
    public IReadOnlyList<(uint First, uint Last, Node Draw)> Candidates { get; }
    public bool Matches(EventData data) => ReferenceEquals(Data, data) && ReferenceEquals(map, data.GpuIdMap) &&
        eventCount == data.EventCount && mappedCount == data.GpuIdMap.GpuIdToEventIndex.Count;

    public bool Confirmed(uint id) => inferred.ContainsKey(id);
    internal bool IsCandidate(uint id) => candidateIds.Contains(id);
    internal uint? NextUnconfirmedCandidate()
    {
        while (candidateCursor < Candidates.Count && Confirmed(Candidates[candidateCursor].First))
            candidateCursor++;
        return candidateCursor < Candidates.Count ? Candidates[candidateCursor].First : null;
    }
    public void Confirm(uint id, Attachments attachments) => inferred[id] = attachments;

    public string? PassName(Node node) => node.Kind == Kind.Candidate
        ? node.First is { } id && inferred.TryGetValue(id, out var attachment) && attachment.Label is { } label ? $"{label}（推断）" : null
        : node.Name;

    internal IEnumerable<(Node Node, int Depth)> Ancestors(int index)
    {
        if (eventParents == null || groupParents == null)
        {
            eventParents = new();
            groupParents = new();
            Index(Roots, null, 0);
        }
        for (var current = eventParents.GetValueOrDefault(index); current.Parent is { } parent;
             current = groupParents[parent])
            yield return (parent, current.Depth - 1);

        void Index(IEnumerable<Node> nodes, Node? parent, int depth)
        {
            foreach (var node in nodes)
            {
                if (node.Index is int row) eventParents.TryAdd(row, (parent, depth));
                if (node.Children.Count == 0) continue;
                groupParents.Add(node, (parent, depth));
                Index(node.Children, node, depth + 1);
            }
        }
    }

    public static bool TryBounds(EventData data, int index, out Bounds result)
    {
        result = default;
        var map = data.GpuIdMap;
        if (map?.EventIndexToGpuIdRange is not { } ranges || (uint)index >= (uint)ranges.Length)
            return false;
        var range = ranges[index];
        if (range.First < 0 || range.Last < range.First)
            return false;
        result = new Bounds((uint)range.First, (uint)range.Last);
        return true;
    }

    public static Attachments GetAttachments(IEnumerable<PipelineItem> items)
    {
        int color = 0;
        bool depth = false;
        foreach (var item in items)
        {
            var info = item.ReferencePoint;
            if (info.EngineRecord.Bound == 0 || info.EngineRecord.Hr < 0 || info.EngineDesc.Type != PixGpuResourceType.PIX_GPU_RESOURCE_IMAGE)
                continue;
            if (info.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_RTV) color++;
            if (info.EngineSlot.Binding == PixBufferBinding.PIX_BINDING_DEPTH) depth = true;
        }
        return new Attachments(color, depth);
    }

    private List<Node> BuildLevel(int parent, bool insideExplicit)
    {
        if (!levels.TryGetValue(parent, out var events)) return [];
        var result = new List<Node>();
        var pending = new List<Node>();

        void Flush()
        {
            var draws = pending.Where(node => node.Kind == Kind.Draw && node.First.HasValue).ToArray();
            if (draws.Length >= 2)
            {
                var pass = new Node($"draw:{draws[0].Index}", "", Kind.Candidate, first: draws[0].First, last: draws[^1].Last);
                pass.Children.AddRange(pending);
                result.Add(pass);
            }
            else result.AddRange(pending);
            pending.Clear();
        }

        for (int i = 0; i < events.Count; i++)
        {
            var evt = events[i];
            var api = Api(evt.Name);
            if (!insideExplicit && api == "BeginRenderPass")
            {
                int end = FindEnd(events, i + 1);
                if (end >= 0 || levels.ContainsKey(evt.Index))
                {
                    Flush();
                    var actions = new List<Node> { MakeNode(evt, true) };
                    if (end >= 0)
                    {
                        for (int j = i + 1; j <= end; j++) actions.Add(MakeNode(events[j], true));
                        i = end;
                    }
                    result.Add(Group($"explicit:{evt.Index}", "Render Pass", Kind.ExplicitPass, actions));
                    continue;
                }
            }

            var row = MakeNode(evt, insideExplicit);
            if (!insideExplicit && Data.EngineContext.IsGraphicsContext() && !row.IsGroup &&
                (row.Kind == Kind.Draw || (pending.Count > 0 && SafeStateChange(api))))
            {
                pending.Add(row);
                continue;
            }
            Flush();
            result.Add(row);
        }
        Flush();
        return result;
    }

    private Node MakeNode(DxEvent evt, bool insideExplicit)
    {
        var children = BuildLevel(evt.Index, insideExplicit);
        if (children.Count > 0)
        {
            var group = Group($"native:{evt.Index}", DisplayName(evt), Kind.Marker, children, evt.Index);
            var api = Api(evt.Name);
            group.IsStructural = evt.IsApiCall || api is "ExecuteCommandLists" or "ExecuteBundle" or "ExecuteIndirect" or "Command List" or "CommandList" ||
                api.StartsWith("Command List #", StringComparison.Ordinal) || api.StartsWith("CommandList #", StringComparison.Ordinal);
            return group;
        }
        var hasBounds = TryBounds(Data, evt.Index, out var bounds);
        var kind = EventKind(evt, hasBounds ? bounds.First : null);
        return new Node($"native:{evt.Index}", DisplayName(evt), kind, evt.Index,
            hasBounds ? bounds.First : null, hasBounds ? bounds.Last : null);
    }

    private static Node Group(string key, string name, Kind kind, List<Node> children, int? index = null)
    {
        var withIds = children.Where(child => child.First.HasValue && child.Last.HasValue).ToArray();
        uint? first = withIds.Length > 0 ? withIds.Min(child => child.First) : null;
        uint? last = withIds.Length > 0 ? withIds.Max(child => child.Last) : null;
        var group = new Node(key, name, kind, index, first, last);
        group.Children.AddRange(children);
        return group;
    }

    private static int FindEnd(List<DxEvent> events, int from)
    {
        for (int i = from; i < events.Count; i++)
        {
            switch (Api(events[i].Name))
            {
                case "EndRenderPass": return i;
                case "BeginRenderPass": case "Close": case "Reset": case "ExecuteCommandLists": return -1;
            }
        }
        return -1;
    }

    private Kind EventKind(DxEvent evt, uint? id)
    {
        var api = Api(evt.Name);
        if (api.StartsWith("Clear", StringComparison.Ordinal)) return Kind.Clear;
        if (api is "Present" or "Present1") return Kind.Present;
        if (api.StartsWith("Draw", StringComparison.Ordinal) || api == "DispatchMesh") return Kind.Draw;
        if (api.StartsWith("Dispatch", StringComparison.Ordinal)) return Kind.Dispatch;
        if (evt.IsApiCall && api is not ("ExecuteIndirect" or "ExecuteBundle")) return Kind.Api;
        var work = id.HasValue ? document.GpuWorkCollection[id.Value]?.WorkType : null;
        return work switch
        {
            GlobalWorkType.GWT_DRAW or GlobalWorkType.GWT_DRAW_INDEXEDX_PERF_GROUP_START or
                GlobalWorkType.GWT_DRAW_INDEXEDX_PERF_GROUP_MIDDLE or GlobalWorkType.GWT_DRAW_INDEXEDX_PERF_GROUP_END => Kind.Draw,
            GlobalWorkType.GWT_DISPATCH or GlobalWorkType.GWT_RAYTRACING => Kind.Dispatch,
            _ => Kind.Api
        };
    }

    public static string Api(string name)
    {
        int index = name.IndexOf('(');
        return index < 0 ? name : name[..index].TrimEnd();
    }

    private static string DisplayName(DxEvent evt)
    {
        var name = evt.Name;
        var args = evt.IsApiCall ? evt.ShortParams : null;
        if (args?.IndexOf("  {this->", StringComparison.Ordinal) is >= 0 and var metadata)
            args = args[..metadata];
        return string.IsNullOrWhiteSpace(args) || name.Contains('(') ? name :
            args.StartsWith('(') ? name + args : $"{name}({args})";
    }

    private static bool SafeStateChange(string api) => api is "SetPipelineState" or "SetPipelineState1" or "SetDescriptorHeaps"
        or "IASetPrimitiveTopology" or "IASetVertexBuffers" or "IASetIndexBuffer" or "RSSetViewports" or "RSSetScissorRects"
        or "OMSetBlendFactor" or "OMSetStencilRef" or "OMSetDepthBounds" or "SetPredication" or "SetMarker" ||
        api.StartsWith("SetGraphicsRoot", StringComparison.Ordinal);
}
