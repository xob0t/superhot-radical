"""Unit and 39-scene prevention tests for build-time static-batch consolidation.

Verifies:
1. Exclusion parity between build-time tools/consolidate_vita_static_batches.py
   and runtime recovered/compat/VitaStaticBatch.cs.
2. Cross-object visibility-toggle target extraction (DeactivateTargetOnPlayerEnter,
   SwitchActivityTrigger, acrivateOnTrigger) on synthetic MonoBehaviour payloads.
3. Across all 39 SH_Data/level* scenes:
   - Zero merge groups contain any MeshRenderer with an EXCLUDED_COMPONENTS
     component on itself or any Transform ancestor.
   - Zero merge groups contain any MeshRenderer on or beneath a GameObject
     targeted by DeactivateTargetOnPlayerEnter / SwitchActivityTrigger /
     acrivateOnTrigger.
   - level29 (TrainFight): DeactivateInGameContainer/pb-Cube-872546 (mr_pid=2754)
     is excluded from consolidation and never merged with pb-Cube-TrainFloor
     (2984, 3100) or LevelWalls cubes (2948, 3055), whose active keeper stays
     enabled with all train-floor and wall triangles preserved.
   - level24: DeactivateTargetOnPlayerEnter target GO 1082 (Ending) and all
     its descendants are excluded.
   - level30: PiramidaFogOverrider static-batched wires/meshes are excluded.
"""

import importlib.util
import io
import struct
import sys
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
if str(REPO) not in sys.path:
    sys.path.insert(0, str(REPO))
if str(REPO / "tests") not in sys.path:
    sys.path.insert(0, str(REPO / "tests"))

try:
    import UnityPy  # type: ignore
except ImportError:
    UnityPy = None

import test_vita_static_batch_scenes as batch_scenes


def _load_consolidator():
    spec = importlib.util.spec_from_file_location(
        "superhot_test_consolidate_vita_static_batches",
        REPO / "tools" / "consolidate_vita_static_batches.py",
    )
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


consol = _load_consolidator()


def _make_mb_raw(go_pid: int, script_fid: int, script_pid: int, name: str, body: bytes) -> bytes:
    name_bytes = name.encode("utf-8")
    pad = (-len(name_bytes)) & 3
    header = struct.pack("<iqB3xiqi", 0, go_pid, 1, script_fid, script_pid, len(name_bytes))
    return header + name_bytes + (b"\x00" * pad) + body


class ConsolidateVitaStaticBatchesUnitTests(unittest.TestCase):
    def test_exclusion_parity_with_runtime_vita_static_batch(self):
        cfg = batch_scenes.parse_vita_static_batch_config()
        runtime_excluded = cfg["excluded"]
        build_excluded = consol.EXCLUDED_COMPONENTS

        self.assertEqual(runtime_excluded - build_excluded, set())
        self.assertEqual(build_excluded - runtime_excluded, {"HideInDisconnect"})

        for name in (
            "Camera",
            "SculptureDisappearEffect",
            "SetObjectPosition",
            "SpawnerDoorController",
            "TunnelCreator",
            "TunnelPart",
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
        ):
            self.assertIn(name, build_excluded)
            self.assertIn(name, runtime_excluded)

        self.assertEqual(
            consol.CROSS_OBJECT_VISIBILITY_SCRIPTS,
            frozenset({"DeactivateTargetOnPlayerEnter", "SwitchActivityTrigger", "acrivateOnTrigger"}),
        )

    def test_rules_digest_is_deterministic_sha256(self):
        d1 = consol.CONSOLIDATION_RULES_DIGEST
        d2 = consol.consolidation_rules_digest()
        self.assertEqual(d1, d2)
        self.assertEqual(len(d1), 64)
        self.assertTrue(all(c in "0123456789abcdef" for c in d1))

    def test_extract_local_target_go_ids(self):
        go_ids = {100, 1082, 2000}
        tf_to_go = {501: 2000}

        # Empty m_Name + single local GO PPtr (matches level24 DeactivateTargetOnPlayerEnter).
        raw_go = _make_mb_raw(988, 1, 482, "", struct.pack("<iq", 0, 1082))
        self.assertEqual(consol.extract_local_target_go_ids(raw_go, go_ids, tf_to_go), {1082})

        # Non-empty unaligned m_Name + leading float + Transform PPtr + external PPtr (must ignore external).
        body = struct.pack("<fiqiq", 1.5, 0, 501, 2, 100)
        raw_tf = _make_mb_raw(988, 1, 482, "Trig!", body)
        self.assertEqual(consol.extract_local_target_go_ids(raw_tf, go_ids, tf_to_go), {2000})

        # Short or invalid buffers return empty set cleanly.
        self.assertEqual(consol.extract_local_target_go_ids(b"\x00" * 16, go_ids, tf_to_go), set())
        self.assertEqual(consol.extract_local_target_go_ids(_make_mb_raw(988, 1, 482, "", b""), go_ids, tf_to_go), set())


class ConsolidateVitaStaticBatchesSceneTests(unittest.TestCase):
    def test_all_39_scenes_have_zero_excluded_or_cross_target_merge_members(self):
        if UnityPy is None:
            self.skipTest("UnityPy is not installed")
        sh_data = batch_scenes.locate_sh_data()
        if sh_data is None:
            self.skipTest("SUPERHOT SH_Data directory not available")

        levels = sorted(
            (p.name for p in sh_data.iterdir() if p.is_file() and p.name.startswith("level") and p.name[5:].isdigit()),
            key=lambda n: int(n[5:]),
        )
        self.assertEqual(len(levels), 39)

        violations: list[str] = []
        level24_targets = None
        level30_touched = None

        for lv in levels:
            src_bytes = (sh_data / lv).read_bytes()
            plan = consol.plan_level_consolidation(src_bytes, sh_data, lv)
            objs = plan["objs"]
            parent_go = plan["parent_go"]
            mrs = plan["mrs"]
            comps_by_go = plan["comps_by_go"]

            if lv == "level24":
                level24_targets = plan["cross_object_targets"]
            elif lv == "level30":
                level30_touched = plan["touched_mrs"]

            # Independently verify every MR in every merge group has zero excluded
            # components or cross-object visibility targets on self or any ancestor.
            for gk, items in plan["merge_groups"].items():
                for mr_pid, _, _, _ in items:
                    _, mr = mrs[mr_pid]
                    go_id = int((mr.get("m_GameObject") or {}).get("m_PathID", 0))
                    cur = go_id
                    seen = 0
                    while cur and seen < 256:
                        reasons = comps_by_go.get(cur)
                        if reasons:
                            go_name = objs.get(go_id, {}).get("m_Name", "?")
                            anc_name = objs.get(cur, {}).get("m_Name", "?")
                            violations.append(
                                f"{lv} mr={mr_pid}({go_name}) blocked by {anc_name}({cur}): {sorted(reasons)}"
                            )
                            break
                        cur = parent_go.get(cur, 0)
                        seen += 1

            # Verify level24 Ending (GO 1082) and all its descendants are never touched.
            if lv == "level24":
                ending_descendants = set()
                for gpid in objs:
                    cur = gpid
                    seen = 0
                    while cur and seen < 256:
                        if cur == 1082:
                            ending_descendants.add(gpid)
                            break
                        cur = parent_go.get(cur, 0)
                        seen += 1
                self.assertIn(1082, ending_descendants)
                for mr_pid in plan["touched_mrs"]:
                    _, mr = mrs[mr_pid]
                    go_id = int((mr.get("m_GameObject") or {}).get("m_PathID", 0))
                    self.assertNotIn(
                        go_id,
                        ending_descendants,
                        f"level24 Ending descendant GO {go_id} (mr={mr_pid}) must not be consolidated",
                    )

        self.assertEqual(violations, [], f"Excluded renderers leaked into merge groups: {violations[:10]}")
        self.assertIsNotNone(level24_targets)
        self.assertIn(1082, level24_targets)
        self.assertIn("DeactivateTargetOnPlayerEnter", level24_targets[1082])

        # level30 PiramidaFogOverrider static-batched wires/meshes must all stay excluded.
        pira_static_mrs = {3894, 4265, 4452, 4468, 4537, 4682}
        self.assertIsNotNone(level30_touched)
        self.assertTrue(
            pira_static_mrs.isdisjoint(level30_touched),
            f"level30 PiramidaFogOverrider MRs leaked into merge groups: {sorted(pira_static_mrs & level30_touched)}",
        )

    def test_level29_train_floor_and_walls_never_merged_with_deactivate_in_game(self):
        if UnityPy is None:
            self.skipTest("UnityPy is not installed")
        sh_data = batch_scenes.locate_sh_data()
        if sh_data is None:
            self.skipTest("SUPERHOT SH_Data directory not available")

        src_bytes = (sh_data / "level29").read_bytes()
        plan = consol.plan_level_consolidation(src_bytes, sh_data, "level29")

        # DeactivateInGameContainer/pb-Cube-872546 (mr_pid=2754) must NEVER enter any merge group.
        self.assertNotIn(2754, plan["touched_mrs"])
        self.assertNotIn(2754, plan["keeper_mrs"])
        self.assertNotIn(2754, plan["mrs_to_disable"])

        # pb-Cube-TrainFloor (2984, 3100) and LevelWalls cubes (2948, 3055) must never share
        # a merge group with 2754, and any keeper rendering their geometry must stay active
        # with zero excluded components on its ancestor chain.
        floor_and_wall_mrs = {2948, 2984, 3055, 3100}
        for gk, items in plan["merge_groups"].items():
            group_mrs = {it[0] for it in items}
            self.assertNotIn(2754, group_mrs)
            if group_mrs & floor_and_wall_mrs:
                keeper_mr = plan["keeper_slot_for_group"][gk][0]
                self.assertIn(keeper_mr, floor_and_wall_mrs)
                self.assertNotEqual(keeper_mr, 2754)

        # End-to-end byte-level consolidation of level29: re-read patched bytes and verify
        # both 2754 (untouched, deactivated at runtime by DeactivateInGame) and the floor/wall
        # keeper (2948) remain enabled, and 2948's submesh carries all 4 submeshes' indices.
        orig_env = UnityPy.load(io.BytesIO(src_bytes))
        orig_mrs = {pid: orig_env.file.objects[pid].read_typetree() for pid in (2754, 2948, 2984, 3055, 3100)}
        go_2948 = orig_env.file.objects[orig_mrs[2948]["m_GameObject"]["m_PathID"]].read_typetree()
        mf_2948 = next(
            orig_env.file.objects[c["component"]["m_PathID"]].read_typetree()
            for c in go_2948["m_Component"]
            if orig_env.file.objects[c["component"]["m_PathID"]].type.name == "MeshFilter"
        )
        orig_mesh_pid = mf_2948["m_Mesh"]["m_PathID"]
        orig_sms = orig_env.file.objects[orig_mesh_pid].read_typetree()["m_SubMeshes"]
        expected_floor_wall_indices = sum(
            orig_sms[orig_mrs[pid]["m_StaticBatchInfo"]["firstSubMesh"]]["indexCount"]
            for pid in (2948, 2984, 3055, 3100)
        )
        orig_2754_indices = orig_sms[orig_mrs[2754]["m_StaticBatchInfo"]["firstSubMesh"]]["indexCount"]

        patched_bytes, summary = consol.consolidate_level_bytes(src_bytes, sh_data, "level29")
        self.assertGreater(summary["draws_saved"], 0)

        patched_env = UnityPy.load(io.BytesIO(patched_bytes))
        patched_2754 = patched_env.file.objects[2754].read_typetree()
        patched_2948 = patched_env.file.objects[2948].read_typetree()
        self.assertTrue(patched_2754["m_Enabled"])
        self.assertTrue(patched_2948["m_Enabled"])

        patched_sms = patched_env.file.objects[orig_mesh_pid].read_typetree()["m_SubMeshes"]
        self.assertEqual(
            patched_sms[patched_2754["m_StaticBatchInfo"]["firstSubMesh"]]["indexCount"],
            orig_2754_indices,
        )
        self.assertEqual(
            patched_sms[patched_2948["m_StaticBatchInfo"]["firstSubMesh"]]["indexCount"],
            expected_floor_wall_indices,
        )


if __name__ == "__main__":
    unittest.main()
