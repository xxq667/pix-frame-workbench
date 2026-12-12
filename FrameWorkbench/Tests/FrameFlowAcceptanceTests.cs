using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace FrameWorkbench;

internal static class AcceptanceTestRunner
{
    internal sealed class Clock : TimeProvider
    {
        internal long Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now;
    }
    [STAThread]
    public static void Main(string[] args)
    {
        var pix = Path.GetFullPath(args[0]);
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            var file = Path.Combine(pix, name.Name + ".dll");
            return File.Exists(file) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(file) : null;
        };
        Run(args[1..]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string[] shaderFixture)
    {
        EventNavigation.TestFlowAcceptance();
        RenderStudyTests.Run();
        ShaderWorkspaceTests.Run().GetAwaiter().GetResult();
        if (shaderFixture.Length > 0) ShaderWorkspaceTests.Replay(shaderFixture).GetAwaiter().GetResult();
    }
}

// Included only in the isolated acceptance build.
internal sealed partial class EventNavigation
{
    internal static void TestFlowAcceptance()
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException(message);
            Console.WriteLine(message);
        }
        static FlowAction MakeAction(int index, string kind) =>
            new(1, index, (uint)index, (uint)index, (uint)index, kind, kind + "(1)", "");
        FlowAction[] actions = [MakeAction(1, "Draw"), MakeAction(2, "Dispatch"), MakeAction(3, "Draw")];
        var candidates = actions.Select(a => new FlowCandidate(a.Queue, a.Index, a.Index, 1, a.Kind,
            a, a, "same attachments", a.Kind)).ToArray();
        var inventory = new FlowInventory("fixture", "outline", actions, candidates, []);
        var draft = new FrameFlowDraft(null!, inventory, 0, null, 0);
        var binding = new SampleBinding("Texture", "Depth", "Output", "D32_FLOAT", 64, 64,
            new("PIX_BINDING_DEPTH", "PS", 0, 0), new(0, 1, 3, 1, 1));
        var fact = new PassFact(1, 1, 1, 42, "Depth", binding);
        var depth = new FrameFlowTexture(fact, binding, new(0, 0, 0, 0, 0, 0), "depth", Sha256: new string('F', 64), Presentation: "primary");
        var colors = Enumerable.Range(0, 4).Select(i =>
        {
            var color = binding with { Slot = $"RTV{i}", Position = new("PIX_BINDING_RTV", "PS", 0, i), Format = "R8G8B8A8_UNORM" };
            return depth with { Binding = color, Fact = fact with { Resource = (ulong)i + 1, Binding = color }, Channel = "rgba" };
        }).ToArray();
        var stage = new FrameFlowStage(1, 1, 1, 3, "Depth and color", "Writes visible scene geometry.", "", "", 3,
            [1, 2, 3], [depth, ..colors], [], true, 3, [actions[0]], "internal shading result",
            [new(actions[0], "Geometry", "Fill depth", "api", null)]);
        var raw = new FrameFlowDocument("fixture", null, 0, null, 3, 3, 0, [stage]);
        var doc = FrameFlowPresentation.Prepare(raw, inventory);
        draft.Bindings[(1, 1)] = [fact];
        var issues = ReviewStages(doc, draft);
        Check(issues.Any(i => i.Code == "boundary-inspection" && i.Index == 2) &&
            issues.Any(i => i.Code == "boundary-inspection" && i.Index == 3),
            "A middle Dispatch and a later Draw with reused attachments need separate observations");
        Check(doc.Presentation.Media(stage).Main.Length == 5, "Overview keeps all five primary outputs");
        var outstanding = new FrameFlowReview(1, 2, "stage-steps", "Missing stage explanation");
        Check(FlowPublicationStatus(doc, [outstanding]) == "incomplete" &&
            FlowPublicationStatus(doc, [outstanding with { Code = "media-file" }]) == "needs_review" &&
            FlowPublicationStatus(doc with { AnalysisComplete = true }, [outstanding with { Blocking = false }]) == "complete",
            "Partial explanation publishes without allowing invalid media to publish or hiding its status");
        var afterGap = stage with { First = 3, Last = 3, ActionCount = 1 };
        var partial = FrameFlowPresentation.Prepare(raw with { Stages = [afterGap] }, inventory with { PendingQueues = [2] });
        Check(partial.Covered == 1 && partial.MissingRanges.SequenceEqual([new FlowMissingRange(1, 1, 2, 2)]) &&
            !partial.SourceComplete && !partial.CoverageComplete && IsRestorable(partial, inventory) &&
            !FrameFlowPresentation.TryStageMembers([afterGap, afterGap], actions, out _, out _),
            "Published partial ranges preserve native gaps and reject overlapping stages on restore");
        var withVolume = depth with { VolumeDepth = 4, Point = depth.Point! with { Depth = 3 } };
        Check(ValidOutputPoint(withVolume) && !ValidOutputPoint(withVolume with { Point = withVolume.Point! with { Depth = 4 } }),
            "Volume evidence keeps the selected Z slice inside its proven extent");
        Check(BuildFlowChannels([new("RG"), new("BA")])!.Select(c => c.Channel).SequenceEqual(["rg", "ba"]),
            "Packed channel groups keep the exact RG and BA pairs");
        var stepTwo = fact with { Index = 2, Global = 2 };
        var stepThree = fact with { Index = 3, Global = 3 };
        var branched = stage with { Inputs = [new(fact, stepTwo), new(fact, stepThree), new(stepTwo, stepThree),
            new(stepThree, fact), new(fact with { Queue = 7 }, stepThree)] };
        Check(FrameFlowPresentation.ProcessEdges(branched).Length == 3 && FrameFlowPanel.TestProcessLayout(branched),
            "The same stage renders the proven fork and merge without reversed or cross-queue edges");
        var firstFrame = depth with { Mapping = "fixture", Sha256 = new string('1', 64) };
        var secondFrame = firstFrame with { Fact = stepTwo, Before = firstFrame, Sha256 = new string('2', 64) };
        var thirdFrame = firstFrame with { Fact = stepThree, Before = secondFrame, Sha256 = new string('3', 64) };
        Check(FrameFlowPresentation.AnimationFrames(stage with { Textures = [thirdFrame, firstFrame, secondFrame] })
                .Select(t => t.Fact.Index).SequenceEqual([1, 2, 3]) &&
            FrameFlowPresentation.AnimationFrames(stage with { Textures = [firstFrame, secondFrame, thirdFrame with { Mapping = "other" }] }).Length == 0,
            "Playback follows verified comparisons and rejects incompatible display mappings");
        Check(ValidOutputPoint(depth) && !ValidOutputPoint(depth with { Point = depth.Point! with { Slice = 3 } }),
            "Slice coordinates match the exact bound view");
        Check(issues.Any(i => i.Code == "texture-channels"), "Missing channel explanations block acceptance");
        var other = binding with { View = binding.View! with { Slice = 4 } };
        Check(Disjoint(binding, other) && !Disjoint(binding, binding) && !Disjoint(binding, other with { View = null }),
            "Only proven disjoint writes can be excluded from version checks");
        var buffer = new SampleBinding("Buffer", "UAV", "Output", "UNKNOWN", 0, 0, Bytes: new(16, 32));
        Check(Disjoint(buffer, buffer with { Bytes = new(48, 8) }) && !Disjoint(buffer, buffer with { Bytes = new(47, 8) }),
            "Buffer subranges use half-open byte intervals");
        var reader = fact with { Binding = buffer };
        var lower = new PassHandoff(fact, reader, Bytes: new(16, 20));
        var upper = new PassHandoff(fact with { Index = 2 }, reader, Bytes: new(36, 12));
        Check(CoversRead(reader, [upper, lower]) && !CoversRead(reader, [lower, upper with { Bytes = new(37, 12) }]),
            "Partial buffer contributions must cover every byte of the read");
        var tiled = fact with { Binding = binding with { View = new(0, 2, 3, 2, 1) } };
        var mip = new PassHandoff(fact, tiled, new(0, 1, 3, 2, 1));
        var left = new PassHandoff(fact, tiled, new(1, 1, 3, 1, 1));
        var right = new PassHandoff(fact, tiled, new(1, 1, 4, 1, 1));
        Check(CoversRead(tiled, [left, right, mip]) && !CoversRead(tiled, [mip, right]),
            "Texture handoffs cover mip and slice together");
        Check(MayOverwrite([], binding) && MayOverwrite([fact], binding) &&
            !MayOverwrite([fact with { Binding = other }], binding), "Unknown or overlapping intervening writes block an arrow");
        Check(IsClearTarget("ClearUnorderedAccessViewUint(...,...,obj#304,...,0,nullptr)", fact with { NativeObject = 304 }) &&
            !IsClearTarget("ClearUnorderedAccessViewUint(obj#304,...,obj#9,...)", fact with { NativeObject = 304 }),
            "UAV Clear identifies its resource argument independently of descriptor handles");
        var badSlice = depth with { Point = depth.Point! with { Slice = 2 } };
        draft.Media["receipt"] = depth;
        var changed = FrameFlowPresentation.Prepare(doc with { Stages = [stage with { Textures = [badSlice, ..colors] }] }, inventory);
        Check(changed.Total == doc.Total && changed.Stages[0].Textures.Length == stage.Textures.Length &&
            ReviewStages(changed, draft).Any(r => r.Code == "subresource-preview"), "Replacing one primary image with a wrong slice preserves counts and fails verification");
        const string code = "HorizontalScan";
        RetainFlowShader(draft, new(1, 2, "CS", "il", 5, code, "IL", null));
        RetainFlowShader(draft, new(1, 1, "PS", "il", 6, "; SV_Target  1  xyzw  1 TARGET float xyzw", "IL", null));
        Check(ObservedOutput(draft, colors[1].Fact) != null && ObservedOutput(draft, colors[0].Fact) == null &&
            !RecordedWrite(draft, colors[1].Fact), "An observed MRT stays visible without upgrading a shader signature into a recorded write");
        var unresolved = new FrameFlowReview(1, 2, "step-bindings", "Descriptor identity unavailable");
        var scan = stage with { Steps = [new(actions[1], "Horizontal scan", "Compute the row prefix sum", "shader", code)],
            LocalGaps = [new(2, unresolved.Code, "The independently identified scan stays visible.", code, Slot: "dynamic SRV/UAV")] };
        var scanned = FrameFlowPresentation.Prepare(raw with { Stages = [scan] }, inventory);
        Check(!ClassifyFlowReview(scanned, draft, [unresolved]).Single().Blocking, "A documented independent scan can retain its local descriptor gap");
        Check(ClassifyFlowReview(scanned, draft, [unresolved with { Code = "present-source" }]).Single().Blocking,
            "A local explanation cannot waive an unknown Present source");
        var onPath = actions[1] with { Kind = "Present" };
        var pathDraft = new FrameFlowDraft(null!, inventory with { Actions = [onPath] }, 0, null, 0);
        pathDraft.Bindings[(1, 2)] = [fact with { Index = 2, Binding = binding with { Position = new("PIX_BINDING_BACKBUFFER", "OM", 0, 0) } }];
        RetainFlowShader(pathDraft, new(1, 2, "CS", "il", 5, code, "IL", null));
        Check(ClassifyFlowReview(scanned, pathDraft, [unresolved]).Single().Blocking, "An unresolved binding on the actual Present chain stays blocking");
        var clock = new AcceptanceTestRunner.Clock();
        var watch = new FlowIssueWatch(clock);
        var open = new Dictionary<string,int> { ["dispatch"] = 1, ["other"] = 0 };
        watch.Start("dispatch", 1);
        watch.Attempt("dispatch", 1, "bindings", "root state");
        Check(Refused(() => watch.Attempt("dispatch", 1, "bindings", "root state")), "An identical query needs a relevant new clue");
        watch.Attempt("dispatch", 1, "shader", "CS");
        Check(Refused(() => watch.Attempt("dispatch", 1, "texture", "unrelated image")), "A third investigation path for one issue is refused");
        clock.Now += TimeSpan.FromMinutes(3).Ticks;
        Check(watch.Check(open) == null, "First three-minute inspection leaves the issue open");
        open["other"] = 500;
        clock.Now += TimeSpan.FromMinutes(3).Ticks;
        Check(watch.Check(open) == "dispatch", "Unrelated evidence cannot extend a stalled issue beyond its second inspection");
        var loss = new FlowIssueWatch(clock);
        loss.Attempt("sampling", 4, "texel", "actual output");
        Check(Refused(() => loss.Attempt("sampling", 3, "texel", "actual output")), "Losing evidence does not authorize a duplicate query");
        clock.Now += TimeSpan.FromMinutes(3).Ticks;
        loss.Check(new Dictionary<string, int> { ["sampling"] = 3 });
        clock.Now += TimeSpan.FromMinutes(3).Ticks;
        Check(loss.Check(new Dictionary<string, int> { ["sampling"] = 4 }) == "sampling", "Recovering only previously known evidence cannot reset the timer");
        var sampled = new FrameFlowReview(1, 1, "main-sampled-input", "Identify the displayed sample");
        int prior = FindingEvidence(draft, sampled);
        draft.Texels.Add(new(fact, depth.Point!, "depth", new string('1', 32)));
        RetainFlowShader(draft, new(1, 1, "VS", "il", 7, "vertex transform", "IL", null));
        Check(FindingEvidence(draft, sampled) == prior, "A depth texel and vertex shader at the same event do not advance final color sampling");
        var digest = ReviewDigest(doc, "capture", "revision");
        Check(digest != ReviewDigest(doc with { Stages = [stage with { Title = "changed" }] }, "capture", "revision") &&
            digest != ReviewDigest(doc, "another capture", "revision"), "Visible edits and capture changes invalidate the review receipt");
        var review = new FlowCardReview(0, "Geometry writes depth", 1, "Writes visible scene geometry.", "Draw");
        static bool Refused(Action work)
        {
            try { work(); return false; }
            catch (ArgumentException) { return true; }
        }
        Check(Refused(() => ValidateVisibleReview(draft, doc, review)), "Unread cards cannot be approved");
        draft.ReadCards.Add(0);
        Check(Refused(() => ValidateVisibleReview(draft, doc, review)), "Image-bearing cards require review of actual preview pixels");
        draft.ReadImages.Add((0, depth.Sha256!));
        ValidateVisibleReview(draft, doc, review);
        Check(Refused(() => ValidateVisibleReview(draft, doc, review with { VisibleText = "internal shading result" })),
            "A purpose only stated in the technical appendix cannot satisfy visible review");
        Check(Refused(() => ValidateVisibleReview(draft, doc, review with { EvidenceQuote = "unobserved shader" })),
            "Unobserved source claims cannot satisfy visible review");
    }
}

internal sealed partial class FrameFlowPanel
{
    internal static bool TestProcessLayout(FrameFlowStage stage)
    {
        var graph = BuildFlowProcess(stage)!;
        graph.Measure(new System.Windows.Size(820, double.PositiveInfinity));
        graph.Arrange(new System.Windows.Rect(0, 0, 820, graph.DesiredSize.Height));
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(820, (int)Math.Ceiling(graph.ActualHeight), 96, 96,
            System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(graph);
        return graph.ActualHeight > 30 && bitmap.PixelWidth == 820;
    }
}
