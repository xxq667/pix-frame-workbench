"""Queue-local candidate versions. Never invent a pixel history or order queues by GID."""
from collections import defaultdict
import re

from .common import canonical, compact, digest, page


def slot_key(slot):
    value = re.sub(r"\s+", "", slot.casefold().split("·")[0])
    return re.sub(r"^(vs|cs|ps|ds|hs|ms|as|gs)(?=[tusb]\d)", "", value).replace(
        "cbv", "cb").removesuffix(",space0")


def binding_matches(fact, slot, stage=None, space=0):
    binding = fact["binding"]
    pos = binding.get("position") or {}
    if stage and pos.get("stage") and not pos["stage"].endswith("_" + stage.upper()) and not pos["stage"].endswith("_OM"):
        return False
    if pos.get("space", 0) != space:
        return False
    if slot.casefold() == binding["slot"].casefold():
        return True
    return slot.casefold() == slot_key(binding["slot"]).split(",space")[0]


def layout(facts, stage=None):
    # Draft observations omit samplers. Keep them in raw facts, but only compare
    # resource slots common to draft and live observations in this coarse hash.
    shape = []
    for f in facts:
        b = f["binding"]
        p = b.get("position") or {}
        if p.get("binding") in ("PIX_BINDING_STATIC_SAMPLER", "PIX_BINDING_SAMPLER"):
            continue
        if stage and p.get("stage") and p["stage"].split("_")[-1] not in (stage, "OM"):
            continue
        shape.append((b.get("kind"), b.get("role"), slot_key(b["slot"]), b.get("format"),
                      p.get("space"), (b.get("view") or {}).get("samples")))
    return digest(canonical(sorted(shape, key=str))) if shape else None


def identity(fact):
    return fact["queue"], fact["index"], str(fact["resource"]), fact["binding"]["slot"]


def same_storage(a, b):
    obj = a.get("nativeObject")
    if obj and b.get("nativeObject"):
        return obj == b["nativeObject"]
    return str(a["resource"]) == str(b["resource"])


def overlap(a, b):
    left, right = a["binding"], b["binding"]
    if left["kind"] != right["kind"]:
        return "unknown"
    if left["kind"] == "Texture":
        u, v, dims = left.get("view"), right.get("view"), [("mip", "mips"), ("slice", "slices")]
        if u and v and u.get("samples") != v.get("samples"):
            return "unknown"
    else:
        u, v, dims = left.get("bytes"), right.get("bytes"), [("offset", "length")]
    if not u or not v:
        return "unknown"
    for field, count in dims:
        if any(not isinstance(x.get(field), int) or (x.get(count) or 0) < 1 for x in (u, v)):
            return "unknown"
        if max(u[field], v[field]) >= min(u[field] + u[count], v[field] + v[count]):
            return "disjoint"
    return "same" if u == v else "partial"


def brief(fact):
    b = fact["binding"]
    return compact(dict(globalId=fact.get("global"), queue=fact["queue"], index=fact["index"],
                        resourceId=str(fact["resource"]), nativeObject=fact.get("nativeObject"),
                        slot=b["slot"], format=b.get("format"), role=b.get("role"),
                        view=b.get("view"), byteRange=b.get("bytes")))


def trace(facts, histories, links, *, globalId, slot, stage=None, queue=None, index=None,
          space=0, resourceId=None, direction="before", offset=0, count=16, ordering=None, mip=None, slice=None):
    anchors = [f for f in facts if f["global"] == globalId and (queue is None or f["queue"] == queue)
               and (index is None or f["index"] == index) and (resourceId is None or str(f["resource"]) == resourceId)
               and binding_matches(f, slot, stage, space)]
    if len(anchors) != 1:
        raise ValueError(f"绑定匹配数 {len(anchors)}，请核对 GID、原生行、阶段、space 与完整槽位。")
    anchor = anchors[0]
    focus = anchor
    if mip is not None or slice is not None:
        b = anchor["binding"]
        if b["kind"] != "Texture" or not b.get("view"):
            raise ValueError("子资源筛选需要已知的纹理视图")
        view = dict(b["view"])
        for field, length, value in (("mip", "mips", mip), ("slice", "slices", slice)):
            if value is None:
                continue
            if field not in view or not view[field] <= value < view[field] + view.get(length, 0):
                raise ValueError("目标 Mip 或切片超出原始绑定范围")
            view[field], view[length] = value, 1
        focus = dict(anchor, binding=dict(b, view=view))
    related = [f for f in facts if same_storage(f, anchor)]
    ids = {str(f["resource"]) for f in related}
    by_row = defaultdict(list)
    for fact in related:
        by_row[fact["queue"], fact["index"]].append(fact)
    recorded = {str(h["resource"]): h.get("events") or [] for h in histories if str(h["resource"]) in ids}
    events = {}
    for rows in recorded.values():
        for row in rows:
            events[row["queue"], row["index"], slot_key(row["slot"]), row["kind"]] = row
    present = {key[:3] for key in events}
    for f in related:
        key = (f["queue"], f["index"], slot_key(f["binding"]["slot"]))
        if key in present:
            continue
        kind = 0 if f["binding"]["role"] == "Input" else 1
        if key[2].startswith("u"):
            kind = 2
        events[key + (kind,)] = dict(queue=f["queue"], index=f["index"], globalId=f["global"],
                                     kind=kind, slot=f["binding"]["slot"], name="binding-only")
    upstream = direction == "before"
    sync = {(s["queue"], s["index"]): s for s in (ordering or [])}
    link_facts = [e["producer" if upstream else "consumer"] for e in links
                  if identity(e["consumer" if upstream else "producer"]) == identity(anchor)]
    link_facts = [v for v in link_facts if overlap(focus, v) != "disjoint"]
    in_flow = set(map(identity, link_facts))
    local, other, disjoint, barriers = [], [], 0, 0
    for (q, idx, key, kind), row in events.items():
        foreign = q != anchor["queue"]
        if not foreign and ((idx >= anchor["index"]) if upstream else (idx <= anchor["index"])):
            continue
        if kind == 3:
            barriers += 1
            continue
        if upstream and kind == 0:
            continue
        candidates = [f for f in by_row[q, idx] if slot_key(f["binding"]["slot"]) == key]
        binding = candidates[0] if len(candidates) == 1 else None
        relation = overlap(focus, binding) if binding else "unknown"
        if relation == "disjoint":
            disjoint += 1
            continue
        invalidated = "discard" in row.get("name", "").lower()
        item = dict(queue=q, index=idx, globalId=row.get("globalId"), slot=row["slot"],
                    access={0: "read", 1: "write", 2: "read-write", 4: "clear"}.get(kind, "unknown"),
                    name=row.get("name"), viewOverlap=relation, invalidates=invalidated,
                    recordedLink=bool(binding and identity(binding) in in_flow),
                    coverage="unknown" if kind != 0 else None,
                    evidence="binding" if row.get("name") == "binding-only" else "history")
        if binding:
            item.update(brief(binding))
            if binding.get("bindingSource"):
                item["bindingSource"] = binding["bindingSource"]
        if kind != 0 and not invalidated:
            item["coverage"] = ("subresource-overlap" if relation == "partial" else
                                "potentially-partial" if str(item["name"]).startswith(("Draw", "Dispatch", "CopyTextureRegion"))
                                else "unknown")
        if foreign:
            record = sync.get((q, idx), {})
            item["ordering"] = record.get("state", "recorded-flow-edge" if item["recordedLink"] else "sync-required")
            if record.get("proof"):
                item["fence"] = record["proof"]
            other.append(item)
        else:
            local.append(item)
    local.sort(key=lambda x: x["index"], reverse=upstream)
    other.sort(key=lambda x: (x["queue"], x["index"]))
    boundary = next((r["index"] for r in local if r["invalidates"]), None)
    if boundary is not None:
        for r in local:
            if (r["index"] < boundary if upstream else r["index"] > boundary):
                r["pastDiscard"] = True
    first = local[0] if local else None
    if first and (first["invalidates"] or any(x["index"] == first["index"] for x in local[1:])):
        first = None
    known = next((v for v in local if v["viewOverlap"] != "unknown" and not v.get("pastDiscard")), None)
    if known and (known["invalidates"] or sum(v["index"] == known["index"] for v in local) != 1):
        known = None
    intervening = sum(v["viewOverlap"] == "unknown" for v in local[:local.index(known)]) if known else None
    ordered = [v for v in other if v["ordering"] == ("before" if upstream else "after") and v.get("fence")]
    unordered = sum(v["ordering"] not in ("before", "after") or not v.get("fence") for v in other)
    return dict(anchor=brief(anchor), direction=direction, aliases=sorted(ids),
                focusedView=focus["binding"].get("view"), unknownViewCount=sum(
                    v["viewOverlap"] == "unknown" for v in local + other),
                fenceOrderedCandidates=ordered[:8], unconfirmedCrossQueueCount=unordered, otherQueuePreview=other[:8],
                otherQueueMayIntervene=bool(ordered or unordered),
                historyResourceIds=sorted(recorded), nearestQueueCandidate=first,
                nearestKnownViewCandidate=known, unknownBeforeKnownView=intervening,
                recordedLinks=[brief(f) for f in link_facts], otherQueueCount=len(other),
                sameQueueCount=len(local), skipDisjoint=disjoint, barriersSeen=barriers,
                discardBoundary=boundary, pixelContribution="unknown",
                caveats=["最近候选按单队列原生行排列。不同视图或未知写覆盖需核对像素历史、写掩码与实际执行。",
                         "切片筛选只排除已知不重叠的视图。若还有未知视图，不可把最近已知视图认定为最终写入。",
                         "before/after 只表示已核对的队列同步顺序，不能单独证明区间内不存在覆盖写。",
                         "跨队列行单独列在末尾。没有同步证据不可按 GID 排序。仅绑定行不能证明读取或写入。",
                         "同对象的不同资源号为视图关联。不同原生对象即使复用堆内存也不能自动合并。"],
                **page(local + other, offset, count))
