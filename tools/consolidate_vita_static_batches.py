"""In-place build-time static-batch consolidator for PS Vita serialized levels.

Unity's build pipeline already static-batches SUPERHOT's static world geometry
into per-scene `Combined Mesh (root: scene)` assets (11,705 active MeshRenderers
across all 39 scenes; 431 in hallOfFame, 519 in DesperadosBar, 170 in Oldboy,
130 in CageFight, 697 in wareHouse3) with `m_IsReadable = False`. However:
- Multi-material static props (e.g. `swietlowka-01-model` Concrete + Emissive)
  interleave submeshes inside the Combined Mesh's `m_IndexBuffer`, defeating
  contiguous index-run coalescing and producing hundreds of separate draw calls.
- Keeping 400-1,800 individual static `MeshRenderer` components enabled forces
  `cull_and_sort` to walk every single sub-prop every frame on Cortex-A9.

This tool patches each `level*` file **in-place** (exact same file size, zero
extra RAM/CDRAM, zero scene-load CPU cost, bit-identical baked lightmaps):
1. Collects ONLY 100% static, active, opaque, Unity-static-batched
   (`m_StaticBatchInfo.subMeshCount > 0`, `m_StaticBatchRoot == null`,
   `topology == Triangles`, `baseVertex == 0`) `MeshRenderer`s whose
   GameObject and entire Transform ancestor chain contain ZERO dynamic,
   interactive, animated (non-null Animator controller), pickup, shatterable,
   or renderer-wrapper components.
2. Groups eligible `(MeshRenderer, mat_slot, submesh_idx)` entries by
   `(CombinedMesh, Material, LightmapIndex, Layer, ReceiveShadows, CastShadows)`.
3. For each group with `>= 2` submeshes, designates 1 keeper slot, packs all
   triangle indices of the group contiguously inside the Combined Mesh's
   existing `m_IndexBuffer` (same exact total index-buffer byte length!),
   updates the keeper `SubMesh`'s `firstByte`, `indexCount`, `firstVertex`,
   `vertexCount`, and union `localAABB`, zeros the absorbed `SubMesh` entries
   (`indexCount = 0`), and disables (`m_Enabled = 0`) every `MeshRenderer`
   that owns zero keeper slots (leaving its GameObject, Transform, and all
   Colliders completely untouched!).
4. Re-reads every patched file with UnityPy and verifies exact file size,
   strictly scoped byte diffs, untouched Texture2D/Cubemap/AudioClip/non-target
   Mesh bytes, valid in-bounds indices, zero lost triangles, and zero
   degenerate triangles.

Composes cleanly with `tools/compact_vita_streams.py`,
`tools/decimate_vita_meshes.py`, and `scripts/vita/stage_data.py`:
- With `--pack <pack_dir>`: reads each level from `decimated/` (if present),
  else `compacted/`, else original `SH_Data`, writes consolidated `level*`
  files to `<pack>/consolidated/`, and records `"consolidated"` entries in
  `staging.json` for `scripts/vita/stage_data.py`.
- With `--out <dir>`: writes consolidated `level*` files directly to `<dir>`
  (ideal for headless PC visual/draw-count verification).

    python -I tools/consolidate_vita_static_batches.py [--game <SUPERHOT folder>]
        [--pack work/textures/pack | --out work/consolidated]
        [--levels level15 level12 level13 level11]
"""

import argparse
import collections
import hashlib
import io
import json
import math
import os
import struct
import sys
import time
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
CONSOLIDATION_VERSION = 5

# Shaders verified 100% unlit (zero unity_Lightmap sampling in both stock DXBC
# and PS Vita Cg programs): static-batched slots using these shaders do not need
# to split draws by baked m_LightmapIndex.
UNLIT_NO_LIGHTMAP_SHADER_PREFIXES = (
    "XULM/Emissive",
    "XULM/Monitor screen",
)

# Cross-Combined-Mesh static consolidation spatial bucketing and vertex budget.
# Levels whose static scene diagonal exceeds SPATIAL_BUCKET_DIAG_THRESHOLD (e.g.
# huge open outdoor levels like TowerBorder / Tower2) bucket cross-CM merges into
# SPATIAL_BUCKET_CELL_SIZE-meter cells so frustum culling remains effective.
SPATIAL_BUCKET_DIAG_THRESHOLD = 160.0
SPATIAL_BUCKET_CELL_SIZE = 64.0
MAX_MERGED_CHUNK_VERTS = 65535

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

# Components on a GameObject or ANY Transform ancestor that disqualify a
# static-batched MeshRenderer from consolidation. Note: `Animator` is checked
# specially and only disqualifies when `m_Controller` is non-null (FBX imports
# attach controller-less Animators to static props in DesperadosBar, etc.).
# Keep in sync with `recovered/compat/VitaStaticBatch.cs` (`s_ExcludedTypeNames`),
# which mirrors every runtime-relevant exclusion except `HideInDisconnect`
# (handled via dedicated HideInDisconnect batches at runtime).
EXCLUDED_COMPONENTS = frozenset({
    "Rigidbody",
    "Camera",
    "Animation",
    "CharacterController",
    "ConfigurableJoint",
    "FixedJoint",
    "HingeJoint",
    "SpringJoint",
    "SkinnedMeshRenderer",
    "ParticleSystemRenderer",
    "PiotrThis",
    "Shatterable",
    "GunPickup",
    "Weapon",
    "BreakGlass",
    "ObjectRotator",
    "PejAiController",
    "PejAiBody",
    "PejAiBodyPart",
    "Switch",
    "Door",
    "Elevator",
    "Trigger",
    "Interactable",
    "EasyLookAtPlayer",
    "ObjectTransformer",
    "ObjectSinner",
    "ThrowableItem",
    "KatanaPickup",
    "SimpleMeleeWeaponPickup",
    "PejAiFactory",
    "Crosshair",
    "Crosshair2D",
    "Hoverer",
    "TerminalActivator",
    "ActivatorPickup",
    "FracturedObject",
    "RendererWrapper",
    "WindowMaker",
    "ConcreteCrystalController",
    "MonitorScreenController",
    "ExploderObject",
    "SimpleHDRAnim",
    "AnimHDRPhase",
    "MaterialSwitchEffect",
    "HideInDisconnect",
    "HideInPhotoMode",
    "GlassBreaker",
    "TunnelPart",
    "TunnelCreator",
    "SpawnerDoorController",
    "SculptureDisappearEffect",
    "SetObjectPosition",
    "DeactivateInGame",
    "DeactivateInEditor",
    "ActiveInDebugOnly",
    "DestroyRenderer",
    "PejAiSpawnerPoint",
    "RandomStartPoints",
    "PejAiSpawner",
    "EmissionOverrider",
    "FogOverrider",
    "PlatformEnableDisable",
    "Wire",
})

# Cross-object visibility-toggle MonoBehaviours that toggle a remote serialized
# target GameObject (and its entire subtree) via SetActive() at runtime without
# living in that target's ancestor chain. Any local GameObject/Transform PPtr in
# their serialized fields disqualifies that target GameObject and all of its
# descendants from consolidation.
CROSS_OBJECT_VISIBILITY_SCRIPTS = frozenset({
    "DeactivateTargetOnPlayerEnter",
    "SwitchActivityTrigger",
    "acrivateOnTrigger",
})

# Only consolidate opaque world shaders (exact prefix/name whitelist + strict
# transparent/cutout/glass/particle/fov-indep exclusion).
# Note: `XULM/Concrete DYNAMIC (ColorCorrected + ScreenSpaceStripes) 0.86 POSTBETA`
# is RenderType=Opaque and uses the exact same Vita Cg vertex/fragment shaders as
# `XULM/Concrete`; it is safe to consolidate when Unity already static-batched it
# into a Combined Mesh with identical material/lightmap/layer and zero excluded
# components on the GameObject or ancestor chain.
ALLOWED_OPAQUE_SHADER_PREFIXES = (
    "XULM/Concrete",
    "XULM/Emissive",
    "XULM/Generic Crystal",
    "XULM/Self illumin",
    "SUPERHOT/Phong",
    "Standard",
    "Legacy Shaders/Diffuse",
    "Diffuse",
    "Unlit/Color",
    "Unlit/Texture",
)

FORBIDDEN_SHADER_SUBSTRINGS = (
    "Glass",
    "glass",
    "Transparent",
    "transparent",
    "Cutout",
    "cutout",
    "Particle",
    "particle",
    "FOV INDEPENDENT",
    "fovindep",
    "Always On Top",
    "Alpha",
    "Fade",
    "Font",
    "GUI",
    "Trail",
    "2-sided",
    "Decal",
)

# MonitorScreenController static-batch consolidation:
# - MonitorScreenDistributor only calls GetComponentsInChildren<MonitorScreenController>()
#   and never touches non-controller MeshRenderers, so pure concrete/opaque props under a
#   distributor consolidate normally.
# - On static-batched MonitorScreenController MeshRenderers, slots NOT listed in
#   materialList (e.g. slot 0 XULM/Concrete console casings) are never mutated by
#   MonitorScreenController and may join cross-renderer opaque static batches.
# - Claimed XULM/Monitor screen slots merge intra-renderer (duplicate slots on one
#   console) and also cross-controller when strictly safe: single MonitorScreenController
#   with Delay <= 0, no external MonoBehaviour PPtr references, no
#   MonitorScreenDistributorSwitcher ancestor, ancestor MonitorScreenDistributor
#   MaxDelay <= 0, and identical (mesh, material, lightmap, layer, shadows, distributor,
#   overrideScreenWithCamera).
INTRA_RENDERER_MONITOR_SCRIPTS = frozenset({
    "MonitorScreenController",
})
MONITOR_SCREEN_SHADER_PREFIX = "XULM/Monitor screen"


def is_opaque_world_shader(shader_name: str) -> bool:
    if not shader_name:
        return False
    for bad in FORBIDDEN_SHADER_SUBSTRINGS:
        if bad in shader_name:
            return False
    return any(shader_name.startswith(pref) for pref in ALLOWED_OPAQUE_SHADER_PREFIXES)


def is_unlit_no_lightmap_shader(shader_name: str) -> bool:
    if not shader_name:
        return False
    return any(shader_name.startswith(pref) for pref in UNLIT_NO_LIGHTMAP_SHADER_PREFIXES)


def parse_monitor_screen_controller(raw: bytes) -> dict | None:
    """Parse `MonitorScreenController` serialized fields from raw MonoBehaviour bytes.

    Verified serialized layout of MonitorScreenController after the standard
    Unity MonoBehaviour header + 4-byte-aligned `m_Name`:
      body[0..3]:       bool overrideScreenWithCamera (u8 + 3 pad)
      body[4..7]:       int32 materialList.Length (N)
      body[8..8+4*N]:   int32[N] materialList
      body[8+4*N..+4]:  float32 Delay
      body[12+4*N..+4]: bool HasPlayedSoundAlready (u8 + 3 pad)
    Returns `None` if the payload does not match this exact layout.
    """
    if len(raw) < 32:
        return None
    name_len = struct.unpack_from("<i", raw, 28)[0]
    if name_len < 0:
        return None
    body_off = 32 + _align4(name_len)
    if body_off > len(raw) - 16:
        return None
    body = raw[body_off:]
    count = struct.unpack_from("<i", body, 4)[0]
    if count < 0 or len(body) != 16 + 4 * count:
        return None
    override_cam = bool(body[0])
    mat_list = list(struct.unpack_from(f"<{count}i", body, 8))
    delay = struct.unpack_from("<f", body, 8 + 4 * count)[0]
    return {
        "override_cam": override_cam,
        "material_list": mat_list,
        "delay": delay,
    }


def parse_monitor_screen_material_list(raw: bytes) -> list[int] | None:
    info = parse_monitor_screen_controller(raw)
    return info["material_list"] if info is not None else None


def parse_monitor_screen_distributor_max_delay(raw: bytes) -> float | None:
    """Parse `MonitorScreenDistributor.MaxDelay` from raw serialized MonoBehaviour bytes.

    Verified serialized layout after standard MonoBehaviour header + aligned `m_Name`:
      body[0..11]:   PPtr<Texture> textureOnScreen (i32 fileID, i64 pathID)
      body[12..15]:  int32 framesHorizontally
      body[16..19]:  int32 framesVertically
      body[20..23]:  int32 framesPerSecond
      body[24..27]:  int32 distributorName.Length (L), followed by aligned UTF-8 bytes
      after+0..3:    bool overrideScreenWithCamera (u8 + 3 pad)
      after+4..7:    float32 MaxDelay
      after+8..11:   bool WithSound (u8 + 3 pad)
    Returns `None` if the payload does not match (fail closed).
    """
    if len(raw) < 32:
        return None
    name_len = struct.unpack_from("<i", raw, 28)[0]
    if name_len < 0:
        return None
    body_off = 32 + _align4(name_len)
    if body_off > len(raw) - 28:
        return None
    body = raw[body_off:]
    dlen = struct.unpack_from("<i", body, 24)[0]
    if dlen < 0 or dlen > 256:
        return None
    after = 28 + _align4(dlen)
    if after + 8 > len(body):
        return None
    return float(struct.unpack_from("<f", body, after + 4)[0])


def consolidation_rules_digest() -> str:
    """Stable SHA-256 of exclusion & shader rules so stale consolidated outputs invalidate."""
    payload = {
        "version": CONSOLIDATION_VERSION,
        "excluded_components": sorted(EXCLUDED_COMPONENTS),
        "cross_object_visibility_scripts": sorted(CROSS_OBJECT_VISIBILITY_SCRIPTS),
        "allowed_opaque_shader_prefixes": list(ALLOWED_OPAQUE_SHADER_PREFIXES),
        "forbidden_shader_substrings": list(FORBIDDEN_SHADER_SUBSTRINGS),
        "intra_renderer_monitor_scripts": sorted(INTRA_RENDERER_MONITOR_SCRIPTS),
        "monitor_screen_shader_prefix": MONITOR_SCREEN_SHADER_PREFIX,
        "unlit_no_lightmap_shader_prefixes": list(UNLIT_NO_LIGHTMAP_SHADER_PREFIXES),
        "spatial_bucket_diag_threshold": SPATIAL_BUCKET_DIAG_THRESHOLD,
        "spatial_bucket_cell_size": SPATIAL_BUCKET_CELL_SIZE,
        "cross_combined_mesh_merge": True,
        "deactivate_active_shattered_instances": True,
    }
    raw = json.dumps(payload, separators=(",", ":"), sort_keys=True).encode("utf-8")
    return hashlib.sha256(raw).hexdigest()


CONSOLIDATION_RULES_DIGEST = consolidation_rules_digest()


def extract_local_target_go_ids(raw: bytes, go_ids: set[int], tf_to_go: dict[int, int]) -> set[int]:
    """Scan a serialized MonoBehaviour payload for local GameObject/Transform PPtr targets.

    Unity's little-endian MonoBehaviour header is:
      0..11:  PPtr<GameObject> m_GameObject (i32 fileID, i64 pathID)
      12..15: u8 m_Enabled + 3-byte alignment padding
      16..27: PPtr<MonoScript> m_Script (i32 fileID, i64 pathID)
      28..31: i32 m_Name length, followed by m_Name bytes aligned to 4 bytes
      body..: script-specific serialized fields (all PPtrs are 4-byte aligned).
    """
    if len(raw) < 32:
        return set()
    name_len = struct.unpack_from("<i", raw, 28)[0]
    if name_len < 0:
        return set()
    body_off = 32 + _align4(name_len)
    if body_off > len(raw) - 12:
        return set()
    targets: set[int] = set()
    for off in range(body_off, len(raw) - 11, 4):
        fid, pid = struct.unpack_from("<iq", raw, off)
        if fid == 0 and pid != 0:
            if pid in go_ids:
                targets.add(pid)
            elif pid in tf_to_go:
                targets.add(tf_to_go[pid])
    return targets


def _align4(pos: int) -> int:
    return (pos + 3) & ~3


def _typetree_node_for(obj):
    st = getattr(obj, "serialized_type", None)
    node = getattr(st, "node", None) if st is not None else None
    if node is not None:
        return node
    from UnityPy.helpers import Tpk

    return Tpk.get_typetree_node(obj.type.value, obj.version)


def _walk_mesh_node(blob: bytes, node, pos: int, out: dict, prefix: str) -> int:
    m_type = node.m_Type
    m_name = node.m_Name
    meta = getattr(node, "m_MetaFlag", 0)
    children = getattr(node, "m_Children", None) or []

    if m_type == "string":
        length = struct.unpack_from("<i", blob, pos)[0]
        pos += 4 + length
        pos = _align4(pos)
        return pos

    if m_type == "TypelessData":
        length = struct.unpack_from("<i", blob, pos)[0]
        pos += 4
        if m_name == "m_IndexBuffer":
            out["index_buf_pos"] = pos
            out["index_buf_len"] = length
        pos += length
        pos = _align4(pos)
        return pos

    if getattr(node, "m_IsArray", False) or (len(children) == 1 and children[0].m_Type == "Array"):
        arr_node = node if getattr(node, "m_IsArray", False) else children[0]
        arr_meta = getattr(arr_node, "m_MetaFlag", 0)
        count = struct.unpack_from("<i", blob, pos)[0]
        pos += 4
        elem_node = arr_node.m_Children[1]

        if m_name == "m_IndexBuffer":
            out["index_buf_pos"] = pos
            out["index_buf_len"] = count
            pos += count
            if (arr_meta & ALIGN_FLAG) or (meta & ALIGN_FLAG):
                pos = _align4(pos)
            return pos

        if m_name == "m_SubMeshes":
            submeshes = []
            for _ in range(count):
                sm_info = {}
                pos = _walk_submesh_node(blob, elem_node, pos, sm_info)
                submeshes.append(sm_info)
            out["submeshes"] = submeshes
            if (arr_meta & ALIGN_FLAG) or (meta & ALIGN_FLAG):
                pos = _align4(pos)
            return pos

        elem_size = getattr(elem_node, "m_ByteSize", -1)
        if elem_size > 0 and not (getattr(elem_node, "m_Children", None)):
            pos += count * elem_size
        else:
            for _ in range(count):
                pos = _walk_mesh_node(blob, elem_node, pos, out, prefix + m_name + "[].")
        if (arr_meta & ALIGN_FLAG) or (meta & ALIGN_FLAG):
            pos = _align4(pos)
        return pos

    if not children:
        if m_name == "m_IndexFormat" and prefix == "":
            out["index_format"] = struct.unpack_from("<i", blob, pos)[0]
        bsize = getattr(node, "m_ByteSize", -1)
        if bsize <= 0:
            raise ValueError(f"leaf node {m_type} {m_name} has invalid byte size {bsize}")
        pos += bsize
        if meta & ALIGN_FLAG:
            pos = _align4(pos)
        return pos

    child_prefix = "" if (prefix == "" and m_name == "Base") else (prefix + m_name + ".")
    for child in children:
        pos = _walk_mesh_node(blob, child, pos, out, child_prefix)
        if "index_buf_pos" in out and "submeshes" in out and prefix == "":
            break
    if meta & ALIGN_FLAG:
        pos = _align4(pos)
    return pos


def _walk_submesh_node(blob: bytes, node, pos: int, sm_info: dict) -> int:
    meta = getattr(node, "m_MetaFlag", 0)
    children = getattr(node, "m_Children", None) or []
    for child in children:
        cn = child.m_Name
        cm = getattr(child, "m_MetaFlag", 0)
        cchildren = getattr(child, "m_Children", None) or []
        if cn == "firstByte":
            sm_info["firstByte_pos"] = pos
            sm_info["firstByte"] = struct.unpack_from("<I", blob, pos)[0]
            pos += 4
        elif cn == "indexCount":
            sm_info["indexCount_pos"] = pos
            sm_info["indexCount"] = struct.unpack_from("<I", blob, pos)[0]
            pos += 4
        elif cn == "topology":
            sm_info["topology"] = struct.unpack_from("<i", blob, pos)[0]
            pos += 4
        elif cn == "baseVertex":
            sm_info["baseVertex"] = struct.unpack_from("<I", blob, pos)[0]
            pos += 4
        elif cn == "firstVertex":
            sm_info["firstVertex_pos"] = pos
            sm_info["firstVertex"] = struct.unpack_from("<I", blob, pos)[0]
            pos += 4
        elif cn == "vertexCount":
            sm_info["vertexCount_pos"] = pos
            sm_info["vertexCount"] = struct.unpack_from("<I", blob, pos)[0]
            pos += 4
        elif cn == "localAABB":
            sm_info["localAABB_pos"] = pos
            vals = struct.unpack_from("<6f", blob, pos)
            sm_info["localAABB"] = vals
            pos += 24
        elif not cchildren:
            bsize = getattr(child, "m_ByteSize", -1)
            if bsize <= 0:
                raise ValueError(f"SubMesh leaf {cn} has invalid byte size {bsize}")
            pos += bsize
        else:
            pos = _walk_mesh_node(blob, child, pos, {}, "SubMesh.")
        if cm & ALIGN_FLAG:
            pos = _align4(pos)
    if meta & ALIGN_FLAG:
        pos = _align4(pos)
    return pos


def find_mesh_consolidation_fields(blob: bytes, parsed: dict, node) -> dict:
    out = {}
    _walk_mesh_node(blob, node, 0, out, "")
    if "submeshes" not in out or "index_buf_pos" not in out:
        raise ValueError("Mesh typetree walk failed to locate m_SubMeshes and m_IndexBuffer")
    want_sms = parsed.get("m_SubMeshes") or []
    got_sms = out["submeshes"]
    if len(got_sms) != len(want_sms):
        raise ValueError(f"m_SubMeshes count mismatch: {len(got_sms)} != {len(want_sms)}")
    for si, (g, w) in enumerate(zip(got_sms, want_sms)):
        if (g["firstByte"] != int(w["firstByte"])
                or g["indexCount"] != int(w["indexCount"])
                or g["topology"] != int(w["topology"])
                or g["baseVertex"] != int(w.get("baseVertex", 0))):
            raise ValueError(f"m_SubMeshes[{si}] mismatch: {g} != {w}")
    out["index_format"] = int(parsed.get("m_IndexFormat", 0))
    want_ib = bytes(parsed.get("m_IndexBuffer") or b"")
    if out["index_buf_len"] != len(want_ib):
        raise ValueError(f"m_IndexBuffer length mismatch: {out['index_buf_len']} != {len(want_ib)}")
    if blob[out["index_buf_pos"]:out["index_buf_pos"] + len(want_ib)] != want_ib:
        raise ValueError("m_IndexBuffer byte mismatch")
    return out


def find_mesh_renderer_patch_offsets(blob: bytes, parsed: dict, node) -> tuple[int, int]:
    """Walk MeshRenderer typetree to locate `(m_Enabled_off, m_StaticBatchInfo_off)`."""
    pos = 0
    en_off = None
    sbi_off = None
    children = getattr(node, "m_Children", None) or []
    for child in children:
        cn = child.m_Name
        cm = getattr(child, "m_MetaFlag", 0)
        if cn == "m_Enabled":
            val = blob[pos]
            if bool(val) != bool(parsed.get("m_Enabled", True)):
                raise ValueError(f"MeshRenderer m_Enabled mismatch at offset {pos}: {val} != {parsed.get('m_Enabled')}")
            en_off = pos
        elif cn == "m_StaticBatchInfo":
            fs, sc = struct.unpack_from("<HH", blob, pos)
            want = parsed.get("m_StaticBatchInfo") or {}
            if fs != int(want.get("firstSubMesh", 0)) or sc != int(want.get("subMeshCount", 0)):
                raise ValueError(
                    f"MeshRenderer m_StaticBatchInfo mismatch at offset {pos}: ({fs}, {sc}) != {want}"
                )
            sbi_off = pos
            if en_off is not None:
                return en_off, sbi_off
        cchildren = getattr(child, "m_Children", None) or []
        if not cchildren:
            bsize = getattr(child, "m_ByteSize", -1)
            if bsize <= 0:
                raise ValueError(f"MeshRenderer leaf {cn} has invalid size {bsize}")
            pos += bsize
        else:
            pos = _walk_mesh_node(blob, child, pos, {}, "MeshRenderer.")
        if cm & ALIGN_FLAG:
            pos = _align4(pos)
    if en_off is None or sbi_off is None:
        raise ValueError(f"MeshRenderer typetree walk missed fields: en={en_off}, sbi={sbi_off}")
    return en_off, sbi_off


def find_mesh_renderer_enabled_offset(blob: bytes, parsed: dict, node) -> int:
    """Walk MeshRenderer typetree to find the exact byte offset of `m_Enabled`."""
    en_off, _ = find_mesh_renderer_patch_offsets(blob, parsed, node)
    return en_off


def find_mesh_filter_mesh_pptr_offset(blob: bytes, parsed: dict, node) -> int:
    """Walk MeshFilter typetree to find the exact 12-byte offset of `m_Mesh` (`<iq`)."""
    pos = 0
    children = getattr(node, "m_Children", None) or []
    for child in children:
        cn = child.m_Name
        cm = getattr(child, "m_MetaFlag", 0)
        if cn == "m_Mesh":
            fid, pid = struct.unpack_from("<iq", blob, pos)
            want = parsed.get("m_Mesh") or {}
            if fid != int(want.get("m_FileID", 0)) or pid != int(want.get("m_PathID", 0)):
                raise ValueError(f"MeshFilter m_Mesh mismatch at offset {pos}: ({fid}, {pid}) != {want}")
            return pos
        cchildren = getattr(child, "m_Children", None) or []
        if not cchildren:
            bsize = getattr(child, "m_ByteSize", -1)
            if bsize <= 0:
                raise ValueError(f"MeshFilter leaf {cn} has invalid size {bsize}")
            pos += bsize
        else:
            pos = _walk_mesh_node(blob, child, pos, {}, "MeshFilter.")
        if cm & ALIGN_FLAG:
            pos = _align4(pos)
    raise ValueError("MeshFilter typetree walk failed to locate m_Mesh")


def find_game_object_active_offset(blob: bytes, parsed: dict, node) -> int:
    """Walk GameObject typetree to find the exact 1-byte offset of `m_IsActive`."""
    pos = 0
    children = getattr(node, "m_Children", None) or []
    for child in children:
        cn = child.m_Name
        cm = getattr(child, "m_MetaFlag", 0)
        if cn == "m_IsActive":
            val = blob[pos]
            if bool(val) != bool(parsed.get("m_IsActive", False)):
                raise ValueError(f"GameObject m_IsActive mismatch at offset {pos}: {val} != {parsed.get('m_IsActive')}")
            return pos
        cchildren = getattr(child, "m_Children", None) or []
        if not cchildren:
            bsize = getattr(child, "m_ByteSize", -1)
            if bsize <= 0:
                raise ValueError(f"GameObject leaf {cn} has invalid size {bsize}")
            pos += bsize
        else:
            pos = _walk_mesh_node(blob, child, pos, {}, "GameObject.")
        if cm & ALIGN_FLAG:
            pos = _align4(pos)
    raise ValueError("GameObject typetree walk failed to locate m_IsActive")


def _align8(pos: int) -> int:
    return (pos + 7) & ~7


def _align16(pos: int) -> int:
    return (pos + 15) & ~15


def find_full_mesh_layout(blob: bytes, parsed: dict, node) -> dict:
    """Walk an entire Mesh blob to record exact byte ranges of all rebuildable sections."""
    pos = 0
    out: dict = {}
    children = getattr(node, "m_Children", None) or []
    for child in children:
        cn = child.m_Name
        cm = getattr(child, "m_MetaFlag", 0)
        start = pos
        if cn == "m_SubMeshes":
            sub_out: dict = {}
            pos = _walk_mesh_node(blob, child, pos, sub_out, "Mesh.")
            out["submeshes"] = sub_out["submeshes"]
            out["submeshes_start"] = start
            out["submeshes_end"] = pos
        elif cn == "m_IndexFormat":
            out["index_format_pos"] = pos
            out["index_format"] = struct.unpack_from("<i", blob, pos)[0]
            pos += 4
            if cm & ALIGN_FLAG:
                pos = _align4(pos)
        elif cn == "m_IndexBuffer":
            ib_out: dict = {}
            pos = _walk_mesh_node(blob, child, pos, ib_out, "Mesh.")
            out["index_buf_start"] = start
            out["index_buf_pos"] = ib_out["index_buf_pos"]
            out["index_buf_len"] = ib_out["index_buf_len"]
            out["index_buf_end"] = pos
        elif cn == "m_VertexData":
            pos = _walk_mesh_node(blob, child, pos, {}, "Mesh.")
            out["vertex_data_start"] = start
            out["vertex_data_end"] = pos
        elif cn == "m_LocalAABB":
            out["local_aabb_pos"] = pos
            out["local_aabb"] = struct.unpack_from("<6f", blob, pos)
            pos += 24
            if cm & ALIGN_FLAG:
                pos = _align4(pos)
        elif cn == "m_StreamData":
            pos = _walk_mesh_node(blob, child, pos, {}, "Mesh.")
            out["stream_data_start"] = start
            out["stream_data_end"] = pos
        else:
            cchildren = getattr(child, "m_Children", None) or []
            if not cchildren:
                bsize = getattr(child, "m_ByteSize", -1)
                if bsize <= 0:
                    raise ValueError(f"Mesh leaf {cn} has invalid byte size {bsize}")
                pos += bsize
                if cm & ALIGN_FLAG:
                    pos = _align4(pos)
            else:
                pos = _walk_mesh_node(blob, child, pos, {}, "Mesh.")

    req = (
        "submeshes_start", "submeshes_end", "index_format_pos", "index_buf_start",
        "index_buf_end", "vertex_data_start", "vertex_data_end", "local_aabb_pos",
        "stream_data_start", "stream_data_end",
    )
    for k in req:
        if k not in out:
            raise ValueError(f"Mesh full typetree walk missing {k}")
    if out["index_format"] != int(parsed.get("m_IndexFormat", 0)):
        raise ValueError(f"Mesh m_IndexFormat mismatch: {out['index_format']} != {parsed.get('m_IndexFormat')}")
    want_ib = bytes(parsed.get("m_IndexBuffer") or b"")
    if out["index_buf_len"] != len(want_ib):
        raise ValueError(f"Mesh m_IndexBuffer length mismatch: {out['index_buf_len']} != {len(want_ib)}")
    if blob[out["index_buf_pos"]:out["index_buf_pos"] + len(want_ib)] != want_ib:
        raise ValueError("Mesh m_IndexBuffer byte mismatch")
    if out["stream_data_end"] != len(blob):
        raise ValueError(f"Mesh m_StreamData did not reach end of blob ({out['stream_data_end']} != {len(blob)})")
    return out


def _pack_submeshes_section(submesh_specs: list[tuple[int, int, int, int, tuple[float, float, float, float, float, float]]]) -> bytes:
    """Pack `m_SubMeshes` vector: list of `(firstByte, indexCount, firstVertex, vertexCount, localAABB)`."""
    buf = bytearray(struct.pack("<i", len(submesh_specs)))
    for fb, ic, fv, vc, aabb in submesh_specs:
        buf += struct.pack("<IIiIII6f", fb, ic, 0, 0, fv, vc, *aabb)
    return bytes(buf)


def _pack_aligned_byte_vector(data: bytes) -> bytes:
    pad = (-len(data)) & 3
    return struct.pack("<i", len(data)) + data + (b"\x00" * pad)


def _pack_vertex_data_section(vcount: int, channels_14: list[tuple[int, int, int, int]], data: bytes) -> bytes:
    """Pack Unity 2020.3 `VertexData` (`m_VertexCount`, `m_Channels`, `m_DataSize`)."""
    buf = bytearray(struct.pack("<Ii", int(vcount), len(channels_14)))
    for st, off, fmt, dim in channels_14:
        buf += struct.pack("<BBBB", st, off, fmt, dim)
    buf += _pack_aligned_byte_vector(data)
    return bytes(buf)


def _pack_stream_data_section(offset: int, size: int, path: str) -> bytes:
    pbytes = path.encode("utf-8")
    pad = (-len(pbytes)) & 3
    return struct.pack("<QII", int(offset), int(size), len(pbytes)) + pbytes + (b"\x00" * pad)


def build_rebuilt_mesh_blob(
    template_blob: bytes,
    layout: dict,
    *,
    submesh_specs: list[tuple[int, int, int, int, tuple[float, float, float, float, float, float]]],
    index_format: int,
    index_bytes: bytes,
    vertex_data_bytes: bytes | None = None,
    local_aabb: tuple[float, float, float, float, float, float] | None = None,
    stream_data_bytes: bytes | None = None,
) -> bytes:
    """Rebuild a Mesh serialized blob by splicing updated sections into `template_blob`."""
    mid_before_ifmt = template_blob[layout["submeshes_end"]:layout["index_format_pos"]]
    between_ifmt_ib = template_blob[layout["index_format_pos"] + 4:layout["index_buf_start"]]
    between_ib_vd = template_blob[layout["index_buf_end"]:layout["vertex_data_start"]]
    vd_sec = (
        vertex_data_bytes
        if vertex_data_bytes is not None
        else template_blob[layout["vertex_data_start"]:layout["vertex_data_end"]]
    )
    between_vd_aabb = template_blob[layout["vertex_data_end"]:layout["local_aabb_pos"]]
    aabb_sec = (
        struct.pack("<6f", *local_aabb)
        if local_aabb is not None
        else template_blob[layout["local_aabb_pos"]:layout["local_aabb_pos"] + 24]
    )
    between_aabb_sd = template_blob[layout["local_aabb_pos"] + 24:layout["stream_data_start"]]
    sd_sec = (
        stream_data_bytes
        if stream_data_bytes is not None
        else template_blob[layout["stream_data_start"]:layout["stream_data_end"]]
    )
    return b"".join((
        template_blob[:layout["submeshes_start"]],
        _pack_submeshes_section(submesh_specs),
        mid_before_ifmt,
        struct.pack("<i", int(index_format)),
        between_ifmt_ib,
        _pack_aligned_byte_vector(index_bytes),
        between_ib_vd,
        vd_sec,
        between_vd_aabb,
        aabb_sec,
        between_aabb_sd,
        sd_sec,
    ))


def locate_object_info_entries(raw: bytes, af, pids: list[int]) -> dict[int, int]:
    """Locate exact byte offsets of Unity v22 24-byte `ObjectInfo` records (`<qqII`) for `pids`."""
    if af.header.version != 22 or af.header.endian != "<":
        raise ValueError(f"unsupported SerializedFile header (ver={af.header.version}, endian={af.header.endian!r})")
    data_off = int(af.header.data_offset)
    meta = raw[:data_off]
    # Locate the contiguous object table using the first object as an anchor and verifying
    # that every object in `af.objects` appears sequentially in the 24-byte entry array.
    ordered = list(af.objects.values())
    if not ordered:
        return {}
    first = ordered[0]
    pat0 = struct.pack("<qqII", int(first.path_id), int(first.byte_start) - data_off, int(first.byte_size), int(first.type_id))
    table_start = -1
    search_pos = 0
    while True:
        cand = meta.find(pat0, search_pos)
        if cand < 0:
            break
        if cand + len(ordered) * 24 <= data_off:
            # Verify middle and last entries match the 24-byte contiguous stride!
            mid_idx = len(ordered) // 2
            mid = ordered[mid_idx]
            last = ordered[-1]
            pat_mid = struct.pack(
                "<qqII", int(mid.path_id), int(mid.byte_start) - data_off, int(mid.byte_size), int(mid.type_id)
            )
            pat_last = struct.pack(
                "<qqII", int(last.path_id), int(last.byte_start) - data_off, int(last.byte_size), int(last.type_id)
            )
            mid_off = cand + mid_idx * 24
            last_off = cand + (len(ordered) - 1) * 24
            if meta[mid_off:mid_off + 24] == pat_mid and meta[last_off:last_off + 24] == pat_last:
                table_start = cand
                break
        search_pos = cand + 1
    if table_start < 0:
        raise ValueError("failed to locate Unity v22 ObjectInfo table in SerializedFile metadata")

    want_set = set(pids)
    found: dict[int, int] = {}
    for idx, o in enumerate(ordered):
        if o.path_id not in want_set:
            continue
        off = table_start + idx * 24
        got_pid, got_rel, got_sz, got_tid = struct.unpack_from("<qqII", meta, off)
        if (got_pid != int(o.path_id)
                or got_rel != int(o.byte_start) - data_off
                or got_sz != int(o.byte_size)
                or got_tid != int(o.type_id)):
            raise ValueError(f"ObjectInfo table mismatch at index {idx} for pid={o.path_id}")
        found[o.path_id] = off
    if len(found) != len(want_set):
        raise ValueError(f"missed ObjectInfo entries for pids: {sorted(want_set - set(found))}")
    return found


def _compute_stream_layout(vertex_count: int, channels: list[dict], raw_size: int) -> dict[int, tuple[int, int]]:
    max_end: dict[int, int] = {}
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
    layout: dict[int, tuple[int, int]] = {}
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


def _read_mesh_vertex_bytes(data_dir: Path, parsed: dict) -> bytes:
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


def _decode_channel_subset(
    raw: bytes,
    vertex_count: int,
    layout: dict[int, tuple[int, int]],
    channel: dict,
    used_indices,
    want_comps: int,
):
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
    sub = np.ascontiguousarray(arr[used_indices, ch_off:ch_off + byte_len])
    vals = sub.view(dtype_str).reshape(len(used_indices), dim)
    out = vals[:, :want_comps].astype(np.float32, copy=False)
    if norm is not None:
        out = out / np.float32(norm)
    return np.ascontiguousarray(out, dtype="<f4")


def _channels_tuple(mt: dict) -> tuple[tuple[int, int, int, int], ...]:
    vd = mt.get("m_VertexData") or {}
    return tuple(
        (int(c["stream"]), int(c["offset"]), int(c["format"]), int(c["dimension"]))
        for c in (vd.get("m_Channels") or [])
    )


def _canonical_layout_for_chunk(kind: str, shader_name: str, need_color: bool, need_uv0_f32: bool) -> tuple[list[tuple[int, int, int, int]], int]:
    """Return `(channels_14, stride)` for a canonical single-stream packed vertex format."""
    chs = [(0, 0, 0, 0)] * 14
    off = 0
    # 0: Position (3x f32)
    chs[0] = (0, off, 0, 3)
    off += 12
    # 1: Normal (4x f16, dim=52 = 0x34 matching Unity 2020.3)
    chs[1] = (0, off, 1, 52)
    off += 8

    is_monitor = (kind == "monitor") or shader_name.startswith(MONITOR_SCREEN_SHADER_PREFIX)
    is_emissive = shader_name.startswith("XULM/Emissive")

    if not is_monitor and not is_emissive:
        # 2: Tangent (4x f16)
        chs[2] = (0, off, 1, 4)
        off += 8

    if is_monitor or need_color:
        # 3: Color (4x UNorm8)
        chs[3] = (0, off, 2, 4)
        off += 4

    # 4: UV0 (2x f16 normally, or 2x f32 if large tiled UVs > 64)
    if need_uv0_f32:
        chs[4] = (0, off, 0, 2)
        off += 8
    else:
        chs[4] = (0, off, 1, 2)
        off += 4

    if not is_monitor and not is_emissive:
        # 5: UV1 lightmap (2x f32)
        chs[5] = (0, off, 0, 2)
        off += 8

    return chs, off


def _pack_canonical_vertices(
    src_decoded: list[dict],
    kind: str,
    shader_name: str,
) -> tuple[list[tuple[int, int, int, int]], bytes]:
    """Pack decoded vertex attribute arrays from multiple sources into one canonical stream."""
    import numpy as np

    is_monitor = (kind == "monitor") or shader_name.startswith(MONITOR_SCREEN_SHADER_PREFIX)
    is_emissive = shader_name.startswith("XULM/Emissive")

    need_color = is_monitor
    if not need_color and not is_emissive:
        for sd in src_decoded:
            col = sd["col"]
            if col is not None:
                c8 = np.clip(np.rint(col * 255.0), 0.0, 255.0).astype(np.uint8)
                if not np.all(c8 == 255):
                    need_color = True
                    break

    need_uv0_f32 = False
    for sd in src_decoded:
        uv0 = sd["uv0"]
        if uv0 is not None and len(uv0) > 0 and float(np.abs(uv0).max()) > 64.0:
            need_uv0_f32 = True
            break

    chs, stride = _canonical_layout_for_chunk(kind, shader_name, need_color, need_uv0_f32)
    total_v = sum(sd["nv"] for sd in src_decoded)
    buf = np.zeros((total_v, stride), dtype=np.uint8)
    cursor = 0
    for sd in src_decoded:
        nv = sd["nv"]
        sl = buf[cursor:cursor + nv]
        # 0: Position
        off0 = chs[0][1]
        sl[:, off0:off0 + 12] = np.ascontiguousarray(sd["pos"], dtype="<f4").view(np.uint8).reshape(nv, 12)
        # 1: Normal (4x f16 with w=0)
        off1 = chs[1][1]
        nrm4 = np.zeros((nv, 4), dtype="<f2")
        if sd["nrm"] is not None:
            nrm4[:, :3] = sd["nrm"].astype("<f2")
        else:
            nrm4[:, 1] = np.float16(1.0)
        sl[:, off1:off1 + 8] = nrm4.view(np.uint8).reshape(nv, 8)
        # 2: Tangent (4x f16)
        if chs[2][3] != 0:
            off2 = chs[2][1]
            if sd["tan"] is not None:
                tan4 = sd["tan"].astype("<f2")
            else:
                tan4 = np.zeros((nv, 4), dtype="<f2")
                tan4[:, 0] = np.float16(1.0)
                tan4[:, 3] = np.float16(1.0)
            sl[:, off2:off2 + 8] = np.ascontiguousarray(tan4, dtype="<f2").view(np.uint8).reshape(nv, 8)
        # 3: Color (4x u8)
        if chs[3][3] != 0:
            off3 = chs[3][1]
            if sd["col"] is not None:
                col4 = np.clip(np.rint(sd["col"] * 255.0), 0.0, 255.0).astype(np.uint8)
            else:
                col4 = np.full((nv, 4), 255, dtype=np.uint8)
            sl[:, off3:off3 + 4] = col4
        # 4: UV0
        off4 = chs[4][1]
        if need_uv0_f32:
            uv0_arr = sd["uv0"] if sd["uv0"] is not None else np.zeros((nv, 2), dtype="<f4")
            sl[:, off4:off4 + 8] = np.ascontiguousarray(uv0_arr, dtype="<f4").view(np.uint8).reshape(nv, 8)
        else:
            uv0_arr = sd["uv0"].astype("<f2") if sd["uv0"] is not None else np.zeros((nv, 2), dtype="<f2")
            sl[:, off4:off4 + 4] = np.ascontiguousarray(uv0_arr, dtype="<f2").view(np.uint8).reshape(nv, 4)
        # 5: UV1
        if chs[5][3] != 0:
            off5 = chs[5][1]
            uv1_arr = sd["uv1"] if sd["uv1"] is not None else np.zeros((nv, 2), dtype="<f4")
            sl[:, off5:off5 + 8] = np.ascontiguousarray(uv1_arr, dtype="<f4").view(np.uint8).reshape(nv, 8)
        cursor += nv
    return chs, buf.tobytes()


def union_aabb(aabbs: list[tuple[float, float, float, float, float, float]]) -> tuple[float, float, float, float, float, float]:
    lo_x = min(a[0] - a[3] for a in aabbs)
    lo_y = min(a[1] - a[4] for a in aabbs)
    lo_z = min(a[2] - a[5] for a in aabbs)
    hi_x = max(a[0] + a[3] for a in aabbs)
    hi_y = max(a[1] + a[4] for a in aabbs)
    hi_z = max(a[2] + a[5] for a in aabbs)
    return (
        (lo_x + hi_x) * 0.5,
        (lo_y + hi_y) * 0.5,
        (lo_z + hi_z) * 0.5,
        (hi_x - lo_x) * 0.5,
        (hi_y - lo_y) * 0.5,
        (hi_z - lo_z) * 0.5,
    )


def plan_level_consolidation(
    src_bytes: bytes,
    data_dir: Path,
    level_name: str,
) -> dict:
    """Analyze one level file and return its static-batch consolidation plan."""
    import UnityPy

    env = UnityPy.load(io.BytesIO(src_bytes))
    f = env.file
    if f.header.endian != "<":
        raise ValueError(f"{level_name}: expected little-endian serialized file")

    ext_files = {level_name: f}

    def resolve(owner: str, ptr: dict):
        fid = int(ptr.get("m_FileID", 0))
        if fid:
            ext = ext_files[owner].externals[fid - 1].name
            if ext not in ext_files:
                p = data_dir / ext
                if not p.is_file():
                    p = data_dir / "Resources" / ext
                if not p.is_file():
                    return None
                ext_files[ext] = UnityPy.load(str(p)).file
            owner = ext
        pid = int(ptr.get("m_PathID", 0))
        return (owner, pid) if pid else None

    objs = {}
    go_objs = {}
    tfs = {}
    mfs = {}
    mf_objs = {}  # go_id -> (obj_reader, parsed_dict)
    mrs = {}  # mr_pid -> (obj_reader, parsed_dict)
    mrs_by_go = collections.defaultdict(list)
    meshes = {}  # mesh_pid -> (obj_reader, parsed_dict)
    collider_meshes = set()
    comps_by_go = collections.defaultdict(set)
    cross_obj_mbs: list[tuple[str, bytes]] = []
    monitor_controllers_by_go: dict[int, list[dict | None]] = collections.defaultdict(list)
    monitor_controller_mb_to_go: dict[int, int] = {}
    monitor_distributor_delays: dict[int, list[float | None]] = collections.defaultdict(list)
    monitor_switcher_gos: set[int] = set()
    all_mbs_for_monitor_ref_scan: list[tuple[int, bytes]] = []
    scripts_cache = {}
    mat_shader_cache = {}

    for r in f.objects.values():
        k = r.type.name
        if k == "GameObject":
            go_objs[r.path_id] = r
            objs[r.path_id] = r.read_typetree()
        elif k in ("Transform", "RectTransform"):
            tfs[r.path_id] = r.read_typetree()
        elif k == "MeshFilter":
            t = r.read_typetree()
            gpid = t["m_GameObject"]["m_PathID"]
            mfs[gpid] = t["m_Mesh"]
            mf_objs[gpid] = (r, t)
        elif k == "MeshRenderer":
            t = r.read_typetree()
            mrs[r.path_id] = (r, t)
            gpid = (t.get("m_GameObject") or {}).get("m_PathID", 0)
            if gpid:
                mrs_by_go[gpid].append((r.path_id, t))
        elif k == "Mesh":
            meshes[r.path_id] = (r, r.read_typetree())
        elif k == "MeshCollider":
            t = r.read_typetree()
            mp = t.get("m_Mesh") or {}
            if int(mp.get("m_FileID", 0)) == 0 and int(mp.get("m_PathID", 0)) != 0:
                collider_meshes.add(int(mp["m_PathID"]))
        elif k == "Animator":
            t = r.read_typetree()
            if int((t.get("m_Controller") or {}).get("m_PathID", 0)) != 0:
                comps_by_go[t["m_GameObject"]["m_PathID"]].add("AnimatorWithController")
        elif k in EXCLUDED_COMPONENTS:
            t = r.read_typetree()
            go_id = (t.get("m_GameObject") or {}).get("m_PathID", 0)
            if go_id:
                comps_by_go[go_id].add(k)
        elif k == "MonoBehaviour":
            t = r.read_typetree(check_read=False)
            go_id = (t.get("m_GameObject") or {}).get("m_PathID", 0)
            if not go_id:
                continue
            raw_mb = r.get_raw_data()
            all_mbs_for_monitor_ref_scan.append((go_id, raw_mb))
            skey = resolve(level_name, t.get("m_Script") or {})
            if skey is not None:
                if skey not in scripts_cache:
                    sr = ext_files[skey[0]].objects.get(skey[1])
                    scripts_cache[skey] = sr.read_typetree().get("m_ClassName", "") if sr else ""
                cname = scripts_cache[skey]
                if cname in EXCLUDED_COMPONENTS:
                    comps_by_go[go_id].add(cname)
                if cname == "MonitorScreenController":
                    monitor_controllers_by_go[go_id].append(parse_monitor_screen_controller(raw_mb))
                    monitor_controller_mb_to_go[r.path_id] = go_id
                elif cname == "MonitorScreenDistributor":
                    monitor_distributor_delays[go_id].append(parse_monitor_screen_distributor_max_delay(raw_mb))
                elif cname == "MonitorScreenDistributorSwitcher":
                    monitor_switcher_gos.add(go_id)
                if cname in CROSS_OBJECT_VISIBILITY_SCRIPTS:
                    cross_obj_mbs.append((cname, raw_mb))

    parent_go = {}
    children_go = collections.defaultdict(list)
    tf_to_go = {}
    for tid, t in tfs.items():
        gpid = t["m_GameObject"]["m_PathID"]
        tf_to_go[tid] = gpid
        fp = (t.get("m_Father") or {}).get("m_PathID", 0)
        if fp and fp in tfs:
            pg = tfs[fp]["m_GameObject"]["m_PathID"]
            parent_go[gpid] = pg
            children_go[pg].append(gpid)

    # Exclude GameObjects (and their descendants via has_excluded_in_chain) targeted
    # by cross-object visibility-toggle scripts (e.g. DeactivateTargetOnPlayerEnter).
    cross_object_targets: dict[int, set[str]] = collections.defaultdict(set)
    if cross_obj_mbs:
        go_id_set = set(objs.keys())
        for cname, raw in cross_obj_mbs:
            for target_go_id in extract_local_target_go_ids(raw, go_id_set, tf_to_go):
                comps_by_go[target_go_id].add(f"TargetOf:{cname}")
                cross_object_targets[target_go_id].add(cname)

    # Identify any MonitorScreenController referenced directly by another MonoBehaviour
    # (e.g. cutscene script calling setScreen() on a single monitor) so it never cross-merges.
    external_monitor_targets: set[int] = set()
    if monitor_controller_mb_to_go:
        ctrl_go_set = set(monitor_controllers_by_go.keys())
        for src_go_id, raw_mb in all_mbs_for_monitor_ref_scan:
            if len(raw_mb) < 32:
                continue
            nlen = struct.unpack_from("<i", raw_mb, 28)[0]
            if nlen < 0:
                continue
            boff = 32 + _align4(nlen)
            if boff > len(raw_mb) - 12:
                continue
            for off in range(boff, len(raw_mb) - 11, 4):
                fid, pid = struct.unpack_from("<iq", raw_mb, off)
                if fid != 0 or pid == 0:
                    continue
                if pid in monitor_controller_mb_to_go:
                    tgo = monitor_controller_mb_to_go[pid]
                    if tgo != src_go_id:
                        external_monitor_targets.add(tgo)
                elif pid in ctrl_go_set and pid != src_go_id:
                    external_monitor_targets.add(pid)
                elif pid in tf_to_go and tf_to_go[pid] in ctrl_go_set and tf_to_go[pid] != src_go_id:
                    external_monitor_targets.add(tf_to_go[pid])

    def find_monitor_distributor_ancestor(go_id: int) -> tuple[int, bool, bool]:
        """Return (nearest_distributor_go_id, has_switcher_in_chain, all_delays_instant)."""
        cur = go_id
        seen = 0
        dist_go = 0
        has_switcher = False
        delays_ok = True
        while cur and seen < 256:
            if cur in monitor_switcher_gos:
                has_switcher = True
            if cur in monitor_distributor_delays:
                if not dist_go:
                    dist_go = cur
                for d in monitor_distributor_delays[cur]:
                    if d is None or d > 0.0:
                        delays_ok = False
            cur = parent_go.get(cur, 0)
            seen += 1
        return dist_go, has_switcher, delays_ok

    def is_active_in_hierarchy(go_id: int) -> bool:
        cur = go_id
        seen = 0
        while cur and seen < 256:
            go = objs.get(cur)
            if go is None or not go.get("m_IsActive", False):
                return False
            cur = parent_go.get(cur, 0)
            seen += 1
        return True

    def has_excluded_in_chain(go_id: int) -> bool:
        cur = go_id
        seen = 0
        while cur and seen < 256:
            if comps_by_go.get(cur):
                return True
            cur = parent_go.get(cur, 0)
            seen += 1
        return False

    def excluded_in_chain(go_id: int) -> set[str]:
        reasons: set[str] = set()
        cur = go_id
        seen = 0
        while cur and seen < 256:
            if comps_by_go.get(cur):
                reasons |= comps_by_go[cur]
            cur = parent_go.get(cur, 0)
            seen += 1
        return reasons

    def get_material_shader_name(mat_ptr: dict) -> str:
        mkey = resolve(level_name, mat_ptr)
        if mkey is None:
            return ""
        if mkey not in mat_shader_cache:
            mo = ext_files[mkey[0]].objects.get(mkey[1])
            sname = ""
            if mo is not None and mo.type.name == "Material":
                mt = mo.read_typetree()
                skey = resolve(mkey[0], mt.get("m_Shader") or {})
                if skey is not None:
                    so = ext_files[skey[0]].objects.get(skey[1])
                    if so is not None:
                        st = so.read_typetree()
                        pf = st.get("m_ParsedForm") or {}
                        sname = pf.get("m_Name") or st.get("m_Name") or ""
            mat_shader_cache[mkey] = sname
        return mat_shader_cache[mkey]

    # Detect broken-at-spawn `Shattered Instance` subtrees saved with m_IsActive=1
    # alongside an active intact throwable/breakable parent (e.g. Throwable Tomek
    # Ahtray Prefab in level12/26/27/31/33, which renders 26 active crystal shards
    # every frame at spawn until GunPickup.ShatterInternal activates it).
    shattered_gos_to_deactivate: list[int] = []
    shattered_shards_disabled = 0
    for gpid in sorted(objs.keys()):
        gd = objs[gpid]
        if gd.get("m_Name") != "Shattered Instance" or not gd.get("m_IsActive", False):
            continue
        if not is_active_in_hierarchy(gpid):
            continue
        if "FracturedObject" not in comps_by_go.get(gpid, ()):
            continue
        pg = parent_go.get(gpid, 0)
        if not pg or not is_active_in_hierarchy(pg):
            continue
        parent_comps = comps_by_go.get(pg, set())
        has_intact_sibling = any(
            sib != gpid
            and objs.get(sib, {}).get("m_IsActive", False)
            and any(mr.get("m_Enabled", False) for _, mr in mrs_by_go.get(sib, ()))
            for sib in children_go.get(pg, ())
        )
        if not (has_intact_sibling or ("ThrowableItem" in parent_comps) or ("GunPickup" in parent_comps)):
            continue
        # Count active enabled descendant MeshRenderers inside this Shattered Instance.
        shard_mrs = 0
        stack = list(children_go.get(gpid, ()))
        while stack:
            cur = stack.pop()
            if not objs.get(cur, {}).get("m_IsActive", False):
                continue
            for _, mr in mrs_by_go.get(cur, ()):
                if mr.get("m_Enabled", False):
                    shard_mrs += 1
            stack.extend(children_go.get(cur, ()))
        if shard_mrs > 0:
            shattered_gos_to_deactivate.append(gpid)
            shattered_shards_disabled += shard_mrs

    # Compute scene static bounding-box diagonal across all Combined Mesh submeshes
    # to decide whether Stage-2 cross-CM merging should spatially bucket cells.
    scene_lo = [math.inf, math.inf, math.inf]
    scene_hi = [-math.inf, -math.inf, -math.inf]
    for _, mt in meshes.values():
        if "Combined Mesh" not in (mt.get("m_Name") or ""):
            continue
        for sm in mt.get("m_SubMeshes") or []:
            if int(sm.get("indexCount", 0)) <= 0:
                continue
            ab = sm.get("localAABB") or {}
            c = ab.get("m_Center") or {}
            e = ab.get("m_Extent") or {}
            cx, cy, cz = float(c.get("x", 0.0)), float(c.get("y", 0.0)), float(c.get("z", 0.0))
            ex, ey, ez = float(e.get("x", 0.0)), float(e.get("y", 0.0)), float(e.get("z", 0.0))
            scene_lo[0] = min(scene_lo[0], cx - ex)
            scene_lo[1] = min(scene_lo[1], cy - ey)
            scene_lo[2] = min(scene_lo[2], cz - ez)
            scene_hi[0] = max(scene_hi[0], cx + ex)
            scene_hi[1] = max(scene_hi[1], cy + ey)
            scene_hi[2] = max(scene_hi[2], cz + ez)
    if math.isfinite(scene_lo[0]):
        scene_diag = math.sqrt(sum((scene_hi[i] - scene_lo[i]) ** 2 for i in range(3)))
    else:
        scene_diag = 0.0

    # Collect eligible static-batched (mr_pid, slot_idx, submesh_idx) grouped by
    # (mesh_pid, mat_key, eff_lm_index, layer, receive_shadows, cast_shadows), plus:
    # - Unclaimed opaque shell slots on MonitorScreenController MeshRenderers
    #   (e.g. slot 0 XULM/Concrete console casings), which join `groups` cleanly.
    # - Claimed XULM/Monitor screen slots: merged across controllers under the
    #   same distributor/override state when strictly safe (`cross_monitor_groups`),
    #   or strictly intra-renderer (`intra_renderer_groups`) otherwise.
    groups = collections.defaultdict(list)  # group_key -> list[(mr_pid, slot, sub_idx, sc)]
    group_shaders = {}  # group_key -> shader_name
    mr_slots = {}  # mr_pid -> (mesh_pid, first_sub, sub_count, eligible_slot_count)
    monitor_mrs = set()  # mr_pids with MonitorScreenController (prefer non-monitor concrete keepers)
    cross_monitor_groups = collections.defaultdict(list)  # screen_gkey -> list[(mr_pid, slot, sub_idx, sc)]
    intra_renderer_groups = {}  # (mesh_pid, mr_pid, rep_sub_idx) -> list[(mr_pid, slot, sub_idx, sc)]

    for mr_pid, (mr_obj, mr) in mrs.items():
        if not mr.get("m_Enabled", False):
            continue
        sb = mr.get("m_StaticBatchInfo") or {}
        sc = int(sb.get("subMeshCount", 0))
        if sc <= 0:
            continue
        br = mr.get("m_StaticBatchRoot") or {}
        if int(br.get("m_PathID", 0)) != 0:
            continue
        go_id = int((mr.get("m_GameObject") or {}).get("m_PathID", 0))
        if not go_id or not is_active_in_hierarchy(go_id):
            continue
        mp = mfs.get(go_id) or {}
        if int(mp.get("m_FileID", 0)) != 0:
            continue
        mesh_pid = int(mp.get("m_PathID", 0))
        if mesh_pid not in meshes or mesh_pid in collider_meshes:
            continue

        _, mt = meshes[mesh_pid]
        if "Combined Mesh" not in (mt.get("m_Name") or ""):
            continue
        if int(mt.get("m_IndexFormat", 0)) not in (0, 1):
            continue
        if int(mt.get("m_MeshCompression", 0)) != 0:
            continue
        sms = mt.get("m_SubMeshes") or []
        fs = int(sb.get("firstSubMesh", 0))
        if fs < 0 or fs + sc > len(sms):
            continue

        mats = mr.get("m_Materials") or []
        if not mats:
            continue

        lm = int(mr.get("m_LightmapIndex", 65535))
        layer = int(objs[go_id].get("m_Layer", 0))
        recv_sh = int(bool(mr.get("m_ReceiveShadows", 1)))
        cast_sh = int(mr.get("m_CastShadows", 0))

        chain_excl = excluded_in_chain(go_id)
        if chain_excl:
            # Handle MonitorScreenController renderers whose sole excluded component on
            # self/ancestors is MonitorScreenController (attached directly to go_id).
            if (
                chain_excl.issubset(INTRA_RENDERER_MONITOR_SCRIPTS)
                and go_id in monitor_controllers_by_go
            ):
                ctrl_infos = monitor_controllers_by_go[go_id]
                if ctrl_infos and all(ci is not None for ci in ctrl_infos):
                    claimed_slots: set[int] = set()
                    disjoint = True
                    per_ctrl_slots: list[list[int]] = []
                    for ci in ctrl_infos:
                        uniq_slots = sorted({s for s in ci["material_list"] if 0 <= s < sc})
                        if claimed_slots.intersection(uniq_slots):
                            disjoint = False
                            break
                        claimed_slots.update(uniq_slots)
                        per_ctrl_slots.append(uniq_slots)
                    if disjoint:
                        monitor_mrs.add(mr_pid)
                        mr_slots[mr_pid] = (mesh_pid, fs, sc, sc)

                        # 1. Unclaimed opaque world-shader shell slots (e.g. slot 0 Concrete
                        #    casing) are never touched by MonitorScreenController and safely
                        #    consolidate into the scene's static opaque batches.
                        for slot in range(sc):
                            if slot in claimed_slots:
                                continue
                            si = fs + slot
                            sm = sms[si]
                            if (
                                int(sm.get("topology", 0)) != 0
                                or int(sm.get("baseVertex", 0)) != 0
                                or int(sm.get("indexCount", 0)) == 0
                            ):
                                continue
                            mat_ptr = mats[slot] if slot < len(mats) else mats[0]
                            sname = get_material_shader_name(mat_ptr)
                            if not is_opaque_world_shader(sname):
                                continue
                            mat_key = (int(mat_ptr.get("m_FileID", 0)), int(mat_ptr.get("m_PathID", 0)))
                            eff_lm = -1 if is_unlit_no_lightmap_shader(sname) else lm
                            gkey = (mesh_pid, mat_key, eff_lm, layer, recv_sh, cast_sh)
                            group_shaders[gkey] = sname
                            groups[gkey].append((mr_pid, slot, si, sc))

                        # 2. Claimed XULM/Monitor screen slots:
                        #    Check whether cross-controller merging is strictly safe; otherwise
                        #    fall back to strictly intra-renderer duplicate-slot merging.
                        anc_dist, has_switcher, dist_delays_ok = find_monitor_distributor_ancestor(go_id)
                        can_cross_screen = (
                            len(ctrl_infos) == 1
                            and ctrl_infos[0]["delay"] <= 0.0
                            and go_id not in external_monitor_targets
                            and not has_switcher
                            and dist_delays_ok
                        )
                        used_cross = False
                        if can_cross_screen and per_ctrl_slots[0]:
                            screen_entries = []
                            seen_screen_mats = set()
                            all_screen_ok = True
                            for slot in per_ctrl_slots[0]:
                                si = fs + slot
                                sm = sms[si]
                                if int(sm.get("indexCount", 0)) == 0:
                                    continue
                                if int(sm.get("topology", 0)) != 0 or int(sm.get("baseVertex", 0)) != 0:
                                    all_screen_ok = False
                                    break
                                mat_ptr = mats[slot] if slot < len(mats) else mats[0]
                                sname = get_material_shader_name(mat_ptr)
                                if not sname.startswith(MONITOR_SCREEN_SHADER_PREFIX):
                                    all_screen_ok = False
                                    break
                                mat_key = (int(mat_ptr.get("m_FileID", 0)), int(mat_ptr.get("m_PathID", 0)))
                                seen_screen_mats.add(mat_key)
                                screen_entries.append((slot, si, mat_key))
                            if all_screen_ok and screen_entries and len(seen_screen_mats) == 1:
                                ov_cam = int(bool(ctrl_infos[0]["override_cam"]))
                                mk = next(iter(seen_screen_mats))
                                # XULM/Monitor screen is 100% unlit (zero lightmap sampling), so
                                # eff_lm = -1 merges identical screen controllers across lightmaps.
                                sgkey = (mesh_pid, mk, -1, layer, recv_sh, cast_sh, anc_dist, ov_cam)
                                for slot, si, _ in screen_entries:
                                    cross_monitor_groups[sgkey].append((mr_pid, slot, si, sc))
                                used_cross = True

                        if not used_cross and sc >= 2:
                            for uniq_slots in per_ctrl_slots:
                                by_mat: dict[tuple[int, int], list[tuple[int, int]]] = collections.defaultdict(list)
                                for slot in uniq_slots:
                                    si = fs + slot
                                    sm = sms[si]
                                    if (
                                        int(sm.get("topology", 0)) != 0
                                        or int(sm.get("baseVertex", 0)) != 0
                                        or int(sm.get("indexCount", 0)) == 0
                                    ):
                                        continue
                                    mat_ptr = mats[slot] if slot < len(mats) else mats[0]
                                    sname = get_material_shader_name(mat_ptr)
                                    if not sname.startswith(MONITOR_SCREEN_SHADER_PREFIX):
                                        continue
                                    mat_key = (int(mat_ptr.get("m_FileID", 0)), int(mat_ptr.get("m_PathID", 0)))
                                    by_mat[mat_key].append((slot, si))
                                for slot_pairs in by_mat.values():
                                    if len(slot_pairs) >= 2:
                                        rep_si = slot_pairs[0][1]
                                        intra_renderer_groups[(mesh_pid, mr_pid, rep_si)] = [
                                            (mr_pid, slot, si, sc) for slot, si in slot_pairs
                                        ]
            continue

        # Every slot of this MR must be opaque triangle topology with baseVertex==0
        # so we can cleanly reason about enabling/disabling the MR.
        slot_entries = []
        all_ok = True
        for slot in range(sc):
            si = fs + slot
            sm = sms[si]
            if int(sm.get("topology", 0)) != 0 or int(sm.get("baseVertex", 0)) != 0:
                all_ok = False
                break
            if int(sm.get("indexCount", 0)) == 0:
                continue
            mat_ptr = mats[slot] if slot < len(mats) else mats[0]
            sname = get_material_shader_name(mat_ptr)
            if not is_opaque_world_shader(sname):
                all_ok = False
                break
            mat_key = (int(mat_ptr.get("m_FileID", 0)), int(mat_ptr.get("m_PathID", 0)))
            eff_lm = -1 if is_unlit_no_lightmap_shader(sname) else lm
            gkey = (mesh_pid, mat_key, eff_lm, layer, recv_sh, cast_sh)
            slot_entries.append((gkey, sname, slot, si))

        if not all_ok or not slot_entries:
            continue
        mr_slots[mr_pid] = (mesh_pid, fs, sc, len(slot_entries))
        for gkey, sname, slot, si in slot_entries:
            group_shaders[gkey] = sname
            groups[gkey].append((mr_pid, slot, si, sc))

    # Keep only groups with >= 2 submeshes; pick 1 keeper slot per group.
    merge_groups = {gk: items for gk, items in groups.items() if len(items) >= 2}
    # Partition cross_monitor_groups into single-MR (intra-renderer) vs multi-MR (cross-controller).
    monitor_merge_groups = {}
    for sgkey, items in cross_monitor_groups.items():
        if len(items) < 2:
            continue
        unique_mrs = {it[0] for it in items}
        if len(unique_mrs) == 1:
            items_sorted = sorted(items, key=lambda x: (x[1], x[2]))
            rep_mr, _, rep_si, _ = items_sorted[0]
            intra_renderer_groups[(sgkey[0], rep_mr, rep_si)] = items_sorted
        else:
            monitor_merge_groups[sgkey] = sorted(items, key=lambda x: (x[0], x[1], x[2]))

    keeper_mrs = set()
    keeper_slot_for_group = {}  # gkey -> (rep_mr_pid, rep_slot, rep_sub_idx)
    absorbed_subs_by_mesh = collections.defaultdict(set)  # mesh_pid -> set[sub_idx]
    keeper_subs_by_mesh = collections.defaultdict(dict)  # mesh_pid -> {rep_sub_idx: list[sub_idx]}
    touched_mrs = set()

    for gk in sorted(merge_groups.keys()):
        items = sorted(merge_groups[gk], key=lambda x: (x[0] in monitor_mrs, x[3], x[0], x[2]))
        # Prefer a pure-static (non-monitor) MR with sc == 1; else pure-static keeper;
        # else any pure-static MR; else existing keeper; else first MR.
        chosen = None
        for it in items:
            if it[0] not in monitor_mrs and it[3] == 1:
                chosen = it
                break
        if chosen is None:
            for it in items:
                if it[0] not in monitor_mrs and it[0] in keeper_mrs:
                    chosen = it
                    break
        if chosen is None:
            for it in items:
                if it[0] not in monitor_mrs:
                    chosen = it
                    break
        if chosen is None:
            for it in items:
                if it[0] in keeper_mrs:
                    chosen = it
                    break
        if chosen is None:
            chosen = items[0]

        rep_mr, rep_slot, rep_si, _ = chosen
        keeper_mrs.add(rep_mr)
        keeper_slot_for_group[gk] = (rep_mr, rep_slot, rep_si)
        mesh_pid = gk[0]
        member_subs = [it[2] for it in items]
        keeper_subs_by_mesh[mesh_pid][rep_si] = member_subs
        for it in items:
            touched_mrs.add(it[0])
            if it[2] != rep_si:
                absorbed_subs_by_mesh[mesh_pid].add(it[2])

    # Fold cross-controller monitor-screen groups into the Combined Mesh submesh map.
    for sgkey in sorted(monitor_merge_groups.keys()):
        items = monitor_merge_groups[sgkey]
        # Prefer an MR already in keeper_mrs (picking its lowest claimed slot), else first MR's lowest slot.
        chosen = None
        for it in items:
            if it[0] in keeper_mrs:
                chosen = it
                break
        if chosen is None:
            chosen = items[0]
        rep_mr, rep_slot, rep_si, _ = chosen
        keeper_mrs.add(rep_mr)
        mesh_pid = sgkey[0]
        member_subs = [it[2] for it in items]
        if rep_si in keeper_subs_by_mesh[mesh_pid] or rep_si in absorbed_subs_by_mesh[mesh_pid]:
            raise ValueError(f"{level_name} mesh={mesh_pid} mr={rep_mr} sm={rep_si}: monitor group overlap")
        keeper_subs_by_mesh[mesh_pid][rep_si] = member_subs
        for it in items:
            touched_mrs.add(it[0])
            if it[2] != rep_si:
                if it[2] in keeper_subs_by_mesh[mesh_pid] or it[2] in absorbed_subs_by_mesh[mesh_pid]:
                    raise ValueError(f"{level_name} mesh={mesh_pid} mr={it[0]} sm={it[2]}: monitor group overlap")
                absorbed_subs_by_mesh[mesh_pid].add(it[2])

    # Fold strictly intra-renderer MonitorScreenController duplicate slot groups into
    # the same Combined Mesh submesh map. These renderers are NEVER disabled and NEVER
    # cross-merged with any other renderer for their screen slots.
    for (mesh_pid, mr_pid, rep_si), items in sorted(intra_renderer_groups.items()):
        member_subs = [it[2] for it in items]
        if rep_si in keeper_subs_by_mesh[mesh_pid] or rep_si in absorbed_subs_by_mesh[mesh_pid]:
            raise ValueError(f"{level_name} mesh={mesh_pid} mr={mr_pid} sm={rep_si}: intra-MR overlap with cross-MR group")
        keeper_subs_by_mesh[mesh_pid][rep_si] = member_subs
        for it in items:
            if it[2] != rep_si:
                if it[2] in keeper_subs_by_mesh[mesh_pid] or it[2] in absorbed_subs_by_mesh[mesh_pid]:
                    raise ValueError(f"{level_name} mesh={mesh_pid} mr={mr_pid} sm={it[2]}: intra-MR overlap")
                absorbed_subs_by_mesh[mesh_pid].add(it[2])

    # Safety check: an MR can be disabled ONLY if EVERY ONE of its non-empty
    # submeshes was absorbed (i.e. it owns zero keeper slots AND zero non-merged slots).
    mrs_to_disable = []
    for mr_pid in sorted(touched_mrs):
        if mr_pid in keeper_mrs:
            continue
        mesh_pid, fs, sc, _ = mr_slots[mr_pid]
        _, mt = meshes[mesh_pid]
        sms = mt.get("m_SubMeshes") or []
        all_absorbed = True
        for slot in range(sc):
            si = fs + slot
            if int(sms[si].get("indexCount", 0)) > 0 and si not in absorbed_subs_by_mesh[mesh_pid]:
                all_absorbed = False
                break
        if all_absorbed:
            mrs_to_disable.append(mr_pid)

    return {
        "af": f,
        "objs": objs,
        "go_objs": go_objs,
        "parent_go": parent_go,
        "mf_objs": mf_objs,
        "mrs": mrs,
        "mr_slots": mr_slots,
        "meshes": meshes,
        "collider_meshes": collider_meshes,
        "comps_by_go": comps_by_go,
        "cross_object_targets": cross_object_targets,
        "monitor_mrs": monitor_mrs,
        "monitor_switcher_gos": monitor_switcher_gos,
        "external_monitor_targets": external_monitor_targets,
        "all_opaque_groups": groups,
        "group_shaders": group_shaders,
        "all_cross_monitor_groups": cross_monitor_groups,
        "merge_groups": merge_groups,
        "monitor_merge_groups": monitor_merge_groups,
        "intra_renderer_groups": intra_renderer_groups,
        "keeper_mrs": keeper_mrs,
        "keeper_slot_for_group": keeper_slot_for_group,
        "absorbed_subs_by_mesh": absorbed_subs_by_mesh,
        "keeper_subs_by_mesh": keeper_subs_by_mesh,
        "touched_mrs": touched_mrs,
        "mrs_to_disable": mrs_to_disable,
        "scene_diag": scene_diag,
        "shattered_gos_to_deactivate": shattered_gos_to_deactivate,
        "shattered_shards_disabled": shattered_shards_disabled,
    }


def _sm_aabb_tuple(sm: dict) -> tuple[float, float, float, float, float, float]:
    ab = sm.get("localAABB") or {}
    c = ab.get("m_Center") or {}
    e = ab.get("m_Extent") or {}
    return (
        float(c.get("x", 0.0)),
        float(c.get("y", 0.0)),
        float(c.get("z", 0.0)),
        float(e.get("x", 0.0)),
        float(e.get("y", 0.0)),
        float(e.get("z", 0.0)),
    )


def _spatial_bucket_for_aabb(
    aabb: tuple[float, float, float, float, float, float],
    scene_diag: float,
) -> tuple[int, int, int]:
    if scene_diag <= SPATIAL_BUCKET_DIAG_THRESHOLD:
        return (0, 0, 0)
    inv = 1.0 / SPATIAL_BUCKET_CELL_SIZE
    return (
        int(math.floor(aabb[0] * inv)),
        int(math.floor(aabb[1] * inv)),
        int(math.floor(aabb[2] * inv)),
    )


def _plan_and_apply_cross_cm(
    src_bytes: bytes,
    data_dir: Path,
    level_name: str,
    plan: dict,
) -> tuple[bytes, dict] | None:
    """Attempt Stage-1 + Stage-2 (cross-Combined-Mesh) consolidation via same-size Mesh Arena repacking.

    Returns `(out_bytes, summary)` if at least 1 cross-CM draw is saved, else `None`
    (falling back cleanly to Stage-1 strictly in-place consolidation).
    """
    import numpy as np
    import UnityPy

    af = plan["af"]
    if af.header.version != 22 or af.header.endian != "<":
        return None

    meshes = plan["meshes"]
    collider_meshes = plan.get("collider_meshes", set())
    mrs = plan["mrs"]
    mf_objs = plan["mf_objs"]
    mr_slots = plan["mr_slots"]
    monitor_mrs = plan["monitor_mrs"]
    go_objs = plan["go_objs"]
    objs = plan["objs"]
    keeper_subs_by_mesh = plan["keeper_subs_by_mesh"]
    absorbed_subs_by_mesh = plan["absorbed_subs_by_mesh"]
    scene_diag = plan["scene_diag"]

    cm_pids = sorted(
        pid for pid, (_, mt) in meshes.items()
        if pid not in collider_meshes
        and "Combined Mesh" in (mt.get("m_Name") or "")
        and int(mt.get("m_IndexFormat", 0)) in (0, 1)
        and int(mt.get("m_MeshCompression", 0)) == 0
    )
    if len(cm_pids) < 2:
        return None

    # Locate the contiguous Mesh-only arena spanning all Combined Mesh objects.
    cm_objs = [meshes[pid][0] for pid in cm_pids]
    arena_start = min(int(o.byte_start) for o in cm_objs)
    arena_end = max(int(o.byte_start) + int(o.byte_size) for o in cm_objs)
    arena_objs = sorted(
        (o for o in af.objects.values() if arena_start <= int(o.byte_start) < arena_end),
        key=lambda o: int(o.byte_start),
    )
    if not arena_objs or any(o.type.name != "Mesh" for o in arena_objs):
        return None
    cm_pid_set = set(cm_pids)
    non_cm_arena_objs = [o for o in arena_objs if o.path_id not in cm_pid_set]

    # Parse full layout of every Combined Mesh once.
    cm_blobs: dict[int, bytes] = {}
    cm_layouts: dict[int, dict] = {}
    cm_vertex_raw_cache: dict[int, tuple[int, list[dict], dict[int, tuple[int, int]], bytes]] = {}
    for pid in cm_pids:
        mobj, mt = meshes[pid]
        blob = src_bytes[mobj.byte_start:mobj.byte_start + mobj.byte_size]
        node = _typetree_node_for(mobj)
        cm_blobs[pid] = blob
        cm_layouts[pid] = find_full_mesh_layout(blob, mt, node)

    def get_cm_vertices(pid: int):
        if pid not in cm_vertex_raw_cache:
            _, mt = meshes[pid]
            vd = mt.get("m_VertexData") or {}
            vc = int(vd.get("m_VertexCount", 0))
            chs = vd.get("m_Channels") or []
            raw = _read_mesh_vertex_bytes(data_dir, mt)
            lay = _compute_stream_layout(vc, chs, len(raw))
            cm_vertex_raw_cache[pid] = (vc, chs, lay, raw)
        return cm_vertex_raw_cache[pid]

    # Build Stage-1 consolidated units (both multi-MR Stage-1 groups AND eligible singletons!)
    # keyed by cross-CM grouping key (dropping mesh_pid, adding spatial_bucket).
    # Each unit represents one Stage-1 draw slot inside one source Combined Mesh.
    cross_buckets: dict[tuple, list[dict]] = collections.defaultdict(list)
    used_subs_in_units: set[tuple[int, int]] = set()

    def register_stage1_units(src_groups: dict, kind: str):
        for gkey in sorted(src_groups.keys()):
            items = src_groups[gkey]
            if not items:
                continue
            mesh_pid = gkey[0]
            if mesh_pid not in cm_pid_set:
                continue
            _, mt = meshes[mesh_pid]
            sms = mt.get("m_SubMeshes") or []
            # Determine Stage-1 keeper submesh & member submeshes for this group.
            if kind == "opaque":
                shader_name = plan["group_shaders"].get(gkey, "")
                if gkey in plan["keeper_slot_for_group"]:
                    rep_mr, rep_slot, rep_si = plan["keeper_slot_for_group"][gkey]
                else:
                    rep_mr, rep_slot, rep_si, _ = items[0]
                member_subs = [it[2] for it in items]
                base_cross_key = ("opaque",) + gkey[1:]
            else:
                shader_name = MONITOR_SCREEN_SHADER_PREFIX
                # Find the Stage-1 keeper (if >=2 items) or sole item.
                rep_item = None
                for it in items:
                    if it[2] in keeper_subs_by_mesh.get(mesh_pid, {}):
                        rep_item = it
                        break
                if rep_item is None:
                    rep_item = items[0]
                rep_mr, rep_slot, rep_si, _ = rep_item
                member_subs = [it[2] for it in items]
                base_cross_key = ("monitor",) + gkey[1:]

            if any((mesh_pid, si) in used_subs_in_units for si in member_subs):
                continue

            aabbs = [_sm_aabb_tuple(sms[si]) for si in member_subs if int(sms[si].get("indexCount", 0)) > 0]
            if not aabbs:
                continue
            u_aabb = union_aabb(aabbs)
            sbucket = _spatial_bucket_for_aabb(u_aabb, scene_diag)
            cross_key = base_cross_key + (sbucket,)
            used_subs_in_units.update((mesh_pid, si) for si in member_subs)
            cross_buckets[cross_key].append({
                "kind": kind,
                "shader_name": shader_name,
                "mesh_pid": mesh_pid,
                "rep_mr": rep_mr,
                "rep_slot": rep_slot,
                "rep_si": rep_si,
                "items": list(items),
                "member_subs": member_subs,
                "aabb": u_aabb,
            })

    register_stage1_units(plan["all_opaque_groups"], "opaque")
    register_stage1_units(plan["all_cross_monitor_groups"], "monitor")

    def mr_can_switch_mesh(mr_pid: int, kept_slots_in_chunk: set[int]) -> bool:
        """True iff switching `mr_pid`'s MeshFilter.m_Mesh will not strand any active slot in its old CM."""
        if mr_pid not in mr_slots:
            return False
        _, mr = mrs[mr_pid]
        go_id = int((mr.get("m_GameObject") or {}).get("m_PathID", 0))
        if go_id not in mf_objs:
            return False
        mesh_pid, fs, sc, _ = mr_slots[mr_pid]
        _, mt = meshes[mesh_pid]
        sms = mt.get("m_SubMeshes") or []
        absorbed = absorbed_subs_by_mesh.get(mesh_pid, set())
        for slot in range(sc):
            if slot in kept_slots_in_chunk:
                continue
            si = fs + slot
            if int(sms[si].get("indexCount", 0)) > 0 and si not in absorbed:
                return False
        return True

    used_keeper_mrs: set[int] = set()

    def pick_chunk_keeper(units: list[dict], kind: str) -> tuple[int, int, int] | None:
        """Pick an eligible `(mr_pid, slot, sc)` keeper that can safely switch MeshFilter.m_Mesh."""
        # Map each MR appearing in this chunk to the slots of that MR covered by this chunk.
        mr_chunk_slots: dict[int, set[int]] = collections.defaultdict(set)
        all_items: list[tuple[int, int, int, int]] = []
        for u in units:
            for it in u["items"]:
                mr_chunk_slots[it[0]].add(it[1])
                all_items.append(it)
        if kind == "opaque":
            all_items.sort(key=lambda x: (x[0] in monitor_mrs, x[3], x[0], x[1], x[2]))
        else:
            all_items.sort(key=lambda x: (x[3], x[0], x[1], x[2]))
        for mr_pid, slot, _, sc in all_items:
            if mr_pid in used_keeper_mrs:
                continue
            if kind == "opaque" and mr_pid in monitor_mrs:
                continue
            if mr_can_switch_mesh(mr_pid, mr_chunk_slots[mr_pid]):
                return (mr_pid, slot, sc)
        return None

    # Build candidate cross-CM merged chunks (each <= 65,535 compacted vertices, >= 2 distinct source CMs).
    candidates: list[dict] = []
    for cross_key in sorted(cross_buckets.keys()):
        units = cross_buckets[cross_key]
        if len({u["mesh_pid"] for u in units}) < 2:
            continue

        # Extract compacted unique vertices & local indices for each unit.
        unit_geom = []
        for u in units:
            mpid = u["mesh_pid"]
            _, mt = meshes[mpid]
            idx_fmt = int(mt.get("m_IndexFormat", 0))
            elem_size = 2 if idx_fmt == 0 else 4
            idx_dtype = "<u2" if idx_fmt == 0 else "<u4"
            ib = bytes(mt.get("m_IndexBuffer") or b"")
            sms = mt.get("m_SubMeshes") or []
            idx_parts = []
            for si in u["member_subs"]:
                sm = sms[si]
                fb = int(sm["firstByte"])
                ic = int(sm["indexCount"])
                if ic > 0:
                    idx_parts.append(np.frombuffer(ib[fb:fb + ic * elem_size], dtype=idx_dtype).astype(np.uint32))
            if not idx_parts:
                continue
            raw_idx = np.concatenate(idx_parts) if len(idx_parts) > 1 else idx_parts[0]
            used_v, local_idx = np.unique(raw_idx, return_inverse=True)
            if len(used_v) > MAX_MERGED_CHUNK_VERTS:
                # Single unit exceeds 16-bit vertex limit; cannot merge into 16-bit cross-CM chunk.
                continue
            unit_geom.append((u, used_v, local_idx.astype(np.uint32)))

        if len({ug[0]["mesh_pid"] for ug in unit_geom}) < 2:
            continue

        # Bin-pack units into 16-bit vertex chunks (<= 65,535 vertices per chunk).
        # Sort smallest-first so tiny ProBuilder islands pair cleanly with larger CMs.
        unit_geom.sort(key=lambda ug: (len(ug[1]), ug[0]["mesh_pid"], ug[0]["rep_si"]))
        bins: list[list[tuple]] = []
        bin_vcounts: list[int] = []
        for ug in unit_geom:
            nv = len(ug[1])
            placed = False
            for bi, cur_v in enumerate(bin_vcounts):
                if cur_v + nv <= MAX_MERGED_CHUNK_VERTS:
                    bins[bi].append(ug)
                    bin_vcounts[bi] += nv
                    placed = True
                    break
            if not placed:
                bins.append([ug])
                bin_vcounts.append(nv)

        for b_ugs in bins:
            if len({ug[0]["mesh_pid"] for ug in b_ugs}) < 2:
                continue
            b_units = [ug[0] for ug in b_ugs]
            kind = b_units[0]["kind"]
            shader_name = b_units[0]["shader_name"]
            keeper = pick_chunk_keeper(b_units, kind)
            if keeper is None:
                continue
            keeper_mr, keeper_slot, keeper_sc = keeper

            # Check if all source CMs in this chunk share an identical single-stream vertex layout.
            src_chs = {_channels_tuple(meshes[u["mesh_pid"]][1]) for u in b_units}
            same_single_stream = False
            if len(src_chs) == 1:
                ch0 = next(iter(src_chs))
                active_streams = {c[0] for c in ch0 if (c[3] & 0x0F) != 0}
                if len(active_streams) == 1:
                    same_single_stream = True

            # Concatenate vertices & remap 16-bit indices.
            v_off = 0
            merged_idx_parts = []
            merged_aabbs = []
            if same_single_stream and kind == "opaque" and not shader_name.startswith("XULM/Emissive"):
                ch_list = list(next(iter(src_chs)))
                vbyte_parts = []
                for u, used_v, local_idx in b_ugs:
                    vc, _, lay, raw_v = get_cm_vertices(u["mesh_pid"])
                    s_idx = next(iter(lay))
                    s_off, stride = lay[s_idx]
                    arr = np.frombuffer(memoryview(raw_v)[s_off:s_off + stride * vc], dtype=np.uint8).reshape(vc, stride)
                    vbyte_parts.append(np.ascontiguousarray(arr[used_v]).tobytes())
                    merged_idx_parts.append((local_idx + v_off).astype("<u2"))
                    v_off += len(used_v)
                    merged_aabbs.append(u["aabb"])
                vbytes = b"".join(vbyte_parts)
                channels_14 = ch_list
            else:
                src_decoded = []
                for u, used_v, local_idx in b_ugs:
                    vc, chs, lay, raw_v = get_cm_vertices(u["mesh_pid"])

                    def dec_ch(ci: int, comps: int):
                        if ci >= len(chs) or (int(chs[ci]["dimension"]) & 0x0F) == 0:
                            return None
                        return _decode_channel_subset(raw_v, vc, lay, chs[ci], used_v, comps)

                    pos = dec_ch(0, 3)
                    if pos is None:
                        raise ValueError(f"{level_name} mesh={u['mesh_pid']}: missing Position channel")
                    src_decoded.append({
                        "nv": len(used_v),
                        "pos": pos,
                        "nrm": dec_ch(1, 3),
                        "tan": dec_ch(2, 4),
                        "col": dec_ch(3, 4),
                        "uv0": dec_ch(4, 2),
                        "uv1": dec_ch(5, 2),
                    })
                    merged_idx_parts.append((local_idx + v_off).astype("<u2"))
                    v_off += len(used_v)
                    merged_aabbs.append(u["aabb"])
                channels_14, vbytes = _pack_canonical_vertices(src_decoded, kind, shader_name)

            idx_u16 = np.concatenate(merged_idx_parts) if len(merged_idx_parts) > 1 else merged_idx_parts[0]
            draws_saved_here = len(b_units) - 1
            used_keeper_mrs.add(keeper_mr)
            candidates.append({
                "cross_key": cross_key,
                "kind": kind,
                "shader_name": shader_name,
                "channels_14": tuple(channels_14),
                "vcount": v_off,
                "vbytes": vbytes,
                "ibytes": np.ascontiguousarray(idx_u16, dtype="<u2").tobytes(),
                "icount": len(idx_u16),
                "aabb": union_aabb(merged_aabbs),
                "keeper_mr": keeper_mr,
                "keeper_slot": keeper_slot,
                "keeper_sc": keeper_sc,
                "units": b_units,
                "draws_saved": draws_saved_here,
            })

    if not candidates:
        return None

    # Arena budgeter: evaluate any subset of accepted cross-CM candidates and build exact
    # arena Mesh blobs if they fit within [arena_start, arena_end) using freed CM path_ids.
    data_off = int(af.header.data_offset)
    non_cm_blobs = [(o.path_id, src_bytes[o.byte_start:o.byte_start + o.byte_size]) for o in non_cm_arena_objs]

    def build_arena_for_subset(accepted: list[dict]):
        if not accepted:
            return None
        moved_subs_by_cm: dict[int, set[int]] = collections.defaultdict(set)
        for c in accepted:
            for u in c["units"]:
                moved_subs_by_cm[u["mesh_pid"]].update(u["member_subs"])

        # Partition original Combined Meshes into kept (still have >=1 active submesh) vs empty (freed host pids).
        kept_cm_specs: dict[int, tuple[list, bytes, int, int, tuple]] = {}
        empty_cm_pids: list[int] = []
        for pid in cm_pids:
            _, mt = meshes[pid]
            layout = cm_layouts[pid]
            sms = layout["submeshes"]
            idx_fmt = layout["index_format"]
            elem_size = 2 if idx_fmt == 0 else 4
            orig_ib = cm_blobs[pid][layout["index_buf_pos"]:layout["index_buf_pos"] + layout["index_buf_len"]]
            vcount = int((mt.get("m_VertexData") or {}).get("m_VertexCount", 0))
            keepers = keeper_subs_by_mesh.get(pid, {})
            absorbed = absorbed_subs_by_mesh.get(pid, set())
            moved = moved_subs_by_cm.get(pid, set())

            new_ib_chunks = []
            new_ib_off = 0
            new_sms = []
            active_aabbs = []
            has_any_active = False

            for si, sm in enumerate(sms):
                orig_ic = int(sm["indexCount"])
                orig_fb = int(sm["firstByte"])
                if si in absorbed or si in moved or orig_ic == 0:
                    new_sms.append((0, 0, 0, 0, (0.0, 0.0, 0.0, 0.0, 0.0, 0.0)))
                    continue
                if si in keepers:
                    members = [m_si for m_si in keepers[si] if m_si not in moved]
                    cat = bytearray()
                    aabbs = []
                    min_v, max_v = vcount, 0
                    for m_si in members:
                        msm = sms[m_si]
                        m_fb = int(msm["firstByte"])
                        m_ic = int(msm["indexCount"])
                        cat.extend(orig_ib[m_fb:m_fb + m_ic * elem_size])
                        aabbs.append(msm["localAABB"])
                        if m_ic > 0:
                            fv, vc = int(msm["firstVertex"]), int(msm["vertexCount"])
                            min_v = min(min_v, fv)
                            max_v = max(max_v, fv + vc)
                    chunk = bytes(cat)
                    ic = len(chunk) // elem_size
                    u_ab = union_aabb(aabbs) if aabbs else sm["localAABB"]
                    fv_out = min_v if min_v < max_v else int(sm["firstVertex"])
                    vc_out = (max_v - min_v) if min_v < max_v else int(sm["vertexCount"])
                    new_sms.append((new_ib_off, ic, fv_out, vc_out, u_ab))
                    new_ib_chunks.append(chunk)
                    new_ib_off += len(chunk)
                    if ic > 0:
                        has_any_active = True
                        active_aabbs.append(u_ab)
                else:
                    chunk = orig_ib[orig_fb:orig_fb + orig_ic * elem_size]
                    new_sms.append((new_ib_off, orig_ic, int(sm["firstVertex"]), int(sm["vertexCount"]), sm["localAABB"]))
                    new_ib_chunks.append(chunk)
                    new_ib_off += len(chunk)
                    has_any_active = True
                    active_aabbs.append(sm["localAABB"])

            if not has_any_active:
                empty_cm_pids.append(pid)
            else:
                kept_cm_specs[pid] = (
                    new_sms,
                    b"".join(new_ib_chunks),
                    idx_fmt,
                    vcount,
                    union_aabb(active_aabbs),
                )

        # Group accepted cross-CM chunks by channels_14 into host Combined Mesh bins (<= 65,535 verts each).
        by_layout: dict[tuple, list[dict]] = collections.defaultdict(list)
        for c in accepted:
            by_layout[c["channels_14"]].append(c)

        host_bins: list[tuple[tuple, list[dict]]] = []
        for ch_key in sorted(by_layout.keys()):
            chunks_l = sorted(by_layout[ch_key], key=lambda x: (-x["vcount"], x["keeper_mr"]))
            l_bins: list[list[dict]] = []
            l_vc: list[int] = []
            for c in chunks_l:
                placed = False
                for bi, cur_v in enumerate(l_vc):
                    if cur_v + c["vcount"] <= MAX_MERGED_CHUNK_VERTS:
                        l_bins[bi].append(c)
                        l_vc[bi] += c["vcount"]
                        placed = True
                        break
                if not placed:
                    l_bins.append([c])
                    l_vc.append(c["vcount"])
            for lb in l_bins:
                host_bins.append((ch_key, lb))

        if len(host_bins) > len(empty_cm_pids):
            return None

        # Build exact serialized bytes for every CM (kept, host, and unused empty stub).
        rebuilt_cms: dict[int, bytes] = {}
        rebuilt_cm_verify: dict[int, tuple[int, int, list]] = {}  # pid -> (vcount, idx_fmt, sms_specs)
        keeper_redirects: dict[int, tuple[int, int, int]] = {}  # mr_pid -> (host_cm_pid, new_first_submesh, sc)

        for pid, (new_sms, new_ib, idx_fmt, vcount, u_ab) in kept_cm_specs.items():
            blob = build_rebuilt_mesh_blob(
                cm_blobs[pid],
                cm_layouts[pid],
                submesh_specs=new_sms,
                index_format=idx_fmt,
                index_bytes=new_ib,
                local_aabb=u_ab,
            )
            rebuilt_cms[pid] = blob
            rebuilt_cm_verify[pid] = (vcount, idx_fmt, new_sms)

        empty_sd = _pack_stream_data_section(0, 0, "")
        for bi, (ch_key, lb) in enumerate(host_bins):
            host_pid = empty_cm_pids[bi]
            host_sms = []
            host_ib_parts = []
            host_vb_parts = []
            host_aabbs = []
            v_cursor = 0
            ib_cursor = 0
            for c in lb:
                new_fs = len(host_sms)
                if c["keeper_mr"] in keeper_redirects:
                    raise ValueError(f"{level_name}: duplicate cross-CM keeper MR pid={c['keeper_mr']}")
                keeper_redirects[c["keeper_mr"]] = (host_pid, new_fs, c["keeper_sc"])
                # Shift chunk indices by v_cursor for this shared host CM!
                if v_cursor == 0:
                    shifted_ib = c["ibytes"]
                else:
                    arr = np.frombuffer(c["ibytes"], dtype="<u2").astype(np.uint32) + np.uint32(v_cursor)
                    shifted_ib = np.ascontiguousarray(arr, dtype="<u2").tobytes()
                for s in range(c["keeper_sc"]):
                    if s == c["keeper_slot"]:
                        host_sms.append((ib_cursor, c["icount"], v_cursor, c["vcount"], c["aabb"]))
                        host_ib_parts.append(shifted_ib)
                        ib_cursor += len(shifted_ib)
                        host_aabbs.append(c["aabb"])
                    else:
                        host_sms.append((0, 0, 0, 0, (0.0, 0.0, 0.0, 0.0, 0.0, 0.0)))
                host_vb_parts.append(c["vbytes"])
                v_cursor += c["vcount"]

            vd_sec = _pack_vertex_data_section(v_cursor, list(ch_key), b"".join(host_vb_parts))
            u_ab = union_aabb(host_aabbs)
            blob = build_rebuilt_mesh_blob(
                cm_blobs[host_pid],
                cm_layouts[host_pid],
                submesh_specs=host_sms,
                index_format=0,
                index_bytes=b"".join(host_ib_parts),
                vertex_data_bytes=vd_sec,
                local_aabb=u_ab,
                stream_data_bytes=empty_sd,
            )
            rebuilt_cms[host_pid] = blob
            rebuilt_cm_verify[host_pid] = (v_cursor, 0, host_sms)

        # Unused emptied CM pids become tiny empty stubs (freeing .resS CDRAM on Vita!).
        empty_vd = _pack_vertex_data_section(0, [(0, 0, 0, 0)] * 14, b"")
        for unused_pid in empty_cm_pids[len(host_bins):]:
            blob = build_rebuilt_mesh_blob(
                cm_blobs[unused_pid],
                cm_layouts[unused_pid],
                submesh_specs=[],
                index_format=0,
                index_bytes=b"",
                vertex_data_bytes=empty_vd,
                local_aabb=(0.0, 0.0, 0.0, 0.0, 0.0, 0.0),
                stream_data_bytes=empty_sd,
            )
            rebuilt_cms[unused_pid] = blob
            rebuilt_cm_verify[unused_pid] = (0, 0, [])

        cursor_check = arena_start
        for _, raw_blob in non_cm_blobs:
            cursor_check = _align8(cursor_check - data_off) + data_off + len(raw_blob)
        for pid in cm_pids:
            cursor_check = _align8(cursor_check - data_off) + data_off + len(rebuilt_cms[pid])
        if cursor_check > arena_end:
            return None
        host_cm_pids = set(empty_cm_pids[:len(host_bins)])
        return rebuilt_cms, rebuilt_cm_verify, keeper_redirects, moved_subs_by_cm, host_cm_pids

    # Start with all candidates; if over arena capacity, drop lowest draws-per-byte chunks until it fits.
    selected = list(candidates)
    selected.sort(key=lambda c: (c["draws_saved"] / max(1, len(c["vbytes"])), c["draws_saved"], -len(c["vbytes"])))
    built = build_arena_for_subset(selected)
    while built is None and selected:
        selected.pop(0)  # drop lowest draws-saved-per-byte candidate
        built = build_arena_for_subset(selected)
    if built is None or not selected:
        return None

    rebuilt_cms, rebuilt_cm_verify, keeper_redirects, moved_subs_by_cm, host_cm_pids = built
    host_cm_count = len(host_cm_pids)

    # Recompute Stage-1 + Stage-2 totals and disabled MRs!
    cross_cm_draws_saved = sum(c["draws_saved"] for c in selected)
    cross_cm_monitor_saved = sum(c["draws_saved"] for c in selected if c["kind"] == "monitor")

    final_keeper_mrs = set(plan["keeper_mrs"])
    final_touched_mrs = set(plan["touched_mrs"])
    # Remove any Stage-1 keeper MR whose slot got absorbed into a different Stage-2 keeper!
    moved_keeper_mrs = set()
    for c in selected:
        final_keeper_mrs.add(c["keeper_mr"])
        for u in c["units"]:
            for it in u["items"]:
                final_touched_mrs.add(it[0])
            if u["rep_mr"] != c["keeper_mr"]:
                moved_keeper_mrs.add(u["rep_mr"])

    # Determine which MRs still own any active kept submesh!
    active_keeper_mrs = set(keeper_redirects.keys())
    for mr_pid in final_touched_mrs:
        if mr_pid in active_keeper_mrs:
            continue
        mesh_pid, fs, sc, _ = mr_slots[mr_pid]
        _, mt = meshes[mesh_pid]
        sms = mt.get("m_SubMeshes") or []
        absorbed = absorbed_subs_by_mesh.get(mesh_pid, set())
        moved = moved_subs_by_cm.get(mesh_pid, set())
        for slot in range(sc):
            si = fs + slot
            if int(sms[si].get("indexCount", 0)) > 0 and si not in absorbed and si not in moved:
                active_keeper_mrs.add(mr_pid)
                break

    mrs_to_disable = sorted(mr_pid for mr_pid in final_touched_mrs if mr_pid not in active_keeper_mrs)
    disabled_mr_set = set(mrs_to_disable)

    # Compute original total indices across all Combined Meshes for strict triangle-conservation verification.
    orig_total_cm_indices = 0
    for pid in cm_pids:
        orig_total_cm_indices += sum(int(sm["indexCount"]) for sm in cm_layouts[pid]["submeshes"])

    # Pack the Mesh Arena and patch ObjectInfo entries, MeshFilter, MeshRenderer, and Shattered Instance GOs.
    out = bytearray(src_bytes)
    patched_spans: list[tuple[int, int]] = [(arena_start, arena_end)]
    arena_pids = [o.path_id for o in arena_objs]
    obj_info_offsets = locate_object_info_entries(src_bytes, af, arena_pids)

    cursor = arena_start
    new_non_cm_starts: dict[int, int] = {}
    for pid, raw_blob in non_cm_blobs:
        cursor = _align8(cursor - data_off) + data_off
        out[cursor:cursor + len(raw_blob)] = raw_blob
        new_non_cm_starts[pid] = cursor
        oi_off = obj_info_offsets[pid]
        struct.pack_into("<qI", out, oi_off + 8, cursor - data_off, len(raw_blob))
        patched_spans.append((oi_off + 8, oi_off + 20))
        cursor += len(raw_blob)

    for pid in cm_pids:
        blob = rebuilt_cms[pid]
        cursor = _align8(cursor - data_off) + data_off
        if cursor + len(blob) > arena_end:
            raise ValueError(f"{level_name}: arena overflow packing CM pid={pid} ({cursor + len(blob)} > {arena_end})")
        out[cursor:cursor + len(blob)] = blob
        oi_off = obj_info_offsets[pid]
        struct.pack_into("<qI", out, oi_off + 8, cursor - data_off, len(blob))
        patched_spans.append((oi_off + 8, oi_off + 20))
        cursor += len(blob)

    if cursor < arena_end:
        out[cursor:arena_end] = b"\x00" * (arena_end - cursor)

    # Patch cross-CM keeper MeshFilter.m_Mesh and MeshRenderer.m_StaticBatchInfo.
    for mr_pid, (host_pid, new_fs, sc) in sorted(keeper_redirects.items()):
        mr_obj, mr = mrs[mr_pid]
        mr_blob = src_bytes[mr_obj.byte_start:mr_obj.byte_start + mr_obj.byte_size]
        _, sbi_off = find_mesh_renderer_patch_offsets(mr_blob, mr, _typetree_node_for(mr_obj))
        sbi_abs = mr_obj.byte_start + sbi_off
        struct.pack_into("<HH", out, sbi_abs, new_fs, sc)
        patched_spans.append((sbi_abs, sbi_abs + 4))

        go_id = int((mr.get("m_GameObject") or {}).get("m_PathID", 0))
        mf_obj, mf_dict = mf_objs[go_id]
        mf_blob = src_bytes[mf_obj.byte_start:mf_obj.byte_start + mf_obj.byte_size]
        mesh_pptr_off = find_mesh_filter_mesh_pptr_offset(mf_blob, mf_dict, _typetree_node_for(mf_obj))
        mp_abs = mf_obj.byte_start + mesh_pptr_off
        struct.pack_into("<iq", out, mp_abs, 0, host_pid)
        patched_spans.append((mp_abs, mp_abs + 12))

    # Patch m_Enabled = 0 on every disabled MeshRenderer.
    for mr_pid in mrs_to_disable:
        mr_obj, mr = mrs[mr_pid]
        mr_blob = src_bytes[mr_obj.byte_start:mr_obj.byte_start + mr_obj.byte_size]
        en_off = find_mesh_renderer_enabled_offset(mr_blob, mr, _typetree_node_for(mr_obj))
        en_abs = mr_obj.byte_start + en_off
        out[en_abs] = 0
        patched_spans.append((en_abs, en_abs + 1))

    # Patch m_IsActive = 0 on every broken-at-spawn Shattered Instance GameObject.
    shattered_gos = plan["shattered_gos_to_deactivate"]
    for gpid in shattered_gos:
        gobj = go_objs[gpid]
        gblob = src_bytes[gobj.byte_start:gobj.byte_start + gobj.byte_size]
        act_off = find_game_object_active_offset(gblob, objs[gpid], _typetree_node_for(gobj))
        act_abs = gobj.byte_start + act_off
        out[act_abs] = 0
        patched_spans.append((act_abs, act_abs + 1))

    # Verification 1: exact file size unchanged & ONLY recorded spans differ.
    if len(out) != len(src_bytes):
        raise ValueError(f"{level_name}: file size changed ({len(out)} != {len(src_bytes)})")
    patched_spans.sort()
    merged_spans: list[tuple[int, int]] = []
    for s, e in patched_spans:
        if merged_spans and s <= merged_spans[-1][1]:
            merged_spans[-1] = (merged_spans[-1][0], max(merged_spans[-1][1], e))
        else:
            merged_spans.append((s, e))
    pos = 0
    for s, e in merged_spans:
        if out[pos:s] != src_bytes[pos:s]:
            raise ValueError(f"{level_name}: unexpected byte diff outside patch spans before {s}")
        pos = e
    if out[pos:] != src_bytes[pos:]:
        raise ValueError(f"{level_name}: unexpected byte diff outside patch spans after {pos}")

    # Verification 2: full UnityPy round-trip verification!
    out_bytes = bytes(out)
    env_check = UnityPy.load(io.BytesIO(out_bytes))
    non_cm_orig_map = dict(non_cm_blobs)
    expected_mf_host: dict[int, int] = {}
    for mr_pid, (host_pid, _, _) in keeper_redirects.items():
        _, mr = mrs[mr_pid]
        go_id = int((mr.get("m_GameObject") or {}).get("m_PathID", 0))
        mf_obj, _ = mf_objs[go_id]
        expected_mf_host[mf_obj.path_id] = host_pid
    checked_cms = set()
    checked_disabled = set()
    checked_redirects = set()
    checked_mf_redirects = set()
    checked_shattered = set()
    host_active_subs: set[tuple[int, int]] = set()
    covered_host_subs: set[tuple[int, int]] = set()
    got_total_cm_indices = 0
    shattered_set = set(shattered_gos)

    for obj in env_check.file.objects.values():
        tname = obj.type.name
        s, e = int(obj.byte_start), int(obj.byte_start) + int(obj.byte_size)
        if tname in ("Texture2D", "Cubemap", "AudioClip"):
            if out_bytes[s:e] != src_bytes[s:e]:
                raise ValueError(f"{level_name} {tname} pid={obj.path_id}: unexpected byte modification")
        elif tname == "Mesh" and obj.path_id in non_cm_orig_map:
            if out_bytes[s:e] != non_cm_orig_map[obj.path_id]:
                raise ValueError(f"{level_name} non-CM Mesh pid={obj.path_id}: bytes corrupted during arena repack")
        elif tname == "Mesh" and obj.path_id not in cm_pid_set:
            if out_bytes[s:e] != src_bytes[s:e]:
                raise ValueError(f"{level_name} Mesh pid={obj.path_id}: unexpected byte modification")
        elif tname == "Mesh" and obj.path_id in cm_pid_set:
            want_vc, want_fmt, want_sms = rebuilt_cm_verify[obj.path_id]
            d = obj.parse_as_dict()
            got_vc = int((d.get("m_VertexData") or {}).get("m_VertexCount", 0))
            if got_vc != want_vc or int(d.get("m_IndexFormat", 0)) != want_fmt:
                raise ValueError(f"{level_name} CM pid={obj.path_id}: header mismatch on re-read")
            elem_size = 2 if want_fmt == 0 else 4
            dtype = "<u2" if want_fmt == 0 else "<u4"
            ib = bytes(d.get("m_IndexBuffer") or b"")
            got_sms = d.get("m_SubMeshes") or []
            if len(got_sms) != len(want_sms):
                raise ValueError(f"{level_name} CM pid={obj.path_id}: submesh count mismatch")
            for si, (sm, wsm) in enumerate(zip(got_sms, want_sms)):
                w_fb, w_ic, _, _, _ = wsm
                if int(sm["firstByte"]) != w_fb or int(sm["indexCount"]) != w_ic:
                    raise ValueError(f"{level_name} CM pid={obj.path_id} sm={si}: re-read mismatch")
                got_total_cm_indices += w_ic
                if w_ic > 0:
                    if obj.path_id in host_cm_pids:
                        host_active_subs.add((obj.path_id, si))
                    arr = np.frombuffer(ib[w_fb:w_fb + w_ic * elem_size], dtype=dtype)
                    if len(arr) != w_ic or len(arr) % 3 != 0:
                        raise ValueError(f"{level_name} CM pid={obj.path_id} sm={si}: bad index length")
                    if int(arr.max()) >= want_vc:
                        raise ValueError(f"{level_name} CM pid={obj.path_id} sm={si}: index >= vcount")
            checked_cms.add(obj.path_id)
        elif tname == "MeshFilter" and obj.path_id in expected_mf_host:
            mp = obj.parse_as_dict().get("m_Mesh") or {}
            want_host = expected_mf_host[obj.path_id]
            if int(mp.get("m_FileID", -1)) != 0 or int(mp.get("m_PathID", -1)) != want_host:
                raise ValueError(f"{level_name} keeper MF pid={obj.path_id}: m_Mesh mismatch ({mp} != {want_host})")
            checked_mf_redirects.add(obj.path_id)
        elif tname == "MeshRenderer" and obj.path_id in disabled_mr_set:
            if obj.parse_as_dict().get("m_Enabled", True):
                raise ValueError(f"{level_name} MR pid={obj.path_id}: still enabled on re-read")
            checked_disabled.add(obj.path_id)
        elif tname == "MeshRenderer" and obj.path_id in keeper_redirects:
            d = obj.parse_as_dict()
            host_pid, new_fs, sc = keeper_redirects[obj.path_id]
            sb = d.get("m_StaticBatchInfo") or {}
            if not d.get("m_Enabled", False) or int(sb.get("firstSubMesh", -1)) != new_fs or int(sb.get("subMeshCount", -1)) != sc:
                raise ValueError(f"{level_name} keeper MR pid={obj.path_id}: StaticBatchInfo mismatch")
            for slot in range(sc):
                covered_host_subs.add((host_pid, new_fs + slot))
            checked_redirects.add(obj.path_id)
        elif tname == "GameObject" and obj.path_id in shattered_set:
            if obj.parse_as_dict().get("m_IsActive", True):
                raise ValueError(f"{level_name} Shattered Instance GO pid={obj.path_id}: still active on re-read")
            checked_shattered.add(obj.path_id)

    if checked_cms != cm_pid_set:
        raise ValueError(f"{level_name}: missed CM verification")
    if checked_disabled != disabled_mr_set:
        raise ValueError(f"{level_name}: missed disabled MR verification")
    if checked_redirects != set(keeper_redirects):
        raise ValueError(f"{level_name}: missed keeper redirect verification")
    if checked_mf_redirects != set(expected_mf_host):
        raise ValueError(f"{level_name}: missed keeper MeshFilter redirect verification")
    if not host_active_subs.issubset(covered_host_subs):
        orphaned = sorted(host_active_subs - covered_host_subs)
        raise ValueError(f"{level_name}: orphaned active submeshes in host CM(s): {orphaned[:5]}")
    if checked_shattered != shattered_set:
        raise ValueError(f"{level_name}: missed shattered GO verification")
    if got_total_cm_indices != orig_total_cm_indices:
        raise ValueError(
            f"{level_name}: global Combined Mesh index conservation failed "
            f"({got_total_cm_indices} != {orig_total_cm_indices})"
        )

    merge_groups = plan["merge_groups"]
    monitor_merge_groups = plan["monitor_merge_groups"]
    intra_groups = plan["intra_renderer_groups"]
    cross_before = sum(len(items) for items in merge_groups.values())
    cross_after = len(merge_groups)
    mon_before = sum(len(items) for items in monitor_merge_groups.values())
    mon_after = len(monitor_merge_groups)
    intra_before = sum(len(items) for items in intra_groups.values())
    intra_after = len(intra_groups)
    stage1_saved = (cross_before - cross_after) + (mon_before - mon_after) + (intra_before - intra_after)
    stage1_mon_saved = (mon_before - mon_after) + (intra_before - intra_after)
    total_saved = stage1_saved + cross_cm_draws_saved
    submeshes_before = cross_before + mon_before + intra_before + cross_cm_draws_saved
    submeshes_after = submeshes_before - total_saved

    return out_bytes, {
        "level": level_name,
        "meshes_patched": len(cm_pids),
        "host_meshes": host_cm_count,
        "renderers_disabled": len(disabled_mr_set),
        "submeshes_before": submeshes_before,
        "submeshes_after": submeshes_after,
        "draws_saved": total_saved,
        "cross_cm_draws_saved": cross_cm_draws_saved,
        "monitor_draws_saved": stage1_mon_saved + cross_cm_monitor_saved,
        "intra_renderer_draws_saved": intra_before - intra_after,
        "shattered_gos_deactivated": len(shattered_gos),
        "shattered_shards_disabled": plan["shattered_shards_disabled"],
    }


def consolidate_level_bytes(
    src_bytes: bytes,
    data_dir: Path,
    level_name: str,
    *,
    min_saved_draws: int = 1,
) -> tuple[bytes, dict]:
    """Consolidate Unity static-batched Combined Meshes in-place within one level file.

    Runs Stage-1 per-Combined-Mesh consolidation + Stage-2 cross-Combined-Mesh
    consolidation (with spatial bucketing and exact-same-size Mesh Arena repacking)
    and deactivates broken-at-spawn `Shattered Instance` subtrees.

    Returns `(patched_bytes, summary)`. If fewer than `min_saved_draws` draws
    would be saved AND zero shattered instances are deactivated, returns
    `(src_bytes, summary)` unchanged.
    """
    import numpy as np
    import UnityPy

    plan = plan_level_consolidation(src_bytes, data_dir, level_name)
    shattered_gos = plan["shattered_gos_to_deactivate"]
    shattered_shards = plan["shattered_shards_disabled"]

    # Try Stage-1 + Stage-2 cross-Combined-Mesh consolidation first!
    cross_res = _plan_and_apply_cross_cm(src_bytes, data_dir, level_name, plan)
    if cross_res is not None:
        out_bytes, summary = cross_res
        if summary["draws_saved"] >= min_saved_draws or summary["shattered_gos_deactivated"] > 0:
            return out_bytes, summary
        return src_bytes, summary

    merge_groups = plan["merge_groups"]
    monitor_merge_groups = plan["monitor_merge_groups"]
    intra_groups = plan["intra_renderer_groups"]
    if not merge_groups and not monitor_merge_groups and not intra_groups and not shattered_gos:
        return src_bytes, {
            "level": level_name,
            "meshes_patched": 0,
            "host_meshes": 0,
            "renderers_disabled": 0,
            "submeshes_before": 0,
            "submeshes_after": 0,
            "draws_saved": 0,
            "cross_cm_draws_saved": 0,
            "monitor_draws_saved": 0,
            "intra_renderer_draws_saved": 0,
            "shattered_gos_deactivated": 0,
            "shattered_shards_disabled": 0,
        }

    mrs = plan["mrs"]
    meshes = plan["meshes"]
    go_objs = plan["go_objs"]
    objs = plan["objs"]
    keeper_subs_by_mesh = plan["keeper_subs_by_mesh"]
    absorbed_subs_by_mesh = plan["absorbed_subs_by_mesh"]
    mrs_to_disable = plan["mrs_to_disable"]

    cross_before = sum(len(items) for items in merge_groups.values())
    cross_after = len(merge_groups)
    mon_before = sum(len(items) for items in monitor_merge_groups.values())
    mon_after = len(monitor_merge_groups)
    intra_before = sum(len(items) for items in intra_groups.values())
    intra_after = len(intra_groups)
    submeshes_before = cross_before + mon_before + intra_before
    submeshes_after = cross_after + mon_after + intra_after
    monitor_draws_saved = (mon_before - mon_after) + (intra_before - intra_after)
    intra_draws_saved = intra_before - intra_after
    draws_saved = submeshes_before - submeshes_after
    if draws_saved < min_saved_draws and not shattered_gos:
        return src_bytes, {
            "level": level_name,
            "meshes_patched": 0,
            "host_meshes": 0,
            "renderers_disabled": 0,
            "submeshes_before": submeshes_before,
            "submeshes_after": submeshes_after,
            "draws_saved": 0,
            "cross_cm_draws_saved": 0,
            "monitor_draws_saved": 0,
            "intra_renderer_draws_saved": 0,
            "shattered_gos_deactivated": 0,
            "shattered_shards_disabled": 0,
        }

    # Build in-place patches!
    out = bytearray(src_bytes)
    patched_spans: list[tuple[int, int]] = []
    expected_meshes = {}  # mesh_pid -> (total_tris_before, new_sm_map)

    for mesh_pid in sorted(keeper_subs_by_mesh.keys()):
        mesh_obj, mt = meshes[mesh_pid]
        blob = src_bytes[mesh_obj.byte_start:mesh_obj.byte_start + mesh_obj.byte_size]
        node = _typetree_node_for(mesh_obj)
        fields = find_mesh_consolidation_fields(blob, mt, node)

        idx_fmt = fields["index_format"]
        elem_size = 2 if idx_fmt == 0 else 4
        ib_abs = mesh_obj.byte_start + fields["index_buf_pos"]
        ib_len = fields["index_buf_len"]
        orig_ib = src_bytes[ib_abs:ib_abs + ib_len]
        sms = fields["submeshes"]
        vcount = int((mt.get("m_VertexData") or {}).get("m_VertexCount", 0))

        keepers = keeper_subs_by_mesh[mesh_pid]
        absorbed = absorbed_subs_by_mesh[mesh_pid]

        new_ib_chunks = []
        new_ib_offset = 0
        new_sm_specs = {}  # si -> (firstByte, indexCount, firstVertex, vertexCount, localAABB)
        orig_total_indices = 0
        new_total_indices = 0

        for si, sm in enumerate(sms):
            orig_ic = int(sm["indexCount"])
            orig_fb = int(sm["firstByte"])
            orig_total_indices += orig_ic

            if si in absorbed:
                new_sm_specs[si] = (0, 0, 0, 0, (0.0, 0.0, 0.0, 0.0, 0.0, 0.0))
                continue

            if si in keepers:
                members = keepers[si]
                cat = bytearray()
                aabbs = []
                min_v = vcount
                max_v = 0
                for m_si in members:
                    msm = sms[m_si]
                    m_fb = int(msm["firstByte"])
                    m_ic = int(msm["indexCount"])
                    m_bytes = m_ic * elem_size
                    if m_fb + m_bytes > ib_len:
                        raise ValueError(f"{level_name} mesh={mesh_pid} sm={m_si}: slice exceeds m_IndexBuffer")
                    cat.extend(orig_ib[m_fb:m_fb + m_bytes])
                    aabbs.append(msm["localAABB"])
                    if m_ic > 0:
                        fv = int(msm["firstVertex"])
                        vc = int(msm["vertexCount"])
                        if fv < min_v:
                            min_v = fv
                        if fv + vc > max_v:
                            max_v = fv + vc
                chunk = bytes(cat)
                ic = len(chunk) // elem_size
                u_aabb = union_aabb(aabbs) if aabbs else sm["localAABB"]
                fv_out = min_v if min_v < max_v else int(sm["firstVertex"])
                vc_out = (max_v - min_v) if min_v < max_v else int(sm["vertexCount"])
                new_sm_specs[si] = (new_ib_offset, ic, fv_out, vc_out, u_aabb)
                new_ib_chunks.append(chunk)
                new_ib_offset += len(chunk)
                new_total_indices += ic
            else:
                orig_bytes = orig_ic * elem_size
                if orig_fb + orig_bytes > ib_len:
                    raise ValueError(f"{level_name} mesh={mesh_pid} sm={si}: slice exceeds m_IndexBuffer")
                chunk = orig_ib[orig_fb:orig_fb + orig_bytes]
                new_sm_specs[si] = (
                    new_ib_offset,
                    orig_ic,
                    int(sm["firstVertex"]),
                    int(sm["vertexCount"]),
                    sm["localAABB"],
                )
                new_ib_chunks.append(chunk)
                new_ib_offset += len(chunk)
                new_total_indices += orig_ic

        if new_total_indices != orig_total_indices:
            raise ValueError(
                f"{level_name} mesh={mesh_pid}: total index count changed ({new_total_indices} != {orig_total_indices})"
            )
        new_ib = b"".join(new_ib_chunks)
        if len(new_ib) > ib_len:
            raise ValueError(f"{level_name} mesh={mesh_pid}: new index buffer {len(new_ib)} > original {ib_len}")
        if len(new_ib) < ib_len:
            new_ib = new_ib + b"\0" * (ib_len - len(new_ib))

        # Patch SubMesh fields in-place.
        for si, sm in enumerate(sms):
            fb, ic, fv, vc, aabb = new_sm_specs[si]
            fb_abs = mesh_obj.byte_start + sm["firstByte_pos"]
            ic_abs = mesh_obj.byte_start + sm["indexCount_pos"]
            fv_abs = mesh_obj.byte_start + sm["firstVertex_pos"]
            vc_abs = mesh_obj.byte_start + sm["vertexCount_pos"]
            ab_abs = mesh_obj.byte_start + sm["localAABB_pos"]
            struct.pack_into("<I", out, fb_abs, fb)
            struct.pack_into("<I", out, ic_abs, ic)
            struct.pack_into("<I", out, fv_abs, fv)
            struct.pack_into("<I", out, vc_abs, vc)
            struct.pack_into("<6f", out, ab_abs, *aabb)
            patched_spans.extend([
                (fb_abs, fb_abs + 4),
                (ic_abs, ic_abs + 4),
                (fv_abs, fv_abs + 4),
                (vc_abs, vc_abs + 4),
                (ab_abs, ab_abs + 24),
            ])

        # Patch m_IndexBuffer in-place.
        out[ib_abs:ib_abs + ib_len] = new_ib
        patched_spans.append((ib_abs, ib_abs + ib_len))
        expected_meshes[mesh_pid] = (orig_total_indices, vcount, idx_fmt, new_sm_specs)

    # Patch m_Enabled = 0 on every disabled MeshRenderer.
    disabled_mr_set = set(mrs_to_disable)
    for mr_pid in mrs_to_disable:
        mr_obj, mr = mrs[mr_pid]
        blob = src_bytes[mr_obj.byte_start:mr_obj.byte_start + mr_obj.byte_size]
        node = _typetree_node_for(mr_obj)
        en_off = find_mesh_renderer_enabled_offset(blob, mr, node)
        en_abs = mr_obj.byte_start + en_off
        out[en_abs] = 0
        patched_spans.append((en_abs, en_abs + 1))

    # Patch m_IsActive = 0 on every broken-at-spawn Shattered Instance GameObject.
    shattered_set = set(shattered_gos)
    for gpid in shattered_gos:
        gobj = go_objs[gpid]
        gblob = src_bytes[gobj.byte_start:gobj.byte_start + gobj.byte_size]
        act_off = find_game_object_active_offset(gblob, objs[gpid], _typetree_node_for(gobj))
        act_abs = gobj.byte_start + act_off
        out[act_abs] = 0
        patched_spans.append((act_abs, act_abs + 1))

    # Verification 1: exact file size unchanged & ONLY recorded spans differ.
    if len(out) != len(src_bytes):
        raise ValueError(f"{level_name}: file size changed ({len(out)} != {len(src_bytes)})")
    patched_spans.sort()
    merged_spans = []
    for s, e in patched_spans:
        if merged_spans and s <= merged_spans[-1][1]:
            merged_spans[-1] = (merged_spans[-1][0], max(merged_spans[-1][1], e))
        else:
            merged_spans.append((s, e))
    cursor = 0
    for s, e in merged_spans:
        if out[cursor:s] != src_bytes[cursor:s]:
            raise ValueError(f"{level_name}: unexpected byte diff outside patch spans before {s}")
        cursor = e
    if out[cursor:] != src_bytes[cursor:]:
        raise ValueError(f"{level_name}: unexpected byte diff outside patch spans after {cursor}")

    # Verification 2: re-read patched bytes with UnityPy & verify integrity.
    out_bytes = bytes(out)
    env_check = UnityPy.load(io.BytesIO(out_bytes))
    checked_meshes = set()
    checked_disabled = set()
    checked_shattered = set()
    for obj in env_check.file.objects.values():
        tname = obj.type.name
        s, e = obj.byte_start, obj.byte_start + obj.byte_size
        if tname in ("Texture2D", "Cubemap", "AudioClip") or (tname == "Mesh" and obj.path_id not in expected_meshes):
            if out_bytes[s:e] != src_bytes[s:e]:
                raise ValueError(f"{level_name} {tname} pid={obj.path_id}: unexpected byte modification")
        elif tname == "Mesh" and obj.path_id in expected_meshes:
            want_tot, vcount, idx_fmt, want_sms = expected_meshes[obj.path_id]
            d = obj.parse_as_dict()
            elem_size = 2 if idx_fmt == 0 else 4
            dtype = "<u2" if idx_fmt == 0 else "<u4"
            ib = bytes(d.get("m_IndexBuffer") or b"")
            got_tot = 0
            for si, sm in enumerate(d.get("m_SubMeshes") or []):
                w_fb, w_ic, _, _, _ = want_sms[si]
                if int(sm["firstByte"]) != w_fb or int(sm["indexCount"]) != w_ic:
                    raise ValueError(f"{level_name} Mesh pid={obj.path_id} sm={si}: re-read mismatch")
                got_tot += w_ic
                if w_ic > 0:
                    arr = np.frombuffer(ib[w_fb:w_fb + w_ic * elem_size], dtype=dtype)
                    if len(arr) != w_ic or len(arr) % 3 != 0:
                        raise ValueError(f"{level_name} Mesh pid={obj.path_id} sm={si}: bad index length {len(arr)}")
                    if int(arr.max()) >= vcount:
                        raise ValueError(f"{level_name} Mesh pid={obj.path_id} sm={si}: index >= vcount")
            if got_tot != want_tot:
                raise ValueError(f"{level_name} Mesh pid={obj.path_id}: total indices {got_tot} != {want_tot}")
            checked_meshes.add(obj.path_id)
        elif tname == "MeshRenderer" and obj.path_id in disabled_mr_set:
            d = obj.parse_as_dict()
            if d.get("m_Enabled", True):
                raise ValueError(f"{level_name} MeshRenderer pid={obj.path_id}: still enabled on re-read")
            checked_disabled.add(obj.path_id)
        elif tname == "GameObject" and obj.path_id in shattered_set:
            if obj.parse_as_dict().get("m_IsActive", True):
                raise ValueError(f"{level_name} Shattered Instance GO pid={obj.path_id}: still active on re-read")
            checked_shattered.add(obj.path_id)

    if checked_meshes != set(expected_meshes):
        raise ValueError(f"{level_name}: missed verification of patched Meshes")
    if checked_disabled != disabled_mr_set:
        raise ValueError(f"{level_name}: missed verification of disabled MeshRenderers")
    if checked_shattered != shattered_set:
        raise ValueError(f"{level_name}: missed verification of deactivated Shattered Instance GOs")

    return out_bytes, {
        "level": level_name,
        "meshes_patched": len(expected_meshes),
        "host_meshes": 0,
        "renderers_disabled": len(disabled_mr_set),
        "submeshes_before": submeshes_before,
        "submeshes_after": submeshes_after,
        "draws_saved": draws_saved,
        "cross_cm_draws_saved": 0,
        "monitor_draws_saved": monitor_draws_saved,
        "intra_renderer_draws_saved": intra_draws_saved,
        "shattered_gos_deactivated": len(shattered_gos),
        "shattered_shards_disabled": shattered_shards,
    }


def file_sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def run_consolidation(
    data_dir: Path,
    *,
    pack_dir: Path | None = None,
    out_dir: Path | None = None,
    levels: list[str] | None = None,
) -> list[dict]:
    if pack_dir is None and out_dir is None:
        raise ValueError("specify either pack_dir or out_dir")
    if pack_dir is not None and out_dir is not None:
        raise ValueError("specify only one of pack_dir or out_dir")

    staging = None
    dec_by_name = {}
    comp_by_name = {}
    if pack_dir is not None:
        staging_path = pack_dir / "staging.json"
        if not staging_path.is_file():
            raise FileNotFoundError(f"missing {staging_path}: run tools/build_vita_textures.py first")
        staging = json.loads(staging_path.read_text(encoding="utf-8"))
        for e in staging.get("decimated", ()):
            dec_by_name[e["name"].lower()] = e
        for e in staging.get("compacted", ()):
            if e.get("kind") == "assets":
                comp_by_name[e["name"].lower()] = e
        dest_dir = pack_dir / "consolidated"
    else:
        dest_dir = out_dir

    dest_dir.mkdir(parents=True, exist_ok=True)

    if levels:
        target_levels = list(levels)
    else:
        target_levels = sorted(
            (p.name for p in data_dir.iterdir() if p.is_file() and p.name.startswith("level") and p.name[5:].isdigit()),
            key=lambda n: int(n[5:]),
        )

    summaries = []
    consolidated_entries = []
    t0 = time.monotonic()

    for lv in target_levels:
        orig_path = data_dir / lv
        if not orig_path.is_file():
            raise FileNotFoundError(f"missing level file {orig_path}")
        key = lv.lower()
        base_kind = "original"
        src_path = orig_path
        extra_meta = {}

        if pack_dir is not None:
            if key in dec_by_name:
                de = dec_by_name[key]
                src_path = pack_dir / "decimated" / de["name"]
                base_kind = "decimated"
                extra_meta["base_sha256"] = de["decimated_sha256"]
                if "streams" in de:
                    extra_meta["streams"] = de["streams"]
                if "audio_overlay_sha256" in de:
                    extra_meta["audio_overlay_sha256"] = de["audio_overlay_sha256"]
            elif key in comp_by_name:
                ce = comp_by_name[key]
                src_path = pack_dir / "compacted" / ce["name"]
                base_kind = "compacted"
                extra_meta["base_sha256"] = ce["compacted_sha256"]
                if "streams" in ce:
                    extra_meta["streams"] = ce["streams"]
                if "audio_overlay_sha256" in ce:
                    extra_meta["audio_overlay_sha256"] = ce["audio_overlay_sha256"]

        src_bytes = src_path.read_bytes()
        patched, summary = consolidate_level_bytes(src_bytes, data_dir, lv)
        summaries.append(summary)
        dst = dest_dir / lv
        if summary["draws_saved"] <= 0 and summary.get("shattered_gos_deactivated", 0) <= 0:
            if dst.is_file():
                dst.unlink()
            continue

        dst.write_bytes(patched)
        if pack_dir is not None:
            rec = staging["files"][key]
            entry = {
                "name": lv,
                "base": base_kind,
                "size": rec["size"],
                "sha256": rec["sha256"],
                "base_sha256": extra_meta.get("base_sha256", rec["sha256"]),
                "consolidated_size": len(patched),
                "consolidated_sha256": hashlib.sha256(patched).hexdigest(),
                "rules_sha256": CONSOLIDATION_RULES_DIGEST,
                "meshes_patched": summary["meshes_patched"],
                "renderers_disabled": summary["renderers_disabled"],
                "submeshes_before": summary["submeshes_before"],
                "submeshes_after": summary["submeshes_after"],
                "draws_saved": summary["draws_saved"],
                "cross_cm_draws_saved": summary.get("cross_cm_draws_saved", 0),
                "shattered_gos_deactivated": summary.get("shattered_gos_deactivated", 0),
                "shattered_shards_disabled": summary.get("shattered_shards_disabled", 0),
            }
            if "streams" in extra_meta:
                entry["streams"] = extra_meta["streams"]
            if "audio_overlay_sha256" in extra_meta:
                entry["audio_overlay_sha256"] = extra_meta["audio_overlay_sha256"]
            consolidated_entries.append(entry)

    tot_saved = sum(s["draws_saved"] for s in summaries)
    tot_cross_cm = sum(s.get("cross_cm_draws_saved", 0) for s in summaries)
    tot_disabled = sum(s["renderers_disabled"] for s in summaries)
    tot_shattered_gos = sum(s.get("shattered_gos_deactivated", 0) for s in summaries)
    tot_shattered_shards = sum(s.get("shattered_shards_disabled", 0) for s in summaries)
    tot_patched = sum(1 for s in summaries if s["draws_saved"] > 0 or s.get("shattered_gos_deactivated", 0) > 0)

    if pack_dir is not None and staging is not None:
        if not levels:
            written_names = {e["name"] for e in consolidated_entries}
            for stale in dest_dir.iterdir():
                if stale.is_file() and stale.name.startswith("level") and stale.name not in written_names:
                    stale.unlink()
        staging["consolidated"] = consolidated_entries
        staging["static_batch_consolidate"] = {
            "version": CONSOLIDATION_VERSION,
            "rules_sha256": CONSOLIDATION_RULES_DIGEST,
            "levels_patched": tot_patched,
            "renderers_disabled": tot_disabled,
            "draws_saved": tot_saved,
            "cross_cm_draws_saved": tot_cross_cm,
            "shattered_gos_deactivated": tot_shattered_gos,
            "shattered_shards_disabled": tot_shattered_shards,
        }
        staging_path = pack_dir / "staging.json"
        tmp = staging_path.with_suffix(".json.tmp")
        tmp.write_text(json.dumps(staging, indent=2) + "\n", encoding="utf-8")
        os.replace(tmp, staging_path)

    elapsed = time.monotonic() - t0
    print(
        f"consolidate_vita_static_batches: patched {tot_patched}/{len(summaries)} levels, "
        f"disabled {tot_disabled} redundant MeshRenderers, saved {tot_saved} submesh draws "
        f"({tot_cross_cm} cross-CM), deactivated {tot_shattered_gos} shattered instances "
        f"({tot_shattered_shards} shards) in {elapsed:.1f}s"
    )
    return summaries


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--game", type=Path, help="SUPERHOT install folder containing SH_Data")
    dest = ap.add_mutually_exclusive_group()
    dest.add_argument("--pack", type=Path, help="Vita texture pack directory containing staging.json")
    dest.add_argument("--out", type=Path, help="Standalone output directory for consolidated level* files")
    ap.add_argument("--levels", nargs="+", help="Specific level filenames to process (e.g. level15 level12)")
    args = ap.parse_args(argv)

    locator = port.locate()
    game = (args.game or port.installed_game(locator)).resolve()
    data_dir = game / "SH_Data"
    if not data_dir.is_dir():
        sys.exit(f"missing {data_dir}")

    pack_dir = args.pack
    out_dir = args.out
    if pack_dir is None and out_dir is None:
        pack_dir = REPO / "work" / "textures" / "pack"

    summaries = run_consolidation(data_dir, pack_dir=pack_dir, out_dir=out_dir, levels=args.levels)
    for s in summaries:
        if s["draws_saved"] > 0:
            print(
                f"  {s['level']:8s}: {s['submeshes_before']:4d} -> {s['submeshes_after']:3d} submeshes "
                f"(saved {s['draws_saved']:4d} draws, disabled {s['renderers_disabled']:4d} MRs, "
                f"{s['meshes_patched']:2d} Combined Meshes)"
            )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
