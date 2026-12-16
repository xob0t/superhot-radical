"""Synthetic normal input and scene transitions."""

from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import check_intro as intro


class IntroTest(unittest.TestCase):
    def setUp(self):
        self.end = f"end of run: active scene '{intro.INTRO}', 1 loaded"
        self.log = f"""I scene    LoadScene(0 'PCFirst', mode=Single) -> handle 1 [before frame 0]
I scene    LoadScene(1 'SHMenu', mode=Single) -> handle 2 [frame 37]
I input-script frame 3000: tap Return
I input-script frame 7740: tap A
I scene    LoadScene(3 '{intro.INTRO}', mode=Single) -> handle 3 [frame 8951]
I progress {self.end}
"""
        self.callbacks = {"SettingsInit.Awake": (1, 0), "SettingsInit.Start": (1, 0),
                          "SHGUI.Update": (9763, 0), f"{intro.INTRO}FlowControl.Start": (1, 0),
                          "TimeControl.LateUpdate": (849, 0)}

    def test_intro_after_keyboard_input(self):
        self.assertEqual(intro.check_route(self.log, self.end, self.callbacks), 8951)
        self.assertEqual(len(intro.KEYS.splitlines()), 441)
        self.assertTrue(intro.KEYS.endswith("frame 7740 tap A\n"))

    def test_rejects_missing_menu_early_scene_and_no_input(self):
        for old, new in (("SHMenu", "Other"), ("8951", "120"), ("8951", "7400"), ("8951", "9799"),
                         ("tap Return", "tap Space"), ("active scene", "unloaded scene")):
            with self.subTest(old=old), self.assertRaises(ValueError):
                intro.check_route(self.log.replace(old, new), self.end, self.callbacks)

    def test_requires_level_updates_and_clean_start(self):
        for name, result in [("TimeControl.LateUpdate", (5, 0)), (f"{intro.INTRO}FlowControl.Start", (1, 1))]:
            with self.assertRaises(ValueError):
                intro.check_route(self.log, self.end, {**self.callbacks, name: result})

    def test_walk_checks_both_transforms_and_release(self):
        log = self.log + "I input-script frame 9431: down W\nI input-script frame 9731: up W\n"
        rows = [f"DETAIL f={frame} s=- go id=7 sub=0 px={x} py={y} pz={z} path={path}\n"
                for frame, (x, y, z) in intro.WALK_SAMPLES.items()
                for path in ("_Player", "_Player/CameraRoot/Camera/_Camera/StandardCamera")]
        intro.check_walk(log, 8951, rows)
        self.assertTrue(intro.WALK_KEYS.startswith(intro.KEYS))
        for bad in (rows[:-1], rows + [rows[-1]], [s.replace("7.61", "7.55") for s in rows],
                    [s.replace("7.61", "nan") for s in rows], [s.replace("s=-", "s=1") for s in rows]):
            with self.assertRaises(ValueError):
                intro.check_walk(log, 8951, bad)
        with self.assertRaises(ValueError):
            intro.check_walk(log, 8952, rows)
        with self.assertRaises(ValueError):
            intro.check_walk(log.replace("up W", "up A"), 8951, rows)

    def test_navigation_requires_two_continuous_tracks_and_mouse_transitions(self):
        log = "".join(f"I input-script frame {f}: {event} 0\n" for f, event in intro.MOUSE)
        rows = [f"DETAIL f={f} s=- go id={i} sub=0 px={x} py={y} pz={z} path=Enemy\n"
                for i, path in enumerate(intro.AGENT_PATHS) for f, (x, y, z) in path.items()]
        intro.check_navigation(log, reversed(rows))
        self.assertEqual(len(intro.MOUSE), 10)
        self.assertTrue(intro.NAV_KEYS.startswith(intro.WALK_KEYS))
        for invalid in (rows[1:], rows + rows[:1], [rows[0].replace("id=0", "id=2")] + rows[1:],
                        [s.replace("px=", "px=nan ignore=") for s in rows],
                        [s.replace("px=", "px=0 ignore=") for s in rows]):
            with self.assertRaises(ValueError):
                intro.check_navigation(log, invalid)
        with self.assertRaises(ValueError):
            intro.check_navigation(log.replace("mouseup", "mousedown", 1), rows)

    def test_restart_checks_actual_scene_timing_and_input(self):
        end = self.end
        log = self.log.split("I progress")[0]
        log += "".join(f"I input-script frame {f}: {event}\n" for f, event in intro.STRAFE)
        log += "".join(f"I input-script frame {f}: {event} 0\n" for f, event in intro.MOUSE)
        log += f"I scene    LoadScene(3 '{intro.INTRO}', mode=Single) -> handle 4 [frame 11860]\n"
        log += "I progress " + end
        with self.assertRaises(ValueError):
            intro.check_route(log, end, self.callbacks, True)
        self.callbacks[f"{intro.INTRO}FlowControl.Start"] = (2, 0)
        self.assertEqual(intro.check_route(log, end, self.callbacks, True), 8951)
        self.assertEqual(intro.script(restart=True), intro.RESTART_KEYS)
        frames = [int(line.split()[1]) for line in intro.RESTART_KEYS.splitlines()]
        self.assertEqual(frames, sorted(frames))
        for bad in (self.log, log.replace("11860", "11830"), log.replace("11860", "11981"),
                    log.replace("up D", "up W"),
                    log.replace("mousedown", "mouseup"), log.replace("handle 4", "bad"),
                    log.replace(f"3 '{intro.INTRO}', mode=Single) -> handle 4",
                                "1 'SHMenu', mode=Single) -> handle 4")):
            with self.assertRaises(ValueError):
                intro.check_route(bad, end, self.callbacks, True)

    def test_strafe_rejects_stuck_player(self):
        log = "I input-script frame 9431: down W\nI input-script frame 9731: up W\n"
        rows = [f"DETAIL f={frame} s=- go id=7 px={x} py={y} pz={z} path={path}\n"
                for frame, (x, y, z) in intro.WALK_SAMPLES.items()
                for path in ("_Player", "_Player/CameraRoot/Camera/_Camera/StandardCamera")]
        rows.extend(f"DETAIL f={f} s=- go id=7 px={x} py={y} pz={z} path=_Player\n"
                    for f, (x, y, z) in intro.RESTART_POSITIONS.items())
        intro.check_walk(log, 8951, rows, True)
        for bad in (rows[:-1], rows[:-1] + [rows[-1].replace("-8.3", "-9.6019")]):
            with self.assertRaises(ValueError):
                intro.check_walk(log, 8951, bad, True)

    def test_advance_needs_replay_handover_and_second_level_updates(self):
        end = f"end of run: active scene '{intro.ALLEY}', 1 loaded"
        events = [(9431, "down W"), (9731, "up W"), *intro.ADVANCE_INPUT]
        self.assertEqual(intro.script(advance=True), intro.KEYS + "".join(
            f"frame {f} {action}\n" for f, action in events))
        replay = "I objects  AddComponent(SHReplays.SHMimicComponent) on 'Mimic'\n"
        log = self.log.split("I progress")[0]
        for f, action in events:
            if f == 12550:
                log += replay
            log += f"I input-script frame {f}: {action}\n"
        log += f"I scene    LoadScene(4 '{intro.ALLEY}', mode=Single) -> handle 4 [frame 12843]\n"
        log += "I progress " + end
        update = f"{intro.ALLEY}FlowControl.Update"
        callbacks = {**self.callbacks, f"{intro.ALLEY}FlowControl.Start": (1, 0), update: (2158, 0)}
        self.assertEqual(intro.check_route(log, end, callbacks, advance=True), 8951)
        for bad in (log.replace(replay, ""), log.replace(replay, "") + replay,
                    log.replace("12843", "12549"), log.replace("12843", "14990"),
                    log.replace("12550: mousedown", "12550: mouseup"),
                    log.replace("mouse -180 30", "mouse 180 30"), log.replace(intro.ALLEY, intro.INTRO)):
            with self.assertRaises(ValueError):
                intro.check_route(bad, end, callbacks, advance=True)
        for counts in ((119, 0), (2158, 1)):
            with self.assertRaises(ValueError):
                intro.check_route(log, end, {**callbacks, update: counts}, advance=True)

    def test_alley_requires_pickup_transition_and_retention(self):
        log = "".join(f"I input-script frame {f}: {event}\n" for f, event in intro.ALLEY_INPUT)
        self.assertEqual(intro.script(alley=True), intro.ADVANCE_KEYS + "".join(
            f"frame {f} {event}\n" for f, event in intro.ALLEY_INPUT))
        container = "_Player/Hands/Standard/Weapon/Container/"
        held = container + "player-pistol-with-hands-model"
        rows = [f"DETAIL f={f} s=- go id=5 path={path}\n" for f, path in (
            (13365, "Pickups/PistolGunPickup 1"), (13365, container + "player-hand-model"),
            (13435, held), (14000, held))]
        intro.check_alley(log, rows)
        for bad in (rows[1:], rows[:-1], rows + rows[2:3],
                    rows + [rows[0].replace("13365", "13435")],
                    rows + [rows[2].replace("13435", "13365")],
                    [row.replace(" go ", " anim ") for row in rows]):
            with self.assertRaises(ValueError):
                intro.check_alley(log, bad)
        with self.assertRaises(ValueError):
            intro.check_alley(log.replace("mousedown", "mouseup"), rows)

    def test_alley_checks_player_and_camera_after_first_clear(self):
        log = "I input-script frame 9431: down W\nI input-script frame 9731: up W\n"
        positions = {**intro.WALK_SAMPLES, **intro.ADVANCE_POSITIONS, **intro.ALLEY_POSITIONS}
        rows = [f"DETAIL f={f} s=- go id=7 px={x} py={y} pz={z} path={path}\n"
                for f, (x, y, z) in positions.items()
                for path in ("_Player", "_Player/CameraRoot/Camera/_Camera/StandardCamera")]
        intro.check_walk(log, 8951, rows, advance=True, alley=True)
        for bad in (rows[:-1], rows[:-2] + rows[-1:], [s.replace("21.3793", "21.0") for s in rows]):
            with self.assertRaises(ValueError):
                intro.check_walk(log, 8951, bad, advance=True, alley=True)
