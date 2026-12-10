using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FrameWorkbench;

internal sealed record PixUnrealJobOrigin(string TurnId, string CaptureId, long ReplayVersion, int? ReplayModId)
{
    [System.Text.Json.Serialization.JsonIgnore] internal string[] ResumeJobIds { get; init; } = [];
}
internal sealed record PixUnrealJob(string Id, string ProjectId, string Kind, string Status, string Engine,
    DateTimeOffset CreatedUtc, JsonObject? Result = null, string? Diagnostic = null)
{
    public PixUnrealJobOrigin? Origin { get; init; }
    public string? TargetLevel { get; init; }
    public string? ReferenceExportId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SubmissionKey { get; init; }
}

internal static class PixUnrealJobs
{
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PixFrameWorkbench", "UnrealJobs");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> Active = new(StringComparer.Ordinal);
    private static readonly object ReceiptIo = new();

    internal static PixUnrealJob Probe(PixProject project, PixUnrealEditor editor, PixUnrealJobOrigin? origin = null) =>
        Queue(project, editor, "probe", null, null, null, origin: origin);

    internal static PixUnrealJob CopyLevelMaterials(PixProject project, PixUnrealEditor editor, JsonObject arguments, PixUnrealJobOrigin? origin = null) =>
        Queue(project, editor, "copy-level-materials", null, arguments, null, origin: origin);

    internal static PixUnrealJob ApplyEditorEdit(PixProject project, PixUnrealEditor editor, JsonObject arguments, PixUnrealImport? import,
        PixUnrealJobOrigin? origin = null) => Queue(project, editor, "editor-edit", null, arguments, null, import: import, origin: origin);

    internal static PixUnrealJob RunPython(PixProject project, PixUnrealEditor editor, JsonObject arguments, PixUnrealScriptGrant grant,
        PixUnrealJobOrigin? origin = null)
    {
        grant.Check(project.Id);
        string code = arguments["code"]!.GetValue<string>();
        if (code.Contains('\0') || Encoding.UTF8.GetByteCount(code) > 32768)
            throw new ArgumentException("UE Python 源码须为不超过 32 KiB 的文本。");
        return Queue(project, editor, "editor-python", null, arguments, null, grant: grant, origin: origin);
    }

    private static string? LiveOperation(string kind) => kind switch
    {
        "copy-level-materials" => "apply", "editor-edit" => "edit-apply", "editor-python" => "python", _ => null,
    };

    internal static PixUnrealJob CompareRender(PixProject project, PixUnrealEditor editor, PixExportReceipt reference, JsonObject arguments,
        PixUnrealJobOrigin? origin = null)
    {
        PixRenderComparison.ValidateReference(reference, arguments["stage"]!.GetValue<string>());
        if (!editor.Plugins.Contains("PythonScriptPlugin", StringComparer.Ordinal))
            throw new InvalidOperationException("该编辑器缺少 UE Python 插件。");
        return Queue(project, editor, "compare-render", null, arguments, null, reference, origin: origin);
    }

    internal static Task<byte[]> ComparisonPreview(PixProject project, PixUnrealJob state, string image, CancellationToken token) =>
        Task.Run(() => PixRenderComparison.Preview(Folder(project, state.Id), state.Result!, image, token), token);

    internal static async Task<PixUnrealJob> Restore(PixProject project, PixUnrealEditor editor, string bundleId,
        string captureHash, JsonObject recipe, CancellationToken token, PixUnrealJobOrigin? origin = null)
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
        return Queue(project, editor, "restore", bundle, recipe, null, origin: origin);
    }

    internal static PixUnrealJob Render(PixProject project, PixUnrealEditor editor, string id, PixUnrealJobOrigin? origin = null)
    {
        var original = Read(project, id);
        if (original is not { Kind: "restore", Status: "completed" } ||
            original.Result?["level"]?.GetValue<string>() != Level(id))
            throw new ArgumentException("请选择已经生成关卡的 UE 还原作业。");
        var request = ReadObject(Path.Combine(Folder(project, id), "request.json"));
        var recipe = request["recipe"]?.DeepClone().AsObject() ?? throw new IOException("找不到原始 UE 还原配方。");
        return Queue(project, editor, "render", null, recipe, id, origin: origin);
    }

    internal static PixUnrealJob Read(PixProject project, string id)
    {
        project.UnrealDescriptor();
        string path = Path.Combine(Folder(project, id), "job.json");
        if (!File.Exists(path) || new FileInfo(path).Length > 512 * 1024)
            throw new IOException("当前工程中找不到该 UE 作业。");
        var state = ReadState();

        if ((state.Status is "queued" or "running") && !Active.ContainsKey(id))
        {
            using var lease = TryLease(project.UnrealDescriptor());
            if (lease != null)
            {
                state = ReadState();
                if (state.Status is "queued" or "running" && !Active.ContainsKey(id))
                    state = state.Status == "running" && LiveOperation(state.Kind) != null
                        ? state with { Status = "unconfirmed", Diagnostic = "PIX 作业宿主已退出。请检查目标资产后再决定是否重试。" }
                        : state with { Status = "interrupted", Diagnostic = "PIX 作业宿主已退出。此记录保留当时的日志和已保存的产物。" };
            }
        }
        if (LiveOperation(state.Kind) != null && state.Status == "unconfirmed" &&
            PixUnrealLive.Recover(Folder(project, id), state) is { } receipt)
            return CompleteCopy(state, receipt);
        return state;

        PixUnrealJob ReadState()
        {
            lock (ReceiptIo)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var current = JsonSerializer.Deserialize<PixUnrealJob>(stream, Json);
                if (current == null || current.Id != id || current.ProjectId != project.Id)
                    throw new InvalidDataException("UE 作业回执与所选工程不匹配。");
                return current;
            }
        }
    }

    internal static PixUnrealJob Cancel(PixProject project, string id)
    {
        var state = Read(project, id);
        if (LiveOperation(state.Kind) != null && state.Status is "queued" or "running")
            throw new InvalidOperationException("写入提交后由正在运行的 UE 编辑器处理，请等待回执。");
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

    internal static string ArtifactDirectory(PixProject project, string id) => Folder(project, id);

    internal static async Task<PixUnrealJob[]> ResumeJobs(PixProject project, ChatTarget target, string turnId,
        IReadOnlyList<PixExportReceipt> verifiedExports, CancellationToken token)
    {
        string projectFolder = Path.Combine(Root, project.Id);
        if (!Directory.Exists(projectFolder)) return [];
        string captureId = ChatStore.CaptureId(target.Capture);
        var recovered = new List<PixUnrealJob>();
        foreach (string folder in Directory.EnumerateDirectories(projectFolder))
        {
            token.ThrowIfCancellationRequested();
            string id = Path.GetFileName(folder);
            if (!Regex.IsMatch(id, @"\A[A-F0-9]{64}\z")) continue;
            try
            {
                // Read the identity first, so only selected receipts participate in orphan detection.
                JsonObject json;
                lock (ReceiptIo) json = ReadObject(Path.Combine(folder, "job.json"));
                var purpose = json["origin"];
                if (purpose != null)
                {
                    if (purpose["turnId"]?.ToString() == turnId && purpose["captureId"]?.ToString() == captureId &&
                        purpose["replayVersion"]?.GetValue<long>() == target.Modification &&
                        purpose["replayModId"]?.GetValue<int>() == target.ReplayModId)
                        recovered.Add(Read(project, id));
                    continue;
                }
                if (json["kind"]?.ToString() != "compare-render" || verifiedExports.Count == 0) continue;
                string? exportId = json["result"]?["comparison"]?["reference"]?["jobId"]?.ToString();
                var reference = verifiedExports.FirstOrDefault(export => export.JobId == exportId);
                if (reference == null)
                {
                    foreach (string file in new[] { "reference-native.dds", "reference-native.png" })
                    {
                        var source = new FileInfo(Path.Combine(folder, file));
                        if (!source.Exists || !verifiedExports.Any(export => export.Bytes == source.Length)) continue;
                        await using var stream = File.OpenRead(source.FullName);
                        string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
                        reference = verifiedExports.FirstOrDefault(export => export.Bytes == source.Length && export.Sha256 == hash);
                        if (reference != null) break;
                    }
                }
                if (reference != null)
                    recovered.Add(Read(project, id) with { ReferenceExportId = reference.JobId });
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException) { }
        }
        return recovered.OrderBy(job => job.CreatedUtc).ToArray();
    }

    private static PixUnrealJob Queue(PixProject project, PixUnrealEditor editor, string kind,
        PixRestorationBundle? bundle, JsonObject? recipe, string? previous, PixExportReceipt? reference = null,
        PixUnrealScriptGrant? grant = null, PixUnrealImport? import = null, PixUnrealJobOrigin? origin = null)
    {
        if (LiveOperation(kind) == null && kind != "compare-render" && !editor.BatchAvailable)
            throw new InvalidOperationException("该编辑器缺少 Unreal Python 或 Interchange 插件。");
        string? submission = origin != null && kind is ("restore" or "copy-level-materials" or "editor-edit" or "editor-python")
            ? ChatStore.Hash(JsonSerializer.SerializeToUtf8Bytes(new { kind, bundle = bundle?.Id, source = import?.Sha256, recipe = Ordered(recipe) })) : null;
        if (submission != null)
        {
            foreach (string priorId in origin!.ResumeJobIds.Reverse())
            {
                PixUnrealJob prior;
                try { prior = Read(project, priorId); }
                catch (Exception error) when (error is IOException or ArgumentException or JsonException) { continue; }
                if (prior.Origin is { } old && old.CaptureId == origin.CaptureId && old.ReplayVersion == origin.ReplayVersion &&
                    old.ReplayModId == origin.ReplayModId && prior.SubmissionKey == submission &&
                    prior.Status is "queued" or "running" or "cancelling" or "completed" or "unconfirmed")
                    return prior;
            }
        }
        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string folder = Folder(project, id);
        Directory.CreateDirectory(folder);
        var state = new PixUnrealJob(id, project.Id, kind, "queued", editor.Version, DateTimeOffset.UtcNow)
        {
            Origin = origin,
            TargetLevel = kind switch
            {
                "restore" => Level(id),
                "render" => Level(previous!),
                "copy-level-materials" => recipe?["destinationLevel"]?.GetValue<string>(),
                "compare-render" => recipe?["level"]?.GetValue<string>(),
                _ => null,
            },
            ReferenceExportId = reference?.JobId,
            SubmissionKey = submission,
        };
        var cancel = new CancellationTokenSource();
        WriteState(folder, state);
        if (!Active.TryAdd(id, cancel))
            throw new InvalidOperationException("UE 作业 ID 已存在。");
        _ = Task.Run(() => Execute(project, editor, state, bundle, recipe?.DeepClone().AsObject(), previous, reference, grant, import, cancel));
        return state;
    }

    private static JsonNode? Ordered(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, Ordered(pair.Value)))),
        JsonArray arr => new JsonArray(arr.Select(Ordered).ToArray()),
        _ => node?.DeepClone(),
    };

    private static async Task Execute(PixProject project, PixUnrealEditor editor, PixUnrealJob state,
        PixRestorationBundle? bundle, JsonObject? recipe, string? previous, PixExportReceipt? reference,
        PixUnrealScriptGrant? grant, PixUnrealImport? import, CancellationTokenSource cancellation)
    {
        string folder = Folder(project, state.Id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        string? live = LiveOperation(state.Kind);
        timeout.CancelAfter(TimeSpan.FromMinutes(live != null ? 3 : 25));
        var token = timeout.Token;
        FileStream? lease = null;
        try
        {
            lease = Lease(editor.ProjectFile);
            if (live != null)
            {
                WriteState(folder, state with { Status = "running" });
                var receipt = await PixUnrealLive.Run(editor, recipe!, live, folder, token, grant, import).ConfigureAwait(false);
                WriteState(folder, CompleteCopy(state, receipt));
                return;
            }
            var request = new JsonObject
            {
                ["nonce"] = state.Id, ["kind"] = state.Kind, ["project"] = editor.ProjectFile, ["engine"] = editor.Version,
                ["assetRoot"] = $"/Game/PixRestoration/R_{previous ?? state.Id}", ["level"] = Level(previous ?? state.Id),
                ["recipe"] = recipe, ["bundleId"] = bundle?.Id, ["baseJobId"] = previous,
            };
            PixRenderComparison.Input? comparison = null;
            string? observedMap = null;
            string? savedLevelSha256 = null;
            if (reference != null)
            {
                string level = recipe!["level"]!.GetValue<string>();
                observedMap = Path.Combine(project.Root, "Content", level[6..].Replace('/', Path.DirectorySeparatorChar) + ".umap");
                PixProject.RejectRedirected(observedMap);
                if (!File.Exists(observedMap)) throw new IOException("找不到已保存的 UE 关卡。");
                savedLevelSha256 = await PixExportStore.CaptureHash(observedMap, token).ConfigureAwait(false);
                comparison = await PixRenderComparison.Stage(folder, reference, recipe, token).ConfigureAwait(false);
                request["level"] = level;
                request["width"] = comparison.Width;
                request["height"] = comparison.Height;
            }
            else
            {
                await editor.RequireProjectClosed(token).ConfigureAwait(false);
                string content = Path.Combine(project.Root, "Content", "PixRestoration", "R_" + (previous ?? state.Id));
                PixProject.RejectRedirected(content);
                if (state.Kind != "probe" && (state.Kind == "restore" ? Directory.Exists(content) : !Directory.Exists(content)))
                    throw new IOException("目标 UE 资产目录状态与作业不一致。");
            }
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
            int exit = await RunEditor(project, editor, script, requestPath, log, comparison != null, token).ConfigureAwait(false);
            var result = ReadObject(Path.Combine(folder, "editor-receipt.json"));
            if (result["nonce"]?.GetValue<string>() != state.Id)
                throw new InvalidDataException("UE 回执与作业 ID 不符。");
            result.Remove("nonce");
            if (exit != 0 || result["status"]?.GetValue<string>() != "ok")
                throw new InvalidOperationException(result["diagnostic"]?.GetValue<string>() ?? $"Unreal Editor 退出码 {exit}。");
            bool d3d12 = false, observing = false;
            foreach (string line in File.ReadLines(log))
            {
                d3d12 |= line.Contains("LogD3D12RHI:", StringComparison.Ordinal) &&
                    line.Contains("Creating D3D12 RHI", StringComparison.Ordinal);
                observing |= line.Contains("PIX comparison loading saved level", StringComparison.Ordinal);
                if (comparison != null && observing && (line.Contains("Failed to compile Material", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("Default Material will be used", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(line.Trim());
                if (state.Kind != "probe" && line.Contains(request["assetRoot"]!.ToString(), StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("Failed to compile Material", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(line.Trim());
            }
            if (!d3d12)
                throw new InvalidOperationException("UE 日志未确认 D3D12 RHI 启动。");
            result["rhi"] = "D3D12";
            if (comparison != null)
            {
                if (await PixExportStore.CaptureHash(observedMap!, token).ConfigureAwait(false) != savedLevelSha256)
                    throw new IOException("后台渲染期间已保存的 UE 关卡发生变化，请重新提交对比。");
                result["savedLevelSha256"] = savedLevelSha256;
                result["comparison"] = await PixRenderComparison.Compare(comparison, folder, result, token).ConfigureAwait(false);
            }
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

    private static PixUnrealJob CompleteCopy(PixUnrealJob state, JsonObject receipt) => state with
    {
        Status = receipt["status"]?.GetValue<string>() switch
        {
            "ok" => "completed",
            "unconfirmed" => "unconfirmed",
            _ => "failed",
        },
        Result = receipt,
        Diagnostic = receipt["diagnostic"]?.GetValue<string>(),
    };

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
        string request, string log, bool observation, CancellationToken token)
    {
        var start = new ProcessStartInfo(editor.Executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = project.Root,
        };
        foreach (string argument in new[] { editor.ProjectFile, "-d3d12", "-unattended", "-NoSplash",
            "-RenderOffscreen", "-NoSound", "-NoSourceControl", "-NoAutoSave", "-abslog=" + log,
            "-EnablePlugins=" + string.Join(',', editor.Plugins), "-ExecutePythonScript=" + script })
            start.ArgumentList.Add(argument);
        if (observation)
        {
            start.ArgumentList.Add("-Multiprocess");
            start.ArgumentList.Add("-UserDir=" + Path.Combine(Path.GetDirectoryName(log)!, "EditorUser"));
        }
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

    internal static FileStream Lease(string descriptor) => TryLease(descriptor)
        ?? throw new InvalidOperationException("目标 UE 工程已有 PIX 操作正在执行。");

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

    private static void WriteState(string folder, PixUnrealJob state)
    {
        lock (ReceiptIo) WriteJson(Path.Combine(folder, "job.json"), JsonSerializer.Serialize(state, Json));
    }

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
