using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.PIX.Requests;

namespace FrameWorkbench;

internal static class PixDxilCompiler
{
    private static readonly HashSet<string> SupportedFlags = new(StringComparer.Ordinal)
    {
        "-Od", "-O0", "-O1", "-O2", "-O3", "-Zi", "-Zpr", "-Zpc", "-Ges", "-Gis", "-WX",
        "-denorm", "-HV", "-enable-16bit-types", "-all_resources_bound", "-res-may-alias",
        "-flegacy-macro-expansion", "-flegacy-resource-reservation", "-Qstrip_debug", "-Qstrip_reflect",
    };

    internal static async Task<(byte[]? Bytecode, string Diagnostics, string CompilerVersion)> Compile(
        byte[] original, CompileOptions captured, string source, CancellationToken token, string? recoveredEntry = null)
    {
        string? profile = PixDxbcCompiler.CapturedProfile(original);
        string? entry = recoveredEntry ?? captured.HlslEntry;
        if (profile == null || !Regex.IsMatch(profile, @"\A(?:ps|vs|gs|hs|ds|cs|ms|as)_6_[0-9]+\z") ||
            (!string.IsNullOrWhiteSpace(captured.HlslTarget) && !string.Equals(profile, captured.HlslTarget, StringComparison.OrdinalIgnoreCase)) ||
            (recoveredEntry == null && string.IsNullOrWhiteSpace(captured.HlslTarget)) ||
            string.IsNullOrWhiteSpace(entry) || !Regex.IsMatch(entry, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z") ||
            (recoveredEntry == null && (captured.RecompileFromIL || captured.ViaDxil)))
            throw new ArgumentException("DXC 候选需要实际捕获的 SM6 阶段、入口和目标参数。");

        string normalized = Regex.Replace(source, @"\\\r?\n", "");
        normalized = Regex.Replace(normalized, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        if (Regex.IsMatch(normalized, @"(?m)^\s*(?:#|%:)\s*include\b", RegexOptions.CultureInvariant))
            throw new ArgumentException("请提供已展开 include 的自包含 HLSL。");
        var arguments = CompilerFlags(captured);
        string compiler = FindDxc();
        string version = FileVersionInfo.GetVersionInfo(compiler).FileVersion ?? new FileInfo(compiler).Directory!.Parent!.Name;
        string work = Path.Combine(Path.GetTempPath(), "PixDxc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        string input = Path.Combine(work, "candidate.hlsl"), output = Path.Combine(work, "candidate.dxil");
        try
        {
            await File.WriteAllTextAsync(input, source, new UTF8Encoding(false, true), token).ConfigureAwait(false);
            var start = new ProcessStartInfo(compiler)
            {
                WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true,
            };
            foreach (var argument in arguments.Concat(new[] { "-T", profile, "-E", entry, "-Fo", output, input }))
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new IOException("无法启动 DXC。");
            var stdout = process.StandardOutput.ReadToEndAsync(token);
            var stderr = process.StandardError.ReadToEndAsync(token);
            try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
                throw;
            }
            string diagnostics = FrameFlowText.Limit(string.Join("\n", await stderr.ConfigureAwait(false), await stdout.ConfigureAwait(false)).Trim(), 6000);
            if (process.ExitCode != 0 || !File.Exists(output))
                return (null, string.IsNullOrWhiteSpace(diagnostics) ? $"DXC 退出码 {process.ExitCode}。" : diagnostics, version);
            if (new FileInfo(output).Length > 32 * 1024 * 1024)
                throw new InvalidDataException("DXC 候选超过 32 MiB。");
            byte[] candidate = await File.ReadAllBytesAsync(output, token).ConfigureAwait(false);
            if (PixDxbcCompiler.CapturedProfile(candidate) != profile)
                throw new InvalidDataException("DXC 输出的 Shader Model 或阶段与捕获不符。");
            return (candidate, diagnostics, version);
        }
        finally
        {
            File.Delete(input);
            File.Delete(output);
            Directory.Delete(work);
        }
    }

    private static List<string> CompilerFlags(CompileOptions captured)
    {
        var result = new List<string>();
        var flags = PixUnrealEditor.WindowsArguments(captured.HlslFlags ?? "");
        for (int index = 0; index < flags.Length; index++)
        {
            string flag = flags[index].StartsWith('/') ? "-" + flags[index][1..] : flags[index];
            if (flag is "-D" or "-E" or "-T" or "-HV" or "-denorm")
            {
                if (++index >= flags.Length) throw new ArgumentException($"捕获的 DXC 参数 {flag} 缺少值。");
                string value = flags[index];
                if (flag == "-E" && value == captured.HlslEntry ||
                    flag == "-T" && value.Equals(captured.HlslTarget, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (flag == "-D")
                {
                    AddDefine(value);
                    continue;
                }
                if ((flag == "-HV" && Regex.IsMatch(value, @"\A20[0-9]{2}\z")) ||
                    (flag == "-denorm" && value is "any" or "ftz" or "preserve"))
                {
                    result.Add(flag);
                    result.Add(value);
                    continue;
                }
            }
            if (flag.StartsWith("-D", StringComparison.Ordinal) && flag.Length > 2)
                AddDefine(flag[2..]);
            else if (SupportedFlags.Contains(flag) && flag is not ("-HV" or "-denorm"))
                result.Add(flag);
            else
                throw new ArgumentException($"当前 DXC 候选无法复用捕获参数 {FrameFlowText.Limit(flag, 80)}。");
        }
        foreach (var define in captured.Defines ?? [])
            AddDefine(string.IsNullOrEmpty(define.Value) ? define.Name : define.Name + "=" + define.Value);
        return result;

        void AddDefine(string value)
        {
            if (!Regex.IsMatch(value, @"\A[A-Za-z_][A-Za-z0-9_]*(?:=[^\r\n\0]*)?\z"))
                throw new ArgumentException("捕获的 Shader 宏格式无法安全传给 DXC。");
            string argument = "-D" + value;
            if (!result.Contains(argument, StringComparer.Ordinal)) result.Add(argument);
        }
    }

    internal static string FindDxc()
    {
        string kits = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits", "10", "bin");
        if (Directory.Exists(kits))
        {
            var candidate = Directory.EnumerateDirectories(kits)
                .Select(path => (Path: path, Version: Version.TryParse(Path.GetFileName(path), out var version) ? version : null))
                .Where(sdk => sdk.Version != null).OrderByDescending(sdk => sdk.Version)
                .Select(sdk => Path.Combine(sdk.Path, "x64", "dxc.exe")).FirstOrDefault(File.Exists);
            if (candidate != null) return candidate;
        }
        throw new IOException("找不到 Windows SDK x64 dxc.exe。");
    }
}
