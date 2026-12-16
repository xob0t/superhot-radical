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
