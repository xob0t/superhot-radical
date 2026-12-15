"""Synthetic Radical output. No player or game data required."""

from contextlib import redirect_stderr, redirect_stdout
from io import StringIO
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import check_boot


LOG = """I settings   scene 1: Assets/Scenes/SHMenu.unity
I scene    LoadScene(0 'PCFirst', mode=Single) -> handle 1 (2 GameObjects, 2 scripts) [before frame 0]
I scene    LoadScene(1 'SHMenu', mode=Single) -> handle 2 (3 GameObjects, 3 scripts) [frame 2]
I progress end of run: active scene 'SHMenu', 1 loaded
I report   wrote work/run/icall-report.txt
"""
REPORT = """Engine icalls bound: 2 (implemented 0, stubbed 2, already registered by libil2cpp 0)
Frames completed: 3
PASS render: wrote ../render/shot-0-backbuffer.png (2x1)
PASS render: wrote ../render/shot-2-backbuffer.png (2x1)
end of run: active scene 'SHMenu', 1 loaded

Script messages run (first-run order): calls, threw
---------------------------------------------------
SettingsInit.Awake 1 0
SettingsInit.Start 1 0
SettingsInit.Update 2 0
Other.Update 3 2

Icalls called, in first-call order (1: 0 implemented, 1 stubbed)
  0  STUB+o  5  Engine::One()

All bound icalls (kind, return type, name)
------------------------------------------
STUB+o System.Boolean Engine::One()
STUB   System.Void Engine::Two()
"""
FRAMES = "frame\twork_ms\n0\t1\n1\t1\n2\t1\n"


class BootTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.run_dir = Path(tmp.name) / "run"
        self.run_dir.mkdir()
        self.write()

    def write(self, log=LOG, report=REPORT, frames=FRAMES):
        for name, text in (("radical.log", log), ("icall-report.txt", report), ("frames.tsv", frames)):
            (self.run_dir / name).write_text(text, encoding="utf-8")

    def invoke(self, expected, *flags):
        output = StringIO()
        with redirect_stdout(output), redirect_stderr(output):
            result = check_boot.main([str(self.run_dir), *flags])
        self.assertEqual(result, expected, output.getvalue())
        return output.getvalue()

    def test_managed_boot_reports_other_failures_and_only_observed_stubs(self):
        result = self.invoke(0)
        self.assertIn("SHMenu at frame 2", result)
        self.assertIn("Other.Update threw 2/3", result)
        self.assertIn("1 distinct stubbed", result)

    def test_missing_unrun_or_throwing_startup(self):
        for row, replacement in (("Awake 1 0", "Awake 1 1"), ("Start 1 0", "Start 0 0"),
                                 ("SettingsInit.Update 2 0\n", "")):
            with self.subTest(row=row):
                self.write(report=REPORT.replace(row, replacement))
                self.invoke(1)

    def test_requires_actual_transition_and_final_scene(self):
        self.write(log=LOG.replace("LoadScene(1", "UnloadScene(1"))
        self.invoke(1)
        self.write(report=REPORT.replace("'SHMenu'", "'PCFirst'"))
        self.invoke(1)
        self.write(log=LOG.replace("[frame 2]", "[frame 3]"))
        self.invoke(1)

    def test_truncated_or_missing_evidence(self):
        for data in (dict(frames=FRAMES[:-4]), dict(frames=FRAMES[:-2]),
                     dict(log=LOG[:-8]), dict(report=REPORT[:-8])):
            self.write(**data)
            self.invoke(2)
        (self.run_dir / "frames.tsv").unlink()
        self.invoke(2)

    def test_no_menu_readback(self):
        self.write(report=REPORT.replace("shot-2-backbuffer", "shot-2-rt-Camera"))
        self.invoke(0, "--inspect-render")
        self.invoke(1, "--require-non-solid")

    def test_only_current_menu_rgb_variation_counts(self):
        try:
            from PIL import Image
        except ImportError:
            self.skipTest("requires Pillow")
        render = self.run_dir.parent / "render"
        render.mkdir()
        path = render / "shot-2-backbuffer.png"
        image = Image.new("RGBA", (2, 1))
        image.putpixel((1, 0), (0, 0, 0, 255))
        image.save(path)
        image.putpixel((1, 0), (255, 0, 0, 255))
        image.save(render / "shot-0-backbuffer.png")
        image.save(render / "shot-3-backbuffer.png")
        self.invoke(0, "--inspect-render")
        self.invoke(1, "--require-non-solid")
        image.save(path)
        self.invoke(0, "--require-non-solid")


if __name__ == "__main__":
    unittest.main()
