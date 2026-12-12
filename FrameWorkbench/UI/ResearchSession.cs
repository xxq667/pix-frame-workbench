using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;

namespace FrameWorkbench;

internal sealed class ResearchSession : IAsyncDisposable
{
    internal const string Prefix = "PixFrameWorkbench.Research.";
    private readonly string id = Guid.NewGuid().ToString("N");
    private readonly string descriptor, capture;
    private readonly CancellationTokenSource stop = new();
    private readonly Task serving;
    internal string SessionId => id;

    internal ResearchSession(string directory, string workspace, string capture, string name,
        Func<JsonObject, CancellationToken, Task<JsonNode>> query)
    {
        this.capture = capture;
        Directory.CreateDirectory(directory);
        descriptor = Path.Combine(directory, id + ".json");
        var info = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, sessionId = id, pid = Environment.ProcessId, workspace, capture, name,
            softwareUi = System.Windows.Media.RenderOptions.ProcessRenderMode == System.Windows.Interop.RenderMode.SoftwareOnly,
        });
        serving = Task.Run(async () =>
        {
            var token = stop.Token;
            // Keep the descriptor open for the lifetime of this process. The kernel also
            // releases it on an unhandled WPF exception or a terminated host.
            FileStream? lease = null;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await using var pipe = new NamedPipeServerStream(Prefix + id, PipeDirection.InOut, 1,
                            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 65536, 65536);
                        if (lease == null)
                        {
                            var file = new FileStream(descriptor, FileMode.CreateNew, FileAccess.Write,
                                FileShare.Read | FileShare.Delete, 4096, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
                            try
                            {
                                await file.WriteAsync(info, token);
                                await file.FlushAsync(token);
                                lease = file;
                            }
                            catch
                            {
                                await file.DisposeAsync();
                                throw;
                            }
                        }
                        await pipe.WaitForConnectionAsync(token);
                        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(5));
                        var reply = new JsonObject { ["sessionId"] = id, ["capture"] = capture };
                        try
                        {
                            string line = await ReadRequest(reader, timeout.Token);
                            var call = ValidateRequest(line, id, capture);
                            timeout.CancelAfter(TimeSpan.FromSeconds(PixMcpProtocol.HostTimeout(call)));
                            reply["result"] = call["name"]!.ToString() switch
                            {
                                "ping" => new JsonObject { ["active"] = true },
                                "describe" => PixMcpProtocol.ToolList(PixProfile.Live),
                                _ => await query(call, timeout.Token),
                            };
                            timeout.Token.ThrowIfCancellationRequested();
                        }
                        catch (Exception e) when (!token.IsCancellationRequested)
                        {
                            reply.Remove("result");
                            reply["error"] = e is OperationCanceledException ? "实时取证已超时或回放已变化。" :
                                FrameFlowText.Limit(e.Message, 400);
                        }
                        timeout.CancelAfter(TimeSpan.FromSeconds(5));
                        string raw = reply.ToJsonString();
                        if (raw.Length > 3500000)
                        {
                            reply.Remove("result");
                            reply["error"] = "实时结果过大，请缩小请求范围。";
                            raw = reply.ToJsonString();
                        }
                        using var write = CancellationTokenSource.CreateLinkedTokenSource(token);
                        write.CancelAfter(TimeSpan.FromSeconds(8));
                        await writer.WriteLineAsync(raw.AsMemory(), write.Token);
                    }
                    catch (Exception ex) when (lease != null && !token.IsCancellationRequested &&
                        ex is IOException or OperationCanceledException)
                    {
                        await Task.Delay(25, token);
                    }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException or ObjectDisposedException)
            { }
            finally
            {
                try { lease?.Dispose(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        });
    }

    private static async Task<string> ReadRequest(StreamReader reader, CancellationToken token)
    {
        var buffer = new char[65536];
        int used = 0;
        while (used < buffer.Length)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(used), token);
            if (read == 0) break;
            int newline = Array.IndexOf(buffer, '\n', used, read);
            if (newline >= 0) return new string(buffer, 0, newline);
            used += read;
        }
        throw new InvalidDataException("请求截断或过长。");
    }

    internal static JsonObject ValidateRequest(string raw, string session, string capture)
    {
        if (JsonNode.Parse(raw) is not JsonObject request || request["sessionId"]?.ToString() != session ||
            request["capture"]?.ToString() != capture || request["tool"] is not JsonValue item ||
            !item.TryGetValue<string>(out var name) || request["arguments"] is not (null or JsonObject) ||
            request.Any(k => k.Key is not ("sessionId" or "capture" or "tool" or "arguments")))
            throw new ArgumentException("会话、捕获或请求无效。");
        var call = new JsonObject { ["name"] = name, ["arguments"] = request["arguments"]?.DeepClone() ?? new JsonObject() };
        if (name is not ("ping" or "describe")) PixMcpProtocol.Validate(call, PixProfile.Live);
        return call;
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await serving; }
        finally { stop.Dispose(); }
    }
}

internal sealed partial class OutputWorkbench
{
    private ResearchSession? researchSession;

    private async Task StartResearchSession()
    {
        try
        {
            string path = CapturePath;
            if (ResearchHost.For(path) is not { Live: true } host || !File.Exists(path)) return;
            string capture = await Navigation.ResearchDigest(CancellationToken.None);
            if (closed || CapturePath != path || view.Document.IsClosed) return;
            var dispatcher = view.Dispatcher;
            researchSession = new ResearchSession(Path.Combine(ResearchHost.Store, "ResearchSessions"), host.Workspace,
                capture, Path.GetFileName(path), async (call, token) =>
                {
                    var work = await dispatcher.InvokeAsync(async () =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (closed || view.Document.IsClosed || CapturePath != path || !ChatDocumentActive ||
                            ResearchHost.For(path) != host || capture != await Navigation.ResearchDigest(token))
                            throw new InvalidOperationException("原始捕获已切换、关闭或配置变化。");
                        var frozen = Snapshot(capture);
                        bool Current() => ChatCurrent(path, frozen) && frozen.Modification == 0;
                        if (!Current()) throw new InvalidOperationException("实时研究仅开放当前原始回放。");
                        var turn = new ChatTurn { Target = frozen, Profile = PixProfile.Live };
                        var result = await Navigation.ChatTool(turn, call, token, Current);
                        if (!Current() || capture != await Navigation.ResearchDigest(token))
                            throw new InvalidOperationException("回放或捕获已变化，结果已丢弃。");
                        return result;
                    }, DispatcherPriority.Background, token);
                    return await work;
                });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine("PIX 研究会话未启用。" + ex.Message);
        }
    }
}
