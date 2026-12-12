using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FrameWorkbench;

internal static partial class RenderStudyTests
{
    private static void TestResearch()
    {
        var research = Tools(PixProfile.Research);
        var live = Tools(PixProfile.Live);
        Check(research.Contains("pix_trace_shader_value") && research.Contains("pix_measure_texture_regions") &&
            research.Contains("pix_activate_skills") && research.Contains("pix_get_render_study") &&
            !research.Contains("pix_run_unreal_python") && !research.Contains("pix_publish_frame_render_flow") &&
            Tools(PixProfile.Frame).Contains("pix_publish_frame_render_flow") && !Tools(PixProfile.Frame).Contains("pix_edit_unreal_editor") &&
            Tools(PixProfile.Full).Contains("pix_run_unreal_python") && live.Count == 18 &&
            live.All(name => research.Contains(name)) && !live.Contains("pix_export_resource") &&
            !Tools(PixProfile.Legacy).Contains("pix_trace_shader_value"), "Tool profiles match research, frame, live and full operations");
        var test = JsonNode.Parse("""{"name":"pix_measure_texture_regions","arguments":{"globalId":650,"slot":"RTV2","resourceId":"158","regions":[{"x":1,"y":3,"width":1,"height":4}]}}""")!.AsObject();
        Check(PixMcpProtocol.Validate(test, PixProfile.Live).Tool == PixTool.MeasureTextureRegions, "Bounded ROI accepted on live bridge");
        test["arguments"]!["regions"]![0]!["width"] = 0;
        Check(Reject(() => PixMcpProtocol.Validate(test)), "Zero-width ROI rejected");
        test["arguments"]!["regions"]![0]!["width"] = 1;
        test["arguments"]!["regions"]![0]!["path"] = "untrusted";
        Check(Reject(() => PixMcpProtocol.Validate(test)), "Unexpected nested ROI options rejected");
        var write = JsonNode.Parse("""{"name":"pix_export_resource","arguments":{"kind":"texture"}}""")!.AsObject();
        Check(Reject(() => PixMcpProtocol.Validate(write, PixProfile.Live)) &&
            PixMcpProtocol.Validate(write, PixProfile.Research).Tool == PixTool.ExportResource, "Live profile rejects even local exports");
        var flow = JsonNode.Parse("""{"name":"pix_get_event","arguments":{"findingKey":"anything"}}""")!.AsObject();
        Check(Reject(() => PixMcpProtocol.Validate(flow, PixProfile.Live)), "Live reads never retain frame-flow findings");
        foreach (var name in new[] { "pix_get_event", "pix_open_shader_workspace", "pix_trace_shader_value", "pix_get_frame_render_flow" })
        {
            var call = new JsonObject { ["name"] = name };
            Check(PixMcpProtocol.HostTimeout(call) < PixMcpProtocol.ClientTimeout(call) &&
                PixMcpProtocol.ClientTimeout(call) < PixMcpProtocol.CodexTimeoutSeconds, "Nested timeout budget " + name);
        }
        var chat = new ChatTurn { Target = new("test", 1, null, 1, "test", null, 0, 0, 0, 0, 0, "PS") };
        for (uint i = 1; i < 2200; i++) chat.RetainProof(i, i % 2 == 0 ? [] : [new(i,"RTV0","n","f","Texture","PS")]);
        Check(chat.ProvenEvents.Count == 2199 && chat.Proofs.Count == 1024 && chat.Proofs.ContainsKey(1) &&
            chat.Proofs.ContainsKey(2199), "Large chats retain all event citations and bound the detailed proof cache");
        Check(!EventNavigation.OperationAnchor("SSSSSConvolutionPass_CS") &&
            !EventNavigation.OperationAnchor("; EntryFunctionName: DeferredPS") &&
            EventNavigation.OperationAnchor("%97 = extractvalue %dx.types.ResRet.f32 %93, 3"),
            "An entry name is not evidence of an operation");
        var place = new StudyPlace(1, 2121, 650, "test");
        var old = new ChannelNote(place, "test", "visual", true, null);
        Check(old.EvidenceGrade == "legacy-manual" && !old.HasSource && Reject(old.CheckGrade),
            "Legacy manual labels remain ungraded");
        var shader = old with { Grade = "shader", Anchor = "GID 1387 PS t10.A L321-375" };
        shader.CheckGrade();
        Check(Reject((shader with { Anchor = "DeferredPS" }).CheckGrade) &&
            Reject((shader with { Grade = "experiment" }).CheckGrade) &&
            (shader with { Grade = "experiment", Anchor = new string('D', 64) }).HasSource,
            "Claims need a shader line reference or experiment digest");
        var book = StudyData.New("test");
        book.Aliases["n"] = old;
        Check(EventNavigation.StudyEvidencePage(book, "皮肤", 0, 2)["items"]?[1]?["grade"]?.ToString() == "legacy-manual",
            "Study evidence page separates old labels from shader proof");
        var slot = new SampleBinding("Texture","PS t10, space0","Input","R10G10B10A2_UNORM",1,1,
            new("PIX_BINDING_SRV","PIX_PIPELINE_STAGE_PS",0,10));
        Check(EventNavigation.ResearchSlotMatches(slot,"t10","PS",0) &&
            !EventNavigation.ResearchSlotMatches(slot,"t10","CS",0) && !EventNavigation.ResearchSlotMatches(slot,"t10","PS",1) &&
            !EventNavigation.ResearchSlotMatches(slot,"PS t10, space0","PS",1),
            "Slot resolution preserves space and stage");
        if (Environment.GetEnvironmentVariable("PIX_STUDY_PNG16") is { Length: > 0 } png)
        {
            using var stream = File.OpenRead(png);
            var bytes = PixRenderComparison.DecodePng(stream, 1920, 1080, true);
            int i = (512 * 1920 + 1108) * 8;
            Check(BitConverter.ToUInt16(bytes, i) == 8328 && BitConverter.ToUInt16(bytes, i + 2) == 5637 &&
                BitConverter.ToUInt16(bytes, i + 4) == 4228 && BitConverter.ToUInt16(bytes, i + 6) == 65535,
                "Native R10 PNG preserves all 16-bit code values at (1108,512)");
            var job = Directory.GetParent(png)!.Name;
            var rec = JsonSerializer.Deserialize<PixExportReceipt>(File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(png)!, "manifest.json")))!;
            var verified = PixExportStore.Verify(job, rec.Source.CaptureSha256, default).GetAwaiter().GetResult();
            Check(verified == rec && rec.Source.Index == null, "Previously signed export receipts still verify");
            PixRenderComparison.ValidateReference(rec, "display-srgb");
            Check(Reject(() => PixRenderComparison.ValidateReference(rec, "scene-linear")), "A native PNG cannot be used as a linear DDS");
        }
        TestLivePipe().GetAwaiter().GetResult();
        if (Environment.GetEnvironmentVariable("PIX_RESEARCH_TEST_WORKSPACE") is { Length: > 0 } workspace)
        {
            var host = ResearchHost.Configured() ?? throw new InvalidOperationException("Research configuration needed for integration test");
            var required = new[] { "re9-frame-overview", "re9-cross-frame", "re9-gbuffer", "re9-lighting",
                "re9-skin-sss", "re9-shadow-ao", "re9-hair-eye", "re9-postprocess" };
            var available = PixChatSkills.Available(PixProfile.Research)
                .Where(x => x.ExternalReferences != null).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
            Check(host.Workspace == workspace && available.IsSupersetOf(required),
                "All eight baseline workspace Skills appear in PIX research mode");
            var question = new JsonObject { ["query"] = "比对两帧的皮肤散射", ["topK"] = 2 };
            var scope = PixChatSkills.WorkerScope(PixProfile.Research);
            var ranking = host.Analyze("pix_search_skills", question, scope, default).GetAwaiter().GetResult();
            var ids = ranking["matches"]!.AsArray().Select(x => x!["id"]!.ToString()).ToArray();
            var selected = new JsonObject { ["ids"] = JsonSerializer.SerializeToNode(ids), ["budget"] = 12000 };
            var package = host.Analyze("pix_activate_skills", selected, scope, default).GetAwaiter().GetResult();
            Check(ids.ToHashSet().SetEquals(["re9-cross-frame", "re9-skin-sss"]) &&
                package["activationOrder"]!.AsArray().Select(x => x!.ToString()).SequenceEqual(ids) &&
                package["loaded"]!.AsArray().All(x => x!["risk"]!.ToString() == "read-only"),
                "Research mode routes and activates a real Chinese multi-topic question");
            var args = JsonNode.Parse("""{"globalId":1,"resourceId":"1","slot":"RTV0","channels":"RGBA","domain":"code"}""")!.AsObject();
            var result = host.Analyze("pix_measure_texture_regions", args,
                new { dds = new ChannelSurface(Dds(24, 1, 1, 2, 21, 141, 168)).NativeDds,
                    source = new { format = "R10G10B10A2_UNORM" } }, default).GetAwaiter().GetResult();
            Check(result["regions"]?[0]?["channels"]?["A"]?["median"]?.GetValue<double>() == 2,
                "PIX successfully invokes the shared native DDS worker");
        }
        static HashSet<string> Tools(PixProfile p) => PixMcpProtocol.ToolList(p)["tools"]!.AsArray().Select(x => x!["name"]!.ToString()).ToHashSet();
    }

    private static async Task TestLivePipe()
    {
        string path = Path.Combine(Path.GetTempPath(), "pix-live-test-" + Guid.NewGuid().ToString("N"));
        string capture = new('A', 64);
        int calls = 0;
        await using (var s = new ResearchSession(path, Path.GetTempPath(), capture, "synthetic.wpix", (call, token) =>
        {
            calls++;
            return Task.FromResult<JsonNode>(new JsonObject { ["ok"] = true });
        }))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            async Task<JsonNode> Query(string tool, string? key = null)
            {
                using var pipe = new NamedPipeClientStream(".", ResearchSession.Prefix + s.SessionId,
                    PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(3000, timeout.Token);
                string line = JsonSerializer.Serialize(new { sessionId = key ?? s.SessionId, capture, tool, arguments = new { } });
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), timeout.Token);
                using var reader = new StreamReader(pipe);
                return JsonNode.Parse((await reader.ReadLineAsync(timeout.Token))!)!;
            }
            Check((await Query("pix_get_context"))["result"]?["ok"]?.GetValue<bool>() == true &&
                (await Query("pix_run_unreal_python"))["error"] != null && (await Query("pix_get_context", "wrong"))["error"] != null &&
                (await Query("describe"))["result"]?["tools"]?.AsArray().Count == 18 &&
                (await Query("pix_get_context"))["result"]?["ok"]?.GetValue<bool>() == true && calls == 2,
                "Real named pipe reconnects, rejects a wrong session and blocks unapproved tools before dispatch");
        }
        Check(!Directory.EnumerateFiles(path).Any(), "Live descriptor removed on disposal");
        Directory.Delete(path);
    }
}
