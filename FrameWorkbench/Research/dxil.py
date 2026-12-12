"""Bounded, static DXIL text slice. All line numbers refer to the unmodified PIX IL."""
from collections import Counter, defaultdict, deque
from functools import lru_cache
import re
import struct

from .common import compact, digest, page

VALUE = re.compile(r"%[-a-zA-Z0-9_.$]+")
ASSIGN = re.compile(r"(?:(%[-a-zA-Z0-9_.$]+)\s*=\s*)?(.+)")
CALL = re.compile(r"@dx\.op\.(\w+)(?:\.(\w+))?\((.*)\)")
LABEL = re.compile(r"(?:; <label>:|^)([-\w.]+)(?::|\s+;)")
TABLE = re.compile(r"^;.*?\s+(CB|T|U|S)(\d+)\s+(cb|t|u|s)(\d+)(?:,space(\d+))?\s+(\d+|unbounded)\s*$", re.M)
HANDLE = re.compile(r"%dx\.types\.ResBind\s+(\{[^}]+\}|zeroinitializer), i32 ([^,]+)")
CLASS = ("t", "u", "cb", "s")
SUFFIX = {"f16": 2, "i16": 2, "f32": 4, "i32": 4, "f64": 8, "i64": 8}
LOADS = {"textureLoad", "bufferLoad", "rawBufferLoad", "cbufferLoadLegacy", "cbufferLoad"}
STORES = {"textureStore", "textureStoreSample", "bufferStore", "rawBufferStore"}
INTRINSICS = {6: "abs", 7: "saturate", 21: "exp2", 23: "log2", 24: "sqrt", 25: "rsqrt",
              26: "round_ne", 27: "floor", 28: "ceil", 35: "fmax", 36: "fmin", 46: "mad"}
MAX_NODES = 180000


def header(il):
    def find(pattern):
        m = re.search(pattern, il[:65536], re.M)
        return m[1].strip() if m else None
    return compact(dict(entry=find(r"^;\s*EntryFunctionName:\s*(.+)$") or find(r"^define void @([^(]+)"),
                        embeddedShaderHash=find(r"^; shader hash:\s*([a-fA-F0-9]+)"),
                        numThreads=find(r"^;\s*NumThreads=(.+)")))


def constant(s):
    return int(s) if s and re.fullmatch(r"-?\d+", s) else None


def arguments(raw):
    return [v.strip().rsplit(" ", 1)[-1] for v in re.split(r",(?![^{}]*\})", raw)]


def channel_name(n):
    return "RGBA"[n] if 0 <= n < 4 else str(n)


def bit_literals(line):
    for token in re.findall(r"\b0x[0-9A-Fa-f]{16}\b", line):
        number = struct.unpack(">d", bytes.fromhex(token[2:]))[0]
        if abs(number) < 1e30:
            yield f"{token} ≈ {number:.9g}"


def instruction(op, result, line, raw, block, **attrs):
    return compact(dict(line=line, result=result, op=op, block=block, code=raw[:440], **attrs))


class Graph:
    def __init__(self, il):
        if len(il.encode()) > 16 << 20:
            raise ValueError("IL 超过静态分析范围 (16 MiB)")
        self.sha = digest(il.encode())
        self.header = header(il)
        self.nodes, self.parents, self.users, self.registers = {}, defaultdict(list), defaultdict(list), {}
        self.accesses, self.cb, self.unresolved = [], [], []
        self.ops = Counter()
        self.table = {(t.lower(), int(i)): (p, int(b), int(s or 0)) for t, i, p, b, s, _ in TABLE.findall(il)}
        self.outputs = {}
        self.shared = [n for n, row in enumerate(il.splitlines(), 1)
                       if "addrspace(3)" in row.partition(";")[0]]
        self.parse(il)
        if not self.nodes:
            raise ValueError("未找到 DXIL 入口函数，需使用完整 IL。")

    def parse(self, il):
        inside = outputs = False
        signature_id, saw_signature = 0, False
        block = "entry"
        for num, raw in enumerate(il.splitlines(), 1):
            raw = raw.strip()
            if not inside:
                if raw.startswith("; Output signature:") and not saw_signature:
                    outputs = saw_signature = True
                elif outputs and raw.startswith(";"):
                    fields = raw[1:].strip().split()
                    if len(fields) >= 6 and fields[1].isdigit():
                        # storeOutput uses the signature element index. SV_Depth, coverage,
                        # etc. consume IDs too, even with nonnumeric output registers.
                        if fields[0].lower() == "sv_target" and fields[3].isdigit() and fields[4].upper() == "TARGET":
                            self.outputs[signature_id] = "RTV" + fields[1]
                        signature_id += 1
                    elif signature_id or "shader hash:" in raw or "Pipeline Runtime Information" in raw:
                        outputs = False
                if raw.startswith("define ") and (not self.header.get("entry") or
                                                   "@" + self.header["entry"] + "(" in raw):
                    inside = True
                continue
            if raw == "}":
                break
            if (label := LABEL.match(raw)):
                block = label[1]
                continue
            if not raw or raw.startswith(";"):
                continue
            code = raw.split(", !")[0].partition(";")[0].strip()
            if not code:
                continue
            result, rhs = ASSIGN.fullmatch(code).groups()
            name = result or f"L{num}"
            call = CALL.search(rhs)
            op = call[1] if call else rhs.split()[0]
            parts = arguments(call[3]) if call else []
            node = instruction(op, result, num, code, block)
            self.nodes[name] = node
            if len(self.nodes) > MAX_NODES:
                raise ValueError("IL 指令过多")
            self.ops[op] += 1
            if op in ("unary", "binary", "tertiary") and parts:
                if desc := INTRINSICS.get(constant(parts[0])):
                    node["intrinsic"] = desc
            if "0x" in rhs and (numbers := list(bit_literals(rhs))):
                node["constants"] = numbers
            cleaned = re.sub(r"label %[-\w.$]+", "", rhs)
            if op == "phi":
                cleaned = re.sub(r",\s*%[-\w.$]+\s*\]", "]", cleaned)
            for val in dict.fromkeys(VALUE.findall(cleaned)):
                if not val.startswith(("%dx.", "%class.", "%struct.")):
                    self.parents[name].append(val)
                    self.users[val].append(name)
            if op.startswith("createHandle") or op == "annotateHandle":
                self.handle(name, op, parts, rhs, node)
            elif op == "extractvalue":
                self.extract(name, rhs, node)
            elif op in LOADS | STORES or op.startswith("textureGather") or (op.startswith("sample") and op not in ("sampleIndex", "samplePosition")):
                self.access(name, node, op, parts, call[2])
            elif op == "storeOutput" and len(parts) >= 5:
                sig, row, comp = map(constant, parts[1:4])
                node.update(slot=self.outputs.get(sig, "outputSig" + str(sig)), space=0, row=row,
                            channel=channel_name(comp) if comp is not None else "?", value=parts[4])
                self.accesses.append(name)

    def handle(self, name, op, parts, rhs, node):
        bind = None
        if op == "annotateHandle" and len(parts) > 1:
            bind = self.registers.get(parts[1])
        elif op == "createHandleFromHeap" and len(parts) >= 4:
            # A heap index isn't a t/u/b register. Preserve its SSA origin for a
            # backward trace, without fabricating a matching descriptor.
            bind = dict(heapIndex=parts[1], heapKind={"true": "sampler", "false": "resource"}.get(parts[2], "unknown"),
                        nonUniform=parts[3])
            self.unresolved.append(node["line"])
        elif op == "createHandleFromBinding" and (match := HANDLE.search(rhs)):
            a = [0, 0, 0, 0] if match[1] == "zeroinitializer" else list(map(int, re.findall(r"i\d+ (-?\d+)", match[1])))
            if len(a) == 4 and 0 <= a[3] < len(CLASS):
                actual = constant(match[2])
                bind = self.register(CLASS[a[3]], a[0], a[2], actual, match[2])
        elif op == "createHandle" and len(parts) >= 4 and constant(parts[1]) in range(4):
            prefix = CLASS[int(parts[1])]
            info = self.table.get((prefix, constant(parts[2])))
            if info:
                bind = self.register(*info, constant(parts[3]), parts[3])
        if bind:
            self.registers[name] = bind
            node.update(bind)
        else:
            self.unresolved.append(node["line"])

    @staticmethod
    def register(prefix, base, space, actual, expr):
        if actual is None:
            return dict(rangeBase=prefix + str(base), dynamicIndex=expr, space=space)
        return dict(slot=prefix + str(actual), space=space)

    def access(self, name, node, op, p, scalar):
        if len(p) < 2:
            return
        binding = self.registers.get(p[1])
        if not binding:
            self.unresolved.append(node["line"])
        node.update(binding or {})
        self.accesses.append(name)
        if op.startswith("cbuffer") and len(p) >= 3:
            index = constant(p[2])
            node.update(scalar=scalar, location=p[2])
            if index is not None and index >= 0:
                node["viewByteOffset"] = index * (16 if op == "cbufferLoadLegacy" else 1)
        elif op == "textureLoad" and len(p) >= 9:
            node.update(mipOrSample=p[2], coordinates=p[3:6], offsets=p[6:9])
        elif op.startswith("textureStore") and len(p) >= 10:
            node.update(coordinates=p[2:5], values=p[5:9], mask=constant(p[9]) if len(p) > 9 else None)
        elif op.startswith(("sample", "textureGather")) and len(p) >= 7:
            node.update(coordinates=p[3:7], offsets=p[7:9 if op.startswith("textureGather") else 10],
                        sampler=self.registers.get(p[2]))
            if op.startswith("textureGather") and len(p) >= 10:
                node["gatherComponent"] = p[9]
        elif op in ("bufferStore", "rawBufferStore") and len(p) >= 9:
            node.update(values=p[4:8], mask=constant(p[8]) if len(p) > 8 else None)
        else:
            self.unresolved.append(node["line"])

    def extract(self, name, rhs, node):
        if not (m := re.search(r"(%[-\w.$]+),\s*(\d+)$", rhs)):
            return
        parent, n = m[1], int(m[2])
        source = self.nodes.get(parent, {})
        if source.get("op") not in LOADS and not source.get("op", "").startswith(("sample", "textureGather")):
            return
        cb = source["op"].startswith("cbuffer")
        if source["op"].startswith("textureGather"):
            n = constant(source.get("gatherComponent"))
            if n is None:
                return
        channel = channel_name(n) if cb or n < 4 else "status"
        for key in ("slot", "space", "rangeBase", "dynamicIndex", "heapIndex", "heapKind", "nonUniform"):
            if key in source:
                node[key] = source[key]
        node.update(channel=channel, sourceLine=source["line"])
        source.setdefault("components", {}).setdefault(channel, []).append(name)
        if cb:
            width = SUFFIX.get(source["scalar"])
            node["scalar"] = source["scalar"]
            if width and "viewByteOffset" in source:
                node["viewByteOffset"] = source["viewByteOffset"] + width * n
            elif "location" in source:
                node["dynamicLocation"] = source["location"]
                node["locationUnit"] = "register16" if source["op"] == "cbufferLoadLegacy" else "byte"
            self.cb.append(name)

    def signals(self):
        ops = self.ops
        def locations(predicate):
            rows = [n["line"] for n in self.nodes.values() if predicate(n)]
            return dict(count=len(rows), firstLines=rows[:8])
        tex = [self.nodes[k] for k in self.accesses if self.nodes[k]["op"] == "textureLoad" and "coordinates" in self.nodes[k]]
        stores = [self.nodes[k] for k in self.accesses if self.nodes[k]["op"].startswith("textureStore") and "coordinates" in self.nodes[k]]
        coords = {tuple(n["coordinates"]) for n in tex + stores}
        plain = all(x in ("0", "undef") for n in tex for x in n.get("offsets", []))
        sampled = sum(self.nodes[k]["op"].startswith(("sample", "textureGather")) for k in self.accesses)
        waves = sum(n for k, n in ops.items() if k.casefold().startswith(("wave", "quad")))
        patterns = []
        def signal(name, lines, scope):
            patterns.append(dict(operation=name, lines=sorted(set(lines))[:12], scope=scope))
        by_slot = defaultdict(list)
        for n in tex:
            if n.get("slot"):
                by_slot[n["slot"], n["space"]].append(n)
        for (register, space), reads in by_slot.items():
            if len({tuple(v["coordinates"] + v["offsets"]) for v in reads}) > 1:
                signal("multi-address-read", [n["line"] for n in reads], f"{register}, space{space} · 同一视图多地址，需核对邻域及权重")
        if tex and stores and len(coords) == 1 and plain and not (sampled or self.shared or waves):
            signal("same-address-composition", [r["line"] for r in tex + stores],
                   "读取和写出地址相同，未发现邻域采样、共享内存或波操作。可复查逐像素重组")
        if self.shared and ops["barrier"]:
            signal("group-shared-synchronization", self.shared[:4] + [n["line"] for n in self.nodes.values()
                   if n["op"] == "barrier"], "存在组共享内存和同步。需核对共享地址与线程索引")
        exponentials = [n["line"] for n in self.nodes.values() if n.get("intrinsic") == "exp2"]
        if exponentials and ops["fdiv"] and ops["fmul"] and ops["fadd"] and tex:
            signal("exponential-weight-candidate", exponentials,
                   "含指数、乘加及除法，需沿数据流核对带权累加、除数和旁路分支")
        for op, label in (("dot3", "方向点积或长度计算，尚不能确定光照模型"),
                          ("textureGather", "聚合采样返回值是同一分量的多个纹素")):
            hits = [n["line"] for n in self.nodes.values() if n["op"].startswith(op)]
            if hits:
                signal(op, hits, label)
        field_lines = [n["line"] for k, n in self.nodes.items() if n["op"] in ("lshr", "ashr", "shl", "and", "or", "xor")
                       and any(self.nodes.get(d, {}).get("op") in ("fptoui", "bitcast", "lshr", "ashr", "shl", "and", "or", "xor")
                               for d in self.parents[k])]
        if field_lines:
            signal("packed-field-candidate", field_lines, "位移或掩码相邻。先排除坐标运算与循环条件")
        return dict(textureLoads=len(tex), textureStores=len(stores), sampledOrGathered=sampled,
                    patterns=patterns,
                    textureAddressExpressions=len(coords), literalSameLoadStoreAddress=bool(
                        tex and stores and len(coords) == 1 and plain),
                    groupShared=dict(count=len(self.shared), firstLines=self.shared[:8]),
                    waveOrQuad=waves, barriers=ops["barrier"], phi=ops["phi"], heapHandles=ops["createHandleFromHeap"],
                    branches=ops["br"], masks=locations(lambda n: n["op"] in ("and", "or", "xor", "shl", "lshr", "ashr")),
                    dotProducts=locations(lambda n: n["op"].startswith("dot")),
                    inverseLength=locations(lambda n: n.get("intrinsic") == "rsqrt"),
                    unresolvedHandles=dict(count=len(set(self.unresolved)), firstLines=sorted(set(self.unresolved))[:12]),
                    interpretation="统计单一入口的静态指令。地址为 SSA 字面比较，未展开动态循环、跨线程地址、控制依赖或执行次数。")

    def trace(self, slot=None, channel=None, value=None, direction="auto", depth=8, offset=0, count=24,
              space=0, byteOffset=None, section="slice"):
        focus = slot.casefold() if slot else None
        matches, starts, partial = [], [], {}
        channel = channel.upper().translate(str.maketrans("XYZW", "RGBA")) if channel else None
        for key in self.accesses:
            n = self.nodes[key]
            if focus and (n.get("slot", "").casefold() != focus or space != n.get("space")):
                continue
            if n["op"] == "storeOutput" and channel and n["channel"] != channel:
                continue
            if "values" in n and channel:
                i = "RGBA".index(channel)
                if i >= len(n["values"]) or n.get("mask") is not None and not (n["mask"] & (1 << i)):
                    continue
                partial[key] = [n["values"][i]]
            components = [k for c, keys in n.get("components", {}).items() if not channel or channel == c
                          for k in keys if byteOffset is None or self.nodes[k].get("viewByteOffset") == byteOffset]
            if n["op"] not in STORES | {"storeOutput"} and (channel or byteOffset is not None):
                if not components:
                    continue
                starts.extend(components)
            else:
                starts.append(key)
            matches.append(key)
        if value:
            if value not in self.nodes:
                raise ValueError("SSA 值或指令行不存在")
            starts = [value]
        direct = direction
        writes = [k for k in starts if self.nodes[k]["op"] in STORES | {"storeOutput"}]
        if direct == "auto":
            direct = "backward" if value or writes else "forward"
        if slot and not value and section == "slice" and writes and len(writes) < len(starts):
            # Mixed read/write UAV. Backward traces begin at stores, forward at loads.
            stores = set(writes)
            starts = writes if direct == "backward" else [k for k in starts if k not in stores]
            matches = [k for k in matches if (self.nodes[k]["op"] in STORES | {"storeOutput"}) == (direct == "backward")]
        if section == "accesses" or (not slot and not value and section == "slice"):
            section, rows = "accesses", [self.nodes[key] for key in matches]
        elif section == "constants":
            rows = [self.nodes[key] for key in self.cb if
                    (not focus or (self.nodes[key].get("slot") == focus and self.nodes[key].get("space") == space))
                    and (not channel or self.nodes[key].get("channel") == channel)
                    and (byteOffset is None or self.nodes[key].get("viewByteOffset") == byteOffset)]
        else:
            seen, rows = set(), []
            pending = deque((key, 0) for key in starts)
            while pending:
                key, d = pending.popleft()
                if key in seen or key not in self.nodes:
                    continue
                seen.add(key)
                node = self.nodes[key]
                rows.append(dict(node, distance=d))
                if d == depth:
                    continue
                ns = partial.get(key, self.parents[key]) if direct == "backward" else self.users[key]
                pending.extend((n, d + 1) for n in ns if n not in seen)
        return dict(ilSha256=self.sha, **self.header, section=section, signals=self.signals(),
                    seedCount=len(starts), direction=direct, depth=depth, accessCount=len(matches),
                    matchingAccesses=[self.nodes[k] for k in matches[:4]] if slot and section == "slice" else [],
                    evidence="static-IL" if rows else "no-static-match",
                    caution="常量偏移相对绑定视图。cbuffer 的 RGBA 等价于 xyzw。纹理取值只证明源码路径，实际像素与分支需独立核实。",
                    **page(rows, offset, count))


@lru_cache(maxsize=3)
def graph(il):
    return Graph(il)
