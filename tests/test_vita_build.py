"""Unit tests for the PS Vita build wrapper and first-launch shader release contract."""

import importlib.util
from pathlib import Path
import tempfile
from types import SimpleNamespace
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

    def test_older_pipeline_supports_standalone_exports_only(self):
        with (
            patch.object(vita_build, "_pipeline", return_value=SimpleNamespace(STAGES=["recover"])),
            patch.object(vita_build, "export_livearea", return_value=Path("art")) as art,
            patch.object(vita_build, "export_trophies", return_value=Path("TROPHY.TRP")) as trophies,
            patch.object(vita_build, "subprocess") as process,
        ):
            self.assertEqual(vita_build.main(["--export-livearea", "art", "--export-trophies"]), 0)
            self.assertEqual(art.call_args.kwargs["out_dir"], Path("art").resolve())
            trophies.assert_called_once()
            for args in (["--api-version"], ["--export-trophies", "recover"], []):
                with self.assertRaisesRegex(SystemExit, "Update Radical or set RADICAL_ROOT"):
                    vita_build.main(args)
            trophies.assert_called_once()
            process.run.assert_not_called()

    def test_stage_selection_and_forwarding(self):
        with (
            patch.object(vita_build.port, "installed_game", return_value=Path("game")),
            patch.object(vita_build.port, "cecil"),
            patch.object(vita_build, "ensure_schemas") as schemas,
            patch.object(vita_build, "export_livearea") as art,
            patch.object(vita_build, "export_trophies") as trophies,
            patch.object(vita_build, "verify_release_vpk") as verify,
            patch.object(vita_build, "subprocess") as process,
        ):
            run = process.run
            run.return_value.returncode = 0
            for args in (["--", "recover"], ["--dn2cpp-opt", "vpk", "recover"],
                         ["--preserve-list", "package", "recover"], ["--help"], ["--api-version"]):
                with self.subTest(args=args):
                    self.assertEqual(vita_build.main(["--release", *args]), 0)
                    cmd = run.call_args.args[0]
                    self.assertEqual(cmd[-len(args):], args)
                    self.assertNotIn("--release", cmd)
                    self.assertNotIn("--first-launch-shaders", cmd)
                    schemas.assert_not_called()
                    art.assert_not_called()
                    trophies.assert_not_called()
                    verify.assert_not_called()

            self.assertEqual(vita_build.main(["--release", "--", "package"]), 0)
            schemas.assert_called_once()
            art.assert_not_called()
            trophies.assert_not_called()
            verify.assert_not_called()

            self.assertEqual(vita_build.main(["--dn2cpp-opt", "recover"]), 0)
            art.assert_called_once()
            trophies.assert_called_once()
            cmd = run.call_args.args[0]
            self.assertIn("--precompile-shaders", cmd)
            self.assertIn("--vita-livearea", cmd)
            self.assertIn("--vita-trophy", cmd)
            self.assertEqual(vita_build.main([]), 0)
            self.assertEqual(art.call_count, 2)
            self.assertEqual(trophies.call_count, 2)

    def test_explicit_overrides_and_reserved_options(self):
        args = ["--schemas=custom", "--vita-livearea", "art", "--vita-trophy=custom", "--", "vpk"]
        cmd = vita_build.build_command(Path("engine"), Path("game"), args, livearea="auto", trophy="auto")
        self.assertEqual(cmd[-len(args):], args)
        self.assertNotIn("--schemas", cmd)
        self.assertNotIn("--vita-trophy", cmd)
        self.assertEqual(cmd.count("--vita-livearea"), 1)
        with patch.object(vita_build, "export_livearea") as art:
            with self.assertRaisesRegex(SystemExit, "owned"):
                vita_build.main(["--export-livearea", "--arch=x64"])
            art.assert_not_called()

    def test_defaults_to_precompiled_shaders_with_schemas(self):
        cmd = vita_build.build_command(self.engine, self.game, ["package", "vpk"], schemas=self.schemas)
        self.assertIn("--arch", cmd)
        self.assertEqual(cmd[cmd.index("--arch") + 1], "armv7")
        self.assertEqual(cmd[cmd.index("--backend") + 1], "dn2cpp")
        self.assertIn("--vita-opt=-O2", cmd)
        self.assertNotIn("--dn2cpp-float-semantics", cmd)
        self.assertNotIn("--first-launch-shaders", cmd)
        self.assertEqual(cmd.count("--precompile-shaders"), 1)
        self.assertEqual(cmd[cmd.index("--schemas") + 1], str(self.schemas))
        self.assertEqual(cmd[cmd.index("--radical-exe") + 1], str(self.exe))

    def test_release_and_explicit_first_launch(self):
        for release, args in [(True, []), (False, ["--first-launch-shaders"])]:
            with self.subTest(release=release):
                cmd = vita_build.build_command(self.engine, self.game, args, release=release)
                self.assertEqual(cmd.count("--first-launch-shaders"), 1)
                self.assertNotIn("--precompile-shaders", cmd)
                self.assertIn("--schemas", cmd)

    def test_explicit_cache_skips_precompile(self):
        cmd = vita_build.build_command(self.engine, self.game, ["--vita-shader-cache", "cache", "vpk"])
        self.assertNotIn("--precompile-shaders", cmd)
        self.assertNotIn("--first-launch-shaders", cmd)
        self.assertIn("--vita-shader-cache", cmd)

    def test_local_precompile_shaders_still_supported(self):
        cmd = vita_build.build_command(
            self.engine, self.game, ["--precompile-shaders", "--vita-test-controls", "package", "vpk"],
            schemas=self.schemas,
        )
        self.assertEqual(cmd.count("--precompile-shaders"), 1)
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
        self.assertNotIn("--precompile-shaders", cmd)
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
            "sce_sys/trophy/SPHT00001_00/TROPHY.TRP": b"\xdc\xa2\x4d\x00" + b"\x00" * 60,
            "radical-game.txt": b"data ux0:radical-data/superhot/Data\ncg_programs app0:cg/cg-programs.txt\n",
        })
        self.assertEqual(vita_build.verify_release_vpk(good), 68)

        precomp = _write_vpk(self.root / "precomp.vpk", {
            "eboot.bin": b"ELF",
            "cg-jobs.bin": b"RCGJ" + b"\x00" * 16,
            "shader-cache.bin": b"RGXP",
            "sce_sys/trophy/SPHT00001_00/TROPHY.TRP": b"\xdc\xa2\x4d\x00" + b"\x00" * 60,
            "radical-game.txt": b"data ux0:radical-data/superhot/Data\n",
        })
        with self.assertRaisesRegex(ValueError, "Precompiled shaders are for local builds only"):
            vita_build.verify_release_vpk(precomp)

        missing_jobs = _write_vpk(self.root / "nojobs.vpk", {
            "eboot.bin": b"ELF",
            "sce_sys/trophy/SPHT00001_00/TROPHY.TRP": b"\xdc\xa2\x4d\x00" + b"\x00" * 60,
            "radical-game.txt": b"data ux0:radical-data/superhot/Data\n",
        })
        with self.assertRaisesRegex(ValueError, "Release VPK needs cg-jobs.bin"):
            vita_build.verify_release_vpk(missing_jobs)

        missing_trp = _write_vpk(self.root / "notrp.vpk", {
            "eboot.bin": b"ELF",
            "cg-jobs.bin": b"RCGJ" + b"\x00" * 16,
            "radical-game.txt": b"data ux0:radical-data/superhot/Data\n",
        })
        with self.assertRaisesRegex(ValueError, "sce_sys/trophy/SPHT00001_00/TROPHY.TRP"):
            vita_build.verify_release_vpk(missing_trp)

        bad_trp = _write_vpk(self.root / "badtrp.vpk", {
            "eboot.bin": b"ELF",
            "cg-jobs.bin": b"RCGJ" + b"\x00" * 16,
            "sce_sys/trophy/SPHT00001_00/TROPHY.TRP": b"NOPE" + b"\x00" * 60,
            "radical-game.txt": b"data ux0:radical-data/superhot/Data\n",
        })
        with self.assertRaisesRegex(ValueError, "unexpected header"):
            vita_build.verify_release_vpk(bad_trp)

        test_ctl = _write_vpk(self.root / "testctl.vpk", {
            "eboot.bin": b"ELF",
            "cg-jobs.bin": b"RCGJ" + b"\x00" * 16,
            "sce_sys/trophy/SPHT00001_00/TROPHY.TRP": b"\xdc\xa2\x4d\x00" + b"\x00" * 60,
            "radical-game.txt": b"data ux0:radical-data/superhot/Data\ntest_controls 1\n",
        })
        with self.assertRaisesRegex(ValueError, "test_controls"):
            vita_build.verify_release_vpk(test_ctl)

    def test_parse_trophy_args_and_want_trophies(self):
        fwd, no_trp, exp = vita_build.parse_trophy_args(["--no-trophies", "vpk"])
        self.assertEqual(fwd, ["vpk"])
        self.assertTrue(no_trp)
        self.assertIsNone(exp)

        fwd, no_trp, exp = vita_build.parse_trophy_args(["--export-trophies"])
        self.assertEqual(fwd, [])
        self.assertFalse(no_trp)
        self.assertEqual(exp, "")

        fwd, no_trp, exp = vita_build.parse_trophy_args(["--export-trophies", "out/trp", "vpk"])
        self.assertEqual(fwd, ["vpk"])
        self.assertEqual(exp, "out/trp")

        fwd, no_trp, exp = vita_build.parse_trophy_args(["--export-trophies=out/eq"])
        self.assertEqual(fwd, [])
        self.assertEqual(exp, "out/eq")

        # Must not consume a stage name as the directory argument.
        fwd, no_trp, exp = vita_build.parse_trophy_args(["--export-trophies", "vpk"])
        self.assertEqual(fwd, ["vpk"])
        self.assertEqual(exp, "")

        self.assertTrue(vita_build.want_trophies([]))
        self.assertTrue(vita_build.want_trophies(["package", "vpk"]))
        self.assertTrue(vita_build.want_trophies(["vpk"]))
        self.assertFalse(vita_build.want_trophies(["recover", "repair", "link", "il2cpp"]))
        self.assertFalse(vita_build.want_trophies(["package"]))
        self.assertFalse(vita_build.want_trophies(["vpk"], no_trophies=True))
        self.assertFalse(vita_build.want_trophies(["--no-trophies", "vpk"]))
        self.assertFalse(vita_build.want_trophies(["--vita-trophy", "SPHT00001_00=x.trp", "vpk"]))
        self.assertFalse(vita_build.want_trophies(["--vita-trophy=SPHT00001_00=x.trp", "vpk"]))

    def test_build_command_wires_trophy_and_checks_conflicts(self):
        trp_path = self.root / "trophies" / "TROPHY.TRP"
        cmd = vita_build.build_command(
            self.engine, self.game, ["package", "vpk"], schemas=self.schemas, trophy=trp_path
        )
        self.assertIn("--vita-trophy", cmd)
        self.assertEqual(cmd[cmd.index("--vita-trophy") + 1], f"SPHT00001_00={trp_path}")

        cmd_no_vpk = vita_build.build_command(
            self.engine, self.game, ["package"], schemas=self.schemas, trophy=trp_path
        )
        self.assertNotIn("--vita-trophy", cmd_no_vpk)

        cmd_explicit = vita_build.build_command(
            self.engine, self.game, ["--vita-trophy", "SPHT00001_00=custom.trp", "vpk"],
            schemas=self.schemas, trophy=trp_path,
        )
        self.assertEqual(cmd_explicit.count("--vita-trophy"), 1)
        self.assertEqual(cmd_explicit[cmd_explicit.index("--vita-trophy") + 1], "SPHT00001_00=custom.trp")

        cmd_stripped = vita_build.build_command(
            self.engine, self.game, ["--no-trophies", "vpk"], schemas=self.schemas
        )
        self.assertNotIn("--no-trophies", cmd_stripped)
        self.assertNotIn("--vita-trophy", cmd_stripped)

        with self.assertRaises(ValueError):
            vita_build.build_command(
                self.engine, self.game, ["--no-trophies", "--vita-trophy", "SPHT00001_00=x.trp", "vpk"],
                schemas=self.schemas,
            )
        with self.assertRaises(ValueError):
            vita_build.build_command(
                self.engine, self.game, ["--no-trophies", "vpk"], schemas=self.schemas, release=True
            )

    def test_main_auto_exports_trophies_and_supports_standalone_and_no_trophies(self):
        from unittest.mock import MagicMock

        fake_locator = MagicMock(wraps=vita_build.port.locate())
        fake_locator.radical.return_value = self.engine
        fake_locator.game.return_value = self.game
        fake_run = MagicMock(return_value=MagicMock(returncode=0))
        trp_dir = self.root / "trophies"
        trp_file = trp_dir / "TROPHY.TRP"
        la_dir = self.root / "livearea"

        with (
            patch.object(vita_build, "_locator", return_value=fake_locator),
            patch.object(vita_build.port, "installed_game", return_value=self.game),
            patch.object(vita_build.port, "cecil", return_value=self.root / "Mono.Cecil.dll"),
            patch.object(vita_build, "ensure_schemas", return_value=self.schemas),
            patch.object(vita_build, "export_livearea", return_value=la_dir),
            patch.object(vita_build, "export_trophies", return_value=trp_file) as exp_trp,
            patch.object(vita_build, "subprocess", run=fake_run),
        ):
            # Standalone --export-trophies
            rc = vita_build.main(["--export-trophies", str(trp_dir)])
            self.assertEqual(rc, 0)
            exp_trp.assert_called_once_with(self.engine, out_dir=trp_dir.resolve())
            fake_run.assert_not_called()

            # Auto-export on vpk
            exp_trp.reset_mock()
            rc = vita_build.main(["--no-livearea", "vpk"])
            self.assertEqual(rc, 0)
            exp_trp.assert_called_once_with(self.engine, out_dir=vita_build.TROPHIES_DIR)
            cmd = fake_run.call_args.args[0]
            self.assertIn("--vita-trophy", cmd)
            self.assertEqual(cmd[cmd.index("--vita-trophy") + 1], f"SPHT00001_00={trp_file}")

            # Combined --export-trophies vpk exports once and forwards
            exp_trp.reset_mock()
            fake_run.reset_mock()
            rc = vita_build.main(["--export-trophies", "--no-livearea", "vpk"])
            self.assertEqual(rc, 0)
            exp_trp.assert_called_once_with(self.engine, out_dir=vita_build.TROPHIES_DIR)
            cmd = fake_run.call_args.args[0]
            self.assertEqual(cmd.count("--vita-trophy"), 1)

            # --no-trophies skips export and flag
            exp_trp.reset_mock()
            fake_run.reset_mock()
            rc = vita_build.main(["--no-livearea", "--no-trophies", "vpk"])
            self.assertEqual(rc, 0)
            exp_trp.assert_not_called()
            cmd = fake_run.call_args.args[0]
            self.assertNotIn("--vita-trophy", cmd)
            self.assertNotIn("--no-trophies", cmd)

            # --release + --no-trophies refuses cleanly
            with self.assertRaises(SystemExit):
                vita_build.main(["--release", "--no-trophies", "vpk"])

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
