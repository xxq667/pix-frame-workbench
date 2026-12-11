using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;

namespace FrameWorkbench;

internal static class PixIsolatedShaderReplay
{
    private const string EnvironmentKey = "PIX_FRAME_WORKBENCH_SHADER_REPLAY";
    private static readonly string Suite = Path.Combine(AppContext.BaseDirectory, "ShaderReplay");
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PixFrameWorkbench", "ShaderReplay");
    private static readonly SemaphoreSlim Gpu = new(1);

    internal sealed record Variant(byte[] PixelShader, byte[] VertexShader, byte[] Candidate);
    internal sealed record Render(byte[] Png, string TargetSha256, string? CandidateSha256, int PipelineHits);

    internal static bool Installed => File.Exists(Path.Combine(Suite, "ShaderReplay.json")) &&
        File.Exists(Path.Combine(Suite, "pix12.dll")) && File.Exists(Path.Combine(Suite, "pixtool.exe"));

    internal static async Task<Render> ReadTarget(string capturePath, PixShaderWorkspaceAnchor anchor, int slot, Variant? variant,
        CancellationToken token)
    {
        if (!Installed || anchor.Stage != "PS" || slot is < 0 or > 7)
            throw new InvalidOperationException("当前安装需要 PIX 2611.19 隔离回放套件和明确的 PS 颜色输出槽。");
        if (variant != null && (ChatStore.Hash(variant.PixelShader) != anchor.ShaderSha256 ||
            PixDxbcCompiler.CapturedProfile(variant.Candidate) != anchor.Profile || variant.VertexShader.Length == 0))
            throw new InvalidOperationException("隔离回放候选与原始着色器及管线不匹配。");
        await Gpu.WaitAsync(token);
        string scratch = Path.Combine(Root, "Jobs", Guid.NewGuid().ToString("N"));
        string log = Path.Combine(scratch, "shader-replay.log"), dds = Path.Combine(scratch, "target.dds");
        string ps = Path.Combine(scratch, "original.ps"), vs = Path.Combine(scratch, "original.vs"), candidate = Path.Combine(scratch, "candidate.ps");
        try
        {
            await VerifySuite(token);
            string capture = await CaptureCopy(capturePath, anchor.CaptureSha256, token);
            Directory.CreateDirectory(scratch);
            if (variant != null)
            {
                await File.WriteAllBytesAsync(ps, variant.PixelShader, token);
                await File.WriteAllBytesAsync(vs, variant.VertexShader, token);
                await File.WriteAllBytesAsync(candidate, variant.Candidate, token);
            }
            var start = new ProcessStartInfo(Path.Combine(Suite, "pixtool.exe"))
            {
                WorkingDirectory = Suite, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            start.Environment.Remove(EnvironmentKey);
            if (variant != null) start.Environment[EnvironmentKey] = scratch;
            string idArgument = FormattableString.Invariant($"--global-id={anchor.GlobalId}");
            string slotArgument = FormattableString.Invariant($"--rtv={slot}");
            foreach (string argument in new[] { "--log=off", "open-capture", capture, "--disable-gpu-plugins",
                "save-resource", dds, idArgument, slotArgument })
                start.ArgumentList.Add(argument);
            await Run(start, token);
            if (!File.Exists(dds) || new FileInfo(dds).Length is < 148 or > 150 * 1024 * 1024)
                throw new InvalidOperationException("隔离 PIX 回放未返回完整的同槽原生 DDS。");
            int hits = 0;
            if (variant != null)
            {
                if (!File.Exists(log) || new FileInfo(log).Length > 64 * 1024)
                    throw new InvalidOperationException("隔离 PIX 回放未报告目标管线命中。");
                var operations = (await File.ReadAllLinesAsync(log, token)).Select(line => line.Split('\t')).ToArray();
                var matches = operations.Where(line => line.Length == 3 && line[1] is "stream-override" or "graphics-override").ToArray();
                hits = matches.Length;
                if (matches is not [[var process, _, "0"]] || !int.TryParse(process, out _))
                    throw new InvalidOperationException($"隔离 PIX 回放需要恰好一个成功创建的目标 PSO。实际命中 {hits} 个。");
            }
            byte[] data = await File.ReadAllBytesAsync(dds, token);
            byte[] image = await Task.Run(() => PixRenderComparison.PreviewColorTargetDds(data, token), token);
            return new(image, ChatStore.Hash(data), variant == null ? null : ChatStore.Hash(variant.Candidate), hits);
        }
        finally
        {
            try
            {
                if (Directory.Exists(scratch))
                {
                    foreach (string file in new[] { log, dds, ps, vs, candidate }) File.Delete(file);
                    Directory.Delete(scratch);
                }
            }
            finally { Gpu.Release(); }
        }
    }

    private static async Task VerifySuite(CancellationToken token)
    {
        string manifestPath = Path.Combine(Suite, "ShaderReplay.json");
        if (new FileInfo(manifestPath).Length > 4096) throw new InvalidDataException("隔离 PIX 回放套件的版本回执无效。");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath, token));
        if (manifest?["pixVersion"]?.ToString() != "2611.19") throw new InvalidDataException("隔离回放套件需要 PIX 2611.19。");
        foreach (var (file, key) in new[] { ("pix12.dll", "adapterSha256"), ("WinPixCaptureReplay.dll", "replaySha256"), ("pixtool.exe", "toolSha256") })
            if (await PixExportStore.CaptureHash(Path.Combine(Suite, file), token) != manifest[key]?.ToString())
                throw new InvalidDataException("隔离 PIX 回放套件文件与安装回执不匹配。");
    }

    private static async Task<string> CaptureCopy(string source, string expected, CancellationToken token)
    {
        if (expected.Length != 64 || !expected.All(char.IsAsciiHexDigitUpper)) throw new ArgumentException("捕获指纹无效。");
        string directory = Path.Combine(Root, "Captures", expected);
        Directory.CreateDirectory(directory);
        string copy = Path.Combine(directory, "capture.wpix");
        if (File.Exists(copy))
        {
            if (await PixExportStore.CaptureHash(copy, token) == expected) return copy;
            throw new InvalidDataException("现有隔离回放副本与原始捕获指纹不匹配。");
        }
        string staging = copy + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 128 * 1024, true))
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true))
                await input.CopyToAsync(output, token);
            if (await PixExportStore.CaptureHash(staging, token) != expected)
                throw new InvalidDataException("生成隔离回放副本时原始捕获已变化。");
            try { File.Move(staging, copy); }
            catch (IOException) when (File.Exists(copy))
            {
                if (await PixExportStore.CaptureHash(copy, token) != expected) throw;
            }
            return copy;
        }
        finally { File.Delete(staging); }
    }

    private static async Task Run(ProcessStartInfo start, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var process = Process.Start(start) ?? throw new IOException("无法启动隔离 PIX 回放。");
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            var log = (await stdout) + "\n" + (await stderr);
            if (process.ExitCode != 0)
                throw new InvalidOperationException("隔离 PIX 回放失败。" + FrameFlowText.Limit(log, 1300));
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            if (!token.IsCancellationRequested) throw new IOException("隔离 PIX 回放超时。");
            throw;
        }
    }
}
