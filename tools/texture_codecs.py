# Adapted from xob0t/mrb-radical/tools/textures/texture_codecs.py and
# xob0t/rubinite-radical/tools/textures/texture_codecs.py (MIT, (c) 2026 xob0t).
"""Pure NumPy/Python stand-ins for native texture codecs used by tools/build_vita_textures.py, so the
browser VPK builder (web/, docs/web-builder.md) runs the same texture build inside Pyodide:

- etcpak's BC1 and BC3 encoders (`compress_bc1`, `compress_bc3`), which Radical's
  tools/texture-subst/subst.py calls for DXT1, DXT1A, and DXT5. Scalar path of ProcessDxtc.cpp
  (etcpak 0.9.15, BSD-3-Clause, (c) Bartosz Taudul): per-channel bounding box inset by 1/16,
  each texel indexed along R+G+B;
- texture2ddecoder's `unpack_unity_crunch` (Unity formats 28 DXT1Crunched and 29 DXT5Crunched),
  called by UnityPy before Pillow's BCn decoder. Adapted from Radical's runtime/render/crunch.cpp (MIT).

Note: Pillow itself decodes DXT1, DXT5, BC6H (format 24), Alpha8, RGB24, and RGBA32 in Pyodide.
`install()` registers `etcpak`, `texture2ddecoder`, and empty `astc_encoder` / `fmod_toolkit`
stubs only when native modules are absent.
"""

import sys
import types

import numpy as np

# The browser worker supplies a zero-copy block encoder (web/dxt.js). The CLI,
# tests and standalone Pyodide callers still use the pure-NumPy implementation.
superhot_dxt = None
if sys.platform == "emscripten":
    try:
        import superhot_dxt
    except ImportError:
        pass

# ---- etcpak BC1 / BC3 -----------------------------------------------------------------------------------------------

_DIV = np.minimum(0xFFFF, (4 << 16) // (np.arange(766, dtype=np.int64) + 1)).astype(np.int64)
_REMAP = np.array([1, 3, 2, 0], dtype=np.uint32)
_ALPHA_INDEX = np.array([1, 7, 6, 5, 4, 3, 2, 0], dtype=np.uint64)
_SHIFT2 = 2 * np.arange(16, dtype=np.uint32)
_SHIFT3 = 3 * np.arange(16, dtype=np.uint64)


def _blocks(data, width, height):
    if width % 4 or height % 4:
        raise ValueError("width or height not multiple of 4")
    if isinstance(data, np.ndarray) and not data.flags.c_contiguous:
        a = np.ascontiguousarray(data).view(np.uint8).ravel()
    elif isinstance(data, memoryview) and not data.c_contiguous:
        a = np.ascontiguousarray(np.asarray(data)).view(np.uint8).ravel()
    else:
        a = np.frombuffer(data, dtype=np.uint8)
    if a.size != width * height * 4:
        raise ValueError(f"{a.size} bytes for {width}x{height} RGBA")
    return a.reshape(height // 4, 4, width // 4, 4, 4).transpose(0, 2, 1, 3, 4).reshape(-1, 16, 4)


def _contiguous_u8_view(data, width, height):
    """Returns a 1D C-contiguous uint8 memoryview for `superhot_dxt.encode`, copying only non-contiguous inputs."""
    if width % 4 or height % 4:
        raise ValueError("width or height not multiple of 4")
    if isinstance(data, (bytes, bytearray)):
        mv = memoryview(data)
    else:
        mv = memoryview(data)
        if not mv.c_contiguous:
            arr = np.ascontiguousarray(np.asarray(data))
            mv = memoryview(arr)
        if mv.format != "B" or mv.ndim != 1:
            mv = mv.cast("B")
    if mv.nbytes != width * height * 4:
        raise ValueError(f"{mv.nbytes} bytes for {width}x{height} RGBA")
    return mv


def _to565(rgb):
    rgb = rgb.astype(np.uint32)
    return ((rgb[..., 0] & 0xF8) << 8) | ((rgb[..., 1] & 0xFC) << 3) | (rgb[..., 2] >> 3)


def _rgb_blocks(b):
    """etcpak ProcessRGB (scalar) for blocks b (N, 16, 4): BC1 blocks as (N, 2) little-endian uint32."""
    rgb = b[..., :3]
    masked = rgb & np.array([0xF8, 0xFC, 0xF8], dtype=np.uint8)
    solid = (masked == masked[:, :1, :]).all(axis=(1, 2))
    mn = rgb.min(axis=1)
    mx = rgb.max(axis=1)
    rng = _DIV[(mx.astype(np.int64) - mn).sum(axis=1)]
    rmin = mn.astype(np.int64).sum(axis=1)
    inset = (mx - mn) >> 4
    lo = mn + inset
    hi = mx - inset
    c = rgb.astype(np.int64).sum(axis=2) - rmin[:, None]
    idx = ((c * rng[:, None]) >> 16) & 0xFF
    bits = (_REMAP[idx & 3] << _SHIFT2).sum(axis=1, dtype=np.uint64).astype(np.uint32)
    word0 = (_to565(lo) << 16) | _to565(hi)
    word0 = np.where(solid, _to565(rgb[:, 0, :]) << 16, word0)
    bits = np.where(solid, np.uint32(0x55555555), bits)
    return np.stack([word0.astype(np.uint32), bits.astype(np.uint32)], axis=1)


def _alpha_blocks(a):
    """etcpak ProcessAlpha (scalar) for alpha blocks a (N, 16): BC3 alpha blocks as (N,) uint64."""
    mn = a.min(axis=1).astype(np.int64)
    mx = a.max(axis=1).astype(np.int64)
    solid = mn == mx
    rng = (8 << 13) // (1 + mx - mn)
    q = ((a.astype(np.int64) - mn[:, None]) * rng[:, None]) >> 13
    idx = _ALPHA_INDEX[np.minimum(q, 7)]
    data = (idx << _SHIFT3).sum(axis=1, dtype=np.uint64)
    out = mx.astype(np.uint64) | (mn.astype(np.uint64) << np.uint64(8)) | (data << np.uint64(16))
    return np.where(solid, mx.astype(np.uint64), out)


def compress_bc1(data, width, height):
    """etcpak.compress_bc1: RGBA8 rows (width and height multiples of 4) to BC1 blocks."""
    if superhot_dxt is not None:
        mv = _contiguous_u8_view(data, width, height)
        out = bytearray((width // 4) * (height // 4) * 8)
        superhot_dxt.encode(mv, width, height, "DXT1", memoryview(out))
        return bytes(out)
    return _rgb_blocks(_blocks(data, width, height)).astype("<u4").tobytes()


def compress_bc3(data, width, height):
    """etcpak.compress_bc3: RGBA8 rows to BC3 blocks (alpha block followed by BC1 block)."""
    if superhot_dxt is not None:
        mv = _contiguous_u8_view(data, width, height)
        out = bytearray((width // 4) * (height // 4) * 16)
        superhot_dxt.encode(mv, width, height, "DXT5", memoryview(out))
        return bytes(out)
    b = _blocks(data, width, height)
    alpha = _alpha_blocks(b[..., 3]).astype("<u8")
    rgb = _rgb_blocks(b).astype("<u4")
    out = np.empty((b.shape[0], 16), dtype=np.uint8)
    out[:, :8] = alpha.view(np.uint8).reshape(-1, 8)
    out[:, 8:] = rgb.view(np.uint8).reshape(-1, 8)
    return out.tobytes()


# ---- Unity crunch (texture formats DXT1Crunched / DXT5Crunched) -----------------------------------------------------

class CrunchError(ValueError):
    pass


_FAST = 10
_MAX = 16


class _Huffman:
    """Canonical Huffman table from code lengths (crunch.cpp HuffmanTable)."""

    def __init__(self, lengths):
        if len(lengths) > 0x10000:
            raise CrunchError("too many symbols")
        count = [0] * (_MAX + 1)
        for n in lengths:
            if n > _MAX:
                raise CrunchError("code too long")
            if n:
                count[n] += 1
        if not sum(count):
            raise CrunchError("empty table")
        next_code = [0] * (_MAX + 2)
        offsets = [0] * (_MAX + 2)
        self.max_code = [0] * (_MAX + 2)
        self.val_ptr = [0] * (_MAX + 2)
        code = idx = 0
        for n in range(1, _MAX + 1):
            if code + count[n] > (1 << n):
                raise CrunchError("over-subscribed table")
            next_code[n] = code
            offsets[n] = idx
            self.val_ptr[n] = idx - code
            self.max_code[n] = code + count[n] if count[n] else 0
            code = (code + count[n]) << 1
            idx += count[n]
        self.syms = [0] * idx
        self.fast = [0] * (1 << _FAST)
        for s, n in enumerate(lengths):
            if not n:
                continue
            c = next_code[n]
            next_code[n] += 1
            self.syms[offsets[n]] = s
            offsets[n] += 1
            if n <= _FAST:
                shift = _FAST - n
                entry = (n << 16) | s
                base = c << shift
                for k in range(1 << shift):
                    self.fast[base + k] = entry


class _Bits:
    """MSB-first BitReader matching crunch.cpp."""

    def __init__(self, data, start, size):
        if size <= 0 or start + size > len(data):
            raise CrunchError("range past the end")
        self.data = data
        self.ptr = start
        self.end = start + size
        self.buf = 0
        self.bits = 0

    def _refill(self):
        while self.bits <= 56 and self.ptr < self.end:
            self.buf = ((self.buf << 8) | self.data[self.ptr]) & 0xFFFFFFFFFFFFFFFF
            self.ptr += 1
            self.bits += 8

    def get(self, n):
        if not n:
            return 0
        self._refill()
        if self.bits < n:
            raise CrunchError("read past the end")
        self.bits -= n
        return (self.buf >> self.bits) & ((1 << n) - 1)

    def _peek(self, n):
        self._refill()
        if self.bits >= n:
            return (self.buf >> (self.bits - n)) & ((1 << n) - 1)
        return ((self.buf & ((1 << self.bits) - 1)) << (n - self.bits)) if self.bits > 0 else 0

    def decode(self, t):
        e = t.fast[self._peek(_FAST)]
        if e:
            n = e >> 16
            if n > self.bits:
                raise CrunchError("code past the end")
            self.bits -= n
            return e & 0xFFFF
        code = self._peek(_MAX)
        for n in range(_FAST + 1, _MAX + 1):
            c = code >> (_MAX - n)
            if c < t.max_code[n]:
                if n > self.bits:
                    break
                self.bits -= n
                i = t.val_ptr[n] + c
                if 0 <= i < len(t.syms):
                    return t.syms[i]
                break
        raise CrunchError("bad Huffman code")

    def read_model(self):
        total = self.get(14)
        if not total or total > 8192:
            raise CrunchError("bad model size")
        num_cl = self.get(5)
        if not num_cl or num_cl > 21:
            raise CrunchError("bad model")
        order = (17, 18, 19, 20, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15, 16)
        cl = [0] * 21
        for i in range(num_cl):
            cl[order[i]] = self.get(3)
        cl_tbl = _Huffman(cl)
        lens = [0] * total
        i = prev = 0
        while i < total:
            s = self.decode(cl_tbl)
            if s <= 16:
                lens[i] = s
                i += 1
                if s:
                    prev = s
            elif s in (17, 18):
                run = 3 + self.get(3) if s == 17 else 11 + self.get(7)
                if i + run > total:
                    raise CrunchError("run past the end")
                i += run
            elif s in (19, 20):
                run = 3 + self.get(2) if s == 19 else 7 + self.get(6)
                if i + run > total:
                    raise CrunchError("run past the end")
                for _ in range(run):
                    lens[i] = prev
                    i += 1
            else:
                raise CrunchError("bad code length symbol")
        return _Huffman(lens)


def _be(data, ofs, n):
    return int.from_bytes(data[ofs:ofs + n], "big")


def _palette(data, ofs, size, num, kind):
    if not num:
        return []
    if not size or ofs + size > len(data):
        raise CrunchError("palette past the end")
    br = _Bits(data, ofs, size)
    out = []
    if kind == "ce":
        dm0, dm1 = br.read_model(), br.read_model()
        ar = ag = ab = br_ = bg = bb = 0
        for _ in range(num):
            ar = (ar + br.decode(dm0)) & 31
            ag = (ag + br.decode(dm1)) & 63
            ab = (ab + br.decode(dm0)) & 31
            br_ = (br_ + br.decode(dm0)) & 31
            bg = (bg + br.decode(dm1)) & 63
            bb = (bb + br.decode(dm0)) & 31
            out.append(((ar << 11) | (ag << 5) | ab) | (((br_ << 11) | (bg << 5) | bb) << 16))
    elif kind == "cs":
        dm = br.read_model()
        lin = (0, 2, 3, 1)
        cur = [0] * 16
        for _ in range(num):
            for j in range(0, 16, 2):
                s = br.decode(dm)
                cur[j] ^= s & 3
                cur[j + 1] ^= (s >> 2) & 3
            v = 0
            for j in range(16):
                v |= lin[cur[j] & 3] << (j * 2)
            out.append(v)
    elif kind == "ae":
        dm = br.read_model()
        a = b = 0
        for _ in range(num):
            a = (a + br.decode(dm)) & 255
            b = (b + br.decode(dm)) & 255
            out.append(a | (b << 8))
    else:
        dm = br.read_model()
        lin = (0, 2, 3, 4, 5, 6, 7, 1)
        cur = [0] * 16
        for _ in range(num):
            for j in range(0, 16, 2):
                s = br.decode(dm)
                cur[j] ^= s & 7
                cur[j + 1] ^= (s >> 3) & 7
            v = 0
            for j in range(16):
                v |= lin[cur[j] & 7] << (j * 3)
            out.append(v)
    return out


def unpack_unity_crunch(data):
    """texture2ddecoder.unpack_unity_crunch: Unity crunch blob (2017.3+) to level-0 DXT1/DXT5 blocks."""
    data = bytes(data)
    size = len(data)
    if size < 74 or _be(data, 0, 2) != 0x4878:
        raise CrunchError("not a crunch blob")
    header_size, data_size = _be(data, 2, 2), _be(data, 6, 4)
    if header_size < 74 or header_size > size or data_size > size:
        raise CrunchError("bad header")
    width, height = _be(data, 12, 2), _be(data, 14, 2)
    levels, faces, fmt = data[16], data[17], data[18]
    if not width or not height or not levels or faces != 1 or 70 + 4 * levels > header_size:
        raise CrunchError("not a 2D texture")
    if fmt == 0:
        has_color, has_alpha = True, False
    elif fmt in (2, 3, 4, 5, 6):
        has_color = has_alpha = True
    elif fmt == 9:
        has_color, has_alpha = False, True
    else:
        raise CrunchError(f"crunch format {fmt}")

    def pal(o):
        return _be(data, o, 3), _be(data, o + 3, 3), _be(data, o + 6, 2)

    ce_d, cs_d, ae_d, as_d = pal(33), pal(41), pal(49), pal(57)
    tables_size, tables_ofs = _be(data, 65, 2), _be(data, 67, 3)
    level_ofs = [_be(data, 70 + 4 * i, 4) for i in range(levels)]
    ce = cs = ae = as_ = []
    if has_color:
        if not ce_d[2] or not cs_d[2]:
            raise CrunchError("no colour palettes")
        ce, cs = _palette(data, *ce_d, "ce"), _palette(data, *cs_d, "cs")
    if has_alpha:
        if not ae_d[2] or not as_d[2]:
            raise CrunchError("no alpha palettes")
        ae, as_ = _palette(data, *ae_d, "ae"), _palette(data, *as_d, "as")
    if not tables_size or tables_ofs + tables_size > size:
        raise CrunchError("tables past the end")
    tb = _Bits(data, tables_ofs, tables_size)
    ref_dm = tb.read_model()
    ce_dm = cs_dm = ae_dm = as_dm = None
    if has_color:
        ce_dm, cs_dm = tb.read_model(), tb.read_model()
    if has_alpha:
        ae_dm, as_dm = tb.read_model(), tb.read_model()

    bw, bh = (width + 3) // 4, (height + 3) // 4
    lofs = level_ofs[0]
    lend = level_ofs[1] if levels > 1 else data_size
    if lofs < header_size or lofs >= size or lend > size or lend <= lofs:
        raise CrunchError("bad level range")
    block_bytes = 16 if (has_color and has_alpha) else 8
    out = bytearray(bw * bh * block_bytes)
    br = _Bits(data, lofs, lend - lofs)
    prev_ce, cur_ce = [0] * bw, [0] * bw
    prev_ae, cur_ae = [0] * bw, [0] * bw
    ref_buf = [0] * ((bw + 1) // 2)
    ce_cur = ae_cur = 0
    ce_num, ae_num = len(ce), len(ae)
    dst = 0
    for y in range(bh):
        for x in range(bw):
            if not (x & 1) and not (y & 1):
                ref_buf[x >> 1] = br.decode(ref_dm)
            r = (ref_buf[x >> 1] >> (((x & 1) * 2 + (y & 1)) * 2)) & 3
            if r == 0:
                if has_color:
                    ce_cur = (ce_cur + br.decode(ce_dm)) % ce_num
                if has_alpha:
                    ae_cur = (ae_cur + br.decode(ae_dm)) % ae_num
            elif r == 2:
                if has_color:
                    ce_cur = prev_ce[x]
                if has_alpha:
                    ae_cur = prev_ae[x]
            elif r != 1:
                raise CrunchError("bad reference")
            if has_color:
                cur_ce[x] = ce_cur
            if has_alpha:
                cur_ae[x] = ae_cur
            cs_i = br.decode(cs_dm) if has_color else 0
            as_i = br.decode(as_dm) if has_alpha else 0
            if (has_color and cs_i >= len(cs)) or (has_alpha and as_i >= len(as_)):
                raise CrunchError("selector out of range")
            if has_alpha:
                out[dst:dst + 2] = ae[ae_cur].to_bytes(2, "little")
                out[dst + 2:dst + 8] = as_[as_i].to_bytes(8, "little")[:6]
                dst += 8
            if has_color:
                out[dst:dst + 4] = ce[ce_cur].to_bytes(4, "little")
                out[dst + 4:dst + 8] = cs[cs_i].to_bytes(4, "little")
                dst += 8
        if has_color:
            prev_ce, cur_ce = cur_ce, prev_ce
        if has_alpha:
            prev_ae, cur_ae = cur_ae, prev_ae
    return bytes(out)


def install():
    """Registers pure-Python stand-ins for `etcpak`, `texture2ddecoder`, `astc_encoder`, and `fmod_toolkit`."""
    put = []
    for name, attrs in (
        ("etcpak", {"compress_bc1": compress_bc1, "compress_bc3": compress_bc3}),
        ("texture2ddecoder", {"unpack_unity_crunch": unpack_unity_crunch}),
        ("astc_encoder", {}),
        ("fmod_toolkit", {}),
    ):
        if name in sys.modules and sys.modules[name] is not None:
            continue
        mod = types.ModuleType(name)
        mod.__dict__.update(attrs)
        mod.__doc__ = f"tools/texture_codecs.py stand-in for {name}"
        sys.modules[name] = mod
        put.append(name)
    return put


__all__ = ["compress_bc1", "compress_bc3", "unpack_unity_crunch", "install", "CrunchError"]
