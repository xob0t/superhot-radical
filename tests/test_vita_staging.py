"""Unit tests for PS Vita data staging and Vita3K run helper (scripts/vita/)."""

import hashlib
import importlib.util
import json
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


class ConsoleStaging(unittest.TestCase):
    def test_probe_wrapper_preserves_asset_options(self):
        args = ["--console", "test", "--dry-run", "--probe", "--no-audio-overlay"]
        with patch.object(stage_data, "staging") as load:
            shared = load.return_value
            shared.inside_lock.return_value = False
            self.assertEqual(stage_data.main(args), 0)
            shared.locked_parts.assert_called_once_with("test", stage_data.__file__, args,
                                                        stage_data.CONSOLE_PARTS, stage_data.CONSOLE_OWNER)

    def test_probe_requires_console_dry_run(self):
        with self.assertRaisesRegex(SystemExit, "--probe is for"):
            stage_data.main(["--console", "test", "--probe"])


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
            orig_sha = stage_data.file_sha256(orig)
            # Unrecognized resources.assets SHA-256 must fail closed even if overlay matches OVERLAY_SHA.
            with patch.object(stage_data.stream_audio, "OVERLAY_SHA", want_sha):
                with self.assertRaises(SystemExit):
                    stage_data.apply_audio_overlay(files, ovl)

            with patch.multiple(stage_data.stream_audio,
                                ASSETS_SHA=orig_sha,
                                OVERLAY_SHA=want_sha):
                out = stage_data.apply_audio_overlay(files, ovl)
            self.assertEqual(out[0][0], ovl.resolve())
            self.assertEqual(out[0][1], "resources.assets")
            self.assertEqual(out[1][0], orig)

            # Build-specific check: GOG resources.assets accepts GOG_OVERLAY_SHA and rejects Steam OVERLAY_SHA.
            with patch.multiple(stage_data.stream_audio,
                                GOG_ASSETS_SHA=orig_sha,
                                GOG_OVERLAY_SHA=want_sha):
                out_gog = stage_data.apply_audio_overlay(files, ovl)
                self.assertEqual(out_gog[0][0], ovl.resolve())
                steam_ovl = root / "steam_overlay.assets"
                steam_ovl.write_bytes(b"steam_streamed")
                with patch.object(stage_data.stream_audio, "OVERLAY_SHA", stage_data.file_sha256(steam_ovl)):
                    with self.assertRaises(SystemExit):
                        stage_data.apply_audio_overlay(files, steam_ovl)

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
            res_orig_sha = staging["files"]["resources.assets"]["sha256"]

            with patch.object(stage_data, "subst", return_value=fake_subst):
                # Unrecognized resources.assets SHA-256 fails closed even if overlay SHA is known.
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)

            with patch.object(stage_data, "subst", return_value=fake_subst), \
                 patch.object(stage_data.stream_audio, "ASSETS_SHA", res_orig_sha):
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
                self.assertEqual(info["audio_overlay_sha256"], ovl_sha)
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

    def test_slim_gog_audio_overlay_accepts_gog_and_rejects_steam(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gog_ovl = stage_data.stream_audio.GOG_OVERLAY_SHA
            files, pack, staging, fake_subst = self._make_fake_slim_env(root, audio_overlay_sha=gog_ovl)
            staging["build"] = "GOG build 59053193918415346"
            (pack / "staging.json").write_text(json.dumps(staging, indent=1), encoding="utf-8")
            res_orig_sha = staging["files"]["resources.assets"]["sha256"]
            fake_subst.verify_pack = lambda p: (
                SimpleNamespace(
                    build="GOG build 59053193918415346",
                    containers=[("textures.bin", (pack / "textures.bin").stat().st_size)],
                    textures=[object()],
                ),
                {"manifest.bin": staging["manifest_sha256"]},
            )
            with patch.object(stage_data, "subst", return_value=fake_subst), \
                 patch.object(stage_data.stream_audio, "GOG_ASSETS_SHA", res_orig_sha):
                _out, info = stage_data.slim(files, pack, "GOG build 59053193918415346", want_audio_overlay=True)
                self.assertTrue(info["audio_overlay_applied"])
                self.assertEqual(info["audio_overlay_sha256"], gog_ovl)

                # Steam overlay SHA on GOG resources.assets must fail closed.
                staging["compacted"][0]["audio_overlay_sha256"] = stage_data.stream_audio.OVERLAY_SHA
                (pack / "staging.json").write_text(json.dumps(staging, indent=1), encoding="utf-8")
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "GOG build 59053193918415346", want_audio_overlay=True)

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

    def test_slim_decimated_original_and_composed_over_compacted(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            ovl_sha = stage_data.stream_audio.OVERLAY_SHA
            files, pack, staging, fake_subst = self._make_fake_slim_env(root, audio_overlay_sha=ovl_sha)

            # Add level3 to SH_Data + staging["files"] and decimate both level3 (base=original)
            # and resources.assets (base=compacted, preserving Cubemap + audio_overlay composition).
            lvl3_orig = root / "game" / "SH_Data" / "level3"
            lvl3_orig.write_bytes(b"ORIG_LEVEL3_MESH_DATA")
            files.append((lvl3_orig.resolve(), "level3"))
            staging["files"]["level3"] = {
                "name": "level3",
                "size": lvl3_orig.stat().st_size,
                "sha256": stage_data.file_sha256(lvl3_orig),
            }

            (pack / "decimated").mkdir(parents=True)
            dec_lvl3 = pack / "decimated" / "level3"
            dec_lvl3.write_bytes(b"DECI_LEVEL3_MESH_DATA")
            dec_res = pack / "decimated" / "resources.assets"
            dec_res.write_bytes(b"DECI_RES_ASSETS_DATA")
            comp_res_entry = [e for e in staging["compacted"] if e["name"] == "resources.assets"][0]

            dec_rules_sha = stage_data.decimate_vita_meshes.DECIMATION_RULES_DIGEST
            staging["mesh_decimate"] = {
                "version": stage_data.decimate_vita_meshes.DECIMATION_VERSION,
                "rules_sha256": dec_rules_sha,
                "files_patched": 2,
            }
            staging["decimated"] = [
                {
                    "name": "level3",
                    "size": staging["files"]["level3"]["size"],
                    "sha256": staging["files"]["level3"]["sha256"],
                    "decimated_size": dec_lvl3.stat().st_size,
                    "decimated_sha256": stage_data.file_sha256(dec_lvl3),
                    "rules_sha256": dec_rules_sha,
                    "base": "original",
                    "base_sha256": staging["files"]["level3"]["sha256"],
                    "meshes": 9,
                    "submeshes": 9,
                    "tris_before": 344070,
                    "tris_after": 23063,
                },
                {
                    "name": "resources.assets",
                    "size": staging["files"]["resources.assets"]["size"],
                    "sha256": staging["files"]["resources.assets"]["sha256"],
                    "decimated_size": dec_res.stat().st_size,
                    "decimated_sha256": stage_data.file_sha256(dec_res),
                    "rules_sha256": dec_rules_sha,
                    "base": "compacted",
                    "base_sha256": comp_res_entry["compacted_sha256"],
                    "streams": comp_res_entry["streams"],
                    "audio_overlay_sha256": ovl_sha,
                    "meshes": 1,
                    "submeshes": 1,
                    "tris_before": 5000,
                    "tris_after": 2000,
                },
            ]
            (pack / "staging.json").write_text(json.dumps(staging, indent=1), encoding="utf-8")

            with patch.object(stage_data, "subst", return_value=fake_subst), \
                 patch.object(stage_data.stream_audio, "ASSETS_SHA", staging["files"]["resources.assets"]["sha256"]):
                out, info = stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)
                by_name = {name: path for path, name in out}
                self.assertEqual(by_name["level3"], dec_lvl3.resolve())
                self.assertEqual(by_name["resources.assets"], dec_res.resolve())
                self.assertTrue(info["audio_overlay_applied"])
                self.assertEqual(info["decimated_files"], 2)
                self.assertEqual(info["decimated_tris_before"], 349070)
                self.assertEqual(info["decimated_tris_after"], 25063)

                # Tampering with decimated file must fail SHA-256 check.
                dec_lvl3.write_bytes(b"TAMPERED_LEVEL3_DATA!")
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)
                dec_lvl3.write_bytes(b"DECI_LEVEL3_MESH_DATA")

                # Stale per-entry decimated rules_sha256 must fail loudly.
                staging["decimated"][0]["rules_sha256"] = "0" * 64
                (pack / "staging.json").write_text(json.dumps(staging, indent=1), encoding="utf-8")
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)
                staging["decimated"][0]["rules_sha256"] = dec_rules_sha

                # Stale or missing mesh_decimate.rules_sha256 must fail loudly.
                staging["mesh_decimate"]["rules_sha256"] = "f" * 64
                (pack / "staging.json").write_text(json.dumps(staging, indent=1), encoding="utf-8")
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)
                staging["mesh_decimate"]["rules_sha256"] = dec_rules_sha

                # Stale base_sha256 (after compacted was rebuilt) must fail loudly.
                staging["decimated"][1]["base_sha256"] = "0" * 64
                (pack / "staging.json").write_text(json.dumps(staging, indent=1), encoding="utf-8")
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)

    def test_slim_consolidated_over_decimated_and_original(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            ovl_sha = stage_data.stream_audio.OVERLAY_SHA
            files, pack, staging, fake_subst = self._make_fake_slim_env(root, audio_overlay_sha=ovl_sha)

            lvl15_orig = root / "game" / "SH_Data" / "level15"
            lvl15_orig.write_bytes(b"ORIG_LEVEL15_STATIC")
            files.append((lvl15_orig.resolve(), "level15"))
            staging["files"]["level15"] = {
                "name": "level15",
                "size": lvl15_orig.stat().st_size,
                "sha256": stage_data.file_sha256(lvl15_orig),
            }

            (pack / "decimated").mkdir(parents=True)
            dec_lvl15 = pack / "decimated" / "level15"
            dec_lvl15.write_bytes(b"DECI_LEVEL15_STATIC")
            dec_rules_sha = stage_data.decimate_vita_meshes.DECIMATION_RULES_DIGEST
            staging["mesh_decimate"] = {
                "version": stage_data.decimate_vita_meshes.DECIMATION_VERSION,
                "rules_sha256": dec_rules_sha,
                "files_patched": 1,
            }
            staging["decimated"] = [{
                "name": "level15",
                "size": staging["files"]["level15"]["size"],
                "sha256": staging["files"]["level15"]["sha256"],
                "decimated_size": dec_lvl15.stat().st_size,
                "decimated_sha256": stage_data.file_sha256(dec_lvl15),
                "rules_sha256": dec_rules_sha,
                "base": "original",
                "base_sha256": staging["files"]["level15"]["sha256"],
            }]

            (pack / "consolidated").mkdir(parents=True)
            con_lvl15 = pack / "consolidated" / "level15"
            con_lvl15.write_bytes(b"CONS_LEVEL15_STATIC")
            rules_sha = stage_data.consolidate_vita_static_batches.CONSOLIDATION_RULES_DIGEST
            staging["static_batch_consolidate"] = {
                "version": stage_data.consolidate_vita_static_batches.CONSOLIDATION_VERSION,
                "rules_sha256": rules_sha,
                "levels_patched": 1,
                "renderers_disabled": 100,
                "draws_saved": 553,
                "cross_cm_draws_saved": 12,
                "shattered_gos_deactivated": 1,
                "shattered_shards_disabled": 26,
            }
            staging["consolidated"] = [{
                "name": "level15",
                "size": staging["files"]["level15"]["size"],
                "sha256": staging["files"]["level15"]["sha256"],
                "base": "decimated",
                "base_sha256": stage_data.file_sha256(dec_lvl15),
                "consolidated_size": con_lvl15.stat().st_size,
                "consolidated_sha256": stage_data.file_sha256(con_lvl15),
                "rules_sha256": rules_sha,
                "draws_saved": 553,
                "cross_cm_draws_saved": 12,
                "shattered_gos_deactivated": 1,
                "shattered_shards_disabled": 26,
            }]
            (pack / "staging.json").write_text(json.dumps(staging, indent=1), encoding="utf-8")

            with patch.object(stage_data, "subst", return_value=fake_subst), \
                 patch.object(stage_data.stream_audio, "ASSETS_SHA", staging["files"]["resources.assets"]["sha256"]):
                out, info = stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)
                by_name = {name: path for path, name in out}
                self.assertEqual(by_name["level15"], con_lvl15.resolve())
                self.assertEqual(info["consolidated_files"], 1)
                self.assertEqual(info["consolidated_draws_saved"], 553)
                self.assertEqual(info["consolidated_cross_cm_draws_saved"], 12)
                self.assertEqual(info["consolidated_shattered_shards_disabled"], 26)

                # Tampered consolidated file must fail verification.
                con_lvl15.write_bytes(b"TAMPERED_LEVEL15!!!")
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)
                con_lvl15.write_bytes(b"CONS_LEVEL15_STATIC")

                # Stale per-entry rules_sha256 must fail verification.
                staging["consolidated"][0]["rules_sha256"] = "0" * 64
                (pack / "staging.json").write_text(json.dumps(staging, indent=1), encoding="utf-8")
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)
                staging["consolidated"][0]["rules_sha256"] = rules_sha

                # Stale or missing static_batch_consolidate.rules_sha256 must fail verification.
                staging["static_batch_consolidate"]["rules_sha256"] = "f" * 64
                (pack / "staging.json").write_text(json.dumps(staging, indent=1), encoding="utf-8")
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)
                del staging["static_batch_consolidate"]
                (pack / "staging.json").write_text(json.dumps(staging, indent=1), encoding="utf-8")
                with self.assertRaises(SystemExit):
                    stage_data.slim(files, pack, "Steam build 27089675", want_audio_overlay=True)


if __name__ == "__main__":
    unittest.main()
