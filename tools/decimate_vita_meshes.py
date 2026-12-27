"""In-place build-time static mesh index-buffer decimator for PS Vita.

Simplifies dense static non-collider submeshes (>= --min-tris triangles, default
250) in SUPERHOT's serialized Unity assets WITHOUT modifying m_VertexData or
any .resS stream file:
- Every vertex keeps its exact original position, normal, tangent, UV0, and
  baked lightmap UV1.
- Each simplified submesh writes a shorter triangle index list referencing the
  exact same vertex indices in-place into its original slice of m_IndexBuffer
  (zero-padding trailing unused bytes) and updates only its 4-byte
  m_SubMeshes[si].indexCount field. File byte sizes and object offsets remain
  100% unchanged.
- Safety exclusions (enforced across all SH_Data serialized files):
  1. Never decimate any Mesh referenced by ANY MeshCollider (PhysX collisions
     remain bit-identical to Unity).
  2. Never decimate skinned meshes (m_BindPose non-empty or referenced by
     SkinnedMeshRenderer), particle meshes (ParticleSystemRenderer), compressed
     meshes (m_MeshCompression != 0), meshes with blendshapes or baked
     collision data, or non-triangle submeshes (topology != 0).
  3. Readable meshes (m_IsReadable == True) are excluded by default EXCEPT for
     verified static scene-only decorative props (referenced exclusively by
     MeshFilter+MeshRenderer in level* scenes with zero Rigidbody/Animator/
     Joint/Collider components and only verified read-only/transform-only
     MonoBehaviours across the entire Transform ancestor chain — never weapons,
     pickups, throwables, fracturable chunks, wires, ProBuilder objects, or
     resources.assets prefabs).
  4. Preserves open geometric borders, baked lightmap UV1 charts/seams, sharp
     normal creases, and (on non-fragmented meshes) UV0 texture seams.
- Composes cleanly with tools/compact_vita_streams.py and scripts/vita/stage_data.py:
  if a file already has a compacted .assets overlay in <pack>/compacted/, mesh
  decimation patches on top of that compacted copy and records its base SHA-256
  in staging.json.

    python -I tools/decimate_vita_meshes.py [--game <SUPERHOT folder>]
        [--pack work/textures/pack | --out work/decimated]
        [--min-tris 250] [--target-tris 150] [--target-cap 1800]
        [--min-ratio 0.12] [--max-error 0.015] [--lock-border]
"""

import argparse
import hashlib
import io
import json
import math
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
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

ALIGN_FLAG = 0x4000
DECIMATION_VERSION = 2
QEM_MAGIC = 0x4D455152
QEM_VERSION = 1
FLAG_HAS_NORMAL = 1 << 0
FLAG_HAS_UV0 = 1 << 1
FLAG_HAS_UV1 = 1 << 2
FLAG_LOCK_BORDER = 1 << 3
FLAG_WORLD_SPACE = 1 << 4

DEFAULT_MIN_TRIS = 250
DEFAULT_TARGET_TRIS = 150
DEFAULT_TARGET_CAP = 1800
DEFAULT_MIN_RATIO = 0.12
DEFAULT_MAX_ERROR = 0.015

# Repeated high-instance static prop decimation thresholds: catches repeated
# corridor walls, lamps, and monitor casings (e.g. 55x 232-tri server walls,
# 22x 146-tri fluorescent lamps) that fall below DEFAULT_MIN_TRIS individually
# yet contribute thousands of scene triangles collectively.
DEFAULT_REPEATED_MIN_TRIS = 120
DEFAULT_REPEATED_MIN_INSTANCES = 8
DEFAULT_REPEATED_MIN_TOTAL_TRIS = 1500
DEFAULT_REPEATED_TARGET_FLOOR = 40
_CLONE_SUFFIX_RE = re.compile(r"\s*\(\d+\)\s*$")

# Hard post-decimation geometry quality guards (always enforced in Python).
# Any decimated submesh whose total triangle surface area ratio falls outside
# [MIN_AREA_RATIO, MAX_AREA_RATIO] is rejected. Edge growth is guarded relative
# to the original submesh AABB diagonal so clean planar/grid/cable collapses
# (e.g. biurowiec-mini-01 flat facades, muscle-cable-00/01, Cube_002) succeed
# while genuine chord explosions (out-of-AABB jumps, >10x edge blowups across
# >35% of diagonal, or >15% area-inflating chords spanning >30% of diagonal)
# are rejected so the original submesh stays intact.
MIN_AREA_RATIO = 0.80
MAX_AREA_RATIO = 1.25
MAX_EDGE_RATIO = 10.0
MAX_EDGE_DIAG_RATIO = 0.35
MAX_CHORD_EDGE_RATIO = 1.50
MAX_CHORD_AREA_RATIO = 1.15
MAX_CHORD_DIAG_RATIO = 0.30

# Components on a GameObject or any Transform ancestor that disqualify a
# readable (m_IsReadable == True) mesh from static-prop decimation.
DYNAMIC_ANCESTOR_COMPONENTS = frozenset({
    "Rigidbody",
    "Animator",
    "Animation",
    "CharacterController",
    "ConfigurableJoint",
    "FixedJoint",
    "HingeJoint",
    "SpringJoint",
    "MeshCollider",
    "SkinnedMeshRenderer",
})

# Verified SUPERHOT MonoBehaviours that NEVER read or mutate Mesh geometry
# (only transform/rotate/tint/screen/replay-reference decorative props).
# Any other MonoBehaviour (e.g. FracturedObject, ShardsChunk, ThrowableItem,
# ExploderObject, Wire, pb_Object, ConcreteCrystalController, TerminalActivator,
# weapons, pickups, or unresolved scripts) fails closed and excludes readable meshes.
SAFE_STATIC_READABLE_SCRIPTS = frozenset({
    "FogOverrider",
    "MonitorScreenController",
    "MonitorScreenDistributor",
    "ObjectRotator",
    "ObjectSinner",
    "ObjectTransformer",
    "PiotrThis",
    "RendererWrapper",
})

# MonoBehaviours whose meshes — including static-batched submeshes inside
# Combined Mesh (root: scene) — must never be decimated (thin spline cables /
# procedural wires whose extreme aspect ratios produce chord explosions).
EXCLUDED_SUBMESH_SCRIPTS = frozenset({
    "Wire",
    "WirePathPointList",
    "WirePathControlPoint",
})

# GameObject name pattern matching Wire cable instances even when script
# references are absent or resolved differently.
WIRE_NAME_RE = re.compile(r"(?:^|[^a-z])wires?(?![a-z])", re.IGNORECASE)

QEM_SOURCE = HERE / "qem_decimate.cpp"

# Unity 2019+ VertexAttributeFormat -> (numpy_dtype_str, bytes_per_component, norm_divisor_or_None)
_ATTRIB_FORMATS = {
    0: ("<f4", 4, None),      # Float32
    1: ("<f2", 2, None),      # Float16
    2: ("<u1", 1, 255.0),     # UNorm8
    3: ("<i1", 1, 127.0),     # SNorm8
    4: ("<u2", 2, 65535.0),   # UNorm16
    5: ("<i2", 2, 32767.0),   # SNorm16
    6: ("<u1", 1, None),      # UInt8
    7: ("<i1", 1, None),      # SInt8
    8: ("<u2", 2, None),      # UInt16
    9: ("<i2", 2, None),      # SInt16
    10: ("<u4", 4, None),     # UInt32
    11: ("<i4", 4, None),     # SInt32
}

_SKIP_SUFFIXES = frozenset({
    ".ress", ".resource", ".info", ".config", ".json", ".txt", ".dll", ".xml", ".dat", ".bin", ".pdb",
})


def file_sha256(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def decimation_rules_digest() -> str:
    """Stable SHA-256 of decimation rules/defaults so stale decimated packs invalidate."""
    qem_sha = file_sha256(QEM_SOURCE) if QEM_SOURCE.is_file() else ""
    payload = {
        "version": DECIMATION_VERSION,
        "qem_source_sha256": qem_sha,
        "min_tris": DEFAULT_MIN_TRIS,
        "target_tris": DEFAULT_TARGET_TRIS,
        "target_cap": DEFAULT_TARGET_CAP,
        "min_ratio": DEFAULT_MIN_RATIO,
        "max_error": DEFAULT_MAX_ERROR,
        "repeated_min_tris": DEFAULT_REPEATED_MIN_TRIS,
        "repeated_min_instances": DEFAULT_REPEATED_MIN_INSTANCES,
        "repeated_min_total_tris": DEFAULT_REPEATED_MIN_TOTAL_TRIS,
        "repeated_target_floor": DEFAULT_REPEATED_TARGET_FLOOR,
        "min_area_ratio": MIN_AREA_RATIO,
        "max_area_ratio": MAX_AREA_RATIO,
        "max_edge_ratio": MAX_EDGE_RATIO,
        "max_edge_diag_ratio": MAX_EDGE_DIAG_RATIO,
        "max_chord_edge_ratio": MAX_CHORD_EDGE_RATIO,
        "max_chord_area_ratio": MAX_CHORD_AREA_RATIO,
        "max_chord_diag_ratio": MAX_CHORD_DIAG_RATIO,
        "dynamic_ancestor_components": sorted(DYNAMIC_ANCESTOR_COMPONENTS),
        "safe_static_readable_scripts": sorted(SAFE_STATIC_READABLE_SCRIPTS),
        "excluded_submesh_scripts": sorted(EXCLUDED_SUBMESH_SCRIPTS),
    }
    raw = json.dumps(payload, separators=(",", ":"), sort_keys=True).encode("utf-8")
    return hashlib.sha256(raw).hexdigest()


DECIMATION_RULES_DIGEST = decimation_rules_digest()


def _align4(pos: int) -> int:
    return (pos + 3) & ~3


def _align16(pos: int) -> int:
    return (pos + 15) & ~15


def _clear_dir(path: Path):
    if path.exists():
        for child in path.iterdir():
            if child.is_file() or child.is_symlink():
                child.unlink()


def _typetree_node_for(obj):
    st = getattr(obj, "serialized_type", None)
    node = getattr(st, "node", None) if st is not None else None
    if node is not None:
        return node
    from UnityPy.helpers import Tpk

    return Tpk.get_typetree_node(obj.type.value, obj.version)


def _walk_typetree_node(blob: bytes, node, pos: int, out: dict, path_prefix: str = "") -> int:
    """Walk Unity serialized bytes following `node`, recording offsets for Mesh patch targets."""
    children = getattr(node, "m_Children", None) or []
    m_type = getattr(node, "m_Type", "")
    m_name = getattr(node, "m_Name", "")
    meta = getattr(node, "m_MetaFlag", 0)

    if path_prefix == "" and m_name == "m_SubMeshes":
        # vector -> Array -> (size, SubMesh data)
        arr_node = children[0]
        arr_children = getattr(arr_node, "m_Children", None) or []
        if pos + 4 > len(blob):
            raise ValueError(f"truncated m_SubMeshes length at {pos}")
        count = struct.unpack_from("<i", blob, pos)[0]
        if count < 0:
            raise ValueError(f"negative m_SubMeshes count {count} at {pos}")
        pos += 4
        elem_node = arr_children[1]
        submeshes = []
        for _ in range(count):
            sm_rec = {}
            for sc in getattr(elem_node, "m_Children", None) or []:
                sc_name = getattr(sc, "m_Name", "")
                if sc_name in ("firstByte", "indexCount", "topology", "baseVertex", "firstVertex", "vertexCount"):
                    sm_rec[sc_name + "_pos"] = pos
                    fmt = "<i" if sc_name == "topology" else "<I"
                    sm_rec[sc_name] = struct.unpack_from(fmt, blob, pos)[0]
                pos = _walk_typetree_node(blob, sc, pos, out, "m_SubMeshes.")
            if getattr(elem_node, "m_MetaFlag", 0) & ALIGN_FLAG:
                pos = _align4(pos)
            submeshes.append(sm_rec)
        if getattr(arr_node, "m_MetaFlag", 0) & ALIGN_FLAG:
            pos = _align4(pos)
        if meta & ALIGN_FLAG:
            pos = _align4(pos)
        out["submeshes"] = submeshes
        return pos

    if path_prefix == "" and m_name == "m_IndexFormat":
        if pos + 4 > len(blob):
            raise ValueError(f"truncated m_IndexFormat at {pos}")
        out["index_format_pos"] = pos
        out["index_format"] = struct.unpack_from("<i", blob, pos)[0]
        pos += 4
        if meta & ALIGN_FLAG:
            pos = _align4(pos)
        return pos

    if path_prefix == "" and m_name == "m_IndexBuffer":
        arr_node = children[0]
        if pos + 4 > len(blob):
            raise ValueError(f"truncated m_IndexBuffer length at {pos}")
        count = struct.unpack_from("<i", blob, pos)[0]
        if count < 0 or pos + 4 + count > len(blob):
            raise ValueError(f"invalid m_IndexBuffer count {count} at {pos} (blob {len(blob)})")
        pos += 4
        out["index_buf_pos"] = pos
        out["index_buf_len"] = count
        pos += count
        if getattr(arr_node, "m_MetaFlag", 0) & ALIGN_FLAG:
            pos = _align4(pos)
        if meta & ALIGN_FLAG:
            pos = _align4(pos)
        return pos

    if m_type in ("Array", "TypelessData") or (
        len(children) == 2
        and getattr(children[0], "m_Name", "") == "size"
        and getattr(children[1], "m_Name", "") == "data"
    ):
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
                pos = _walk_typetree_node(blob, elem, pos, out, path_prefix + m_name + ".")
        if meta & ALIGN_FLAG:
            pos = _align4(pos)
        return pos

    if not children:
        bsize = getattr(node, "m_ByteSize", -1)
        if bsize <= 0:
            raise ValueError(f"leaf node {m_type} {m_name} has invalid byte size {bsize}")
        pos += bsize
        if meta & ALIGN_FLAG:
            pos = _align4(pos)
        return pos

    child_prefix = "" if (path_prefix == "" and m_name == "Base") else (path_prefix + m_name + ".")
    for child in children:
        pos = _walk_typetree_node(blob, child, pos, out, child_prefix)
        # Early exit once we've collected everything we need (m_IndexBuffer is after m_SubMeshes and m_IndexFormat).
        if "index_buf_pos" in out and "submeshes" in out and path_prefix == "":
            break
    if meta & ALIGN_FLAG:
        pos = _align4(pos)
    return pos


def find_mesh_patch_fields(blob: bytes, parsed: dict, node) -> dict:
    """Locate and cross-check `m_SubMeshes[*].indexCount` and `m_IndexBuffer` inside a Mesh blob.

    Returns `{submeshes: [{indexCount_pos, firstByte, indexCount, topology, baseVertex}],
              index_format: int, index_buf_pos: int, index_buf_len: int}`.
    """
    out = {}
    _walk_typetree_node(blob, node, 0, out, "")
    if "submeshes" not in out or "index_buf_pos" not in out:
        raise ValueError("Mesh typetree walk failed to locate m_SubMeshes and m_IndexBuffer")

    want_sms = parsed.get("m_SubMeshes") or []
    got_sms = out["submeshes"]
    if len(got_sms) != len(want_sms):
        raise ValueError(f"m_SubMeshes count mismatch: walked {len(got_sms)} != parsed {len(want_sms)}")
    for si, (g, w) in enumerate(zip(got_sms, want_sms)):
        if (g.get("firstByte") != int(w["firstByte"])
                or g.get("indexCount") != int(w["indexCount"])
                or g.get("topology") != int(w["topology"])):
            raise ValueError(f"m_SubMeshes[{si}] mismatch: walked {g} != parsed {w}")

    want_fmt = int(parsed.get("m_IndexFormat", 0))
    got_fmt = int(out.get("index_format", 0))
    if "index_format" in out and got_fmt != want_fmt:
        raise ValueError(f"m_IndexFormat mismatch: walked {got_fmt} != parsed {want_fmt}")
    out["index_format"] = want_fmt

    want_ib = bytes(parsed.get("m_IndexBuffer") or b"")
    if out["index_buf_len"] != len(want_ib):
        raise ValueError(f"m_IndexBuffer length mismatch: walked {out['index_buf_len']} != parsed {len(want_ib)}")
    ib_start = out["index_buf_pos"]
    if blob[ib_start:ib_start + len(want_ib)] != want_ib:
        raise ValueError("m_IndexBuffer bytes mismatch between typetree walk and parsed dict")
    return out


def compute_stream_layout(vertex_count: int, channels: list[dict], raw_size: int) -> dict[int, tuple[int, int]]:
    """Compute `{stream_idx: (byte_offset, stride)}` matching Unity 2019+ / Radical mesh_decode.h."""
    max_end = {}
    for ch in channels:
        dim = int(ch["dimension"]) & 0x0F
        if dim == 0:
            continue
        fmt = int(ch["format"])
        if fmt not in _ATTRIB_FORMATS:
            raise ValueError(f"unsupported VertexAttributeFormat {fmt}")
        _, bpc, _ = _ATTRIB_FORMATS[fmt]
        stream = int(ch["stream"])
        end = int(ch["offset"]) + dim * bpc
        if end > max_end.get(stream, 0):
            max_end[stream] = end

    if not max_end:
        raise ValueError("Mesh m_VertexData has no active channels")

    layout = {}
    offset = 0
    for s in range(max(max_end) + 1):
        stride = max_end.get(s, 0)
        if stride == 0:
            continue
        offset = _align16(offset)
        need = offset + stride * vertex_count
        if need > raw_size:
            raise ValueError(f"vertex stream {s} needs {need} bytes, only {raw_size} available")
        layout[s] = (offset, stride)
        offset = need
    return layout


def decode_channel(raw: bytes, vertex_count: int, layout: dict[int, tuple[int, int]],
                   channel: dict, want_comps: int):
    """Decode one vertex channel for all `vertex_count` vertices as float32 `(vertex_count, want_comps)`."""
    import numpy as np

    dim = int(channel["dimension"]) & 0x0F
    if dim == 0:
        return None
    if dim < want_comps:
        raise ValueError(f"channel dimension {dim} < required {want_comps}")
    fmt = int(channel["format"])
    dtype_str, bpc, norm = _ATTRIB_FORMATS[fmt]
    stream_off, stride = layout[int(channel["stream"])]
    ch_off = int(channel["offset"])
    byte_len = dim * bpc
    stream_bytes = memoryview(raw)[stream_off:stream_off + stride * vertex_count]
    arr = np.frombuffer(stream_bytes, dtype=np.uint8).reshape(vertex_count, stride)
    vals = np.ascontiguousarray(arr[:, ch_off:ch_off + byte_len]).view(dtype_str).reshape(vertex_count, dim)
    out = vals[:, :want_comps].astype(np.float32, copy=False)
    if norm is not None:
        out = out / np.float32(norm)
    return np.ascontiguousarray(out, dtype="<f4")


def read_mesh_vertex_bytes(data_dir: Path, parsed: dict) -> bytes:
    """Read raw vertex buffer bytes from `m_StreamData` (if streamed) or inline `m_VertexData.m_DataSize`."""
    sd = parsed.get("m_StreamData")
    if isinstance(sd, dict) and int(sd.get("size", 0)) > 0:
        stream_rel = str(sd["path"]).replace("\\", "/").rsplit("/", 1)[-1]
        stream_path = Path(data_dir) / stream_rel
        off = int(sd["offset"])
        sz = int(sd["size"])
        with open(stream_path, "rb") as fh:
            fh.seek(off)
            raw = fh.read(sz)
        if len(raw) != sz:
            raise ValueError(f"{stream_path}: short read {len(raw)} != {sz} at {off}")
        return raw
    vd = parsed.get("m_VertexData") or {}
    return bytes(vd.get("m_DataSize") or b"")


def decode_vertex_attributes(data_dir: Path, parsed: dict):
    """Return `(vertex_count, pos, nrm, uv0, uv1)` decoded from a Mesh parsed dict."""
    vd = parsed.get("m_VertexData") or {}
    vcount = int(vd.get("m_VertexCount", 0))
    channels = vd.get("m_Channels") or []
    raw = read_mesh_vertex_bytes(data_dir, parsed)
    layout = compute_stream_layout(vcount, channels, len(raw))

    def get_ch(idx: int, comps: int):
        if idx >= len(channels):
            return None
        if (int(channels[idx]["dimension"]) & 0x0F) == 0:
            return None
        return decode_channel(raw, vcount, layout, channels[idx], comps)

    pos = get_ch(0, 3)
    if pos is None:
        raise ValueError("Mesh has no Position (channel 0) vertex attribute")
    nrm = get_ch(1, 3)
    uv0 = get_ch(4, 2)
    uv1 = get_ch(5, 2)
    return vcount, pos, nrm, uv0, uv1


def _resolve_pptr(assets_file, pptr: dict | None) -> tuple[str, int] | None:
    if not isinstance(pptr, dict):
        return None
    pid = int(pptr.get("m_PathID", 0))
    if pid == 0:
        return None
    fid = int(pptr.get("m_FileID", 0))
    if fid == 0:
        return (assets_file.name.lower(), pid)
    externals = getattr(assets_file, "externals", None) or []
    if fid - 1 >= len(externals):
        return None
    ext_name = externals[fid - 1].path.replace("\\", "/").rsplit("/", 1)[-1].lower()
    return (ext_name, pid)


def iter_serialized_files(data_dir: Path) -> list[Path]:
    """Return top-level Unity serialized asset files inside `SH_Data`."""
    return [
        p for p in sorted(Path(data_dir).iterdir(), key=lambda x: x.name.lower())
        if p.is_file() and p.suffix.lower() not in _SKIP_SUFFIXES
    ]


def _scan_mesh_references(data_dir: Path) -> tuple[
    set[tuple[str, int]],
    set[tuple[str, int]],
    set[tuple[str, int]],
    set[tuple[str, int]],
    set[tuple[str, int]],
    set[tuple[str, int, int | None]],
    set[str],
]:
    """Single-pass serialized-file scan classifying Mesh safety, usage, and files containing Meshes.

    Collects MonoScript class names alongside raw per-file hierarchy/MonoBehaviour references in one
    pass over all serialized files (avoiding parsing every file twice), then resolves cross-file
    MonoScript PPtrs in memory.
    """
    import UnityPy

    files = iter_serialized_files(data_dir)

    script_names: dict[tuple[str, int], str] = {}
    collider_meshes: set[tuple[str, int]] = set()
    skinned_meshes: set[tuple[str, int]] = set()
    particle_meshes: set[tuple[str, int]] = set()
    excluded_submeshes: set[tuple[str, int, int | None]] = set()
    files_with_meshes: set[str] = set()
    # Deferred per-file state resolved once script_names is complete across all files.
    per_file_state: list[tuple[
        bool,
        dict[int, str],
        dict[int, int],
        dict[int, int],
        dict[int, int],
        set[int],
        dict[int, list[tuple[str, int] | None]],
        dict[int, list[tuple[str, int]]],
        dict[int, int],
        dict[int, tuple[int, ...]],
    ]] = []

    for p in files:
        try:
            env = UnityPy.load(str(p))
        except Exception:  # noqa: BLE001
            continue
        af = getattr(env, "file", None)
        if af is None or not hasattr(af, "objects"):
            continue
        fname = af.name.lower()
        is_level = fname.startswith("level")

        go_names: dict[int, str] = {}
        tf_to_go: dict[int, int] = {}
        go_to_tf: dict[int, int] = {}
        tf_parent: dict[int, int] = {}
        go_dynamic: set[int] = set()
        go_mb_refs: dict[int, list[tuple[str, int] | None]] = {}
        go_mf: dict[int, list[tuple[str, int]]] = {}
        go_mr_lm: dict[int, int] = {}
        go_mr_submeshes: dict[int, tuple[int, ...]] = {}

        for pid, obj in af.objects.items():
            tname = obj.type.name
            if tname == "Mesh":
                files_with_meshes.add(fname)
            elif tname == "MonoScript":
                cname = str(obj.parse_as_dict().get("m_ClassName", ""))
                if cname:
                    script_names[(fname, obj.path_id)] = cname
            elif tname == "GameObject":
                d = obj.parse_as_dict()
                go_names[pid] = str(d.get("m_Name", ""))
            elif tname in ("Transform", "RectTransform"):
                d = obj.parse_as_dict()
                g = d.get("m_GameObject") or {}
                if int(g.get("m_FileID", 0)) == 0 and int(g.get("m_PathID", 0)) != 0:
                    gpid = int(g["m_PathID"])
                    tf_to_go[pid] = gpid
                    go_to_tf[gpid] = pid
                fa = d.get("m_Father") or {}
                if int(fa.get("m_FileID", 0)) == 0 and int(fa.get("m_PathID", 0)) != 0:
                    tf_parent[pid] = int(fa["m_PathID"])
            elif tname == "MeshCollider":
                d = obj.parse_as_dict()
                ref = _resolve_pptr(af, d.get("m_Mesh"))
                if ref is not None:
                    collider_meshes.add(ref)
                g = d.get("m_GameObject") or {}
                if int(g.get("m_FileID", 0)) == 0 and int(g.get("m_PathID", 0)) != 0:
                    go_dynamic.add(int(g["m_PathID"]))
            elif tname == "SkinnedMeshRenderer":
                d = obj.parse_as_dict()
                ref = _resolve_pptr(af, d.get("m_Mesh"))
                if ref is not None:
                    skinned_meshes.add(ref)
                g = d.get("m_GameObject") or {}
                if int(g.get("m_FileID", 0)) == 0 and int(g.get("m_PathID", 0)) != 0:
                    go_dynamic.add(int(g["m_PathID"]))
            elif tname == "ParticleSystemRenderer":
                d = obj.parse_as_dict()
                for field in ("m_Mesh", "m_Mesh1", "m_Mesh2", "m_Mesh3"):
                    ref = _resolve_pptr(af, d.get(field))
                    if ref is not None:
                        particle_meshes.add(ref)
            elif tname == "MeshFilter":
                d = obj.parse_as_dict()
                ref = _resolve_pptr(af, d.get("m_Mesh"))
                g = d.get("m_GameObject") or {}
                if ref is not None and int(g.get("m_FileID", 0)) == 0 and int(g.get("m_PathID", 0)) != 0:
                    go_mf.setdefault(int(g["m_PathID"]), []).append(ref)
            elif tname == "MeshRenderer":
                d = obj.parse_as_dict()
                g = d.get("m_GameObject") or {}
                if int(g.get("m_FileID", 0)) == 0 and int(g.get("m_PathID", 0)) != 0:
                    gpid = int(g["m_PathID"])
                    go_mr_lm[gpid] = int(d.get("m_LightmapIndex", 65535))
                    sbi = d.get("m_StaticBatchInfo") or {}
                    first_sm = int(sbi.get("firstSubMesh", 0))
                    sm_count = int(sbi.get("subMeshCount", 0))
                    if sm_count > 0:
                        go_mr_submeshes[gpid] = tuple(range(first_sm, first_sm + sm_count))
                    else:
                        subset = d.get("m_SubsetIndices") or []
                        go_mr_submeshes[gpid] = tuple(int(x) for x in subset) if subset else ()
            elif tname in DYNAMIC_ANCESTOR_COMPONENTS:
                d = obj.parse_as_dict()
                g = d.get("m_GameObject") or {}
                if int(g.get("m_FileID", 0)) == 0 and int(g.get("m_PathID", 0)) != 0:
                    go_dynamic.add(int(g["m_PathID"]))
            elif tname == "MonoBehaviour":
                try:
                    raw = obj.get_raw_data()
                    if len(raw) >= 28:
                        go_fid, go_pid, _, sc_fid, sc_pid = struct.unpack_from("<iqIiq", raw, 0)
                        if go_fid == 0 and go_pid != 0:
                            sc_ref = _resolve_pptr(af, {"m_FileID": sc_fid, "m_PathID": sc_pid})
                            go_mb_refs.setdefault(go_pid, []).append(sc_ref)
                except Exception:  # noqa: BLE001
                    pass

        if go_mf:
            per_file_state.append((
                is_level, go_names, tf_to_go, go_to_tf, tf_parent,
                go_dynamic, go_mb_refs, go_mf, go_mr_lm, go_mr_submeshes,
            ))

    # key -> list of (is_level, has_mr, is_lightmapped, has_dynamic_comp, mb_names)
    mesh_usages: dict[tuple[str, int], list[tuple[bool, bool, bool, bool, frozenset[str]]]] = {}

    for (
        is_level, go_names, tf_to_go, go_to_tf, tf_parent,
        go_dynamic, go_mb_refs, go_mf, go_mr_lm, go_mr_submeshes,
    ) in per_file_state:
        go_mbs: dict[int, set[str]] = {
            gpid: {script_names.get(sc_ref, "?") if sc_ref is not None else "?" for sc_ref in refs}
            for gpid, refs in go_mb_refs.items()
        }
        for gpid, mrefs in go_mf.items():
            has_dyn = gpid in go_dynamic
            mbs = set(go_mbs.get(gpid, ()))
            tf = go_to_tf.get(gpid)
            visited: set[int] = set()
            while tf is not None and tf not in visited:
                visited.add(tf)
                ptf = tf_parent.get(tf)
                if ptf is None:
                    break
                pg = tf_to_go.get(ptf)
                if pg is not None:
                    if pg in go_dynamic:
                        has_dyn = True
                    if pg in go_mbs:
                        mbs |= go_mbs[pg]
                tf = ptf
            has_mr = gpid in go_mr_lm
            is_lm = has_mr and (go_mr_lm[gpid] < 65534)
            mb_frozen = frozenset(mbs)
            is_wire = bool(mb_frozen & EXCLUDED_SUBMESH_SCRIPTS) or bool(WIRE_NAME_RE.search(go_names.get(gpid, "")))
            sm_indices = go_mr_submeshes.get(gpid, ())
            for mref in mrefs:
                mesh_usages.setdefault(mref, []).append((is_level, has_mr, is_lm, has_dyn, mb_frozen))
                if is_wire:
                    if sm_indices:
                        for si in sm_indices:
                            excluded_submeshes.add((mref[0], mref[1], si))
                    else:
                        excluded_submeshes.add((mref[0], mref[1], None))

    hard_excluded = collider_meshes | skinned_meshes | particle_meshes
    static_readable_meshes: set[tuple[str, int]] = set()
    non_lightmapped_meshes: set[tuple[str, int]] = set()
    for key, usages in mesh_usages.items():
        if usages and all(not u[2] for u in usages):
            non_lightmapped_meshes.add(key)
        if key in hard_excluded or not usages:
            continue
        if all(
            u[0] and u[1] and not u[3] and u[4].issubset(SAFE_STATIC_READABLE_SCRIPTS)
            for u in usages
        ):
            static_readable_meshes.add(key)

    return (
        collider_meshes,
        skinned_meshes,
        particle_meshes,
        static_readable_meshes,
        non_lightmapped_meshes,
        excluded_submeshes,
        files_with_meshes,
    )


def scan_mesh_references(data_dir: Path) -> tuple[
    set[tuple[str, int]],
    set[tuple[str, int]],
    set[tuple[str, int]],
    set[tuple[str, int]],
    set[tuple[str, int]],
    set[tuple[str, int, int | None]],
]:
    """Scan all serialized files in `data_dir` to classify Mesh safety and usage.

    Returns `(collider_meshes, skinned_meshes, particle_meshes,
              static_readable_meshes, non_lightmapped_meshes, excluded_submeshes)`
    where the first five sets contain `(filename_lower, path_id)` keys and
    `excluded_submeshes` contains `(filename_lower, path_id, submesh_idx_or_None)`
    entries for meshes/submeshes owned by excluded components/names (e.g. `Wire`),
    including static-batched submeshes inside non-readable `Combined Mesh` assets.
    """
    return _scan_mesh_references(data_dir)[:6]


def scan_excluded_meshes(data_dir: Path) -> tuple[set[tuple[str, int]], set[tuple[str, int]]]:
    """Scan all serialized files in `data_dir` for MeshCollider and SkinnedMeshRenderer Mesh refs.

    Returns `(collider_meshes, skinned_meshes)` sets of `(filename_lower, path_id)`.
    """
    collider_meshes, skinned_meshes, _, _, _, _ = scan_mesh_references(data_dir)
    return collider_meshes, skinned_meshes


def is_submesh_excluded(
    file_name: str,
    path_id: int,
    submesh_idx: int,
    excluded_submeshes: set[tuple[str, int, int | None]] | None,
) -> bool:
    """Return True if `(file_name, path_id, submesh_idx)` or the whole mesh is excluded."""
    if not excluded_submeshes:
        return False
    fkey = file_name.lower()
    pid = int(path_id)
    return (fkey, pid, None) in excluded_submeshes or (fkey, pid, int(submesh_idx)) in excluded_submeshes


def _mesh_geometry_metrics(pos, indices) -> tuple[float, float, float]:
    """Compute `(total_surface_area, max_triangle_edge_length, aabb_diag)` for a triangle index list."""
    import numpy as np

    tris = np.asarray(indices, dtype=np.int64).reshape(-1, 3)
    if len(tris) == 0:
        return 0.0, 0.0, 0.0
    p0 = pos[tris[:, 0]].astype(np.float64, copy=False)
    p1 = pos[tris[:, 1]].astype(np.float64, copy=False)
    p2 = pos[tris[:, 2]].astype(np.float64, copy=False)
    e01 = p1 - p0
    e12 = p2 - p1
    e20 = p0 - p2
    area = float(0.5 * np.linalg.norm(np.cross(e01, -e20), axis=1).sum())
    max_edge_sq = max(
        float(np.einsum("ij,ij->i", e01, e01).max()),
        float(np.einsum("ij,ij->i", e12, e12).max()),
        float(np.einsum("ij,ij->i", e20, e20).max()),
    )
    used_pos = pos[np.unique(tris)].astype(np.float64, copy=False)
    aabb_ext = used_pos.max(axis=0) - used_pos.min(axis=0)
    aabb_diag = float(np.linalg.norm(aabb_ext))
    return area, float(np.sqrt(max_edge_sq)), aabb_diag


def check_decimation_quality(
    pos,
    orig_indices,
    new_indices,
    *,
    min_area_ratio: float = MIN_AREA_RATIO,
    max_area_ratio: float = MAX_AREA_RATIO,
    max_edge_ratio: float = MAX_EDGE_RATIO,
    max_edge_diag_ratio: float = MAX_EDGE_DIAG_RATIO,
    max_chord_edge_ratio: float = MAX_CHORD_EDGE_RATIO,
    max_chord_area_ratio: float = MAX_CHORD_AREA_RATIO,
    max_chord_diag_ratio: float = MAX_CHORD_DIAG_RATIO,
) -> tuple[bool, str | None, dict[str, float]]:
    """Enforce hard post-decimation geometry quality guards.

    Rejects any decimated submesh whose:
    1. Total triangle surface area ratio falls outside `[min_area_ratio, max_area_ratio]`
       (default `[0.80, 1.25]`),
    2. Max triangle edge exceeds the original submesh AABB diagonal (out-of-AABB jump),
    3. Max triangle edge grows by more than `max_edge_ratio` (default `10.0x`) AND spans
       more than `max_edge_diag_ratio` (default `0.35`) of the original AABB diagonal, OR
    4. Max triangle edge grows by more than `max_chord_edge_ratio` (default `1.50x`),
       surface area inflates past `max_chord_area_ratio` (default `1.15x`), AND the new
       max edge spans more than `max_chord_diag_ratio` (default `0.30`) of the original
       AABB diagonal (curved-conduit / wire chord explosion).
    """
    orig_area, orig_max_edge, aabb_diag = _mesh_geometry_metrics(pos, orig_indices)
    new_area, new_max_edge, _ = _mesh_geometry_metrics(pos, new_indices)
    if (not math.isfinite(orig_area) or not math.isfinite(orig_max_edge) or not math.isfinite(aabb_diag)
            or orig_area <= 1e-12 or orig_max_edge <= 1e-12 or aabb_diag <= 1e-12):
        return False, "DegenerateOriginal", {
            "orig_area": orig_area,
            "new_area": new_area,
            "area_ratio": 0.0,
            "orig_max_edge": orig_max_edge,
            "new_max_edge": new_max_edge,
            "edge_ratio": 0.0,
            "aabb_diag": aabb_diag,
            "new_diag_ratio": 0.0,
        }
    if not math.isfinite(new_area) or not math.isfinite(new_max_edge):
        return False, "NonFiniteOutput", {
            "orig_area": orig_area,
            "new_area": new_area,
            "area_ratio": float("nan"),
            "orig_max_edge": orig_max_edge,
            "new_max_edge": new_max_edge,
            "edge_ratio": float("nan"),
            "aabb_diag": aabb_diag,
            "new_diag_ratio": float("nan"),
        }
    area_ratio = new_area / orig_area
    edge_ratio = new_max_edge / orig_max_edge
    new_diag_ratio = new_max_edge / aabb_diag
    metrics = {
        "orig_area": orig_area,
        "new_area": new_area,
        "area_ratio": area_ratio,
        "orig_max_edge": orig_max_edge,
        "new_max_edge": new_max_edge,
        "edge_ratio": edge_ratio,
        "aabb_diag": aabb_diag,
        "new_diag_ratio": new_diag_ratio,
    }
    if not (math.isfinite(area_ratio) and area_ratio >= min_area_ratio):
        return False, "AreaCollapse", metrics
    if not (area_ratio <= max_area_ratio):
        return False, "AreaExplosion", metrics
    if not math.isfinite(edge_ratio) or not math.isfinite(new_diag_ratio):
        return False, "NonFiniteOutput", metrics
    if new_max_edge > aabb_diag * (1.0 + 1e-4):
        return False, "MaxEdgeExplosion", metrics
    if edge_ratio > max_edge_ratio and new_diag_ratio > max_edge_diag_ratio:
        return False, "MaxEdgeExplosion", metrics
    if (edge_ratio > max_chord_edge_ratio
            and area_ratio > max_chord_area_ratio
            and new_diag_ratio > max_chord_diag_ratio):
        return False, "ChordExplosion", metrics
    return True, None, metrics


def is_mesh_eligible(file_name: str, path_id: int, parsed: dict,
                     collider_meshes: set[tuple[str, int]],
                     skinned_meshes: set[tuple[str, int]],
                     *,
                     static_readable_meshes: set[tuple[str, int]] | None = None,
                     particle_meshes: set[tuple[str, int]] | None = None) -> tuple[bool, str | None]:
    """Enforce all safety exclusion rules for a Mesh object."""
    key = (file_name.lower(), int(path_id))
    if key in collider_meshes:
        return False, "MeshCollider"
    if key in skinned_meshes:
        return False, "SkinnedMeshRenderer"
    if particle_meshes is not None and key in particle_meshes:
        return False, "ParticleSystemRenderer"
    if parsed.get("m_BindPose"):
        return False, "BindPose"
    if int(parsed.get("m_MeshCompression", 0)) != 0:
        return False, "Compressed"
    shapes = parsed.get("m_Shapes") or {}
    if shapes.get("shapes") or shapes.get("vertices"):
        return False, "BlendShapes"
    if parsed.get("m_BakedConvexCollisionMesh") or parsed.get("m_BakedTriangleCollisionMesh"):
        return False, "BakedCollision"
    if parsed.get("m_IsReadable"):
        if static_readable_meshes is None or key not in static_readable_meshes:
            return False, "IsReadable"
    return True, None


def ensure_qem_helper(cache_dir: Path | None = None) -> Path:
    """Compile tools/qem_decimate.cpp into a SHA-keyed cached native binary if needed."""
    src_bytes = QEM_SOURCE.read_bytes()
    src_sha = hashlib.sha256(src_bytes).hexdigest()[:12]
    if cache_dir is None:
        base = REPO / "work" / "cache"
        try:
            base.mkdir(parents=True, exist_ok=True)
            cache_dir = base
        except OSError:
            cache_dir = Path(tempfile.gettempdir()) / "superhot-radical-cache"
            cache_dir.mkdir(parents=True, exist_ok=True)
    else:
        cache_dir = Path(cache_dir)
        cache_dir.mkdir(parents=True, exist_ok=True)

    ext = ".exe" if os.name == "nt" else ""
    exe = cache_dir / f"qem_decimate_{src_sha}{ext}"
    if exe.is_file():
        return exe

    cxx = os.environ.get("CXX") or shutil.which("g++") or shutil.which("clang++")
    if not cxx:
        raise RuntimeError("C++ compiler (g++ or clang++) not found on PATH to compile tools/qem_decimate.cpp")

    tmp_exe = cache_dir / f"qem_decimate_{src_sha}.{os.getpid()}{ext}"
    cmd = [cxx, "-O3", "-std=c++17", "-Wall", "-Wextra", "-o", str(tmp_exe), str(QEM_SOURCE)]
    r = subprocess.run(cmd, capture_output=True, text=True)
    if r.returncode != 0:
        try:
            tmp_exe.unlink(missing_ok=True)
        except OSError:
            pass
        raise RuntimeError(f"failed to compile {QEM_SOURCE}: {r.stderr.strip()}")
    os.replace(tmp_exe, exe)
    return exe


class QemWorker:
    """Persistent subprocess (or callback/WASI) wrapper around qem_decimate for deterministic batching."""

    def __init__(self, exe: Path | None = None, *, runner=None):
        self.exe = Path(exe) if exe is not None else None
        self._runner = runner
        if runner is not None:
            self._proc = None
        else:
            if self.exe is None:
                raise ValueError("QemWorker requires exe or runner")
            self._proc = subprocess.Popen(
                [str(self.exe)],
                stdin=subprocess.PIPE,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
            )

    def decimate(self, pos, indices, target_tris: int, *,
                 nrm=None, uv0=None, uv1=None,
                 max_error: float = DEFAULT_MAX_ERROR,
                 lock_border: bool = False, world_space: bool = False):
        """Simplify a triangle index list in-place (returns `(new_indices_orig, max_err_used)`)."""
        import numpy as np

        idx = np.asarray(indices, dtype=np.uint32)
        if len(idx) == 0 or len(idx) % 3 != 0:
            raise ValueError(f"invalid triangle index length {len(idx)}")
        used, compact = np.unique(idx, return_inverse=True)
        nv = len(used)
        nt = len(compact) // 3
        flags = 0
        if nrm is not None:
            flags |= FLAG_HAS_NORMAL
        if uv0 is not None:
            flags |= FLAG_HAS_UV0
        if uv1 is not None:
            flags |= FLAG_HAS_UV1
        if lock_border:
            flags |= FLAG_LOCK_BORDER
        if world_space:
            flags |= FLAG_WORLD_SPACE

        chunks = [
            struct.pack("<6If", QEM_MAGIC, QEM_VERSION, nv, nt, int(target_tris), flags, float(max_error)),
            np.ascontiguousarray(pos[used], dtype="<f4").tobytes(),
        ]
        if nrm is not None:
            chunks.append(np.ascontiguousarray(nrm[used], dtype="<f4").tobytes())
        if uv0 is not None:
            chunks.append(np.ascontiguousarray(uv0[used], dtype="<f4").tobytes())
        if uv1 is not None:
            chunks.append(np.ascontiguousarray(uv1[used], dtype="<f4").tobytes())
        chunks.append(np.ascontiguousarray(compact, dtype="<u4").tobytes())
        payload = b"".join(chunks)

        if self._runner is not None:
            resp = bytes(self._runner(payload))
            if len(resp) < 12:
                raise RuntimeError(f"qem_decimate callback returned truncated header ({len(resp)} bytes)")
            magic, out_tris, err_used = struct.unpack_from("<IIf", resp, 0)
            if magic != QEM_MAGIC:
                raise RuntimeError(f"qem_decimate bad output magic 0x{magic:x}")
            raw_out = resp[12:12 + out_tris * 12]
            if len(raw_out) != out_tris * 12:
                raise RuntimeError(f"qem_decimate truncated output indices ({len(raw_out)} != {out_tris * 12})")
            compact_out = np.frombuffer(raw_out, dtype="<u4")
            return used[compact_out], float(err_used)

        self._proc.stdin.write(payload)
        self._proc.stdin.flush()

        ohdr = self._proc.stdout.read(12)
        if len(ohdr) != 12:
            err = self._proc.stderr.read().decode("utf-8", "replace").strip()
            raise RuntimeError(f"qem_decimate unexpected EOF: {err}")
        magic, out_tris, err_used = struct.unpack("<IIf", ohdr)
        if magic != QEM_MAGIC:
            raise RuntimeError(f"qem_decimate bad output magic 0x{magic:x}")
        raw_out = self._proc.stdout.read(out_tris * 12)
        if len(raw_out) != out_tris * 12:
            raise RuntimeError(f"qem_decimate truncated output indices ({len(raw_out)} != {out_tris * 12})")
        compact_out = np.frombuffer(raw_out, dtype="<u4")
        return used[compact_out], float(err_used)

    def close(self):
        if self._proc is not None:
            try:
                if self._proc.stdin:
                    self._proc.stdin.close()
                self._proc.wait(timeout=10)
            finally:
                self._proc = None

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc, tb):
        self.close()


def compute_mesh_sparse_edits(
    src_assets: Path,
    mesh_patches: dict[int, dict[int, bytes]],
    *,
    env=None,
    parsed_meshes: dict[int, dict] | None = None,
) -> dict[int, bytes]:
    """Compute exact `{abs_offset: new_bytes}` sparse edits for decimated Mesh submeshes.

    Reads only each target Mesh object's bytes from `src_assets` (never buffering `resources.assets`).
    When `env` / `parsed_meshes` are provided by a caller that already loaded `src_assets`, reuses
    them instead of parsing the serialized file a second time.
    """
    import UnityPy

    if not mesh_patches:
        return {}
    if env is None:
        env = UnityPy.load(str(src_assets))
    if env.file.header.endian != "<":
        raise ValueError(f"{src_assets}: expected little-endian serialized file, got {env.file.header.endian!r}")

    edits: dict[int, bytes] = {}
    found_pids = set()
    with open(src_assets, "rb") as fh:
        for obj in env.file.objects.values():
            if obj.path_id not in mesh_patches:
                continue
            if obj.type.name != "Mesh":
                raise ValueError(f"{src_assets} pid={obj.path_id}: expected Mesh, got {obj.type.name}")
            parsed = parsed_meshes[obj.path_id] if parsed_meshes and obj.path_id in parsed_meshes else obj.parse_as_dict()
            fh.seek(obj.byte_start)
            blob = fh.read(obj.byte_size)
            node = _typetree_node_for(obj)
            fields = find_mesh_patch_fields(blob, parsed, node)

            idx_fmt = fields["index_format"]
            if idx_fmt not in (0, 1):
                raise ValueError(f"{src_assets} pid={obj.path_id}: unsupported m_IndexFormat {idx_fmt}")
            elem_size = 2 if idx_fmt == 0 else 4
            ib_abs = obj.byte_start + fields["index_buf_pos"]
            ib_len = fields["index_buf_len"]
            sub_map = mesh_patches[obj.path_id]

            for si, sm in enumerate(fields["submeshes"]):
                if si not in sub_map:
                    continue
                first_byte = int(sm["firstByte"])
                orig_icount = int(sm["indexCount"])
                orig_bytes = orig_icount * elem_size
                if first_byte + orig_bytes > ib_len:
                    raise ValueError(f"{src_assets} pid={obj.path_id} sm={si}: slice exceeds m_IndexBuffer")
                if int(sm["topology"]) != 0:
                    raise ValueError(f"{src_assets} pid={obj.path_id} sm={si}: non-triangle topology {sm['topology']}")
                new_idx_bytes = sub_map[si]
                if len(new_idx_bytes) == 0 or len(new_idx_bytes) % (3 * elem_size) != 0:
                    raise ValueError(f"{src_assets} pid={obj.path_id} sm={si}: invalid patched index byte length {len(new_idx_bytes)}")
                if len(new_idx_bytes) > orig_bytes:
                    raise ValueError(f"{src_assets} pid={obj.path_id} sm={si}: patched bytes {len(new_idx_bytes)} > original {orig_bytes}")
                new_icount = len(new_idx_bytes) // elem_size
                ic_abs = obj.byte_start + int(sm["indexCount_pos"])
                edits[ic_abs] = struct.pack("<I", new_icount)
                sl_start = ib_abs + first_byte
                padded = new_idx_bytes + (b"\x00" * (orig_bytes - len(new_idx_bytes)))
                edits[sl_start] = padded
            found_pids.add(obj.path_id)

    missing = sorted(set(mesh_patches) - found_pids)
    if missing:
        raise ValueError(f"{src_assets}: planned Mesh path_ids not found: {missing}")
    return edits


def plan_decimation_sparse(
    data_dir: Path,
    *,
    qem_runner=None,
    qem_exe: Path | None = None,
    cache_dir: Path | None = None,
    min_tris: int = DEFAULT_MIN_TRIS,
    target_tris: int = DEFAULT_TARGET_TRIS,
    target_cap: int = DEFAULT_TARGET_CAP,
    min_ratio: float = DEFAULT_MIN_RATIO,
    max_error: float = DEFAULT_MAX_ERROR,
    lock_border: bool = False,
    min_area_ratio: float = MIN_AREA_RATIO,
    max_area_ratio: float = MAX_AREA_RATIO,
    max_edge_ratio: float = MAX_EDGE_RATIO,
    max_edge_diag_ratio: float = MAX_EDGE_DIAG_RATIO,
    max_chord_edge_ratio: float = MAX_CHORD_EDGE_RATIO,
    max_chord_area_ratio: float = MAX_CHORD_AREA_RATIO,
    max_chord_diag_ratio: float = MAX_CHORD_DIAG_RATIO,
    only_files: set[str] | None = None,
    on_file=None,
) -> tuple[dict[str, dict[int, bytes]], dict]:
    """Computes sparse `{abs_offset: new_bytes}` mesh decimation edits per file in O(file) RAM.

    Accepts either `qem_runner(req_bytes) -> resp_bytes` (for browser WASI `qem_decimate.wasm`)
    or a native `qem_exe` binary.
    """
    import numpy as np
    import UnityPy

    if min_tris < 4 or target_tris < 4 or target_tris >= min_tris:
        raise ValueError(f"invalid thresholds: min_tris={min_tris}, target_tris={target_tris}")
    if not (0.0 <= min_ratio < 1.0):
        raise ValueError(f"invalid min_ratio={min_ratio}")
    if max_error <= 0.0:
        raise ValueError(f"invalid max_error={max_error}")

    if qem_runner is None and qem_exe is None:
        qem_exe = ensure_qem_helper(cache_dir=cache_dir)

    (
        collider_meshes,
        skinned_meshes,
        particle_meshes,
        static_readable_meshes,
        non_lightmapped_meshes,
        excluded_submeshes,
        files_with_meshes,
    ) = _scan_mesh_references(data_dir)

    edits_by_file: dict[str, dict[int, bytes]] = {}
    total_meshes = 0
    total_submeshes = 0
    total_tris_before = 0
    total_tris_after = 0
    only_keys = {f.lower() for f in only_files} if only_files is not None else None
    ser_files = [p for p in iter_serialized_files(data_dir) if p.name.lower() in files_with_meshes]

    with QemWorker(qem_exe, runner=qem_runner) as worker:
        for idx_f, src_orig in enumerate(ser_files):
            if only_keys is not None and src_orig.name.lower() not in only_keys:
                continue
            if on_file is not None:
                on_file(idx_f, len(ser_files), src_orig.name)
            try:
                env = UnityPy.load(str(src_orig))
            except Exception:  # noqa: BLE001
                continue
            af = getattr(env, "file", None)
            if af is None or not hasattr(af, "objects"):
                continue

            fname = src_orig.name
            fkey = fname.lower()
            mesh_patches: dict[int, dict[int, bytes]] = {}
            parsed_meshes: dict[int, dict] = {}
            for pid in sorted(af.objects):
                obj = af.objects[pid]
                if obj.type.name != "Mesh":
                    continue
                d = obj.parse_as_dict()
                sms = d.get("m_SubMeshes") or []
                dense_sms = [
                    (si, sm) for si, sm in enumerate(sms)
                    if int(sm["topology"]) == 0 and int(sm["indexCount"]) // 3 >= min_tris
                ]
                if not dense_sms:
                    continue
                if (fkey, int(pid), None) in excluded_submeshes:
                    continue
                ok, _reason = is_mesh_eligible(
                    fname, pid, d, collider_meshes, skinned_meshes,
                    static_readable_meshes=static_readable_meshes,
                    particle_meshes=particle_meshes,
                )
                if not ok:
                    continue
                idx_fmt = int(d.get("m_IndexFormat", 0))
                if idx_fmt not in (0, 1):
                    continue
                elem_size = 2 if idx_fmt == 0 else 4
                idx_dtype = "<u2" if idx_fmt == 0 else "<u4"

                _vcount, pos, nrm, uv0, uv1 = decode_vertex_attributes(data_dir, d)
                if (fkey, int(pid)) in non_lightmapped_meshes:
                    uv1 = None
                ib = bytes(d.get("m_IndexBuffer") or b"")

                sub_patches: dict[int, bytes] = {}
                for si, sm in dense_sms:
                    if is_submesh_excluded(fname, pid, si, excluded_submeshes):
                        continue
                    first_byte = int(sm["firstByte"])
                    icount = int(sm["indexCount"])
                    base_v = int(sm.get("baseVertex", 0))
                    orig_tris = icount // 3
                    raw_idx = np.frombuffer(ib[first_byte:first_byte + icount * elem_size], dtype=idx_dtype)
                    eff_idx = raw_idx.astype(np.uint32) + np.uint32(base_v)
                    tgt = compute_target_tris(orig_tris, target_tris, min_ratio, target_cap)
                    new_eff, _err_used = worker.decimate(
                        pos, eff_idx, tgt,
                        nrm=nrm, uv0=uv0, uv1=uv1, world_space="Combined Mesh" in d.get("m_Name", ""),
                        max_error=max_error,
                        lock_border=lock_border,
                    )
                    new_tris = len(new_eff) // 3
                    if new_tris == 0 or new_tris >= orig_tris:
                        continue
                    q_ok, _q_reason, _ = check_decimation_quality(
                        pos, eff_idx, new_eff,
                        min_area_ratio=min_area_ratio,
                        max_area_ratio=max_area_ratio,
                        max_edge_ratio=max_edge_ratio,
                        max_edge_diag_ratio=max_edge_diag_ratio,
                        max_chord_edge_ratio=max_chord_edge_ratio,
                        max_chord_area_ratio=max_chord_area_ratio,
                        max_chord_diag_ratio=max_chord_diag_ratio,
                    )
                    if not q_ok:
                        continue
                    new_raw = new_eff.astype(np.int64) - base_v
                    if new_raw.min() < 0 or (idx_fmt == 0 and new_raw.max() > 65535):
                        raise ValueError(f"{fname} pid={pid} sm={si}: remapped index out of index-format range")
                    sub_patches[si] = np.ascontiguousarray(new_raw, dtype=idx_dtype).tobytes()
                    total_tris_before += orig_tris
                    total_tris_after += new_tris
                    total_submeshes += 1
                if sub_patches:
                    mesh_patches[pid] = sub_patches
                    parsed_meshes[pid] = d
                    total_meshes += 1
            if mesh_patches:
                edits_by_file[fname] = compute_mesh_sparse_edits(
                    src_orig, mesh_patches, env=env, parsed_meshes=parsed_meshes,
                )

    return edits_by_file, {
        "files": len(edits_by_file),
        "meshes": total_meshes,
        "submeshes": total_submeshes,
        "tris_before": total_tris_before,
        "tris_after": total_tris_after,
    }


def patch_assets_meshes(src_assets: Path, mesh_patches: dict[int, dict[int, bytes]],
                        *, orig_assets: Path | None = None,
                        verify_audio_overlay: bool = False) -> bytes:
    """Apply in-place `m_SubMeshes[si].indexCount` + `m_IndexBuffer` submesh patches and verify thoroughly.

    - `mesh_patches`: `{path_id: {submesh_idx: new_index_bytes}}` where `len(new_index_bytes)` is
      strictly `<= orig_index_count * elem_size` and divisible by `3 * elem_size`.
    - Verifies:
      1. Exact file size preserved and ONLY the recorded `indexCount` (4 bytes) and `m_IndexBuffer`
         submesh byte spans differ from `src_assets`.
      2. Re-reading patched bytes with UnityPy confirms every `Texture2D`, `Cubemap`, `AudioClip`,
         and untouched `Mesh` object is byte-for-byte identical to `src_assets`.
      3. Every patched submesh has valid in-bounds indices `< m_VertexCount`, zero degenerate
         triangles, exact new `indexCount`, and zeroed trailing bytes past `new_index_count`.
      4. Every untouched submesh of a patched `Mesh` retains its exact original `indexCount` and bytes.
      5. When `verify_audio_overlay` is True, every large `AudioClip` keeps `m_LoadType == 2`.
    """
    import numpy as np
    import UnityPy

    src_bytes = Path(src_assets).read_bytes()
    out = bytearray(src_bytes)
    patched_spans: list[tuple[int, int]] = []
    expected_submeshes: dict[tuple[int, int], tuple[int, int, int, int, int, bytes]] = {}
    untouched_submeshes: dict[tuple[int, int], tuple[int, bytes]] = {}

    env = UnityPy.load(io.BytesIO(src_bytes))
    if env.file.header.endian != "<":
        raise ValueError(f"{src_assets}: expected little-endian serialized file, got {env.file.header.endian!r}")

    found_pids = set()
    for obj in env.file.objects.values():
        if obj.path_id not in mesh_patches:
            continue
        if obj.type.name != "Mesh":
            raise ValueError(f"{src_assets} pid={obj.path_id}: expected Mesh, got {obj.type.name}")
        parsed = obj.parse_as_dict()
        blob = src_bytes[obj.byte_start:obj.byte_start + obj.byte_size]
        node = _typetree_node_for(obj)
        fields = find_mesh_patch_fields(blob, parsed, node)

        idx_fmt = fields["index_format"]
        if idx_fmt not in (0, 1):
            raise ValueError(f"{src_assets} pid={obj.path_id}: unsupported m_IndexFormat {idx_fmt}")
        elem_size = 2 if idx_fmt == 0 else 4
        ib_abs = obj.byte_start + fields["index_buf_pos"]
        ib_len = fields["index_buf_len"]
        vcount = int((parsed.get("m_VertexData") or {}).get("m_VertexCount", 0))

        sub_map = mesh_patches[obj.path_id]
        for si, sm in enumerate(fields["submeshes"]):
            first_byte = int(sm["firstByte"])
            orig_icount = int(sm["indexCount"])
            orig_bytes = orig_icount * elem_size
            if first_byte + orig_bytes > ib_len:
                raise ValueError(f"{src_assets} pid={obj.path_id} sm={si}: slice exceeds m_IndexBuffer")
            if si not in sub_map:
                untouched_submeshes[(obj.path_id, si)] = (
                    orig_icount,
                    src_bytes[ib_abs + first_byte:ib_abs + first_byte + orig_bytes],
                )
                continue

            if int(sm["topology"]) != 0:
                raise ValueError(f"{src_assets} pid={obj.path_id} sm={si}: non-triangle topology {sm['topology']}")
            new_idx_bytes = sub_map[si]
            if len(new_idx_bytes) == 0 or len(new_idx_bytes) % (3 * elem_size) != 0:
                raise ValueError(f"{src_assets} pid={obj.path_id} sm={si}: invalid patched index byte length {len(new_idx_bytes)}")
            if len(new_idx_bytes) > orig_bytes:
                raise ValueError(
                    f"{src_assets} pid={obj.path_id} sm={si}: patched bytes {len(new_idx_bytes)} > original {orig_bytes}"
                )
            new_icount = len(new_idx_bytes) // elem_size

            # Patch m_SubMeshes[si].indexCount (4 bytes).
            ic_abs = obj.byte_start + int(sm["indexCount_pos"])
            struct.pack_into("<I", out, ic_abs, new_icount)
            patched_spans.append((ic_abs, ic_abs + 4))

            # Patch m_IndexBuffer submesh slice in-place, zero-padding trailing unused bytes.
            sl_start = ib_abs + first_byte
            sl_end = sl_start + orig_bytes
            out[sl_start:sl_start + len(new_idx_bytes)] = new_idx_bytes
            if len(new_idx_bytes) < orig_bytes:
                out[sl_start + len(new_idx_bytes):sl_end] = b"\0" * (orig_bytes - len(new_idx_bytes))
            patched_spans.append((sl_start, sl_end))

            expected_submeshes[(obj.path_id, si)] = (
                first_byte, orig_icount, new_icount, int(sm.get("baseVertex", 0)), vcount, new_idx_bytes,
            )

        found_pids.add(obj.path_id)

    missing = sorted(set(mesh_patches) - found_pids)
    if missing:
        raise ValueError(f"{src_assets}: planned Mesh path_ids not found: {missing}")

    # Verification 1: exact file size unchanged and ONLY recorded spans differ from src_bytes.
    if len(out) != len(src_bytes):
        raise ValueError(f"{src_assets}: patched size changed ({len(out)} != {len(src_bytes)})")
    patched_spans.sort()
    cursor = 0
    for start, end in patched_spans:
        if start < cursor:
            raise ValueError(f"{src_assets}: overlapping patch spans ({start} < {cursor})")
        if out[cursor:start] != src_bytes[cursor:start]:
            raise ValueError(f"{src_assets}: unexpected byte diff outside Mesh patch spans before {start}")
        cursor = end
    if out[cursor:] != src_bytes[cursor:]:
        raise ValueError(f"{src_assets}: unexpected byte diff outside Mesh patch spans after {cursor}")

    # Verification 2 & 3: re-read patched bytes with UnityPy; verify untouched objects and all decimated submeshes.
    out_bytes = bytes(out)
    env_check = UnityPy.load(io.BytesIO(out_bytes))
    checked_pids = set()
    for obj in env_check.file.objects.values():
        tname = obj.type.name
        s, e = obj.byte_start, obj.byte_start + obj.byte_size
        if tname in ("Texture2D", "Cubemap", "AudioClip") or (tname == "Mesh" and obj.path_id not in mesh_patches):
            if out_bytes[s:e] != src_bytes[s:e]:
                raise ValueError(f"{src_assets} {tname} pid={obj.path_id}: bytes differ from base input")
        elif tname == "Mesh" and obj.path_id in mesh_patches:
            d = obj.parse_as_dict()
            idx_fmt = int(d.get("m_IndexFormat", 0))
            elem_size = 2 if idx_fmt == 0 else 4
            dtype = "<u2" if idx_fmt == 0 else "<u4"
            ib = bytes(d.get("m_IndexBuffer") or b"")
            for si, sm in enumerate(d.get("m_SubMeshes") or []):
                key = (obj.path_id, si)
                if key in expected_submeshes:
                    first_byte, orig_icount, new_icount, base_v, vcount, want_bytes = expected_submeshes[key]
                    if int(sm["indexCount"]) != new_icount or int(sm["firstByte"]) != first_byte:
                        raise ValueError(f"{src_assets} Mesh pid={obj.path_id} sm={si}: re-read {sm} != expected")
                    got_bytes = ib[first_byte:first_byte + new_icount * elem_size]
                    if got_bytes != want_bytes:
                        raise ValueError(f"{src_assets} Mesh pid={obj.path_id} sm={si}: index bytes mismatch on re-read")
                    tail = ib[first_byte + new_icount * elem_size:first_byte + orig_icount * elem_size]
                    if any(tail):
                        raise ValueError(f"{src_assets} Mesh pid={obj.path_id} sm={si}: trailing bytes not zeroed")
                    idx_arr = np.frombuffer(got_bytes, dtype=dtype)
                    if len(idx_arr) == 0 or len(idx_arr) % 3 != 0:
                        raise ValueError(f"{src_assets} Mesh pid={obj.path_id} sm={si}: bad index count {len(idx_arr)}")
                    eff = idx_arr.astype(np.int64) + base_v
                    if eff.min() < 0 or eff.max() >= vcount:
                        raise ValueError(
                            f"{src_assets} Mesh pid={obj.path_id} sm={si}: out-of-bounds vertex index "
                            f"[{eff.min()}, {eff.max()}] for vcount={vcount}"
                        )
                    tris = idx_arr.reshape(-1, 3)
                    if np.any((tris[:, 0] == tris[:, 1]) | (tris[:, 1] == tris[:, 2]) | (tris[:, 2] == tris[:, 0])):
                        raise ValueError(f"{src_assets} Mesh pid={obj.path_id} sm={si}: degenerate triangle found")
                elif key in untouched_submeshes:
                    orig_icount, want_slice = untouched_submeshes[key]
                    first_byte = int(sm["firstByte"])
                    if int(sm["indexCount"]) != orig_icount:
                        raise ValueError(f"{src_assets} Mesh pid={obj.path_id} sm={si}: untouched submesh indexCount changed")
                    if ib[first_byte:first_byte + orig_icount * elem_size] != want_slice:
                        raise ValueError(f"{src_assets} Mesh pid={obj.path_id} sm={si}: untouched submesh indices changed")
            checked_pids.add(obj.path_id)

    if checked_pids != set(mesh_patches):
        raise ValueError(f"{src_assets}: re-read missed patched Meshes {sorted(set(mesh_patches) - checked_pids)}")

    if verify_audio_overlay:
        import stream_audio  # noqa: E402

        orig_path = Path(orig_assets) if orig_assets is not None else Path(src_assets)
        env_orig = UnityPy.load(str(orig_path))
        orig_stream_ids = set()
        for obj in env_orig.file.objects.values():
            if obj.type.name != "AudioClip":
                continue
            clip = obj.read_typetree()
            res = clip["m_Resource"]
            if (res["m_Source"] == "resources.resource" and res["m_Size"] > (1 << 20)
                    and clip["m_LoadType"] in (0, 1)):
                orig_stream_ids.add(obj.path_id)
        if stream_audio.stream_offsets(env_check.file.objects.values()):
            raise ValueError(f"{src_assets}: large AudioClips lost streaming m_LoadType == 2")
        for obj in env_check.file.objects.values():
            if obj.path_id in orig_stream_ids and obj.read_typetree()["m_LoadType"] != 2:
                raise ValueError(f"{src_assets} AudioClip pid={obj.path_id}: lost m_LoadType == 2")

    return out_bytes


def compute_target_tris(orig_tris: int, target_tris: int, min_ratio: float,
                        target_cap: int | None = DEFAULT_TARGET_CAP) -> int:
    """Compute target triangle count for a submesh of `orig_tris` triangles.

    Uses proportional target `int(orig_tris * min_ratio)` clamped to at least
    `target_tris` and (when `target_cap` is set) at most `max(target_tris, target_cap)`,
    so medium hero props keep smooth silhouettes while huge 38k-tri meshes still
    collapse to a Vita-friendly triangle budget.
    """
    prop = int(orig_tris * min_ratio)
    if target_cap is not None and target_cap > 0:
        prop = min(prop, max(target_tris, target_cap))
    return max(target_tris, prop)


def find_repeated_static_submeshes(
    assets_file,
    *,
    repeated_min_tris: int = DEFAULT_REPEATED_MIN_TRIS,
    repeated_min_instances: int = DEFAULT_REPEATED_MIN_INSTANCES,
    repeated_min_total_tris: int = DEFAULT_REPEATED_MIN_TOTAL_TRIS,
    min_tris: int = DEFAULT_MIN_TRIS,
) -> set[tuple[int, int]]:
    """Return `(mesh_pid, submesh_idx)` pairs for high-instance repeated static-batched props.

    Finds static-batched submeshes in `Combined Mesh` assets whose individual
    triangle count is in `[repeated_min_tris, min_tris)` but whose normalized
    GameObject name + triangle count repeats at least `repeated_min_instances`
    times or totals at least `repeated_min_total_tris` triangles in the scene.
    """
    if repeated_min_tris >= min_tris or repeated_min_tris < 4:
        return set()

    go_names: dict[int, str] = {}
    mf_mesh: dict[int, int] = {}
    mr_list: list[dict] = []
    mesh_sms: dict[int, list[dict]] = {}

    for pid, obj in assets_file.objects.items():
        tname = obj.type.name
        if tname == "GameObject":
            d = obj.parse_as_dict()
            go_names[pid] = str(d.get("m_Name", ""))
        elif tname == "MeshFilter":
            d = obj.parse_as_dict()
            g = d.get("m_GameObject") or {}
            m = d.get("m_Mesh") or {}
            if (int(g.get("m_FileID", 0)) == 0 and int(g.get("m_PathID", 0)) != 0
                    and int(m.get("m_FileID", 0)) == 0 and int(m.get("m_PathID", 0)) != 0):
                mf_mesh[int(g["m_PathID"])] = int(m["m_PathID"])
        elif tname == "MeshRenderer":
            d = obj.parse_as_dict()
            sb = d.get("m_StaticBatchInfo") or {}
            if int(sb.get("subMeshCount", 0)) > 0 and d.get("m_Enabled", False):
                mr_list.append(d)
        elif tname == "Mesh":
            d = obj.parse_as_dict()
            if "Combined Mesh" in str(d.get("m_Name", "")):
                mesh_sms[pid] = d.get("m_SubMeshes") or []

    if not mesh_sms or not mr_list:
        return set()

    buckets: dict[tuple[str, int], list[tuple[int, int]]] = {}
    for mr in mr_list:
        g = mr.get("m_GameObject") or {}
        if int(g.get("m_FileID", 0)) != 0:
            continue
        gpid = int(g.get("m_PathID", 0))
        mpid = mf_mesh.get(gpid)
        if mpid is None or mpid not in mesh_sms:
            continue
        sms = mesh_sms[mpid]
        sb = mr.get("m_StaticBatchInfo") or {}
        fs = int(sb.get("firstSubMesh", 0))
        sc = int(sb.get("subMeshCount", 0))
        base_name = _CLONE_SUFFIX_RE.sub("", go_names.get(gpid, "").strip())
        if not base_name:
            continue
        for slot in range(sc):
            si = fs + slot
            if si < 0 or si >= len(sms):
                continue
            sm = sms[si]
            if int(sm.get("topology", 0)) != 0:
                continue
            tris = int(sm.get("indexCount", 0)) // 3
            if repeated_min_tris <= tris < min_tris:
                buckets.setdefault((base_name, tris), []).append((mpid, si))

    out: set[tuple[int, int]] = set()
    for (_, tris), entries in buckets.items():
        if len(entries) >= repeated_min_instances or (len(entries) * tris) >= repeated_min_total_tris:
            out.update(entries)
    return out


def _run_decimation(
    data_dir: Path,
    out_dir: Path,
    *,
    min_tris: int = DEFAULT_MIN_TRIS,
    target_tris: int = DEFAULT_TARGET_TRIS,
    target_cap: int = DEFAULT_TARGET_CAP,
    min_ratio: float = DEFAULT_MIN_RATIO,
    max_error: float = DEFAULT_MAX_ERROR,
    lock_border: bool = False,
    repeated_min_tris: int = DEFAULT_REPEATED_MIN_TRIS,
    repeated_min_instances: int = DEFAULT_REPEATED_MIN_INSTANCES,
    repeated_min_total_tris: int = DEFAULT_REPEATED_MIN_TOTAL_TRIS,
    min_area_ratio: float = MIN_AREA_RATIO,
    max_area_ratio: float = MAX_AREA_RATIO,
    max_edge_ratio: float = MAX_EDGE_RATIO,
    max_edge_diag_ratio: float = MAX_EDGE_DIAG_RATIO,
    max_chord_edge_ratio: float = MAX_CHORD_EDGE_RATIO,
    max_chord_area_ratio: float = MAX_CHORD_AREA_RATIO,
    max_chord_diag_ratio: float = MAX_CHORD_DIAG_RATIO,
    only_files: set[str] | None = None,
    cache_dir: Path | None = None,
    recorded: dict[str, dict] | None = None,
    compacted_assets_by_key: dict[str, dict] | None = None,
    pack_dir: Path | None = None,
) -> tuple[dict, list[dict]]:
    """Shared in-place QEM decimation engine used by `decimate_pack` and `decimate_dir`."""
    import numpy as np
    import UnityPy

    if min_tris < 4 or target_tris < 4 or target_tris >= min_tris:
        raise ValueError(f"invalid thresholds: min_tris={min_tris}, target_tris={target_tris}")
    if not (0.0 <= min_ratio < 1.0):
        raise ValueError(f"invalid min_ratio={min_ratio}")
    if max_error <= 0.0:
        raise ValueError(f"invalid max_error={max_error}")

    qem_exe = ensure_qem_helper(cache_dir=cache_dir)
    (
        collider_meshes,
        skinned_meshes,
        particle_meshes,
        static_readable_meshes,
        non_lightmapped_meshes,
        excluded_submeshes,
    ) = scan_mesh_references(data_dir)

    out_dir.mkdir(parents=True, exist_ok=True)
    _clear_dir(out_dir)

    decimated_entries = []
    file_stats = []
    total_meshes = 0
    total_readable_meshes = 0
    total_submeshes = 0
    total_tris_before = 0
    total_tris_after = 0
    excluded_counts: dict[str, int] = {}
    quality_rejected: dict[str, int] = {}
    compacted_assets_by_key = compacted_assets_by_key or {}
    only_keys = {f.lower() for f in only_files} if only_files is not None else None

    with QemWorker(qem_exe) as worker:
        for src_orig in iter_serialized_files(data_dir):
            if only_keys is not None and src_orig.name.lower() not in only_keys:
                continue
            try:
                env = UnityPy.load(str(src_orig))
            except Exception:  # noqa: BLE001
                continue
            af = getattr(env, "file", None)
            if af is None or not hasattr(af, "objects"):
                continue

            fname = src_orig.name
            fkey = fname.lower()
            repeated_sms = (
                find_repeated_static_submeshes(
                    af,
                    repeated_min_tris=repeated_min_tris,
                    repeated_min_instances=repeated_min_instances,
                    repeated_min_total_tris=repeated_min_total_tris,
                    min_tris=min_tris,
                )
                if fkey.startswith("level")
                else set()
            )
            mesh_patches: dict[int, dict[int, bytes]] = {}
            f_tris_before = 0
            f_tris_after = 0
            f_submeshes = 0
            f_readable_meshes = 0
            f_max_err = 0.0

            for pid in sorted(af.objects):
                obj = af.objects[pid]
                if obj.type.name != "Mesh":
                    continue
                d = obj.parse_as_dict()
                sms = d.get("m_SubMeshes") or []
                dense_sms = [
                    (si, sm) for si, sm in enumerate(sms)
                    if int(sm["topology"]) == 0 and (
                        int(sm["indexCount"]) // 3 >= min_tris
                        or (pid, si) in repeated_sms
                    )
                ]
                if not dense_sms:
                    continue

                if (fkey, int(pid), None) in excluded_submeshes:
                    excluded_counts["Wire"] = excluded_counts.get("Wire", 0) + 1
                    continue

                ok, reason = is_mesh_eligible(
                    fname, pid, d, collider_meshes, skinned_meshes,
                    static_readable_meshes=static_readable_meshes,
                    particle_meshes=particle_meshes,
                )
                if not ok:
                    excluded_counts[reason] = excluded_counts.get(reason, 0) + 1
                    continue

                idx_fmt = int(d.get("m_IndexFormat", 0))
                if idx_fmt not in (0, 1):
                    excluded_counts["UnsupportedIndexFormat"] = excluded_counts.get("UnsupportedIndexFormat", 0) + 1
                    continue
                elem_size = 2 if idx_fmt == 0 else 4
                idx_dtype = "<u2" if idx_fmt == 0 else "<u4"

                vcount, pos, nrm, uv0, uv1 = decode_vertex_attributes(data_dir, d)
                if (fkey, int(pid)) in non_lightmapped_meshes:
                    uv1 = None
                ib = bytes(d.get("m_IndexBuffer") or b"")

                sub_patches: dict[int, bytes] = {}
                for si, sm in dense_sms:
                    if is_submesh_excluded(fname, pid, si, excluded_submeshes):
                        excluded_counts["WireSubMesh"] = excluded_counts.get("WireSubMesh", 0) + 1
                        continue
                    first_byte = int(sm["firstByte"])
                    icount = int(sm["indexCount"])
                    base_v = int(sm.get("baseVertex", 0))
                    orig_tris = icount // 3
                    raw_idx = np.frombuffer(ib[first_byte:first_byte + icount * elem_size], dtype=idx_dtype)
                    eff_idx = raw_idx.astype(np.uint32) + np.uint32(base_v)
                    if orig_tris < min_tris and (pid, si) in repeated_sms:
                        tgt = compute_target_tris(
                            orig_tris,
                            min(target_tris, DEFAULT_REPEATED_TARGET_FLOOR),
                            min_ratio,
                            target_cap,
                        )
                    else:
                        tgt = compute_target_tris(orig_tris, target_tris, min_ratio, target_cap)
                    new_eff, err_used = worker.decimate(
                        pos, eff_idx, tgt,
                        nrm=nrm, uv0=uv0, uv1=uv1, world_space="Combined Mesh" in d.get("m_Name", ""),
                        max_error=max_error,
                        lock_border=lock_border,
                    )
                    new_tris = len(new_eff) // 3
                    if new_tris == 0 or new_tris >= orig_tris:
                        continue
                    q_ok, q_reason, _ = check_decimation_quality(
                        pos, eff_idx, new_eff,
                        min_area_ratio=min_area_ratio,
                        max_area_ratio=max_area_ratio,
                        max_edge_ratio=max_edge_ratio,
                        max_edge_diag_ratio=max_edge_diag_ratio,
                        max_chord_edge_ratio=max_chord_edge_ratio,
                        max_chord_area_ratio=max_chord_area_ratio,
                        max_chord_diag_ratio=max_chord_diag_ratio,
                    )
                    # If an aggressive low triangle target caused AreaCollapse, retry with
                    # progressively gentler proportional targets so thin props still simplify
                    # cleanly without losing surface area (never retry explosion rejections).
                    if not q_ok and q_reason == "AreaCollapse":
                        for fb_floor, fb_ratio in ((200, 0.25), (250, 0.45), (300, 0.65)):
                            gentle_tgt = max(tgt + 1, min(orig_tris - 1, max(fb_floor, int(orig_tris * fb_ratio))))
                            if gentle_tgt >= orig_tris:
                                continue
                            fb_eff, fb_err = worker.decimate(
                                pos, eff_idx, gentle_tgt,
                                nrm=nrm, uv0=uv0, uv1=uv1, world_space="Combined Mesh" in d.get("m_Name", ""),
                                max_error=max_error,
                                lock_border=lock_border,
                            )
                            fb_tris = len(fb_eff) // 3
                            if 0 < fb_tris < orig_tris:
                                fb_ok, fb_reason, _ = check_decimation_quality(
                                    pos, eff_idx, fb_eff,
                                    min_area_ratio=min_area_ratio,
                                    max_area_ratio=max_area_ratio,
                                    max_edge_ratio=max_edge_ratio,
                                    max_edge_diag_ratio=max_edge_diag_ratio,
                                    max_chord_edge_ratio=max_chord_edge_ratio,
                                    max_chord_area_ratio=max_chord_area_ratio,
                                    max_chord_diag_ratio=max_chord_diag_ratio,
                                )
                                if fb_ok:
                                    new_eff, err_used, new_tris = fb_eff, fb_err, fb_tris
                                    q_ok, q_reason = True, None
                                    break
                    if not q_ok:
                        quality_rejected[q_reason] = quality_rejected.get(q_reason, 0) + 1
                        continue
                    new_raw = (new_eff.astype(np.int64) - base_v)
                    if new_raw.min() < 0 or (idx_fmt == 0 and new_raw.max() > 65535):
                        raise ValueError(f"{fname} pid={pid} sm={si}: remapped index out of index-format range")
                    sub_patches[si] = np.ascontiguousarray(new_raw, dtype=idx_dtype).tobytes()
                    f_tris_before += orig_tris
                    f_tris_after += new_tris
                    f_submeshes += 1
                    f_max_err = max(f_max_err, err_used)

                if sub_patches:
                    mesh_patches[pid] = sub_patches
                    if d.get("m_IsReadable"):
                        f_readable_meshes += 1

            if not mesh_patches:
                continue

            # Compose on top of compacted/<file> if present; otherwise patch original SH_Data/<file>.
            comp_entry = compacted_assets_by_key.get(fkey)
            if comp_entry is not None and pack_dir is not None:
                base_path = (pack_dir / "compacted" / comp_entry["name"]).resolve(strict=True)
                base_sha = file_sha256(base_path)
                if base_sha != comp_entry["compacted_sha256"]:
                    raise ValueError(
                        f"compacted/{comp_entry['name']} SHA-256 mismatch ({base_sha} != {comp_entry['compacted_sha256']}): "
                        "run compact_vita_streams.py again"
                    )
                base_kind = "compacted"
                verify_audio = (fkey == "resources.assets" and comp_entry.get("audio_overlay_sha256") is not None)
            else:
                base_path = src_orig
                base_sha = recorded[fkey]["sha256"] if recorded is not None else file_sha256(src_orig)
                base_kind = "original"
                verify_audio = False

            patched_bytes = patch_assets_meshes(
                base_path, mesh_patches, orig_assets=src_orig, verify_audio_overlay=verify_audio,
            )
            dst_path = out_dir / fname
            dst_path.write_bytes(patched_bytes)
            patched_sha = hashlib.sha256(patched_bytes).hexdigest()

            orig_size = recorded[fkey]["size"] if recorded is not None else src_orig.stat().st_size
            orig_sha = recorded[fkey]["sha256"] if recorded is not None else base_sha
            entry = {
                "name": fname,
                "size": orig_size,
                "sha256": orig_sha,
                "decimated_size": len(patched_bytes),
                "decimated_sha256": patched_sha,
                "rules_sha256": DECIMATION_RULES_DIGEST,
                "base": base_kind,
                "base_sha256": base_sha,
                "meshes": len(mesh_patches),
                "readable_meshes": f_readable_meshes,
                "submeshes": f_submeshes,
                "tris_before": f_tris_before,
                "tris_after": f_tris_after,
            }
            if comp_entry is not None:
                entry["streams"] = list(comp_entry["streams"])
                if "audio_overlay_sha256" in comp_entry:
                    entry["audio_overlay_sha256"] = comp_entry["audio_overlay_sha256"]
            decimated_entries.append(entry)

            file_stats.append({
                "file": fname,
                "meshes": len(mesh_patches),
                "readable_meshes": f_readable_meshes,
                "submeshes": f_submeshes,
                "tris_before": f_tris_before,
                "tris_after": f_tris_after,
                "max_error": round(f_max_err, 5),
            })
            total_meshes += len(mesh_patches)
            total_readable_meshes += f_readable_meshes
            total_submeshes += f_submeshes
            total_tris_before += f_tris_before
            total_tris_after += f_tris_after

    decimated_entries.sort(key=lambda e: e["name"].lower())
    summary = {
        "version": DECIMATION_VERSION,
        "rules_sha256": DECIMATION_RULES_DIGEST,
        "min_tris": min_tris,
        "target_tris": target_tris,
        "target_cap": target_cap,
        "min_ratio": min_ratio,
        "max_error": max_error,
        "repeated_min_tris": DEFAULT_REPEATED_MIN_TRIS,
        "repeated_min_instances": DEFAULT_REPEATED_MIN_INSTANCES,
        "repeated_min_total_tris": DEFAULT_REPEATED_MIN_TOTAL_TRIS,
        "repeated_target_floor": DEFAULT_REPEATED_TARGET_FLOOR,
        "lock_border": lock_border,
        "min_area_ratio": min_area_ratio,
        "max_area_ratio": max_area_ratio,
        "max_edge_ratio": max_edge_ratio,
        "max_edge_diag_ratio": max_edge_diag_ratio,
        "max_chord_edge_ratio": max_chord_edge_ratio,
        "max_chord_area_ratio": max_chord_area_ratio,
        "max_chord_diag_ratio": max_chord_diag_ratio,
        "collider_meshes_excluded": len(collider_meshes),
        "skinned_meshes_excluded": len(skinned_meshes),
        "particle_meshes_excluded": len(particle_meshes),
        "wire_submeshes_excluded": len(excluded_submeshes),
        "static_readable_meshes_allowed": len(static_readable_meshes),
        "dense_meshes_excluded": excluded_counts,
        "quality_rejected": quality_rejected,
        "files_patched": len(decimated_entries),
        "meshes_decimated": total_meshes,
        "readable_meshes_decimated": total_readable_meshes,
        "submeshes_decimated": total_submeshes,
        "tris_before": total_tris_before,
        "tris_after": total_tris_after,
        "tris_saved": total_tris_before - total_tris_after,
        "files": file_stats,
    }
    return summary, decimated_entries


def decimate_dir(data_dir: Path, out_dir: Path, *,
                 min_tris: int = DEFAULT_MIN_TRIS,
                 target_tris: int = DEFAULT_TARGET_TRIS,
                 target_cap: int = DEFAULT_TARGET_CAP,
                 min_ratio: float = DEFAULT_MIN_RATIO,
                 max_error: float = DEFAULT_MAX_ERROR,
                 lock_border: bool = False,
                 only_files: set[str] | None = None,
                 cache_dir: Path | None = None) -> dict:
    """Decimate eligible static meshes directly from `data_dir` (SH_Data) into `out_dir`."""
    data_dir = Path(data_dir).resolve()
    out_dir = Path(out_dir).resolve()
    summary, _ = _run_decimation(
        data_dir,
        out_dir,
        min_tris=min_tris,
        target_tris=target_tris,
        target_cap=target_cap,
        min_ratio=min_ratio,
        max_error=max_error,
        lock_border=lock_border,
        only_files=only_files,
        cache_dir=cache_dir,
    )
    return summary


def decimate_pack(game: Path, pack_dir: Path, *,
                  min_tris: int = DEFAULT_MIN_TRIS,
                  target_tris: int = DEFAULT_TARGET_TRIS,
                  target_cap: int = DEFAULT_TARGET_CAP,
                  min_ratio: float = DEFAULT_MIN_RATIO,
                  max_error: float = DEFAULT_MAX_ERROR,
                  lock_border: bool = False,
                  radical_root: Path | None = None,
                  cache_dir: Path | None = None) -> dict:
    """Decimate eligible static meshes in-place for an existing texture substitution pack.

    Writes `<pack_dir>/decimated/<file>` and atomically updates `<pack_dir>/staging.json`.
    Composes cleanly on top of `<pack_dir>/compacted/<file>` when a file already has a
    compacted `.assets` overlay.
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
    _, digests = subst.verify_pack(pack_dir / "manifest.bin")
    if staging.get("manifest_sha256") != digests["manifest.bin"]:
        raise ValueError("staging.json manifest_sha256 does not match manifest.bin")

    # Verify top-level SH_Data files match staging.json.
    recorded = staging["files"]
    top = {p.name.lower(): p for p in sorted(data_dir.iterdir()) if p.is_file()}
    other = sorted(set(top) ^ set(recorded))
    if other:
        raise ValueError(f"SH_Data files differ from staging.json ({', '.join(other[:5])})")
    with ThreadPoolExecutor(max_workers=6) as pool:
        digests_now = dict(zip(top, pool.map(file_sha256, top.values())))
    changed = sorted(
        k for k, p in top.items()
        if p.stat().st_size != recorded[k]["size"] or digests_now[k] != recorded[k]["sha256"]
    )
    if changed:
        raise ValueError(f"SH_Data files changed since pack build: {', '.join(changed[:5])}")

    compacted_assets_by_key = {
        e["name"].lower(): e
        for e in staging.get("compacted", ())
        if e.get("kind") == "assets"
    }

    summary, decimated_entries = _run_decimation(
        data_dir,
        pack_dir / "decimated",
        min_tris=min_tris,
        target_tris=target_tris,
        target_cap=target_cap,
        min_ratio=min_ratio,
        max_error=max_error,
        lock_border=lock_border,
        cache_dir=cache_dir,
        recorded=recorded,
        compacted_assets_by_key=compacted_assets_by_key,
        pack_dir=pack_dir,
    )

    staging["decimated"] = decimated_entries
    staging["mesh_decimate"] = summary
    tmp_staging = staging_path.with_suffix(".json.tmp")
    tmp_staging.write_text(json.dumps(staging, indent=1), encoding="utf-8")
    os.replace(tmp_staging, staging_path)
    return summary


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--game", type=Path, help="folder containing SH_Data (defaults to SUPERHOT_GAME)")
    ap.add_argument("--pack", type=Path, default=REPO / "work" / "textures" / "pack",
                    help="texture substitution pack directory to update (default: work/textures/pack)")
    ap.add_argument("--out", type=Path, default=None,
                    help="standalone output directory for patched asset files (bypasses texture pack)")
    ap.add_argument("--min-tris", type=int, default=DEFAULT_MIN_TRIS,
                    help=f"minimum triangle count per submesh to decimate (default: {DEFAULT_MIN_TRIS})")
    ap.add_argument("--target-tris", type=int, default=DEFAULT_TARGET_TRIS,
                    help=f"minimum triangle target floor per decimated submesh (default: {DEFAULT_TARGET_TRIS})")
    ap.add_argument("--target-cap", type=int, default=DEFAULT_TARGET_CAP,
                    help=f"maximum proportional triangle target cap for huge submeshes (default: {DEFAULT_TARGET_CAP})")
    ap.add_argument("--min-ratio", type=float, default=DEFAULT_MIN_RATIO,
                    help=f"proportional fraction of original triangles to target (default: {DEFAULT_MIN_RATIO})")
    ap.add_argument("--max-error", type=float, default=DEFAULT_MAX_ERROR,
                    help=f"maximum normalized QEM geometric error (default: {DEFAULT_MAX_ERROR})")
    ap.add_argument("--lock-border", action="store_true",
                    help="strictly forbid collapsing open geometric border vertices even along collinear borders")
    a = ap.parse_args(argv)

    t0 = time.time()
    if a.out is not None:
        if a.game is None:
            locator = port.locate()
            game = port.installed_game(locator).resolve()
        else:
            game = a.game.resolve()
        data_dir = game if (game / "globalgamemanagers").is_file() else (game / "SH_Data")
        print(f"standalone: {data_dir} -> {a.out}", flush=True)
        try:
            summary = decimate_dir(
                data_dir,
                a.out,
                min_tris=a.min_tris,
                target_tris=a.target_tris,
                target_cap=a.target_cap,
                min_ratio=a.min_ratio,
                max_error=a.max_error,
                lock_border=a.lock_border,
            )
        except (ValueError, OSError, RuntimeError) as e:
            sys.exit(f"decimate_vita_meshes.py: {e}")
    else:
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

        try:
            summary = decimate_pack(
                game,
                a.pack,
                min_tris=a.min_tris,
                target_tris=a.target_tris,
                target_cap=a.target_cap,
                min_ratio=a.min_ratio,
                max_error=a.max_error,
                lock_border=a.lock_border,
                radical_root=radical,
            )
        except (ValueError, OSError, RuntimeError) as e:
            sys.exit(f"decimate_vita_meshes.py: {e}")

    pct = (100.0 * summary["tris_saved"] / summary["tris_before"]) if summary["tris_before"] else 0.0
    print(
        f"decimated {summary['submeshes_decimated']} submeshes across {summary['meshes_decimated']} meshes "
        f"({summary['readable_meshes_decimated']} static-readable) in {summary['files_patched']} files: "
        f"{summary['tris_before']:,} -> {summary['tris_after']:,} tris "
        f"(-{summary['tris_saved']:,}, -{pct:.1f}%) in {time.time() - t0:.1f} s"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
