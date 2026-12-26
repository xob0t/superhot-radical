"""Sparse in-place byte-patch codec (`RSHP` v1) and archive (`RSHA` v1) for SUPERHOT's browser VPK builder.

SUPERHOT's PS Vita asset pipeline performs four strictly same-size, in-place transformations on 70
Unity `.assets` / `level*` files (`580 MiB` total, including `334 MiB` `resources.assets`):
  1. `tools/stream_audio.py`: sets 36 large `AudioClip.m_LoadType` ints to `2` (Streaming).
  2. `tools/compact_vita_streams.py`: updates 65 `Cubemap.m_StreamData.offset` fields.
  3. `tools/decimate_vita_meshes.py`: writes QEM-simplified triangle index lists (computed by native C++
     `tools/qem_decimate.cpp`) into `m_IndexBuffer`, zeroes trailing bytes, and updates `indexCount`.
  4. `tools/consolidate_vita_static_batches.py`: repacks static-batched submesh indices contiguously and
     disables absorbed `MeshRenderer` components.

`scripts/vita/stage_web.py` encodes the exact diff of those 70 in-place patched files into a single
zlib-compressed `asset-patches.bin` (~8.9 MiB) and encrypts it into `web/base/asset-patches.bin.enc`
under Radical's `base_crypto.py` with the key derived from all 107 pinned Steam `SH_Data/Managed/*.dll`
files. In the browser:
  - `web/builder.py` streams each original `SH_Data` file from `WORKERFS` in 4 MiB chunks while applying
    its `RSHP` patch in O(1) memory, verifying BOTH the input SHA-256 and patched output SHA-256.
  - `web/vpk.js` (`applySparsePatchToBlob`) builds a zero-copy composite `Blob([file.slice(...), ...])`
    so `resources.assets` (334 MiB) and all other patched assets stream straight from disk into
    `SUPERHOT.vpk` without buffering hundreds of megabytes in browser RAM.
"""

import hashlib
import struct
import zlib
from pathlib import Path

PATCH_MAGIC = b"RSHP"
PATCH_VERSION = 1
PATCH_HEADER = struct.Struct("<4sB3xII")  # magic, version, file_size, op_count
OP_HEADER = struct.Struct("<BII")          # op (0=zero, 1=literal), offset, length
OP_ZERO = 0
OP_LITERAL = 1

ARCHIVE_MAGIC = b"RSHA"
ARCHIVE_VERSION = 1
ARCHIVE_HEADER = struct.Struct("<4sB3xI")  # magic, version, count
ENTRY_HEADER = struct.Struct("<HII32s")    # name_len, raw_len, comp_len, raw_sha256

_COALESCE_GAP = 12
_ZERO_SPLIT_MIN = 16


class PatchError(ValueError):
    pass


def encode_patch(orig: bytes, target: bytes) -> bytes:
    """Encodes an in-place `RSHP` v1 patch transforming `orig` into `target` (must have equal length)."""
    import numpy as np

    if len(orig) != len(target):
        raise PatchError(f"in-place patch requires equal sizes ({len(orig)} != {len(target)})")
    file_size = len(orig)
    if file_size >= (1 << 32):
        raise PatchError(f"file size {file_size} exceeds 32-bit RSHP limit")

    a = np.frombuffer(orig, dtype=np.uint8)
    b = np.frombuffer(target, dtype=np.uint8)
    idx = np.flatnonzero(a != b)
    ops: list[tuple[int, int, int | bytes]] = []
    if len(idx) > 0:
        breaks = np.where(np.diff(idx) > _COALESCE_GAP)[0] + 1
        starts = np.concatenate(([idx[0]], idx[breaks]))
        ends = np.concatenate((idx[breaks - 1] + 1, [idx[-1] + 1]))
        zero_run = b"\x00" * _ZERO_SPLIT_MIN
        for st, en in zip(starts.tolist(), ends.tolist()):
            chunk = target[st:en]
            pos = 0
            clen = len(chunk)
            while pos < clen:
                zpos = chunk.find(zero_run, pos)
                if zpos < 0:
                    ops.append((OP_LITERAL, st + pos, chunk[pos:]))
                    break
                if zpos > pos:
                    ops.append((OP_LITERAL, st + pos, chunk[pos:zpos]))
                zend = zpos + _ZERO_SPLIT_MIN
                while zend < clen and chunk[zend] == 0:
                    zend += 1
                ops.append((OP_ZERO, st + zpos, zend - zpos))
                pos = zend

    out = bytearray(PATCH_HEADER.pack(PATCH_MAGIC, PATCH_VERSION, file_size, len(ops)))
    for op in ops:
        if op[0] == OP_ZERO:
            out += OP_HEADER.pack(OP_ZERO, op[1], op[2])
        else:
            lit = op[2]
            out += OP_HEADER.pack(OP_LITERAL, op[1], len(lit))
            out += lit
    return bytes(out)


def encode_sparse_edits(file_size: int, edits: dict[int, bytes] | list[tuple[int, bytes]]) -> bytes:
    """Encodes non-overlapping `{offset: new_bytes}` edits directly into an `RSHP` v1 patch in O(edits) RAM.

    Never reads or allocates the full `file_size` file, so huge serialized files like `resources.assets`
    (334 MiB) can be patched client-side inside 32-bit browser WASM memory.
    """
    if not isinstance(file_size, int) or file_size < 0 or file_size >= (1 << 32):
        raise PatchError(f"invalid file_size {file_size!r} for 32-bit RSHP patch")
    items = list(edits.items()) if isinstance(edits, dict) else list(edits)
    cleaned: list[tuple[int, bytes]] = []
    for off, raw in items:
        if not isinstance(off, int) or off < 0:
            raise PatchError(f"invalid edit offset {off!r}")
        data = bytes(raw)
        if not data:
            continue
        if off + len(data) > file_size:
            raise PatchError(f"edit [{off}, {off + len(data)}) exceeds file_size {file_size}")
        cleaned.append((off, data))
    cleaned.sort(key=lambda kv: kv[0])

    # Validate non-overlapping and merge adjacent spans before zero-run splitting.
    merged: list[tuple[int, bytearray]] = []
    for off, data in cleaned:
        if merged:
            prev_off, prev_buf = merged[-1]
            prev_end = prev_off + len(prev_buf)
            if off < prev_end:
                raise PatchError(f"overlapping sparse edits at offset {off} < {prev_end}")
            if off == prev_end:
                prev_buf.extend(data)
                continue
        merged.append((off, bytearray(data)))

    ops: list[tuple[int, int, int | bytes]] = []
    zero_run = b"\x00" * _ZERO_SPLIT_MIN
    for st, buf in merged:
        chunk = bytes(buf)
        pos = 0
        clen = len(chunk)
        while pos < clen:
            zpos = chunk.find(zero_run, pos)
            if zpos < 0:
                ops.append((OP_LITERAL, st + pos, chunk[pos:]))
                break
            if zpos > pos:
                ops.append((OP_LITERAL, st + pos, chunk[pos:zpos]))
            zend = zpos + _ZERO_SPLIT_MIN
            while zend < clen and chunk[zend] == 0:
                zend += 1
            ops.append((OP_ZERO, st + zpos, zend - zpos))
            pos = zend

    out = bytearray(PATCH_HEADER.pack(PATCH_MAGIC, PATCH_VERSION, file_size, len(ops)))
    for op in ops:
        if op[0] == OP_ZERO:
            out += OP_HEADER.pack(OP_ZERO, op[1], op[2])
        else:
            lit = op[2]
            out += OP_HEADER.pack(OP_LITERAL, op[1], len(lit))
            out += lit
    return bytes(out)


def decode_patch_ops(patch: bytes) -> tuple[int, list[tuple[int, int, int, bytes | None]]]:
    """Validates and decodes an `RSHP` v1 blob into `(file_size, [(op, offset, length, lit_or_None), ...])`."""
    mv = memoryview(patch)
    if len(mv) < PATCH_HEADER.size:
        raise PatchError("truncated RSHP header")
    magic, version, file_size, op_count = PATCH_HEADER.unpack_from(mv, 0)
    if magic != PATCH_MAGIC or version != PATCH_VERSION or bytes(mv[5:8]) != b"\x00\x00\x00":
        raise PatchError(f"invalid RSHP header (magic={magic!r}, version={version})")
    pos = PATCH_HEADER.size
    prev_end = 0
    ops = []
    for i in range(op_count):
        if pos + OP_HEADER.size > len(mv):
            raise PatchError(f"truncated RSHP op {i}")
        op, offset, length = OP_HEADER.unpack_from(mv, pos)
        pos += OP_HEADER.size
        if length <= 0 or offset < prev_end or offset + length > file_size:
            raise PatchError(
                f"invalid RSHP op {i}: offset={offset}, length={length}, prev_end={prev_end}, file_size={file_size}"
            )
        if op == OP_ZERO:
            ops.append((OP_ZERO, offset, length, None))
        elif op == OP_LITERAL:
            if pos + length > len(mv):
                raise PatchError(f"truncated RSHP literal payload for op {i}")
            ops.append((OP_LITERAL, offset, length, bytes(mv[pos:pos + length])))
            pos += length
        else:
            raise PatchError(f"unknown RSHP op code {op} at op {i}")
        prev_end = offset + length
    if pos != len(mv):
        raise PatchError(f"trailing bytes in RSHP blob ({len(mv) - pos} extra)")
    return file_size, ops


def apply_patch_bytes(orig: bytes, patch: bytes) -> bytes:
    """Applies an `RSHP` v1 patch to `orig` in memory and returns the patched bytes."""
    file_size, ops = decode_patch_ops(patch)
    if len(orig) != file_size:
        raise PatchError(f"source size {len(orig)} != RSHP file_size {file_size}")
    out = bytearray(orig)
    for op, offset, length, lit in ops:
        if op == OP_ZERO:
            out[offset:offset + length] = b"\x00" * length
        else:
            out[offset:offset + length] = lit
    return bytes(out)


def verify_and_hash_patched_file(
    src_path: Path,
    patch: bytes,
    *,
    chunk_size: int = 4 << 20,
) -> tuple[int, str, str]:
    """Streams `src_path` in chunks while applying `patch` in O(1) memory.

    Returns `(file_size, source_sha256, patched_sha256)` in a single sequential read.
    """
    file_size, ops = decode_patch_ops(patch)
    path = Path(src_path)
    actual_size = path.stat().st_size
    if actual_size != file_size:
        raise PatchError(f"{path}: size {actual_size} != RSHP file_size {file_size}")

    h_src = hashlib.sha256()
    h_dst = hashlib.sha256()
    zero_buf = bytes(min(chunk_size, 1 << 20))

    def _hash_zeros(h, n: int):
        while n > 0:
            take = min(n, len(zero_buf))
            h.update(zero_buf[:take])
            n -= take

    op_idx = 0
    num_ops = len(ops)
    pos = 0
    with open(path, "rb") as fh:
        while pos < file_size:
            raw = fh.read(min(chunk_size, file_size - pos))
            if not raw:
                raise PatchError(f"{path}: unexpected EOF at {pos} of {file_size}")
            h_src.update(raw)
            chunk_end = pos + len(raw)

            # Advance through any ops overlapping [pos, chunk_end).
            cur = pos
            while op_idx < num_ops:
                op, off, length, lit = ops[op_idx]
                op_end = off + length
                if off >= chunk_end:
                    break
                if off > cur:
                    h_dst.update(raw[cur - pos:off - pos])
                    cur = off
                seg_start = max(cur, off)
                seg_end = min(chunk_end, op_end)
                if seg_end > seg_start:
                    if op == OP_ZERO:
                        _hash_zeros(h_dst, seg_end - seg_start)
                    else:
                        h_dst.update(lit[seg_start - off:seg_end - off])
                    cur = seg_end
                if op_end <= chunk_end:
                    op_idx += 1
                else:
                    break
            if cur < chunk_end:
                h_dst.update(raw[cur - pos:chunk_end - pos])
            pos = chunk_end

    if op_idx != num_ops:
        raise PatchError(f"{path}: {num_ops - op_idx} unconsumed RSHP ops")
    return file_size, h_src.hexdigest(), h_dst.hexdigest()


def pack_patches_archive(patches_by_rel: dict[str, bytes], *, compress_level: int = 9) -> bytes:
    """Packs `{rel_path: rshp_bytes}` into a deterministic zlib-compressed `RSHA` v1 archive."""
    items = sorted(patches_by_rel.items(), key=lambda kv: kv[0].lower())
    out = bytearray(ARCHIVE_HEADER.pack(ARCHIVE_MAGIC, ARCHIVE_VERSION, len(items)))
    seen_lower = set()
    for rel, raw in items:
        if not isinstance(rel, str) or not rel or "\\" in rel or rel.startswith("/"):
            raise PatchError(f"invalid patch archive entry name {rel!r}")
        low = rel.lower()
        if low in seen_lower:
            raise PatchError(f"duplicate patch archive entry {rel!r}")
        seen_lower.add(low)
        # Validate every RSHP blob before packing.
        decode_patch_ops(raw)
        name_bytes = rel.encode("utf-8")
        if len(name_bytes) > 0xFFFF:
            raise PatchError(f"patch entry name too long: {rel!r}")
        comp = zlib.compress(raw, compress_level)
        raw_sha = hashlib.sha256(raw).digest()
        out += ENTRY_HEADER.pack(len(name_bytes), len(raw), len(comp), raw_sha)
        out += name_bytes
        out += comp
    return bytes(out)


def unpack_patches_archive(archive: bytes) -> dict[str, bytes]:
    """Unpacks and verifies an `RSHA` v1 archive into `{rel_path: rshp_bytes}`."""
    mv = memoryview(archive)
    if len(mv) < ARCHIVE_HEADER.size:
        raise PatchError("truncated RSHA header")
    magic, version, count = ARCHIVE_HEADER.unpack_from(mv, 0)
    if magic != ARCHIVE_MAGIC or version != ARCHIVE_VERSION or bytes(mv[5:8]) != b"\x00\x00\x00":
        raise PatchError(f"invalid RSHA header (magic={magic!r}, version={version})")
    pos = ARCHIVE_HEADER.size
    out: dict[str, bytes] = {}
    seen_lower = set()
    for i in range(count):
        if pos + ENTRY_HEADER.size > len(mv):
            raise PatchError(f"truncated RSHA entry header {i}")
        name_len, raw_len, comp_len, raw_sha = ENTRY_HEADER.unpack_from(mv, pos)
        pos += ENTRY_HEADER.size
        if pos + name_len + comp_len > len(mv):
            raise PatchError(f"truncated RSHA entry payload {i}")
        rel = bytes(mv[pos:pos + name_len]).decode("utf-8")
        pos += name_len
        comp = bytes(mv[pos:pos + comp_len])
        pos += comp_len
        low = rel.lower()
        if low in seen_lower:
            raise PatchError(f"duplicate RSHA entry {rel!r}")
        seen_lower.add(low)
        try:
            raw = zlib.decompress(comp)
        except zlib.error as exc:
            raise PatchError(f"RSHA entry {rel!r} failed zlib decompress: {exc}") from None
        if len(raw) != raw_len or hashlib.sha256(raw).digest() != raw_sha:
            raise PatchError(f"RSHA entry {rel!r} failed integrity check")
        decode_patch_ops(raw)
        out[rel] = raw
    if pos != len(mv):
        raise PatchError(f"trailing bytes in RSHA archive ({len(mv) - pos} extra)")
    return out
