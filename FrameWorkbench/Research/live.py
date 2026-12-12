"""Local, current-user named pipes. Session descriptors never supply a command or pipe path."""
import ctypes
import json
import os
import re
import time

from .common import canonical, path_in

PREFIX = "PixFrameWorkbench.Research."


def _read_descriptor(path):
    # Normal Python open() omits FILE_SHARE_DELETE, which prevents reading a
    # delete-on-close session lease held by PIX.
    from ctypes import wintypes
    import msvcrt
    k = ctypes.WinDLL("kernel32", use_last_error=True)
    k.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p,
                              wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
    k.CreateFileW.restype = wintypes.HANDLE
    k.CloseHandle.argtypes = [wintypes.HANDLE]
    handle = k.CreateFileW(str(path), 0x80000000, 7, None, 3, 0, None)
    if handle == wintypes.HANDLE(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        fd = msvcrt.open_osfhandle(handle, os.O_RDONLY | os.O_BINARY)
    except Exception:
        k.CloseHandle(handle)
        raise
    with os.fdopen(fd, "rb") as f:
        raw = f.read(8193)
    if len(raw) > 8192:
        raise ValueError("会话信息过大")
    return json.loads(raw.decode("utf-8-sig"))


def descriptor(library, key):
    if not re.fullmatch("[a-f0-9]{32}", key) or os.name != "nt":
        raise ValueError("无效的 PIX 研究会话")
    path = path_in(library.dt, "ResearchSessions", key + ".json")
    info = _read_descriptor(path)
    if (info["sessionId"] != key or info.get("version") != 1 or
            os.path.normcase(info["workspace"]) != os.path.normcase(str(library.workspace)) or
            not re.fullmatch("[A-F0-9]{64}", info["capture"]) or
            type(info["pid"]) is not int or not 0 < info["pid"] <= 4294967295):
        raise ValueError("会话、捕获或工作区不匹配")
    return info


def exchange(library, session_id, request, timeout):
    import msvcrt
    from ctypes import wintypes
    info = descriptor(library, session_id)
    name = "\\\\.\\pipe\\" + PREFIX + session_id
    deadline = time.monotonic() + timeout
    k = ctypes.WinDLL("kernel32", use_last_error=True)
    k.WaitNamedPipeW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD]
    k.GetNamedPipeServerProcessId.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.ULONG)]
    k.PeekNamedPipe.argtypes = [wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD, ctypes.c_void_p,
                                 ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
    wire = canonical(dict(sessionId=session_id, capture=info["capture"], **request)) + b"\n"
    if len(wire) > 65536:
        raise ValueError("实时查询过大")
    if not k.WaitNamedPipeW(name, int(min(3, timeout) * 1000)):
        raise OSError("PIX 会话忙或已关闭")
    with open(name, "r+b", buffering=0) as pipe:
        handle = msvcrt.get_osfhandle(pipe.fileno())
        pid = wintypes.ULONG()
        if not k.GetNamedPipeServerProcessId(handle, ctypes.byref(pid)) or pid.value != info["pid"]:
            raise ValueError("PIX 服务进程不匹配")
        if pipe.write(wire) != len(wire):
            raise OSError("发送查询失败")
        data = bytearray()
        while not data.endswith(b"\n"):
            available = wintypes.DWORD()
            if not k.PeekNamedPipe(handle, None, 0, None, ctypes.byref(available), None):
                raise OSError("PIX 会话断开")
            if time.monotonic() > deadline:
                raise TimeoutError("实时读取超时，已丢弃连接")
            if not available.value:
                time.sleep(.02)
                continue
            block = pipe.read(min(available.value, 65536))
            if not block or len(data) + len(block) > 4 << 20:
                raise ValueError("实时结果为空或超过上限")
            data.extend(block)
    reply = json.loads(data.decode("utf-8-sig"))
    if reply.get("sessionId") != session_id or reply.get("capture") != info["capture"]:
        raise ValueError("PIX 返回的会话或捕获不匹配")
    if reply.get("error"):
        raise ValueError(reply["error"])
    return reply


def sessions(library):
    items, skipped = [], 0
    for f in sorted((library.dt / "ResearchSessions").glob("*.json"))[:32]:
        try:
            desc = descriptor(library, f.stem)
            exchange(library, f.stem, {"tool": "ping"}, .4)
            items.append({key: desc.get(key) for key in ("sessionId", "capture", "name", "pid", "softwareUi")})
        except (ValueError, KeyError, OSError, TypeError):
            skipped += 1
    return dict(sessions=items, busyOrUnavailable=skipped,
                hint="仅列出已打开工作台、启用研究模式且响应的本地会话。未连接时可继续离线取证。")


def query(library, sessionId, tool, arguments=None):
    return exchange(library, sessionId, dict(tool=tool, arguments=arguments or {}), 145)


class ReplayChanged(RuntimeError):
    """Invalidate the whole collection, including rows from earlier pages."""


def _collector(library, session_id):
    info = descriptor(library, session_id)
    cap = info["capture"]
    try:
        original, _ = library.frame(cap)
    except ValueError:
        # A newly opened capture may have arrived since the last inventory.
        library.refresh()
        original, _ = library.frame(cap)

    identities = set()
    def read(tool, **args):
        reply = query(library, session_id, tool, args)
        current = reply["result"]["captureContext"]
        identities.add((current.get("replayModId"), current.get("captureId")))
        if (reply["capture"] != cap or current["replayVersion"] != 0 or len(identities) != 1):
            raise ReplayChanged("取证期间捕获或回放已变化，本次没有保存")
        return reply["result"]

    def check():
        final = read("pix_get_context")
        if (not final.get("replayReady") or descriptor(library, session_id) != info or
                library.frame(cap)[0].sig != original.sig):
            raise ReplayChanged("取证期间会话已变化或回放已停止，本次没有保存")

    return info, read, check


def _bindings(read, request, metadata=None):
    addr = dict(request)
    globalId = addr["globalId"]
    event = read("pix_get_event", **addr)
    if (event.get("replayGlobalId") != globalId or
            any(k in addr and event.get(k) != addr[k] for k in ("queue", "index"))):
        raise ValueError("事件缺少唯一、可回放的原生行")
    addr.update(queue=event["queue"], index=event["index"])
    if metadata is not None:
        metadata.update(eventType=str(event.get("eventType") or "")[:64], action=str(event.get("action") or "")[:160])

    def camel(o):
        if isinstance(o, dict):
            return {k[0].lower() + k[1:]: camel(v) for k, v in o.items()}
        return o

    facts, seen_offsets = [], set()
    while True:
        if (event["queue"], event["index"], event["replayGlobalId"]) != (addr["queue"], addr["index"], globalId):
            raise ValueError("绑定分页与事件位置不符")
        for row in event.get("bindings") or []:
            b = camel(row["binding"])
            if b.get("slot") == "Shader" or (b.get("position") or {}).get("binding") == "PIX_BINDING_SHADER":
                continue
            facts.append(dict(queue=addr["queue"], index=addr["index"], resource=int(row["resourceId"]),
                              resourceName=row["name"], binding=b, nativeObject=int(row.get("nativeObject") or 0),
                              **{"global": globalId}))
        if event.get("nextOffset") is None:
            break
        if len(facts) > 4096 or not 0 < event["nextOffset"] <= 4096 or event["nextOffset"] in seen_offsets:
            raise ValueError("绑定过多")
        seen_offsets.add(event["nextOffset"])
        event = read("pix_get_event", **addr, offset=event["nextOffset"])
    return addr, facts


def record_bindings(library, sessionId, events):
    """Fill missing binding rows only. Never infer a replay ID from a nearby row."""
    from .common import atomic, digest
    info, read, check = _collector(library, sessionId)
    started = time.monotonic()
    cap = info["capture"]
    items, skipped = {}, []
    for event in events:
        try:
            if time.monotonic() - started >= 135:
                raise ValueError("超出批次时间，请减少事件后继续")
            native = {}
            addr, facts = _bindings(read, event, native)
            if not facts:
                raise ValueError("未返回可保存的资源绑定")
            items[addr["queue"], addr["index"]] = dict(**addr, **native, facts=facts)
        except (ValueError, KeyError, TypeError) as exc:
            skipped.append(dict(**event, reason=str(exc)[:240]))
    if not items:
        return dict(capture=cap, saved=0, skipped=skipped)
    check()
    records = []
    for addr in sorted(items):
        row = dict(schema="pix-live-bindings/v1", capture=cap, replayVersion=0, **items[addr])
        raw = (json.dumps(row, indent=2, ensure_ascii=False) + "\n").encode()
        key = digest(raw)
        atomic(path_in(library.root, "Captures", cap, "live", key + ".json"), raw)
        records.append(dict(queue=addr[0], index=addr[1], globalId=row["globalId"], record=key, count=len(row["facts"])))
    summary = library.refresh()
    return dict(capture=cap, saved=len(records), records=records, skipped=skipped, warnings=summary["warnings"])


def record_shader(library, sessionId, globalId, stage, queue=None, index=None, traceSlots=None):
    """Collect a compact, reproducible live receipt without editing a frame-flow draft."""
    from .common import atomic, digest, checked_file, path_in, compact
    from .evidence import il_path
    from .dxil import graph, header
    started = time.monotonic()
    info, read, check = _collector(library, sessionId)
    cap = info["capture"]
    addr, facts = _bindings(read, compact(dict(globalId=globalId, queue=queue, index=index)))
    evidence = read("pix_trace_shader_value", **addr, stage=stage, section="accesses", count=1)
    if (evidence["queue"], evidence["index"]) != (addr["queue"], addr["index"]):
        raise ValueError("IL 和事件位置不匹配")
    sha = evidence["ilSha256"]
    file = il_path(library.dt, sha)
    new_il = None
    if file.is_file():
        raw = checked_file(file, 16 << 20, sha)
    else:
        parts, start = [], 0
        while True:
            code = read("pix_get_shader", **addr, stage=stage, representation="il", offset=start)
            if code["codeKind"] != "IL" or not code.get("code"):
                raise ValueError("实时 IL 不完整")
            parts.append(code["code"])
            if code.get("nextOffset") is None:
                break
            if not start < code["nextOffset"] <= 16 << 20:
                raise ValueError("IL 分页不连续或过大")
            start = code["nextOffset"]
        raw = "".join(parts).encode()
        if digest(raw) != sha or len(raw) > 16 << 20:
            raise ValueError("分页读取的 IL 哈希不匹配")
        new_il = path_in(library.dt, "ResearchCache", "v1", "Shaders", sha + ".txt")
    meta = header(raw.decode("utf-8-sig"))
    if meta.get("entry") != evidence.get("entry"):
        raise ValueError("入口名不匹配")

    ir = graph(raw.decode("utf-8-sig"))
    refs = [ir.nodes[k] for k in ir.cb]
    fixed = {r["line"]: r for r in refs if "slot" in r and "viewByteOffset" in r}
    locations = sorted({(row["slot"], row["space"]) for row in fixed.values()})
    # Larger shaders can reference more than four views on the first page.
    # Page by register so a skipped CBV is not silently treated as zero.
    requests = ([{}] if 0 < len(refs) <= 48 and len(locations) <= 4 else
                [dict(slot=slot, space=space) for slot, space in locations])
    words, pages = {}, 0
    for where in requests:
        offset = 0
        while pages < 16 and time.monotonic() - started < 125:
            constants = read("pix_trace_shader_value", **addr, stage=stage, section="constants", count=48,
                             offset=offset, readConstants=True, **where)
            pages += 1
            if (constants.get("ilSha256") != sha or constants["queue"] != addr["queue"] or
                    constants["index"] != addr["index"] or constants["offset"] != offset):
                raise ValueError("获取常量时 Shader 或原生行已变化")
            for row in constants["items"]:
                if "rawBits" not in row.get("constant", {}):
                    continue
                ref = fixed.get(row["line"])
                if not ref or not all(ref[k] == row[k] for k in ("slot", "space", "viewByteOffset", "scalar")):
                    raise ValueError("实测常量的寄存器或偏移与 IL 不符")
                words[row["line"]] = {k: row[k] for k in ("line", "slot", "channel", "space", "binding",
                                      "viewByteOffset", "scalar", "constant")}
            new_offset = constants.get("nextOffset")
            if new_offset is None:
                break
            if new_offset <= offset:
                raise ValueError("常量分页未前进")
            offset = new_offset
    missing = dict(unresolvedBinding=sum("slot" not in n for n in refs),
                   unresolvedOffset=sum("slot" in n and "viewByteOffset" not in n for n in refs),
                   notRead=len(fixed) - len(words))
    versions = []
    for slot in dict.fromkeys(traceSlots or []):
        traced = read("pix_trace_resource_chain", **addr, stage=stage, slot=slot, count=1)
        versions.append({k: traced[k] for k in ("anchor", "nearestQueueCandidate", "fenceOrderedCandidates",
                                                "otherQueueCount", "unconfirmedCrossQueueCount", "pixelContribution")})
    check()
    if new_il:
        atomic(new_il, raw)
    item = dict(schema="pix-live-shader/v1", capture=cap, grade="static-IL", **addr, stage=stage,
                replayVersion=0, ilSha256=sha, **meta, facts=facts, signals=evidence["signals"],
                constants=[words[n] for n in sorted(words)], constantReferences=len(refs),
                constantsComplete=len(words) == len(refs), missingConstants=missing,
                versions=versions)
    raw = (json.dumps(item, indent=2, ensure_ascii=False) + "\n").encode()
    record = digest(raw)
    path = path_in(library.root, "Captures", cap, "live", record + ".json")
    atomic(path, raw)
    result = library.refresh()
    return dict(capture=cap, record=record, file=str(path), ilSha256=sha, **addr, stage=stage, **meta,
                constants=len(words), constantReferences=len(refs), missingConstants=missing,
                indexed=result["shaders"], warnings=result["warnings"])
