using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FrameWorkbench;

if (args.Length != 1 || !args[0].StartsWith(PixMcpProtocol.PipePrefix, StringComparison.Ordinal)
    || !Guid.TryParseExact(args[0][PixMcpProtocol.PipePrefix.Length..], "N", out _))
    return 2;

var utf8 = new UTF8Encoding(false);
using var input = new StreamReader(Console.OpenStandardInput(), utf8);
using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
using var pipe = new NamedPipeClientStream(".", args[0], PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
using var pipeReader = new StreamReader(pipe, utf8, leaveOpen: true);
bool disconnected = false;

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
            await Reply(id, PixMcpProtocol.ToolList());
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
            try { PixMcpProtocol.Validate(parameters); }
            catch (ArgumentException ex)
            {
                await Reply(id, PixMcpProtocol.ToolError(ex.Message));
                break;
            }
            if (disconnected)
            {
                await Reply(id, PixMcpProtocol.ToolError("PIX 捕获连接已关闭。"));
                break;
            }
            try
            {
                if (!pipe.IsConnected)
                    await pipe.ConnectAsync(3000);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(PixMcpProtocol.IsFlowCall(parameters) ? 190 : 24));
                await pipe.WriteAsync(utf8.GetBytes(call + "\n").AsMemory(), timeout.Token);
                var reply = await pipeReader.ReadLineAsync(timeout.Token);
                disconnected = reply == null;
                await Reply(id, reply == null ? PixMcpProtocol.ToolError("PIX 对话已结束。") : JsonNode.Parse(reply));
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or JsonException or InvalidOperationException)
            {
                disconnected = true;
                await Reply(id, PixMcpProtocol.ToolError("PIX 捕获连接已关闭或不可用。"));
            }
            break;
        default:
            await Reply(id, null, -32601, "Method not found");
            break;
    }
}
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
