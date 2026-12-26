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
CONSOLIDATION_VERSION = 4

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


def find_mesh_renderer_enabled_offset(blob: bytes, parsed: dict, node) -> int:
    """Walk MeshRenderer typetree to find the exact byte offset of `m_Enabled`."""
    pos = 0
    children = getattr(node, "m_Children", None) or []
    for child in children:
        cn = child.m_Name
        cm = getattr(child, "m_MetaFlag", 0)
        if cn == "m_Enabled":
            val = blob[pos]
            if bool(val) != bool(parsed.get("m_Enabled", True)):
                raise ValueError(f"MeshRenderer m_Enabled mismatch at offset {pos}: {val} != {parsed.get('m_Enabled')}")
            return pos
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
    raise ValueError("MeshRenderer typetree walk failed to locate m_Enabled")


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
    tfs = {}
    mfs = {}
    mrs = {}  # mr_pid -> (obj_reader, parsed_dict)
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
            objs[r.path_id] = r.read_typetree()
        elif k in ("Transform", "RectTransform"):
            tfs[r.path_id] = r.read_typetree()
        elif k == "MeshFilter":
            t = r.read_typetree()
            mfs[t["m_GameObject"]["m_PathID"]] = t["m_Mesh"]
        elif k == "MeshRenderer":
            mrs[r.path_id] = (r, r.read_typetree())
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
    tf_to_go = {}
    for tid, t in tfs.items():
        gpid = t["m_GameObject"]["m_PathID"]
        tf_to_go[tid] = gpid
        fp = (t.get("m_Father") or {}).get("m_PathID", 0)
        if fp and fp in tfs:
            parent_go[gpid] = tfs[fp]["m_GameObject"]["m_PathID"]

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

    # Collect eligible static-batched (mr_pid, slot_idx, submesh_idx) grouped by
    # (mesh_pid, mat_key, lm_index, layer, receive_shadows, cast_shadows), plus:
    # - Unclaimed opaque shell slots on MonitorScreenController MeshRenderers
    #   (e.g. slot 0 XULM/Concrete console casings), which join `groups` cleanly.
    # - Claimed XULM/Monitor screen slots: merged across controllers under the
    #   same distributor/override state when strictly safe (`cross_monitor_groups`),
    #   or strictly intra-renderer (`intra_renderer_groups`) otherwise.
    groups = collections.defaultdict(list)  # group_key -> list[(mr_pid, slot, sub_idx, sc)]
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
                            gkey = (mesh_pid, mat_key, lm, layer, recv_sh, cast_sh)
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
                                sgkey = (mesh_pid, mk, lm, layer, recv_sh, cast_sh, anc_dist, ov_cam)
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
            gkey = (mesh_pid, mat_key, lm, layer, recv_sh, cast_sh)
            slot_entries.append((gkey, slot, si))

        if not all_ok or not slot_entries:
            continue
        mr_slots[mr_pid] = (mesh_pid, fs, sc, len(slot_entries))
        for gkey, slot, si in slot_entries:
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
        "objs": objs,
        "parent_go": parent_go,
        "mrs": mrs,
        "meshes": meshes,
        "comps_by_go": comps_by_go,
        "cross_object_targets": cross_object_targets,
        "monitor_mrs": monitor_mrs,
        "monitor_switcher_gos": monitor_switcher_gos,
        "external_monitor_targets": external_monitor_targets,
        "merge_groups": merge_groups,
        "monitor_merge_groups": monitor_merge_groups,
        "intra_renderer_groups": intra_renderer_groups,
        "keeper_mrs": keeper_mrs,
        "keeper_slot_for_group": keeper_slot_for_group,
        "absorbed_subs_by_mesh": absorbed_subs_by_mesh,
        "keeper_subs_by_mesh": keeper_subs_by_mesh,
        "touched_mrs": touched_mrs,
        "mrs_to_disable": mrs_to_disable,
    }


def consolidate_level_bytes(
    src_bytes: bytes,
    data_dir: Path,
    level_name: str,
    *,
    min_saved_draws: int = 1,
) -> tuple[bytes, dict]:
    """Consolidate Unity static-batched Combined Meshes in-place within one level file.

    Returns `(patched_bytes, summary)`. If fewer than `min_saved_draws` draws
    would be saved, returns `(src_bytes, summary)` unchanged.
    """
    import numpy as np
    import UnityPy

    plan = plan_level_consolidation(src_bytes, data_dir, level_name)
    merge_groups = plan["merge_groups"]
    monitor_merge_groups = plan["monitor_merge_groups"]
    intra_groups = plan["intra_renderer_groups"]
    if not merge_groups and not monitor_merge_groups and not intra_groups:
        return src_bytes, {
            "level": level_name,
            "meshes_patched": 0,
            "renderers_disabled": 0,
            "submeshes_before": 0,
            "submeshes_after": 0,
            "draws_saved": 0,
            "monitor_draws_saved": 0,
            "intra_renderer_draws_saved": 0,
        }

    mrs = plan["mrs"]
    meshes = plan["meshes"]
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
    if draws_saved < min_saved_draws:
        return src_bytes, {
            "level": level_name,
            "meshes_patched": 0,
            "renderers_disabled": 0,
            "submeshes_before": submeshes_before,
            "submeshes_after": submeshes_after,
            "draws_saved": 0,
            "monitor_draws_saved": 0,
            "intra_renderer_draws_saved": 0,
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

        # Reconstruct m_IndexBuffer contiguously:
        # - Untouched submeshes (neither keeper nor absorbed) keep exact original bytes.
        # - Keeper submeshes get concatenated index bytes of all members in order.
        # - Absorbed submeshes get firstByte=0, indexCount=0.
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

    if checked_meshes != set(expected_meshes):
        raise ValueError(f"{level_name}: missed verification of patched Meshes")
    if checked_disabled != disabled_mr_set:
        raise ValueError(f"{level_name}: missed verification of disabled MeshRenderers")

    return out_bytes, {
        "level": level_name,
        "meshes_patched": len(expected_meshes),
        "renderers_disabled": len(disabled_mr_set),
        "submeshes_before": submeshes_before,
        "submeshes_after": submeshes_after,
        "draws_saved": draws_saved,
        "monitor_draws_saved": monitor_draws_saved,
        "intra_renderer_draws_saved": intra_draws_saved,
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
        if summary["draws_saved"] <= 0:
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
            }
            if "streams" in extra_meta:
                entry["streams"] = extra_meta["streams"]
            if "audio_overlay_sha256" in extra_meta:
                entry["audio_overlay_sha256"] = extra_meta["audio_overlay_sha256"]
            consolidated_entries.append(entry)

    tot_saved = sum(s["draws_saved"] for s in summaries)
    tot_disabled = sum(s["renderers_disabled"] for s in summaries)
    tot_patched = sum(1 for s in summaries if s["draws_saved"] > 0)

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
        }
        staging_path = pack_dir / "staging.json"
        tmp = staging_path.with_suffix(".json.tmp")
        tmp.write_text(json.dumps(staging, indent=2) + "\n", encoding="utf-8")
        os.replace(tmp, staging_path)

    elapsed = time.monotonic() - t0
    print(
        f"consolidate_vita_static_batches: patched {tot_patched}/{len(summaries)} levels, "
        f"disabled {tot_disabled} redundant MeshRenderers, saved {tot_saved} submesh draws in {elapsed:.1f}s"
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
