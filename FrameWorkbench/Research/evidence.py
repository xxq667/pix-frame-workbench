"""Trust only managed receipts, capture-matched caches and content-addressed IL."""
from functools import lru_cache
import hashlib
import json
from pathlib import Path
import re

from . import dxil, resources
from .common import SHA, checked_file, compact, digest, path_in, read_json, stamp


@lru_cache(maxsize=12)
def cached_json(path, signature):
    data = checked_file(path)
    if tuple(stamp(path)) != signature:
        raise OSError("读取过程中证据文件已改变")
    return json.loads(data.decode("utf-8-sig")), digest(data)


def snapshot(path):
    if not path.is_file():
        return {}, None
    return cached_json(path, tuple(stamp(path)))


def capture_digest(path, old=None):
    sig = stamp(path)
    if old and old.get("fileStamp") == sig and old.get("name") == path.name and SHA.fullmatch(old["capture"]):
        return old["capture"], sig
    with path.open("rb") as file:
        sha = hashlib.file_digest(file, "sha256").hexdigest().upper()
    if sig != stamp(path):
        raise OSError(f"计算哈希时捕获变化 {path.name}")
    return sha, sig


def source_id(m):
    # Match System.Text.Json's default encoder and property order in PixExportStore.
    data = dict(kind=m["Kind"], fileName=m["FileName"], hash=m["Sha256"], source=m["Source"])
    raw = json.dumps(data, ensure_ascii=True, separators=(",", ":"))
    raw = raw.replace('\\"', r"\u0022")
    raw = re.sub(r"[&'+<>\x60]", lambda x: r"\u%04X" % ord(x[0]), raw)
    raw = re.sub(r"\\u[0-9a-fA-F]{4}", lambda m: r"\u" + m[0][2:].upper(), raw)
    return digest(raw.encode())


def receipt(dt, job, capture, payload=False):
    if not SHA.fullmatch(job):
        raise ValueError("需要完整导出 Job ID")
    path = path_in(dt, "Exports", job, "manifest.json")
    m = read_json(path, 32768)
    s = m["Source"]
    if (s["CaptureSha256"] != capture or job != m["JobId"] or not SHA.fullmatch(m["Sha256"])
            or not re.fullmatch(r"event-\d+\.(png|dds)", m["FileName"]) or m["Kind"] != "texture"
            or m["FileName"].split(".")[0] != "event-" + str(s["GlobalId"]) or source_id(m) != job):
        raise ValueError(f"纹理回执与捕获或 ID 不符 {job}")
    img = path_in(dt, "Exports", job, m["FileName"])
    if img.stat().st_size != m["Bytes"]:
        raise ValueError("导出大小不符")
    if img.suffix == ".png" and not s["Format"].endswith(" · native PNG"):
        raise ValueError("不可将预览图用于数值分析")
    data = checked_file(img, 256 << 20, m["Sha256"]) if payload else None
    return m, data


def export_inventory(dt, hashes):
    items = {k: [] for k in hashes}
    warnings = []
    for file in sorted((dt / "Exports").glob("*/manifest.json")):
        try:
            p = path_in(dt, "Exports", file.parent.name, "manifest.json")
            m = read_json(p, 32768)
            s = m["Source"]
            sha = s["CaptureSha256"]
            if sha not in items or m.get("Kind") != "texture":
                continue
            if m["FileName"].endswith(".png") and not s["Format"].endswith(" · native PNG"):
                continue
            rec, _ = receipt(dt, file.parent.name, sha, payload=True)
            items[sha].append(dict(jobId=rec["JobId"], sha256=rec["Sha256"], file=str(p.parent / rec["FileName"]),
                                   bytes=rec["Bytes"], source=rec["Source"]))
        except (KeyError, TypeError, ValueError, OSError) as exc:
            warnings.append(f"{file.parent.name} · {exc}")
    return items, warnings


def source_summary(doc):
    if not doc:
        return None
    issues = doc.get("review") or []
    return dict(title=doc.get("title"), stages=len(doc.get("stages") or []),
                covered=doc.get("covered"), total=doc.get("total"),
                coverageComplete=doc.get("coverageComplete"), analysisComplete=doc.get("analysisComplete"),
                reviewCount=len(issues), blocking=sum(bool(i.get("blocking")) for i in issues))


def evidence_paths(dt, file, sha):
    return dict(published=path_in(file.parent, file.name + ".frame-flow", "current.json"),
                draft=path_in(dt, "FrameFlows", "v2", "Drafts", sha + ".json"),
                study=path_in(dt, "RenderStudies", "v1", sha, "study.json"))


def il_path(dt, sha):
    if not SHA.fullmatch(sha):
        raise ValueError("错误的 IL 指纹")
    saved = path_in(dt, "FrameFlows", "v2", "Shaders", sha + ".txt")
    extra = path_in(dt, "ResearchCache", "v1", "Shaders", sha + ".txt")
    return saved if saved.exists() or not extra.exists() else extra


def shader_claim_matches(claim, identities, source_lines):
    """Check citations against verified (GID, stage, IL hash) tuples in one capture."""
    stage, sha = claim.get("stage"), claim.get("ilSha256")
    gids, lines = claim.get("globalIds"), claim.get("lines")
    if (not isinstance(stage, str) or not stage or not isinstance(sha, str) or not SHA.fullmatch(sha)
            or not isinstance(gids, list) or not gids
            or any(type(i) is not int or (i, stage, sha) not in identities for i in gids)):
        return False
    script = source_lines.get(sha, ())
    return bool(isinstance(lines, list) and lines and all(
        type(i) is int and 1 <= i <= len(script) and script[i-1].strip() for i in lines))


@lru_cache(maxsize=512)
def read_header(file, sha, signature):
    return dxil.header(checked_file(file, 16 << 20, sha).decode("utf-8-sig"))


class Frame:
    def __init__(self, dt, path, sha, sig):
        self.dt, self.path, self.sha, self.sig = dt, path, sha, sig
        paths = evidence_paths(dt, path, sha)
        self.sources, self.warnings = {}, []
        docs = {}
        for name, f in paths.items():
            try:
                obj, h = snapshot(f)
                if name == "published":
                    obj = obj.get("latest") or {}
                if obj and obj.get("capture" if name == "study" else "hash") != sha:
                    raise ValueError("捕获哈希不匹配")
                if name == "study" and obj and obj.get("version") != 1:
                    raise ValueError("专题版本不支持")
                if obj and name != "study":
                    v = obj.get("document") or obj
                    if v.get("modification", 0) != 0 or v.get("modId") is not None:
                        raise ValueError("仅纳入原始回放")
                if h:
                    self.sources[name] = dict(path=str(f), sha256=h)
                docs[name] = obj
            except (ValueError, TypeError, OSError, AttributeError) as exc:
                self.warnings.append(f"{name} · {exc}")
                docs[name] = {}
        self.draft, self.published, self.study = docs["draft"], docs["published"], docs["study"]
        self.document = self.draft.get("document") or {}
        self.bindings = {(b["queue"], b["index"]): b.get("facts") or [] for b in self.draft.get("bindings") or []}
        self.facts = [f for rows in self.bindings.values() for f in rows]
        self.binding_sources = {k: self.sources.get("draft", {}).get("sha256") for k in self.bindings}
        self.history = self.draft.get("history") or []
        self.links = [item for s in self.published.get("stages") or [] for item in s.get("inputs") or []]
        self.events = {(f["queue"], f["index"]): f["global"] for f in self.facts}
        self.live, self.live_bindings, self.observations = {}, {}, {}
        for doc in (self.published, self.document):
            for stage in doc.get("stages") or []:
                for step in stage.get("steps") or []:
                    a = step["action"]
                    self.events.setdefault((a["queue"], a["index"]), a["globalId"])
        # Explicitly collected observations are immutable and independent of frame-flow revisions.
        knowledge = path_in(path.parents[2], "RE9Knowledge", "PIX", "Captures", sha, "live")
        for record in sorted(knowledge.glob("*.json")):
            try:
                data, hashed = snapshot(path_in(knowledge, record.name))
                only_bindings = data["schema"] == "pix-live-bindings/v1"
                if (hashed != record.stem or data["capture"] != sha or data["replayVersion"] != 0 or
                        not only_bindings and (data["schema"] != "pix-live-shader/v1" or not SHA.fullmatch(data["ilSha256"]))):
                    raise ValueError("实时证据指纹或版本不匹配")
                k = data["queue"], data["index"]
                if self.events.get(k, data["globalId"]) != data["globalId"]:
                    raise ValueError("实时证据与已保存的原生行不匹配")
                if any((b["queue"], b["index"], b["global"]) != (*k, data["globalId"]) for b in data.get("facts", [])):
                    raise ValueError("绑定不属于该实时事件")
                self.events[k] = data["globalId"]
                if not self.bindings.get(k) and data.get("facts"):
                    self.bindings[k] = data["facts"]
                    self.binding_sources[k] = record.stem
                    self.facts.extend(data["facts"])
                if only_bindings:
                    self.live_bindings[record.stem] = data
                    if data.get("eventType"):
                        self.observations[k] = dict(eventType=data["eventType"], action=data.get("action"),
                                                    bindingRecord=record.stem)
                else:
                    self.live[record.stem] = data
            except (KeyError, OSError, ValueError, TypeError) as exc:
                self.warnings.append(f"live/{record.name} · {exc}")

    def binding_brief(self, fact):
        return {**resources.brief(fact), **self.observations.get((fact["queue"], fact["index"]), {})}

    def shaders(self):
        items, seen = [], set()
        saved = [dict(queue=v["queue"], index=v["index"], stage=v["stage"], kind="IL", hash=v["ilSha256"],
                      liveRecord=sha) for sha, v in sorted(self.live.items(),
                          key=lambda x: (-len(x[1].get("constants", [])), -len(x[1].get("versions", []))))]
        for r in saved + (self.draft.get("shaderFiles") or []):
            if r["kind"] != "IL":
                continue
            identity = (r["queue"], r["index"], r["stage"], r["hash"])
            if identity in seen:
                continue
            seen.add(identity)
            try:
                sha = r["hash"]
                file = il_path(self.dt, sha)
                meta = read_header(file, sha, tuple(stamp(file)))
            except (ValueError, OSError) as exc:
                self.warnings.append(f"IL {r.get('hash')} · {exc}")
                continue
            k = r["queue"], r["index"]
            items.append(dict(capture=self.sha, queue=k[0], index=k[1], globalId=self.events.get(k),
                              source="live-record" if r.get("liveRecord") else "draft", liveRecord=r.get("liveRecord"),
                              stage=r["stage"], ilSha256=sha, **meta,
                              layoutSha256=resources.layout(self.bindings.get(k, []), r["stage"])))
        return items

    def inventory(self, textures):
        shaders = self.shaders()
        return dict(schema="pix-inventory/v1", capture=self.sha, name=self.path.name, fileStamp=self.sig,
                    sources=self.sources, published=source_summary(self.published),
                    publishedRevision=self.published.get("publishedRevision"),
                    draft=source_summary(self.document), draftRevision=self.draft.get("revision"),
                    bindings=len(self.bindings), bindingFacts=len(self.facts), histories=len(self.history), publishedLinks=len(self.links),
                    shaderCount=len(shaders), uniqueIL=len({s["ilSha256"] for s in shaders}),
                    liveRecords=sorted(self.live.keys() | self.live_bindings.keys()), shaders=shaders, textures=textures,
                    liveShaderCount=len(self.live), liveBindingCount=len(self.live_bindings),
                    nativeRows=[dict(queue=q, index=i, globalId=self.events[q, i], **info)
                                for (q, i), info in sorted(self.observations.items())],
                    topics=[x["name"] for x in self.study.get("topics") or []],
                    warnings=self.warnings)

    def address(self, gid, queue=None, index=None):
        keys = [k for k, v in self.events.items() if v == gid and
                (queue is None or (queue, index) == k)]
        if len(keys) != 1:
            raise ValueError(f"缓存中匹配 {len(keys)} 个原生行，请指定 queue、index 或使用实时 PIX 会话。")
        return keys[0]

    def shader(self, globalId, stage, queue=None, index=None):
        q, i = self.address(globalId, queue, index)
        entries = [v for v in self.shaders() if v["queue"] == q and v["index"] == i and v["stage"] == stage.upper()]
        if len(entries) != 1:
            raise ValueError("该原生行没有唯一可验证的 IL。可用 pix_find_shader_matches 查布局候选。")
        return entries[0]

    def slice(self, globalId, stage, queue=None, index=None, **args):
        item = self.shader(globalId, stage, queue, index)
        sha = item["ilSha256"]
        text = checked_file(il_path(self.dt, sha), 16 << 20, sha).decode("utf-8-sig")
        out = dxil.graph(text).trace(**args)
        selected = self.bindings.get((item["queue"], item["index"]), [])
        direct = self.live.get(item.get("liveRecord"), {})
        values = {(v["line"], v["slot"], v["space"], v["viewByteOffset"]): v for v in direct.get("constants", [])}
        for n, node in enumerate(out["items"]):
            slot = node.get("slot")
            if not slot:
                continue
            matches = [f for f in selected if resources.binding_matches(f, slot, stage, node.get("space", 0))]
            if len(matches) == 1:
                out["items"][n] = dict(node, binding=resources.brief(matches[0]))
            saved = values.get((node["line"], slot, node.get("space"), node.get("viewByteOffset")))
            if (saved and saved["scalar"] == node.get("scalar") and len(matches) == 1 and
                    str(matches[0]["resource"]) == saved["binding"]["resourceId"]):
                out["items"][n]["constant"] = saved["constant"]
        out["recordedConstants"] = len(values)
        out["constantsComplete"] = direct.get("constantsComplete", False)
        out["missingConstants"] = direct.get("missingConstants")
        out["constantReferences"] = len(dxil.graph(text).cb)
        source = dict(sha256=item["liveRecord"], type="live-record") if item.get("liveRecord") else self.sources["draft"]
        return dict(**out, event=item, cacheSource=source)

    def trace(self, **args):
        out = resources.trace(self.facts, self.history, self.links, **args)
        receipts, order = [], []
        a = out["anchor"]
        for key, v in self.live.items():
            for row in v.get("versions", []):
                if not all(row["anchor"].get(k) == a.get(k) for k in
                           ("globalId", "queue", "index", "resourceId", "slot", "nativeObject", "view", "byteRange")):
                    continue
                receipts.append(key)
                for entry in row["fenceOrderedCandidates"] if args.get("direction", "before") == row.get("direction", "before") else []:
                    if entry.get("fence"):
                        order.append(dict(queue=entry["queue"], index=entry["index"],
                                          state=entry["ordering"], proof=entry["fence"]))
        if order:
            out = resources.trace(self.facts, self.history, self.links, ordering=order, **args)
        relevant = {(row["queue"], row["index"]) for row in [out["anchor"], *out["items"],
                    out.get("nearestKnownViewCandidate"), out.get("nearestQueueCandidate")] if row}
        binding_records = [key for key, row in self.live_bindings.items() if (row["queue"], row["index"]) in relevant]
        return dict(out, capture=self.sha, sources=self.sources, liveRecords=receipts, bindingRecords=binding_records)

    def study_info(self, topic=None):
        topics = [t for t in self.study.get("topics", []) if not topic or t["name"] == topic]
        notes = []
        for note in self.study.get("aliases", {}).values():
            grade = note.get("grade") or ("legacy-manual" if note.get("verified") else "observation")
            notes.append(dict(**{k: note[k] for k in ("name", "place", "evidence", "signature", "verified",
                                                       "anchor") if k in note}, grade=grade))
        return dict(capture=self.sha, source=self.sources.get("study"), exists=bool(self.study),
                    topics=topics, channelNotes=notes, noteScope="capture",
                    caution="legacy-manual 仅表示旧的手动标注。等级由作者声明，需回查证据。")
