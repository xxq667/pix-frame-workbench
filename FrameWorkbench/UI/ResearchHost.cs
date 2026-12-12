using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FrameWorkbench;

// Only local configuration can opt a capture into the RE9 workflow. No path, script
// or command comes from the capture, a Skill, an MCP argument or a model response.
internal sealed record ResearchHost(string Workspace, string Python, string Server, bool Live = false, bool SoftwareUi = false)
{
    internal static readonly string Store = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PixFrameWorkbench");
    internal static ResearchHost? Configured()
    {
        try
        {
            var file = new FileInfo(Path.Combine(Store, "Research.json"));
            if (!file.Exists || file.Length > 8192) return null;
            var host = JsonSerializer.Deserialize<ResearchHost>(File.ReadAllBytes(file.FullName));
            return host != null && Path.IsPathFullyQualified(host.Workspace) && Directory.Exists(host.Workspace)
                && Path.IsPathFullyQualified(host.Python) && File.Exists(host.Python)
                && Path.GetFileName(host.Python).Equals("python.exe", StringComparison.OrdinalIgnoreCase)
                && Path.IsPathFullyQualified(host.Server) && File.Exists(host.Server)
                && Path.GetFileName(host.Server) == "server.py" ? host : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException)
        { return null; }
    }

    internal static ResearchHost? For(string path)
    {
        if (Configured() is not { } host || !Path.IsPathFullyQualified(path) ||
            !Path.GetFileName(path).StartsWith("RE9_", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetExtension(path).Equals(".wpix", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)),
                Path.GetFullPath(Path.Combine(host.Workspace, "RE9Capture", "Captures")), StringComparison.OrdinalIgnoreCase))
            return null;
        return host;
    }

    internal static PixProfile Profile(string path, PixProfile? selected) =>
        For(path) == null ? PixProfile.Legacy :
        selected is PixProfile.Frame or PixProfile.Full ? selected.Value : PixProfile.Research;

    internal static void ConfigurePresentation(string path)
    {
        // Process-local WPF presentation only. PIX's D3D12 replay device is independent.
        if (For(path) is { SoftwareUi: true })
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
    }

    internal async Task<JsonNode> Analyze(string name, JsonObject arguments, object context, CancellationToken token)
    {
        // Offload large IL / DDS serialization as well as execution to avoid blocking the PIX dispatcher.
        byte[] request = await Task.Run(() => JsonSerializer.SerializeToUtf8Bytes(new { name, arguments, context },
            FrameFlowText.Json), token).ConfigureAwait(false);
        var start = new ProcessStartInfo(Python)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(Server)!,
        };
        foreach (string arg in new[] { "-I", "-B", "-X", "utf8", Server, "--workspace", Workspace, "--store", Store, "--internal" })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("无法启动 PIX 研究分析器。");
        using var registration = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(token);
            var errors = process.StandardError.ReadToEndAsync(token);
            await process.StandardInput.BaseStream.WriteAsync(request, token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            string text = await output.ConfigureAwait(false);
            string error = await errors.ConfigureAwait(false);
            if (process.ExitCode != 0 || text.Length > 1100000)
                throw new IOException("PIX 研究分析器返回异常。" + FrameFlowText.Limit(error, 220));
            var response = JsonNode.Parse(text) as JsonObject ?? throw new IOException("研究结果格式无效。");
            if (response["error"] is { } problem) throw new ArgumentException(problem.ToString());
            var result = response["data"] ?? throw new IOException("没有研究结果。");
            response.Remove("data");
            return result;
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }
}
