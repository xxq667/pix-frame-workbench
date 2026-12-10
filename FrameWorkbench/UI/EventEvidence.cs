using Microsoft.PIX;
using Microsoft.PIX.Engine.TypeDefs;
using Microsoft.PIX.Requests;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    private FrameEvents TreeFor(EngineContext context)
    {
        var data = GetData(context) ?? throw new InvalidOperationException("队列事件尚未就绪。");
        if (!trees.TryGetValue(context.Id, out var tree) || !tree.Matches(data))
            trees[context.Id] = tree = new FrameEvents(document, data);
        return tree;
    }

    private async Task<Usage[]?> ReadUsageHistory(ulong resource, CancellationToken token)
    {
        var records = await ReadHistoryRecords(resource, token);
        return records?.Select(ParseUsage).OfType<Usage>().OrderBy(mark => mark.Id).ToArray();
    }

    private async Task<PixGpuResourceReadWriteRecord[]?> ReadHistoryRecords(ulong resource, CancellationToken token, bool frameFlow = false)
    {
        var done = new TaskCompletionSource<PixGpuResourceReadWriteRecord[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new GpuResourceHistoryRequest(document, resource, false, completed =>
        {
            if (closed || token.IsCancellationRequested || done.Task.IsCompleted) return;
            try
            {
                done.TrySetResult(completed.Result.Succeeded && completed.History != null
                    ? completed.History.ToArray() : null);
            }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        document.RequestProcessor.Enqueue(request);
        try { return frameFlow ? await done.Task.WaitAsync(token) : await done.Task.WaitAsync(TimeSpan.FromSeconds(12), token); }
        catch (TimeoutException) { return null; }
        finally { if (!done.Task.IsCompleted) { done.TrySetCanceled(); request.Cancel(); } }
    }
}
