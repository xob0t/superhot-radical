"""Synthetic evidence for the continuous opening and second-room restart."""

from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import check_continuous as route


class ContinuousTest(unittest.TestCase):
    def setUp(self):
        self.end = f"end of run: active scene '{route.intro.ALLEY}', 1 loaded"
        self.callbacks = {f"{scene}FlowControl.{name}": (count, 0)
                          for scene, starts, updates in ((route.intro.INTRO, 1, 3892), (route.intro.ALLEY, 2, 2174))
                          for name, count in (("Start", starts), ("Update", updates))}
        rows = [(f, f"I scene    LoadScene({i} '{scene}', mode=Single) -> handle {n} [frame {f}]")
                for n, (f, i, scene) in enumerate(((0, 0, "PCFirst"), (37, 1, "SHMenu"),
                                                   (8951, 3, route.intro.INTRO), (12843, 4, route.intro.ALLEY),
                                                   (14886, 4, route.intro.ALLEY)), 1)]
        rows.append((12000, "I objects  AddComponent(SHReplays.SHMimicComponent)"))
        for line in route.script().splitlines():
            _, frame, event = line.split(" ", 2)
            rows.append((int(frame), f"I input-script frame {frame}: {event}"))
            if event.startswith("tap "):
                up = int(frame) + 2
                rows.append((up, f"I input-script frame {up}: up {event.split()[1]} (tap)"))
        self.log = "\n".join(s for _, s in sorted(rows, key=lambda item: item[0])) + "\n" + self.end

    def test_script_preserves_mouse_deltas_and_stops_after_restart(self):
        keys = route.script()
        self.assertTrue(keys.startswith(route.intro.ADVANCE_KEYS + "frame 13210 mouse -381 3\n"))
        self.assertIn("frame 14843 mouse -339 60\n", keys)
        self.assertTrue(keys.endswith("frame 15013 up A\n"))
        self.assertEqual(max(route.POSITIONS), route.FRAMES - 1)

    def test_requires_replay_exact_restart_input_and_updates(self):
        route.check_route(self.log, self.end, self.callbacks)
        for bad in (self.log.replace("14886", "14885"), self.log.replace("12843", "12844"),
                    self.log.replace("Mimic", "Missing"), self.log.replace("15013", "15014"),
                    self.log.replace("3002: up", "3002: down"), self.log + "\n" + self.log):
            with self.assertRaises(ValueError):
                route.check_route(bad, self.end, self.callbacks)
        for key in self.callbacks:
            with self.assertRaises(ValueError):
                route.check_route(self.log, self.end, {**self.callbacks, key: (0, 0)})
        with self.assertRaises(ValueError):
            route.resume.check_route(self.log, self.end, self.callbacks)

    def test_four_agent_tracks_require_consistent_instances_through_the_turn(self):
        self.assertEqual(len(route.AGENTS), 4)
        rows = []
        for obj, track in enumerate(route.AGENTS):
            self.assertTrue(track.keys() <= route.POSITIONS.keys())
            for f, (x, y, z) in track.items():
                rows.append(f"DETAIL f={f} s=- go id={obj} px={x} py={y} pz={z} path=Enemy/EnemyBody\n")
        self.assertEqual(route.check_agents(rows), 0)
        for bad in (rows[:-1], [rows[0].replace("id=0 ", "id=20 "), *rows[1:]],
                    [row.replace("pz=-4.1593 ", "pz=-4.7428 ") for row in rows]):
            with self.assertRaises(ValueError):
                route.check_agents(bad)

    def test_player_only_during_transition(self):
        rows = [f"DETAIL f={f} s=- go id=1 px={x} py={y} pz={z} path=_Player\n"
                for f, (x, y, z) in route.POSITIONS.items()]
        self.assertEqual(route.resume.check_positions(rows, route.POSITIONS, 0, "test", camera=False), 0)
        for bad in (rows[:-1], [*rows, rows[0]], [rows[0].replace("py=3.61", "py=nan"), *rows[1:]]):
            with self.assertRaises(ValueError):
                route.resume.check_positions(bad, route.POSITIONS, 0, "test", camera=False)
        with self.assertRaises(ValueError):
            route.resume.check_positions(rows, route.POSITIONS, 0, "test")
