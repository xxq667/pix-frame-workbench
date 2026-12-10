using System.Text.Json;
using System.Windows.Threading;
using Microsoft.PIX;

namespace FrameWorkbench;

internal sealed record FlowNativeState(string? Attachments, string? Pipeline, int? AttachmentRow, string? RootUavs);
internal sealed record FlowQueueAudit(uint Queue, int NativeRows, int PreviousCount, int AuditedCount,
    int IndirectParents, int IndirectChildren, FlowAction[] Added, FlowAction[] Removed);

internal sealed partial class EventNavigation
{
    private static string FlowOutlineHash(FlowAction[] actions)
    {
        using var fingerprint = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var action in actions)
            fingerprint.AppendData(JsonSerializer.SerializeToUtf8Bytes(action with { AliasIds = null }, FrameFlowText.Json));
        return Convert.ToHexString(fingerprint.GetHashAndReset());
    }

    private async Task<(FlowQueueAudit Audit, FlowAction[] Added, Dictionary<int, FlowNativeState> State)> AuditFlowQueue(
        EventData data, FrameEvents tree, FlowAction[] original, CancellationToken token)
    {
        var nativeRows = data.FlatEventList.OrderBy(evt => evt.Index).ToArray();
        var old = original.DistinctBy(a => a.Index).ToDictionary(a => a.Index);
        var added = new List<FlowAction>();
        var state = new Dictionary<int, FlowNativeState>();
        uint queue = data.EngineContext.Id;
        int parents = 0, children = 0, scanned = 0;
        string? attachments = null, pipeline = null;
        int? attachmentRow = null;
        var uavs = new SortedDictionary<string, string>();
        string? rootUavs = null;

        foreach (var evt in nativeRows)
        {
            token.ThrowIfCancellationRequested();
            if (++scanned % 2048 == 0) await Dispatcher.Yield(DispatcherPriority.Background);
            string api = FrameEvents.Api(evt.Name);
            if (api is "Reset" or "Close")
            {
                attachments = pipeline = null;
                attachmentRow = null;
                uavs.Clear();
                rootUavs = null;
            }
            if (api is "OMSetRenderTargets" or "BeginRenderPass" or "EndRenderPass")
            {
                attachments = StateValue(evt, api);
                attachmentRow = evt.Index;
            }
            if (api is "SetPipelineState" or "SetPipelineState1" or "SetProgram")
                pipeline = StateValue(evt, api);
            if (api is "SetGraphicsRootUnorderedAccessView" or "SetComputeRootUnorderedAccessView")
            {
                var value = StateValue(evt, api);
                var comma = value.IndexOf(',');
                uavs[comma < 0 ? api : value[..comma]] = value;
                rootUavs = string.Join("|", uavs.Values);
            }
            if (api == "ExecuteIndirect") parents++;
            if (evt.IsSubdraw) children++;
            if (old.TryGetValue(evt.Index, out var found))
            {
                state.Add(found.Index, new(attachments, pipeline, attachmentRow, rootUavs));
                continue;
            }

            // Expanded indirect/bundle/command-list parents describe their children.
            // Count their executed rows once and retain the parent in the audit.
            if (evt.HasChildren) continue;
            string? kind = api switch
            {
                "ExecuteIndirect" => "Indirect",
                "BuildRaytracingAccelerationStructure" or "EmitRaytracingAccelerationStructurePostbuildInfo" => "Acceleration",
                "DiscardResource" => "Discard",
                "WriteBufferImmediate" => "Write",
                "CopyDescriptors" or "CopyDescriptorsSimple" => null,
                _ => tree.NativeKind(evt) is "Draw" or "Dispatch" or "Clear" or "Copy" or "Resolve" or "Present" ? tree.NativeKind(evt) : null,
            };
            if (kind == null) continue;
            var ids = tree.NativeIds(evt.Index);
            var bounds = FrameEvents.TryBounds(data, evt.Index, out var foundBounds) ? foundBounds : ids;
            uint? replay = ids?.First is uint global && Resolve(global) is { } location &&
                location.Context.Id == queue && location.Index == evt.Index ? global : null;
            added.Add(new(queue, evt.Index, bounds?.First, bounds?.Last, replay, kind, StateValue(evt, api), ""));
            state.Add(evt.Index, new(attachments, pipeline, attachmentRow, rootUavs));
        }

        // Keep legacy rows if PIX supplies their native event. A changed classifier
        // must not silently discard work already present in the timeline.
        var rows = nativeRows.Select(e => e.Index).ToHashSet();
        var removed = old.Values.Where(a => !rows.Contains(a.Index)).ToArray();
        return (new(queue, nativeRows.Length, old.Count, old.Count + added.Count - removed.Length,
            parents, children, added.ToArray(), removed), added.ToArray(), state);

        static string StateValue(DxEvent evt, string api)
        {
            string? args = evt.ShortParams;
            if (string.IsNullOrWhiteSpace(args)) args = evt.GetColumnValue<string>(256);
            if (string.IsNullOrWhiteSpace(args)) return api + " @" + evt.Index;
            return FrameFlowText.Limit(api + " " + args, 240);
        }
    }
}
