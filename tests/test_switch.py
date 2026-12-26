"""Switch tool tests with a synthetic install. No player, SDK or game required."""

from pathlib import Path
import struct
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import port
from scripts.switch import build as switch


class SwitchTests(unittest.TestCase):
    def setUp(self):
        port.WORK.mkdir(exist_ok=True)
        tmp = tempfile.TemporaryDirectory(dir=port.WORK)
        self.addCleanup(tmp.cleanup)
        self.enterContext(patch("builtins.print"))
        self.work = Path(tmp.name)
        self.engine = self.work / "engine"
        self.game = self.work / "Game Folder"
        self.target = self.work / "sdmc/switch/superhot"
        self.nro = self.work / "radical_switch.nro"
        self.schemas = self.work / "typetrees"

    @patch("port.cecil", return_value=Path("verified-cecil.dll"))
    @patch("subprocess.run")
    def test_prepare(self, run, cecil):
        self.enterContext(patch.object(port, "load_module"))
        cpp = self.work / "recovered-build/switch-arm64-dn2cpp/cpp"
        cpp.mkdir(parents=True)
        (cpp / "generated.cpp").touch()
        switch.prepare(self.engine, self.game, self.work)
        schema, package = run.call_args_list
        self.assertEqual(schema.args[0], [
            sys.executable, "-I", self.engine / "tools/typetrees/gen_schema.py",
            "2020.3.24f1", "2020.3.22f1", "--out", self.schemas])
        self.assertEqual(package.args[0], [
            sys.executable, "-I", self.engine / "tools/recovered/build.py",
            "--pack", port.PACK, "--work", self.work, "--arch", "switch-arm64",
            "--backend", "dn2cpp", "--game", self.game, "--dn2cpp-float-semantics", "mono",
            "recover", "repair", "link", "il2cpp", "package"])
        self.assertEqual(package.kwargs["env"]["MONO_CECIL"], str(cecil.return_value))
        self.assertTrue(schema.kwargs["check"] and package.kwargs["check"])
        (cpp / "generated.cpp").unlink()
        with self.assertRaisesRegex(SystemExit, "Missing generated"):
            switch.prepare(self.engine, self.game, self.work)

    def test_cli_keeps_the_install_read_only(self):
        argv = ["build.py", "prepare", "--game", str(self.game), "--work", str(self.game / "out")]
        with (patch.object(sys, "argv", argv), patch.object(port, "locate"),
              patch.object(switch, "prepare") as prepare, patch("sys.stderr") as stderr):
            with self.assertRaises(SystemExit):
                switch.main()
            self.assertIn("outside the game install", stderr.write.call_args.args[0])
            prepare.assert_not_called()

    def fixture(self):
        self.nro.write_bytes(bytes(16) + b"NRO0" + bytes(108))
        self.schemas.mkdir()
        for version in switch.SCHEMAS:
            (self.schemas / f"{version}.bin").write_bytes(
                struct.pack("<4sII", b"RTTS", 1, len(version)) + version.encode())
        self.data = self.game / "SH_Data"
        for name in (*switch.data_names(), "Managed/Assembly-CSharp.dll", "Plugins/steam_api64.dll",
                     "FFMPEGEncoding/ffmpeg.exe", "StreamingAssets/extra.DLL", "radical-textures.required"):
            f = self.data / name
            f.parent.mkdir(parents=True, exist_ok=True)
            f.write_bytes(name.encode())
        (self.game / "SH.exe").touch()
        pipeline = self.enterContext(patch.object(port, "load_module")).return_value
        pipeline.Refused = ValueError
        pipeline.install_dir.return_value = self.data
        pipeline.install_file.side_effect = lambda root, name: (root / name).resolve(strict=True)
        return pipeline

    def stage(self):
        switch.stage(self.engine, self.game, self.work, self.nro, self.schemas)

    def test_stage_original_files_only(self):
        pipeline = self.fixture()
        self.stage()
        pipeline.check_game.assert_called_once_with(self.game, pipeline.packs.load.return_value)
        self.assertEqual({p.name for p in self.target.iterdir()}, {"Data", "schemas", "radical.nro"})
        self.assertEqual((self.target / "radical.nro").read_bytes(), self.nro.read_bytes())
        for schema in self.schemas.iterdir():
            self.assertEqual((self.target / "schemas" / schema.name).read_bytes(), schema.read_bytes())
        data = self.target / "Data"
        files = {p.relative_to(data).as_posix() for p in data.rglob("*") if p.is_file()}
        self.assertEqual(len(files), 176)
        self.assertTrue({"level0", "level38", "sharedassets38.assets.resS", "resources.resource",
                         "resources.assets", "Resources/unity default resources", "StreamingAssets/Movies/ss.mp4",
                         "app.info", "boot.config", "RuntimeInitializeOnLoads.json"} <= files)
        self.assertEqual(files, set(switch.data_names()))
        for rel in files:
            self.assertEqual((data / rel).read_bytes(), rel.encode())

    def test_reject_wrong_build_before_reading_data(self):
        pipeline = self.fixture()
        pipeline.check_game.side_effect = ValueError("wrong build")
        with self.assertRaisesRegex(SystemExit, "wrong build"):
            self.stage()
        with patch.object(port, "cecil") as cecil, patch("subprocess.run") as run:
            with self.assertRaisesRegex(SystemExit, "wrong build"):
                switch.prepare(self.engine, self.game, self.work)
            cecil.assert_not_called()
            run.assert_not_called()
        pipeline.install_dir.assert_not_called()
        self.assertFalse(self.target.exists())

    def test_require_complete_assets_schemas_and_nro(self):
        self.fixture()
        self.nro.write_bytes(b"MZ")
        with self.assertRaisesRegex(SystemExit, "NRO"):
            self.stage()
        self.nro.write_bytes(bytes(16) + b"NRO0" + bytes(108))
        (self.schemas / "2020.3.22f1.bin").write_bytes((self.schemas / "2020.3.24f1.bin").read_bytes())
        with self.assertRaisesRegex(SystemExit, "2020.3.22f1"):
            self.stage()
        (self.data / "level38.resS").unlink()
        with self.assertRaises(FileNotFoundError):
            self.stage()
        self.assertFalse(self.target.exists())

    def test_partial_copy_is_not_published_or_merged(self):
        self.fixture()
        with patch("shutil.copyfile", side_effect=OSError("disk full")), self.assertRaises(OSError):
            self.stage()
        self.assertFalse(self.target.exists())
        self.target.mkdir()
        save = self.target / "save"
        save.write_bytes(b"keep")
        with self.assertRaisesRegex(SystemExit, "Already staged"):
            self.stage()
        self.assertEqual(list(self.target.iterdir()), [save])
        self.assertEqual(save.read_bytes(), b"keep")
