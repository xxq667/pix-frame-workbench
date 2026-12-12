"""A reviewable local hand-off. Never copies images, bytecode, IL or the wpix."""
import json
from .common import atomic, canonical, digest, path_in, stamp, checked_file, SHA
from .evidence import il_path, receipt, shader_claim_matches
from .dxil import graph
from .resources import brief
from .library import CATEGORIES


def bundle(library, capture, category, title, events, jobIds=None, hypothesis=None, experiment=None, questions=None,
           measurements=None, relatedCategories=None):
    frame, inv = library.frame(capture)
    if category not in CATEGORIES or category in ("Experiments", "Captures"):
        raise ValueError("请选择一个渲染专题")
    selected = []
    il = frame.shaders()
    measurements = measurements or []
    jobIds = list(jobIds or [])
    for request in measurements:
        jobIds.append(request["jobId"])
        if request.get("repeatJobId"):
            jobIds.append(request["repeatJobId"])
    for event in events:
        gid = event["globalId"]
        q, i = frame.address(gid, event.get("queue"), event.get("index"))
        selected.append(dict(globalId=gid, queue=q, index=i))
    rows = {(a["queue"], a["index"]) for a in selected}
    if len(rows) != len(selected):
        raise ValueError("研究包的事件列表包含重复的原生行")
    categories = list(dict.fromkeys([category, *(relatedCategories or [])]))
    if any(k not in CATEGORIES or k in ("Experiments", "Captures") for k in categories):
        raise ValueError("无效的关联专题")
    sequence = []
    for stage in frame.published.get("stages", []):
        steps = [v for v in stage.get("steps") or []
                 if (v["action"]["queue"], v["action"]["index"]) in rows]
        if not steps:
            continue
        sequence.append(dict(stage=stage["title"], queue=stage["queue"], first=stage["first"], last=stage["last"],
                             events=[v["action"]["globalId"] for v in steps], source="published-labels"))
    links = [dict(producer=brief(e["producer"]), consumer=brief(e["consumer"])) for e in frame.links
             if all((e[k]["queue"], e[k]["index"]) in rows for k in ("producer", "consumer"))]
    shaders, source_lines = [], {}
    for item in il:
        if (item["queue"], item["index"]) not in rows:
            continue
        sha = item["ilSha256"]
        file = il_path(library.dt, sha)
        raw = checked_file(file, 16 << 20, sha)
        if sha not in source_lines:
            source_lines[sha] = raw.splitlines()
        record = frame.live.get(item.get("liveRecord"), {})
        signals = graph(raw.decode("utf-8-sig")).signals()
        shaders.append(dict(**item, path=str(file), signals=signals, constants=record.get("constants", []),
                            constantReferences=len(graph(raw.decode("utf-8-sig")).cb),
                            missingConstants=record.get("missingConstants"),
                            constantsComplete=record.get("constantsComplete", False),
                            versions=record.get("versions", [])))
    textures = []
    for job in dict.fromkeys(k.upper() for k in jobIds):
        m, _ = receipt(library.dt, job.upper(), frame.sha, payload=True)
        s = m["Source"]
        if s["ReplayVersion"] or not any(a["globalId"] == s["GlobalId"] and a["queue"] == s["Queue"]
                                         and (s.get("Index") is None or a["index"] == s["Index"]) for a in selected):
            raise ValueError("只可纳入本次选择的原始回放事件纹理")
        textures.append(dict(jobId=m["JobId"], sha256=m["Sha256"], source=s,
                             path=str(library.dt / "Exports" / m["JobId"] / m["FileName"])))
    refs, measured, claims, skipped = [], [], [], []
    seen = {}
    events_by_row = {(r["queue"], r["index"]): r["globalId"] for r in selected}
    selected_ids = set(events_by_row.values())
    il_identity = {(s["globalId"], s["stage"], s["ilSha256"]) for s in shaders}
    for request in measurements:
        measured.append(library.measure(frame.sha, **request))
    for row in sorted(library.notes(), key=lambda v: v["category"] != category):
        if row["category"] in categories and row.get("capture") == frame.sha and row["file"].endswith(".json"):
            note = json.loads(row["text"])
            if note.get("schema") not in ("pix-measurements/v1", "pix-analysis/v1"):
                continue
            refs.append({k: row[k] for k in ("title", "category", "grade", "sha256", "file")})
            if note.get("schema") == "pix-measurements/v1":
                for observation in note.get("measurements", []):
                    s = observation["source"]
                    pos = (s["queue"], s["index"])
                    if pos not in rows:
                        continue
                    bindings = [b for b in frame.bindings.get(pos, [])
                                if str(b["resource"]) == s.get("resourceId") and b["binding"]["slot"] == s.get("slot")
                                and b["binding"]["format"] == s.get("format") and b.get("nativeObject") == s.get("nativeObject")
                                and b["binding"].get("view") == s.get("view")]
                    if (s.get("globalId") != events_by_row[pos] or len(bindings) != 1 or observation.get("replayVersion") != 0 or
                            not SHA.fullmatch(observation.get("sha256", ""))):
                        skipped.append(dict(reference=row["sha256"], reason="原生纹理绑定无法唯一核对", index=pos[1]))
                        continue
                    # JSON producers can serialize the same measurement as 1 or 1.0.
                    # A full observation comparison still distinguishes different ROIs and views.
                    value = {k: v for k, v in observation.items() if k != "replayModId"}
                    bucket = seen.setdefault(observation["sha256"], [])
                    if value not in bucket:
                        bucket.append(value)
                        measured.append(dict(observation, measurementRecord=row["sha256"]))
            if note.get("schema") == "pix-analysis/v1":
                for c in note.get("claims", []):
                    if (not isinstance(c, dict) or not isinstance(c.get("globalIds"), list) or not c["globalIds"]
                            or any(type(g) is not int for g in c["globalIds"])):
                        skipped.append(dict(reference=row["sha256"], reason="缺少有效事件号"))
                        continue
                    if not set(c["globalIds"]) <= selected_ids:
                        continue
                    if (c.get("grade") not in ("observation", "inference", "shader", "experiment")
                            or not isinstance(c.get("text"), str) or not c["text"].strip()):
                        skipped.append(dict(reference=row["sha256"], reason="缺少证据级别或说明"))
                        continue
                    if c["grade"] == "shader" and not shader_claim_matches(c, il_identity, source_lines):
                        skipped.append(dict(reference=row["sha256"], reason="无法核对 Shader 阶段、指纹或行号"))
                        continue
                    claims.append(dict(c, reference=row["sha256"]))
    if stamp(frame.path) != frame.sig or "capture" in library.status(inv):
        raise ValueError("整理研究包时捕获发生变化")
    data = dict(schema="pix-research-bundle/v1", title=title, category=category, grade="research-draft",
                capture=frame.sha, name=frame.path.name, fileStamp=frame.sig, events=selected,
                sources=frame.sources, draftRevision=frame.draft.get("revision"),
                publishedRevision=frame.published.get("publishedRevision"), shaders=shaders,
                textures=textures, relatedRecords=refs, hypothesis=hypothesis, sequence=sequence, links=links,
                measurements=measured, claims=claims, includedTopics=categories, skipped=skipped,
                missingShaderEvents=[a["globalId"] for a in selected if not any(
                    (s["queue"], s["index"]) == (a["queue"], a["index"]) for s in shaders)],
                openQuestions=questions or [], targetEngine="UE 5.8.4",
                proposedExperiment=experiment,
                controls=["对齐视角、分辨率、曝光、几何、灯光、色域、时间采样和 Pass 阶段。",
                          "保留基线和恢复步骤，单次只改一个变量。复拍记录噪声范围、ROI 和失效条件。",
                          "另选一帧或视角复核，记录支持与反例。"],
                status="待审核。没有执行 UE 操作。")
    package = digest(canonical(data))
    base = path_in(library.root, "Experiments", category, package)
    lines = ["# " + title, "", data["status"], "", "捕获为 " + frame.path.name + "，SHA-256 为 " + frame.sha + "。",
             "", "## 原生事件", ""] + [f"- Q{a['queue']} 行 {a['index']} · GID {a['globalId']}" for a in selected]
    if sequence:
        lines += ["", "## 已发布流程中的位置", ""] + [
            "- " + s["stage"] + " · " + "、".join(map(str, s["events"])) for s in sequence]
    if claims:
        labels = dict(observation="观测", inference="推断", shader="Shader", experiment="对照实验")
        lines += ["", "## 按证据等级整理的发现", ""]
        for c in sorted(claims, key=lambda v: min(v["globalIds"])):
            place = "、".join(map(str, c["globalIds"]))
            anchor = " · L" + "、".join(map(str, c["lines"])) if c.get("lines") else ""
            lines.append(f"- {labels[c['grade']]} · GID {place}{anchor} · {c['text']}")
    lines += ["", "## 证据", "", f"已核对 {len(shaders)} 条 IL 引用和 {len(textures)} 个原生纹理回执。"
              "各级别的适用范围、来源、实测常量和缺项见同目录 manifest.json。", ""]
    for s in sorted(shaders, key=lambda v: v["globalId"]):
        detail = f"{len(s['constants'])}/{s['constantReferences']}" if s['constantReferences'] else "无引用"
        lines.append(f"- GID {s['globalId']} · {s['stage']} · {s.get('entry', '未知入口')} · 常量已读取 {detail} · {s['ilSha256']}")
    lines += [f"- GID {s['source']['GlobalId']} · {s['source']['Slot']} · {s['source']['Format']} · {s['jobId']}" for s in textures]
    if measured:
        lines += ["", "## 区域测量", "", "Y 按 0.2126 R + 0.7152 G + 0.0722 B 计算。已存测量来自原生读回，保留哈希与数值。"
                  "不同处理阶段需单独解释。", "", "| GID | 槽位 | 区域与坐标 | 数值域 | 分量 | 中位数 | 有效像素 |",
                  "|---|---|---|---|---|---:|---:|"]
        for one in sorted(measured, key=lambda v: v["source"].get("globalId", v["source"].get("GlobalId"))):
            s = one["source"]
            for r in one["regions"]:
                area = r["region"]
                label = f"{area.get('label','')} ({area['x']},{area['y']}) · {area['width']}×{area['height']}"
                for component, stats in r["channels"].items():
                    mid = f"{stats['median']:.6g}" if stats.get("valid") else "无"
                    lines.append(f"| {s.get('globalId', s.get('GlobalId'))} | {s.get('slot', s.get('Slot'))} | "
                                 f"{label} | {one['domain']} | {component} | {mid} | {stats['valid']} |")
    lines += ["", "## 待检验的解释", "", hypothesis or "尚未提出。", "", "## UE 5.8.4 实验建议", "",
              experiment or "需先明确假设及判据。", ""] + ["- " + s for s in data["controls"]]
    if questions:
        lines += ["", "## 待核实", ""] + ["- " + q for q in questions]
    if skipped or data["missingShaderEvents"]:
        lines += ["", "## 未纳入的证据", "", f"跳过 {len(skipped)} 项，详情见 manifest.json。"
                  "缺少已核对 IL 的 GID 为 " + ("、".join(map(str, data["missingShaderEvents"])) or "无") + "。"]
    md = ("\n".join(lines) + "\n").encode()
    raw = (json.dumps(data, ensure_ascii=False, indent=2) + "\n").encode()
    atomic(path_in(base, "manifest.json"), raw)
    atomic(path_in(base, "review.md"), md)
    atomic(path_in(base, "SHA256SUMS"), digest(raw) + "  manifest.json\n" + digest(md) + "  review.md\n")
    return dict(bundleId=package, directory=str(base), capture=frame.sha, manifestSha256=digest(raw),
                events=len(selected), shaders=len(shaders), textures=len(textures), measurements=len(measured),
                claims=len(claims), skipped=skipped, status=data["status"])
