"""Synthetic paired input evidence and a mocked offline launcher."""

from contextlib import redirect_stdout
from io import StringIO
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT), str(ROOT / "tools")]
import check_input as probe
import port

POLL = "UnityEngine.Input::GetKeyDownInt(UnityEngine.KeyCode)(13)\n"
RESPONSE = """UnityEngine.Random::RandomRangeInt(System.Int32,System.Int32)(1, 4)
UnityEngine.Object::SetName(UnityEngine.Object,System.String)(GameObject#-7, str(30)#123"audio: R_terminal_cursor_Enter")
UnityEngine.GameObject::Internal_AddComponentWithType(System.Type)(GameObject#-7, typeof(UnityEngine.AudioSource))
STUB UnityEngine.AudioSource::PlayHelper(UnityEngine.AudioSource,System.UInt64)
"""


class InputTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.work = Path(tmp.name)
        self.control, self.pressed = self.work / "control", self.work / "pressed"
        for folder, tapped in ((self.control, False), (self.pressed, True)):
            (folder / "run").mkdir(parents=True)
            (folder / "keys.txt").write_text(probe.SCRIPT if tapped else "")
            (folder / "run/radical.log").write_text(f"I input-script keys.txt: {2 if tapped else 0} events\n")
            self.states(folder, probe.TAP if tapped else None)
            self.trace(folder, RESPONSE if tapped else "")
        boot = patch.object(probe.check_boot, "check", return_value=True)
        self.boot = boot.start()
        self.addCleanup(boot.stop)
        output = redirect_stdout(StringIO())
        output.__enter__()
        self.addCleanup(output.__exit__, None, None, None)

    def states(self, folder, difference):
        rows = (f"STATE f={i} h={int(i == difference):016x} n=5\n" for i in range(probe.FRAMES))
        (folder / "run/state.tsv").write_text("".join(rows))

    def trace(self, folder, response, at=probe.TAP):
        rows = (f"frame {i}\n{POLL}" + (response if i == at else "") for i in probe.TRACE)
        (folder / "trace.txt").write_text("".join(rows))

    def test_accepts_stub_and_implemented_play_request(self):
        probe.compare(self.control, self.pressed)
        self.assertEqual(self.boot.call_count, 2)
        self.trace(self.pressed, RESPONSE.replace("STUB ", ""))
        probe.compare(self.control, self.pressed)

    def test_failed_boot_and_ignored_script(self):
        self.boot.side_effect = [True, False]
        with self.assertRaisesRegex(ValueError, "managed boot"):
            probe.compare(self.control, self.pressed)
        self.boot.side_effect = None
        (self.pressed / "run/radical.log").write_text("I input-script keys.txt: 0 events\n")
        with self.assertRaisesRegex(ValueError, "event count"):
            probe.compare(self.control, self.pressed)

    def test_requires_first_difference_on_tap(self):
        for frame in (probe.TAP - 1, probe.TAP + 1, None):
            self.states(self.pressed, frame)
            with self.assertRaisesRegex(ValueError, "first state difference"):
                probe.compare(self.control, self.pressed)
        (self.pressed / "run/state.tsv").write_text("")
        with self.assertRaisesRegex(ValueError, "state records"):
            probe.compare(self.control, self.pressed)

    def test_requires_ordered_response_only_in_tap_frame(self):
        self.trace(self.control, RESPONSE)
        with self.assertRaisesRegex(ValueError, "control"):
            probe.compare(self.control, self.pressed)
        self.trace(self.control, "")
        for response, frame in ((RESPONSE, probe.TAP + 1), (RESPONSE.replace("(1, 4)", "(1, 5)"), probe.TAP),
                                (RESPONSE.replace("#-7", "#5", 1), probe.TAP),
                                ("\n".join(reversed(RESPONSE.splitlines())) + "\n", probe.TAP)):
            self.trace(self.pressed, response, frame)
            with self.assertRaises(ValueError):
                probe.compare(self.control, self.pressed)

    @patch("port.locate")
    @patch("port.load_module")
    @patch("port.run", return_value=0)
    def test_capture_uses_fresh_work_dirs(self, run, load, locate):
        locate.return_value.radical.return_value = self.work / "engine"
        load.return_value.child_env.side_effect = dict
        with patch.object(port, "WORK", self.work):
            pair = probe.capture(self.work / "game")
            other = probe.capture(self.work / "game")
        self.assertNotEqual(pair, other)
        self.assertEqual([c.kwargs["work"] for c in run.call_args_list], [*pair, *other])
        self.assertEqual([(p / "keys.txt").read_text().strip() for p in pair], ["", probe.SCRIPT])
        for call in run.call_args_list:
            self.assertEqual(call.args[2], 3150)
            self.assertEqual(call.kwargs["work"].parent.parent, self.work)
            self.assertEqual(call.kwargs["env"], dict(RADICAL_INPUT_SCRIPT="keys.txt", RADICAL_STATE_HASH=1,
                                                       RADICAL_FIXED_DISPLAY="960x544",
                                                       RADICAL_RENDER_SHOT="2999,3149",
                                                       RADICAL_ICALL_TRACE="trace.txt",
                                                       RADICAL_ICALL_TRACE_FRAMES="2999-3010"))


if __name__ == "__main__":
    unittest.main()
