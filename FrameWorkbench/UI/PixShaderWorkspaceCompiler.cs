using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.PIX.Requests;

namespace FrameWorkbench;

internal static class PixShaderWorkspaceCompiler
{
    private const string RenoDxHash = "F6611ED01896D76FD8F837A863DA9D1A3B007996F49F427A82B74AF9A8931B07";
    private static string RenoDx => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "RenderDocBread", "replaylab", "tools", "decomp.exe");
    internal static bool RecoveryInstalled => File.Exists(RenoDx);
    internal static bool DxcInstalled
    {
        get { try { _ = PixDxilCompiler.FindDxc(); return true; } catch (IOException) { return false; } }
    }

    internal sealed record Result(byte[]? Binary, bool Compatible, string Diagnostics, string Compiler);

    internal static async Task<(string Source, string Diagnostics)> Recover(byte[] original, string profile, string entry, CancellationToken token)
    {
        if (!profile.Contains("_6_", StringComparison.Ordinal) || !RecoveryInstalled)
            throw new InvalidOperationException("HLSL 恢复需要捕获的 DXIL 和已安装的 RenderDocBread RenoDX 工具。");
        var tool = new FileInfo(RenoDx);
        if (tool.LinkTarget != null || ChatStore.Hash(await File.ReadAllBytesAsync(tool.FullName, token)) != RenoDxHash)
            throw new InvalidOperationException("本机 RenoDX 版本与工作区支持的工具指纹不匹配。");
        using var scratch = new Scratch();
        string input = scratch.PathFor("original.dxil"), output = scratch.PathFor("recovered.hlsl");
        await File.WriteAllBytesAsync(input, original, token);
        var process = await Run(tool.FullName, scratch.DirectoryPath, [input, output], token);
        if (process.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length is <= 0 or > PixShaderWorkspaceStore.MaxTextBytes)
            throw new InvalidOperationException("RenoDX 未生成可读取的 HLSL。" + FrameFlowText.Limit(process.Text, 800));
        string source = await File.ReadAllTextAsync(output, Encoding.UTF8, token);
        return (PixShaderSource.RewriteRecoveredEntry(source, entry), FrameFlowText.Limit(process.Text, 1500));
    }

    internal static async Task<Result> Compile(byte[] original, string target, string entry, CompileOptions options,
        string source, bool recovered, CancellationToken token)
    {
        if (target.Contains("_5_", StringComparison.Ordinal))
        {
            var result = await Task.Run(() => PixDxbcCompiler.Compile(original, entry, source), token).WaitAsync(token);
            return new(result.Bytecode, result.InterfaceMatches, result.Diagnostics, "D3DCompile");
        }
        var compiled = await PixDxilCompiler.Compile(original, options, source, token, recovered ? entry : null);
        if (compiled.Bytecode == null) return new(null, false, compiled.Diagnostics, compiled.CompilerVersion);
        string? mismatch = await CompareDxilInterface(original, compiled.Bytecode, token);
        return new(compiled.Bytecode, mismatch == null, string.Join('\n', new[] { compiled.Diagnostics, mismatch }.Where(s => !string.IsNullOrWhiteSpace(s))),
            "DXC " + compiled.CompilerVersion);
    }

    internal static bool MatchesCode(byte[] expected, byte[] actual)
    {
        var before = PixDxbcCompiler.ReadChunks(expected);
        var after = PixDxbcCompiler.ReadChunks(actual);
        if (!before.TryGetValue("DXIL", out var program)) return PixDxbcCompiler.MatchesCompiledCode(expected, actual);
        return after.TryGetValue("DXIL", out var replay) && program.Span.SequenceEqual(replay.Span);
    }

    private static async Task<string?> CompareDxilInterface(byte[] original, byte[] candidate, CancellationToken token)
    {
        var before = PixDxbcCompiler.ReadChunks(original);
        var after = PixDxbcCompiler.ReadChunks(candidate);
        foreach (string name in new[] { "ISG1", "OSG1", "PSG1", "RTS0" })
        {
            bool left = before.TryGetValue(name, out var a), right = after.TryGetValue(name, out var b);
            if (left != right || !a.Span.SequenceEqual(b.Span)) return $"DXIL 接口不匹配：{name}。";
        }

        string dxc = PixDxilCompiler.FindDxc();
        using var scratch = new Scratch();
        string originalFile = scratch.PathFor("original.dxil"), candidateFile = scratch.PathFor("candidate.dxil");
        await File.WriteAllBytesAsync(originalFile, original, token);
        await File.WriteAllBytesAsync(candidateFile, candidate, token);
        var leftDump = await Run(dxc, scratch.DirectoryPath, ["-dumpbin", originalFile], token);
        var rightDump = await Run(dxc, scratch.DirectoryPath, ["-dumpbin", candidateFile], token);
        if (leftDump.ExitCode != 0 || rightDump.ExitCode != 0 ||
            !TryLayout(leftDump.Text, out var leftLayout) || !TryLayout(rightDump.Text, out var rightLayout))
            return "无法从 DXC 核实 DXIL 资源与缓冲区布局。";
        return leftLayout.SequenceEqual(rightLayout, StringComparer.Ordinal) ? null : "DXIL 资源寄存器或缓冲区物理布局不匹配。";
    }

    internal static bool TryLayout(string text, out string[] layout)
    {
        layout = [];
        var markers = Regex.Match(text, @"(?ms)^; Resource Bindings:\s*\r?\n(?<table>.*?)(?=^;\s*\r?\n;\s*\r?\n|^target )");
        if (!markers.Success) return false;
        var rows = new List<string>();
        foreach (string line in markers.Groups["table"].Value.Split('\n'))
        {
            string content = line.TrimStart(';').Trim();
            if (content.Length == 0 || content.StartsWith("Name ", StringComparison.Ordinal) || content.StartsWith('-')) continue;
            var row = Regex.Match(content, @"^(?<name>\S+)\s+(?<kind>\S+)\s+(?<format>\S+)\s+(?<dimension>\S+)\s+\S+\s+(?<register>\w+)(?:\s*,\s*(?<space>space\d+))?\s+(?<count>\S+)\s*$");
            if (!row.Success) return false;
            string key = string.Join(' ', new[] { "kind", "format", "dimension", "register", "space", "count" }
                .Select(field => row.Groups[field].Value));
            rows.Add(key);
            if (row.Groups["kind"].Value != "cbuffer") continue;
            string name = Regex.Escape(row.Groups["name"].Value);
            var buffer = Regex.Match(text, $@"(?ms)^; cbuffer {name}\s*\r?\n(?<fields>.*?)^;\s*\}}\s*\r?$", RegexOptions.CultureInvariant);
            if (!buffer.Success) return false;
            var fields = Regex.Matches(buffer.Groups["fields"].Value,
                @"(?m)^;\s*(?<declaration>[^;\r\n]+);\s*;\s*Offset:\s*(?<offset>\d+)(?:\s+Size:\s*(?<size>\d+))?");
            if (fields.Count == 0 || !fields.Any(field => field.Groups["size"].Success)) return false;
            foreach (Match field in fields)
            {
                string declaration = Regex.Replace(field.Groups["declaration"].Value.Trim(), @"\b[A-Za-z_]\w*(?=\s*(?:\[|$))", "").Trim();
                rows.Add(key + ":" + field.Groups["offset"].Value + ":" + field.Groups["size"].Value + ":" + declaration);
            }
        }
        layout = rows.Order(StringComparer.Ordinal).ToArray();
        return true;
    }

    private static async Task<(int ExitCode, string Text)> Run(string exe, string directory, string[] args, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var info = new ProcessStartInfo(exe) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in args) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("无法启动着色器工具。");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, (await stdout) + "\n" + (await stderr));
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            if (!token.IsCancellationRequested) throw new IOException("着色器工具运行超时。");
            throw;
        }
    }

    private sealed class Scratch : IDisposable
    {
        internal string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "PixShader-" + Guid.NewGuid().ToString("N"));
        internal Scratch() => Directory.CreateDirectory(DirectoryPath);
        internal string PathFor(string name) => Path.Combine(DirectoryPath, name);
        public void Dispose()
        {
            foreach (string file in Directory.EnumerateFiles(DirectoryPath)) File.Delete(file);
            Directory.Delete(DirectoryPath);
        }
    }
}
