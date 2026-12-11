using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.PIX.Requests;

namespace FrameWorkbench;

internal static class ShaderWorkspaceTests
{
    internal static async Task Run()
    {
        const string source = """
            Texture2D Input : register(t0);
            SamplerState Sampler : register(s0);
            cbuffer Data : register(b0) { float4 color; };
            float3 Map(float3 value) { return value * value; }
            float4 Main(float2 uv : TEXCOORD0) : SV_Target0
            {
                // fake();
                float3 sampled = Input.Sample(Sampler, uv).rgb;
                return float4(Map(sampled), 1) * color;
            }
            """;
        var outline = PixShaderSource.Outline(source, il: false);
        Check(outline.Length == 2 && outline[1].Name == "Main" && outline[1].Calls.SequenceEqual(["Map"]),
            "Shader workspace source outline links the real call without treating a comment as code");
        int offset = source.IndexOf("sampled", StringComparison.Ordinal);
        TestPreviewSelection(source, offset);
        string preview = PixShaderSource.Preview(source, "Main", offset, "sampled".Length, 0);
        Check(preview.Contains("PixWorkbenchPreviewValue((float4(Map(sampled), 1) * color), (sampled).xyz)", StringComparison.Ordinal),
            "RT instrumentation maps the selected PS value and retains the original output expression");
        const string il = "define void @Main() {\n  call void @Sub()\n}\ndefine void @Sub() {\n  ret void\n}\n!dx.entryPoints = !{!7}\n!7 = !{void ()* @Main, !\"Main\"}\n";
        Check(PixShaderSource.EntryFromIl(il) == "Main" && PixShaderSource.Outline(il, true)[0].Calls.SequenceEqual(["Sub"]),
            "Shader workspace identifies the DXIL entry and its emitted call graph");

        var legacy = new JsonObject { ["name"] = "pix_compile_shader_workspace", ["arguments"] = new JsonObject { ["jobId"] = new string('1', 64) } };
        Check(PixMcpProtocol.Validate(legacy).Tool == PixTool.CompileShaderWorkspace && PixChatSkills.All.Any(skill => skill.Id == "shader-workspace" && skill.Instructions.Contains("pix_shader_rt_preview")),
            "Shader workspace lists its embedded Skill and retains the legacy DXBC compile path");
        TestStore(source);

        if (!PixShaderWorkspaceCompiler.DxcInstalled)
        {
            Console.WriteLine("DXC compiler acceptance skipped because Windows SDK DXC is unavailable");
            return;
        }
        string directory = Path.Combine(Path.GetTempPath(), "PixShaderWorkspaceTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string hlsl = Path.Combine(directory, "original.hlsl"), dxil = Path.Combine(directory, "original.dxil");
        try
        {
            await File.WriteAllTextAsync(hlsl, source);
            var start = new ProcessStartInfo(PixDxilCompiler.FindDxc()) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (string argument in new[] { "-T", "ps_6_6", "-E", "Main", "-Fo", dxil, hlsl }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var err = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Check(process.ExitCode == 0, "DXC SM6 fixture compiles " + await err);
            var baseline = await File.ReadAllBytesAsync(dxil);
            var options = new CompileOptions { HlslEntry = "Main", HlslTarget = "ps_6_6" };
            var candidate = await PixShaderWorkspaceCompiler.Compile(baseline, "ps_6_6", "Main", options, preview, false, CancellationToken.None);
            Check(candidate.Binary != null && candidate.Compatible, "DXIL candidate preserves the RT signature and binding layout " + candidate.Diagnostics);
            var mismatch = await PixShaderWorkspaceCompiler.Compile(baseline, "ps_6_6", "Main", options,
                source.Replace("register(t0)", "register(t2)", StringComparison.Ordinal), false, CancellationToken.None);
            Check(mismatch.Binary != null && !mismatch.Compatible, "DXIL candidate with a changed SRV register compiles but is rejected for replay");
        }
        finally
        {
            File.Delete(hlsl);
            File.Delete(dxil);
            Directory.Delete(directory);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
        Console.WriteLine(message);
    }

    private static void TestPreviewSelection(string source, int offset)
    {
        var variable = new PixShaderSource.ValueSelection(offset, "sampled".Length);
        Check(PixShaderSource.SelectPreviewValue(source, offset + 3, 0) == variable &&
            PixShaderSource.SelectPreviewValue(source, offset, variable.Length) == variable,
            "Shader preview accepts a caret inside a variable and an explicit selection");
        const string components = "float val = color.r;\r\n// color.g\r\n  \r\n";
        int component = components.IndexOf("color.r", StringComparison.Ordinal);
        Check(PixShaderSource.SelectPreviewValue(components, component + 6, 0) == new PixShaderSource.ValueSelection(component, 7),
            "Shader preview selects the entire component at the caret");
        foreach (int invalid in new[] { components.IndexOf("color.g", StringComparison.Ordinal) + 1, components.Length - 3 })
        {
            try { PixShaderSource.SelectPreviewValue(components, invalid, 0); }
            catch (ArgumentException) { continue; }
            throw new InvalidDataException("Shader preview treated a comment or blank space as a variable.");
        }
        Console.WriteLine("Shader preview rejects a caret in comments or whitespace");
    }

    private static void TestStore(string source)
    {
        string digest = ChatStore.Hash(Guid.NewGuid().ToByteArray());
        var anchor = new PixShaderWorkspaceAnchor(digest, 1, 12, 5, "PS", "23", digest, "ps_6_6", "Main");
        var original = PixShaderWorkspaceStore.Open(anchor);
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PixFrameWorkbench", "ShaderWorkspaces", original.Id);
        var created = new List<string> { ".lock", "workspace.json" };
        try
        {
            var first = PixShaderWorkspaceStore.Save(original, null, source, "user-draft", "test.hlsl");
            created.Add(first.Revision + ".hlsl");
            var second = PixShaderWorkspaceStore.Save(first, first.Revision, source + "\n// revised", "user-draft", "test.hlsl");
            created.Add(second.Revision + ".hlsl");
            bool stale = false;
            try { PixShaderWorkspaceStore.Save(first, first.Revision, source, "user-draft", "test.hlsl"); }
            catch (InvalidOperationException) { stale = true; }
            var reopened = PixShaderWorkspaceStore.Open(anchor);
            Check(stale && reopened == second && PixShaderWorkspaceStore.Source(reopened).EndsWith("// revised", StringComparison.Ordinal),
                "Successive saves reject a stale revision and reopen the last committed source");
            var point = new PixTexturePoint(0, 0, 0, 0, 0, 0);
            var evidence = new PixExportSource("test.wpix", digest, 0, 0, 5, 1, "17", "RTV 0", "R11G11B10_FLOAT", "PS", point);
            var receipt = new PixExportReceipt(digest, "shader-preview-before", "test.png", 1, digest, evidence);
            var snapshot = new PixShaderSnapshot(digest, reopened.Revision!, 40, 5, "RTV 0", "17", point, "value", receipt, receipt);
            created.Add($"snapshot-{digest}.json");
            PixShaderWorkspaceStore.SaveSnapshot(reopened.Id, snapshot);
            Check(PixShaderWorkspaceStore.Snapshots(PixShaderWorkspaceStore.Open(anchor).Id) is [var current] && current == snapshot,
                "A saved RT snapshot reopens with the same source, slot, subresource and capture receipts");
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                foreach (string file in created) File.Delete(Path.Combine(folder, file));
                Directory.Delete(folder);
            }
        }
    }

    internal static async Task Replay(string[] fixture)
    {
        if (fixture is not [var capture, var pixel, var vertex, var output])
            throw new ArgumentException("Expected RE9 capture, original PS, original VS and the evidence directory.");
        var token = CancellationToken.None;
        var ps = await File.ReadAllBytesAsync(pixel, token);
        var vs = await File.ReadAllBytesAsync(vertex, token);
        string profile = PixDxbcCompiler.CapturedProfile(ps) ?? throw new InvalidDataException("Missing captured PS 6.6 profile.");
        const string entry = "PSBlendGlare";
        var anchor = new PixShaderWorkspaceAnchor(await PixExportStore.CaptureHash(capture, token), 1, 5225, 1654, "PS", "648",
            ChatStore.Hash(ps), profile, entry);
        Directory.CreateDirectory(output);
        var options = new CompileOptions { HlslTarget = profile, HlslEntry = entry };
        var recovered = await PixShaderWorkspaceCompiler.Recover(ps, profile, entry, token);
        string source = recovered.Source;
        await File.WriteAllTextAsync(Path.Combine(output, "PSBlendGlare.hlsl"), source, token);
        var original = await Capture("original", null);
        var roundTrip = await Capture("recovered", await Compile(source));
        var recoveryDifference = Compare(original, roundTrip);
        Check(roundTrip.PipelineHits == 1 && recoveryDifference.DisplayMatches,
            $"Recovered RE9 HLSL reproduces the original RT within the display tolerance ({recoveryDifference.ChangedPixels} pixels differ, largest channel delta {recoveryDifference.MaxRgbCodeDelta}/255)");
        string edited = source.Replace("return SV_Target;", "SV_Target.xyz += float3(0.25, 0.0, 0.25); return SV_Target;", StringComparison.Ordinal);
        Check(edited != source, "RE9 fixture uses the expected recovered return value");
        byte[] candidate = await Compile(edited);
        var changed = await Capture("changed", candidate);
        var editDifference = Compare(original, changed);
        Check(!editDifference.DisplayMatches && changed.PipelineHits == 1, "The real RE9 Shader replacement changes the exact RT");
        int offset = edited.IndexOf("float _14", StringComparison.Ordinal) + "float ".Length;
        var selection = PixShaderSource.SelectPreviewValue(edited, offset + 1, 0);
        string previewSource = PixShaderSource.Preview(edited, entry, selection.Offset, selection.Length, 0);
        var preview = await Capture("debug-value", await Compile(previewSource));
        var debugDifference = Compare(changed, preview);
        Check(!debugDifference.DisplayMatches && preview.PipelineHits == 1, "A selected RE9 PS local is visualized in the same RT");
        var debugRestored = await Capture("debug-restored", candidate);
        var debugRestoredDifference = Compare(changed, debugRestored);
        Check(debugRestoredDifference.DisplayMatches && debugRestored.PipelineHits == 1, "Stopping visual debugging restores the ordinary replacement");
        var restored = await Capture("restored", null);
        var restoredDifference = Compare(original, restored);
        Check(restoredDifference.DisplayMatches && restored.PipelineHits == 0, "A fresh original replay restores the RE9 RT within the display tolerance");
        await File.WriteAllTextAsync(Path.Combine(output, "replay-evidence.json"), JsonSerializer.Serialize(new
        {
            anchor, vsSha256 = ChatStore.Hash(vs), before = Evidence(original), recovered = Evidence(roundTrip),
            recoveredDisplayDifference = recoveryDifference, edited = Evidence(changed), editedDifference = editDifference,
            preview = Evidence(preview), previewDifference = debugDifference, debugRestored = Evidence(debugRestored),
            debugRestoredDifference, restored = Evidence(restored), restoredDifference,
            restoredExactNativeTarget = restored.TargetSha256 == original.TargetSha256,
            debugRestoredExactNativeTarget = debugRestored.TargetSha256 == changed.TargetSha256,
            displayTolerance = new { maximumChangedFraction = 0.0001, maximumRgbCodeDelta = 4 }
        }, new JsonSerializerOptions { WriteIndented = true }), token);

        async Task<byte[]> Compile(string text)
        {
            var result = await PixShaderWorkspaceCompiler.Compile(ps, profile, entry, options, text, true, token);
            Check(result is { Binary: not null, Compatible: true }, "RE9 PS candidate passed the interface check " + result.Diagnostics);
            return result.Binary!;
        }

        async Task<PixIsolatedShaderReplay.Render> Capture(string label, byte[]? bytes)
        {
            var render = await PixIsolatedShaderReplay.ReadTarget(capture, anchor, 0, bytes == null ? null : new(ps, vs, bytes), token);
            await File.WriteAllBytesAsync(Path.Combine(output, label + ".png"), render.Png, token);
            return render;
        }

        static object Evidence(PixIsolatedShaderReplay.Render frame) => new { frame.TargetSha256, frame.CandidateSha256, frame.PipelineHits };
        PixRenderComparison.TargetDelta Compare(PixIsolatedShaderReplay.Render left, PixIsolatedShaderReplay.Render right) =>
            PixRenderComparison.CompareTargetPreviews(left.Png, right.Png, token);
    }
}
