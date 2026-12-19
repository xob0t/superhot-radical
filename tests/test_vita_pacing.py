"""Synthetic Vita frame pacing captures."""

from contextlib import redirect_stderr, redirect_stdout
from io import StringIO
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import check_vita_pacing as pacing


class PacingTests(unittest.TestCase):
    def run_check(self, rows, *options):
        capture = "frame\tframe_ms\n" + "".join(f"{i}\t{ms}\n" for i, ms in rows)
        output = StringIO()
        with patch.object(Path, "open", return_value=StringIO(capture)), redirect_stdout(output):
            result = pacing.main(["frames.tsv", *options])
        return result, output.getvalue()

    def test_attempts_are_independent(self):
        times = [33] * 30 + [3000] + [33] * 30
        result, output = self.run_check(enumerate(times), "--window", "0-29", "--window", "31-60")
        self.assertEqual(result, 0)
        self.assertEqual(output.count("PASS"), 2)

    def test_subway_requires_multiple_deaths_in_one_attempt(self):
        def scene(index, frame):
            return f"I scene    LoadScene({index} 'scene', mode=Single) [frame {frame}]"
        death = "I objects  AddComponent(GlassBreaker) on 'Hips'"
        lines = [scene(8, 150), death, scene(1, 397), scene(8, 560), death,
                 scene(1, 798), scene(8, 970)]
        with redirect_stdout(StringIO()):
            with self.assertRaises(ValueError):
                pacing.subway_windows(lines)
            lines.extend([death, death])
            self.assertEqual(pacing.subway_windows(lines), [(220, 395), (630, 796), (1040, 1249)])
            self.assertEqual(pacing.subway_windows(lines + [scene(1, 1238)])[-1], (1040, 1236))
            self.assertEqual(pacing.subway_windows(lines + [scene(1, 1191)])[-1], (1040, 1189))
            for bad in (lines[1:], lines + [scene(1, 1060)], lines + ["env RADICAL_PROFILE=1"],
                        lines + ["env RADICAL_RENDER_SHOT=340"], lines + ["deterministic time (RADICAL_FIXED_DT)"]):
                with self.assertRaises(ValueError):
                    pacing.subway_windows(bad)

    def test_back_to_back_stalls_at_end_and_report_other_attempt(self):
        times = [33] * 28 + [127.5, 101.26] + [33] * 30
        result, output = self.run_check(enumerate(times, 100), "--window", "100-129",
                                        "--window", "130-159")
        self.assertEqual(result, 1)
        self.assertIn("max 127.50 ms at 128", output)
        self.assertIn("121-129  459.76 ms  19.58 FPS", output)
        self.assertIn("100-129  1152.76 ms  26.02 FPS", output)
        self.assertIn("PASS", output)

    def test_each_budget_is_enforced(self):
        for flag, limit in [("--max-ms", "32"), ("--min-fps-9", "31"), ("--min-fps-30", "31")]:
            with self.subTest(flag=flag):
                result, _ = self.run_check(enumerate([33] * 30), "--window", "0-29", flag, limit)
                self.assertEqual(result, 1)

    def test_invalid_evidence(self):
        rows = list(enumerate([33] * 30))
        for data, window in [(rows, "0-28"), (rows, "0-30"), (rows[1:], "0-29"),
                             (rows[:9] + rows[10:], "0-29"), (rows + rows, "0-29"),
                             (rows[:-1] + [(29, "nan")], "0-29")]:
            with self.subTest(window=window, count=len(data)), redirect_stderr(StringIO()):
                with self.assertRaises(SystemExit) as exc:
                    self.run_check(data, "--window", window)
                self.assertEqual(exc.exception.code, 2)

    def test_display_queue_and_dropped_refresh(self):
        for event, expected in (("2\t0\t33.37", 0), ("2\t1\t50.05", 1),
                                ("2\t0\t50.05", 1), ("2\t1\t33.37", 1)):
            rows = ["frame\tframe_ms\tdisp_flips\tdisp_missed\tdisp_max_ms",
                    "0\t33.37\t0\t0\t0", "1\t33.37\t" + event]
            rows.extend(f"{i}\t33.37\t1\t0\t33.37" for i in range(2, 30))
            with self.subTest(event=event), patch.object(Path, "open", return_value=StringIO("\n".join(rows))), \
                    redirect_stdout(StringIO()):
                self.assertEqual(pacing.main(["frames.tsv", "--window", "0-29", "--require-30"]), expected)

    def test_first_flip_establishes_clock_only_on_frame_zero(self):
        header = "frame\tframe_ms\tdisp_flips\tdisp_missed\tdisp_max_ms\n"
        display = {}
        pacing.read_frames(StringIO(header + "0\t114.21\t1\t0\t0\n"), display)
        self.assertEqual(display, {0: (1, 0, 0.0)})
        for row in ("1\t33\t1\t0\t0", "0\t33\t1\t1\t0", "0\t33\t2\t0\t0",
                    "1\t33\t0\t0\t33.37", "1\t33\t0\t1\t0", "1\t33\t1\t0\tnan"):
            with self.subTest(row=row), self.assertRaises(ValueError):
                pacing.read_frames(StringIO(header + row + "\n"), {})

    def test_display_evidence_required(self):
        with self.assertRaises(SystemExit) as error, redirect_stderr(StringIO()):
            self.run_check(enumerate([33] * 30), "--window", "0-29", "--require-30")
        self.assertEqual(error.exception.code, 2)
