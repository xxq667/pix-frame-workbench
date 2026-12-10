using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FrameWorkbench;

internal static class PixUnrealLive
{
    internal static async Task<JsonObject> Read(PixUnrealEditor editor, JsonObject arguments, bool inspect, CancellationToken token)
        => await Read(editor, arguments, inspect ? "inspect" : "preview", token);

    internal static async Task<JsonObject> Read(PixUnrealEditor editor, JsonObject arguments, string operation, CancellationToken token,
        PixUnrealImport? import = null)
    {
        using var lease = PixUnrealJobs.Lease(editor.ProjectFile);
        var staging = Directory.CreateTempSubdirectory("PixUnrealRead-");
        try
        {
            var result = await Run(editor, arguments, operation, staging.FullName, token, import: import).ConfigureAwait(false);
            if (result["status"]?.GetValue<string>() != "ok")
                throw new InvalidOperationException(result["diagnostic"]!.GetValue<string>());
            return result;
        }
        finally
        {
            try { staging.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static async Task<JsonObject> Run(PixUnrealEditor editor, JsonObject arguments, string operation,
        string folder, CancellationToken token, PixUnrealScriptGrant? grant = null, PixUnrealImport? import = null)
    {
        string engine = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(editor.Executable)!, "..", ".."));
        string python = Path.Combine(engine, "Binaries", "ThirdParty", "Python3", "Win64", "python.exe");
        string remote = Path.Combine(engine, "Plugins", "Experimental", "PythonScriptPlugin", "Content", "Python", "remote_execution.py");
        if (!File.Exists(python) || !File.Exists(remote))
            throw new IOException("选定的 UE 安装缺少 Python Remote Execution 组件。");

        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string projectId = arguments["projectId"]!.GetValue<string>();
        bool scriptRun = operation == "python";
        bool write = operation is "apply" or "edit-apply" or "python";
        if (scriptRun && grant == null) throw new InvalidOperationException("本会话没有 UE Python 授权。");
        grant?.Check(projectId);
        var payload = arguments.DeepClone().AsObject();
        if (scriptRun)
        {
            string code = payload["code"]!.GetValue<string>();
            payload.Remove("code");
            await File.WriteAllTextAsync(Path.Combine(folder, "user-script.py"), code, new UTF8Encoding(false), token).ConfigureAwait(false);
            payload["scriptSha256"] = ChatStore.Hash(Encoding.UTF8.GetBytes(code));
        }
        var request = new JsonObject
        {
            ["nonce"] = nonce, ["project"] = editor.ProjectFile, ["engine"] = engine,
            ["operation"] = operation, ["arguments"] = payload,
        };
        if (import != null)
        {
            request["importName"] = import.Name;
            request["importHash"] = import.Sha256;
            request["importFile"] = operation == "edit-apply" ? await import.Stage(folder, token).ConfigureAwait(false) : null;
        }
        string requestPath = Path.Combine(folder, "live-request.json");
        string receiptPath = Path.Combine(folder, "live-receipt.json");
        await File.WriteAllTextAsync(requestPath, request.ToJsonString(), token).ConfigureAwait(false);
        await StageScript("live_editor.py").ConfigureAwait(false);
        await StageScript("editor_operations.py").ConfigureAwait(false);
        string client = await StageScript("live_client.py").ConfigureAwait(false);

        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
            RedirectStandardError = true, RedirectStandardOutput = scriptRun, RedirectStandardInput = scriptRun,
        };
        foreach (string arg in new[] { "-I", "-B", client, remote, requestPath })
            start.ArgumentList.Add(arg);

        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("无法启动 UE Python 客户端。");
        var errors = process.StandardError.ReadToEndAsync();
        bool dispatched = !scriptRun;
        try
        {
            if (scriptRun && await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) == "PIX_READY")
            {
                try
                {
                    grant!.Dispatch(projectId, () =>
                    {
                        token.ThrowIfCancellationRequested();
                        process.StandardInput.WriteLine("GO");
                        process.StandardInput.Flush();
                        dispatched = true;
                    });
                }
                finally { process.StandardInput.Close(); }
            }
            await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (!write || !dispatched) throw;
        }
        string diagnostic = (await errors.ConfigureAwait(false)).Trim();
        if (ReadReceipt(receiptPath, nonce, editor.Version, projectId) is { } result)
            return result;
        if (process.ExitCode == 2)
            throw new IOException(diagnostic.Length == 0 ? "无法连接选定的 UE 编辑器。" : diagnostic);
        if (write && dispatched)
            return new JsonObject { ["status"] = "unconfirmed", ["diagnostic"] = "UE 未返回有效的写入回执。请检查目标关卡和资产后再决定是否重试。",
                ["destinationLevel"] = arguments["destinationLevel"]?.DeepClone() };
        throw new IOException(diagnostic.Length == 0 ? "UE 编辑器未返回有效的读取回执。" : diagnostic);

        async Task<string> StageScript(string name)
        {
            string path = Path.Combine(folder, name);
            await using var source = typeof(PixUnrealLive).Assembly.GetManifestResourceStream("PixUnreal/" + name)
                ?? throw new IOException("安装缺少 UE 编辑器适配器。");
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
            await source.CopyToAsync(file, token).ConfigureAwait(false);
            return path;
        }
    }

    internal static JsonObject? Recover(string folder, PixUnrealJob job)
    {
        string receiptPath = Path.Combine(folder, "live-receipt.json");
        if (!File.Exists(receiptPath)) return null;
        try
        {
            var request = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "live-request.json")));
            return request?["operation"]?.GetValue<string>() is ("apply" or "edit-apply" or "python") &&
                request["arguments"]?["projectId"]?.GetValue<string>() == job.ProjectId &&
                request["nonce"]?.GetValue<string>() is { } nonce
                ? ReadReceipt(receiptPath, nonce, job.Engine, job.ProjectId) : null;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException) { return null; }
    }

    private static JsonObject? ReadReceipt(string path, string nonce, string engine, string projectId)
    {
        if (!File.Exists(path) || new FileInfo(path).Length > 512 * 1024 ||
            JsonNode.Parse(File.ReadAllText(path)) is not JsonObject result ||
            result["nonce"]?.GetValue<string>() != nonce || result["status"]?.GetValue<string>() is not ("ok" or "error"))
            return null;
        result.Remove("nonce");
        result["engine"] = engine;
        result["projectId"] = projectId;
        return result;
    }
}
