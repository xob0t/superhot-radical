"""Synthetic resume, replay and level handover evidence."""

from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import check_menu_return as menu
import check_resume as resume
import check_third as third


class ResumeTest(unittest.TestCase):
    def setUp(self):
        self.callbacks = {f"{scene}FlowControl.{method}": (calls, 0)
                          for scene in (resume.check_intro.ALLEY, resume.THIRD)
                          for method, calls in (("Start", 1), ("Update", 300))}
        self.end = f"end of run: active scene '{resume.THIRD}', 1 loaded"
        self.replay = "I objects  AddComponent(SHReplays.SHMimicComponent) on 'Mimic'\n"
        self.log = ("I scene    LoadScene(0 'PCFirst', mode=Single) -> handle 1 [before frame 0]\n"
                    "I scene    LoadScene(1 'SHMenu', mode=Single) -> handle 2 [frame 37]\n"
                    "I input-script frame 3000: tap Return\n"
                    "I input-script frame 3002: up Return (tap)\n"
                    f"I scene    LoadScene(4 '{resume.check_intro.ALLEY}', mode=Single) -> handle 3 [frame 3225]\n")
        for f, event in resume.EVENTS[1:]:
            if f == resume.HANDOVER:
                self.log += self.replay
            self.log += f"I input-script frame {f}: {event}\n"
        self.log += f"I scene    LoadScene(5 '{resume.THIRD}', mode=Single) -> handle 4 [frame {resume.ENTRY}]\n"
        self.log += "I progress " + self.end
        self.nav_end = self.end.replace(resume.THIRD, resume.check_intro.ALLEY)
        self.nav_log = (
            "I scene    LoadScene(0 'PCFirst', mode=Single) -> handle 1 [before frame 0]\n"
            "I scene    LoadScene(1 'SHMenu', mode=Single) -> handle 2 [frame 37]\n"
            "I input-script frame 3000: tap Return\n"
            "I input-script frame 3002: up Return (tap)\n"
            f"I scene    LoadScene(4 '{resume.check_intro.ALLEY}', mode=Single) -> handle 3 [frame 3225]\n"
            + "".join(f"I input-script frame {f}: {event}\n" for f, event in resume.NAV_EVENTS[1:])
            + "I progress " + self.nav_end
        )

    def test_escape_and_continue_preserve_the_scene_and_clock_sequence(self):
        scene = resume.check_intro.ALLEY
        end = f"end of run: active scene '{scene}', 1 loaded"
        log = (self.log.split("I input-script frame 3592:")[0]
               + "I input-script frame 3650: down Escape\nI input-script frame 3658: up Escape\n"
               + "I scene    LoadScene(1 'SHMenu', mode=Single) -> handle 4 [frame 3877]\n"
               + "I input-script frame 6500: tap Return\nI input-script frame 6502: up Return (tap)\n"
               + f"I scene    LoadScene(4 '{scene}', mode=Single) -> handle 5 [frame 6725]\n" + end)
        calls = {f"{scene}FlowControl.Start": (2, 0), f"{scene}FlowControl.Update": (1077, 0)}
        menu.check_route(log, end, calls)
        for bad in (self.log, log.replace("3877", "3878"), log.replace("up Escape", "up Space"),
                    log.replace("6725", "6726"), log + "\n" + log):
            with self.assertRaises(ValueError):
                menu.check_route(bad, end, calls)
        with self.assertRaises(ValueError):
            menu.check_route(log, end, self.callbacks)
        rows = [f"DETAIL f={f} s=- globals time={t}\n" for f, t in menu.CLOCK.items()]
        resume.check_clock(rows, menu.CLOCK)
        with self.assertRaises(ValueError):
            resume.check_clock([s.replace("0.022779167", "0.022825") for s in rows], menu.CLOCK)
        with self.assertRaises(ValueError):
            resume.check_route(log, end, calls)

    def test_resume(self):
        self.assertEqual(resume.check_route(self.log, self.end, self.callbacks), resume.ENTRY)
        self.assertEqual([int(line.split()[1]) for line in resume.KEYS.splitlines()],
                         sorted(f for f, _ in resume.EVENTS))

    def test_navigation_shares_alley_prefix_and_cannot_pass_as_a_clear(self):
        prefix = "".join(f"frame {f} {event}\n" for f, event in resume.ALLEY_PREFIX)
        self.assertTrue(resume.KEYS.startswith(prefix))
        self.assertTrue(resume.route_spec(False, True)[0].startswith(prefix))
        self.assertEqual(resume.NAV_FRAMES, 5386)
        with self.assertRaises(ValueError):
            resume.route_spec(True, True)
        log = self.nav_log
        end = self.nav_end
        name = f"{resume.check_intro.ALLEY}FlowControl.Update"
        callbacks = {**self.callbacks, name: (2161, 0)}
        resume.check_route(log, end, callbacks, navigation=True)
        with self.assertRaises(ValueError):
            resume.check_route(log, end, callbacks)
        for bad in (self.log, log.replace("3225", "3226"), log.replace("5285", "5284"),
                    log.replace("active scene", "inactive scene"), log + log):
            with self.assertRaises(ValueError):
                resume.check_route(bad, end, callbacks, navigation=True)
        with self.assertRaises(ValueError):
            resume.check_route(log, end, {**callbacks, name: (2160, 0)}, navigation=True)

    def test_second_navigation_reference_requires_every_frame_to_move(self):
        keys, frames = resume.route_spec(False, True, 3001)
        self.assertEqual(frames, 5387)
        self.assertEqual(keys, "".join(f"frame {f + 1} {event}\n" for f, event in resume.NAV_EVENTS))
        for corridor, navigation, frame in ((True, False, 3001), (False, False, 3001), (False, True, 3002)):
            with self.assertRaises(ValueError):
                resume.route_spec(corridor, navigation, frame)
        end = self.nav_end
        callbacks = {**self.callbacks, f"{resume.check_intro.ALLEY}FlowControl.Update": (2161, 0)}
        log = self.nav_log
        for frame in reversed([3000, 3002, 3225, *(f for f, _ in resume.NAV_EVENTS[1:])]):
            log = log.replace(f"frame {frame}", f"frame {frame + 1}")
        resume.check_route(log, end, callbacks, navigation=True, menu_frame=3001)
        with self.assertRaises(ValueError):
            resume.check_route(log, end, callbacks, navigation=True)
        for frame in (3001, 3003, 3226, 5286):
            with self.assertRaises(ValueError):
                resume.check_route(log.replace(str(frame), str(frame - 1)), end, callbacks,
                                   navigation=True, menu_frame=3001)

    def test_navigation_requires_four_complete_tracks_and_camera(self):
        def row(frame, obj, pos, path):
            x, y, z = pos
            return f"DETAIL f={frame} s=- go id={obj} px={x} py={y} pz={z} path={path}\n"
        rows = [row(f, i, pos, "Enemy/EnemyBody") for i, track in enumerate(resume.NAV_AGENTS)
                for f, pos in track.items()]
        def error(data):
            return resume.check_agents(data, 0)
        self.assertEqual(error(rows), 0)
        for bad in (rows[1:], rows + rows[:1], [*rows[:-1], rows[-1].replace("id=3", "id=4")],
                    [rows[0].replace("py=1.95", "py=nan"), *rows[1:]]):
            with self.assertRaises(ValueError):
                error(bad)
        self.assertGreater(error([s.replace("px=13.0857", "px=13.5") for s in rows]), 0.1)
        samples = [row(f, 1, pos, path) for f, pos in resume.NAV_PLAYER.items()
                   for path in ("_Player", "_Player/CameraRoot/Camera/_Camera/StandardCamera")]
        self.assertEqual(resume.check_positions(samples, resume.NAV_PLAYER, 0, "alley"), 0)
        with self.assertRaises(ValueError):
            resume.check_positions(samples[:-1], resume.NAV_PLAYER, 0, "alley")

    def test_projection_requires_first_advancing_frame_on_both_timings(self):
        for delay in (0, 1):
            def rows(change_frame=None, height=None):
                for obj, track in enumerate(resume.NAV_AGENTS):
                    for f, (x, y, z) in track.items():
                        if obj == 0 and f == change_frame:
                            y = height
                        yield (f"DETAIL f={f + delay} s=- go id={obj} px={x} py={y} pz={z} "
                               "path=Enemy/EnemyBody\n")
            self.assertEqual(resume.check_agents(rows(), delay), 0)
            for f, y in ((3225, 2.03), (3226, 2.03), (3227, 2.03), (3228, 1.95)):
                with self.assertRaisesRegex(ValueError, f"frame {f + delay}"):
                    resume.check_agents(rows(f, y), delay)

    def test_copy_is_isolated_and_only_uses_test_runs(self):
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            source = work / "intro-example"
            save = source / "sandbox" / "test"
            save.parent.mkdir(parents=True)
            save.write_bytes(b"first")
            destination = work / "resume"
            resume.copy_sandbox(work, source, destination)
            (destination / "test").write_bytes(b"second")
            self.assertEqual(save.read_bytes(), b"first")
            for other in (work / "desktop", work.parent / source.name):
                with self.assertRaises(ValueError):
                    resume.copy_sandbox(work, other, destination)

    def test_rejects_wrong_entry_replay_input_or_handover(self):
        entry = str(resume.ENTRY)
        for old, new in (("3225", "3250"), (entry, str(resume.HANDOVER - 1)), (entry, str(resume.FRAMES - 10)),
                         ("4 '", "3 '"), ("tap Return", "tap A"), ("3752: mousedown", "3752: mouseup"),
                         (self.replay, ""), ("active scene", "inactive scene")):
            with self.subTest(old=old), self.assertRaises(ValueError):
                resume.check_route(self.log.replace(old, new), self.end, self.callbacks)
        with self.assertRaises(ValueError):
            resume.check_route(self.replay + self.log.replace(self.replay, ""), self.end, self.callbacks)

    def test_corridor_requires_walk_and_both_transforms(self):
        log = self.log + "".join(f"\nI input-script frame {f}: {event}" for f, event in resume.CORRIDOR_EVENTS)
        self.assertEqual(resume.check_route(log, self.end, self.callbacks, True), resume.ENTRY)
        for bad in (self.log, log.replace(str(resume.ENTRY), str(resume.ENTRY + 1)), log.replace("down W", "down A")):
            with self.assertRaises(ValueError):
                resume.check_route(bad, self.end, self.callbacks, True)
        rows = [f"DETAIL f={resume.ENTRY + age} s=- go id=1 px={x} py={y} pz={z} path={path}\n"
                for age, (x, y, z) in resume.CORRIDOR_POSITIONS.items()
                for path in ("_Player", "_Player/CameraRoot/Camera/_Camera/StandardCamera")]
        self.assertEqual(resume.check_corridor(rows), 0)
        for bad in (rows[1:], rows[:-1], rows + rows[:1], [rows[0].replace("py=-1.39", "py=-7.73"), *rows[1:]],
                    [*rows[:-1], rows[-1].replace("py=-1.39", "py=nan")]):
            with self.assertRaises(ValueError):
                resume.check_corridor(bad)

    def test_checks_both_flow_controllers(self):
        for name in self.callbacks:
            for counts in ((0, 0), (500, 1)):
                with self.subTest(name=name), self.assertRaises(ValueError):
                    resume.check_route(self.log, self.end, {**self.callbacks, name: counts})

    def test_third_clock_requires_the_unity_scale_change(self):
        row = "DETAIL f=3300 s=- globals id=0 sub=0 frame_count=3301 time={} fixed_time=0.3"
        third.check_clock([row.format(0.301695849)])
        wrong_frame = row.replace("3300", "3299").format(0.301695849)
        for bad in ([], [row.format("nan")], [row.format(0.309983349)], [wrong_frame]):
            with self.assertRaises(ValueError):
                third.check_clock(bad)

    def test_corridor_restart_is_a_separate_route(self):
        log = self.log.split("I scene    LoadScene(4")[0]
        log += f"I scene    LoadScene(5 '{resume.THIRD}', mode=Single) -> handle 3 [frame 3225]\n"
        log += "I input-script frame 3555: down W\n"
        log += f"I scene    LoadScene(5 '{resume.THIRD}', mode=Single) -> handle 4 [frame 4091]\n"
        log += "I input-script frame 4095: up W\nI progress " + self.end
        callbacks = {f"{resume.THIRD}FlowControl.Start": (2, 0), f"{resume.THIRD}FlowControl.Update": (925, 0)}
        third.check_route(log, self.end, callbacks, restart=True)
        with self.assertRaises(ValueError):
            third.check_route(log, self.end, callbacks)
        for bad in (log.replace("4091", "4099"), log.replace("4095", "3615"), log + "\n" + log):
            with self.assertRaises(ValueError):
                third.check_route(bad, self.end, callbacks, restart=True)
        with self.assertRaises(ValueError):
            third.check_route(log, self.end, {**callbacks, f"{resume.THIRD}FlowControl.Start": (1, 0)}, restart=True)

    def test_restart_requires_the_first_slow_tick_and_scene_reset(self):
        rows = [f"DETAIL f={f} s=- globals time={t} fixed_time=0"
                for f, t in third.RESTART_CLOCK.items()]
        third.check_clock(rows, restart=True)
        for bad in (rows[:-1], rows + rows, [r.replace("1.160883237", "1.1675499") for r in rows]):
            with self.assertRaises(ValueError):
                third.check_clock(bad, restart=True)

    def test_fresh_third_room_load(self):
        log = self.log.split("I scene    LoadScene(4")[0]
        log += f"I scene    LoadScene(5 '{resume.THIRD}', mode=Single) -> handle 3 [frame 3225]\n"
        log += "I input-script frame 3555: down W\nI input-script frame 3615: up W\n"
        log += "I progress " + self.end
        callbacks = {f"{resume.THIRD}FlowControl.Start": (1, 0), f"{resume.THIRD}FlowControl.Update": (1080, 0)}
        third.check_route(log, self.end, callbacks)
        for bad in (self.log, log.replace("3225", "3226"), log.replace("3555", "3556"), log + "\n" + log):
            with self.assertRaises(ValueError):
                third.check_route(bad, self.end, callbacks)
        callbacks[f"{resume.THIRD}FlowControl.Update"] = (1079, 0)
        with self.assertRaises(ValueError):
            third.check_route(log, self.end, callbacks)
        with self.assertRaises(ValueError):
            resume.check_route(log, self.end, self.callbacks, True)

    def test_reload_matches_original_scene_ages(self):
        rows = [f"DETAIL f={third.ENTRY + age} s=- go id=1 px={x} py={y} pz={z} path={path}\n"
                for age, (x, y, z) in resume.CORRIDOR_POSITIONS.items()
                for path in ("_Player", "_Player/CameraRoot/Camera/_Camera/StandardCamera")]
        self.assertEqual(resume.check_corridor(rows, third.ENTRY), 0)
        with self.assertRaises(ValueError):
            resume.check_corridor(rows)
        with self.assertRaises(ValueError):
            resume.check_corridor(rows[:-1], third.ENTRY)

    def test_reload_only_copies_resume_sandboxes(self):
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            source = work / "resume-second"
            (source / "sandbox").mkdir(parents=True)
            (source / "sandbox" / "save").write_bytes(b"test")
            resume.copy_sandbox(work, source, work / "third", second_clear=True)
            self.assertEqual((work / "third" / "save").read_bytes(), b"test")
            for other in (work / "intro-first", work / "desktop", work.parent / source.name):
                with self.assertRaises(ValueError):
                    resume.copy_sandbox(work, other, work / "other", second_clear=True)

    def test_third_advance_requires_replay_handover_and_fourth_level_updates(self):
        end = f"end of run: active scene '{third.FOURTH}', 1 loaded"
        log = (self.log.split("I scene    LoadScene(4")[0]
               + f"I scene    LoadScene(5 '{resume.THIRD}', mode=Single) -> handle 3 [frame 3225]\n")
        for f, event in third.ADVANCE_INPUT:
            if f == third.ADVANCE_HANDOVER:
                log += self.replay
            log += f"I input-script frame {f}: {event}\n"
        log += f"I scene    LoadScene(6 '{third.FOURTH}', mode=Single) -> handle 4 [frame {third.ADVANCE_ENTRY}]\n"
        log += "I progress " + end
        callbacks = {f"{scene}FlowControl.{method}": (calls, 0)
                     for scene in (resume.THIRD, third.FOURTH)
                     for method, calls in (("Start", 1), ("Update", 300))}
        self.assertEqual(third.check_route(log, end, callbacks, advance=True), third.ADVANCE_ENTRY)
        for bad in (log.replace(self.replay, ""), log.replace(str(third.ADVANCE_ENTRY), str(third.ADVANCE_HANDOVER - 1)),
                    log.replace("6 '", "5 '"), log.replace("active scene", "inactive scene")):
            with self.assertRaises(ValueError):
                third.check_route(bad, end, callbacks, advance=True)
        with self.assertRaises(ValueError):
            third.check_route(log, end, {**callbacks, f"{third.FOURTH}FlowControl.Update": (100, 0)}, advance=True)
