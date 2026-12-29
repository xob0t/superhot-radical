"""Synthetic first-room replay evidence. No game files or player required."""

from contextlib import redirect_stderr, redirect_stdout
from io import StringIO
import json
from pathlib import Path
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT), str(ROOT / "tools")]
import port
import check_vita_replay as replay
import check_vita_pacing as pacing

DEATH = "I objects  AddComponent(GlassBreaker) on 'Hips'\n"
LOG = """I time     deterministic time (RADICAL_FIXED_DT): 0.033333 s per frame, no pacing
I Debug    SHCompat.Pad: native PS Vita InControl device enabled
I scene    LoadScene(3 'CezaryAddictIntro_P', mode=Single) -> handle 3 [frame 60]
I Debug    SHCompat.VitaPostFX: fixedDeltaTime=0.0333
I managed  SHCompat.VitaPiotrFlushDriver has [DefaultExecutionOrder(10800)]
I input-script frame 374: button joystick1 5 down
I input-script frame 420: button joystick1 5 down
I input-script frame 450: button joystick1 5 down
""" + 3 * DEATH + """I objects  AddComponent(SHReplays.SHMimicComponent)
I progress end of run: active scene 'CezaryAddictIntro_P', 1 loaded
"""
REPORT = """Engine icalls bound: 1 (implemented 0, stubbed 1)
Frames completed: 930
""" + "".join(f"PASS render: wrote ../render/shot-{f}-backbuffer.png (960x544)\n"
              for f in replay.SHOTS) + """
Script messages run (first-run order): calls, threw
---------------------------------------------------
Example.Update 930 0

Icalls called, in first-call order (1: 0 implemented, 1 stubbed)
Managed exceptions (0 distinct)

All bound icalls (kind, return type, name)
------------------------------------------
STUB System.Void Example::One()
"""


class ReplayTests(unittest.TestCase):
    def test_gate_uses_offline_package_and_first_room_replay(self):
        gate = json.loads((ROOT / "gate.json").read_text(encoding="utf-8"))
        self.assertEqual(gate["game_install"]["env"], "SUPERHOT_GAME")
        self.assertEqual(ROOT / gate["game_install"]["pack"], port.PACK / "game-pack.json")
        self.assertCountEqual(gate["features"], ["physics3d", "navmesh"])
        self.assertNotIn("RADICAL_WINDOW", gate["env"])
        self.assertNotIn("RADICAL_AUDIO", gate["env"])

        runtime = gate["runtime"]
        self.assertEqual(runtime["kind"], "dn2cpp")
        self.assertEqual(ROOT / runtime["game_assembly"], port.PACKAGE)
        self.assertNotIn("il2cpp_data", runtime)
        self.assertEqual(ROOT / runtime["schemas"], port.SCHEMAS)
        self.assertIn(runtime["schemas"], runtime["keep"])

        route = gate["routes"]["first-room-replay"]
        self.assertEqual(route["frames"], replay.FRAMES)
        self.assertEqual(tuple(route["shots"]), replay.SHOTS)
        self.assertEqual(ROOT / route["check"], Path(replay.__file__))
        self.assertIn(route["check"], runtime["keep"])
        self.assertIn("tools/check_boot.py", runtime["keep"])
        for key in ("input", "calls"):
            script = ROOT / route[key]
            self.assertEqual(script, ROOT / "scripts/vita" / f"replay-{key}.txt")
            self.assertTrue(script.is_file(), script)

    def test_realtime_requires_clean_three_kill_route_and_counts_transition(self):
        log = LOG.split("\n", 1)[1]
        report = "".join(line for line in REPORT.splitlines(True) if not line.startswith("PASS render:"))
        for invalid in (LOG, log + "env RADICAL_PROFILE=1", log + "env RADICAL_RENDER_SHOT=505",
                        log.replace(DEATH, "", 1), log.replace("SHMimicComponent", "")):
            with self.assertRaises(ValueError):
                pacing.first_room_windows(invalid, report)
        with self.assertRaises(ValueError):
            pacing.first_room_windows(log, REPORT)
        with tempfile.TemporaryDirectory() as temp, redirect_stdout(StringIO()), redirect_stderr(StringIO()):
            root = Path(temp)
            (root / "radical.log").write_text(log, encoding="utf-8")
            (root / "icall-report.txt").write_text(report, encoding="utf-8")
            frames = root / "frames.tsv"
            rows = ["frame\tframe_ms\tdisp_flips\tdisp_missed\tdisp_max_ms\n"]
            rows.extend(f"{i}\t33.37\t1\t0\t33.37\n" for i in range(replay.FRAMES))
            args = [str(frames), "--first-room"]
            frames.write_text("".join(rows), encoding="utf-8")
            self.assertEqual(pacing.main(args), 0)
            rows[575] = "574\t33.37\t1\t1\t50.05\n"
            frames.write_text("".join(rows), encoding="utf-8")
            self.assertEqual(pacing.main(args), 1)
            frames.write_text("".join(rows[:1] + rows[2:]), encoding="utf-8")
            with self.assertRaises(SystemExit):
                pacing.main(args)

    def test_rejects_incomplete_or_unrelated_runs(self):
        replay.check_route(LOG, REPORT)
        for missing in (DEATH, "SHMimicComponent", "DefaultExecutionOrder(10800)", "joystick1", "frame 60", "0.033333"):
            with self.subTest(missing=missing), self.assertRaises(ValueError):
                replay.check_route(LOG.replace(missing, "", 1), REPORT)
        for missing in ("shot-820", "Frames completed: 930", "Managed exceptions (0 distinct)"):
            with self.subTest(missing=missing), self.assertRaises(ValueError):
                replay.check_route(LOG, REPORT.replace(missing, ""))

    def test_glyph_background_and_missing_stroke(self):
        try:
            from PIL import Image
        except ImportError:
            self.skipTest("requires Pillow")
        with tempfile.TemporaryDirectory() as temp, redirect_stdout(StringIO()):
            render = Path(temp)
            image = Image.new("L", (960, 544), 160)
            image.paste(255, (216, 190, 220, 225))
            image.paste(255, (50, 170, 80, 200))
            for frame in (805, 835):
                image.save(render / f"shot-{frame}-backbuffer.png")
            replay.check_glyphs(render)
            image.paste(188, (230, 147, 345, 335))
            image.save(render / "shot-805-backbuffer.png")
            with self.assertRaisesRegex(ValueError, "visible glyph background"):
                replay.check_glyphs(render)
            Image.new("L", image.size, 160).save(render / "shot-805-backbuffer.png")
            with self.assertRaisesRegex(ValueError, "missing text"):
                replay.check_glyphs(render)

    def test_spawned_enemy_needs_a_continuous_standing_silhouette(self):
        try:
            from PIL import Image
        except ImportError:
            self.skipTest("requires Pillow")

        with tempfile.TemporaryDirectory() as temp, redirect_stdout(StringIO()):
            path = Path(temp) / "shot-815-backbuffer.png"
            image = Image.new("RGB", (960, 544), (60, 75, 88))
            # A bright trail and two separated groups of shards exceed 250
            # red pixels in total, but none is a standing enemy.
            image.paste("red", (385, 190, 510, 193))
            image.paste("red", (420, 240, 430, 260))
            image.paste("red", (420, 270, 430, 290))
            image.save(path)
            with self.assertRaisesRegex(ValueError, "spawned third enemy"):
                replay.check_spawned_enemy(path)
            # Dim crystal facets connect diagonally across the knees.
            image.paste((61, 50, 59), (430, 260, 436, 270))
            image.save(path)
            replay.check_spawned_enemy(path)
            image.paste((61, 50, 66), (430, 260, 436, 270))
            image.save(path)
            with self.assertRaisesRegex(ValueError, "spawned third enemy"):
                replay.check_spawned_enemy(path)

    def test_native_title_must_visibly_clip_the_settled_body(self):
        try:
            from PIL import Image
        except ImportError:
            self.skipTest("requires Pillow")

        with tempfile.TemporaryDirectory() as temp, redirect_stdout(StringIO()):
            render = Path(temp)
            for frame in replay.VITA_SHOTS:
                image = Image.new("RGB", (960, 544), "gray")
                if frame == 815:
                    image.paste("red", (525, 225, 535, 280))
                if frame != 835:
                    x = 530 if frame == 795 else 575
                    image.paste("red", (x, 310, x + 20, 325))
                image.save(render / f"shot-{frame}-backbuffer.png")
            path = render / "shot-835-backbuffer.png"
            image.paste("white", (595, 280, 655, 365))
            image.save(path)
            with self.assertRaisesRegex(ValueError, "body missing at frame 835"):
                replay.check_body(render, replay.VITA_SHOTS)
            image.paste("red", (590, 310, 595, 325))
            image.save(path)
            replay.check_body(render, replay.VITA_SHOTS)
            image.paste("gray", (595, 280, 655, 365))
            image.save(path)
            with self.assertRaisesRegex(ValueError, "body missing at frame 835"):
                replay.check_body(render, replay.VITA_SHOTS)

    def test_body_survives_and_moves(self):
        try:
            from PIL import Image
        except ImportError:
            self.skipTest("requires Pillow")

        with tempfile.TemporaryDirectory() as temp, redirect_stdout(StringIO()):
            render = Path(temp)

            def shot(frame, x, width=20, spawned_width=20, corridor_width=20, size=(960, 544)):
                image = Image.new("RGB", size, "white")
                if frame not in replay.CORRIDOR:
                    image.paste("red", (510, 260, 630, 270))  # unrelated trail above the body
                    image.paste((130, 108, 119), (x, 300, x + width, 310))
                elif corridor_width > 0:
                    image.paste((180, 40, 40), (515, 240, 515 + corridor_width, 260))
                if frame == 815 and spawned_width > 0:
                    image.paste((130, 108, 119), (420, 220, 420 + spawned_width, 265))
                image.save(render / f"shot-{frame}-backbuffer.png")

            for frame in replay.SHOTS:
                shot(frame, 530 if frame == replay.FALL else 560)
            replay.check_body(render)
            shot(replay.CORRIDOR[0], 560, corridor_width=0)
            with self.assertRaisesRegex(ValueError, "wall-slide regression"):
                replay.check_body(render)
            shot(replay.CORRIDOR[0], 560)
            shot(815, 560, spawned_width=5)
            with self.assertRaisesRegex(ValueError, "spawned third enemy"):
                replay.check_body(render)
            shot(815, 560)
            for frame in replay.SETTLED:
                shot(frame, 530)
            with self.assertRaisesRegex(ValueError, "did not move"):
                replay.check_body(render)
            shot(820, 560)
            shot(810, 560, width=9)
            with self.assertRaisesRegex(ValueError, "frame 810"):
                replay.check_body(render)
            shot(810, 560, size=(800, 450))
            with self.assertRaisesRegex(ValueError, "960x544"):
                replay.check_body(render)

    def test_hands_and_loops_checks_weapon_hand_tend_and_loop2(self):
        try:
            from PIL import Image
        except ImportError:
            self.skipTest("requires Pillow")

        with tempfile.TemporaryDirectory() as temp, redirect_stdout(StringIO()):
            render = Path(temp)

            def make_shot(frame, wpn=True, hand=False, ul_glitch=False, stray_red=False):
                image = Image.new("RGB", (960, 544), "white")
                if wpn:
                    image.paste((10, 10, 10), (580, 380, 680, 480))  # 10,000 dark pixels
                if hand:
                    image.paste((10, 10, 10), (420, 320, 540, 440))  # 14,400 dark pixels
                if ul_glitch:
                    image.paste((5, 5, 5), (20, 20, 80, 80))  # 3,600 dark pixels in upper-left
                if stray_red:
                    image.paste((180, 30, 30), (100, 200, 130, 230))  # 900 stray red pixels
                image.save(render / f"shot-{frame}-backbuffer.png")

            for f in replay.SHOTS:
                make_shot(f, wpn=(f not in (replay.THROW_HAND, replay.LOOP1_END)), hand=(f == replay.THROW_HAND))
            replay.check_hands_and_loops(render)

            # Missing held weapon in Loop #2 fails.
            make_shot(replay.LOOP2_CLEAN, wpn=False)
            with self.assertRaisesRegex(ValueError, "held weapon missing"):
                replay.check_hands_and_loops(render)
            make_shot(replay.LOOP2_CLEAN, wpn=True)

            # Stray floating red shards at Loop #2 fail.
            make_shot(replay.LOOP2_CLEAN, wpn=True, stray_red=True)
            with self.assertRaisesRegex(ValueError, "stray floating red shards"):
                replay.check_hands_and_loops(render)
            make_shot(replay.LOOP2_CLEAN, wpn=True)

            # Missing throwing hand fails.
            make_shot(replay.THROW_HAND, wpn=False, hand=False)
            with self.assertRaisesRegex(ValueError, "throwing hand missing"):
                replay.check_hands_and_loops(render)

            # Left-side stretched glitch on throwing hand fails.
            make_shot(replay.THROW_HAND, wpn=False, hand=True, ul_glitch=True)
            with self.assertRaisesRegex(ValueError, "stretched hand glitch"):
                replay.check_hands_and_loops(render)
            make_shot(replay.THROW_HAND, wpn=False, hand=True)

            # Giant black triangle at Loop #1 T_end fails.
            make_shot(replay.LOOP1_END, wpn=False, ul_glitch=True)
            with self.assertRaisesRegex(ValueError, "giant black triangle"):
                replay.check_hands_and_loops(render)
