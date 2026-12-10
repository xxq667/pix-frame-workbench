using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FrameWorkbench;

internal sealed record PixUnrealJob(string Id, string ProjectId, string Kind, string Status, string Engine,
    DateTimeOffset CreatedUtc, JsonObject? Result = null, string? Diagnostic = null);

internal static class PixUnrealJobs
{
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PixFrameWorkbench", "UnrealJobs");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> Active = new(StringComparer.Ordinal);

    internal static PixUnrealJob Probe(PixProject project, PixUnrealEditor editor) =>
        Queue(project, editor, "probe", null, null, null);

    internal static async Task<PixUnrealJob> Restore(PixProject project, PixUnrealEditor editor, string bundleId,
        string captureHash, JsonObject recipe, CancellationToken token)
    {
        PixUnrealRecipe.Validate(recipe);
        var bundle = await PixRestorationBundle.Read(bundleId, token).ConfigureAwait(false);
        if (bundle.CaptureSha256 != captureHash)
            throw new ArgumentException("该还原包不属于当前 PIX 捕获。");
        foreach (var mesh in PixUnrealRecipe.Items(recipe, "meshes"))
            Export(bundle, mesh["exportId"]!.ToString(), "mesh", ".glb");
        foreach (var texture in PixUnrealRecipe.Items(recipe, "textures"))
            Export(bundle, texture["exportId"]!.ToString(), "texture", ".png");
        token.ThrowIfCancellationRequested();
        return Queue(project, editor, "restore", bundle, recipe, null);
    }

    internal static PixUnrealJob Render(PixProject project, PixUnrealEditor editor, string id)
    {
        var original = Read(project, id);
        if (original is not { Kind: "restore", Status: "completed" } ||
            original.Result?["level"]?.GetValue<string>() != Level(id))
            throw new ArgumentException("请选择已经生成关卡的 UE 还原作业。");
        var request = ReadObject(Path.Combine(Folder(project, id), "request.json"));
        var recipe = request["recipe"]?.DeepClone().AsObject() ?? throw new IOException("找不到原始 UE 还原配方。");
        return Queue(project, editor, "render", null, recipe, id);
    }

    internal static PixUnrealJob Read(PixProject project, string id)
    {
        project.UnrealDescriptor();
        string path = Path.Combine(Folder(project, id), "job.json");
        if (!File.Exists(path) || new FileInfo(path).Length > 512 * 1024)
            throw new IOException("当前工程中找不到该 UE 作业。");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var state = JsonSerializer.Deserialize<PixUnrealJob>(stream, Json);
        if (state == null || state.Id != id || state.ProjectId != project.Id)
            throw new InvalidDataException("UE 作业回执与所选工程不匹配。");

        if ((state.Status is "queued" or "running") && !Active.ContainsKey(id))
        {
            using var lease = TryLease(project.UnrealDescriptor());
            if (lease != null)
                state = state with { Status = "interrupted", Diagnostic = "PIX 作业宿主已退出。此记录保留当时的日志和已保存的产物。" };
        }
        return state;
    }

    internal static PixUnrealJob Cancel(PixProject project, string id)
    {
        var state = Read(project, id);
        if (Active.TryGetValue(id, out var cancellation))
        {
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { return Read(project, id); }
            var latest = Read(project, id);
            return latest.Status is "queued" or "running" ? latest with { Status = "cancelling" } : latest;
        }
        return state;
    }

    internal static JsonNode Result(PixProject project, PixUnrealJob state) =>
        JsonSerializer.SerializeToNode(new { job = state, artifactDirectory = Folder(project, state.Id) }, Json)!;

    private static PixUnrealJob Queue(PixProject project, PixUnrealEditor editor, string kind,
        PixRestorationBundle? bundle, JsonObject? recipe, string? previous)
    {
        if (!editor.BatchAvailable)
            throw new InvalidOperationException("该编辑器缺少 Unreal Python 或 Interchange 插件。");
        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string folder = Folder(project, id);
        Directory.CreateDirectory(folder);
        var state = new PixUnrealJob(id, project.Id, kind, "queued", editor.Version, DateTimeOffset.UtcNow);
        var cancel = new CancellationTokenSource();
        WriteState(folder, state);
        if (!Active.TryAdd(id, cancel))
            throw new InvalidOperationException("UE 作业 ID 已存在。");
        _ = Task.Run(() => Execute(project, editor, state, bundle, recipe?.DeepClone().AsObject(), previous, cancel));
        return state;
    }

    private static async Task Execute(PixProject project, PixUnrealEditor editor, PixUnrealJob state,
        PixRestorationBundle? bundle, JsonObject? recipe, string? previous, CancellationTokenSource cancellation)
    {
        string folder = Folder(project, state.Id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(25));
        var token = timeout.Token;
        FileStream? lease = null;
        try
        {
            lease = TryLease(editor.ProjectFile) ?? throw new InvalidOperationException("目标 UE 工程已有 PIX 作业正在执行。");
            await editor.RequireProjectClosed(token).ConfigureAwait(false);
            string content = Path.Combine(project.Root, "Content", "PixRestoration", "R_" + (previous ?? state.Id));
            PixProject.RejectRedirected(content);
            if (state.Kind != "probe" && (state.Kind == "restore" ? Directory.Exists(content) : !Directory.Exists(content)))
                throw new IOException("目标 UE 资产目录状态与作业不一致。");
            var request = new JsonObject
            {
                ["nonce"] = state.Id, ["kind"] = state.Kind, ["project"] = editor.ProjectFile, ["engine"] = editor.Version,
                ["assetRoot"] = $"/Game/PixRestoration/R_{previous ?? state.Id}", ["level"] = Level(previous ?? state.Id),
                ["recipe"] = recipe, ["bundleId"] = bundle?.Id, ["baseJobId"] = previous,
            };
            if (bundle != null)
                request["files"] = await StageInputs(folder, bundle, recipe!, token).ConfigureAwait(false);
            string requestPath = Path.Combine(folder, "request.json");
            WriteJson(requestPath, request.ToJsonString());
            token.ThrowIfCancellationRequested();
            WriteState(folder, state with { Status = "running" });

            string script = Path.Combine(folder, "restore.py");
            await using (var source = typeof(PixUnrealJobs).Assembly.GetManifestResourceStream("PixUnreal/restore.py")
                ?? throw new IOException("安装缺少 UE 还原适配器。"))
            await using (var file = new FileStream(script, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024, true))
                await source.CopyToAsync(file, token).ConfigureAwait(false);
            string log = Path.Combine(folder, "editor.log");
            int exit = await RunEditor(project, editor, script, requestPath, log, token).ConfigureAwait(false);
            var result = ReadObject(Path.Combine(folder, "editor-receipt.json"));
            if (result["nonce"]?.GetValue<string>() != state.Id)
                throw new InvalidDataException("UE 回执与作业 ID 不符。");
            result.Remove("nonce");
            if (exit != 0 || result["status"]?.GetValue<string>() != "ok")
                throw new InvalidOperationException(result["diagnostic"]?.GetValue<string>() ?? $"Unreal Editor 退出码 {exit}。");
            bool d3d12 = false;
            foreach (string line in File.ReadLines(log))
            {
                d3d12 |= line.Contains("LogD3D12RHI:", StringComparison.Ordinal) &&
                    line.Contains("Creating D3D12 RHI", StringComparison.Ordinal);
                if (state.Kind != "probe" && line.Contains(request["assetRoot"]!.ToString(), StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("Failed to compile Material", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(line.Trim());
            }
            if (!d3d12)
                throw new InvalidOperationException("UE 日志未确认 D3D12 RHI 启动。");
            result["rhi"] = "D3D12";
            if (bundle != null) result["bundleId"] = bundle.Id;
            if (previous != null) result["baseJobId"] = previous;
            WriteState(folder, state with { Status = "completed", Result = result });
        }
        catch (OperationCanceledException)
        {
            WriteState(folder, state with { Status = cancellation.IsCancellationRequested ? "cancelled" : "failed",
                Diagnostic = cancellation.IsCancellationRequested ? "UE 作业已取消。" : "UE 作业执行超过 25 分钟。" });
        }
        catch (Exception ex)
        {
            WriteState(folder, state with { Status = "failed", Diagnostic = ex.Message });
        }
        finally
        {
            lease?.Dispose();
            Active.TryRemove(state.Id, out _);
            cancellation.Dispose();
        }
    }

    private static async Task<JsonObject> StageInputs(string folder, PixRestorationBundle bundle, JsonObject recipe, CancellationToken token)
    {
        string inputRoot = Path.Combine(folder, "Inputs");
        Directory.CreateDirectory(inputRoot);
        var files = new JsonObject();
        foreach (var item in PixUnrealRecipe.Items(recipe, "meshes").Concat(PixUnrealRecipe.Items(recipe, "textures")))
        {
            string id = item["exportId"]!.ToString();
            if (files.ContainsKey(id)) continue;
            var export = bundle.Exports.Single(receipt => receipt.JobId == id);
            string payload = PixRestorationBundle.PayloadName(export);
            string name = "pix_" + payload;
            string destination = Path.Combine(inputRoot, name);
            await PixExportStore.CopyVerified(Path.Combine(PixRestorationBundle.Folder(bundle.Id), payload),
                destination, export, token).ConfigureAwait(false);
            files[id] = new JsonObject { ["file"] = name, ["sha256"] = export.Sha256 };
        }
        return files;
    }

    private static async Task<int> RunEditor(PixProject project, PixUnrealEditor editor, string script,
        string request, string log, CancellationToken token)
    {
        var start = new ProcessStartInfo(editor.Executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = project.Root,
        };
        foreach (string argument in new[] { editor.ProjectFile, "-d3d12", "-unattended", "-NoSplash",
            "-RenderOffscreen", "-NoSound", "-NoSourceControl", "-NoAutoSave", "-abslog=" + log,
            "-EnablePlugins=" + string.Join(',', editor.Plugins), "-ExecutePythonScript=" + script })
            start.ArgumentList.Add(argument);
        start.Environment["PIX_UNREAL_REQUEST"] = request;
        using var process = Process.Start(start) ?? throw new IOException("无法启动 Unreal Editor。");
        try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        return process.ExitCode;
    }

    private static void Export(PixRestorationBundle bundle, string id, string kind, string suffix)
    {
        if (!bundle.Exports.Any(export => export.JobId == id && export.Kind == kind && Path.GetExtension(export.FileName) == suffix))
            throw new ArgumentException($"还原包中的 {id} 必须是 {suffix} {kind} 导出。");
    }

    private static FileStream? TryLease(string descriptor)
    {
        string locks = Path.Combine(Root, "Locks");
        Directory.CreateDirectory(locks);
        string id = ChatStore.Hash(Encoding.UTF8.GetBytes(descriptor.ToUpperInvariant()));
        try { return new FileStream(Path.Combine(locks, id + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return null; }
    }

    private static string Folder(PixProject project, string id)
    {
        if (!Regex.IsMatch(id, @"\A[A-F0-9]{64}\z")) throw new ArgumentException("UE 作业 ID 无效。");
        return Path.Combine(Root, project.Id, id);
    }

    private static string Level(string id) => $"/Game/PixRestoration/R_{id}/Maps/Restoration";

    private static JsonObject ReadObject(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 512 * 1024)
            throw new IOException($"未找到有效的 UE 作业文件 {file.Name}。");
        return JsonNode.Parse(File.ReadAllText(path))!.AsObject();
    }

    private static void WriteState(string folder, PixUnrealJob state) =>
        WriteJson(Path.Combine(folder, "job.json"), JsonSerializer.Serialize(state, Json));

    private static void WriteJson(string path, string text)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
