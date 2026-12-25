"""Scene-wide prevention test simulating VitaStaticBatch eligibility across all 39 SH_Data levels.

Parses s_ExcludedTypeNames, shader filters, and thresholds directly from
recovered/compat/VitaStaticBatch.cs so any regression (e.g., removing a dynamic
script exclusion or accidentally batching moving cutscene/level props like
TrainFight's TunnelPart) fails immediately.

Skips the full SH_Data scan gracefully when SH_Data or UnityPy is unavailable.
"""

from collections import Counter, defaultdict
from pathlib import Path
import re
import struct
import sys
import unittest

REPO = Path(__file__).resolve().parents[1]
VITA_STATIC_BATCH_CS = REPO / "recovered" / "compat" / "VitaStaticBatch.cs"

if str(REPO) not in sys.path:
    sys.path.insert(0, str(REPO))

try:
    import UnityPy  # type: ignore
except ImportError:
    UnityPy = None

# Verified-benign MonoBehaviours that may appear on a candidate or ancestor in
# serialized scene files without breaking gameplay or animation:
# - HideInDisconnect: explicitly preserved on the combined batch GameObject.
# - ObjectRotator / ObjectSinner: explicitly classified by VitaStaticBatch
#   (HideInDisconnectRotator, RotatorSwarm, MicroSinner, SinnerUnderRotator, SinnerSwarm).
# - EndlessWaveManager: wave spawner controller on root container GOs in endless scenes.
VERIFIED_BENIGN_BATCH_SCRIPTS = frozenset({
    "HideInDisconnect",
    "ObjectRotator",
    "ObjectSinner",
    "EndlessWaveManager",
    "MonitorScreenDistributor",
})

REQUIRED_DYNAMIC_EXCLUSIONS = (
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
)

COLLIDER_TYPES = frozenset({
    "BoxCollider",
    "SphereCollider",
    "CapsuleCollider",
    "MeshCollider",
    "TerrainCollider",
    "WheelCollider",
})


def parse_vita_static_batch_config(cs_path: Path = VITA_STATIC_BATCH_CS) -> dict:
    src = cs_path.read_text(encoding="utf-8")

    def _extract_string_list(pattern: str, name: str) -> list[str]:
        m = re.search(pattern, src, re.DOTALL)
        if not m:
            raise AssertionError(f"Could not parse {name} from {cs_path}")
        return re.findall(r'"([^"]+)"', m.group(1))

    excluded = frozenset(
        _extract_string_list(
            r"s_ExcludedTypeNames\s*=\s*new\s+HashSet<string>[^{]*\{([^}]*)\}",
            "s_ExcludedTypeNames",
        )
    )
    allowed_prefixes = tuple(
        _extract_string_list(
            r"s_AllowedOpaqueShaderPrefixes\s*=\s*\{([^}]*)\}",
            "s_AllowedOpaqueShaderPrefixes",
        )
    )
    forbidden_substrings = tuple(
        _extract_string_list(
            r"s_ForbiddenShaderSubstrings\s*=\s*\{([^}]*)\}",
            "s_ForbiddenShaderSubstrings",
        )
    )

    m_min = re.search(r"const\s+int\s+DefaultMinRenderers\s*=\s*(\d+)\s*;", src)
    m_maxv = re.search(r"const\s+int\s+MaxChunkVertices\s*=\s*(\d+)\s*;", src)
    if not m_min or not m_maxv:
        raise AssertionError(f"Could not parse thresholds from {cs_path}")

    return {
        "excluded": excluded,
        "allowed_prefixes": allowed_prefixes,
        "forbidden_substrings": forbidden_substrings,
        "min_renderers": int(m_min.group(1)),
        "max_chunk_vertices": int(m_maxv.group(1)),
    }


def locate_sh_data() -> Path | None:
    import port

    candidates: list[Path] = []
    try:
        locator = port.locate()
        candidates.append(port.installed_game(locator) / "SH_Data")
    except SystemExit:
        pass
    except Exception:
        pass

    import os

    env_game = os.environ.get("SUPERHOT_GAME")
    if env_game:
        candidates.insert(0, Path(env_game) / "SH_Data")
    steam = Path(os.environ.get("ProgramFiles(x86)", os.environ.get("ProgramFiles", "."))) / "Steam/steamapps/common/SUPERHOT/SH_Data"
    candidates.append(steam)

    for path in candidates:
        if (path / "globalgamemanagers").is_file() and (path / "level0").is_file():
            return path
    return None


def simulate_vita_static_batch_scenes(data: Path, cfg: dict) -> dict:
    excluded = cfg["excluded"]
    allowed_prefixes = cfg["allowed_prefixes"]
    forbidden_substrings = cfg["forbidden_substrings"]
    min_renderers = cfg["min_renderers"]
    max_chunk_vertices = cfg["max_chunk_vertices"]

    def is_opaque_world_shader(shader_name: str | None) -> bool:
        if not shader_name:
            return False
        for bad in forbidden_substrings:
            if bad in shader_name:
                return False
        return any(shader_name.startswith(pref) for pref in allowed_prefixes)

    file_cache = {}

    def load_file(name: str):
        f = file_cache.get(name)
        if f is None:
            p = data / name
            if not p.is_file():
                p = data / "Resources" / name
            f = UnityPy.load(str(p)).file
            file_cache[name] = f
        return f

    def resolve(owner: str, fid: int, pid: int):
        if fid:
            owner = load_file(owner).externals[fid - 1].name
        return owner, pid

    script_name_cache: dict[tuple[str, int], str | None] = {}

    def get_script_name(owner: str, fid: int, pid: int) -> str | None:
        if not pid:
            return None
        key = resolve(owner, fid, pid)
        if key not in script_name_cache:
            o = load_file(key[0]).objects.get(key[1])
            script_name_cache[key] = (
                o.read_typetree().get("m_ClassName")
                if (o is not None and o.type.name == "MonoScript")
                else None
            )
        return script_name_cache[key]

    mesh_cache: dict[tuple[str, int], tuple[bool, int, int] | None] = {}

    def get_mesh_info(owner: str, ptr: dict):
        pid = ptr["m_PathID"]
        if not pid:
            return None
        key = resolve(owner, ptr["m_FileID"], pid)
        if key not in mesh_cache:
            o = load_file(key[0]).objects.get(key[1])
            if o is None or o.type.name != "Mesh":
                mesh_cache[key] = None
            else:
                tt = o.read_typetree()
                mesh_cache[key] = (
                    bool(tt.get("m_IsReadable", 0)),
                    tt["m_VertexData"]["m_VertexCount"],
                    len(tt["m_SubMeshes"]),
                )
        return mesh_cache[key]

    mat_shader_cache: dict[tuple[str, int], str | None] = {}

    def get_mat_shader(owner: str, ptr: dict) -> str | None:
        pid = ptr["m_PathID"]
        if not pid:
            return None
        key = resolve(owner, ptr["m_FileID"], pid)
        if key not in mat_shader_cache:
            o = load_file(key[0]).objects.get(key[1])
            if o is None or o.type.name != "Material":
                mat_shader_cache[key] = None
            else:
                sh_ptr = o.read_typetree()["m_Shader"]
                if not sh_ptr["m_PathID"]:
                    mat_shader_cache[key] = None
                else:
                    skey = resolve(key[0], sh_ptr["m_FileID"], sh_ptr["m_PathID"])
                    so = load_file(skey[0]).objects.get(skey[1])
                    mat_shader_cache[key] = (
                        so.read_typetree()["m_ParsedForm"]["m_Name"]
                        if (so is not None and so.type.name == "Shader")
                        else None
                    )
        return mat_shader_cache[key]

    ggm = load_file("globalgamemanagers")
    bs = next(o for o in ggm.objects.values() if o.type.name == "BuildSettings").read_typetree()
    scenes = [Path(s).stem for s in bs["scenes"]]

    batched_scenes: dict[str, int] = {}
    batched_mr_pids: dict[str, set[int]] = {}
    script_hits: dict[str, Counter] = defaultdict(Counter)

    for idx, sname in enumerate(scenes):
        if sname.lower() in ("shmenu", "pcfirst"):
            continue
        lvl = f"level{idx}"
        f = load_file(lvl)

        gos = {}
        tfs = {}
        go_tf = {}
        mfs = {}
        mrs = []
        go_comps = defaultdict(list)

        for pid, obj in f.objects.items():
            tn = obj.type.name
            if tn == "GameObject":
                gos[pid] = obj.read_typetree()
            elif tn in ("Transform", "RectTransform"):
                tt = obj.read_typetree()
                tfs[pid] = tt
                go_tf[tt["m_GameObject"]["m_PathID"]] = pid
            elif tn == "MeshFilter":
                tt = obj.read_typetree()
                mfs[tt["m_GameObject"]["m_PathID"]] = tt["m_Mesh"]
            elif tn == "MeshRenderer":
                mrs.append((pid, obj.read_typetree()))
            elif tn == "MonoBehaviour":
                raw = obj.get_raw_data()
                if len(raw) >= 28:
                    _, go_pid, _ = struct.unpack_from("<iqB", raw, 0)
                    sc_fid, sc_pid = struct.unpack_from("<iq", raw, 16)
                    cname = get_script_name(lvl, sc_fid, sc_pid)
                    if cname:
                        go_comps[go_pid].append(("MB", cname))
            elif tn in COLLIDER_TYPES:
                raw = obj.get_raw_data()
                if len(raw) >= 12:
                    _, go_pid = struct.unpack_from("<iq", raw, 0)
                    go_comps[go_pid].append(("Collider", tn))
            elif tn == "Animator":
                tt = obj.read_typetree()
                go_comps[tt["m_GameObject"]["m_PathID"]].append(
                    ("Animator", bool(tt["m_Controller"]["m_PathID"]))
                )
            elif tn in excluded or tn == "Camera":
                raw = obj.get_raw_data()
                if len(raw) >= 12:
                    _, go_pid = struct.unpack_from("<iq", raw, 0)
                    go_comps[go_pid].append(("Native", tn))

        tf_parent = {pid: tt["m_Father"]["m_PathID"] for pid, tt in tfs.items()}
        tf_go = {pid: tt["m_GameObject"]["m_PathID"] for pid, tt in tfs.items()}
        active_cache: dict[int, bool] = {}

        def is_active(gpid: int) -> bool:
            if gpid in active_cache:
                return active_cache[gpid]
            go = gos.get(gpid)
            if not go or not go["m_IsActive"]:
                active_cache[gpid] = False
                return False
            tpid = go_tf.get(gpid)
            ppid = tf_parent.get(tpid, 0) if tpid else 0
            res = True if not ppid else is_active(tf_go[ppid])
            active_cache[gpid] = res
            return res

        candidates = []
        for mr_pid, mr in mrs:
            if not mr["m_Enabled"]:
                continue
            gpid = mr["m_GameObject"]["m_PathID"]
            if not is_active(gpid):
                continue
            if mr["m_StaticBatchInfo"]["subMeshCount"] > 0:
                continue
            mesh_ptr = mfs.get(gpid)
            if not mesh_ptr:
                continue
            minfo = get_mesh_info(lvl, mesh_ptr)
            if not minfo:
                continue
            readable, vcnt, scnt = minfo
            if not readable or vcnt <= 0 or vcnt > max_chunk_vertices or scnt <= 0:
                continue
            mats = mr["m_Materials"]
            if not mats:
                continue
            mat_keys = []
            ok_shaders = True
            for s in range(scnt):
                mp = mats[s] if s < len(mats) else mats[0]
                if not is_opaque_world_shader(get_mat_shader(lvl, mp)):
                    ok_shaders = False
                    break
                mat_keys.append(resolve(lvl, mp["m_FileID"], mp["m_PathID"]))
            if not ok_shaders:
                continue

            cur_tf = go_tf.get(gpid)
            disqualified = False
            has_hid = False
            rotators = []
            sinners = []
            any_col = False
            leaf_col = False
            mbs_on_chain = set()
            depth = 0
            first_rot_depth = -1
            max_sin_depth = -1

            while cur_tf:
                cg = tf_go[cur_tf]
                for kind, val in go_comps.get(cg, ()):
                    if kind == "MB":
                        mbs_on_chain.add(val)
                        if val == "HideInDisconnect":
                            has_hid = True
                        elif val == "ObjectRotator":
                            if not rotators:
                                first_rot_depth = depth
                            rotators.append(cur_tf)
                        elif val == "ObjectSinner":
                            max_sin_depth = depth
                            sinners.append(cur_tf)
                        elif val in excluded:
                            disqualified = True
                            break
                    elif kind == "Collider":
                        any_col = True
                        if depth == 0:
                            leaf_col = True
                    elif kind == "Animator":
                        if val:
                            disqualified = True
                            break
                    elif kind == "Native":
                        disqualified = True
                        break
                if disqualified:
                    break
                cur_tf = tf_parent.get(cur_tf, 0)
                depth += 1

            if disqualified:
                continue

            attach_parent = None
            if not rotators and not sinners:
                pass
            elif rotators and not sinners:
                if has_hid and not leaf_col:
                    pass
                elif not has_hid and not any_col and len(rotators) == 1 and tf_parent.get(rotators[0], 0):
                    pass
                else:
                    continue
            elif not rotators and sinners:
                if leaf_col:
                    continue
            else:
                if not has_hid and not any_col and len(rotators) == 1 and first_rot_depth > max_sin_depth:
                    attach_parent = rotators[0]
                else:
                    continue

            lm = mr["m_LightmapIndex"]
            if lm >= 0xFFFE or lm < 0:
                lm = -1
            layer = gos[gpid]["m_Layer"]
            candidates.append((mr_pid, mat_keys, lm, layer, has_hid, attach_parent, mbs_on_chain))

        if len(candidates) < min_renderers:
            continue

        groups = defaultdict(list)
        for mr_pid, mat_keys, lm, layer, has_hid, attach_parent, _ in candidates:
            for mk in mat_keys:
                groups[(mk, lm, layer, has_hid, attach_parent)].append(mr_pid)

        alive = {c[0] for c in candidates}
        pruned = True
        while pruned and len(alive) >= min_renderers:
            pruned = False
            for lst in groups.values():
                cnt = sum(1 for p in lst if p in alive)
                if 0 < cnt < 2:
                    for p in lst:
                        if p in alive:
                            alive.remove(p)
                            pruned = True

        if len(alive) < min_renderers:
            continue

        scene_label = f"{lvl}:{sname}"
        batched_scenes[scene_label] = len(alive)
        batched_mr_pids[lvl] = set(alive)
        for c in candidates:
            if c[0] in alive:
                for mb in c[6]:
                    script_hits[mb][scene_label] += 1

    return {
        "scene_count": len(scenes),
        "batched_scenes": batched_scenes,
        "batched_mr_pids": batched_mr_pids,
        "script_hits": script_hits,
    }


class VitaStaticBatchSceneAuditTests(unittest.TestCase):
    def test_parsed_exclusions_include_dynamic_cutscene_and_tunnel_scripts(self):
        cfg = parse_vita_static_batch_config()
        self.assertGreaterEqual(len(cfg["excluded"]), 63)
        self.assertNotIn("MonitorScreenDistributor", cfg["excluded"])
        self.assertIn("MonitorScreenController", cfg["excluded"])
        self.assertEqual(cfg["min_renderers"], 16)
        self.assertEqual(cfg["max_chunk_vertices"], 60000)
        for script_name in REQUIRED_DYNAMIC_EXCLUSIONS:
            self.assertIn(
                script_name,
                cfg["excluded"],
                f"VitaStaticBatch.s_ExcludedTypeNames must exclude {script_name}",
            )

    def test_build_time_and_runtime_exclusion_lists_stay_in_sync(self):
        import importlib.util

        spec = importlib.util.spec_from_file_location(
            "superhot_consolidate_sync_check",
            REPO / "tools" / "consolidate_vita_static_batches.py",
        )
        consol = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(consol)

        cfg = parse_vita_static_batch_config()
        runtime_excluded = cfg["excluded"]
        build_excluded = consol.EXCLUDED_COMPONENTS

        # Build-time consolidator must be a strict superset of runtime exclusions,
        # differing ONLY by HideInDisconnect (which VitaStaticBatch handles via
        # dedicated HideInDisconnect runtime batches).
        self.assertEqual(
            runtime_excluded - build_excluded,
            set(),
            f"Runtime VitaStaticBatch exclusions missing from consolidate_vita_static_batches.py: "
            f"{sorted(runtime_excluded - build_excluded)}",
        )
        self.assertEqual(
            build_excluded - runtime_excluded,
            {"HideInDisconnect"},
            f"Build-time exclusions missing from VitaStaticBatch.cs (only HideInDisconnect may differ): "
            f"{sorted(build_excluded - runtime_excluded)}",
        )

    def test_all_39_scenes_batch_only_verified_benign_scripts(self):
        if UnityPy is None:
            self.skipTest("UnityPy is not installed")
        sh_data = locate_sh_data()
        if sh_data is None:
            self.skipTest("SUPERHOT SH_Data directory not available")

        cfg = parse_vita_static_batch_config()
        result = simulate_vita_static_batch_scenes(sh_data, cfg)

        self.assertEqual(result["scene_count"], 39)
        self.assertGreaterEqual(len(result["batched_scenes"]), 10)
        # TrainFight's 22 moving TunnelPart props must not be absorbed into static batches.
        self.assertNotIn("level29:TrainFight", result["batched_scenes"])
        # level30 PiramidaFogOverrider readable Wire 1* MRs must stay excluded from runtime batching.
        level30_batched = result["batched_mr_pids"].get("level30", set())
        self.assertTrue(
            {3798, 4618, 4680, 4697}.isdisjoint(level30_batched),
            f"level30 PiramidaFogOverrider wires were batched at runtime: "
            f"{sorted({3798, 4618, 4680, 4697} & level30_batched)}",
        )

        unexpected = {
            script: dict(scenes)
            for script, scenes in result["script_hits"].items()
            if script not in VERIFIED_BENIGN_BATCH_SCRIPTS
        }
        self.assertEqual(
            unexpected,
            {},
            f"VitaStaticBatch would absorb renderers carrying unexpected scripts: {unexpected}",
        )
        for forbidden in REQUIRED_DYNAMIC_EXCLUSIONS:
            self.assertNotIn(forbidden, result["script_hits"])


if __name__ == "__main__":
    unittest.main()
