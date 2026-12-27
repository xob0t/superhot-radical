"""Compacts PS Vita .resS cubemap streams and trims video tails from .resource files.

SUPERHOT's Unity 2020.3 build serializes 1-2 Cubemap objects (class 89, 0.13 MiB reflection probes
and one 32 MiB glass cubemap in resources.assets.resS) at the tail of 35 .resS files after all
substituted Texture2D payloads, preventing subst.skippable_streams() from omitting ~2.7 GiB of
dead Texture2D bytes. It also stores 10 unplayable VideoClips (60.8 MiB) strictly at the tail of
resources.resource after all 367 AudioClips.

This tool updates an existing texture substitution pack directory (built by
tools/build_vita_textures.py) in place:
- Rule A (.resS Cubemap compaction): for every non-skippable .resS whose non-substituted
  references are exclusively Cubemaps (with at least one substituted Texture2D listed in
  manifest.bin), packs only the kept Cubemap byte ranges back-to-back from offset 0 (16-byte
  aligned) into <pack>/compacted/<file>.resS, and patches only each Cubemap's m_StreamData.offset
  field in-place in <pack>/compacted/<owner>.assets. For resources.assets, the patch composes on
  top of tools/stream_audio.py's verified streaming overlay by default so streaming AudioClips are
  preserved.
- Rule B (.resource video-tail trimming): for any non-skippable, non-compacted stream file whose
  tail holds only VideoClips strictly after all other references (resources.resource), writes a
  truncated copy to <pack>/trimmed/<file> with zero .assets edits.
- Re-reads every patched .assets file with UnityPy to verify:
    (a) every relocated Cubemap's new (offset, size) reads back the exact original SHA-256 bytes,
    (b) every Texture2D object in every patched .assets file is byte-for-byte identical to the
        original SH_Data file, and
    (c) every streaming AudioClip in resources.assets retains m_LoadType == 2 (Streaming).

    python -I tools/compact_vita_streams.py [--game <SUPERHOT folder>]
        [--pack work/textures/pack]
        [--audio-overlay work/audio-overlay/resources.assets | --no-audio-overlay]
"""

import argparse
import hashlib
import io
import json
import os
import struct
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
sys.path.insert(0, str(REPO))
sys.path.insert(0, str(HERE))
try:
    import port  # noqa: E402
except ImportError:  # Pyodide browser runtime only uses library helpers, never CLI main()
    port = None
import stream_audio  # noqa: E402

ALIGN_FLAG = 0x4000
CUBEMAP_ALIGN = 16


def file_sha256(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def _align4(pos: int) -> int:
    return (pos + 3) & ~3


def _align(pos: int, align: int) -> int:
    return (pos + align - 1) & ~(align - 1)


def _walk_typetree_to_stream_offset(blob: bytes, node, pos: int = 0):
    """Walk Unity serialized bytes following `node` until `StreamingInfo m_StreamData.offset`.

    Returns `(new_pos, (offset_pos, offset_size) | None)`.
    """
    children = getattr(node, "m_Children", None) or []
    m_type = getattr(node, "m_Type", "")
    m_name = getattr(node, "m_Name", "")
    meta = getattr(node, "m_MetaFlag", 0)

    if m_name == "m_StreamData" and m_type == "StreamingInfo":
        for child in children:
            c_name = getattr(child, "m_Name", "")
            c_size = getattr(child, "m_ByteSize", -1)
            if c_name == "offset":
                if c_size not in (4, 8):
                    raise ValueError(f"unsupported StreamingInfo.offset byte size: {c_size}")
                return pos, (pos, c_size)
            pos, _ = _walk_typetree_to_stream_offset(blob, child, pos)
        raise ValueError("StreamingInfo node has no 'offset' child")

    if m_type in ("Array", "TypelessData") or (len(children) == 2 and getattr(children[0], "m_Name", "") == "size"
                                                and getattr(children[1], "m_Name", "") == "data"):
        if pos + 4 > len(blob):
            raise ValueError(f"truncated array length at {pos} for {m_type} {m_name}")
        count = struct.unpack_from("<i", blob, pos)[0]
        if count < 0:
            raise ValueError(f"negative array count {count} at {pos} for {m_type} {m_name}")
        pos += 4
        elem = children[1]
        elem_children = getattr(elem, "m_Children", None) or []
        elem_size = getattr(elem, "m_ByteSize", -1)
        if not elem_children and elem_size > 0:
            pos += count * elem_size
        else:
            for _ in range(count):
                pos, found = _walk_typetree_to_stream_offset(blob, elem, pos)
                if found is not None:
                    return pos, found
        if meta & ALIGN_FLAG:
            pos = _align4(pos)
        return pos, None

    if not children:
        bsize = getattr(node, "m_ByteSize", -1)
        if bsize <= 0:
            raise ValueError(f"leaf node {m_type} {m_name} has invalid byte size {bsize}")
        pos += bsize
        if meta & ALIGN_FLAG:
            pos = _align4(pos)
        return pos, None

    for child in children:
        pos, found = _walk_typetree_to_stream_offset(blob, child, pos)
        if found is not None:
            return pos, found
    if meta & ALIGN_FLAG:
        pos = _align4(pos)
    return pos, None


def find_cubemap_stream_offset_field(blob: bytes, sd: dict, node) -> tuple[int, int]:
    """Return `(rel_offset, field_size)` for `Cubemap.m_StreamData.offset` inside `blob`.

    Cross-checks the located bytes against `sd` (`offset`, `size`, `path`) so a mismatched
    typetree can never patch the wrong bytes.
    """
    _, found = _walk_typetree_to_stream_offset(blob, node, 0)
    if found is None:
        raise ValueError("Cubemap typetree did not contain StreamingInfo m_StreamData.offset")
    rel_pos, field_size = found
    fmt = "<Q" if field_size == 8 else "<I"
    path_bytes = sd["path"].encode("utf-8")
    need = rel_pos + field_size + 4 + 4 + len(path_bytes)
    if need > len(blob):
        raise ValueError(f"m_StreamData at {rel_pos} extends past object size {len(blob)}")
    got_off = struct.unpack_from(fmt, blob, rel_pos)[0]
    got_size = struct.unpack_from("<I", blob, rel_pos + field_size)[0]
    got_plen = struct.unpack_from("<I", blob, rel_pos + field_size + 4)[0]
    got_path = blob[rel_pos + field_size + 8:rel_pos + field_size + 8 + got_plen]
    if got_off != int(sd["offset"]) or got_size != int(sd["size"]) or got_path != path_bytes:
        raise ValueError(
            f"m_StreamData mismatch at rel {rel_pos}: "
            f"got ({got_off}, {got_size}, {got_path!r}), "
            f"expected ({sd['offset']}, {sd['size']}, {path_bytes!r})"
        )
    return rel_pos, field_size


def _stream_key(path: str) -> str:
    return path.replace("\\", "/").rsplit("/", 1)[-1].lower()


def _stream_basename(path: str) -> str:
    return path.replace("\\", "/").rsplit("/", 1)[-1]


def plan_compaction(manifest, inv: dict, data_dir: Path, skippable: list[str] | set[str], *, align: int = CUBEMAP_ALIGN):
    """Analyze `inv['streams']` against `manifest` and return `(compact_plan, trim_plan)`.

    - `compact_plan`: list of dicts, one per compactable `.resS`:
      `{stream_name, stream_key, orig_size, new_size, ranges: [(old_off, size, new_off)],
        cubemaps: [{file, path_id, path, old_offset, size, new_offset}]}`
    - `trim_plan`: list of dicts, one per video-tail-trimmable stream (e.g. `resources.resource`):
      `{stream_name, stream_key, orig_size, keep_size, video_min, video_count, non_video_count}`
    """
    data_dir = Path(data_dir)
    skip_set = {s.lower() for s in skippable}
    listed = {(r.file.lower(), r.path_id): r for r in manifest.textures}

    refs = {}
    for s in inv["streams"]:
        refs.setdefault(_stream_key(s["path"]), []).append(s)

    compact_plan = []
    trim_plan = []

    for key, lst in sorted(refs.items()):
        if key in skip_set:
            continue
        basenames = {_stream_basename(s["path"]) for s in lst}
        if len(basenames) != 1:
            raise ValueError(f"stream {key} referenced with inconsistent basenames: {sorted(basenames)}")
        stream_name = next(iter(basenames))
        src_path = data_dir / stream_name
        if not src_path.is_file():
            raise ValueError(f"referenced stream file missing: {src_path}")
        orig_size = src_path.stat().st_size

        substituted = []
        kept = []
        for s in lst:
            r = listed.get((s["file"].lower(), s["path_id"]))
            if (s["class"] == "Texture2D" and r is not None and r.asset.data_kind == 1
                    and r.asset.stream_path == s["path"]
                    and r.asset.data_offset == s["offset"] and r.asset.data_size == s["size"]):
                substituted.append(s)
            else:
                kept.append(s)

        # Rule A: .resS Cubemap compaction (dead substituted Texture2Ds + kept Cubemaps only).
        if substituted and kept and all(s["class"] == "Cubemap" for s in kept):
            kept_sorted = sorted(kept, key=lambda s: (s["offset"], s["size"], s["file"].lower(), s["path_id"]))
            # Verify ranges are valid and non-overlapping (identical ranges are deduplicated).
            seen_ranges = {}
            packed_ranges = []
            prev_end = -1
            cur_off = 0
            for s in kept_sorted:
                off, sz = int(s["offset"]), int(s["size"])
                if off < 0 or sz <= 0 or off + sz > orig_size:
                    raise ValueError(f"{stream_name}: Cubemap {s['file']} {s['path_id']} range ({off}, {sz}) out of bounds ({orig_size})")
                if (off, sz) in seen_ranges:
                    continue
                if off < prev_end:
                    raise ValueError(f"{stream_name}: overlapping Cubemap ranges at offset {off} < {prev_end}")
                new_off = _align(cur_off, align) if cur_off else 0
                seen_ranges[(off, sz)] = new_off
                packed_ranges.append((off, sz, new_off))
                cur_off = new_off + sz
                prev_end = off + sz

            if cur_off < orig_size:
                cubemaps = [
                    {
                        "file": s["file"],
                        "path_id": int(s["path_id"]),
                        "path": s["path"],
                        "old_offset": int(s["offset"]),
                        "size": int(s["size"]),
                        "new_offset": seen_ranges[(int(s["offset"]), int(s["size"]))],
                    }
                    for s in kept_sorted
                ]
                compact_plan.append({
                    "stream_name": stream_name,
                    "stream_key": key,
                    "orig_size": orig_size,
                    "new_size": cur_off,
                    "substituted_count": len(substituted),
                    "ranges": packed_ranges,
                    "cubemaps": cubemaps,
                })
                continue

        # Rule B: video-tail trimming (all VideoClips strictly after every non-VideoClip).
        non_video = [s for s in lst if s["class"] != "VideoClip"]
        videos = [s for s in lst if s["class"] == "VideoClip"]
        if non_video and videos:
            non_video_end = max(int(s["offset"]) + int(s["size"]) for s in non_video)
            video_min = min(int(s["offset"]) for s in videos)
            video_max = max(int(s["offset"]) + int(s["size"]) for s in videos)
            if video_max > orig_size or non_video_end > orig_size:
                raise ValueError(f"{stream_name}: stream range exceeds file size {orig_size}")
            if video_min >= non_video_end and non_video_end < orig_size:
                trim_plan.append({
                    "stream_name": stream_name,
                    "stream_key": key,
                    "orig_size": orig_size,
                    "keep_size": non_video_end,
                    "video_min": video_min,
                    "video_count": len(videos),
                    "non_video_count": len(non_video),
                })

    return compact_plan, trim_plan


def _typetree_node_for(obj):
    st = getattr(obj, "serialized_type", None)
    node = getattr(st, "node", None) if st is not None else None
    if node is not None:
        return node
    from UnityPy.helpers import Tpk

    return Tpk.get_typetree_node(obj.type.value, obj.version)


def write_compacted_stream(src_stream: Path, dst_stream: Path, ranges: list[tuple[int, int, int]]) -> dict[tuple[int, int], str]:
    """Pack `ranges` `[(old_off, size, new_off)]` from `src_stream` into `dst_stream`.

    Returns `{(old_off, size): sha256_hex}` of every copied slice for downstream verification.
    """
    digests = {}
    dst_stream.parent.mkdir(parents=True, exist_ok=True)
    pos = 0
    with open(src_stream, "rb") as fin, open(dst_stream, "wb") as fout:
        for old_off, size, new_off in ranges:
            if new_off < pos:
                raise ValueError(f"non-monotonic compacted offset {new_off} < {pos}")
            if new_off > pos:
                fout.write(b"\0" * (new_off - pos))
                pos = new_off
            fin.seek(old_off)
            chunk = fin.read(size)
            if len(chunk) != size:
                raise ValueError(f"{src_stream}: short read {len(chunk)} != {size} at {old_off}")
            digests[(old_off, size)] = hashlib.sha256(chunk).hexdigest()
            fout.write(chunk)
            pos += size
    return digests


def compute_cubemap_sparse_edits(src_assets: Path, cubemaps: list[dict]) -> dict[int, bytes]:
    """Compute exact `{abs_offset: new_offset_bytes}` sparse edits for `Cubemap.m_StreamData.offset`.

    Reads only each target Cubemap object's bytes from `src_assets` (never buffering `resources.assets`).
    """
    import UnityPy

    wanted = {int(c["path_id"]): c for c in cubemaps}
    if not wanted:
        return {}
    env = UnityPy.load(str(src_assets))
    if env.file.header.endian != "<":
        raise ValueError(f"{src_assets}: expected little-endian serialized file, got {env.file.header.endian!r}")

    edits: dict[int, bytes] = {}
    found_ids = set()
    with open(src_assets, "rb") as fh:
        for obj in env.file.objects.values():
            if obj.path_id not in wanted:
                continue
            if obj.type.name != "Cubemap":
                raise ValueError(f"{src_assets} pid={obj.path_id}: expected Cubemap, got {obj.type.name}")
            c = wanted[obj.path_id]
            d = obj.parse_as_dict()
            sd = d.get("m_StreamData")
            if not isinstance(sd, dict):
                raise ValueError(f"{src_assets} pid={obj.path_id}: Cubemap missing m_StreamData")
            if int(sd["offset"]) != c["old_offset"] or int(sd["size"]) != c["size"] or sd["path"] != c["path"]:
                raise ValueError(f"{src_assets} pid={obj.path_id}: m_StreamData {sd} != planned {c}")
            fh.seek(obj.byte_start)
            blob = fh.read(obj.byte_size)
            node = _typetree_node_for(obj)
            rel_pos, field_size = find_cubemap_stream_offset_field(blob, sd, node)
            abs_pos = obj.byte_start + rel_pos
            fmt = "<Q" if field_size == 8 else "<I"
            if field_size == 4 and c["new_offset"] >= (1 << 32):
                raise ValueError(f"{src_assets} pid={obj.path_id}: new offset {c['new_offset']} exceeds uint32")
            edits[abs_pos] = struct.pack(fmt, c["new_offset"])
            found_ids.add(obj.path_id)

    missing = sorted(set(wanted) - found_ids)
    if missing:
        raise ValueError(f"{src_assets}: planned Cubemap path_ids not found: {missing}")
    return edits


def patch_assets_cubemaps(src_assets: Path, cubemaps: list[dict], *, orig_assets: Path | None = None,
                          verify_audio_overlay: bool = False) -> bytes:
    """Patch only `Cubemap.m_StreamData.offset` fields in `src_assets` and verify thoroughly.

    - `cubemaps`: list of `{path_id, path, old_offset, size, new_offset}` belonging to `src_assets`.
    - `orig_assets`: untouched SH_Data file (defaults to `src_assets`; differs for `resources.assets`
      when `src_assets` is `stream_audio.py`'s audio overlay).
    - Verifies:
      1. Exact file size preserved and ONLY the Cubemap `m_StreamData.offset` byte spans differ
         from `src_assets`.
      2. Re-reading the patched bytes with UnityPy returns the exact new `(offset, size, path)`
         for every patched Cubemap.
      3. Every `Texture2D` object's raw bytes are byte-for-byte identical to `orig_assets`.
      4. When `verify_audio_overlay` is True, every `AudioClip` selected by
         `stream_audio.stream_offsets` on `orig_assets` has `m_LoadType == 2` in the patched file,
         and zero unstreamed >1 MiB clips remain.
    """
    import UnityPy

    orig_path = Path(orig_assets) if orig_assets is not None else Path(src_assets)
    src_bytes = Path(src_assets).read_bytes()
    orig_bytes = src_bytes if orig_path == Path(src_assets) else orig_path.read_bytes()
    if len(src_bytes) != len(orig_bytes):
        raise ValueError(f"{src_assets}: size {len(src_bytes)} != original {len(orig_bytes)}")

    wanted = {int(c["path_id"]): c for c in cubemaps}
    out = bytearray(src_bytes)
    patched_spans = []

    env = UnityPy.load(io.BytesIO(src_bytes))
    if env.file.header.endian != "<":
        raise ValueError(f"{src_assets}: expected little-endian serialized file, got {env.file.header.endian!r}")

    found_ids = set()
    for obj in env.file.objects.values():
        if obj.path_id not in wanted:
            continue
        if obj.type.name != "Cubemap":
            raise ValueError(f"{src_assets} pid={obj.path_id}: expected Cubemap, got {obj.type.name}")
        c = wanted[obj.path_id]
        d = obj.parse_as_dict()
        sd = d.get("m_StreamData")
        if not isinstance(sd, dict):
            raise ValueError(f"{src_assets} pid={obj.path_id}: Cubemap missing m_StreamData")
        if (int(sd["offset"]) != c["old_offset"] or int(sd["size"]) != c["size"] or sd["path"] != c["path"]):
            raise ValueError(f"{src_assets} pid={obj.path_id}: m_StreamData {sd} != planned {c}")
        blob = src_bytes[obj.byte_start:obj.byte_start + obj.byte_size]
        node = _typetree_node_for(obj)
        rel_pos, field_size = find_cubemap_stream_offset_field(blob, sd, node)
        abs_pos = obj.byte_start + rel_pos
        fmt = "<Q" if field_size == 8 else "<I"
        if field_size == 4 and c["new_offset"] >= (1 << 32):
            raise ValueError(f"{src_assets} pid={obj.path_id}: new offset {c['new_offset']} exceeds uint32")
        struct.pack_into(fmt, out, abs_pos, c["new_offset"])
        patched_spans.append((abs_pos, abs_pos + field_size))
        found_ids.add(obj.path_id)

    missing = sorted(set(wanted) - found_ids)
    if missing:
        raise ValueError(f"{src_assets}: planned Cubemap path_ids not found: {missing}")

    # Verification 1: ONLY the recorded Cubemap m_StreamData.offset spans may differ from src_bytes.
    if len(out) != len(src_bytes):
        raise ValueError(f"{src_assets}: patched size changed ({len(out)} != {len(src_bytes)})")
    patched_spans.sort()
    cursor = 0
    for start, end in patched_spans:
        if out[cursor:start] != src_bytes[cursor:start]:
            raise ValueError(f"{src_assets}: unexpected byte diff outside Cubemap offset spans before {start}")
        cursor = end
    if out[cursor:] != src_bytes[cursor:]:
        raise ValueError(f"{src_assets}: unexpected byte diff outside Cubemap offset spans after {cursor}")

    # Verification 2 & 3: re-read patched bytes with UnityPy; verify Cubemaps and all Texture2Ds.
    out_bytes = bytes(out)
    env_check = UnityPy.load(io.BytesIO(out_bytes))
    checked_cubemaps = set()
    for obj in env_check.file.objects.values():
        if obj.type.name == "Texture2D":
            s, e = obj.byte_start, obj.byte_start + obj.byte_size
            if out_bytes[s:e] != orig_bytes[s:e]:
                raise ValueError(f"{src_assets} Texture2D pid={obj.path_id}: bytes differ from original")
        elif obj.path_id in wanted:
            c = wanted[obj.path_id]
            sd = obj.parse_as_dict()["m_StreamData"]
            if int(sd["offset"]) != c["new_offset"] or int(sd["size"]) != c["size"] or sd["path"] != c["path"]:
                raise ValueError(f"{src_assets} Cubemap pid={obj.path_id}: re-read {sd} != expected {c}")
            checked_cubemaps.add(obj.path_id)
    if checked_cubemaps != set(wanted):
        raise ValueError(f"{src_assets}: re-read missed Cubemaps {sorted(set(wanted) - checked_cubemaps)}")

    # Verification 4: if built on top of stream_audio overlay, confirm all AudioClip streaming flags survived.
    if verify_audio_overlay:
        env_orig = UnityPy.load(io.BytesIO(orig_bytes))
        orig_stream_ids = set()
        for obj in env_orig.file.objects.values():
            if obj.type.name != "AudioClip":
                continue
            clip = obj.read_typetree()
            res = clip["m_Resource"]
            if (res["m_Source"] == "resources.resource" and res["m_Size"] > (1 << 20)
                    and clip["m_LoadType"] in (0, 1)):
                orig_stream_ids.add(obj.path_id)
        if not orig_stream_ids:
            raise ValueError(f"{src_assets}: expected streaming AudioClips in original resources.assets")
        remaining = list(stream_audio.stream_offsets(env_check.file.objects.values()))
        if remaining:
            raise ValueError(f"{src_assets}: {len(remaining)} large AudioClips lost streaming m_LoadType == 2")
        for obj in env_check.file.objects.values():
            if obj.path_id in orig_stream_ids:
                clip = obj.read_typetree()
                if clip["m_LoadType"] != 2:
                    raise ValueError(f"{src_assets} AudioClip pid={obj.path_id}: m_LoadType={clip['m_LoadType']}, expected 2")

    return out_bytes


def verify_compacted_cubemaps(compacted_assets: Path, compacted_streams: dict[str, Path],
                              expected_cubemaps: list[dict], orig_digests: dict[tuple[str, int, int], str]):
    """Re-read `compacted_assets` with UnityPy and verify every Cubemap reads back exact original bytes."""
    import UnityPy

    wanted = {int(c["path_id"]): c for c in expected_cubemaps}
    env = UnityPy.load(str(compacted_assets))
    seen = set()
    for obj in env.file.objects.values():
        if obj.path_id not in wanted:
            continue
        c = wanted[obj.path_id]
        sd = obj.parse_as_dict()["m_StreamData"]
        skey = _stream_key(sd["path"])
        off, sz = int(sd["offset"]), int(sd["size"])
        if off != c["new_offset"] or sz != c["size"] or sd["path"] != c["path"]:
            raise ValueError(f"{compacted_assets} pid={obj.path_id}: verified m_StreamData {sd} != {c}")
        stream_file = compacted_streams[skey]
        with open(stream_file, "rb") as fh:
            fh.seek(off)
            got = fh.read(sz)
        if len(got) != sz:
            raise ValueError(f"{stream_file}: short read {len(got)} != {sz} for pid={obj.path_id}")
        got_sha = hashlib.sha256(got).hexdigest()
        want_sha = orig_digests[(skey, c["old_offset"], c["size"])]
        if got_sha != want_sha:
            raise ValueError(f"{compacted_assets} pid={obj.path_id}: compacted bytes SHA {got_sha} != original {want_sha}")
        seen.add(obj.path_id)
    if seen != set(wanted):
        raise ValueError(f"{compacted_assets}: verification missed Cubemaps {sorted(set(wanted) - seen)}")


def write_trimmed_stream(src_stream: Path, dst_stream: Path, keep_size: int) -> tuple[int, str, int, str]:
    """Copy the exact prefix `[0, keep_size)` from `src_stream` to `dst_stream` and verify hashes.

    Returns `(orig_size, orig_sha256, keep_size, trimmed_sha256)`.
    """
    dst_stream.parent.mkdir(parents=True, exist_ok=True)
    orig_size = src_stream.stat().st_size
    if not (0 < keep_size < orig_size):
        raise ValueError(f"{src_stream}: invalid trim size {keep_size} for file of {orig_size} bytes")
    h_orig = hashlib.sha256()
    h_trim = hashlib.sha256()
    written = 0
    with open(src_stream, "rb") as fin, open(dst_stream, "wb") as fout:
        while True:
            chunk = fin.read(1 << 20)
            if not chunk:
                break
            h_orig.update(chunk)
            if written < keep_size:
                take = chunk[:keep_size - written]
                fout.write(take)
                h_trim.update(take)
                written += len(take)
    if written != keep_size or dst_stream.stat().st_size != keep_size:
        raise ValueError(f"{dst_stream}: trimmed size {written} != expected {keep_size}")
    trim_sha = h_trim.hexdigest()
    # Re-read dst_stream to prove on-disk bytes match the exact prefix hash.
    if file_sha256(dst_stream) != trim_sha:
        raise ValueError(f"{dst_stream}: on-disk trimmed copy failed SHA-256 verification")
    return orig_size, h_orig.hexdigest(), keep_size, trim_sha


def _clear_dir(path: Path):
    if path.exists():
        for child in path.iterdir():
            if child.is_file() or child.is_symlink():
                child.unlink()


def compact_pack(game: Path, pack_dir: Path, *, inv: dict | None = None,
                 audio_overlay: Path | None = None, use_audio_overlay: bool = True,
                 radical_root: Path | None = None):
    """Compact Cubemap `.resS` streams and trim `.resource` video tails for an existing texture pack.

    Writes `<pack_dir>/compacted/`, `<pack_dir>/trimmed/`, and atomically updates
    `<pack_dir>/staging.json`. Returns the `stream_compact` summary dict.
    """
    game = Path(game).resolve()
    data_dir = game / "SH_Data"
    pack_dir = Path(pack_dir).resolve()

    if radical_root is None:
        locator = port.locate()
        radical_root = locator.radical(needs=("pipeline", "texture_subst"), exe=False)
    subst_dir = str(Path(radical_root) / "tools" / "texture-subst")
    if subst_dir not in sys.path:
        sys.path.insert(0, subst_dir)
    import subst  # noqa: E402

    staging_path = pack_dir / "staging.json"
    staging = json.loads(staging_path.read_text(encoding="utf-8"))
    manifest, digests = subst.verify_pack(pack_dir / "manifest.bin")
    if staging.get("manifest_sha256") != digests["manifest.bin"]:
        raise ValueError("staging.json manifest_sha256 does not match manifest.bin")

    # Verify top-level SH_Data files match what the texture pack was built from.
    recorded = staging["files"]
    top = {p.name.lower(): p for p in sorted(data_dir.iterdir()) if p.is_file()}
    other = sorted(set(top) ^ set(recorded))
    if other:
        raise ValueError(f"SH_Data files differ from staging.json ({', '.join(other[:5])})")
    with ThreadPoolExecutor(max_workers=6) as pool:
        digests_now = dict(zip(top, pool.map(file_sha256, top.values())))
    changed = sorted(k for k, p in top.items()
                     if p.stat().st_size != recorded[k]["size"] or digests_now[k] != recorded[k]["sha256"])
    if changed:
        raise ValueError(f"SH_Data files changed since pack build: {', '.join(changed[:5])}")

    if inv is None:
        inv = subst.inventory(data_dir)
    skippable = subst.skippable_streams(manifest, inv)
    compact_plan, trim_plan = plan_compaction(manifest, inv, data_dir, skippable)

    # Prepare audio overlay if needed for resources.assets.
    overlay_path = None
    want_ovl_sha = None
    if use_audio_overlay:
        res_rec = recorded.get("resources.assets")
        if res_rec is None or res_rec["sha256"] not in stream_audio.known_overlays():
            got_res = res_rec["sha256"] if res_rec is not None else None
            raise ValueError(
                f"SH_Data/resources.assets has unrecognized SHA-256 {got_res!r}: cannot verify audio overlay"
            )
        want_ovl_sha = stream_audio.expected_overlay_sha(res_rec["sha256"])
        overlay_path = Path(audio_overlay) if audio_overlay is not None else (stream_audio.OVERLAY / "resources.assets")
        if not overlay_path.is_file():
            stream_audio.build(game)
        overlay_path = overlay_path.resolve(strict=True)
        got_ovl = file_sha256(overlay_path)
        if got_ovl != want_ovl_sha:
            raise ValueError(
                f"audio overlay {overlay_path} has SHA-256 {got_ovl}, expected {want_ovl_sha}: "
                "run tools/stream_audio.py again"
            )

    compacted_dir = pack_dir / "compacted"
    trimmed_dir = pack_dir / "trimmed"
    compacted_dir.mkdir(parents=True, exist_ok=True)
    trimmed_dir.mkdir(parents=True, exist_ok=True)
    _clear_dir(compacted_dir)
    _clear_dir(trimmed_dir)

    compacted_entries = []
    compacted_stream_paths = {}
    orig_slice_digests = {}
    cubemaps_by_assets = {}
    streams_by_assets = {}

    for item in compact_plan:
        sname = item["stream_name"]
        skey = item["stream_key"]
        src_stream = data_dir / sname
        dst_stream = compacted_dir / sname
        slice_digests = write_compacted_stream(src_stream, dst_stream, item["ranges"])
        for (old_off, sz), dig in slice_digests.items():
            orig_slice_digests[(skey, old_off, sz)] = dig
        compacted_stream_paths[skey] = dst_stream
        compacted_entries.append({
            "name": sname,
            "kind": "stream",
            "size": recorded[skey]["size"],
            "sha256": recorded[skey]["sha256"],
            "compacted_size": dst_stream.stat().st_size,
            "compacted_sha256": file_sha256(dst_stream),
            "cubemaps": len(item["cubemaps"]),
        })
        for c in item["cubemaps"]:
            cubemaps_by_assets.setdefault(c["file"], []).append(c)
            streams_by_assets.setdefault(c["file"], set()).add(sname)

    for assets_name, cm_list in sorted(cubemaps_by_assets.items(), key=lambda kv: kv[0].lower()):
        akey = assets_name.lower()
        orig_assets = data_dir / assets_name
        is_resources = (akey == "resources.assets")
        src_assets = overlay_path if (is_resources and overlay_path is not None) else orig_assets
        patched_bytes = patch_assets_cubemaps(
            src_assets,
            cm_list,
            orig_assets=orig_assets,
            verify_audio_overlay=(is_resources and overlay_path is not None),
        )
        dst_assets = compacted_dir / assets_name
        dst_assets.write_bytes(patched_bytes)
        verify_compacted_cubemaps(dst_assets, compacted_stream_paths, cm_list, orig_slice_digests)
        entry = {
            "name": assets_name,
            "kind": "assets",
            "size": recorded[akey]["size"],
            "sha256": recorded[akey]["sha256"],
            "compacted_size": len(patched_bytes),
            "compacted_sha256": hashlib.sha256(patched_bytes).hexdigest(),
            "cubemaps": len(cm_list),
            "streams": sorted(streams_by_assets[assets_name]),
        }
        if is_resources:
            entry["audio_overlay_sha256"] = want_ovl_sha if overlay_path is not None else None
        compacted_entries.append(entry)

    compacted_entries.sort(key=lambda e: e["name"].lower())

    trimmed_entries = []
    for item in trim_plan:
        sname = item["stream_name"]
        skey = item["stream_key"]
        src_stream = data_dir / sname
        dst_stream = trimmed_dir / sname
        orig_sz, orig_sha, keep_sz, trim_sha = write_trimmed_stream(src_stream, dst_stream, item["keep_size"])
        if orig_sz != recorded[skey]["size"] or orig_sha != recorded[skey]["sha256"]:
            raise ValueError(f"{sname}: changed during trim")
        trimmed_entries.append({
            "name": sname,
            "size": orig_sz,
            "sha256": orig_sha,
            "stripped_size": keep_sz,
            "stripped_sha256": trim_sha,
        })

    ress_before = sum(item["orig_size"] for item in compact_plan)
    ress_after = sum(item["new_size"] for item in compact_plan)
    trimmed_saved = sum(item["orig_size"] - item["keep_size"] for item in trim_plan)
    summary = {
        "streams_compacted": len(compact_plan),
        "assets_patched": len(cubemaps_by_assets),
        "cubemaps_relocated": sum(len(item["cubemaps"]) for item in compact_plan),
        "ress_bytes_before": ress_before,
        "ress_bytes_after": ress_after,
        "ress_bytes_saved": ress_before - ress_after,
        "trimmed_streams": len(trim_plan),
        "trimmed_bytes_saved": trimmed_saved,
        "audio_overlay": bool(overlay_path is not None),
    }

    staging["streams"] = skippable
    staging["trimmed"] = trimmed_entries
    staging["compacted"] = compacted_entries
    staging["stream_compact"] = summary
    tmp_staging = staging_path.with_suffix(".json.tmp")
    tmp_staging.write_text(json.dumps(staging, indent=1), encoding="utf-8")
    os.replace(tmp_staging, staging_path)
    return summary


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--game", type=Path, help="folder containing SH_Data (defaults to SUPERHOT_GAME)")
    ap.add_argument("--pack", type=Path, default=REPO / "work" / "textures" / "pack",
                    help="texture substitution pack directory to compact (default: work/textures/pack)")
    ap.add_argument("--audio-overlay", type=Path, default=stream_audio.OVERLAY / "resources.assets",
                    help="stream_audio.py resources.assets copy to compose under resources.assets Cubemap patch")
    ap.add_argument("--no-audio-overlay", action="store_true",
                    help="patch stock non-streaming resources.assets instead of stream_audio.py's overlay")
    a = ap.parse_args(argv)

    locator = port.locate()
    radical = locator.radical(needs=("pipeline", "texture_subst"), exe=False)
    sys.path.insert(0, str(radical / "tools" / "recovered"))
    import build as rec_build  # noqa: E402
    import pack as packs  # noqa: E402

    game = (a.game or port.installed_game(locator)).resolve()
    pack_obj = packs.load(port.PACK)
    try:
        checked = rec_build.check_game(game, pack_obj)
    except rec_build.Refused as e:
        sys.exit(str(e))
    print(f"build: {checked.build}; pack {a.pack}", flush=True)

    t0 = time.time()
    try:
        summary = compact_pack(
            game,
            a.pack,
            audio_overlay=a.audio_overlay,
            use_audio_overlay=not a.no_audio_overlay,
            radical_root=radical,
        )
    except (ValueError, OSError) as e:
        sys.exit(f"compact_vita_streams.py: {e}")

    print(
        f"compacted {summary['streams_compacted']} .resS streams "
        f"({summary['ress_bytes_before'] / 2**20:.1f} -> {summary['ress_bytes_after'] / 2**20:.1f} MiB, "
        f"saved {summary['ress_bytes_saved'] / 2**20:.1f} MiB; "
        f"{summary['cubemaps_relocated']} Cubemaps across {summary['assets_patched']} .assets; "
        f"audio_overlay={summary['audio_overlay']}), "
        f"trimmed {summary['trimmed_streams']} .resource tail(s) "
        f"(saved {summary['trimmed_bytes_saved'] / 2**20:.1f} MiB) in {time.time() - t0:.1f} s"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
