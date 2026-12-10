using Microsoft.PIX;

namespace FrameWorkbench;

internal sealed partial class FrameEvents
{
    internal sealed record OutlineGroup(string Kind, string Name, int Depth, int Count, int FirstIndex, int LastIndex);

    private Dictionary<int, Bounds>? nativeIds;
    private OutlineGroup[]? outline;

    internal Bounds? NativeIds(int index)
    {
        if (nativeIds == null)
        {
            var rows = new Dictionary<int, Bounds>();
            foreach (var (id, row) in map.GpuIdToEventIndex)
            {
                if (id == uint.MaxValue || (uint)row >= (uint)eventCount)
                    continue;
                rows[row] = rows.TryGetValue(row, out var bounds)
                    ? new Bounds(Math.Min(id, bounds.First), Math.Max(id, bounds.Last))
                    : new Bounds(id, id);
            }
            nativeIds = rows;
        }
        return nativeIds.TryGetValue(index, out var result) ? result : null;
    }

    internal string NativeKind(DxEvent evt)
    {
        string api = Api(evt.Name);
        if (api is "BeginRenderPass" or "EndRenderPass") return nameof(Kind.ExplicitPass);
        if (api.StartsWith("Copy", StringComparison.Ordinal)) return "Copy";
        if (api.StartsWith("Resolve", StringComparison.Ordinal)) return "Resolve";
        if (IsMarker(api) || (evt.HasChildren && !evt.IsApiCallOrChild)) return nameof(Kind.Marker);
        return EventKind(evt, NativeIds(evt.Index)?.First).ToString();
    }

    internal IReadOnlyList<OutlineGroup> Outline(CancellationToken token)
    {
        if (outline != null)
            return outline;

        var groups = new List<OutlineGroup>();
        Visit(Roots, 0);
        return outline = groups.ToArray();

        (int First, int Last) Visit(IReadOnlyList<Node> nodes, int depth)
        {
            OutlineGroup? run = null;
            int first = int.MaxValue, last = -1;
            foreach (var node in nodes)
            {
                token.ThrowIfCancellationRequested();
                if (node.Index is int index)
                    Include(index, index);
                if (node.IsGroup)
                {
                    Flush();
                    bool scope = node.Kind == Kind.ExplicitPass
                        || node.Kind == Kind.Marker && (!node.IsStructural || IsMarker(Api(node.Name)));
                    int header = groups.Count;
                    if (scope)
                        groups.Add(new(node.Kind.ToString(), FrameFlowText.Limit(node.Name, 180), depth, 0,
                            node.Index ?? int.MaxValue, node.Index ?? -1));
                    var (childFirst, childLast) = Visit(node.Children, scope ? depth + 1 : depth);
                    Include(childFirst, childLast);
                    if (scope)
                    {
                        var group = groups[header];
                        groups[header] = group with { FirstIndex = Math.Min(childFirst, group.FirstIndex),
                            LastIndex = Math.Max(childLast, group.LastIndex) };
                    }
                    continue;
                }

                string api = Api(node.Name);
                if (node.Index is int marker && IsMarker(api))
                {
                    Flush();
                    groups.Add(new(nameof(Kind.Marker), FrameFlowText.Limit(node.Name, 180), depth, 0, marker, marker));
                    continue;
                }
                string? kind = node.IsAction ? node.Kind.ToString()
                    : api.StartsWith("Copy", StringComparison.Ordinal) ? "Copy"
                    : api.StartsWith("Resolve", StringComparison.Ordinal) ? "Resolve" : null;
                if (kind == null || node.Index is not int row)
                {
                    if (api is "OMSetRenderTargets" or "BeginRenderPass" or "EndRenderPass" or "Barrier" or "ResourceBarrier"
                        || api.StartsWith("SetPipelineState", StringComparison.Ordinal))
                        Flush();
                    continue;
                }

                if (run is { Count: < 24 } && run.Kind == kind && run.Name == api)
                    run = run with { Count = run.Count + 1, LastIndex = row };
                else
                {
                    Flush();
                    run = new(kind, FrameFlowText.Limit(api, 180), depth, 1, row, row);
                }
            }
            Flush();
            return (first, last);

            void Include(int from, int to)
            {
                first = Math.Min(first, from);
                last = Math.Max(last, to);
            }

            void Flush()
            {
                if (run != null)
                    groups.Add(run);
                run = null;
            }
        }
    }

    private static bool IsMarker(string api) => api is "BeginEvent" or "PIXBeginEvent" or "SetMarker" or "PIXSetMarker";
}
