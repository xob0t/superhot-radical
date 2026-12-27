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
        self.assertGreaterEqual(consol.CONSOLIDATION_VERSION, 5)
        d1 = consol.CONSOLIDATION_RULES_DIGEST
        d2 = consol.consolidation_rules_digest()
        self.assertEqual(d1, d2)
        self.assertEqual(len(d1), 64)
        self.assertTrue(all(c in "0123456789abcdef" for c in d1))

    def test_is_unlit_no_lightmap_shader(self):
        self.assertTrue(consol.is_unlit_no_lightmap_shader("XULM/Emissive (ColorCorrected) 0.2"))
        self.assertTrue(consol.is_unlit_no_lightmap_shader("XULM/Monitor screen (from custom texture)"))
        self.assertFalse(consol.is_unlit_no_lightmap_shader("XULM/Concrete (ColorCorrected + ScreenSpaceStripes) 0.86 POSTBETA"))
        self.assertFalse(consol.is_unlit_no_lightmap_shader(""))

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

    def test_is_opaque_world_shader_allows_static_batched_concrete_dynamic_and_blocks_unsafe(self):
        self.assertTrue(
            consol.is_opaque_world_shader("XULM/Concrete (ColorCorrected + ScreenSpaceStripes) 0.86 POSTBETA")
        )
        self.assertTrue(
            consol.is_opaque_world_shader("XULM/Concrete DYNAMIC (ColorCorrected + ScreenSpaceStripes) 0.86 POSTBETA")
        )
        for blocked in (
            "",
            "XULM/Monitor screen (from custom texture)",
            "XULM/Concrete Cutout 0.2",
            "XULM/Concrete AlphaBlend 0.2",
            "XULM/FINAL Glass XULM 2.5 (gradient map + minus)",
            "XULM/Generic Crystal 0.8 fovindepepndent",
            "XULM/Unlit 2-sided",
        ):
            self.assertFalse(consol.is_opaque_world_shader(blocked), f"{blocked} must remain blocked")

    def test_parse_monitor_screen_material_list(self):
        # 9-slot console payload matching level30 konrad-konsoleta-pulpit-03-model.
        body9 = struct.pack("<i10ifi", 0, 9, 9, 1, 2, 3, 4, 5, 6, 7, 8, -1.0, 1)
        raw9 = _make_mb_raw(181, 1, 42, "", body9)
        self.assertEqual(consol.parse_monitor_screen_material_list(raw9), [9, 1, 2, 3, 4, 5, 6, 7, 8])

        # Non-empty unaligned m_Name + 2-slot payload.
        body2 = struct.pack("<i3ifi", 1, 2, 4, 5, -1.0, 1)
        raw2 = _make_mb_raw(3019, 1, 42, "Mon", body2)
        self.assertEqual(consol.parse_monitor_screen_material_list(raw2), [4, 5])

        # Truncated or mismatched trailing bytes must fail closed (None).
        self.assertIsNone(consol.parse_monitor_screen_material_list(b"\x00" * 16))
        self.assertIsNone(consol.parse_monitor_screen_material_list(raw2 + b"\x00\x00\x00\x00"))
        self.assertIsNone(consol.parse_monitor_screen_material_list(raw2[:-4]))

        # MonitorScreenDistributor MaxDelay parser: valid instant/delayed payloads & fail-closed truncation.
        dist_body = struct.pack("<iqiiii", 7, 10, 1, 1, 24, 0) + struct.pack("<B3xfB3x", 0, -1.0, 0)
        self.assertEqual(consol.parse_monitor_screen_distributor_max_delay(_make_mb_raw(573, 1, 99, "", dist_body)), -1.0)
        dist_delayed = struct.pack("<iqiiii", 4, 35, 13, 13, 24, 4) + b"Test" + struct.pack("<B3xfB3x", 0, 2.5, 1)
        self.assertAlmostEqual(
            consol.parse_monitor_screen_distributor_max_delay(_make_mb_raw(1849, 1, 99, "", dist_delayed)), 2.5
        )
        self.assertIsNone(consol.parse_monitor_screen_distributor_max_delay(b"\x00" * 16))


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

            # Independently verify every MR in every cross-renderer merge group has zero excluded
            # components or cross-object visibility targets on self or any ancestor (allowing only
            # unclaimed opaque shell slots of MonitorScreenController MRs).
            monitor_mrs = plan["monitor_mrs"]
            for gk, items in plan["merge_groups"].items():
                for mr_pid, _, _, _ in items:
                    _, mr = mrs[mr_pid]
                    go_id = int((mr.get("m_GameObject") or {}).get("m_PathID", 0))
                    cur = go_id
                    seen = 0
                    while cur and seen < 256:
                        reasons = comps_by_go.get(cur)
                        if reasons:
                            if mr_pid in monitor_mrs and cur == go_id and reasons == {"MonitorScreenController"}:
                                cur = parent_go.get(cur, 0)
                                seen += 1
                                continue
                            go_name = objs.get(go_id, {}).get("m_Name", "?")
                            anc_name = objs.get(cur, {}).get("m_Name", "?")
                            violations.append(
                                f"{lv} mr={mr_pid}({go_name}) blocked by {anc_name}({cur}): {sorted(reasons)}"
                            )
                            break
                        cur = parent_go.get(cur, 0)
                        seen += 1

            # Independently verify every cross-controller monitor-screen group only contains
            # MonitorScreenController MRs with zero non-monitor exclusions, zero switcher ancestors,
            # and zero external script targets.
            switcher_gos = plan["monitor_switcher_gos"]
            ext_targets = plan["external_monitor_targets"]
            for sgkey, items in plan["monitor_merge_groups"].items():
                for mr_pid, _, _, _ in items:
                    self.assertIn(mr_pid, monitor_mrs)
                    _, mr = mrs[mr_pid]
                    go_id = int((mr.get("m_GameObject") or {}).get("m_PathID", 0))
                    self.assertNotIn(go_id, ext_targets)
                    cur = go_id
                    seen = 0
                    while cur and seen < 256:
                        self.assertNotIn(cur, switcher_gos)
                        reasons = comps_by_go.get(cur)
                        if reasons and not reasons.issubset(consol.INTRA_RENDERER_MONITOR_SCRIPTS):
                            violations.append(
                                f"{lv} cross-mon mr={mr_pid} blocked by {sorted(reasons)}"
                            )
                            break
                        cur = parent_go.get(cur, 0)
                        seen += 1

            # Independently verify every intra-renderer group is strictly single-MR, never disables
            # its MR, and only carries monitor-screen exclusions.
            disabled_set = set(plan["mrs_to_disable"])
            for (mesh_pid, mr_pid, rep_si), items in plan["intra_renderer_groups"].items():
                self.assertEqual({it[0] for it in items}, {mr_pid})
                self.assertNotIn(mr_pid, disabled_set)
                _, mr = mrs[mr_pid]
                go_id = int((mr.get("m_GameObject") or {}).get("m_PathID", 0))
                cur = go_id
                seen = 0
                while cur and seen < 256:
                    reasons = comps_by_go.get(cur)
                    if reasons and not reasons.issubset(consol.INTRA_RENDERER_MONITOR_SCRIPTS):
                        violations.append(
                            f"{lv} intra mr={mr_pid} blocked by non-monitor exclusion {sorted(reasons)}"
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

    def test_level30_and_level32_dynamic_concrete_and_intra_renderer_monitor_consolidation(self):
        if UnityPy is None:
            self.skipTest("UnityPy is not installed")
        sh_data = batch_scenes.locate_sh_data()
        if sh_data is None:
            self.skipTest("SUPERHOT SH_Data directory not available")

        # level30 (TowerBorder):
        # - 16 static-batched biurowiec-mini-01-model (XULM/Concrete DYNAMIC) MRs merge into 1 draw (-15 draws)
        #   while PiramidaFogOverrider stays excluded.
        # - 8 konrad-konsoleta-pulpit-03-model consoles merge their 8 unclaimed concrete casings into the
        #   static concrete batches AND consolidate 72 monitor screen slots down to 5 lightmap-grouped
        #   keeper slots (-67 monitor screen draws, -387+ total draws) with intact 10-slot m_Materials.
        lv30_bytes = (sh_data / "level30").read_bytes()
        plan30 = consol.plan_level_consolidation(lv30_bytes, sh_data, "level30")
        self.assertEqual(len(plan30["monitor_merge_groups"]) + len(plan30["intra_renderer_groups"]), 5)

        patched30, sum30 = consol.consolidate_level_bytes(lv30_bytes, sh_data, "level30")
        self.assertEqual(sum30["monitor_draws_saved"], 67)
        self.assertGreaterEqual(sum30["draws_saved"], 385)

        # Verify biurowiec-mini-01-model (16 MRs) consolidated down to 1 keeper + 15 disabled.
        biurowiec_mrs = [
            mr_pid for mr_pid, (_, mr) in plan30["mrs"].items()
            if plan30["objs"].get(mr["m_GameObject"]["m_PathID"], {}).get("m_Name") == "biurowiec-mini-01-model"
            and (mr.get("m_StaticBatchInfo") or {}).get("subMeshCount", 0) > 0
        ]
        self.assertEqual(len(biurowiec_mrs), 16)
        self.assertEqual(sum(1 for p in biurowiec_mrs if p in plan30["mrs_to_disable"]), 15)
        self.assertEqual(sum(1 for p in biurowiec_mrs if p in plan30["keeper_mrs"]), 1)

        # Re-read patched level30: verify all 8 consoles preserve intact 10-slot m_Materials,
        # exact total screen indices across the 5 enabled keepers, and zero non-keeper screen slots.
        orig30_env = UnityPy.load(io.BytesIO(lv30_bytes))
        patched30_env = UnityPy.load(io.BytesIO(patched30))
        console_mrs = (3851, 4013, 4278, 4418, 4464, 4465, 4485, 4616)
        orig_screen_total = 0
        new_screen_total = 0
        enabled_consoles = 0
        for mr_pid in console_mrs:
            orig_mr = orig30_env.file.objects[mr_pid].read_typetree()
            new_mr = patched30_env.file.objects[mr_pid].read_typetree()
            self.assertEqual(len(new_mr["m_Materials"]), 10)
            if new_mr["m_Enabled"]:
                enabled_consoles += 1
            fs = orig_mr["m_StaticBatchInfo"]["firstSubMesh"]
            go = orig30_env.file.objects[orig_mr["m_GameObject"]["m_PathID"]].read_typetree()
            mf = next(
                orig30_env.file.objects[c["component"]["m_PathID"]].read_typetree()
                for c in go["m_Component"]
                if orig30_env.file.objects[c["component"]["m_PathID"]].type.name == "MeshFilter"
            )
            mesh_pid = mf["m_Mesh"]["m_PathID"]
            orig_sms = orig30_env.file.objects[mesh_pid].read_typetree()["m_SubMeshes"]
            new_sms = patched30_env.file.objects[mesh_pid].read_typetree()["m_SubMeshes"]
            orig_screen_total += sum(orig_sms[fs + s]["indexCount"] for s in range(1, 10))
            new_screen_total += sum(new_sms[fs + s]["indexCount"] for s in range(1, 10))
            for s in range(2, 10):
                self.assertEqual(new_sms[fs + s]["indexCount"], 0)
        self.assertEqual(enabled_consoles, 5)
        self.assertEqual(new_screen_total, orig_screen_total)

        # level33 (TowerTop3):
        # - On raw level33 (zero index-buffer slack), Stage-1 + unlit no-lightmap + shattered ashtray
        #   deactivation cleanly saves >= 315 draws and 26 crystal shards without growing the file.
        lv33_bytes = (sh_data / "level33").read_bytes()
        patched33_raw, sum33_raw = consol.consolidate_level_bytes(lv33_bytes, sh_data, "level33")
        self.assertEqual(len(patched33_raw), len(lv33_bytes))
        self.assertGreaterEqual(sum33_raw["monitor_draws_saved"], 33)
        self.assertGreaterEqual(sum33_raw["draws_saved"], 315)
        self.assertEqual(sum33_raw["shattered_gos_deactivated"], 1)
        self.assertEqual(sum33_raw["shattered_shards_disabled"], 26)

        # - Composed on decimated level33 (real Vita pack order), Stage-2 cross-Combined-Mesh
        #   consolidation packs merged vertex+index chunks into freed Mesh Arena space, saving
        #   >= 12 cross-CM draws (>= 40 monitor draws, >= 330 total draws) with exact file size
        #   and bit-identical RSHP round-trip.
        import tempfile
        sys.path.insert(0, str(REPO / "tools"))
        import asset_patches
        import decimate_vita_meshes as dvm
        with tempfile.TemporaryDirectory() as tmp:
            dvm.decimate_dir(sh_data, Path(tmp), only_files={"level33"})
            dec33_bytes = (Path(tmp) / "level33").read_bytes()
        patched33, sum33 = consol.consolidate_level_bytes(dec33_bytes, sh_data, "level33")
        self.assertEqual(len(patched33), len(lv33_bytes))
        self.assertGreaterEqual(sum33["host_meshes"], 2)
        self.assertGreaterEqual(sum33["cross_cm_draws_saved"], 12)
        self.assertGreaterEqual(sum33["monitor_draws_saved"], 40)
        self.assertGreaterEqual(sum33["draws_saved"], 330)
        self.assertEqual(sum33["shattered_gos_deactivated"], 1)
        self.assertEqual(sum33["shattered_shards_disabled"], 26)

        # Verify patched level33 re-reads with GO 964 (Shattered Instance) deactivated and exact RSHP round-trip.
        rshp = asset_patches.encode_patch(lv33_bytes, patched33)
        self.assertEqual(asset_patches.apply_patch_bytes(lv33_bytes, rshp), patched33)
        env33_after = UnityPy.load(io.BytesIO(patched33))
        self.assertFalse(env33_after.file.objects[964].parse_as_dict()["m_IsActive"])
        plan33_after = consol.plan_level_consolidation(patched33, sh_data, "level33")
        self.assertEqual(plan33_after["shattered_gos_to_deactivate"], [])

        # level23 (HackerRoom): MonitorScreenDistributorSwitcher blocks cross-controller screen merge
        # on its 22 ending monitors while still consolidating all 30 concrete monitor casings.
        # Steam build 27089675 assigns path_id 1849; GOG build 59053193918415346 assigns 1850.
        lv23_bytes = (sh_data / "level23").read_bytes()
        plan23 = consol.plan_level_consolidation(lv23_bytes, sh_data, "level23")
        self.assertEqual(len(plan23["monitor_switcher_gos"]), 1)
        self.assertTrue(plan23["monitor_switcher_gos"].issubset({1849, 1850}), plan23["monitor_switcher_gos"])
        _, sum23 = consol.consolidate_level_bytes(lv23_bytes, sh_data, "level23")
        self.assertGreaterEqual(sum23["draws_saved"], 1720)

        # level36 (Office236): dual-MonitorScreenController consoles keep [0,2,3] and [4,5] separate (-6 intra draws).
        lv36_bytes = (sh_data / "level36").read_bytes()
        plan36 = consol.plan_level_consolidation(lv36_bytes, sh_data, "level36")
        self.assertEqual(len(plan36["intra_renderer_groups"]), 4)
        _, sum36 = consol.consolidate_level_bytes(lv36_bytes, sh_data, "level36")
        self.assertEqual(sum36["intra_renderer_draws_saved"], 6)
        self.assertGreaterEqual(sum36["draws_saved"], 150)

        # level32 (TowerCorridor): static-batch consolidation saves >= 400 draws cleanly.
        lv32_bytes = (sh_data / "level32").read_bytes()
        _, sum32 = consol.consolidate_level_bytes(lv32_bytes, sh_data, "level32")
        self.assertGreaterEqual(sum32["draws_saved"], 400)

    def test_all_39_scenes_broken_active_shattered_instances_sweep(self):
        if UnityPy is None:
            self.skipTest("UnityPy is not installed")
        sh_data = batch_scenes.locate_sh_data()
        if sh_data is None:
            self.skipTest("SUPERHOT SH_Data directory not available")

        levels = sorted(
            (p.name for p in sh_data.iterdir() if p.is_file() and p.name.startswith("level") and p.name[5:].isdigit()),
            key=lambda n: int(n[5:]),
        )
        found = {}
        for lv in levels:
            src_bytes = (sh_data / lv).read_bytes()
            plan = consol.plan_level_consolidation(src_bytes, sh_data, lv)
            gos = plan["shattered_gos_to_deactivate"]
            if gos:
                found[lv] = (len(gos), plan["shattered_shards_disabled"])
                patched, summary = consol.consolidate_level_bytes(src_bytes, sh_data, lv)
                self.assertEqual(len(patched), len(src_bytes))
                self.assertEqual(summary["shattered_gos_deactivated"], len(gos))
                self.assertEqual(summary["shattered_shards_disabled"], plan["shattered_shards_disabled"])
                env_after = UnityPy.load(io.BytesIO(patched))
                for gpid in gos:
                    self.assertFalse(env_after.file.objects[gpid].parse_as_dict()["m_IsActive"])

        self.assertEqual(
            found,
            {
                "level12": (2, 52),
                "level26": (2, 52),
                "level27": (1, 26),
                "level31": (2, 52),
                "level33": (1, 26),
            },
        )


if __name__ == "__main__":
    unittest.main()
