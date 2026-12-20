"""Unit tests for the PS Vita build wrapper and first-launch shader release contract."""

import importlib.util
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile

REPO = Path(__file__).resolve().parents[1]


def _load_vita_build():
    spec = importlib.util.spec_from_file_location("superhot_vita_build", REPO / "scripts" / "vita" / "build.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


vita_build = _load_vita_build()


def _write_vpk(path: Path, entries: dict[str, bytes]) -> Path:
    with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for name, data in entries.items():
            zf.writestr(name, data)
    return path


class VitaBuildWrapperTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.engine = self.root / "radical"
        (self.engine / "build").mkdir(parents=True)
        self.exe = self.engine / "build" / ("radical.exe" if vita_build.os.name == "nt" else "radical")
        self.exe.write_bytes(b"exe")
        self.game = self.root / "SUPERHOT"
        self.schemas = self.root / "typetrees"

    def test_defaults_to_first_launch_shaders_with_schemas(self):
        cmd = vita_build.build_command(self.engine, self.game, ["package", "vpk"], schemas=self.schemas)
        self.assertIn("--arch", cmd)
        self.assertEqual(cmd[cmd.index("--arch") + 1], "armv7")
        self.assertEqual(cmd[cmd.index("--backend") + 1], "dn2cpp")
        self.assertIn("--vita-opt=-O2", cmd)
        self.assertNotIn("--dn2cpp-float-semantics", cmd)
        self.assertIn("--first-launch-shaders", cmd)
        self.assertNotIn("--precompile-shaders", cmd)
        self.assertEqual(cmd[cmd.index("--schemas") + 1], str(self.schemas))
        self.assertEqual(cmd[cmd.index("--radical-exe") + 1], str(self.exe))

    def test_local_precompile_shaders_still_supported(self):
        cmd = vita_build.build_command(
            self.engine, self.game, ["--precompile-shaders", "--vita-test-controls", "package", "vpk"],
            schemas=self.schemas,
        )
        self.assertIn("--precompile-shaders", cmd)
        self.assertNotIn("--first-launch-shaders", cmd)
        self.assertIn("--vita-test-controls", cmd)
        self.assertEqual(cmd[cmd.index("--schemas") + 1], str(self.schemas))
        self.assertEqual(cmd[cmd.index("--radical-exe") + 1], str(self.exe))

    def test_on_demand_no_shaders_skips_shader_flags(self):
        cmd = vita_build.build_command(self.engine, self.game, ["--no-shaders", "package"], schemas=self.schemas)
        self.assertNotIn("--first-launch-shaders", cmd)
        self.assertNotIn("--precompile-shaders", cmd)
        self.assertNotIn("--no-shaders", cmd)

    def test_codegen_only_stages_do_not_inject_shader_flags(self):
        cmd = vita_build.build_command(self.engine, self.game, ["recover", "repair", "link", "il2cpp"],
                                       schemas=self.schemas)
        self.assertNotIn("--first-launch-shaders", cmd)
        self.assertNotIn("--schemas", cmd)

    def test_release_mode_rejects_precompiled_shaders_and_test_controls(self):
        for bad in (
            ["--precompile-shaders"],
            ["--vita-shader-cache", "work/cache"],
            ["--no-shaders"],
            ["--vita-test-controls"],
        ):
            with self.subTest(args=bad):
                with self.assertRaises(ValueError):
                    vita_build.build_command(self.engine, self.game, bad, schemas=self.schemas, release=True)

    def test_mutually_exclusive_shader_modes_fail(self):
        with self.assertRaises(ValueError):
            vita_build.build_command(
                self.engine, self.game, ["--first-launch-shaders", "--precompile-shaders"], schemas=self.schemas
            )

    def test_refuses_wrapper_owned_options(self):
        for bad in (["--pack", "x"], ["--work=y"], ["--arch", "x64"], ["--backend", "il2cpp"]):
            with self.subTest(args=bad):
                with self.assertRaises(ValueError):
                    vita_build.build_command(self.engine, self.game, bad, schemas=self.schemas)

    def test_verify_release_vpk_accepts_first_launch_and_rejects_precompiled_or_test(self):
        good = _write_vpk(self.root / "good.vpk", {
            "eboot.bin": b"ELF",
            "cg-jobs.bin": b"RCGJ" + b"\x00" * 64,
            "radical-game.txt": b"data ux0:radical-data/superhot/Data\ncg_programs app0:cg/cg-programs.txt\n",
        })
        self.assertEqual(vita_build.verify_release_vpk(good), 68)

        precomp = _write_vpk(self.root / "precomp.vpk", {
            "eboot.bin": b"ELF",
            "cg-jobs.bin": b"RCGJ" + b"\x00" * 16,
            "shader-cache.bin": b"RGXP",
            "radical-game.txt": b"data ux0:radical-data/superhot/Data\n",
        })
        with self.assertRaisesRegex(ValueError, "Precompiled shaders are for local builds only"):
            vita_build.verify_release_vpk(precomp)

        missing_jobs = _write_vpk(self.root / "nojobs.vpk", {
            "eboot.bin": b"ELF",
            "radical-game.txt": b"data ux0:radical-data/superhot/Data\n",
        })
        with self.assertRaisesRegex(ValueError, "Release VPK needs cg-jobs.bin"):
            vita_build.verify_release_vpk(missing_jobs)

        test_ctl = _write_vpk(self.root / "testctl.vpk", {
            "eboot.bin": b"ELF",
            "cg-jobs.bin": b"RCGJ" + b"\x00" * 16,
            "radical-game.txt": b"data ux0:radical-data/superhot/Data\ntest_controls 1\n",
        })
        with self.assertRaisesRegex(ValueError, "test_controls"):
            vita_build.verify_release_vpk(test_ctl)

    def test_ensure_schemas_skips_when_present_and_generates_when_missing(self):
        with patch.object(vita_build.subprocess, "run") as run:
            vita_build.ensure_schemas(self.engine, self.schemas)
            run.assert_called_once()
            cmd = run.call_args.args[0]
            self.assertIn("2020.3.24f1", cmd)
            self.assertIn("2020.3.22f1", cmd)
        self.schemas.mkdir(parents=True)
        for ver in vita_build.SCHEMAS:
            (self.schemas / f"{ver}.bin").write_bytes(b"schema")
        with patch.object(vita_build.subprocess, "run") as run:
            vita_build.ensure_schemas(self.engine, self.schemas)
            run.assert_not_called()


if __name__ == "__main__":
    unittest.main()
