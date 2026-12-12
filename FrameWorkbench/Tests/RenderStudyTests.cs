using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace FrameWorkbench;

internal static partial class RenderStudyTests
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine(message);
    }

    private static bool Reject(Action action)
    {
        try { action(); return false; }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or InvalidOperationException) { return true; }
    }

    internal static byte[] Dds(int dxgi, int w, int h, params byte[] pixels)
    {
        byte[] data = new byte[148 + pixels.Length];
        void Write(int i, int value) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i), value);
        "DDS "u8.CopyTo(data);
        Write(4, 124); Write(8, 8); Write(12, h); Write(16, w); Write(20, pixels.Length / h); Write(28, 1);
        Write(76, 32); Write(80, 4); "DX10"u8.CopyTo(data.AsSpan(84));
        Write(128, dxgi); Write(132, 3); Write(140, 1);
        pixels.CopyTo(data, 148);
        return data;
    }

    internal static void Run()
    {
        TestJournal();
        TestResearch();
        TestNativeFormats();
        TestShaderLocation();
        Check(new[] { "HairCardsPS", "PS_HAIR_ALPHA", "DrawHairShadow", "CSStrands", "VS_FurCard", "头发" }.All(EffectIndex.HairMarker)
            && !new[] { "Chair", "CrosshairPS", "armchair", "UI_CROSSHAIR", "DrawCrossHair", "SkinningMesh", "EyeGBuffer" }.Any(EffectIndex.HairMarker),
            "Hair markers respect shader name boundaries and preserve stage prefixes");
        if (Environment.GetEnvironmentVariable("PIX_STUDY_FLOW") is { Length: > 0 } path) TestEffects(path);
        var rgba = new ChannelSurface(Dds(29, 1, 1, 170, 133, 120, 3));
        var packed = new ChannelSurface(Dds(24, 1, 1, 2, 21, 141, 168));
        TestPixels(rgba, packed, 0, 0);
        var raw = new ChannelSurface(Dds(62, 2, 2, 4, 6, 8, 0xff));
        var stats = new ChannelSurface.Decoder(raw, new("R")).Measure(raw.All, default);
        Check(stats is { Median: 7, Min: 4, Max: 255 } && stats.Counts?[255] == 1, "R8 UINT codes and exact even median");
        var field = new ChannelSurface.Decoder(raw, new("R", ChannelMode.Field, Offset: 1, Bits: 2, Highlight: 3));
        var result = new byte[16];
        field.Render(default).CopyPixels(result, 8, 0);
        Check(result[0] == 0 && result[4] == 255 && result[8] == 0 && result[12] == 255 &&
            field.Measure(new(1, 0, 1, 2), default).Counts?[3] == 2, "Packed bits, ROI and mask use unmodified code");
        var signed = new ChannelSurface(Dds(13, 1, 1, 0,128,255,127,0,0,0,0));
        Check(new ChannelSurface.Decoder(signed, new("GBR")).Sample(0, 0) == new Vector3(1, 0, -1),
            "RGBA16 SNORM endpoint and channel swizzle");
        var normal = new ChannelSurface(Dds(51, 3, 1, 0,0, 127,127, 0,127));
        var oct = new ChannelSurface.Decoder(normal, new("RG", ChannelMode.Oct, FlipY: true));
        Check(oct.Sample(0, 0) == Vector3.UnitZ && oct.Sample(1, 0) == -Vector3.UnitZ && oct.Sample(2, 0) == -Vector3.UnitY &&
            new ChannelSurface.Decoder(normal, new("GR", ChannelMode.ReconstructZ)).Sample(2, 0) == Vector3.UnitX,
            "Oct folds the lower hemisphere, Y flip and XY +Z reconstruction");
        var f = new ChannelSurface(Dds(26, 1, 1, BitConverter.GetBytes(960u | (960u << 11) | (480u << 22))));
        Check(new ChannelSurface.Decoder(f, new()).Sample(0, 0) == Vector3.One, "R11G11B10 float packed mantissas");
        Check(Reject(() => new ChannelSurface.Decoder(raw, new("A"))) &&
            Reject(() => new ChannelSurface.Decoder(packed, new("A", ChannelMode.Field, Offset: 1, Bits: 2))) &&
            Reject(() => new ChannelSurface.Decoder(f, new("G", ChannelMode.Field))) &&
            Reject(() => new ChannelSurface(Dds(29, 2, 1, 0, 1))) &&
            Reject(() => new ChannelSurface(Dds(29, 1, 1, 1,2,3,4), "R8G8B8A8_UNORM")) &&
            Reject(() => new ChannelSurface(new byte[8])), "No invented channels, float masks, invalid fields, truncated or reinterpreted DDS");
        string? sample1 = Environment.GetEnvironmentVariable("PIX_STUDY_RTV1");
        string? sample2 = Environment.GetEnvironmentVariable("PIX_STUDY_RTV2");
        if (!string.IsNullOrEmpty(sample1) || !string.IsNullOrEmpty(sample2))
        {
            var a = new ChannelSurface(File.ReadAllBytes(sample1!), "R8G8B8A8_UNORM_SRGB", 1920, 1080);
            var b = new ChannelSurface(File.ReadAllBytes(sample2!), "R10G10B10A2_UNORM", 1920, 1080);
            TestPixels(a, b, 1108, 512);
            var alpha = new ChannelSurface.Decoder(b, new("A", Highlight: 2));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Check(alpha.Measure(b.All, default).Counts is [1812288, 0, 261312, 0] &&
                alpha.Measure(new(995, 434, 41, 80), default).Counts is [3091, 0, 189, 0],
                $"RE9 GID 650 full-size Alpha and 41x80 ROI counts ({watch.ElapsedMilliseconds} ms)");
            watch.Restart();
            var image = alpha.Render(default);
            byte[] pixels = new byte[b.Width * b.Height * 4];
            image.CopyPixels(pixels, b.Width * 4, 0);
            Check(pixels.Count(v => v == 255) - 1920 * 1080 == 261312 * 3,
                $"RE9 Alpha mask preserves 261312 pixels ({watch.ElapsedMilliseconds} ms including readback)");
        }
    }

    private static void TestShaderLocation()
    {
        var ps = new SlotPosition("PIX_BINDING_SRV", "PIX_PIPELINE_STAGE_PS", 0, 10);
        const string il = "; Output signature:\r\n; SV_Target 2 xyzw 2 TARGET float xyzw\r\n\r\n; Resource Bindings:\r\n" +
            "; Other texture f32 2d T1 t100 1\r\n; Albedo texture f32 2d T2 t10,space1 1\r\n; Packed texture f32 2d T3 t10 1\r\n";
        Check(ShaderWorkbenchPanel.BindingLine(il, "PS", ps) == 6 &&
            ShaderWorkbenchPanel.BindingLine(il, "PS", ps with { Space = 1 }) == 5 &&
            ShaderWorkbenchPanel.BindingLine(il + "; Output signature:\n; SV_Target  2   \n", "PS",
                new("PIX_BINDING_RTV","PIX_PIPELINE_STAGE_OM",0,2)) == 1 &&
            ShaderWorkbenchPanel.BindingLine(il + "; Duplicate texture f32 2d T4 t10 1", "PS", ps) == null &&
            ShaderWorkbenchPanel.BindingLine(il, "VS", ps) == null &&
            ShaderWorkbenchPanel.BindingLine("; arbitrary t10 1", "PS", ps) == null,
            "Shader study locates only exact, unique declarations in the bound stage and register space");
    }

    private static void TestNativeFormats()
    {
        static byte[] Legacy(uint[] fields, params byte[] pixels)
        {
            var data = Dds(0, 1, 1, pixels)[..128];
            for (int i = 0; i < fields.Length; ++i)
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(80 + 4 * i), fields[i]);
            return [.. data, .. pixels];
        }
        var luminance = Legacy([0x20000, 0, 8, 255], 233);
        var la = Legacy([0x20001, 0, 16, 255, 0, 0, 0xff00], 236, 225);
        var signed = Legacy([4, 110], 142, 0, 234, 255, 164, 82, 252, 167);
        var rgba = Legacy([0x41, 0, 32, 255, 0xff00, 0xff0000, 0xff000000], 40, 120, 180, 2);
        Check(new ChannelSurface.Decoder(new(luminance, "R8_UNORM"), new("R")).Sample(0, 0).X == 233f / 255 &&
            new ChannelSurface.Decoder(new(la, "R8G8_UNORM"), new("GR", ChannelMode.Code)).Sample(0, 0) == new Vector3(225,236,0) &&
            new ChannelSurface.Decoder(new(signed, "R16G16B16A16_SNORM"), new("G")).Sample(0, 0).X == -22f / 32767 &&
            new ChannelSurface.Decoder(new(rgba, "R8G8B8A8_UNORM"), new("BA", ChannelMode.Code)).Sample(0, 0) == new Vector3(180,2,0),
            "PIX legacy L8, L8A8, Q16W16V16U16 and RGBA masks map to verified DXGI views");
        var cube = (byte[])la.Clone();
        cube[113] = 2;
        var bad = (byte[])rgba.Clone();
        bad[92] = 0;
        var dx10 = Dds(62, 1, 1, 1);
        dx10[140] = 2;
        Check(Reject(() => new ChannelSurface(cube)) && Reject(() => new ChannelSurface(bad)) &&
            Reject(() => new ChannelSurface(dx10)) && Reject(() => new ChannelSurface(la, "R16_UNORM")) &&
            Reject(() => new ChannelSurface(signed[..^1])), "Reject ambiguous legacy layouts, cubes, arrays and short data");
        var normalized = new ChannelSurface(Dds(63, 6, 1, 0x80, 0x81, 0xf0, 0x00, 32, 126));
        foreach (var mode in new[] { ChannelMode.Native, ChannelMode.Code, ChannelMode.Snorm, ChannelMode.Invert, ChannelMode.Square })
        {
            var d = new ChannelSurface.Decoder(normalized, new("R", mode));
            var stats = d.Measure(normalized.All, default);
            var sorted = Enumerable.Range(0, 6).Select(x => d.Sample(x, 0).X).Order().ToArray();
            Check(stats.Min == sorted[0] && stats.Max == sorted[^1] && stats.Median == (sorted[2]+sorted[3])*.5f &&
                stats.Counts?[128] == 1 && stats.Counts?[129] == 1, $"Histogram median matches decoded samples for {mode}");
        }
        var half = new ChannelSurface(Legacy([4, 111], 0, 0x7c), "R16_FLOAT");
        Check(new ChannelSurface.Decoder(half, new("R")).Measure(half.All, default) is { Valid: 0, Total: 1 },
            "Float statistics exclude nonfinite values");
        var mixed = new ChannelSurface(Dds(54, 4, 1, 0,0xbc, 0,0x7e, 0,0x42, 0,0x7c));
        Check(new ChannelSurface.Decoder(mixed, new("R")).Measure(mixed.All, default)
            is { Min: -1, Max: 3, Median: 1, Valid: 2, Total: 4, Counts: null }, "Half-float median excludes infinity and NaN without rounding");
        var packed = new ChannelSurface(Dds(26, 3, 1, [.. BitConverter.GetBytes(960u), .. BitConverter.GetBytes(1024u), .. BitConverter.GetBytes(1984u)]));
        Check(new ChannelSurface.Decoder(packed, new("R")).Measure(packed.All, default)
            is { Min: 1, Max: 2, Median: 1.5f, Valid: 2, Total: 3, Counts: null }, "Packed 11-bit float median excludes infinity");
        var hdr = new ChannelSurface(Legacy([4, 111], 0, 0x44), "R16_FLOAT");
        var exposure = new ChannelSurface.Decoder(hdr, new("R"));
        var pixel = new byte[4];
        exposure.Render(default, -3).CopyPixels(pixel, 4, 0);
        Check(pixel is [128,128,128,255] && exposure.Sample(0,0).X == 4 && exposure.Measure(hdr.All, default).Median == 4,
            "Display EV changes the preview without changing a floating point observation");
        bool canceled = false;
        try { exposure.Measure(hdr.All, new CancellationToken(true)); }
        catch (OperationCanceledException) { canceled = true; }
        Check(canceled, "Channel statistics honor a cancelled observation");
        var a = new ChannelSurface(luminance);
        Check(ChannelInspector.CanCompare(a, new("R"), a, new("R")) &&
            !ChannelInspector.CanCompare(a, new("R"), a, new("R", ChannelMode.Invert)) &&
            !ChannelInspector.CanCompare(a, new("R"), new(la), new("R")) &&
            !ChannelInspector.CanCompare(a, new("R"), new(Dds(61, 2, 1, 0, 0)), new("R")) &&
            !ChannelInspector.CanCompare(a, new("R", Highlight: 1), a, new("R", Highlight: 1)),
            "Channel comparison requires matching data, extent and unmasked decoding");
    }

    private static void TestJournal()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"PixStudyTest-{Guid.NewGuid():N}");
        var a = new string('A', 64);
        var b = new string('B', 64);
        var sig = FrameFlowText.Hash("shader/layout");
        var place = StudyPlace.At(new(1, 2121, 650, 158, "RTV2", new("Texture", "RTV2", "Output",
            "R10G10B10A2_UNORM", 1920, 1080), 1800)) with {
            View = new(new("A", Highlight: 2), new(995,434,41,80), 1108,512, 3,.6,.5) };
        var slot = place.Texture!.Binding with { Position = new("PIX_BINDING_RTV","PIX_PIPELINE_STAGE_OM",0,2) };
        var next = place.Texture with { Binding = slot, Global = 652, Index = 2123 };
        Check(ChannelInspector.MatchingSlot([place.Texture, next], slot) == next &&
            ChannelInspector.MatchingSlot([next, next with { Resource = 150 }], slot) == null &&
            ChannelInspector.MatchingSlot([next], slot with { Format = "R8_UNORM" }) == null,
            "Following a draw requires a unique slot and matching format");
        try
        {
            var journal = new StudyJournal(a, folder);
            string name = journal.Create("材质试验");
            journal.SetPinned(name, place, true);
            var manual = new EffectIndex(null).Rows(journal.Topic(name), []);
            Check(manual is [{ Pinned: true, Stale: false }] && manual[0].Place == place,
                "Manual topics keep observations without a frame-flow diagram");
            var edited = place with { View = new(new("A", Bits: 2, FlipY: true)) };
            Check(edited.AliasKey == place.AliasKey && edited.Key != place.Key &&
                (place with { Global = 651 }).AliasKey != place.AliasKey, "Alias keys ignore hidden controls but keep per-draw identity");
            journal.SetPinned("皮肤", place, true);
            journal.SaveNotes(name, "标注", "测试", null);
            byte[] image = ChatAnnotation.Encode(new ChannelSurface.Decoder(new(Dds(61, 1, 1, 135)), new("R")).Render(default));
            string imageHash = journal.SaveImage(image);
            journal.SaveNotes(name, "标注", "测试", imageHash);
            Check(Reject(() => new StudyJournal(null, folder).SaveImage(image)), "Modified replay cannot write a result image");
            journal.AddCandidate(name, "检查代码");
            Check(journal.Topic(name).Notes.StartsWith("标注") && journal.Topic(name).Notes.Contains("AI 建议 · 待核实") &&
                journal.Annotation(place) == null && journal.Topic(name).Experiment == "测试",
                "A selected AI excerpt only appends an unverified note");
            Check(place.Question(name, null).Contains("[Global ID 650]") && place.Question(name, null).Contains("(1108, 512)"),
                "Study question keeps the referenced event and pixel");
            Check(Reject(() => journal.SetAnnotation(place, new(place,"别名","",true,sig))), "Study requires evidence to verify a channel");
            journal.SetAnnotation(place, new(place,"分区", "不确定",false,sig));
            journal.SetAnnotation(place, null);
            journal.Undo(place);
            var reopened = new StudyJournal(a, folder);
            Check(reopened.Topic(name).Pins.Single() == place && reopened.Topic("皮肤").Pins.Single() == place &&
                reopened.Topic(name).Experiment == "测试" && reopened.Annotation(place)?.Name == "分区" &&
                reopened.Image(reopened.Topic(name).Image!).SequenceEqual(image),
                "Study reopens the same event, slot, mask, sample, region, viewport, topics and alias");
            var other = new StudyJournal(b, folder);
            Check(other.Topic("皮肤").Pins.Count == 0 && other.Annotation(place) == null && other.Suggestions(sig).Single().Recipe == new ChannelRecipe("A") &&
                other.Suggestions(FrameFlowText.Hash("changed")).Length == 0, "Study isolated across captures; only matching signatures offer manual suggestions");
            reopened.Exclude("皮肤", place, true);
            bool protectedUpdate = false;
            try { journal.Create("覆盖"); }
            catch (IOException) { protectedUpdate = true; }
            Check(protectedUpdate && new StudyJournal(a, folder).Topic("皮肤").Excluded.Contains(place.EventKey),
                "Concurrent study windows preserve the newer edit");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    private static void TestEffects(string path)
    {
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var doc = file.RootElement.GetProperty("latest").Deserialize<FrameFlowDocument>(FrameFlowText.Json)!;
        var index = new EffectIndex(doc);
        var data = StudyData.New(doc.Hash!);
        uint[] Ids(int topic) => index.Rows(data.Topics[topic], []).Select(r => r.Place.Global).ToArray();
        foreach (int i in Enumerable.Range(0,5))
            Console.WriteLine($"RE9 {EffectIndex.Names[i]}: {string.Join(' ', Ids(i).Take(24))}");
        Check(Ids(3).SequenceEqual(new uint[] { 1348,1350,1352,1354,1356 }) &&
            index.Rows(data.Topics[3], []).All(r => r.Place.Queue == 19) &&
            index.Representative(index.Rows(data.Topics[3], [])[1].Place).Texture?.Binding is
                { Format: "R8_UNORM", Slot: "CS u1, space0 · 读写" },
            "RE9 AO is classified per step, never by an entire stage");
        Check(Ids(0).Contains(1397u) && !Ids(0).Contains(885u) && !Ids(0).Contains(1343u) && Ids(2).Contains(885u) && !Ids(1).Contains(1444u)
            && Ids(4).Contains(1614u) && Ids(4).Contains(1654u), "RE9 skinning, shadows, skin, eye and glare stay distinct");
        var light = index.Rows(data.Topics[0], []).Single(r => r.Place.Global == 1387u);
        var links = index.Links(light.Place).Where(l => l.Consumer.Global == 1387)
            .ToDictionary(l => l.Consumer.Binding.Slot, l => l.Producer.Global);
        Check(links["PS t8, space0"] == 738 && links["PS t9, space0"] == 763 && links["PS t10, space0"] == 763 &&
            !links.Values.Contains(650u) && !links.Values.Contains(1356u), "RE9 uses actual post-decal handoffs and no unverified AO cross-queue edge");
        data.Topics[0].Excluded.Add(light.Place.EventKey);
        Check(index.Rows(data.Topics[0], []).Single(r => r.Place == light.Place).Excluded, "Study exclusion applies to a single action");
    }

    private static void TestPixels(ChannelSurface a, ChannelSurface b, int x, int y)
    {
        ChannelSurface.Decoder A(string swizzle, ChannelMode mode = ChannelMode.Native) => new(a, new(swizzle, mode));
        ChannelSurface.Decoder B(string swizzle, ChannelMode mode = ChannelMode.Native) => new(b, new(swizzle, mode));
        Check(A("RGB", ChannelMode.Code).Sample(x, y) == new Vector3(170, 133, 120) &&
            Vector3.Distance(A("RGB").Sample(x, y), new(.401978f, .234551f, .187821f)) < .00001f &&
            Math.Abs(A("A", ChannelMode.Linear).Sample(x, y).X - .011765f) < .00001f, "sRGB decodes RGB once, Alpha stays linear");
        Check(B("RGB", ChannelMode.Code).Sample(x, y) == new Vector3(258,837,648) &&
            B("A", ChannelMode.Code).Sample(x, y).X == 2 && B("A").Sample(x, y).X == 2f / 3 &&
            B("A").Inspect(x,y).Contains("2 / 3 = ") && A("A").Inspect(x,y).Contains("3 / 255 = "),
            "RGB10A2 preserves all fields and single UNORM readouts show the exact fraction");
    }
}
