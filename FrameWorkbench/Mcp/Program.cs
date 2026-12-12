using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FrameWorkbench;

var profile = PixProfile.Legacy;
if (args.Length is < 1 or > 2 || args.Length == 2 &&
    (!Enum.TryParse(args[1], out profile) || !Enum.IsDefined(profile) || profile == PixProfile.Live)
    || !args[0].StartsWith(PixMcpProtocol.PipePrefix, StringComparison.Ordinal)
    || !Guid.TryParseExact(args[0][PixMcpProtocol.PipePrefix.Length..], "N", out _))
    return 2;

var utf8 = new UTF8Encoding(false);
using var input = new StreamReader(Console.OpenStandardInput(), utf8);
using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
NamedPipeClientStream? pipe = null;
StreamReader? pipeReader = null;
void Disconnect()
{
    pipeReader?.Dispose();
    pipe?.Dispose();
    pipe = null;
    pipeReader = null;
}

while (await input.ReadLineAsync() is { } line)
{
    JsonObject? request;
    try { request = JsonNode.Parse(line) as JsonObject; }
    catch (JsonException) { request = null; }
    if (request == null)
    {
        await Reply(null, null, -32700, "Invalid JSON-RPC message");
        continue;
    }
    if (!request.TryGetPropertyValue("id", out var id))
        continue;

    switch (request["method"]?.ToString())
    {
        case "initialize":
            if (request["params"] is not (null or JsonObject))
            {
                await Reply(id, null, -32602, "Initialize parameters must be an object");
                break;
            }
            var version = (request["params"] as JsonObject)?["protocolVersion"]?.ToString();
            await Reply(id, new JsonObject
            {
                ["protocolVersion"] = version is "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25" ? version : "2025-11-25",
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = PixMcpProtocol.Server, ["version"] = "1.0.0" },
            });
            break;
        case "ping":
            await Reply(id, new JsonObject());
            break;
        case "tools/list":
            await Reply(id, PixMcpProtocol.ToolList(profile));
            break;
        case "tools/call":
            if (request["params"] is not JsonObject parameters || parameters["name"] is not JsonValue toolName
                || !toolName.TryGetValue<string>(out var name) || string.IsNullOrWhiteSpace(name))
            {
                await Reply(id, null, -32602, "Tool name is required");
                break;
            }
            string call = parameters.ToJsonString();
            if (call.Length > PixMcpProtocol.MaximumCallChars)
            {
                await Reply(id, PixMcpProtocol.ToolError("PIX 工具请求超过输入大小限制。"));
                break;
            }
            try { PixMcpProtocol.Validate(parameters, profile); }
            catch (ArgumentException ex)
            {
                await Reply(id, PixMcpProtocol.ToolError(ex.Message));
                break;
            }
            try
            {
                if (pipe is not { IsConnected: true })
                {
                    Disconnect();
                    pipe = new NamedPipeClientStream(".", args[0], PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.ConnectAsync(3000);
                    pipeReader = new StreamReader(pipe, utf8, leaveOpen: true);
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(PixMcpProtocol.ClientTimeout(parameters)));
                await pipe.WriteAsync(utf8.GetBytes(call + "\n").AsMemory(), timeout.Token);
                var reply = await pipeReader!.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException();
                await Reply(id, JsonNode.Parse(reply));
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or JsonException or InvalidOperationException)
            {
                // No transparent resubmission, including when a write may have reached PIX.
                Disconnect();
                await Reply(id, PixMcpProtocol.ToolError((ex is TimeoutException or OperationCanceledException
                    ? "PIX 工具连接超时。" : "PIX 捕获连接已关闭或不可用。") +
                    "本次没有重发。下一次调用会重新连接，写入状态请先查回执。"));
            }
            break;
        default:
            await Reply(id, null, -32601, "Method not found");
            break;
    }
}
Disconnect();
return 0;

Task Reply(JsonNode? id, JsonNode? result, int code = 0, string? message = null)
{
    var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone() };
    if (code == 0)
        response["result"] = result;
    else
        response["error"] = new JsonObject { ["code"] = code, ["message"] = message };
    return output.WriteLineAsync(response.ToJsonString());
}
