"""Synthetic scene startup evidence."""

from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import check_scenes as scenes

LOAD = "I scene    LoadScene(15 'Example', mode=Single) -> handle 3 [frame 120]\n"
END = "end of run: active scene 'Example', 1 loaded"
LOG = ("I scene    LoadScene(0 'PCFirst', mode=Single) -> handle 1 [before frame 0]\n"
       "I scene    LoadScene(1 'SHMenu', mode=Single) -> handle 2 [frame 37]\n"
       "W test-calls TEST-ONLY scene load (RADICAL_TEST_CALLS): load-scene 15 at frame 120\n"
       + LOAD + "I progress " + END)
REPORT = f"""Engine icalls bound: 1 (implemented 0, stubbed 1)
Frames completed: 605
PASS render: wrote ../render/shot-395-backbuffer.png (960x544)
PASS render: wrote ../render/shot-599-backbuffer.png (960x544)
{END}

Script messages run (first-run order): calls, threw
---------------------------------------------------
Example.Start 1 0

Icalls called, in first-call order (1: 0 implemented, 1 stubbed)
Managed exceptions (0 distinct)

All bound icalls (kind, return type, name)
------------------------------------------
STUB System.Void Example::One()
"""


class SceneTests(unittest.TestCase):
    def test_reference_pixels(self):
        try:
            from PIL import Image
        except ImportError:
            self.skipTest("requires Pillow")

        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "original-395.png"
            Image.new("RGB", (2, 1)).save(path)
            image = Image.new("RGBA", (2, 1), (24, 0, 0, 0))
            image.putpixel((1, 0), (30, 60, 0, 255))
            # Ignore alpha, count two changed channels in one pixel only once.
            self.assertEqual(scenes.compare_frame(image, path), (19, 50, 19))
            self.assertEqual(scenes.compare_frame(Image.new("RGB", (2, 1)), path), (0, 0, 0))
            with self.assertRaises(ValueError):
                scenes.compare_frame(Image.new("RGB", (1, 2)), path)
            with self.assertRaises(FileNotFoundError):
                scenes.compare_frame(image, path.with_name("missing.png"))

    def test_edge_excludes_interior_and_counts_each_corner_once(self):
        try:
            from PIL import Image
        except ImportError:
            self.skipTest("requires Pillow")
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "original-599.png"
            image = Image.new("RGB", (20, 18))
            image.save(path)
            image.putpixel((0, 0), (60, 60, 60))
            image.putpixel((19, 17), (30, 30, 30))
            image.putpixel((7, 8), (90, 0, 0))
            image.putpixel((8, 8), (255, 255, 255))
            mae, percent, edge = scenes.compare_frame(image, path)
            self.assertAlmostEqual(mae, 375 / 360)
            self.assertAlmostEqual(percent, 400 / 360)
            self.assertAlmostEqual(edge, 120 / (360 - 4 * 2))

    def test_startup(self):
        self.assertEqual(scenes.check_startup(15, LOG, REPORT), ("Example", 1))

    def test_wrong_scene_restart_or_late_load(self):
        for log in (LOG.replace("15 ", "16 "), LOAD + LOG, LOG.replace("[frame 120]", "[frame 121]"),
                    LOG.replace("TEST-ONLY scene load", "other"),
                    LOG.replace(END, "end of run: active scene 'Other', 1 loaded")):
            with self.subTest(log=log), self.assertRaises(ValueError):
                scenes.check_startup(15, log, REPORT)

    def test_exception_or_lost_evidence(self):
        for original, wrong in (("0 distinct", "1 distinct"), ("Start 1 0", "Start 1 1"),
                                ("605", "604"), ("shot-599", "shot-600"), (END, "NATIVE CRASH:")):
            with self.subTest(original=original), self.assertRaises(ValueError):
                scenes.check_startup(15, LOG, REPORT.replace(original, wrong))
