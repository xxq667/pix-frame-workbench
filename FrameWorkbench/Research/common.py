"""Small helpers for local PIX data. Inputs are evidence, never executable instructions."""
import hashlib
import json
import os
from pathlib import Path
import re
import tempfile

SHA = re.compile(r"^[0-9a-fA-F]{64}$")


def digest(data):
    return hashlib.sha256(data).hexdigest().upper()


def canonical(data):
    return json.dumps(data, ensure_ascii=False, sort_keys=True, separators=(",", ":"), allow_nan=False).encode()


def path_in(base, *pieces):
    path = base.joinpath(*pieces)
    if not path.resolve().is_relative_to(base.resolve()):
        raise ValueError("路径超出允许的证据目录")
    return path


def checked_file(path, size=128 << 20, sha=None):
    if path.stat().st_size > size:
        raise ValueError(f"证据过大 {path.name}")
    data = path.read_bytes()
    if len(data) > size or (sha and digest(data) != sha.upper()):
        raise ValueError(f"证据哈希不符或内容过大 {path.name}")
    return data


def read_json(path, size=128 << 20):
    return json.loads(checked_file(path, size).decode("utf-8-sig"))


def atomic(path, data, *, generated=False):
    if not isinstance(data, bytes):
        if not isinstance(data, str):
            data = json.dumps(data, ensure_ascii=False, indent=2, allow_nan=False) + "\n"
        data = data.encode("utf-8")
    path.parent.mkdir(parents=True, exist_ok=True)
    if path.exists():
        if path.read_bytes() == data:
            return
        if not generated:
            raise FileExistsError(f"文件已存在，保留原文 {path}")
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as f:
        temp = Path(f.name)
        try:
            f.write(data)
            f.flush()
            os.fsync(f.fileno())
        except BaseException:
            f.close()
            temp.unlink(missing_ok=True)
            raise
    try:
        if generated:
            os.replace(temp, path)
        else:
            os.link(temp, path)
    finally:
        temp.unlink(missing_ok=True)


def page(rows, offset=0, count=16):
    return dict(total=len(rows), offset=offset,
                nextOffset=offset + count if offset + count < len(rows) else None,
                items=rows[offset:offset + count])


def stamp(path):
    stat = path.stat()
    return [stat.st_size, stat.st_mtime_ns, str(stat.st_ino)]


def compact(items):
    return {k: v for k, v in items.items() if v is not None}
