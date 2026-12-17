"""Unit tests for PS Vita data staging and Vita3K run helper (scripts/vita/)."""

import hashlib
import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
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

    def _make_fake_slim_env(self, root: Path, *, audio_overlay_sha=None):
        data = root / "game" / "SH_Data"
        data.mkdir(parents=True)
        raw = {
            "globalgamemanagers.assets.resS": b"SKIP" * 20,
            "resources.assets": b"ORIG_RES_ASSETS_DATA",
            "resources.assets.resS": b"DEAD_TEX" * 50 + b"CUBE_DATA",
            "resources.resource": b"AUDIO_BYTES" + b"VIDEO_TAIL_BYTES",
        }
        files = []
        recorded = {}
        for name, content in sorted(raw.items()):
            p = data / name
            p.write_bytes(content)
            files.append((p.resolve(), name))
            recorded[name.lower()] = {
                "name": name,
                "size": len(content),
                "sha256": hashlib.sha256(content).hexdigest(),
            }

        pack = root / "pack"
        (pack / "compacted").mkdir(parents=True)
        (pack / "trimmed").mkdir(parents=True)
        (pack / "textures.bin").write_bytes(b"PACK_TEX")
        manifest_bytes = b"MANIFEST_BYTES"
        (pack / "manifest.bin").write_bytes(manifest_bytes)
        manifest_sha = hashlib.sha256(manifest_bytes).hexdigest()
        (pack / "radical-textures.required").write_text(manifest_sha + "\n", encoding="ascii")

        comp_ress = pack / "compacted" / "resources.assets.resS"
        comp_ress.write_bytes(b"CUBE_DATA")
        comp_assets = pack / "compacted" / "resources.assets"
        comp_assets.write_bytes(b"COMP_RES_ASSETS_DATA")
        trim_res = pack / "trimmed" / "resources.resource"
        trim_res.write_bytes(b"AUDIO_BYTES")

        staging = {
            "build": "Steam build 27089675",
            "manifest_sha256": manifest_sha,
            "streams": ["globalgamemanagers.assets.ress"],
            "stripped": [],
            "trimmed": [{
                "name": "resources.resource",
                "size": recorded["resources.resource"]["size"],
                "sha256": recorded["resources.resource"]["sha256"],
                "stripped_size": trim_res.stat().st_size,
                "stripped_sha256": stage_data.file_sha256(trim_res),
            }],
            "compacted": [
                {
                    "name": "resources.assets",
                    "kind": "assets",
                    "size": recorded["resources.assets"]["size"],
                    "sha256": recorded["resources.assets"]["sha256"],
                    "compacted_size": comp_assets.stat().st_size,
                    "compacted_sha256": stage_data.file_sha256(comp_assets),
                    "cubemaps": 1,
                    "streams": ["resources.assets.resS"],
                    "audio_overlay_sha256": audio_overlay_sha,
                },
                {
                    "name": "resources.assets.resS",
                    "kind": "stream",
                    "size": recorded["resources.assets.ress"]["size"],
                    "sha256": recorded["resources.assets.ress"]["sha256"],
                    "compacted_size": comp_ress.stat().st_size,
                    "compacted_sha256": stage_data.file_sha256(comp_ress),
                    "cubemaps": 1,
                },
            ],
            "files": recorded,
        }
        (pack / "staging.json").write_text(json.dumps(staging, indent=1), encoding="utf-8")

        fake_manifest = SimpleNamespace(
            build="Steam build 27089675",
            containers=[("textures.bin", (pack / "textures.bin").stat().st_size)],
            textures=[object()],
        )
        fake_subst = SimpleNamespace(
            DEFAULT_FOLDER="radical-textures",
            REQUIRED_NAME="radical-textures.required",
            SubstError=RuntimeError,
            verify_pack=lambda p: (fake_manifest, {"manifest.bin": manifest_sha}),
        )
        return files, pack, staging, fake_subst

    def test_slim_compacted_trimmed_and_audio_overlay_verification(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            ovl_sha = stage_data.stream_audio.OVERLAY_SHA
            files, pack, staging, fake_subst = self._make_fake_slim_env(root, audio_overlay_sha=ovl_sha)

            with patch.object(stage_data, "subst", return_value=fake_subst):
                out, info = stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)
                by_name = {name: path for path, name in out}
                self.assertNotIn("globalgamemanagers.assets.resS", by_name)
                self.assertEqual(by_name["resources.assets"], (pack / "compacted" / "resources.assets").resolve())
                self.assertEqual(by_name["resources.assets.resS"], (pack / "compacted" / "resources.assets.resS").resolve())
                self.assertEqual(by_name["resources.resource"], (pack / "trimmed" / "resources.resource").resolve())
                self.assertIn("radical-textures/manifest.bin", by_name)
                self.assertIn("radical-textures/textures.bin", by_name)
                self.assertIn("radical-textures.required", by_name)
                self.assertTrue(info["audio_overlay_applied"])
                self.assertEqual(info["compacted_streams"], 1)
                self.assertEqual(info["compacted_assets"], 1)
                self.assertEqual(info["trimmed_files"], 1)
                self.assertEqual(info["compacted_saved"], 400)
                self.assertEqual(info["trimmed_saved"], 16)

                # Asking for --no-audio-overlay against an audio-overlaid compacted pack must fail.
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=False)

                # Tampering with a compacted .resS must fail SHA-256 check.
                (pack / "compacted" / "resources.assets.resS").write_bytes(b"TAMPERED!")
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)
                (pack / "compacted" / "resources.assets.resS").write_bytes(b"CUBE_DATA")

                # Unpaired compacted .resS without its patched .assets must fail.
                bad_staging = json.loads((pack / "staging.json").read_text(encoding="utf-8"))
                bad_staging["compacted"] = [e for e in bad_staging["compacted"] if e["kind"] == "stream"]
                (pack / "staging.json").write_text(json.dumps(bad_staging), encoding="utf-8")
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)

    def test_slim_rejects_unoverlaid_compacted_resources_when_audio_overlay_wanted(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            files, pack, _, fake_subst = self._make_fake_slim_env(root, audio_overlay_sha=None)
            with patch.object(stage_data, "subst", return_value=fake_subst):
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)
                out, info = stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=False)
                self.assertFalse(info["audio_overlay_applied"])
                self.assertEqual(info["compacted_streams"], 1)


if __name__ == "__main__":
    unittest.main()
