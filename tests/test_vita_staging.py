"""Unit tests for PS Vita data staging and Vita3K run helper (scripts/vita/)."""

import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

REPO = Path(__file__).resolve().parents[1]


def _load(rel, name):
    spec = importlib.util.spec_from_file_location(name, REPO / rel)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


stage_data = _load("scripts/vita/stage_data.py", "superhot_test_stage_data")
vita_run = _load("scripts/vita/run.py", "superhot_test_vita_run")


class VitaStagingTests(unittest.TestCase):
    def test_pack_vita_data_path(self):
        self.assertEqual(stage_data.pack_vita_data(), "ux0:radical-data/superhot/Data")

    def test_data_files_excludes_desktop_dirs_and_mp4(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            data = root / "SH_Data"
            for rel in (
                "globalgamemanagers",
                "resources.assets",
                "level3",
                "Managed/Assembly-CSharp.dll",
                "Plugins/steam_api64.dll",
                "FFMPEGEncoding/ffmpeg.exe",
                "StreamingAssets/AttractSceneClipH264.mp4",
                "StreamingAssets/IDENT.MP4",
                "StreamingAssets/SaveIcon.png",
            ):
                p = data / rel
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_bytes(b"x")
            files = stage_data.data_files(root, data)
            names = [name for _, name in files]
            self.assertEqual(
                names,
                ["globalgamemanagers", "level3", "resources.assets", "StreamingAssets/SaveIcon.png"],
            )

    def test_apply_audio_overlay_verifies_hash(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            orig = root / "orig.assets"
            orig.write_bytes(b"orig")
            ovl = root / "overlay.assets"
            ovl.write_bytes(b"streamed")
            files = [(orig, "resources.assets"), (orig, "level3")]

            with self.assertRaises(SystemExit):
                stage_data.apply_audio_overlay(files, ovl)

            want_sha = stage_data.file_sha256(ovl)
            with patch.object(stage_data.stream_audio, "OVERLAY_SHA", want_sha):
                out = stage_data.apply_audio_overlay(files, ovl)
            self.assertEqual(out[0][0], ovl.resolve())
            self.assertEqual(out[0][1], "resources.assets")
            self.assertEqual(out[1][0], orig)

    def test_schema_files_requires_both_unity_2020_bins(self):
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            (d / "2020.3.24f1.bin").write_bytes(b"a")
            with self.assertRaises(SystemExit):
                stage_data.schema_files(d)
            (d / "2020.3.22f1.bin").write_bytes(b"b")
            out = stage_data.schema_files(d)
            self.assertEqual([name for _, name in out], ["2020.3.24f1.bin", "2020.3.22f1.bin"])

    def test_run_helper_stage_request_and_env_override(self):
        self.assertEqual(vita_run.own_envs(["--env", "RADICAL_DATA=ux0:foo", "--env=RADICAL_FRAMES=60"]),
                         {"RADICAL_DATA", "RADICAL_FRAMES"})
        cmd = vita_run.command(
            Path("/rad"), Path("/app.vpk"), Path("/out"), ["--frames", "60"],
            req="ux0:radical-data/superhot/stage.request", lock="stage-superhot",
        )
        self.assertIn("--stage-request", cmd)
        self.assertEqual(cmd[cmd.index("--stage-request") + 1], "ux0:radical-data/superhot/stage.request")
        self.assertEqual(cmd[cmd.index("--stage-lock") + 1], "stage-superhot")


if __name__ == "__main__":
    unittest.main()
