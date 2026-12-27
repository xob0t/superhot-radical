"""Offline launch contract without loading the game or starting a player."""

import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import port


class LaunchTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.folder = Path(tmp.name)
        self.dll = self.folder / "GameAssembly.dll"
        self.dll.write_bytes(b"test")
        self.game = self.folder / "game"
        self.engine = self.folder / "engine"
        package = patch.object(port, "PACKAGE", self.folder)
        package.start()
        self.addCleanup(package.stop)
        module = patch.object(port, "load_module")
        self.pipeline = module.start().return_value
        self.addCleanup(module.stop)
        self.pipeline.packs.load.return_value.digest = "pack"
        self.pipeline.check_game.return_value.build = "build"
        self.pipeline.sha256.return_value = "dll"
        info = {"pack_digest": "pack", "game_build": "build", "backend": "dn2cpp", self.dll.name: "dll"}
        (self.folder / "build-info.json").write_text(json.dumps(info))

    @patch("port.cecil", return_value=Path("Mono.Cecil.dll"))
    @patch("port.subprocess.run")
    def test_pc_build_uses_mono_intermediates(self, run, _cecil):
        port.build(self.engine, self.game)
        args = run.call_args.args[0]
        self.assertEqual(args[args.index("--dn2cpp-float-semantics") + 1], "mono")
        self.assertEqual(args[-2:], ["il2cpp", "package"])

    @patch("port.subprocess.call")
    def test_hidden_bounded_offline_run(self, call):
        port.run(self.engine, self.game, 7)
        args = call.call_args.args[0]
        env = call.call_args.kwargs["env"]
        self.assertEqual(args[0], self.engine / "build/radical.exe")
        self.assertEqual(args[args.index("--frames") + 1], "7")
        self.assertEqual(args[args.index("--game-assembly") + 1], self.dll)
        self.assertEqual(args[args.index("--schemas") + 1], port.SCHEMAS)
        self.assertEqual(env["RADICAL_WINDOW"], "hidden")
        self.assertEqual(env["RADICAL_AUDIO"], "null")
        self.assertEqual(env["RADICAL_FIXED_DT"], "1")
        self.assertEqual(call.call_args.kwargs["cwd"], port.WORK)

    @patch("port.subprocess.call")
    def test_manual_session_isolated_from_tests(self, call):
        with patch.object(port, "WORK", self.folder), patch.dict(port.os.environ, {
                "RADICAL_INPUT_SCRIPT": "keys.txt", "RADICAL_DATA_OVERLAY": "diagnostic",
                "RADICAL_FIXED_DT": "1", "RADICAL_TEST_CALLS": "scene.txt", "RADICAL_WINDOW": "hidden"}):
            port.play(self.engine, self.game, 0)
        args = call.call_args.args[0]
        env = call.call_args.kwargs["env"]
        self.assertEqual(args[0], self.engine / "build/radical.exe")
        self.assertEqual(args[args.index("--game-assembly") + 1], self.dll)
        self.assertEqual(args[args.index("--frames") + 1], "0")
        self.assertEqual(args[args.index("--work") + 1], self.folder / "desktop")
        self.assertEqual(call.call_args.kwargs["cwd"], self.folder / "desktop")
        self.assertEqual({k: v for k, v in env.items() if k.upper().startswith("RADICAL_")},
                         {"RADICAL_WINDOW": "normal", "RADICAL_AUDIO": "device"})

    @patch("port.subprocess.call")
    def test_play_checks_the_package_and_hidden_runs_are_bounded(self, call):
        self.pipeline.sha256.return_value = "different"
        with self.assertRaises(SystemExit):
            port.play(self.engine, self.game, 10)
        with self.assertRaises(ValueError):
            port.run(self.engine, self.game, 0)
        call.assert_not_called()

    @patch("port.subprocess.call")
    def test_missing_or_stale_package_never_launches(self, call):
        self.pipeline.check_game.return_value.build = "other"
        with self.assertRaises(SystemExit):
            port.run(self.engine, self.game, 1)
        self.pipeline.check_game.return_value.build = "build"
        self.pipeline.sha256.return_value = "different"
        with self.assertRaises(SystemExit):
            port.run(self.engine, self.game, 1)
        self.pipeline.sha256.return_value = "dll"
        self.pipeline.packs.load.return_value.digest = "changed"
        with self.assertRaises(SystemExit):
            port.run(self.engine, self.game, 1)
        self.dll.unlink()
        with self.assertRaises(SystemExit):
            port.run(self.engine, self.game, 1)
        call.assert_not_called()

    @patch("port.subprocess.call")
    def test_rejects_non_dn2cpp_package(self, call):
        path = self.folder / "build-info.json"
        info = json.loads(path.read_text())
        info["backend"] = "il2cpp"
        path.write_text(json.dumps(info))
        with self.assertRaises(SystemExit):
            port.run(self.engine, self.game, 1)
        call.assert_not_called()

    def test_installed_game_falls_back_to_gog_paths(self):
        class FakeLocator:
            def __init__(self):
                self.seen = None

            def game(self, var, default):
                self.seen = (var, tuple(default))
                return default[1]

        loc = FakeLocator()
        with patch.dict(port.os.environ, {"ProgramFiles(x86)": r"C:\Program Files (x86)", "SystemDrive": "C:"}, clear=False):
            chosen = port.installed_game(loc)
        self.assertEqual(loc.seen[0], "SUPERHOT_GAME")
        paths = [str(p).replace("\\", "/") for p in loc.seen[1]]
        self.assertTrue(paths[0].endswith("Steam/steamapps/common/SUPERHOT"))
        self.assertTrue(paths[1].endswith("GOG Games/SUPERHOT"))
        self.assertTrue(paths[2].endswith("GOG Galaxy/Games/SUPERHOT"))
        self.assertEqual(chosen, loc.seen[1][1])
