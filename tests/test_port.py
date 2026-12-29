"""Offline launch contract without loading the game or starting a player."""

import hashlib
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
        self.engine = port.locate().radical_root()
        self.enterContext(patch.object(port, "PACKAGE", self.folder))
        self.enterContext(patch.object(port, "PACK", self.folder / "game-pack.json"))
        self.managed = self.game / "Demo_Data/Managed/Game.dll"
        self.managed.parent.mkdir(parents=True)
        self.managed.write_bytes(b"game")
        (self.folder / "Compat.cs").write_text("class Compat {}")
        port.PACK.write_text(json.dumps({
            "format": 1, "name": "demo", "assemblies": [
                {"name": "Compat", "replacement": {
                    "sources": ["Compat.cs"], "references": ["mscorlib.dll"], "new_assembly": True}},
                {"name": "Game"},
            ],
            "game": {"scripting": "mono", "managed_dir": "Demo_Data/Managed",
                     "builds": [{"name": "build", "files": {
                         "Demo_Data/Managed/Game.dll": hashlib.sha256(b"game").hexdigest()}}]},
        }))
        packs = port.load_module("pack", self.engine / "tools/recovered/pack.py")
        self.info = self.folder / "build-info.json"
        self.info.write_text(json.dumps({
            "pack_digest": packs.load(port.PACK).digest, "game_build": "build", "backend": "dn2cpp",
            "replaced": ["Compat"], self.dll.name: hashlib.sha256(b"test").hexdigest(),
        }))

    @patch("port.cecil", return_value=Path("Mono.Cecil.dll"))
    @patch("port.subprocess.run")
    def test_pc_build_uses_mono_intermediates(self, run, _cecil):
        port.build(self.engine, self.game)
        args = run.call_args.args[0]
        self.assertEqual(args[args.index("--dn2cpp-float-semantics") + 1], "mono")
        self.assertEqual(args[-2:], ["il2cpp", "package"])

    @patch("port.subprocess.call")
    def test_hidden_bounded_offline_run(self, call):
        work = self.folder / "route"
        port.run(self.engine, self.game, 7, work=work, env={
            "RADICAL_WINDOW": "normal", "RADICAL_AUDIO": "device",
            "Radical_Window": "normal", "radical_audio": "device",
            "RADICAL_INPUT_SCRIPT": "keys.txt", "RADICAL_RENDER_SHOT": "5",
        })
        args = call.call_args.args[0]
        env = call.call_args.kwargs["env"]
        self.assertEqual(args, [self.engine / "build/radical.exe", "--game", self.game,
                                "--game-assembly", self.dll, "--work", work, "--schemas", port.SCHEMAS,
                                "--frames", "7"])
        self.assertEqual(env["RADICAL_WINDOW"], "hidden")
        self.assertEqual(env["RADICAL_AUDIO"], "null")
        self.assertNotIn("Radical_Window", env)
        self.assertNotIn("radical_audio", env)
        self.assertEqual(env["RADICAL_FIXED_DT"], "1")
        self.assertEqual(env["RADICAL_INPUT_SCRIPT"], "keys.txt")
        self.assertEqual(env["RADICAL_RENDER_SHOT"], "5")
        self.assertEqual(call.call_args.kwargs["cwd"], work)
        self.assertTrue(work.is_dir())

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
        self.assertNotIn("--frames", args)
        self.assertEqual(args[args.index("--work") + 1], self.folder / "desktop")
        self.assertEqual(call.call_args.kwargs["cwd"], self.folder / "desktop")
        self.assertEqual({k: v for k, v in env.items() if k.upper().startswith("RADICAL_")},
                         {"RADICAL_WINDOW": "normal", "RADICAL_AUDIO": "device"})
        with patch.object(port, "WORK", self.folder):
            port.play(self.engine, self.game, 10)
        self.assertEqual(call.call_args.args[0][-2:], ["--frames", "10"])

    @patch("port.subprocess.call")
    def test_play_checks_the_package_and_hidden_runs_are_bounded(self, call):
        self.dll.write_bytes(b"different")
        with self.assertRaises(SystemExit):
            port.play(self.engine, self.game, 10)
        for frames in (-1, 0, 2147483648):
            with self.subTest(frames=frames), self.assertRaises(ValueError):
                port.run(self.engine, self.game, frames, env={"RADICAL_WINDOW": "normal"})
        with self.assertRaises(ValueError):
            port.launch(self.engine, self.game, 0, self.folder, {"RADICAL_WINDOW": "hidden"})
        call.assert_not_called()

    @patch("port.subprocess.call")
    def test_missing_or_stale_package_never_launches(self, call):
        self.assertEqual(port.verified_assembly(self.engine, self.game), self.dll)
        info = json.loads(self.info.read_text())
        for key in ("game_build", "pack_digest", "backend", "replaced", self.dll.name):
            with self.subTest(key=key), self.assertRaisesRegex(SystemExit, "Run port.py build again"):
                self.info.write_text(json.dumps({**info, key: [] if key == "replaced" else "other"}))
                port.run(self.engine, self.game, 1)
        self.info.write_text(json.dumps(info))
        self.dll.unlink()
        with self.assertRaisesRegex(SystemExit, "Run port.py build first"):
            port.run(self.engine, self.game, 1)
        call.assert_not_called()

    @patch("port.subprocess.call")
    def test_rejects_changed_install(self, call):
        self.managed.write_bytes(b"changed")
        with self.assertRaisesRegex(SystemExit, "not a build"):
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
