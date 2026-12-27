"""Unit tests for static batch consolidation, BlitRenderTexture bypass, Wave 6 spike fixes, and check_perf.py."""

import importlib.util
import io
import json
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]


def _load(rel: str, name: str):
    spec = importlib.util.spec_from_file_location(name, REPO / rel)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


consol = _load("tools/consolidate_vita_static_batches.py", "superhot_test_consolidate_static")
check_perf = _load("scripts/vita/check_perf.py", "superhot_test_check_perf")


class VitaStaticBatchAndPerfTests(unittest.TestCase):
    def test_vita_static_batch_cs_contracts(self):
        src = (REPO / "recovered" / "compat" / "VitaStaticBatch.cs").read_text(encoding="utf-8")
        for token in (
            "SUPERHOT_VITA_STATIC_COMBINE",
            "MaxChunkVertices = 60000",
            "DefaultMinRenderers = 16",
            "MinDecorativeRotatorSwarm = 16",
            "MinRotatorParentCluster = 8",
            "MinSinnerUnderRotatorCluster = 8",
            "MinSinnerParentCluster = 8",
            "MinDecorativeSinnerSwarm = 32",
            "IsOpaqueWorldShaderName",
            '"SUPERHOT/Phong"',
            "IsDecorativeObjectRotator",
            "rot.overridedTarget != null",
            "rot.randomizeX || rot.randomizeY || rot.randomizeZ",
            "CandidateKind.RotatorSwarm",
            "CandidateKind.SinnerUnderRotator",
            "CandidateKind.SinnerSwarm",
            "AttachParent",
            "firstRotatorDepth > maxSinnerDepth",
            "parentW2L * item.LocalToWorld",
            "SetParent(key.AttachParent, false)",
            "compactVerts",
            "vertRemap",
            "vertOrder",
            "absorbedRotators",
            "HasAnyEnabledChildRenderer",
            "isPartOfStaticBatch",
            "lightmapScaleOffset",
            "inverse.transpose",
            "flipWinding",
            "ShadowCastingMode.Off",
            "UploadMeshData(true)",
            "VitaStaticBatch: combined ",
            "HideInDisconnect",
            "UnregisterObjectRotator",
            "UnregisterObjectSinner",
            "GunPickup",
            "Shatterable",
            "ObjectRotator",
            "BreakGlass",
            "PejAiController",
            "PejAiBodyPart",
            '"Wire"',
            "meshColor32Cache",
            "m.colors32",
            "outColors32",
            "combined.colors32",
            "new Color32(255, 255, 255, 255)",
        ):
            self.assertIn(token, src)
        # Safety: zero scene names, prefab names, or hardcoded object paths in VitaStaticBatch.cs.
        for forbidden in (
            "Pragotron",
            "Neon Sign",
            "Chinatown",
            "Lantern",
            "Pond of Happiness",
            "hallOfFame",
            "madElevator",
            "TheBridge2",
            "piCyberSpace",
            "CezaryTower",
            "CezaryTraitor",
            "CezarySurrender",
        ):
            self.assertNotIn(forbidden, src)

    def test_blit_render_texture_bypass_and_wiring_in_vita_postfx(self):
        src = (REPO / "recovered" / "compat" / "VitaPostFX.cs").read_text(encoding="utf-8")
        self.assertIn("RADICAL_SUPERHOT_VITA_BLOOM", src)
        self.assertIn("VitaScriptOpt.DisableUnusedDebugText", src)
        self.assertIn("VitaStaticBatch.CombineSceneIfNeeded", src)
        self.assertIn("VitaScriptOpt.TickObjectRotators", src)
        self.assertIn("s_TempMonoBehaviours", src)
        self.assertIn("BlitRenderTexture m_BlitRenderTexture;", src)
        self.assertIn("m_BlitRenderTexture.SrcTexture != null", src)
        self.assertIn("m_SuppressedBlitRenderTexture = true;", src)

    def test_wave6_combat_spike_fixes_contracts(self):
        compat = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        pass_src = (REPO / "recovered" / "passes" / "VitaScriptOpt.cs").read_text(encoding="utf-8")

        for token in (
            "RegisterPendingBodyPartCollision",
            "PopPendingBodyPartCollision",
            "GetBodyPartCollisionStepBudget",
            "VitaMaxBodyPartCollisionsPerStep = 2",
            "ShouldSkipExtraShatterOnDeadEnemy",
            "TryGetOrAddConstantForce",
            "CanConsumeNavPathBudget",
            "struct PickupMeta",
            "ShouldSkipGoToPlayerRepath",
            "FastGetClosestCampingPoint",
            "RegisterObjectRotator",
            "UnregisterObjectRotator",
            "TickObjectRotators",
            "DisableUnusedDebugText",
            "VitaPiotrFlushDriver",
            "ReadBonePoseCached",
            "SHRendererVisibilityKeyFrame",
            "SHFloatMaterialPropertyKeyFrame",
            "s_LodCompare",
        ):
            self.assertIn(token, compat)

        for token in (
            "PatchWave6CombatSpikes",
            "__VitaFlushPendingCollisions",
            "RegisterPendingBodyPartCollision",
            "GetBodyPartCollisionStepBudget",
            "ShouldSkipExtraShatterOnDeadEnemy",
            "TryGetOrAddConstantForce",
            "ShouldSkipGoToPlayerRepath",
            "FastGetClosestCampingPoint",
            "RegisterObjectRotator",
            "DelayedInvokeMarshal",
        ):
            self.assertIn(token, pass_src)

    def test_consolidate_shader_filter_and_union_aabb(self):
        self.assertTrue(consol.is_opaque_world_shader("XULM/Concrete (ColorCorrected + ScreenSpaceStripes) 0.86 POSTBETA"))
        self.assertTrue(consol.is_opaque_world_shader("XULM/Concrete DYNAMIC (ColorCorrected + ScreenSpaceStripes) 0.86 POSTBETA"))
        self.assertTrue(consol.is_opaque_world_shader("XULM/Emissive"))
        self.assertTrue(consol.is_opaque_world_shader("XULM/Generic Crystal 0.8 postbeta"))
        self.assertTrue(consol.is_opaque_world_shader("XULM/Self illumin + diffuse + NOFOG + POLICE"))
        self.assertTrue(consol.is_opaque_world_shader("SUPERHOT/Phong"))
        self.assertTrue(consol.is_opaque_world_shader("Standard"))
        self.assertTrue(consol.is_opaque_world_shader("Legacy Shaders/Diffuse"))

        self.assertFalse(consol.is_opaque_world_shader("XULM/FINAL Glass XULM 2.5 (gradient map + minus)"))
        self.assertFalse(consol.is_opaque_world_shader("XULM/Generic Crystal 0.8 fovindepepndent"))
        self.assertFalse(consol.is_opaque_world_shader("XULM/Monitor screen (from custom texture)"))
        self.assertFalse(consol.is_opaque_world_shader("XULM/FULL FORWARD/Black Crystal OPAQUE Fragment Always On Top FOV INDEPENDENT"))
        self.assertFalse(consol.is_opaque_world_shader("Legacy Shaders/Particles/Alpha Blended"))
        self.assertFalse(consol.is_opaque_world_shader("GUI/Text Shader"))
        self.assertFalse(consol.is_opaque_world_shader(""))

        u = consol.union_aabb([(0.0, 0.0, 0.0, 1.0, 2.0, 3.0), (4.0, 0.0, 0.0, 1.0, 1.0, 1.0)])
        self.assertAlmostEqual(u[0], 2.0)  # center x: [-1, 5] -> 2.0
        self.assertAlmostEqual(u[3], 3.0)  # extent x: 3.0
        self.assertAlmostEqual(u[4], 2.0)
        self.assertAlmostEqual(u[5], 3.0)

    def test_hof_combat_input_script_present(self):
        p = REPO / "scripts" / "vita" / "hof-combat-input.txt"
        self.assertTrue(p.is_file())
        lines = [ln.strip() for ln in p.read_text(encoding="utf-8").splitlines() if ln.strip()]
        self.assertGreaterEqual(len(lines), 40)
        self.assertTrue(any("button joystick1 5 down" in ln for ln in lines))
        self.assertFalse(any(ln.startswith("frame -1 connect") for ln in lines))

    def _write_synthetic_run(self, root: Path, *, real_combat: bool, profiled: bool = False,
                             cpu_ms_val: float = 24.0, gpu_wait: float = 8.0,
                             disp_missed: int = 0, disp_max_ms: float = 33.37):
        log_lines = [
            "I scene    LoadScene(15 'hallOfFame', mode=Single) -> handle 3 (2822 GameObjects, 3619 scripts) [frame 98]",
        ]
        if profiled:
            log_lines.append("I host     env RADICAL_PROFILE=1")
        if real_combat:
            for i in range(6):
                log_lines.append(f"I objects  new GameObject('VitaContactShadow') -> -{100 + i}")
            for i in range(6):
                log_lines.append(f"I audio    Play 'wpn_pistol_fire' on source -{200 + i}")
            for i in range(2):
                log_lines.append(f"I objects  AddComponent(AudioCachedInstance) on 'audio: enemy_shotgun_fire'")
            for i in range(7):
                log_lines.append(f"I audio    Play 'bullet_hit_wall' on source -{300 + i}")
            log_lines.append("I stats    frames 300-599: device draws 120.0 (max 140), buffer writes 9.2 (90.0 KiB)")
        else:
            log_lines.append("I objects  new GameObject('VitaContactShadow') -> -100")
            log_lines.append("I stats    frames 300-599: device draws 90.0 (max 95), buffer writes 1.2 (5.0 KiB)")
        (root / "radical.log").write_text("\n".join(log_lines) + "\n", encoding="utf-8")

        header = "frame\twork_ms\tframe_ms\tgpu_wait_ms\tdevice_draws\tdisp_flips\tdisp_missed\tdisp_max_ms\n"
        rows = [header]
        work_ms = cpu_ms_val + gpu_wait
        frame_ms = max(33.37, work_ms)
        for f in range(0, 620):
            rows.append(f"{f}\t{work_ms:.2f}\t{frame_ms:.2f}\t{gpu_wait:.2f}\t120\t1\t{disp_missed}\t{disp_max_ms:.2f}\n")
        (root / "frames.tsv").write_text("".join(rows), encoding="utf-8")

    def test_core3_requires_real_phase_combat_and_rejects_reloads(self):
        scene = "I scene    LoadScene(33 'TowerTop3', mode=Single) -> handle 3 [frame 102]\n"
        combat = ("I serialize level33: from the overlay sandbox\n"
                  "I player   messages of TowerTop3FlowControlVariant3: Start Update\n"
                  "I input-script frame 515: axis joystick1 0 1\n"
                  "I input-script frame 535: button joystick1 5 down\n"
                  "I input-script frame 550: axis joystick1 0 -1\n"
                  "I input-script frame 566: button joystick1 5 down\n"
                  "I input-script frame 580: axis joystick1 0 0\n"
                  + "I objects  AddComponent(GlassBreaker) on 'Hips'\n" * 2)

        def errors(text):
            return check_perf.check_combat_validity("core3", check_perf.parse_log_evidence(text))

        self.assertEqual(errors(scene + combat), [])
        self.assertTrue(errors(scene))
        self.assertTrue(errors(scene + combat.replace("Variant3", "Variant0")))
        self.assertTrue(errors(scene + combat.replace("535", "500")))
        self.assertTrue(errors(scene + combat.replace("550", "551")))
        self.assertTrue(errors(scene + combat.replace("566", "567")))
        self.assertTrue(errors(scene + combat + scene.replace("102", "620")))

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "radical.log").write_text(scene + combat, encoding="utf-8")
            header = "frame\twork_ms\tframe_ms\tgpu_wait_ms\tfixed_steps\tdisp_flips\tdisp_missed\tdisp_max_ms\n"
            rows = [header]
            for f in range(505, 645):
                steps = 2 if f == 515 else int(515 < f <= 580 and f % 2 == 0)
                rows.append(f"{f}\t{48 if steps else 20}\t40\t3\t{steps}\t1\t{int(f == 580)}\t40\n")
            (root / "frames.tsv").write_text("".join(rows), encoding="utf-8")

            def report(*args):
                out = io.StringIO()
                with redirect_stdout(out):
                    check_perf.main([tmp, "--json", "--max-missed", "1", *args])
                return json.loads(out.getvalue())

            result = report()
            self.assertEqual(result["scene"], "core3")
            self.assertTrue(result["passed"])
            self.assertEqual(result["metrics"]["strafe"], {
                "window": [515, 580], "fps": 25.0, "disp_missed": 1, "fixed_steps": 35,
                "step_frames": 34, "step_frame_cpu_ms_p50": 45.0, "step_frame_cpu_ms_p95": 45.0,
            })
            (root / "run.txt").write_text("env SUPERHOT_VITA_FIXED_DT=0.041666667\n", encoding="utf-8")
            self.assertFalse(report()["passed"])
            self.assertTrue(report("--allow-profiled")["passed"])

    def test_check_perf_passes_valid_combat_and_rejects_fake_idle(self):
        with tempfile.TemporaryDirectory() as tmp:
            good = Path(tmp) / "good"
            good.mkdir()
            self._write_synthetic_run(good, real_combat=True, cpu_ms_val=24.0, gpu_wait=8.0, disp_missed=0, disp_max_ms=33.37)

            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = check_perf.main([str(good), "--json"])
            self.assertEqual(rc, 0)
            doc = json.loads(buf.getvalue())
            self.assertTrue(doc["passed"])
            self.assertEqual(doc["scene"], "hallOfFame")
            self.assertAlmostEqual(doc["metrics"]["cpu_ms_p50"], 24.0, places=1)
            self.assertEqual(doc["metrics"]["cpu_over_33_33_pct"], 0.0)
            self.assertEqual(doc["metrics"]["disp_missed"], 0)
            self.assertEqual(doc["metrics"]["disp_ge_50ms_pct"], 0.0)
            self.assertGreaterEqual(doc["metrics"]["worst_1s_fps"], 29.9)

            # Fake non-combat run MUST fail!
            fake = Path(tmp) / "fake"
            fake.mkdir()
            self._write_synthetic_run(fake, real_combat=False)
            buf2 = io.StringIO()
            with redirect_stdout(buf2):
                rc2 = check_perf.main([str(fake), "--json"])
            self.assertEqual(rc2, 1)
            doc2 = json.loads(buf2.getvalue())
            self.assertFalse(doc2["passed"])
            self.assertGreaterEqual(len(doc2["failures"]), 4)

            # Profiled run MUST fail unless --allow-profiled is given!
            prof = Path(tmp) / "prof"
            prof.mkdir()
            self._write_synthetic_run(prof, real_combat=True, profiled=True)
            buf3 = io.StringIO()
            with redirect_stdout(buf3):
                rc3 = check_perf.main([str(prof), "--json"])
            self.assertEqual(rc3, 1)

            # Strict CPU p95 limit catches regressions!
            slow = Path(tmp) / "slow"
            slow.mkdir()
            self._write_synthetic_run(slow, real_combat=True, cpu_ms_val=42.0, gpu_wait=0.5, disp_missed=1, disp_max_ms=50.05)
            buf4 = io.StringIO()
            with redirect_stdout(buf4):
                rc4 = check_perf.main([str(slow), "--max-cpu-p95", "30.0", "--json"])
            self.assertEqual(rc4, 1)
            doc4 = json.loads(buf4.getvalue())
            self.assertEqual(doc4["metrics"]["cpu_over_33_33_pct"], 100.0)
            self.assertEqual(doc4["metrics"]["disp_ge_50ms_pct"], 100.0)


if __name__ == "__main__":
    unittest.main()
