"""Measure native PIX surfaces only. No preview range mapping or implicit display transform."""
import struct
import numpy as np

from .common import compact, digest

FORMATS = {
    2: "R32G32B32A32_FLOAT", 10: "R16G16B16A16_FLOAT", 11: "R16G16B16A16_UNORM",
    13: "R16G16B16A16_SNORM", 16: "R32G32_FLOAT", 24: "R10G10B10A2_UNORM",
    26: "R11G11B10_FLOAT", 28: "R8G8B8A8_UNORM", 29: "R8G8B8A8_UNORM_SRGB",
    30: "R8G8B8A8_UINT", 31: "R8G8B8A8_SNORM", 34: "R16G16_FLOAT", 35: "R16G16_UNORM",
    37: "R16G16_SNORM", 40: "D32_FLOAT", 41: "R32_FLOAT", 49: "R8G8_UNORM", 50: "R8G8_UINT",
    51: "R8G8_SNORM", 54: "R16_FLOAT", 55: "D16_UNORM", 56: "R16_UNORM", 57: "R16_UINT",
    61: "R8_UNORM", 62: "R8_UINT", 63: "R8_SNORM",
}
LEGACY = {(0x20000, 0, 8, 0xff, 0, 0, 0): 61, (0x20000, 0, 16, 0xffff, 0, 0, 0): 56,
          (0x20001, 0, 16, 0xff, 0, 0, 0xff00): 49,
          (0x41, 0, 32, 0xff, 0xff00, 0xff0000, 0xff000000): 28,
          **{(4, n, 0, 0, 0, 0, 0): dx for n, dx in
             [(36, 11), (110, 13), (111, 54), (112, 34), (113, 10), (114, 41), (115, 16), (116, 2)]}}


def dimensions(w, h):
    if not (0 < w <= 16384 and 0 < h <= 16384 and w * h <= 16777216):
        raise ValueError("尺寸无效或超过 1677 万像素")


class Surface:
    def __init__(self, data, expected):
        import re
        self.sha, self.tags = digest(data), {}
        if data.startswith(b"DDS "):
            if len(data) < 128:
                raise ValueError("DDS 截断")
            header = struct.unpack_from("<32I", data)
            if header[1] != 124 or header[19] != 32 or header[28] & 0x20fe00 or max(header[6:8]) > 1:
                raise ValueError("需要唯一的二维单层 DDS")
            self.h, self.w = header[3:5]
            dimensions(self.w, self.h)
            if data[84:88] == b"DX10":
                if len(data) < 148:
                    raise ValueError("缺少 DX10 头")
                dxgi, dim, misc, array, _ = struct.unpack_from("<5I", data, 128)
                if not header[20] & 4 or dim != 3 or misc & 4 or array != 1:
                    raise ValueError("DX10 视图不唯一")
                start = 148
            else:
                start, dxgi = 128, LEGACY.get(header[20:27])
            self.fmt = FORMATS.get(dxgi)
            if not self.fmt or self.fmt != expected.removeprefix("DXGI_FORMAT_"):
                raise ValueError(f"DDS 与绑定不一致或不支持 {dxgi} / {expected}")
            self.bits = list(map(int, re.findall(r"\d+", self.fmt.split("_")[0])))
            unit = sum(self.bits) // 8
            pitch = header[5] if header[2] & 8 else unit * self.w
            if pitch < unit * self.w or start + self.h * pitch != len(data):
                raise ValueError("DDS 行距或像素长度不一致")
            self.packed = dxgi in (24, 26)
            if self.packed:
                self.pixels = np.ndarray((self.h, self.w), "<u4", data, start, (pitch, 4))
            else:
                kind = "f" if "_FLOAT" in self.fmt else "u"
                size = self.bits[0] // 8
                self.pixels = np.ndarray((self.h, self.w, len(self.bits)), f"<{kind}{size}", data,
                                         start, (pitch, unit, size))
            self.container = "dds"
        elif data.startswith(b"\x89PNG\r\n\x1a\n") and expected.endswith(" · native PNG"):
            import cv2
            self.fmt = expected.split(" · ")[0]
            if self.fmt not in ("R10G10B10A2_UNORM", "R8G8B8A8_UNORM", "R8G8B8A8_UNORM_SRGB",
                                "B8G8R8A8_UNORM", "B8G8R8A8_UNORM_SRGB", "R16G16B16A16_UNORM"):
                raise ValueError("不支持该原生 PNG 视图")
            self.w, self.h, bits, color = struct.unpack_from(">IIBB", data, 16)
            dimensions(self.w, self.h)
            if color not in (2, 6) or bits != (16 if self.fmt.startswith(("R10", "R16")) else 8):
                raise ValueError("PNG 颜色通道或位深无法确认")
            i = 8
            while i + 12 <= len(data):
                n, tag = struct.unpack_from(">I4s", data, i)
                if tag == b"gAMA" and n == 4:
                    self.tags["gAMA"] = struct.unpack_from(">I", data, i + 8)[0] / 100000
                if tag in (b"sRGB", b"iCCP", b"cICP"):
                    self.tags[tag.decode()] = True
                if tag == b"IDAT":
                    break
                i += n + 12
            image = cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_UNCHANGED)
            if image is None or image.ndim != 3 or image.shape[:2] != (self.h, self.w) or image.dtype.itemsize * 8 != bits:
                raise ValueError("PNG 解码或长度校验失败")
            self.pixels = image[:, :, [2, 1, 0, 3] if image.shape[2] == 4 else [2, 1, 0]]
            self.bits = [bits] * image.shape[2]
            self.container, self.packed = "native-png", False
        else:
            raise ValueError("仅支持有来源的原生 DDS / PNG。预览图禁止作为数值输入。")

    def codes(self, a, i):
        if not self.packed:
            return a[..., i]
        return (a >> sum(self.bits[:i])) & ((1 << self.bits[i]) - 1)

    def component(self, array, channel, domain):
        if channel == "Y":
            if domain == "code" or len(self.bits) < 3:
                raise ValueError("Y 需要同域 RGB，不能对原始整数码值直接求 Y")
            return sum(w * self.component(array, c, domain) for c, w in zip("RGB", (.2126, .7152, .0722)))
        i = "RGBA".index(channel)
        if i >= len(self.bits):
            raise ValueError(f"{self.fmt} 没有 {channel} 通道")
        raw, bits = self.codes(array, i), self.bits[i]
        if "_FLOAT" in self.fmt:
            if domain != "native":
                raise ValueError("浮点表面请使用 native，保留 HDR 数值")
            if self.packed:  # unsigned 5-bit exponent, same bias as binary16
                return (raw.astype(np.uint16) << (15 - bits)).view(np.float16).astype(np.float64)
            return raw.astype(np.float64)
        v = raw.astype(np.float64)
        if domain == "code" or ("_UINT" in self.fmt and domain == "native"):
            return v
        if domain == "snorm" or "_SNORM" in self.fmt and domain == "native":
            return np.maximum(-1, np.where(v >= (1 << (bits-1)), v - (1 << bits), v) / ((1 << (bits-1))-1))
        v /= (1 << bits) - 1
        if domain == "display8":
            if self.container != "native-png":
                raise ValueError("display8 只用于原生显示 PNG")
            return v * 255
        if domain == "linear" and "_UNORM" not in self.fmt:
            raise ValueError("显式 sRGB 解码需要 UNORM 视图")
        if channel != "A" and (domain == "linear" or (domain == "native" and self.fmt.endswith("SRGB"))):
            return np.where(v <= .04045, v / 12.92, ((v + .055) / 1.055)**2.4)
        return v

    def decoded(self, a, recipe):
        mode, swizzle = recipe["mode"], recipe["swizzle"]
        n = {"normal": 3, "oct": 2, "reconstruct-z": 2}.get(mode, 1)
        if len(swizzle) != n or any(c not in "RGBA"[:len(self.bits)] for c in swizzle):
            raise ValueError(f"{mode} 需要 {n} 个存在的分量")
        if n == 1 and any(k in recipe for k in ("input", "flipY")):
            raise ValueError("输入范围和翻转 Y 只用于法线")
        if mode == "field":
            i = "RGBA".index(swizzle)
            offset, bits = recipe.get("offset", 0), recipe.get("bits", 1)
            if "FLOAT" in self.fmt or offset + bits > self.bits[i]:
                raise ValueError("位域超出整数分量")
            yield swizzle, ((self.codes(a, i) >> offset) & ((1 << bits) - 1)).astype(np.float64)
            return
        if "bits" in recipe or "offset" in recipe:
            raise ValueError("位偏移和位宽只用于 field")
        if n == 1:
            v = self.component(a, swizzle, "native")
            yield swizzle, (1 - v if mode == "invert" else v * v)
            return
        if "_UINT" in self.fmt:
            raise ValueError("UINT 纹理没有约定的法线范围")
        unsigned = recipe.get("input", "auto")
        values = [self.component(a, c, "native") for c in swizzle]
        if unsigned == "unsigned" or unsigned == "auto" and "_UNORM" in self.fmt:
            for v in values:
                v *= 2
                v -= 1
        x, y = values[:2]
        if mode == "oct":
            z = 1 - np.abs(x) - np.abs(y)
            t = np.clip(-z, 0, 1)
            x += np.where(x >= 0, -t, t)
            y += np.where(y >= 0, -t, t)
        elif mode == "reconstruct-z":
            z = np.sqrt(np.maximum(0, 1 - x*x - y*y))
        else:
            z = values[2]
        if recipe.get("flipY"):
            y *= -1
        length = np.sqrt(x*x + y*y + z*z)
        with np.errstate(invalid="ignore", divide="ignore"):
            for key, value in zip("XYZ", (x, y, z)):
                yield key, value / length

    def measure(self, regions=None, channels=None, domain="native", mask=None,
                histogram=0, profile=None, profileBins=16, repeat=None, decode=None):
        regions = regions or [dict(x=0, y=0, width=self.w, height=self.h)]
        if decode and (channels or domain != "native"):
            raise ValueError("decode 单独选择输入分量，使用默认 native 域并省略 channels")
        channels = channels or ("XYZ" if decode else "R")
        if sum(r["width"] * r["height"] for r in regions) > 33554432:
            raise ValueError("一次最多统计 3355 万像素")
        if len(regions) * len(channels) * (histogram + (profileBins if profile else 0)) > 3072:
            raise ValueError("请减少直方图区间、通道或选区数量")
        mask_index = None
        if mask:
            mask_index = "RGBA".index(mask["channel"])
            if ("FLOAT" in self.fmt or mask_index >= len(self.bits) or
                    mask["equals"] >= 1 << self.bits[mask_index]):
                raise ValueError("遮罩必须为存在的整数分量及有效码值")
        results = []
        changed = None
        if repeat:
            if (repeat.fmt, repeat.pixels.shape, repeat.bits) != (self.fmt, self.pixels.shape, self.bits):
                raise ValueError("复测必须是相同尺寸和格式")
            changed = self.pixels.view(f"u{self.pixels.dtype.itemsize}") != repeat.pixels.view(f"u{repeat.pixels.dtype.itemsize}")
            if changed.ndim == 3:
                changed = changed.any(axis=2)
        for region in regions:
            x, y, w, h = [region[key] for key in ("x", "y", "width", "height")]
            if min(x, y) < 0 or min(w, h) < 1 or x+w > self.w or y+h > self.h:
                raise ValueError("ROI 超出所选原生表面")
            a = self.pixels[y:y+h, x:x+w]
            valid = self.codes(a, mask_index) == mask["equals"] if mask else None
            selected = int(valid.sum()) if mask else w*h
            row = dict(region=region, samples=w*h, selected=selected, coverage=selected/(w*h), channels={})
            if changed is not None:
                row["repeatChangedPixels"] = int(changed[y:y+h, x:x+w].sum())
            values = self.decoded(a, decode) if decode else (
                (c, self.component(a, c, domain)) for c in dict.fromkeys(channels))
            for c, v in values:
                ok = np.isfinite(v)
                if mask:
                    ok &= valid
                data = v[ok]
                info = dict(valid=int(data.size), invalid=selected-int(data.size))
                if data.size:
                    q = np.percentile(data, [0, 5, 50, 95, 100])
                    info.update(zip(("min", "p05", "median", "p95", "max"), map(float, q)))
                    info.update(mean=float(data.mean()), std=float(data.std()))
                    if histogram:
                        bins, edges = np.histogram(data, histogram)
                        info.update(histogram=dict(counts=bins.tolist(), bounds=edges.tolist()))
                    if profile:
                        axis = 1 if profile == "x" else 0
                        n = min(profileBins, v.shape[axis])
                        pairs = zip(np.array_split(v, n, axis), np.array_split(ok, n, axis))
                        info["profile"] = [dict(n=int(b.sum()), mean=float(u[b].mean()) if b.any() else None)
                                           for u, b in pairs]
                row["channels"][c] = info
            results.append(row)
        return compact(dict(format=self.fmt, container=self.container, width=self.w, height=self.h,
                            storedBits=self.bits, metadata=self.tags, sha256=self.sha, domain=domain,
                            mask=mask, decode=decode, profileAxis=profile, regions=results,
                            repeatSha256=repeat.sha if repeat else None,
                            repeatChangedPixels=int(changed.sum()) if changed is not None else None,
                            interpretation="未解码时 Y = 0.2126 R + 0.7152 G + 0.0722 B。法线解码时 XYZ 为单位向量，分量含义属于假设。PNG code 指容器码值。"
                            "native 按绑定格式解释，sRGB 仅解码 RGB 一次。display8 只做 0–255 缩放，不推断色域或曝光。"))
