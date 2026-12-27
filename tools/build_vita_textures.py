"""Builds SUPERHOT's PS Vita texture substitution pack (Radical's docs/texture-subst.md).

Adapted from xob0t/mrb-radical and xob0t/rubinite-radical (MIT, (c) 2026 xob0t):
- Colour-grading LUTs (width == height^2 for 16/32/64) stay lossless RGBA8 at native size.
- Alpha8 / R8 textures (including 8192x8192 NotoSansCJKkr and 4096x4096 TMP SDF font atlases that
  exceed or exhaust PS Vita SGX543's 4096 max dimension and 74 MiB CDRAM) cap at 1024 on the longer
  side in native A8 / R8 format.
- Baked lightmaps (Lightmap-*_comp_light / _comp_dir, 2048x2048 DXT5) halve to --lightmap-cap
  (default 1024x1024) in DXT5 so RGBM / directional alpha channels stay intact.
- BC6H (Unity format 24, unsupported natively on SGX543) is decoded and re-encoded to Vita-native
  DXT1 / DXT5 capped at 1024.
- Normal maps (*_NRM / *normal* / *bump*) stay DXT5 capped at 1024 and resample/mipmap with
  straight alpha (never premultiplied) to preserve DXT5nm X-in-A / Y-in-G channels.
- All other textures cap at --max-size (default 1024) in power-of-two DXT1 / DXT1A / DXT5, with
  tiny textures (< 4 px or small point-filtered <= 64x64) kept as RGBA8.

    python -I tools/build_vita_textures.py [--game <SUPERHOT folder>]
        [--out work/textures/pack] [--max-size 1024] [--lightmap-cap 1024]
        [--alpha8-cap 1024] [--jobs 6] [--only REGEX] [--no-lz4]
"""

import argparse
import hashlib
import json
import math
import os
import re
import sys
import time
from concurrent.futures import ProcessPoolExecutor, ThreadPoolExecutor
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))

# The browser worker supplies a zero-copy V8-JIT block encoder (web/dxt.js).
superhot_dxt = None
if sys.platform == "emscripten":
    try:
        import superhot_dxt
    except ImportError:
        pass

VITA_MAX_TEXTURE = 1024
VITA_MAX_LIGHTMAP = 512
VITA_MAX_ALPHA8 = 1024
LOSSLESS_SMALL_POINT_PIXELS = 64 * 64
BINARY_PARTIAL = 0.001

TF_ALPHA8, TF_RGB24, TF_BC6H, TF_R8 = 1, 3, 24, 63
LUT_SIDES = (16, 32, 64)
POINT = 0

LIGHTMAP_RE = re.compile(r"^Lightmap-\d+_comp_(?:light|dir)$", re.IGNORECASE)
NORMAL_RE = re.compile(r"(?:_nrm$|normal|bump)", re.IGNORECASE)


def is_normal_map(name: str) -> bool:
    """Return True if `name` is a DXT5nm normal/bump map (must use straight-alpha resize & mips)."""
    return bool(NORMAL_RE.search(name))


def nearest_pot(n, limit):
    """Nearest power of two on a log scale, capped at limit."""
    return min(limit, 1 << max(0, round(math.log2(max(1, n)))))


def fit(width, height, size):
    """Scale to at most `size` on the longer side while preserving aspect ratio."""
    scale = min(1.0, size / max(width, height))
    return max(1, round(width * scale)), max(1, round(height * scale))


def pot(width, height, limit):
    cap = 1 << int(math.log2(max(1, limit)))
    return nearest_pot(width, cap), nearest_pot(height, cap)


def _mips(w, h, wanted):
    if not wanted or (w & (w - 1)) or (h & (h - 1)):
        return 1
    return max(w, h).bit_length()


def alpha_kind(rgba):
    """'opaque', 'binary' (<= 0.1% partial alpha texels), or 'partial'."""
    a = rgba[..., 3]
    if (a == 255).all():
        return "opaque"
    visible = int((a > 0).sum())
    if visible and int(((a > 0) & (a < 255)).sum()) <= BINARY_PARTIAL * visible:
        return "binary"
    return "partial"


def resample(rgba, width, height, point=False, *, texture_format=None, premultiply_alpha=True):
    """Resample (h, w, 4) uint8 bottom-first RGBA to width x height."""
    import numpy as np
    from PIL import Image

    if rgba.shape[1] == width and rgba.shape[0] == height:
        return rgba
    image = Image.fromarray(np.ascontiguousarray(rgba), "RGBA")
    # Never use NEAREST when downscaling Alpha8/R8 bitmap font atlases (e.g. claconKorean,
    # claconJapanese, claconCHS_0, claconCHT_0 with m_FilterMode == Point): point decimation
    # drops 1px horizontal/vertical glyph strokes. BOX averages exact 2x2 blocks cleanly with
    # zero ringing or cross-glyph bleed while keeping the same 0.5 MiB CDRAM footprint.
    if point and texture_format in (TF_ALPHA8, TF_R8):
        image = image.resize((width, height), Image.Resampling.BOX)
    elif point:
        image = image.resize((width, height), Image.Resampling.NEAREST)
    elif not premultiply_alpha:
        # DXT5nm normal maps store X in A and Y in G; Pillow's RGBA resize and RGBa conversion
        # both premultiply RGB by A (zeroing G whenever A == 0). Resampling each channel
        # independently with LANCZOS preserves exact straight-alpha normal channels.
        channels = [
            np.asarray(image.getchannel(c).resize((width, height), Image.Resampling.LANCZOS), dtype=np.uint8)
            for c in range(4)
        ]
        return np.ascontiguousarray(np.stack(channels, axis=-1))
    else:
        image = image.convert("RGBa").resize((width, height), Image.Resampling.LANCZOS).convert("RGBA")
    return np.ascontiguousarray(np.asarray(image))


def _downsample_straight(rgba):
    """Half the size (at least 1), box filtered on straight alpha per channel (no RGB*A weighting)."""
    import numpy as np

    h, w = rgba.shape[:2]
    nh, nw = max(1, h // 2), max(1, w // 2)
    a = rgba.astype(np.float32)
    a = a[: nh * (h // nh), : nw * (w // nw)].reshape(nh, h // nh, nw, w // nw, 4).mean(axis=(1, 3))
    return np.clip(a + 0.5, 0, 255).astype(np.uint8)


def _encode_level(subst_mod, rgba, fmt):
    """Encodes one mip level, using V8-JIT `superhot_dxt` for aligned DXT levels in Pyodide."""
    if superhot_dxt is not None and fmt in (subst_mod.DXT1, subst_mod.DXT1A, subst_mod.DXT5):
        h, w = rgba.shape[:2]
        if w >= 4 and h >= 4 and not (w & 3 or h & 3):
            import numpy as np

            fmt_name = subst_mod.FORMAT_NAMES[fmt]
            rgba_c = np.ascontiguousarray(rgba, dtype=np.uint8)
            out = bytearray((w // 4) * (h // 4) * (16 if fmt == subst_mod.DXT5 else 8))
            superhot_dxt.encode(memoryview(rgba_c), w, h, fmt_name, memoryview(out))
            return bytes(out)
    return subst_mod.encode(rgba, fmt)


def encode_mip_chain(subst_mod, rgba, fmt, mips, *, premultiply_alpha=True):
    """Encode `mips` levels using `subst_mod`, preserving straight alpha when `premultiply_alpha=False`.

    Delegates `premultiply_alpha=False` to `subst_mod.mip_chain` when Radical's `subst.py`
    supports it, and falls back cleanly to straight-alpha per-channel box downsampling +
    `subst_mod.encode()` on older `subst.py` checkouts.
    """
    if superhot_dxt is not None and fmt in (subst_mod.DXT1, subst_mod.DXT1A, subst_mod.DXT5):
        out, level = [], rgba
        for m in range(mips):
            if m:
                level = subst_mod.downsample(level) if premultiply_alpha else _downsample_straight(level)
            out.append(_encode_level(subst_mod, level, fmt))
        return b"".join(out)
    if premultiply_alpha:
        return subst_mod.mip_chain(rgba, fmt, mips)
    import inspect

    if "premultiply_alpha" in inspect.signature(subst_mod.mip_chain).parameters:
        return subst_mod.mip_chain(rgba, fmt, mips, premultiply_alpha=False)
    out, level = [], rgba
    for m in range(mips):
        if m:
            level = _downsample_straight(level)
        out.append(subst_mod.encode(level, fmt))
    return b"".join(out)


def decide(name, width, height, texture_format, mip_count, filter_mode, source=None, *,
           max_size=VITA_MAX_TEXTURE, lightmap_cap=VITA_MAX_LIGHTMAP, alpha8_cap=VITA_MAX_ALPHA8):
    """Returns (format_name, stored_w, stored_h, mip_count, reason) for one Texture2D."""
    mips_wanted = mip_count > 1

    # Colour-grading LUT strips must stay exact RGBA8.
    if height in LUT_SIDES and width == height * height and texture_format not in (TF_ALPHA8, TF_R8):
        return "RGBA8", width, height, 1, "lut"

    # Alpha8 / R8 (SDF font atlases including 8192x8192 CJK and 4096x4096 Roboto/ComicSans).
    if texture_format in (TF_ALPHA8, TF_R8):
        w, h = fit(width, height, alpha8_cap)
        fmt = "A8" if texture_format == TF_ALPHA8 else "R8"
        why = "alpha8-cap" if (w, h) != (width, height) else None
        return fmt, w, h, _mips(w, h, mips_wanted), why

    # Baked lightmaps: cap to lightmap_cap and preserve DXT5 for RGBM/directional alpha.
    if LIGHTMAP_RE.match(name):
        w, h = fit(width, height, lightmap_cap)
        pw, ph = pot(w, h, lightmap_cap)
        if min(pw, ph) < 4:
            return "RGBA8", w, h, _mips(w, h, mips_wanted), "small"
        why = "lightmap-cap" if (pw, ph) != (width, height) else "lightmap"
        return "DXT5", pw, ph, _mips(pw, ph, mips_wanted), why

    if min(width, height) < 4:
        return "RGBA8", width, height, _mips(width, height, mips_wanted), "small"

    if filter_mode == POINT and width * height <= LOSSLESS_SMALL_POINT_PIXELS:
        return "RGBA8", width, height, _mips(width, height, mips_wanted), "small-point"

    w, h = fit(width, height, max_size)
    pw, ph = pot(w, h, max_size)
    if min(pw, ph) < 4:
        return "RGBA8", w, h, _mips(w, h, mips_wanted), "small"

    if texture_format == TF_BC6H:
        why = "bc6h-vita"
    elif (pw, ph) != (width, height):
        why = "cap" if max(width, height) > max_size else "pot"
    else:
        why = None

    if NORMAL_RE.search(name):
        return "DXT5", pw, ph, _mips(pw, ph, mips_wanted), why or "normal"
    if texture_format == TF_RGB24:
        kind = "opaque"
    else:
        kind = alpha_kind(source) if source is not None else "partial"
    fmt = {"opaque": "DXT1", "binary": "DXT1A", "partial": "DXT5"}[kind]
    return fmt, pw, ph, _mips(pw, ph, mips_wanted), why


def file_sha256(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def _resolve_stream_path(data_dir: Path, stream_rel: str) -> Path:
    base = Path(data_dir)
    name = str(stream_rel).replace("\\", "/").rsplit("/", 1)[-1]
    direct = base / name
    if direct.is_file():
        return direct
    low = name.lower()
    for p in base.iterdir():
        if p.name.lower() == low and p.is_file():
            return p
    return direct


def read_stream(data_dir: Path, tex) -> bytes:
    sd = tex.m_StreamData
    path = _resolve_stream_path(data_dir, sd.path)
    with open(path, "rb") as f:
        f.seek(sd.offset)
        data = f.read(sd.size)
    if len(data) != sd.size:
        raise ValueError(f"{sd.path}: {len(data)} bytes at {sd.offset}, not {sd.size}")
    return data


def texture_bytes(data_dir: Path, tex) -> bytes:
    sd = tex.m_StreamData
    if sd is not None and sd.size:
        return read_stream(data_dir, tex)
    return bytes(tex.image_data or b"")


def decode_rgba(tex, raw: bytes):
    import numpy as np
    from UnityPy.enums import BuildTarget
    from UnityPy.export.Texture2DConverter import parse_image_data

    reader = tex.object_reader
    image = parse_image_data(
        raw, tex.m_Width, tex.m_Height, tex.m_TextureFormat,
        getattr(reader, "version", (0, 0, 0, 0)),
        getattr(reader, "platform", BuildTarget.UnknownPlatform),
        getattr(tex, "m_PlatformBlob", None), True,
    )
    a = np.asarray(image.convert("RGBA"), dtype=np.uint8)
    return np.ascontiguousarray(a[::-1])


def iter_file(job):
    """Streaming worker: decode, resample, and encode a chunk of Texture2Ds one at a time."""
    data_dir, name, only, path_ids, radical_root, max_size, lightmap_cap, alpha8_cap = job
    if radical_root:
        subst_dir = str(Path(radical_root) / "tools" / "texture-subst")
        if subst_dir not in sys.path:
            sys.path.insert(0, subst_dir)
    if str(HERE) not in sys.path:
        sys.path.insert(0, str(HERE))
    import subst as w_subst  # noqa: E402
    import UnityPy  # noqa: E402

    fmt_map = {
        "DXT1": w_subst.DXT1, "DXT1A": w_subst.DXT1A, "DXT5": w_subst.DXT5,
        "RGBA4444": w_subst.RGBA4444, "RGBA8": w_subst.RGBA8, "A8": w_subst.A8, "R8": w_subst.R8,
    }
    env = UnityPy.load(str(Path(data_dir) / name))
    for obj in env.objects:
        if obj.assets_file.name != name or obj.type.name != "Texture2D":
            continue
        if path_ids is not None and obj.path_id not in path_ids:
            continue
        tex = obj.read()
        if only and not re.search(only, tex.m_Name):
            continue
        if tex.m_Width <= 0 or tex.m_Height <= 0 or tex.m_IsReadable:
            continue
        t0 = time.time()
        try:
            raw = texture_bytes(Path(data_dir), tex)
            rgba = decode_rgba(tex, raw)
        except MemoryError:
            raise
        except Exception as e:  # noqa: BLE001
            yield ((name, obj.path_id), None, None, 0, 0, 0, None, {"name": tex.m_Name, "error": str(e)})
            continue
        sha = hashlib.sha256(raw).digest()
        info = w_subst.asset_info(tex, sha)
        fmt, w, h, mips, why = decide(
            tex.m_Name, tex.m_Width, tex.m_Height, int(tex.m_TextureFormat),
            tex.m_MipCount, tex.m_TextureSettings.m_FilterMode, rgba,
            max_size=max_size, lightmap_cap=lightmap_cap, alpha8_cap=alpha8_cap,
        )
        premult = not is_normal_map(tex.m_Name)
        level = resample(
            rgba, w, h,
            point=tex.m_TextureSettings.m_FilterMode == POINT,
            texture_format=int(tex.m_TextureFormat),
            premultiply_alpha=premult,
        )
        texels = encode_mip_chain(w_subst, level, fmt_map[fmt], mips, premultiply_alpha=premult)
        decision = {
            "name": tex.m_Name,
            "logical": [tex.m_Width, tex.m_Height],
            "source_format": int(tex.m_TextureFormat),
            "filter": tex.m_TextureSettings.m_FilterMode,
            "source_bytes": info.data_size,
            "stored": [w, h],
            "format": fmt,
            "mips": mips,
            "why": why,
            "premultiply_alpha": premult,
            "texel_bytes": len(texels),
            "seconds": round(time.time() - t0, 3),
        }
        yield ((name, obj.path_id), info.__dict__, fmt, w, h, mips, texels, decision)
        del rgba, level, raw, texels


def build_file(job):
    """Worker: decode, resample, and encode a chunk of Texture2Ds from one serialized file."""
    return list(iter_file(job))


def plan_jobs(textures, data_dir: Path, only, radical_root: Path | None, max_size, lightmap_cap, alpha8_cap,
              chunk_bytes=64 << 20):
    files = sorted({t["file"] for t in textures if not t["info"]["readable"]})
    weight = {f: 0 for f in files}
    sizes = {}
    for t in textures:
        if t["info"]["readable"]:
            continue
        weight[t["file"]] += t["info"]["data_size"]
        sizes[(t["file"], t["path_id"])] = t["info"]["data_size"]
    rad_str = str(radical_root) if radical_root is not None else ""
    jobs = []
    for f in sorted(files, key=lambda x: -weight[x]):
        ids = sorted(t["path_id"] for t in textures if t["file"] == f and not t["info"]["readable"])
        chunk, size = [], 0
        for pid in ids:
            chunk.append(pid)
            size += sizes[(f, pid)]
            if size > chunk_bytes:
                jobs.append((str(data_dir), f, only, set(chunk), rad_str, max_size, lightmap_cap, alpha8_cap))
                chunk, size = [], 0
        if chunk:
            jobs.append((str(data_dir), f, only, set(chunk), rad_str, max_size, lightmap_cap, alpha8_cap))
    return jobs


def data_files(data_dir: Path):
    file_list = sorted(p for p in data_dir.iterdir() if p.is_file())
    with ThreadPoolExecutor(max_workers=6) as pool:
        digests = list(pool.map(file_sha256, file_list))
    return {p.name.lower(): {"name": p.name, "size": p.stat().st_size, "sha256": d} for p, d in zip(file_list, digests)}


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--game", type=Path, help="folder containing SH_Data (defaults to SUPERHOT_GAME)")
    ap.add_argument("--out", type=Path, default=REPO / "work" / "textures" / "pack")
    ap.add_argument("--max-size", type=int, default=VITA_MAX_TEXTURE)
    ap.add_argument("--lightmap-cap", type=int, default=VITA_MAX_LIGHTMAP)
    ap.add_argument("--alpha8-cap", type=int, default=VITA_MAX_ALPHA8)
    ap.add_argument("--jobs", type=int, default=6)
    ap.add_argument("--only", help="regex filter on texture name (for tests)")
    ap.add_argument("--no-lz4", action="store_true")
    ap.add_argument("--no-compact-streams", action="store_true",
                    help="skip .resS Cubemap compaction and .resource video-tail trimming")
    ap.add_argument("--no-decimate-meshes", action="store_true",
                    help="skip in-place static mesh index-buffer decimation")
    ap.add_argument("--audio-overlay", type=Path,
                    help="stream_audio.py resources.assets copy for compacted resources.assets")
    ap.add_argument("--no-audio-overlay", action="store_true",
                    help="patch stock non-streaming resources.assets during stream compaction")
    a = ap.parse_args(argv)

    if str(REPO) not in sys.path:
        sys.path.insert(0, str(REPO))
    import port  # noqa: E402

    locator = port.locate()
    radical = locator.radical(needs=("pipeline", "texture_subst"), exe=False)
    sys.path.insert(0, str(radical / "tools" / "texture-subst"))
    sys.path.insert(0, str(radical / "tools" / "recovered"))
    import build as rec_build  # noqa: E402
    import pack as packs  # noqa: E402
    import subst  # noqa: E402

    game = (a.game or port.installed_game(locator)).resolve()
    pack_obj = packs.load(port.PACK)
    try:
        checked = rec_build.check_game(game, pack_obj)
    except rec_build.Refused as e:
        sys.exit(str(e))
    build_name = checked.build
    data_dir = game / "SH_Data"
    print(f"build: {build_name}; data {data_dir}", flush=True)

    formats = {
        "DXT1": subst.DXT1, "DXT1A": subst.DXT1A, "DXT5": subst.DXT5,
        "RGBA4444": subst.RGBA4444, "RGBA8": subst.RGBA8, "A8": subst.A8, "R8": subst.R8,
    }

    t0 = time.time()
    inv = subst.inventory(data_dir)
    print(f"inventory: {len(inv['textures'])} textures, {len(inv['streams'])} streamed ranges ({time.time() - t0:.0f} s)",
          flush=True)
    jobs = plan_jobs(inv["textures"], data_dir, a.only, radical, a.max_size, a.lightmap_cap, a.alpha8_cap)

    writer = subst.Writer(build_name, lz4=not a.no_lz4)
    report, errors = [], []
    done = 0
    with ProcessPoolExecutor(max_workers=a.jobs) as pool:
        for results in pool.map(build_file, jobs):
            for key, info, fmt, w, h, mips, texels, decision in results:
                decision.update({"file": key[0], "path_id": key[1]})
                if info is None:
                    errors.append(decision)
                    continue
                asset = subst.AssetInfo(**info)
                writer.add(key[0], key[1], asset, formats[fmt], w, h, mips, texels, approved_readable=False)
                report.append(decision)
            done += 1
            if done % 5 == 0 or done == len(jobs):
                print(f"  {done}/{len(jobs)} jobs, {len(report)} textures ({time.time() - t0:.0f} s)", flush=True)
    if errors:
        for e in errors[:20]:
            print(f"  not decoded: {e['file']} {e['path_id']} {e['name']}: {e['error']}", file=sys.stderr)
    manifest = writer.write(a.out)
    m, digests = subst.verify_pack(manifest)
    skippable = subst.skippable_streams(m, inv)
    files = data_files(data_dir)
    (a.out / subst.REQUIRED_NAME).write_text(digests[manifest.name] + "\n", encoding="ascii", newline="\n")
    stored = sum(s for _, s in m.containers)
    (a.out / "report.json").write_text(json.dumps({"build": build_name, "textures": report, "errors": errors}, indent=0))
    (a.out / "staging.json").write_text(json.dumps({
        "build": build_name,
        "manifest_sha256": digests[manifest.name],
        "streams": skippable,
        "stripped": [],
        "trimmed": [],
        "compacted": [],
        "decimated": [],
        "files": files,
    }, indent=1))
    compact_summary = None
    if not a.no_compact_streams and not a.only and not errors:
        import compact_vita_streams  # noqa: E402

        compact_summary = compact_vita_streams.compact_pack(
            game,
            a.out,
            inv=inv,
            audio_overlay=a.audio_overlay,
            use_audio_overlay=not a.no_audio_overlay,
            radical_root=radical,
        )
    decimate_summary = None
    if not a.no_decimate_meshes and not a.only and not errors:
        import decimate_vita_meshes  # noqa: E402

        decimate_summary = decimate_vita_meshes.decimate_pack(
            game,
            a.out,
            radical_root=radical,
        )
    by = {}
    for r in report:
        by[r["format"]] = by.get(r["format"], 0) + r["texel_bytes"]
    print(f"pack: {len(m.textures)} textures, {stored / 2**20:.1f} MiB stored, "
          f"{sum(r['texel_bytes'] for r in report) / 2**20:.1f} MiB texels "
          f"({', '.join(f'{k} {v / 2**20:.1f}' for k, v in sorted(by.items()))}); "
          f"{len(errors)} errors; {len(skippable)} skippable stream files; {time.time() - t0:.0f} s")
    if compact_summary is not None:
        print(f"streams: compacted {compact_summary['streams_compacted']} .resS "
              f"(saved {compact_summary['ress_bytes_saved'] / 2**20:.1f} MiB), "
              f"trimmed {compact_summary['trimmed_streams']} .resource tail(s) "
              f"(saved {compact_summary['trimmed_bytes_saved'] / 2**20:.1f} MiB)")
    if decimate_summary is not None:
        print(f"meshes: decimated {decimate_summary['submeshes_decimated']} submeshes across "
              f"{decimate_summary['files_patched']} files "
              f"({decimate_summary['tris_before']:,} -> {decimate_summary['tris_after']:,} tris)")
    print(f"manifest SHA-256 {digests[manifest.name]}")
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main())
