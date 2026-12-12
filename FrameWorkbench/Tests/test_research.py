"""Run with python -B -X utf8 Tests/test_research.py.

Set PIX_RESEARCH_TEST_WORKSPACE and, optionally, PIX_RESEARCH_TEST_STORE to
include read-only checks of the RE9 sample corpus. Only temp directories are written.
"""
import json
import os
from pathlib import Path
import shutil
import sqlite3
import struct
import subprocess
import sys
import tempfile
import tomllib
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from Research import dxil, evidence, live, resources, server, skills
from Research.common import atomic, canonical, checked_file, digest, path_in, read_json
from Research.library import Library
from Research.protocol import HOST, TOOLS
from Research.textures import FORMATS, Surface

WORKSPACE = os.environ.get("PIX_RESEARCH_TEST_WORKSPACE")
STORE = Path(os.environ.get("PIX_RESEARCH_TEST_STORE") or Path(os.environ.get("LOCALAPPDATA", ".")) / "PixFrameWorkbench")
CAP = "1CEF7C958E05DEC1E1896C4CEAF23F2C5F1994FD9F70B2F78556B38CD14D94D3"
ROOT = Path(__file__).resolve().parents[1]


class TemporaryCase(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.path = Path(folder.name)
        self.lib = Library(self.path, self.path / "Store")


class Routing(TemporaryCase):
    def create(self, name, body="步骤", **attributes):
        info = dict(schema=1, risk="read-only", include=["alpha"], exclude=["不要"])
        info.update(attributes)
        raw = "---\nname: " + name + "\ndescription: fixture\nmetadata: " + json.dumps({"pix": info}) + "\n---\n" + body
        file = self.path / ".agents" / "skills" / name / "SKILL.md"
        atomic(file, raw, generated=True)
        return file.parent

    def test_dependencies_budget_references_and_hot_reload(self):
        base = self.create("re9-base")
        atomic(base / "references" / "details.md", "一个例子")
        self.create("re9-child", requires=["re9-base"], recommends=["re9-extra"])
        c = skills.Catalog(self.path)
        self.assertEqual(c.search("alpha"), c.search("alpha"))
        self.assertFalse(c.search("alphabet")["matches"])
        self.assertEqual(len(c.search("不要 alpha")["excluded"]), 2)
        self.assertEqual(c.search("@re9-base 不要 alpha")["matches"][0]["id"], "re9-base")
        result = c.activate(["re9-child"], references=["re9-base/details"])
        self.assertEqual(result["activationOrder"], ["re9-base", "re9-child"])
        self.assertEqual([r["instructions"] for r in result["loaded"]], ["步骤", "步骤", "一个例子"])
        self.assertEqual(c.activate(["re9-child"], budget=7)["requiredBudget"], 12)
        self.assertEqual(c.activate(["re9-child"], budget=12, references=["re9-base/details"])["omitted"], ["re9-base/details"])
        self.assertRaises(ValueError, c.activate, ["re9-child"], references=["re9-base/../outside"])
        self.create("re9-child", body="更新", include=["新内容"])
        self.assertEqual(skills.Catalog(self.path).load("re9-child"), "更新")
        self.assertEqual(c.load("re9-child"), "步骤")

    def test_conflicts_cycles_compatibility_and_scope(self):
        self.create("re9-a", conflicts=["re9-b"])
        self.create("re9-b")
        c = skills.Catalog(self.path)
        self.assertEqual(c.activate(["re9-a", "re9-b"])["loaded"], [])
        self.create("re9-a", requires=["re9-b"])
        self.create("re9-b", requires=["re9-a"])
        self.assertRaisesRegex(ValueError, "循环", skills.Catalog(self.path).activate, ["re9-a"])
        self.create("re9-b", compatibility="other")
        self.assertRaisesRegex(ValueError, "不匹配", skills.Catalog(self.path).activate, ["re9-a"])
        self.create("re9-b", requires=["restore-unreal"])
        self.assertRaisesRegex(ValueError, "未找到", server.dispatch, self.lib, "pix_activate_skills",
                               {"ids": ["re9-b"]}, {"allowedSkillIds": ["re9-b"]})
        self.create("re9-unsafe", risk="project-write")
        self.assertNotIn("re9-unsafe", skills.Catalog(self.path).items)
        self.assertRaises(ValueError, skills.text, ROOT / "Usage.zh-CN.md", self.path)
        self.assertRaises(ValueError, path_in, self.path, "..", "outside")

    def test_explicit_skill_id_does_not_activate_a_prefix(self):
        self.create("re9-ao")
        self.create("re9-ao-extra")
        c = skills.Catalog(self.path)
        for query in ("使用@re9-ao-extra 研究", "用re9-ao-extra查", "$re9-ao-extra 不要 alpha"):
            self.assertEqual([m["id"] for m in c.search(query)["matches"]], ["re9-ao-extra"])

    def test_jsonrpc_round_trip_and_projection(self):
        def request(num, method="tools/call", **params):
            return canonical(dict(id=num, jsonrpc="2.0", method=method, params=params))
        raw = [b"not-json", request(1, "initialize", protocolVersion="2025-06-18"),
               b'{"jsonrpc":"2.0","method":"notifications/initialized"}',
               request(2, "tools/list"),
               request(3, name="pix_measure_texture_regions", arguments=dict(
                   capture=CAP, jobId="A"*64, regions=[dict(x=1, y=1, width=2, height=3, unknown=1)])),
               request(4, name="pix_trace_shader_value", arguments=dict(capture=CAP, stage="PS", globalId=1, queue=2)),
               request(5, name="pix_trace_shader_value", arguments=dict(capture=CAP, stage="CS", globalId=True)),
               request(6, name="pix_live_query", arguments=dict(sessionId="a"*32, tool="pix_run_unreal_python")),
               b"x"*(server.MAX_REQUEST+3), b'{"jsonrpc":"2.0","id":NaN,"method":"ping"}',
               b'{"jsonrpc":"2.0","id":false,"method":"ping"}', request(7, "ping")]
        cmd = [sys.executable, "-I", "-B", "-X", "utf8", str(ROOT / "Research/server.py"), "--workspace", str(self.path)]
        output = subprocess.run(cmd, input=b"\n".join(raw) + b"\n", check=True, capture_output=True, timeout=15)
        replies = [json.loads(s) for s in output.stdout.splitlines()]
        self.assertEqual(len(replies), 11)
        self.assertEqual(replies[0]["error"]["code"], -32700)
        self.assertEqual(replies[1]["result"]["protocolVersion"], "2025-06-18")
        self.assertEqual({t["name"] for t in replies[2]["result"]["tools"]}, set(TOOLS))
        self.assertTrue(all(v["result"]["isError"] for v in replies[3:7]))
        self.assertEqual([r["error"]["code"] for r in replies[-4:-1]], [-32700, -32700, -32600])
        self.assertEqual(replies[-1]["id"], 7)
        self.assertEqual(replies[-1]["result"], {})
        self.assertEqual(read_json(ROOT / "Mcp/ResearchTools.json"), HOST)
        writes = {name for name, t in TOOLS.items() if not t["annotations"]["readOnlyHint"]}
        self.assertEqual(writes, {"pix_refresh_index", "pix_record_live_bindings", "pix_record_live_shader", "pix_export_research_bundle"})

    def test_note_identity_and_paging(self):
        file = self.lib.root / "Pipeline" / "example.md"
        atomic(file, "观察 A\n观察 B")
        ref = self.lib.search("观察")["items"][0]
        page = self.lib.read_note(ref["sha256"], chars=3)
        self.assertEqual(page["text"] + self.lib.read_note(ref["sha256"], page["nextOffset"])["text"], "观察 A\n观察 B")
        self.assertRaises(FileExistsError, atomic, file, "其他说明")
        atomic(file, "更新", generated=True)
        self.assertRaises(ValueError, self.lib.read_note, ref["sha256"])

    def test_structured_event_search_respects_nested_captures(self):
        other = "D"*64
        atomic(self.lib.root/"Pipeline/summary.md", "# 帧摘要\nGID 14 可能关联")
        atomic(self.lib.root/"Pipeline/summary.json", dict(capture=CAP, events=[
            dict(globalId=141, queue=1, index=3, entry="WrongID"),
            dict(globalId=14, queue=2, index=6, entry="First"),
            dict(globalId=14, queue=3, index=8, entry="Second"),
            dict(capture=other, globalId=22, queue=1, index=8, eventType="Present")]))
        result = self.lib.search("Global ID 14")
        self.assertEqual(result["total"], 1)
        self.assertEqual([r["queue"] for r in result["items"][0]["matchedEvents"]], [2, 3])
        for query in ("GID14 WrongID", "GID 14 Present", "GID 14 GID 22"):
            self.assertFalse(self.lib.search(query)["items"])
        self.assertEqual(self.lib.search("帧摘要")["items"][0]["title"], "帧摘要")
        self.assertRaises(ValueError, self.lib.search, "GID 4294967296")


def dds(fmt, data, width=1):
    h = [0]*32
    h[0], h[1], h[2], h[3], h[4], h[5] = int.from_bytes(b"DDS ", "little"), 124, 8, 1, width, len(data)
    h[19:22] = [32, 4, int.from_bytes(b"DX10", "little")]
    return struct.pack("<37I", *h, fmt, 3, 0, 1, 0) + data


def surface(fmt, data, width=1):
    return Surface(dds(fmt, data, width), FORMATS[fmt])


class NativeMeasurements(TemporaryCase):
    def test_codes_mask_histogram_profile_and_bounds(self):
        packed = 258 | (837 << 10) | (648 << 20) | (2 << 30)
        s = surface(24, struct.pack("<II", packed, 0), 2)
        r = s.measure(domain="code", channels="RGBA", mask=dict(channel="A", equals=2),
                      histogram=4, profile="x", profileBins=2)["regions"][0]
        self.assertEqual(r["coverage"], .5)
        self.assertEqual([r["channels"][c]["median"] for c in "RGBA"], [258, 837, 648, 2])
        self.assertEqual(sum(r["channels"]["A"]["histogram"]["counts"]), 1)
        self.assertEqual(r["channels"]["R"]["profile"][-1]["mean"], None)
        self.assertEqual(s.measure(decode=dict(mode="field", swizzle="A", offset=1, bits=1))["regions"][0]["channels"]["A"]["max"], 1)
        self.assertRaises(ValueError, s.measure, decode=dict(mode="field", swizzle="A", bits=3))
        self.assertRaises(ValueError, s.measure, regions=[dict(x=1, y=0, width=2, height=1)])
        self.assertRaises(ValueError, s.measure, mask=dict(channel="A", equals=4))
        self.assertRaises(ValueError, Surface, dds(24, b"\x00"*3), FORMATS[24])
        self.assertRaises(ValueError, Surface, dds(24, b"\x00"*4), FORMATS[28])

    def test_normals_srgb_hdr_invalid_and_repeat(self):
        zero = surface(2, struct.pack("<ffff", 0, 0, 0, 1))
        self.assertEqual(zero.measure(decode=dict(mode="normal", swizzle="RGB"))["regions"][0]["channels"]["X"]["invalid"], 1)
        for mode in ("oct", "reconstruct-z"):
            normal = zero.measure(decode=dict(mode=mode, swizzle="RG"))["regions"][0]["channels"]
            self.assertEqual(normal["Z"]["median"], 1)
        srgb = surface(29, bytes([128]*4))
        stats = srgb.measure(channels="RA")["regions"][0]["channels"]
        self.assertAlmostEqual(stats["R"]["median"], .2158605001)
        self.assertAlmostEqual(stats["A"]["median"], 128/255)
        self.assertAlmostEqual(srgb.measure(domain="linear")["regions"][0]["channels"]["R"]["median"], .2158605001)
        snorm = surface(63, bytes([128, 127]), 2)
        self.assertEqual(snorm.measure()["regions"][0]["channels"]["R"]["median"], 0)
        hdr = surface(26, struct.pack("<I", (16<<6) | ((15<<6)<<11) | ((14<<5)<<22)))
        self.assertEqual([v["mean"] for v in hdr.measure(channels="RGB")["regions"][0]["channels"].values()], [2, 1, .5])
        self.assertEqual(surface(41, struct.pack("<f", float("inf"))).measure()["regions"][0]["channels"]["R"]["valid"], 0)
        self.assertEqual(srgb.measure(repeat=surface(29, bytes([128,128,128,129])))["repeatChangedPixels"], 1)
        self.assertRaises(ValueError, srgb.measure, repeat=hdr)

    def test_receipt_rejects_mutation_and_wrong_capture(self):
        raw = dds(28, bytes([1, 2, 3, 4]))
        rec = dict(Kind="texture", FileName="event-1.dds", Sha256=digest(raw), Bytes=len(raw),
                   Source=dict(CaptureSha256=CAP, GlobalId=1, Format=FORMATS[28], ReplayVersion=0, Slot="PS t0"))
        job = rec["JobId"] = evidence.source_id(rec)
        folder = self.lib.dt / "Exports" / job
        atomic(folder/"manifest.json", rec)
        atomic(folder/rec["FileName"], raw)
        self.assertEqual(evidence.receipt(self.lib.dt, job, CAP, True)[1], raw)
        self.assertRaises(ValueError, evidence.receipt, self.lib.dt, job, "A"*64, True)
        atomic(folder/rec["FileName"], raw[:-1] + b"\x09", generated=True)
        self.assertRaises(ValueError, evidence.receipt, self.lib.dt, job, CAP, True)
        rec["Source"]["Slot"] = "PS t1"
        atomic(folder/"manifest.json", rec, generated=True)
        self.assertRaises(ValueError, evidence.receipt, self.lib.dt, job, CAP)


class StaticAnalysis(TemporaryCase):
    def test_output_signature_and_missing_identifiers(self):
        ir = """; Output signature:
; Name Index Mask Register SysValue Format Used
; SV_Depth 0 N/A oDepth DEPTH float YES
; SV_Target 2 xyzw 2 TARGET float xyzw
;
; shader hash: 00112233
define void @Main() {
 %1 = fmul float 1.0, 2.0
 call void @dx.op.storeOutput.f32(i32 5, i32 0, i32 0, i8 0, float %1)
 call void @dx.op.storeOutput.f32(i32 5, i32 1, i32 0, i8 2, float %1)
 ret void
}
"""
        graph = dxil.graph(ir)
        self.assertEqual(graph.outputs, {1: "RTV2"})
        s = graph.trace(slot="RTV2", channel="B")
        self.assertEqual([n["op"] for n in s["items"]], ["storeOutput", "fmul"])
        self.assertEqual(graph.trace(slot="RTV2", channel="A")["evidence"], "no-static-match")
        self.assertRaises(ValueError, graph.trace, value="%absent")
        self.assertRaises(ValueError, dxil.graph, "PS_Main")
        self.assertRaises(ValueError, dxil.graph, "define void @f() {\n}\n")

    def test_heap_address_and_masked_stores(self):
        ir = """define void @Main() {
 %c = call %dx.types.Handle @dx.op.createHandleFromHeap(i32 218, i32 %idx, i1 false, i1 true)
 %a = call %dx.types.Handle @dx.op.annotateHandle(i32 216, %dx.types.Handle %c, %dx.types.ResourceProperties { i32 13, i32 32768 })
 %r = call %dx.types.CBufRet.f32 @dx.op.cbufferLoadLegacy.f32(i32 59, %dx.types.Handle %a, i32 1)
 %v = extractvalue %dx.types.CBufRet.f32 %r, 2
 %u = call %dx.types.Handle @dx.op.createHandleFromBinding(i32 217, %dx.types.ResBind { i32 0, i32 0, i32 3, i8 1 }, i32 0, i1 false)
 %i = call %dx.types.ResRet.f32 @dx.op.textureLoad.f32(i32 66, %dx.types.Handle %u, i32 undef, i32 %x, i32 %y, i32 undef, i32 undef, i32 undef, i32 undef)
 %b = extractvalue %dx.types.ResRet.f32 %i, 2
 call void @dx.op.textureStore.f32(i32 67, %dx.types.Handle %u, i32 %x, i32 %y, i32 undef, float undef, float undef, float %v, float undef, i8 4)
 ret void
}
"""
        g = dxil.graph(ir)
        v = g.trace(section="constants")["items"][0]
        self.assertNotIn("slot", v)
        self.assertEqual((v["heapIndex"], v["viewByteOffset"]), ("%idx", 24))
        self.assertEqual(g.trace(slot="u0", channel="B", space=0)["total"], 0)
        self.assertEqual(g.trace(slot="u0", channel="R", space=3)["total"], 0)
        b = g.trace(slot="u0", channel="B", space=3)
        self.assertEqual((b["direction"], b["seedCount"]), ("backward", 1))
        self.assertEqual(b["items"][1]["result"], "%v")
        self.assertEqual(g.trace(slot="u0", channel="B", space=3, direction="forward")["items"][0]["result"], "%b")

    @staticmethod
    def fact(index, slot, *, layer=0, count=1, queue=1, native=17, resource=33):
        binding = dict(kind="Texture", role="Input" if slot.startswith("PS") else "Output", slot=slot,
                       format="R16_FLOAT", position=dict(space=0, stage="PIX_PIPELINE_STAGE_PS" if slot.startswith("PS") else "PIX_PIPELINE_STAGE_OM"),
                       view=dict(mip=0, mips=1, slice=layer, slices=count, samples=1))
        return dict(queue=queue, index=index, resource=resource, nativeObject=native, binding=binding, **{"global": index+100})

    def test_views_discard_alias_and_fences(self):
        anchor = self.fact(11, "PS t1, space0", count=3)
        layer1 = self.fact(8, "RTV0", layer=1, resource=22)
        layer2 = self.fact(10, "RTV0", layer=2)
        foreign = self.fact(25, "CS u0, space0", queue=3)
        other = self.fact(9, "RTV0", native=99)
        facts = [layer1, layer2, foreign, other, anchor]
        args = dict(globalId=111, slot="t1", stage="PS")
        before = resources.trace(facts, [], [], **args)
        self.assertEqual(before["nearestQueueCandidate"]["viewOverlap"], "partial")
        self.assertEqual(before["aliases"], ["22", "33"])
        self.assertEqual(before["unconfirmedCrossQueueCount"], 1)
        self.assertFalse(before["fenceOrderedCandidates"])
        self.assertEqual(resources.trace(facts, [], [], **args, slice=1)["nearestKnownViewCandidate"]["globalId"], 108)
        self.assertRaises(ValueError, resources.trace, facts, [], [], **args, slice=3)
        self.assertFalse(resources.binding_matches(anchor, "PS t1, space0", "PS", 1))
        self.assertFalse(resources.binding_matches(anchor, "t1", "CS", 0))
        ordered = resources.trace(facts, [], [], **args, ordering=[dict(queue=3, index=25, proof={"fenceId": "1"}, state="before")])
        self.assertEqual(len(ordered["fenceOrderedCandidates"]), 1)
        self.assertEqual(ordered["pixelContribution"], "unknown")
        history = [dict(resource=33, events=[dict(queue=1, index=9, globalId=109, name="DiscardResource", slot="dest", kind=1)])]
        cut = resources.trace([layer1, anchor], history, [], **args)
        self.assertIsNone(cut["nearestQueueCandidate"])
        self.assertIsNone(cut["nearestKnownViewCandidate"])
        self.assertTrue(cut["items"][1]["pastDiscard"])
        self.assertEqual(before["anchor"]["view"]["slices"], 3)

    def test_live_receipt_requires_one_position(self):
        def read(tool, **kw):
            return dict(queue=1, index=80, replayGlobalId=7, bindings=[])
        self.assertRaises(ValueError, live._bindings, read, dict(globalId=7, queue=1, index=79))
        self.assertRaises(ValueError, live._bindings, read, dict(globalId=6))

    def test_draft_and_live_layout_have_same_sampler_scope(self):
        anchor = self.fact(11, "PS t1, space0")
        sampler = self.fact(11, "Static Sampler [2, space=32]")
        sampler["binding"]["position"]["binding"] = "PIX_BINDING_STATIC_SAMPLER"
        self.assertEqual(resources.layout([anchor]), resources.layout([sampler, anchor]))
        self.assertNotEqual(resources.layout([anchor]), resources.layout([anchor, self.fact(11, "RTV0")]))

    def test_recording_is_atomic_across_replay_change(self):
        capture = b"local synthetic capture"
        sha = digest(capture)
        atomic(self.lib.captures/"RE9_test.wpix", capture)
        self.lib.refresh()
        session = "a"*32
        il = "define void @Example() {\n  ret void\n}\n"
        info = dict(sessionId=session, capture=sha)
        change = True

        def reply(lib, sid, tool, args):
            self.assertEqual(sid, session)
            meta = dict(replayModId=2 if change and tool == "pix_get_context" else 1,
                        replayVersion=0, captureId=sha)
            if tool == "pix_get_event":
                row = dict(resourceId="91", nativeObject="12", name="binding",
                           binding=dict(Kind="Texture", Slot="CS t0, space0", Format="R16_FLOAT", Role="Input"))
                result = dict(queue=1, index=10, replayGlobalId=8, bindings=[row], action="Dispatch", eventType="Dispatch")
            elif tool == "pix_trace_shader_value":
                result = dict(queue=1, index=10, ilSha256=digest(il.encode()), entry="Example", signals={})
            elif tool == "pix_get_shader":
                start = args["offset"]
                result = dict(codeKind="IL", code=il[start:start+16],
                              nextOffset=start+16 if start+16 < len(il) else None)
            elif tool == "pix_get_context":
                result = dict(replayReady=True)
            else:
                self.fail("Unexpected PIX call " + tool)
            return dict(capture=sha, result=dict(**result, captureContext=meta))

        with patch.object(live, "descriptor", return_value=info), patch.object(live, "query", side_effect=reply):
            self.assertRaises(live.ReplayChanged, live.record_shader, self.lib, session, 8, "CS")
            self.assertRaises(live.ReplayChanged, live.record_bindings, self.lib, session, [dict(globalId=8)])
            self.assertFalse((self.lib.root/"Captures"/sha/"live").exists())
            self.assertFalse((self.lib.dt/"ResearchCache").exists())
            change = False
            result = live.record_shader(self.lib, session, 8, "CS")
            self.assertEqual(result["ilSha256"], digest(il.encode()))
            self.assertEqual(self.lib.frame(sha)[0].shader(8, "CS")["entry"], "Example")
            self.assertFalse((self.lib.dt/"FrameFlows").exists())
            self.assertEqual((self.lib.captures/"RE9_test.wpix").read_bytes(), capture)
            self.assertEqual(live.record_shader(self.lib, session, 8, "CS")["record"], result["record"])

    def test_stale_or_missing_cache_does_not_replace_live_history(self):
        anchor = self.fact(9, "PS t1, space0")
        r = server.live_chain(self.lib, dict(capture=CAP, anchor=anchor, facts=[anchor],
                              history=[dict(resource=33, events=[dict(queue=1, index=8, globalId=108,
                              name="Draw", kind=1, slot="RTV0")])]), dict(globalId=109, slot="t1"))
        self.assertEqual((r["reusedBindings"], r["unknownViewCount"]), (0, 1))

    def test_cross_frame_only_verified_static_claims(self):
        code = b"one\ntwo\n   \n"
        sha = digest(code)
        atomic(self.lib.dt/"FrameFlows/v2/Shaders"/(sha+".txt"), code)
        claim = dict(text="static", scope="static-IL", grade="shader", stage="PS", lines=[1, 2], globalIds=[1], ilSha256=sha)
        rows = [claim, dict(claim, scope="single-capture"), dict(claim, grade="inference"),
                dict(claim, lines=[3]), dict(claim, stage="CS"), dict(claim, lines=[True]),
                dict(claim, lines=[4]), dict(claim, globalIds=[2]), dict(claim, ilSha256="0"*64)]
        atomic(self.lib.root/"GBuffer"/"note.json", dict(schema="pix-analysis/v1", capture=CAP, claims=rows))
        verified = [dict(capture=CAP, globalId=1, stage="PS", ilSha256=sha)]
        self.assertEqual([r["stage"] for r in self.lib.static_claims(sha, verified)], ["PS"])
        self.assertFalse(self.lib.static_claims(sha, []))

    def test_handoff_rechecks_shader_citations_and_skips_bad_claims(self):
        raw = b"define void @Example() {\n  ret void\n}\n"
        cap, sha = digest(b"example"), digest(raw)
        atomic(self.lib.captures/"RE9_test.wpix", b"example")
        atomic(evidence.il_path(self.lib.dt, sha), raw)
        row = dict(queue=1, index=2, globalId=3, capture=cap, replayVersion=0,
                   schema="pix-live-shader/v1", stage="CS", ilSha256=sha)
        atomic(self.lib.root/"Captures"/cap/"live"/(digest(canonical(row))+".json"), canonical(row))
        c = dict(grade="shader", stage="CS", ilSha256=sha, lines=[2], globalIds=[3], text="example")
        atomic(self.lib.root/"GBuffer/note.json", dict(schema="pix-analysis/v1", capture=cap, claims=[
            c, dict(c, stage="PS"), dict(c, lines=[4]), dict(c, lines=[0]), dict(c, globalIds=[False])]))
        self.lib.refresh()
        args = dict(category="GBuffer", capture=cap, title="test", events=[dict(globalId=3)])
        result = server.dispatch(self.lib, "pix_export_research_bundle", args)
        self.assertEqual(result["claims"], 1)
        self.assertEqual(len(result["skipped"]), 4)
        self.assertEqual(server.dispatch(self.lib, "pix_export_research_bundle", args), result)


@unittest.skipUnless(WORKSPACE, "Set PIX_RESEARCH_TEST_WORKSPACE to run the sample corpus checks")
class Corpus(TemporaryCase):
    def setUp(self):
        super().setUp()
        self.src = Library(Path(WORKSPACE), STORE)
        self.frame, self.inv = self.src.frame(CAP)

    def job(self, prefix):
        return next(t["jobId"] for t in self.inv["textures"] if t["jobId"].startswith(prefix))

    def test_rebuild_projection_without_wpix_or_store(self):
        # The only writes are into the test's temporary directory.
        records = list(self.src.inventories())
        for p in self.src.root.rglob("pix.generated*.json"):
            dst = self.lib.root / p.relative_to(self.src.root)
            dst.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(p, dst)
        self.assertFalse(self.lib.captures.exists())
        self.assertFalse(self.lib.dt.exists())
        stats = self.lib.reindex()
        self.assertEqual(len(records), stats["captures"])
        self.assertEqual(sum(len(r["shaders"]) for r in records), stats["shaders"])
        conn = sqlite3.connect(self.lib.db.as_uri() + "?mode=ro", uri=True)
        try:
            self.assertEqual(conn.execute("PRAGMA integrity_check").fetchone()[0], "ok")
            self.assertEqual(conn.execute("SELECT count(*) FROM binding").fetchone()[0],
                             sum(r["bindingFacts"] for r in records))
        finally:
            conn.close()
        self.assertIsNotNone(self.lib.query("SELECT data FROM inventory"))
        atomic(self.lib.master, {}, generated=True)
        self.assertIsNone(self.lib.query("SELECT data FROM inventory"))

    def test_all_saved_il_and_immutable_slices(self):
        references = read_json(self.src.root / "Shaders/pix.generated.json")
        seen = set()
        for item in references:
            sha = item["ilSha256"]
            self.assertNotIn(sha, seen)
            seen.add(sha)
            data = checked_file(evidence.il_path(self.src.dt, sha), 16 << 20, sha)
            g = dxil.Graph(data.decode("utf-8-sig"))
            self.assertEqual(g.sha, sha)
            self.assertEqual(g.header.get("entry"), item.get("entry"))
            g.signals()
            for key in g.accesses:
                self.assertIn(key, g.nodes)
        self.assertGreaterEqual(len(seen), 283)
        q = self.frame.slice(1394, "CS", section="constants")
        self.assertEqual(q["recordedConstants"], 8)
        self.assertTrue(q["constantsComplete"])
        self.assertEqual(next(r["constant"]["value"] for r in q["items"] if r["viewByteOffset"] == 368), "1920")
        sha = q["ilSha256"]
        data = checked_file(evidence.il_path(self.src.dt, sha), 16 << 20, sha)
        bare = dxil.graph(data.decode("utf-8-sig")).trace(section="constants")
        self.assertFalse(any("binding" in r or "constant" in r for r in bare["items"]))
        self.assertFalse(self.frame.slice(1387, "PS", section="constants")["constantsComplete"])
        a = self.frame.slice(1397, "CS", section="accesses")["signals"]
        self.assertEqual((a["textureLoads"], a["textureStores"], a["waveOrQuad"]), (6, 1, 0))
        self.assertTrue(a["literalSameLoadStoreAddress"])
        self.assertEqual(self.frame.slice(1356, "CS", slot="u0", channel="B")["items"][0]["line"], 309)

    def test_corpus_scope_and_partial_queries(self):
        self.assertFalse(self.src.status(self.inv))
        self.assertEqual(self.inv["published"]["covered"], 1061)
        self.assertFalse(self.inv["published"]["analysisComplete"])
        study = self.frame.study_info()
        self.assertTrue(any(n["grade"] == "legacy-manual" for n in study["channelNotes"]))
        first = self.src.summary(CAP, section="versions", nativeObject="1800", count=2)
        second = self.src.summary(CAP, section="versions", nativeObject="1800", count=2, offset=first["nextOffset"])
        self.assertNotEqual(first["items"], second["items"])
        self.assertEqual(first["items"], [
            row for row in self.src.versions(self.inv) if row.get("nativeObject") == 1800][:2])
        self.assertRaises(ValueError, self.src.summary, CAP, section="versions", nativeObject="0")
        matches = self.src.matches(CAP, 1394, "CS")
        self.assertGreaterEqual(matches["counts"]["same-il"], 5)
        self.assertTrue(matches["staticClaims"])
        self.assertTrue(all(c["scope"] == "static-IL" and "constants" not in c for c in matches["staticClaims"]))
        for r in self.src.matches(CAP, 650, "PS")["items"]:
            if r["match"] == "layout-candidate":
                self.assertNotEqual(r["ilSha256"], self.frame.shader(650, "PS")["ilSha256"])

    def test_queue_sync_and_disjoint_shadow_layers(self):
        for slot, gid, fence in [("t4", 774, "7676"), ("t11", 1356, "7788"), ("t21", 1379, "7788")]:
            t = self.frame.trace(globalId=1387, stage="PS", slot=slot)
            hit = next(x for x in t["fenceOrderedCandidates"] if x["globalId"] == gid)
            self.assertEqual(hit["fence"]["fenceId"], fence)
            self.assertEqual(hit["fence"]["signalValue"], hit["fence"]["waitValue"])
        self.assertGreater(self.frame.trace(globalId=1379, slot="t7")["unconfirmedCrossQueueCount"], 0)
        for layer, gid in [(0, 885), (1, 1004), (4, 1334), (31, None)]:
            data = self.frame.trace(globalId=1387, stage="PS", slot="t14", mip=0, slice=layer)
            self.assertEqual(data["unknownViewCount"], 0)
            self.assertEqual((data["nearestKnownViewCandidate"] or {}).get("globalId"), gid)

    def test_cold_captures_without_flow_drafts(self):
        for cap, main, compose, present in (("2603B18C",1089,1092,1394), ("DD47E1AD",985,988,1275)):
            frame, _ = self.src.frame(cap)
            self.assertEqual(frame.shader(main, "CS")["ilSha256"], self.frame.shader(1394, "CS")["ilSha256"])
            self.assertEqual(frame.shader(compose, "CS")["ilSha256"], self.frame.shader(1397, "CS")["ilSha256"])
            self.assertEqual(frame.slice(main, "CS", section="constants")["recordedConstants"], 8)
            versions = self.src.summary(cap, section="versions", globalId=present)
            self.assertTrue(any(v.get("eventType") == "Present" for v in versions["items"]))
        for g, stage in [(1394,"CS"), (1397,"CS"), (1711,"PS"), (1720,"CS"), (1722,"PS")]:
            self.assertGreaterEqual(self.src.matches(CAP, g, stage)["counts"]["same-il"], 7)

    def test_desktop_config_end_to_end(self):
        cfg = tomllib.loads((self.src.workspace/".codex/config.toml").read_text("utf-8-sig"))["mcp_servers"]["pix_research"]
        args = cfg["args"]
        self.assertTrue(cfg["enabled"])
        self.assertEqual(Path(cfg["command"]).resolve(), Path(sys.executable).resolve())
        self.assertEqual(args[:4], ["-I", "-B", "-X", "utf8"])
        self.assertEqual(Path(args[4]).resolve(), ROOT / "Research/server.py")
        self.assertEqual(args[5::2], ["--workspace", "--store"])
        self.assertEqual(len(args), 9)
        self.assertEqual(Path(args[6]).resolve(), self.src.workspace)
        self.assertEqual(Path(args[8]).resolve(), self.src.dt)
        def request(number, method, **params):
            return canonical(dict(jsonrpc="2.0", id=number, method=method, params=params))
        calls = [("search_skills", dict(query="对比两份抓帧的跨帧数据")),
                 ("search_knowledge", dict(capture=CAP, query="GID1394 SSS")),
                 ("search_knowledge", dict(capture="2603B18C", query="Global ID 1394 Present")),
                 ("search_knowledge", dict(capture="DD47E1AD", query="GID 1394", category="Shaders")),
                 ("frame_summary", dict(capture="2603B18C", section="versions", globalId=1394)),
                 ("find_shader_matches", dict(capture=CAP, globalId=1394, stage="CS"))]
        note = next(r for r in self.src.notes() if r["file"] == "SkinSSS/151702.md")
        calls.append(("read_knowledge", dict(sha256=note["sha256"], chars=140)))
        wire = [request(1, "initialize", protocolVersion="2025-06-18"),
                canonical(dict(jsonrpc="2.0", method="notifications/initialized")), request(2, "tools/list")]
        wire.extend(request(i, "tools/call", name="pix_"+name, arguments=args_) for i, (name, args_) in enumerate(calls, 3))
        proc = subprocess.run([cfg["command"], *args], input=b"\n".join(wire)+b"\n", check=True,
                              capture_output=True, timeout=40, cwd=self.path)
        replies = [json.loads(b) for b in proc.stdout.splitlines()]
        self.assertEqual([r["id"] for r in replies], list(range(1, 3+len(calls))))
        self.assertEqual(replies[0]["result"]["serverInfo"]["name"], "pix_research")
        self.assertEqual({t["name"] for t in replies[1]["result"]["tools"]}, set(TOOLS))
        for r in replies[2:]:
            self.assertFalse(r["result"]["isError"], r)
        route, main, end, outside, versions, matches, content = [r["result"]["structuredContent"] for r in replies[2:]]
        self.assertEqual(route["matches"][0]["id"], "re9-cross-frame")
        self.assertEqual(main["items"][0]["sample"]["entry"], "SSSSSMainPass_CS")
        self.assertTrue(end["items"])
        self.assertTrue(all(h["capture"].startswith("2603B18C") and h["globalId"] == 1394
                            and h["index"] == 4428 for row in end["items"] for h in row["matchedEvents"]))
        self.assertEqual(outside["total"], 0)
        self.assertEqual(versions["items"][0]["eventType"], "Present")
        self.assertGreaterEqual(matches["counts"]["same-il"], 7)
        self.assertEqual(content["text"], note["text"][:140])

    def test_native_texture_receipts_and_repeat(self):
        point = dict(x=1108, y=512, width=1, height=1)
        for prefix, expected in [("31DCB648", [258, 837, 648, 2]), ("164A2E47", [8328, 5637, 4228, 65535])]:
            r = self.src.measure(CAP, self.job(prefix), channels="RGBA", domain="code", regions=[point])
            self.assertEqual([r["regions"][0]["channels"][c]["median"] for c in "RGBA"], expected)
        rois = [dict(x=995, y=434, width=41, height=80), dict(x=1214, y=455, width=41, height=80)]
        res = self.src.measure(CAP, self.job("6D3BA5B3"), repeatJobId=self.job("FCC987A9"), regions=rois)
        self.assertEqual(res["repeatChangedPixels"], 163)
        self.assertEqual([r["repeatChangedPixels"] for r in res["regions"]], [0, 0])
        self.assertRaises(ValueError, self.src.measure, CAP, self.job("6D3BA5B3"), repeatJobId=self.job("31DCB648"))
        masked = self.src.measure(CAP, self.job("31DCB648"), mask=dict(channel="A", equals=2), regions=rois)
        self.assertEqual([r["selected"] for r in masked["regions"]], [189, 0])

    def test_cross_frame_table_and_native_receipt_integrity(self):
        lookup = {}
        jobs = set()
        for item in self.src.inventories():
            cap = item["capture"]
            for r in item["shaders"]:
                lookup[(cap, r["queue"], r["index"], r["stage"], r["ilSha256"])] = r
            for t in item["textures"]:
                m, _ = evidence.receipt(self.src.dt, t["jobId"], cap, payload=True)
                self.assertEqual((m["Source"], m["Sha256"]), (t["source"], t["sha256"]))
                jobs.add(t["jobId"])
        self.assertGreaterEqual(len(jobs), 12)
        table = read_json(self.src.root/"Shaders/eight-captures.json")
        self.assertEqual(len({r["capture"] for r in table["captures"]}), 8)
        anchor = next(r for r in table["captures"] if r["capture"] == table["anchor"])
        expected = {v["entry"]: (v["stage"], v["ilSha256"]) for v in anchor["events"]}
        self.assertEqual(len(expected), 5)
        for row in table["captures"]:
            self.assertEqual({e["entry"]: (e["stage"], e["ilSha256"]) for e in row["events"]}, expected)
            for ref in row["events"]:
                target = lookup[row["capture"], ref["queue"], ref["index"], ref["stage"], ref["ilSha256"]]
                for k in ("capture", "entry", "globalId", "source", "liveRecord", "layoutSha256"):
                    self.assertEqual(ref[k], target[k])

    def test_workflows_and_on_disk_claims(self):
        c = skills.Catalog(self.src.workspace)
        self.assertEqual(c.messages, [])
        for key, info in c.items.items():
            query = info["include"][0]
            self.assertIn(key, [r["id"] for r in c.search(query, topK=12)["matches"]])
            if info["exclude"]:
                bad = query + " " + info["exclude"][0]
                self.assertIn(key, [r["id"] for r in c.search(bad, topK=12)["excluded"]])
            self.assertTrue(c.activate([key], budget=32768)["loaded"])
            for ref in info["references"]:
                self.assertTrue(c.load(key, ref))
        self.assertGreaterEqual(sum(k.startswith("re9-") for k in c.items), 8)
        self.assertTrue(self.src.search("皮肤散射", category="SkinSSS")["items"])
        notes = list(self.src.notes())
        by_file = {r["file"]: r["sha256"] for r in notes}
        checked = 0
        for row in notes:
            if not row["file"].endswith("-analysis.json"):
                continue
            note = json.loads(row["text"])
            for link in note.get("relatedRecords", []):
                self.assertEqual(by_file[row["category"]+"/"+link["file"]], link["sha256"])
            for claim in note.get("claims", []):
                if claim["grade"] == "shader":
                    sha = claim["ilSha256"]
                    lines = checked_file(evidence.il_path(self.src.dt, sha), 16 << 20, sha).splitlines()
                    self.assertTrue(all(0 < n <= len(lines) and lines[n-1].strip() for n in claim["lines"]))
                    checked += 1
        self.assertGreaterEqual(checked, 20)

    def test_actual_questions_and_shader_entry_names(self):
        c = skills.Catalog(self.src.workspace)
        cases = {
            "frame-overview": ("整帧里最后几个渲染阶段是什么", "帮我解释 RE9 渲染管线"),
            "hair-eye": ("眼睛为什么这么亮", "眼部反射用哪个 pass", "PS_EyeballCopy", "CS_ShellFurPreTransform"),
            "gbuffer": ("贴花是否覆盖法线", "VolumeDecalCustomMaterialPS", "PS_GBuffer"),
            "lighting": ("间接照明从哪里来", "DeferredPS", "IndirectIlluminationCS"),
            "skin-sss": ("肤色泛红是什么造成的", "FastScreenSpaceSubsurfaceScatteringParam"),
            "shadow-ao": ("CSGTAO", "CSTAA", "PS_MeshletShadow", "查一下环境光遮挡"),
            "postprocess": ("RE9 的后期抗锯齿是怎么做的", "OCIOTransformWithBakeLUTPS", "FXAA_PS"),
            "cross-frame": ("帧间怎么匹配同一个Shader", "对比不同捕获中的同一份 IL"),
        }
        for key, queries in cases.items():
            for query in queries:
                with self.subTest(query=query):
                    self.assertEqual(c.search(query, topK=1)["matches"][0]["id"], "re9-"+key)
        for query in ("CS_SkinningMeshTransform", "蒙皮权重", "操作系统 HDR 设置", "投影矩阵求逆", "眼睛绑定骨骼", "帧间插值"):
            self.assertFalse(c.search(query)["matches"], query)
        for query, targets in [("延迟渲染到次表面散射怎么交接", {"re9-lighting", "re9-skin-sss"}),
                               ("眼睛的 AO 怎么加进去", {"re9-hair-eye", "re9-shadow-ao"}),
                               ("比对两帧的皮肤散射", {"re9-cross-frame", "re9-skin-sss"}),
                               ("查 151702 和 151622 的 GID 1394。再找两帧里相同的散射主计算。",
                                {"re9-cross-frame", "re9-skin-sss"})]:
            ids = [r["id"] for r in c.search(query, topK=2)["matches"]]
            self.assertEqual(set(ids), targets)
            self.assertEqual(c.activate(ids, budget=12000)["activationOrder"], ids)

    def test_handoff_integrity_and_deduplication(self):
        found = 0
        for manifest in (self.src.root / "Experiments/SkinSSS").glob("*/manifest.json"):
            d = read_json(manifest)
            if d.get("capture") != CAP or d.get("title") != "从延迟光照到皮肤散射的两路颜色交接":
                continue
            found += 1
            self.assertEqual(digest(canonical(d)), manifest.parent.name)
            self.assertEqual(d["skipped"], [])
            self.assertEqual(len(d["events"]), 4)
            self.assertEqual(len(d["textures"]), 2)
            self.assertEqual(len(d["measurements"]), 8)
            self.assertEqual(len(d["claims"]), 13)
            for line in manifest.with_name("SHA256SUMS").read_text(encoding="utf8").splitlines():
                key, name = line.split("  ")
                self.assertIn(name, ("manifest.json", "review.md"))
                self.assertEqual(digest(manifest.with_name(name).read_bytes()), key)
            for ref in d["relatedRecords"]:
                self.assertEqual(digest(path_in(self.src.root, ref["file"]).read_bytes()), ref["sha256"])
            # Reproduce from the original evidence, with all writes confined to this test's temporary root.
            sandbox = SimpleNamespace(root=self.lib.root, dt=self.src.dt, frame=self.src.frame,
                                      notes=self.src.notes, status=self.src.status)
            copy = server.bundle(sandbox, capture=CAP, category=d["category"], title=d["title"], events=d["events"],
                                 jobIds=[t["jobId"] for t in d["textures"]], relatedCategories=d["includedTopics"][1:],
                                 hypothesis=d["hypothesis"], experiment=d["proposedExperiment"], questions=d["openQuestions"])
            self.assertEqual(copy["bundleId"], manifest.parent.name)
            for name in ("manifest.json", "review.md", "SHA256SUMS"):
                self.assertEqual((Path(copy["directory"])/name).read_bytes(), manifest.with_name(name).read_bytes())
        self.assertGreater(found, 0)


if __name__ == "__main__":
    unittest.main(verbosity=2)
