"""Unit tests for SUPERHOT's browser VPK builder (web/, scripts/vita/stage_web.py,
tools/texture_codecs.py, tools/asset_patches.py, tools/build_vita_textures.py, and tools/superhot_trophies.py).

Run with:
    python -I -m unittest discover -s tests -p test_web_builder.py -v
"""

import gzip
import hashlib
import io
import json
import os
import shutil
import subprocess
import sys
import tarfile
import tempfile
import unittest
import zipfile
from pathlib import Path

import numpy as np
from PIL import Image

REPO = Path(__file__).resolve().parents[1]
for p in (str(REPO), str(REPO / "scripts" / "vita"), str(REPO / "tools"), str(REPO / "web")):
    if p not in sys.path:
        sys.path.insert(0, p)

import port  # noqa: E402

RADICAL = port.locate().radical(needs=("texture_subst", "web_builder"), exe=False)
for p in (str(RADICAL / "tools" / "texture-subst"), str(RADICAL / "tools" / "web-builder")):
    if p not in sys.path:
        sys.path.insert(0, p)

import asset_patches  # noqa: E402
import base_crypto  # noqa: E402
import build_vita_textures as bvt  # noqa: E402
import builder  # noqa: E402
import livearea  # noqa: E402
import stage_web  # noqa: E402
import subst  # noqa: E402
import superhot_livearea  # noqa: E402
import superhot_trophies  # noqa: E402
import texture_codecs  # noqa: E402
import trp  # noqa: E402


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def make_png_bytes(size, color) -> bytes:
    buf = io.BytesIO()
    Image.new("RGB", size, color).save(buf, format="PNG")
    return buf.getvalue()


class TestGamePackPin(unittest.TestCase):
    def test_game_pack_schema_and_key_files(self):
        doc = stage_web.load_game_pack()
        self.assertEqual(doc["format"], 1)
        self.assertEqual(doc["vita"]["title_id"], "SPHT00001")
        newest = doc["game"]["builds"][-1]
        self.assertEqual(newest["name"], "Steam build 27089675")
        files = newest["files"]
        for rel, sha in files.items():
            self.assertEqual(len(sha), 64, rel)
            int(sha, 16)
        keys = stage_web.key_files()
        self.assertGreater(len(keys), 50)
        self.assertEqual(keys, sorted(keys))
        self.assertIn("SH_Data/Managed/Assembly-CSharp.dll", keys)
        for k in keys:
            self.assertIn(k, files, f"key_file {k} missing from newest build files")


class TestTextureCodecs(unittest.TestCase):
    def test_bc1_and_bc3_parity_and_stand_in(self):
        rng = np.random.default_rng(322500)
        samples = [
            np.full((8, 8, 4), (214, 24, 34, 255), dtype=np.uint8),
            rng.integers(0, 256, size=(16, 16, 4), dtype=np.uint8),
            np.zeros((4, 4, 4), dtype=np.uint8),
        ]
        try:
            import etcpak as real_etcpak  # type: ignore
        except ImportError:
            real_etcpak = None

        for arr in samples:
            h, w, _ = arr.shape
            bc1 = texture_codecs.compress_bc1(arr.tobytes(), w, h)
            bc3 = texture_codecs.compress_bc3(arr.tobytes(), w, h)
            self.assertEqual(len(bc1), (w // 4) * (h // 4) * 8)
            self.assertEqual(len(bc3), (w // 4) * (h // 4) * 16)
            if real_etcpak is not None and not (getattr(real_etcpak, "__doc__", None) or "").startswith("tools/texture_codecs.py"):
                self.assertEqual(bc1, real_etcpak.compress_bc1(arr.tobytes(), w, h))
                self.assertEqual(bc3, real_etcpak.compress_bc3(arr.tobytes(), w, h))

    def test_setup_stand_ins(self):
        installed = builder.setup(stand_ins=True)
        self.assertIn("etcpak", installed)
        self.assertIn("texture2ddecoder", installed)


class TestAssetPatches(unittest.TestCase):
    def test_sparse_patch_round_trip_streaming_and_archive(self):
        rng = np.random.default_rng(42)
        orig = bytearray(rng.integers(1, 255, size=2000, dtype=np.uint8).tobytes())
        target = bytearray(orig)
        # Literal edits at start, middle, and end + a large zero-fill region + small literal inside zeros.
        target[0:6] = b"PATCH!"
        target[100:260] = b"\x00" * 160
        target[260:272] = b"MID_PAYLOAD!"
        target[500:540] = b"\x00" * 40
        target[1990:2000] = b"END_MARKER"

        patch = asset_patches.encode_patch(bytes(orig), bytes(target))
        fsize, ops = asset_patches.decode_patch_ops(patch)
        self.assertEqual(fsize, len(orig))
        self.assertTrue(any(op == asset_patches.OP_ZERO for op, *_ in ops))
        self.assertTrue(any(op == asset_patches.OP_LITERAL for op, *_ in ops))
        self.assertEqual(asset_patches.apply_patch_bytes(bytes(orig), patch), bytes(target))

        # Identical files produce a valid 0-op patch.
        empty_patch = asset_patches.encode_patch(bytes(orig), bytes(orig))
        self.assertEqual(asset_patches.apply_patch_bytes(bytes(orig), empty_patch), bytes(orig))

        # Streaming verification across tiny prime chunk boundaries matches full SHA-256 exactly.
        with tempfile.TemporaryDirectory() as td:
            src_path = Path(td) / "sample.assets"
            src_path.write_bytes(bytes(orig))
            for chunk_sz in (13, 64, 512, 4096):
                sz, src_sha, dst_sha = asset_patches.verify_and_hash_patched_file(
                    src_path, patch, chunk_size=chunk_sz,
                )
                self.assertEqual(sz, len(orig))
                self.assertEqual(src_sha, sha256_bytes(bytes(orig)))
                self.assertEqual(dst_sha, sha256_bytes(bytes(target)))

        # Archive round-trip and tamper rejection.
        archive = asset_patches.pack_patches_archive({"level1": patch, "resources.assets": empty_patch})
        unpacked = asset_patches.unpack_patches_archive(archive)
        self.assertEqual(unpacked["level1"], patch)
        self.assertEqual(unpacked["resources.assets"], empty_patch)
        with self.assertRaises(asset_patches.PatchError):
            asset_patches.unpack_patches_archive(archive[:-1] + bytes([archive[-1] ^ 0xFF]))

        # Node.js applySparsePatchToBlob parity check.
        node = shutil.which("node")
        if node:
            vpk_url = (REPO / "web" / "vpk.js").as_uri()
            script = f"""
import assert from 'node:assert/strict';
import {{ applySparsePatchToBlob }} from {json.dumps(vpk_url)};
const orig = Buffer.from({json.dumps(bytes(orig).hex())}, 'hex');
const want = Buffer.from({json.dumps(bytes(target).hex())}, 'hex');
const patch = Buffer.from({json.dumps(patch.hex())}, 'hex');
const blob = applySparsePatchToBlob(new Blob([orig]), new Uint8Array(patch));
const got = Buffer.from(await blob.arrayBuffer());
assert.deepEqual(got, want);
console.log('PATCH_JS_OK');
"""
            r = subprocess.run([node, "--input-type=module", "-e", script], capture_output=True, text=True, check=False)
            self.assertEqual(r.returncode, 0, f"stdout={r.stdout}\nstderr={r.stderr}")
            self.assertEqual(r.stdout.strip(), "PATCH_JS_OK")


class TestBuilderRefusals(unittest.TestCase):
    def test_unknown_how_and_tampered_inputs_refused(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            game = root / "game"
            (game / builder.DATA_DIR).mkdir(parents=True)
            (game / builder.DATA_DIR / "globalgamemanagers").write_bytes(b"real-ggm")
            base = root / "base"
            base.mkdir()
            (base / "asset-patches.bin").write_bytes(asset_patches.pack_patches_archive({}))
            out = root / "out"

            bad_plan = {
                "format": 1,
                "build": "Steam build 27089675",
                "texture_pack": {"build": "Steam build 27089675", "manifest_sha256": "0" * 64, "containers": ["textures.bin"], "fields": [], "records": []},
                "data": [{"path": "x", "size": 1, "sha256": "0" * 64, "how": "mystery"}],
            }
            (base / "plan.json").write_text(json.dumps(bad_plan), encoding="utf-8")
            with self.assertRaisesRegex(builder.Refused, "mystery"):
                builder.build(game, base, out, log=lambda *_: None)

            base_entries = [
                {"path": "globalgamemanagers", "size": 8, "sha256": "f" * 64, "how": "game"},
                {"path": "radical-textures.required", "size": 1, "sha256": "0" * 64, "how": "required"},
            ]
            tampered_plan = {
                "format": 1,
                "build": "Steam build 27089675",
                "texture_pack": {"build": "Steam build 27089675", "manifest_sha256": "0" * 64, "containers": ["textures.bin"], "fields": [], "records": []},
                "data": base_entries,
            }
            (base / "plan.json").write_text(json.dumps(tampered_plan), encoding="utf-8")
            with self.assertRaisesRegex(builder.Refused, "globalgamemanagers"):
                builder.build(game, base, out, log=lambda *_: None)

            # Wrong required marker name must fail closed.
            bad_req = dict(tampered_plan, data=[
                dict(e, path="wrong.required") if e["how"] == "required" else e for e in base_entries
            ])
            (base / "plan.json").write_text(json.dumps(bad_req), encoding="utf-8")
            with self.assertRaisesRegex(builder.Refused, "required"):
                builder.build(game, base, out, log=lambda *_: None)

    def test_build_texture_pack_requires_build_and_containers(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            base_tp = {"manifest_sha256": "0" * 64, "fields": stage_web.TEXTURE_FIELDS, "records": []}
            with self.assertRaisesRegex(builder.Refused, "texture_pack.build"):
                builder.build_texture_pack(
                    root,
                    {"build": "Steam build 27089675", "texture_pack": dict(base_tp, containers=["textures.bin"])},
                    root / "out", lambda *_: None, lambda *_: None,
                )
            with self.assertRaisesRegex(builder.Refused, "texture_pack.containers"):
                builder.build_texture_pack(
                    root,
                    {"build": "Steam build 27089675", "texture_pack": dict(base_tp, build="Steam build 27089675")},
                    root / "out", lambda *_: None, lambda *_: None,
                )

    def test_incomplete_game_pack_pins_refused(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            game = root / "game"
            (game / builder.DATA_DIR / "Managed").mkdir(parents=True)
            (game / "SH.exe").write_bytes(b"exe")
            key_rel = f"{builder.DATA_DIR}/Managed/Assembly-CSharp.dll"
            (game / key_rel).write_bytes(b"asm")

            bad_docs = [
                {"format": 1, "game": {"binary": "SH.exe", "managed_dir": "SH_Data/Managed", "builds": [{"name": "Steam build 1", "binary": "a" * 64, "files": {}}]}},
                {"format": 1, "game": {"binary": "SH.exe", "managed_dir": "SH_Data/Managed", "builds": [{"name": "Steam build 1", "binary": "a" * 64, "files": {"SH_Data/globalgamemanagers": "b" * 64}}]}},
                {"format": 1, "game": {"binary": "SH.exe", "managed_dir": "SH_Data/Managed", "builds": [{"name": "Steam build 1", "binary": "not-hex", "files": {key_rel: "a" * 64}}]}},
            ]
            for i, doc in enumerate(bad_docs):
                p = root / f"bad-{i}.json"
                p.write_text(json.dumps(doc), encoding="utf-8")
                with self.assertRaises(SystemExit, msg=f"load_game_pack accepted bad doc {i}"):
                    stage_web.load_game_pack(p)
                with self.assertRaises(SystemExit, msg=f"verify_steam_install accepted bad doc {i}"):
                    stage_web.verify_steam_install(game, doc)
                res = builder.inspect(game, p, "Steam build 1")
                self.assertFalse(res["ok"], f"builder.inspect accepted bad doc {i}: {res}")

    def test_check_texture_validates_all_asset_identity_fields(self):
        texels = b"\x00" * 16
        src_sha = bytes.fromhex("ab" * 32)
        info = {
            "name": "Lightmap-0_comp_light",
            "width": 2048,
            "height": 2048,
            "texture_format": 12,
            "mip_count": 12,
            "complete_image_size": 5592432,
            "data_kind": subst.STREAM,
            "stream_path": "sharedassets3.assets.resS",
            "data_offset": 4096,
            "data_size": 5592432,
            "source_sha256": src_sha,
            "readable": False,
        }
        rec = {
            "file": "sharedassets3.assets",
            "path_id": 42,
            "name": "Lightmap-0_comp_light",
            "format": "DXT5",
            "width": 512,
            "height": 512,
            "mips": 10,
            "texels_sha256": sha256_bytes(texels),
            "source_sha256": src_sha.hex(),
            "data_size": 5592432,
            "inline": False,
            "asset_width": 2048,
            "asset_height": 2048,
            "texture_format": 12,
            "mip_count": 12,
            "complete_image_size": 5592432,
            "stream_path": "sharedassets3.assets.resS",
            "data_offset": 4096,
            "readable": False,
        }
        builder._check_texture(("sharedassets3.assets", 42), rec, "DXT5", 512, 512, 10, texels, info, subst)
        for field, bad_val in (
            ("data_offset", 8192),
            ("stream_path", "other.resS"),
            ("asset_width", 1024),
            ("texture_format", 10),
            ("complete_image_size", 1024),
            ("readable", True),
        ):
            bad_rec = dict(rec, **{field: bad_val})
            with self.assertRaisesRegex(builder.Refused, field):
                builder._check_texture(("sharedassets3.assets", 42), bad_rec, "DXT5", 512, 512, 10, texels, info, subst)

    def test_make_plan_handles_all_categories_and_rejects_incomplete(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            steam_game = root / "steam"
            steam_data = steam_game / builder.DATA_DIR
            steam_data.mkdir(parents=True)
            (steam_data / "globalgamemanagers").write_bytes(b"ggm-untouched")
            (steam_data / "resources.resource").write_bytes(b"AUDIO_PREFIX" + b"VIDEO_TAIL_BYTES")
            (steam_data / "level0.resS").write_bytes(b"DEAD_TEX_BYTES!!" + b"CUBEMAP_DATA")
            (steam_data / "level1").write_bytes(b"ORIG_LEVEL_DATA_0123456789abcdef")
            (steam_data / "skip.resS").write_bytes(b"skipped-stream")

            # Build a minimal 1-texture pack via subst.Writer.
            pack_dir = root / "pack"
            pack_dir.mkdir()
            w = subst.Writer("Steam build 27089675", lz4=True)
            rgba = np.full((4, 4, 4), (214, 24, 34, 255), dtype=np.uint8)
            texels = subst.mip_chain(rgba, subst.DXT1, 1)
            asset = subst.AssetInfo(
                name="t0", width=4, height=4, texture_format=4, mip_count=1, complete_image_size=64,
                data_kind=subst.STREAM, stream_path="skip.resS", data_offset=0, data_size=14,
                source_sha256=hashlib.sha256(b"skipped-stream").digest(), readable=False,
            )
            w.add("sharedassets0.assets", 1, asset, subst.DXT1, 4, 4, 1, texels, approved_readable=False)
            manifest_path = w.write(pack_dir)
            msha = sha256_bytes(manifest_path.read_bytes())

            trimmed_bytes = b"AUDIO_PREFIX"
            compacted_stream_bytes = b"CUBEMAP_DATA"
            patched_level_bytes = b"PATC_LEVEL_DATA_0000000000abcdef"
            (pack_dir / "staging.json").write_text(json.dumps({
                "build": "Steam build 27089675",
                "manifest_sha256": msha,
                "streams": ["skip.resS"],
                "trimmed": [{
                    "name": "resources.resource",
                    "size": len(b"AUDIO_PREFIX" + b"VIDEO_TAIL_BYTES"),
                    "sha256": sha256_bytes(b"AUDIO_PREFIX" + b"VIDEO_TAIL_BYTES"),
                    "stripped_size": len(trimmed_bytes),
                    "stripped_sha256": sha256_bytes(trimmed_bytes),
                }],
                "compacted": [{
                    "name": "level0.resS",
                    "kind": "stream",
                    "size": len(b"DEAD_TEX_BYTES!!" + b"CUBEMAP_DATA"),
                    "sha256": sha256_bytes(b"DEAD_TEX_BYTES!!" + b"CUBEMAP_DATA"),
                    "compacted_size": len(compacted_stream_bytes),
                    "compacted_sha256": sha256_bytes(compacted_stream_bytes),
                }],
                "decimated": [{
                    "name": "level1",
                    "size": len(patched_level_bytes),
                    "sha256": sha256_bytes(b"ORIG_LEVEL_DATA_0123456789abcdef"),
                    "decimated_size": len(patched_level_bytes),
                    "decimated_sha256": sha256_bytes(patched_level_bytes),
                }],
            }), encoding="utf-8")

            def make_complete_staged(dst: Path):
                dst.mkdir(parents=True)
                (dst / "globalgamemanagers").write_bytes(b"ggm-untouched")
                (dst / "resources.resource").write_bytes(trimmed_bytes)
                (dst / "level0.resS").write_bytes(compacted_stream_bytes)
                (dst / "level1").write_bytes(patched_level_bytes)
                (dst / subst.DEFAULT_FOLDER).mkdir()
                shutil.copy2(pack_dir / "manifest.bin", dst / subst.DEFAULT_FOLDER / "manifest.bin")
                shutil.copy2(pack_dir / "textures.bin", dst / subst.DEFAULT_FOLDER / "textures.bin")
                (dst / subst.REQUIRED_NAME).write_bytes((msha + "\n").encode("ascii"))

            complete = root / "staged-ok"
            make_complete_staged(complete)
            plan, archive = stage_web.make_plan(
                complete, steam_game, pack_dir, "Steam build 27089675", subst,
                compact_ranges={"level0.ress": [[16, 12, 0]]},
            )
            by_path = {e["path"]: e for e in plan["data"]}
            self.assertEqual(by_path["globalgamemanagers"]["how"], "game")
            self.assertEqual(by_path["resources.resource"]["how"], "trimmed")
            self.assertEqual(by_path["level0.resS"]["how"], "compact-stream")
            self.assertEqual(by_path["level0.resS"]["ranges"], [[16, 12, 0]])
            self.assertEqual(by_path["level1"]["how"], "patched")
            patches = asset_patches.unpack_patches_archive(archive)
            self.assertIn("level1", patches)
            self.assertEqual(
                asset_patches.apply_patch_bytes(b"ORIG_LEVEL_DATA_0123456789abcdef", patches["level1"]),
                patched_level_bytes,
            )

            for drop_rel in (
                f"{subst.DEFAULT_FOLDER}/textures.bin",
                subst.REQUIRED_NAME,
                "globalgamemanagers",
                "resources.resource",
                "level0.resS",
                "level1",
            ):
                incomplete = root / f"staged-miss-{drop_rel.replace('/', '_')}"
                make_complete_staged(incomplete)
                (incomplete / drop_rel).unlink()
                with self.assertRaises(SystemExit, msg=f"make_plan accepted staged missing {drop_rel}"):
                    stage_web.make_plan(
                        incomplete, steam_game, pack_dir, "Steam build 27089675", subst,
                        compact_ranges={"level0.ress": [[16, 12, 0]]},
                    )

    def test_read_stream_case_insensitive_fallback(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "SharedAssets3.Assets.ResS").write_bytes(b"0123456789abcdef")

            class _SD:
                path = "archive:/sharedassets3.assets.resS"
                offset = 4
                size = 6

            class _Tex:
                m_StreamData = _SD()

            self.assertEqual(bvt.read_stream(root, _Tex()), b"456789")


class TestStageWebHelpers(unittest.TestCase):
    def test_stage_web_file_manifests_exist(self):
        for site_rel, repo_rel in stage_web.PORT_PY.items():
            self.assertTrue((REPO / repo_rel).is_file(), f"missing PORT_PY {site_rel} -> {repo_rel}")
        for site_rel, rad_rel in stage_web.RADICAL_PY.items():
            self.assertTrue((RADICAL / rad_rel).is_file(), f"missing RADICAL_PY {site_rel} -> {rad_rel}")
        for name in stage_web.WEB_FILES:
            self.assertTrue((REPO / "web" / name).is_file(), f"missing WEB_FILES {name}")
        for name in stage_web.RADICAL_JS:
            self.assertTrue((RADICAL / "tools" / "web-builder" / name).is_file(), f"missing RADICAL_JS {name}")

    def test_isolated_pyodide_layout_imports(self):
        """Copies PORT_PY + RADICAL_PY into an isolated temp dir matching Pyodide's /py and verifies imports."""
        with tempfile.TemporaryDirectory() as td:
            py_dir = Path(td) / "py"
            for site_rel, repo_rel in stage_web.PORT_PY.items():
                dst = py_dir / site_rel
                dst.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(REPO / repo_rel, dst)
            for site_rel, rad_rel in stage_web.RADICAL_PY.items():
                dst = py_dir / site_rel
                dst.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(RADICAL / rad_rel, dst)

            code = (
                f"import sys; sys.path.insert(0, {str(py_dir)!r}); "
                "import builder, build_vita_textures, texture_codecs, asset_patches, "
                "superhot_livearea, superhot_trophies, subst, livearea, trp; "
                "builder.setup(stand_ins=True); "
                "print('OK')"
            )
            r = subprocess.run([sys.executable, "-I", "-c", code], capture_output=True, text=True, check=False)
            self.assertEqual(r.returncode, 0, f"stdout={r.stdout}\nstderr={r.stderr}")
            self.assertEqual(r.stdout.strip(), "OK")

    def test_verify_steam_install_and_builder_inspect(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            game = root / "game"
            (game / builder.DATA_DIR / "Managed").mkdir(parents=True)
            files = {
                "SH.exe": b"exe-bytes",
                f"{builder.DATA_DIR}/globalgamemanagers": b"ggm-bytes",
                f"{builder.DATA_DIR}/Managed/Assembly-CSharp.dll": b"asm-bytes",
            }
            for rel, data in files.items():
                (game / rel).write_bytes(data)
            gp_doc = {
                "format": 1,
                "name": "superhot",
                "game": {
                    "binary": "SH.exe",
                    "managed_dir": "SH_Data/Managed",
                    "builds": [{
                        "name": "Steam build 999",
                        "binary": sha256_bytes(files["SH.exe"]),
                        "files": {
                            f"{builder.DATA_DIR}/globalgamemanagers": sha256_bytes(files[f"{builder.DATA_DIR}/globalgamemanagers"]),
                            f"{builder.DATA_DIR}/Managed/Assembly-CSharp.dll": sha256_bytes(files[f"{builder.DATA_DIR}/Managed/Assembly-CSharp.dll"]),
                        },
                    }],
                },
            }
            gp_path = root / "game-pack.json"
            gp_path.write_text(json.dumps(gp_doc), encoding="utf-8")

            self.assertEqual(stage_web.verify_steam_install(game, gp_doc), "Steam build 999")
            self.assertEqual(builder.inspect(game, gp_path, "Steam build 999"), {"ok": True, "build": "Steam build 999"})

            bad_site = builder.inspect(game, gp_path, "Steam build 000")
            self.assertFalse(bad_site["ok"])

            (game / f"{builder.DATA_DIR}/Managed/Assembly-CSharp.dll").write_bytes(b"tampered")
            with self.assertRaises(SystemExit):
                stage_web.verify_steam_install(game, gp_doc)
            bad_copy = builder.inspect(game, gp_path, "Steam build 999")
            self.assertFalse(bad_copy["ok"])
            self.assertIn("Assembly-CSharp.dll differs", bad_copy["error"])

    def test_store_images_and_make_livearea(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            hero = make_png_bytes((1920, 640), (242, 244, 246))
            logo = make_png_bytes((320, 120), (214, 24, 34))
            capsule = make_png_bytes((616, 353), (220, 224, 230))
            store_dir = root / "store-in"
            store_dir.mkdir()
            (store_dir / "hero.jpg").write_bytes(hero)
            (store_dir / "logo_2x.png").write_bytes(logo)
            (store_dir / "capsule.jpg").write_bytes(capsule)

            cfg = json.loads((REPO / "recovered" / "livearea.json").read_text(encoding="utf-8"))
            cfg["sources"] = {
                "hero.jpg": ["library_hero.jpg", sha256_bytes(hero)],
                "logo_2x.png": ["logo_2x.png", sha256_bytes(logo)],
                "capsule.jpg": ["capsule_616x353.jpg", sha256_bytes(capsule)],
            }
            cfg["kmeans"] = 1
            cfg_path = root / "livearea.json"
            cfg_path.write_text(json.dumps(cfg), encoding="utf-8")

            art = stage_web.store_images(cfg_path, from_dir=store_dir)
            self.assertEqual(set(art), {"hero.jpg", "logo_2x.png", "capsule.jpg"})

            base = root / "base"
            (base / "store").mkdir(parents=True)
            (base / "livearea.json").write_bytes(cfg_path.read_bytes())
            for name, blob in art.items():
                (base / "store" / name).write_bytes(blob)

            out = root / "out"
            entries = builder.make_livearea(base, out, log=lambda *_: None)
            vpk_names = {e[0] for e in entries}
            self.assertEqual(vpk_names, {
                "sce_sys/icon0.png",
                "sce_sys/pic0.png",
                "sce_sys/livearea/contents/bg0.png",
                "sce_sys/livearea/contents/startup.png",
                "sce_sys/livearea/contents/template.xml",
            })
            for _vpk_name, kind, path in entries:
                self.assertEqual(kind, "out")
                self.assertTrue(Path(path).is_file())

            (base / "store" / "hero.jpg").write_bytes(hero + b"x")
            with self.assertRaises(builder.Refused):
                builder.make_livearea(base, out, log=lambda *_: None)

            (store_dir / "hero.jpg").write_bytes(hero + b"x")
            with self.assertRaises(stage_web.StoreImagesChanged):
                stage_web.store_images(cfg_path, from_dir=store_dir)

    def test_trophies_round_trip(self):
        with tempfile.TemporaryDirectory() as td:
            base = Path(td) / "base"
            out = Path(td) / "out"
            meta_bytes, zip_bytes = stage_web.trophy_assets(
                base, cache_dir=Path(td) / "empty-cache", store_dir=Path(td) / "empty-store", offline=True,
            )
            self.assertGreater(len(meta_bytes), 100)
            self.assertGreater(len(zip_bytes), 100)

            entries = builder.make_trophies(base, out, log=lambda *_: None)
            self.assertEqual(len(entries), 1)
            vpk_name, kind, trp_path = entries[0]
            self.assertEqual(vpk_name, f"sce_sys/trophy/{superhot_trophies.NP_COMM_ID}/TROPHY.TRP")
            self.assertEqual(kind, "out")
            trp_bytes = Path(trp_path).read_bytes()
            parsed = trp.unpack_trp(trp_bytes)
            names = set(parsed.keys()) if isinstance(parsed, dict) else {name for name, _ in parsed}
            self.assertIn("TROPCONF.SFM", names)
            self.assertIn("TROP.SFM", names)
            self.assertIn("ICON0.PNG", names)
            self.assertIn("TROP000.PNG", names)
            self.assertIn("TROP024.PNG", names)
            self.assertNotIn("TROP025.PNG", names)

    def test_encrypt_base_round_trip(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            game = root / "game"
            managed = game / builder.DATA_DIR / "Managed"
            managed.mkdir(parents=True)
            key_rel = f"{builder.DATA_DIR}/Managed/Assembly-CSharp.dll"
            (game / key_rel).write_bytes(b"fake-managed-assembly-bytes")
            gp_path = root / "game-pack.json"
            gp_path.write_text(json.dumps({
                "format": 1,
                "name": "superhot",
                "game": {
                    "binary": "SH.exe",
                    "managed_dir": "SH_Data/Managed",
                    "builds": [{
                        "name": "Steam build 1",
                        "binary": "a" * 64,
                        "files": {key_rel: sha256_bytes(b"fake-managed-assembly-bytes")},
                    }],
                },
            }), encoding="utf-8")

            base = root / "base"
            base.mkdir()
            plain_files = {
                "eboot.bin": b"ELF-fake",
                "cg-jobs.bin": b"RCGJ-jobs",
                "shader-cache.bin": b"GXP-cache",
                "plan.json": b'{"format":1}\n',
                "asset-patches.bin": asset_patches.pack_patches_archive({}),
                "param.sfo": b"PSF-plain",
                "game-pack.json": gp_path.read_bytes(),
            }
            manifest = {"format": 1, "files": []}
            for rel, data in plain_files.items():
                (base / rel).write_bytes(data)
                manifest["files"].append({"path": rel, "size": len(data), "sha256": sha256_bytes(data)})

            encrypted = stage_web.encrypt_base(base, manifest, game, base_crypto, game_pack_path=gp_path, build_name="Steam build 1")
            self.assertEqual(manifest["format"], 2)
            for must in ("eboot.bin", "cg-jobs.bin", "shader-cache.bin", "plan.json", "asset-patches.bin"):
                self.assertIn(must, encrypted)
                self.assertFalse((base / must).exists(), f"plaintext {must} survived encryption")
            self.assertNotIn("param.sfo", encrypted)
            self.assertTrue((base / "param.sfo").is_file())

            master, _ = base_crypto.derive_key_from_files(game, [key_rel])
            for rel in encrypted:
                dec = base_crypto.decrypt_base_file(base, manifest, rel, master)
                self.assertEqual(dec, plain_files[rel])

    def test_end_to_end_builder_and_vpk_stream(self):
        """Runs builder.build() on a synthetic SH_Data (game + trimmed + compact-stream + patched + LiveArea +
        trophies) and streams the resulting entries through web/vpk.js + Radical's zip_stream.js into a real VPK."""
        node = shutil.which("node")
        if not node:
            self.skipTest("node not installed")
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            game = root / "game"
            data = game / builder.DATA_DIR
            data.mkdir(parents=True)

            ggm_bytes = b"GGM_UNMODIFIED_CONTENT"
            res_orig = b"AUDIO_STREAM_DATA_1234" + b"VIDEO_TAIL_UNUSED"
            res_trimmed = b"AUDIO_STREAM_DATA_1234"
            ress_orig = b"DEAD_TEX_PAYLOAD" + b"CUBE_SLICE_0" + b"GAP!" + b"CUBE_SLICE_1"
            # Compact ranges: [16, 12, 0] and [32, 12, 16] (16-byte aligned with 4 zero pad bytes)
            ress_comp = b"CUBE_SLICE_0" + (b"\x00" * 4) + b"CUBE_SLICE_1"
            lvl_orig = b"HEADER_DATA_" + (b"X" * 64) + b"_TRAILER"
            lvl_patched = b"HEADER_MOD__" + (b"\x00" * 48) + b"NEW_INDEX_123456" + b"_TRAILER"

            (data / "globalgamemanagers").write_bytes(ggm_bytes)
            (data / "resources.resource").write_bytes(res_orig)
            (data / "sharedassets3.assets.resS").write_bytes(ress_orig)
            (data / "level1").write_bytes(lvl_orig)

            # 1-texture reference pack written via subst.Writer (with bvt.build_file stubbed for synthetic data).
            pack_tmp = root / "pack-ref"
            pack_tmp.mkdir()
            w = subst.Writer("Steam build 27089675", lz4=True)
            rgba = np.full((4, 4, 4), (214, 24, 34, 255), dtype=np.uint8)
            texels = subst.mip_chain(rgba, subst.DXT1, 1)
            asset = subst.AssetInfo(
                name="t0", width=4, height=4, texture_format=4, mip_count=1, complete_image_size=64,
                data_kind=subst.STREAM, stream_path="sharedassets3.assets.resS", data_offset=0, data_size=16,
                source_sha256=hashlib.sha256(b"DEAD_TEX_PAYLOAD").digest(), readable=False,
            )
            w.add("sharedassets3.assets", 1, asset, subst.DXT1, 4, 4, 1, texels, approved_readable=False)
            mpath = w.write(pack_tmp)
            mbytes = mpath.read_bytes()
            msha = sha256_bytes(mbytes)
            req_bytes = (msha + "\n").encode("ascii")
            _, tex_records = stage_web.texture_records(pack_tmp, subst)

            patch_blob = asset_patches.encode_patch(lvl_orig, lvl_patched)
            patches_archive = asset_patches.pack_patches_archive({"level1": patch_blob})

            base = root / "base"
            (base / "store").mkdir(parents=True)
            hero = make_png_bytes((1920, 640), (242, 244, 246))
            logo = make_png_bytes((320, 120), (214, 24, 34))
            capsule = make_png_bytes((616, 353), (220, 224, 230))
            (base / "store" / "hero.jpg").write_bytes(hero)
            (base / "store" / "logo_2x.png").write_bytes(logo)
            (base / "store" / "capsule.jpg").write_bytes(capsule)
            la_cfg = json.loads((REPO / "recovered" / "livearea.json").read_text(encoding="utf-8"))
            la_cfg["sources"] = {
                "hero.jpg": ["library_hero.jpg", sha256_bytes(hero)],
                "logo_2x.png": ["logo_2x.png", sha256_bytes(logo)],
                "capsule.jpg": ["capsule_616x353.jpg", sha256_bytes(capsule)],
            }
            la_cfg["kmeans"] = 1
            (base / "livearea.json").write_text(json.dumps(la_cfg), encoding="utf-8")
            stage_web.trophy_assets(
                base, cache_dir=root / "empty-cache", store_dir=base / "store", offline=True,
            )
            (base / "asset-patches.bin").write_bytes(patches_archive)

            plan = {
                "format": 1,
                "build": "Steam build 27089675",
                "texture_pack": {
                    "build": "Steam build 27089675",
                    "manifest_sha256": msha,
                    "containers": ["textures.bin"],
                    "max_size": bvt.VITA_MAX_TEXTURE,
                    "lightmap_cap": bvt.VITA_MAX_LIGHTMAP,
                    "alpha8_cap": bvt.VITA_MAX_ALPHA8,
                    "fields": stage_web.TEXTURE_FIELDS,
                    "records": tex_records,
                },
                "data": [
                    {"path": "globalgamemanagers", "size": len(ggm_bytes), "sha256": sha256_bytes(ggm_bytes), "how": "game"},
                    {"path": "resources.resource", "size": len(res_trimmed), "sha256": sha256_bytes(res_trimmed),
                     "source_size": len(res_orig), "source_sha256": sha256_bytes(res_orig), "how": "trimmed"},
                    {"path": "sharedassets3.assets.resS", "size": len(ress_comp), "sha256": sha256_bytes(ress_comp),
                     "source_size": len(ress_orig), "source_sha256": sha256_bytes(ress_orig),
                     "ranges": [[16, 12, 0], [32, 12, 16]], "how": "compact-stream"},
                    {"path": "level1", "size": len(lvl_patched), "sha256": sha256_bytes(lvl_patched),
                     "source_size": len(lvl_orig), "source_sha256": sha256_bytes(lvl_orig), "how": "patched"},
                    {"path": "radical-textures/manifest.bin", "size": len(mbytes), "sha256": msha, "how": "pack"},
                    {"path": "radical-textures/textures.bin", "size": (pack_tmp / "textures.bin").stat().st_size,
                     "sha256": sha256_bytes((pack_tmp / "textures.bin").read_bytes()), "how": "pack"},
                    {"path": "radical-textures.required", "size": len(req_bytes), "sha256": sha256_bytes(req_bytes), "how": "required"},
                ],
            }
            (base / "plan.json").write_text(json.dumps(plan), encoding="utf-8")

            out = root / "out"
            orig_build_file = bvt.build_file
            try:
                bvt.build_file = lambda _job: [
                    (("sharedassets3.assets", 1), dict(asset.__dict__), "DXT1", 4, 4, 1, texels, {"name": "t0"}),
                ]
                res = builder.build(game, base, out, log=lambda *_: None)
            finally:
                bvt.build_file = orig_build_file
            entries = res["entries"]
            kinds = {e[0]: e[1] for e in entries}
            self.assertEqual(kinds["data/globalgamemanagers"], "game")
            self.assertEqual(kinds["data/resources.resource"], "game-slice")
            self.assertEqual(kinds["data/sharedassets3.assets.resS"], "out")
            self.assertEqual(kinds["data/level1"], "game-patch")
            self.assertEqual(kinds["sce_sys/trophy/SPHT00001_00/TROPHY.TRP"], "out")

            # Stream through web/vpk.js + Radical's zip_stream.js to produce a real VPK and verify every member.
            out_vpk = root / "SUPERHOT.vpk"
            vpk_url = (REPO / "web" / "vpk.js").as_uri()
            zip_url = (RADICAL / "tools" / "web-builder" / "zip_stream.js").as_uri()
            script = f"""
import fs from 'node:fs';
import {{ writeVpk }} from {json.dumps(vpk_url)};
import {{ ZipStreamWriter }} from {json.dumps(zip_url)};

const entries = {json.dumps(entries)};
const gameRoot = {json.dumps(str(game))};
const outVpk = {json.dumps(str(out_vpk))};
const chunks = [];
const writable = {{
  async write(chunk) {{ chunks.push(Buffer.from(chunk)); }},
  async close() {{ fs.writeFileSync(outVpk, Buffer.concat(chunks)); }},
}};
const zip = new ZipStreamWriter(writable);
const outputs = [];
const gameFiles = [];
const gameSlices = [];
const patchedFiles = [];
for (const e of entries) {{
  if (e[1] === 'out') outputs.push([e[0], new Uint8Array(fs.readFileSync(e[2]))]);
  else if (e[1] === 'game') gameFiles.push([e[0], new Blob([fs.readFileSync(gameRoot + '/' + e[2])])]);
  else if (e[1] === 'game-slice') gameSlices.push([e[0], new Blob([fs.readFileSync(gameRoot + '/' + e[2])]), e[3], e[4]]);
  else if (e[1] === 'game-patch') patchedFiles.push([e[0], new Blob([fs.readFileSync(gameRoot + '/' + e[2])]), new Uint8Array(fs.readFileSync(e[3]))]);
}}
const base = {{
  vpkEntries: [['eboot.bin', 'eboot.bin'], ['sce_sys/param.sfo', 'param.sfo']],
  files: {{ 'eboot.bin': {{ size: 4 }}, 'param.sfo': {{ size: 4 }} }},
}};
await writeVpk(zip, {{
  base,
  readBase: async (rel) => new Uint8Array(Buffer.from(rel.slice(0, 4))),
  outputs,
  gameFiles,
  gameSlices,
  patchedFiles,
}});
console.log('E2E_VPK_OK');
"""
            r = subprocess.run([node, "--input-type=module", "-e", script], capture_output=True, text=True, check=False)
            self.assertEqual(r.returncode, 0, f"stdout={r.stdout}\nstderr={r.stderr}")
            self.assertEqual(r.stdout.strip(), "E2E_VPK_OK")

            with zipfile.ZipFile(out_vpk, "r") as zf:
                self.assertIsNone(zf.testzip())
                self.assertEqual(zf.read("data/globalgamemanagers"), ggm_bytes)
                self.assertEqual(zf.read("data/resources.resource"), res_trimmed)
                self.assertEqual(zf.read("data/sharedassets3.assets.resS"), ress_comp)
                self.assertEqual(zf.read("data/level1"), lvl_patched)
                self.assertEqual(zf.read("data/radical-textures.required"), req_bytes)
                self.assertIn("sce_sys/icon0.png", zf.namelist())
                self.assertIn("sce_sys/trophy/SPHT00001_00/TROPHY.TRP", zf.namelist())


class TestJsModules(unittest.TestCase):
    def test_node_syntax_and_vpk_manifest_validation(self):
        node = shutil.which("node")
        if not node:
            self.skipTest("node not installed")
        js_files = [str(REPO / "web" / f) for f in ("app.js", "worker.js", "pyrun.js", "vpk.js")]
        for f in js_files:
            r = subprocess.run([node, "--check", f], capture_output=True, text=True, check=False)
            self.assertEqual(r.returncode, 0, f"{f}: {r.stderr}")

        vpk_url = (REPO / "web" / "vpk.js").as_uri()
        script = f"""
import assert from 'node:assert/strict';
import {{ readBaseManifest, writeVpk }} from {json.dumps(vpk_url)};

function encEntry(path, ch = '1') {{
  return {{
    path,
    size: 10,
    sha256: ch.repeat(64),
    encrypted: {{ path: path + '.enc', size: 62, sha256: 'e'.repeat(64) }},
  }};
}}

function validManifest(shaderFile = 'cg-jobs.bin') {{
  return {{
    format: 2,
    aot_backend: 'dn2cpp',
    layout: 'app0',
    title_id: 'SPHT00001',
    build: 'Steam build 27089675',
    provenance: {{ vpk_sha256: 'a'.repeat(64), radical_sources: 'b'.repeat(64) }},
    encryption: {{ format: 1, cipher: 'AES-256-GCM', kdf: 'HKDF-SHA-256', key_files: ['SH_Data/Managed/Assembly-CSharp.dll'], key_check: '0'.repeat(32) }},
    files: [
      encEntry('eboot.bin', '1'),
      encEntry('plan.json', '2'),
      encEntry('asset-patches.bin', '3'),
      encEntry(shaderFile, '4'),
      {{ path: 'param.sfo', size: 10, sha256: 'a'.repeat(64) }},
      {{ path: 'radical-game.txt', size: 10, sha256: 'b'.repeat(64) }},
      {{ path: 'cg/cg-programs.txt', size: 10, sha256: 'c'.repeat(64) }},
      {{ path: 'typetrees/2020.3.24f1.bin', size: 10, sha256: 'd'.repeat(64) }},
      {{ path: 'typetrees/2020.3.22f1.bin', size: 10, sha256: 'e'.repeat(64) }},
    ],
  }};
}}

const okJobs = readBaseManifest(validManifest('cg-jobs.bin'));
assert.equal(okJobs.titleId, 'SPHT00001');
assert.equal(okJobs.hasCgJobs, true);
assert.equal(okJobs.hasShaderCache, false);
assert.equal(okJobs.vpkEntries.length, 7);

const okCache = readBaseManifest(validManifest('shader-cache.bin'));
assert.equal(okCache.hasShaderCache, true);
assert.equal(okCache.hasCgJobs, false);

// Reject unencrypted eboot.bin, plan.json, asset-patches.bin, cg-jobs.bin, or shader-cache.bin
for (const target of ['eboot.bin', 'plan.json', 'asset-patches.bin', 'cg-jobs.bin']) {{
  const m = validManifest('cg-jobs.bin');
  const ent = m.files.find((f) => f.path === target);
  delete ent.encrypted;
  assert.throws(() => readBaseManifest(m), /unencrypted/, 'accepted unencrypted ' + target);
}}
const mSc = validManifest('shader-cache.bin');
delete mSc.files.find((f) => f.path === 'shader-cache.bin').encrypted;
assert.throws(() => readBaseManifest(mSc), /unencrypted/);

// Reject duplicate case-folded manifest paths
const mDup = validManifest();
mDup.files.push({{ path: 'PARAM.SFO', size: 10, sha256: 'a'.repeat(64) }});
assert.throws(() => readBaseManifest(mDup), /duplicate/);

// Reject il2cpp_data/ in dn2cpp base
const m2 = validManifest();
m2.files.push({{ path: 'il2cpp_data/Metadata/global-metadata.dat', size: 1, sha256: '9'.repeat(64) }});
assert.throws(() => readBaseManifest(m2), /il2cpp_data/);

// Reject missing cg-programs.txt / typetrees / format 1
const m3 = validManifest();
m3.files = m3.files.filter((f) => f.path !== 'cg/cg-programs.txt');
assert.throws(() => readBaseManifest(m3), /cg-programs\\.txt/);

const m4 = validManifest();
m4.files = m4.files.filter((f) => !f.path.startsWith('typetrees/'));
assert.throws(() => readBaseManifest(m4), /type-tree schema/);

const m5 = validManifest();
m5.format = 1;
assert.throws(() => readBaseManifest(m5), /incomplete or not encrypted/);

// Reject case-insensitive VPK entry collision across base + outputs + gameFiles + gameSlices + patchedFiles
const fakeZip = {{ addBytes: async () => {{}}, addBlob: async () => {{}}, finish: async () => 0 }};
await assert.rejects(
  () => writeVpk(fakeZip, {{
    base: okJobs,
    readBase: async () => new Uint8Array(1),
    outputs: [['EBOOT.BIN', new Uint8Array(1)]],
    gameFiles: [],
  }}),
  /Duplicate VPK entry path/,
);
await assert.rejects(
  () => writeVpk(fakeZip, {{
    base: okJobs,
    readBase: async () => new Uint8Array(1),
    outputs: [],
    gameFiles: [['data/resources.resource', new Blob([new Uint8Array(4)])]],
    gameSlices: [['data/RESOURCES.RESOURCE', new Blob([new Uint8Array(4)]), 0, 2]],
  }}),
  /Duplicate VPK entry path/,
);

console.log('JS_OK');
"""
        r = subprocess.run([node, "--input-type=module", "-e", script], capture_output=True, text=True, check=False)
        self.assertEqual(r.returncode, 0, f"stdout={r.stdout}\nstderr={r.stderr}")
        self.assertEqual(r.stdout.strip(), "JS_OK")


class TestBaseBundleAndPages(unittest.TestCase):
    def _make_encrypted_base(self, root: Path, *, shader_file: str = "cg-jobs.bin") -> Path:
        base = root / "base"
        base.mkdir(parents=True, exist_ok=True)
        game = root / "steam"
        gp_doc = stage_web.load_game_pack()
        build_name = gp_doc["game"]["builds"][-1]["name"]
        kfiles = stage_web.key_files()
        for idx, rel in enumerate(kfiles):
            p = game / rel
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_bytes(f"managed-dll-{idx}".encode("ascii"))

        manifest = {
            "format": 1,
            "title_id": "SPHT00001",
            "aot_backend": "dn2cpp",
            "layout": "app0",
            "build": build_name,
            "provenance": {
                "vpk_sha256": "b" * 64,
                "radical_sources": "c" * 64,
            },
            "web": {"version": "v0.1.0-test", "stale_radical": False},
            "files": [],
        }

        def add_file(rel: str, data: bytes):
            p = base / rel
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_bytes(data)
            manifest["files"].append({
                "path": rel,
                "size": len(data),
                "sha256": hashlib.sha256(data).hexdigest(),
            })

        add_file("eboot.bin", b"secret-eboot-bytes")
        add_file("plan.json", b'{"format":1}\n')
        add_file("asset-patches.bin", asset_patches.pack_patches_archive({}))
        add_file(shader_file, b"RCGJ-shader-jobs")

        store_blobs = {
            "capsule.jpg": b"fake-capsule-bytes",
            "hero.jpg": b"fake-hero-bytes",
            "logo_2x.png": b"fake-logo-bytes",
        }
        la_cfg = json.loads(stage_web.LIVEAREA_JSON.read_text(encoding="utf-8"))
        for name, blob in store_blobs.items():
            la_cfg["sources"][name][1] = hashlib.sha256(blob).hexdigest()
        trophies_json, trophy_icons_zip = stage_web.trophy_assets(
            root / "trophies-tmp",
            cache_dir=root / "trophies-empty-cache",
            store_dir=root / "trophies-empty-store",
            offline=True,
        )

        plain_payloads = {
            "game-pack.json": stage_web.GAME_PACK_PATH.read_bytes(),
            "livearea.json": (json.dumps(la_cfg) + "\n").encode("utf-8"),
            "trophies.json": trophies_json,
            "trophy_icons.zip": trophy_icons_zip,
        }
        for rel in stage_web.REQUIRED_PLAIN_BASE_FILES:
            add_file(rel, plain_payloads.get(rel, f"plain-{rel}".encode("ascii")))
        for name, blob in sorted(store_blobs.items()):
            add_file(f"store/{name}", blob)

        stage_web.encrypt_base(base, manifest, game, base_crypto, build_name=build_name)
        (base / "base-manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
        return base

    def test_pack_verify_and_extract_round_trip(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            base = self._make_encrypted_base(root)
            bundle = root / "out" / "superhot-web-base.tar.gz"
            info1 = stage_web.pack_base_bundle(base, bundle)
            digest1 = info1["sha256"]
            self.assertTrue(bundle.is_file())
            sha_file = Path(info1["sha256_file"])
            self.assertTrue(sha_file.is_file())

            # Packing twice produces byte-identical archives (deterministic mtime/order).
            bundle2 = root / "out" / "superhot-web-base-2.tar.gz"
            info2 = stage_web.pack_base_bundle(base, bundle2)
            self.assertEqual(digest1, info2["sha256"])

            # Verify and extract with .sha256 sidecar.
            dest = root / "site" / "web" / "base"
            manifest = stage_web.verify_and_extract_base_bundle(bundle, dest, sha256_file=sha_file)
            self.assertEqual(manifest["title_id"], "SPHT00001")
            self.assertEqual(manifest["aot_backend"], "dn2cpp")
            self.assertTrue((dest / "eboot.bin.enc").is_file())
            self.assertTrue((dest / "asset-patches.bin.enc").is_file())
            self.assertFalse((dest / "eboot.bin").exists())

            # Browser web/vpk.js readBaseManifest must accept the same manifest.
            node = shutil.which("node")
            if node:
                vpk_url = (REPO / "web" / "vpk.js").as_uri()
                manifest_json = json.dumps(manifest)
                script = (
                    f"import {{ readBaseManifest }} from {json.dumps(vpk_url)};\n"
                    f"const out = readBaseManifest({manifest_json});\n"
                    f"if (out.titleId !== 'SPHT00001' || out.build !== {json.dumps(manifest['build'])}) process.exit(2);\n"
                    "console.log('VPK_JS_OK');\n"
                )
                r = subprocess.run([node, "--input-type=module", "-e", script], capture_output=True, text=True, check=False)
                self.assertEqual(r.returncode, 0, f"stdout={r.stdout}\nstderr={r.stderr}")
                self.assertEqual(r.stdout.strip(), "VPK_JS_OK")

            # Re-extracting over an existing staged base directory succeeds.
            stage_web.verify_and_extract_base_bundle(bundle, dest, sha256_file=sha_file)

            # Bad sidecar hash is rejected and leaves existing dest intact.
            bad_sha = root / "bad.sha256"
            bad_sha.write_text("0" * 64 + "  superhot-web-base.tar.gz\n", encoding="utf-8")
            with self.assertRaises(ValueError):
                stage_web.verify_and_extract_base_bundle(bundle, dest, sha256_file=bad_sha)
            self.assertTrue((dest / "base-manifest.json").is_file())

    def test_validate_base_rejects_unencrypted_extra_missing_and_il2cpp(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            base = self._make_encrypted_base(root)
            stage_web.validate_base_dir(base)

            # Extra unmanifested file on disk is rejected.
            extra = base / "stray.txt"
            extra.write_bytes(b"oops")
            with self.assertRaisesRegex(ValueError, "unexpected files"):
                stage_web.validate_base_dir(base)
            extra.unlink()

            mpath = base / "base-manifest.json"
            orig = mpath.read_text(encoding="utf-8")

            # Unlisted plaintext file outside the allowlist is rejected.
            m = json.loads(orig)
            extra_bin = base / "secret.bin"
            extra_bin.write_bytes(b"xx")
            m["files"].append({"path": "secret.bin", "size": 2, "sha256": sha256_bytes(b"xx")})
            mpath.write_text(json.dumps(m), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "must be encrypted"):
                stage_web.validate_base_dir(base)
            extra_bin.unlink()

            # Missing provenance or build is rejected.
            m = json.loads(orig)
            del m["provenance"]
            mpath.write_text(json.dumps(m), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "provenance"):
                stage_web.validate_base_dir(base)

            m = json.loads(orig)
            del m["build"]
            mpath.write_text(json.dumps(m), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "build"):
                stage_web.validate_base_dir(base)

            # Unencrypted cg-jobs.bin is rejected.
            m = json.loads(orig)
            for e in m["files"]:
                if e["path"] == "cg-jobs.bin":
                    del e["encrypted"]
            (base / "cg-jobs.bin").write_bytes(b"x" * next(e["size"] for e in m["files"] if e["path"] == "cg-jobs.bin"))
            mpath.write_text(json.dumps(m), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "must be encrypted"):
                stage_web.validate_base_dir(base)
            (base / "cg-jobs.bin").unlink()

            # Non-RWEB .enc payload with matching sha256 is rejected.
            m = json.loads(orig)
            eboot_enc = base / "eboot.bin.enc"
            saved_eboot_enc = eboot_enc.read_bytes()
            fake_enc = b"NOTRWEB!" + b"\x00" * (len(saved_eboot_enc) - 8)
            eboot_enc.write_bytes(fake_enc)
            for e in m["files"]:
                if e["path"] == "eboot.bin":
                    e["encrypted"]["size"] = len(fake_enc)
                    e["encrypted"]["sha256"] = sha256_bytes(fake_enc)
            mpath.write_text(json.dumps(m), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "RWEB"):
                stage_web.validate_base_dir(base)
            eboot_enc.write_bytes(saved_eboot_enc)

            # il2cpp_data/ entry is rejected.
            m = json.loads(orig)
            m["files"].append({"path": "il2cpp_data/Metadata/global-metadata.dat", "size": 1, "sha256": "a" * 64})
            mpath.write_text(json.dumps(m), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "il2cpp_data"):
                stage_web.validate_base_dir(base)

            # Reordered encryption.key_files is rejected.
            m = json.loads(orig)
            m["encryption"]["key_files"] = list(reversed(m["encryption"]["key_files"]))
            mpath.write_text(json.dumps(m), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "key_files"):
                stage_web.validate_base_dir(base)

            # Invalid trophies.json is rejected.
            m = json.loads(orig)
            tpath = base / "trophies.json"
            saved_trophies = tpath.read_bytes()
            bad_trophies = json.dumps({"np_comm_id": "SPHT00001_00", "trophies": []}).encode("utf-8")
            tpath.write_bytes(bad_trophies)
            for e in m["files"]:
                if e["path"] == "trophies.json":
                    e["size"] = len(bad_trophies)
                    e["sha256"] = sha256_bytes(bad_trophies)
            mpath.write_text(json.dumps(m), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "invalid trophy assets"):
                stage_web.validate_base_dir(base)
            tpath.write_bytes(saved_trophies)

            # Stale Radical base is rejected by default but allowed when opt-in.
            m = json.loads(orig)
            m["web"] = {"version": "test", "stale_radical": True}
            mpath.write_text(json.dumps(m), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "stale Radical"):
                stage_web.validate_base_dir(base)
            stage_web.validate_base_dir(base, allow_stale_radical=True)

            # Corrupted ciphertext byte is rejected.
            mpath.write_text(orig, encoding="utf-8")
            eboot_enc.write_bytes(bytes([saved_eboot_enc[0] ^ 0xFF]) + saved_eboot_enc[1:])
            with self.assertRaisesRegex(ValueError, "sha256"):
                stage_web.validate_base_dir(base)

    def test_verify_bundle_rejects_traversal_symlink_and_duplicates(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            dest = root / "dest"

            def make_tar(path: Path, members):
                with open(path, "wb") as raw_fh:
                    with gzip.GzipFile(filename="", mode="wb", fileobj=raw_fh, mtime=0) as gz:
                        with tarfile.open(fileobj=gz, mode="w") as tf:
                            for info, data in members:
                                tf.addfile(info, io.BytesIO(data) if data is not None else None)

            t_trav = root / "trav.tar.gz"
            info = tarfile.TarInfo(name="../escape.txt")
            info.size = 3
            make_tar(t_trav, [(info, b"bad")])
            with self.assertRaisesRegex(ValueError, "unsafe archive member"):
                stage_web.verify_and_extract_base_bundle(t_trav, dest)

            t_sym = root / "sym.tar.gz"
            sinfo = tarfile.TarInfo(name="link.txt")
            sinfo.type = tarfile.SYMTYPE
            sinfo.linkname = "base-manifest.json"
            make_tar(t_sym, [(sinfo, None)])
            with self.assertRaisesRegex(ValueError, "non-regular archive member"):
                stage_web.verify_and_extract_base_bundle(t_sym, dest)

            t_dup = root / "dup.tar.gz"
            i1 = tarfile.TarInfo(name="param.sfo")
            i1.size = 1
            i2 = tarfile.TarInfo(name="PARAM.SFO")
            i2.size = 1
            make_tar(t_dup, [(i1, b"a"), (i2, b"b")])
            with self.assertRaisesRegex(ValueError, "duplicate archive member"):
                stage_web.verify_and_extract_base_bundle(t_dup, dest)

    def test_destination_safeguards_and_cli_stale_bundle_refusal(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            base = self._make_encrypted_base(root)
            bundle = root / "superhot-web-base.tar.gz"
            stage_web.pack_base_bundle(base, bundle)

            with self.assertRaisesRegex(ValueError, "protected directory"):
                stage_web.assemble_site(Path("."), radical_root=RADICAL)
            with self.assertRaisesRegex(ValueError, "protected directory"):
                stage_web.assemble_site(REPO, radical_root=RADICAL)
            with self.assertRaisesRegex(ValueError, "protected directory"):
                stage_web.verify_and_extract_base_bundle(bundle, Path("."))

            unrelated = root / "important-user-data"
            unrelated.mkdir()
            sentinel = unrelated / "keep.txt"
            sentinel.write_text("do not delete", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "without expected markers"):
                stage_web.assemble_site(unrelated, radical_root=RADICAL)
            with self.assertRaisesRegex(ValueError, "without expected markers"):
                stage_web.verify_and_extract_base_bundle(bundle, unrelated)
            self.assertTrue(sentinel.is_file())

            with self.assertRaises(SystemExit) as cm:
                stage_web.main([
                    "--staged", str(root / "nonexistent-staged"),
                    "--bundle", str(root / "out.tar.gz"),
                    "--allow-stale-radical",
                ])
            self.assertIn("allow-stale-radical", str(cm.exception))

    def test_assemble_site_creates_clean_ui_without_base(self):
        with tempfile.TemporaryDirectory() as td:
            site = Path(td) / "site"
            stage_web.assemble_site(site, radical_root=RADICAL)
            self.assertTrue((site / "index.html").is_file())
            self.assertTrue((site / ".nojekyll").is_file())
            self.assertTrue((site / "web" / "index.html").is_file())
            self.assertTrue((site / "web" / "base_crypto.js").is_file())
            self.assertTrue((site / "web" / "py" / "packages.zip").is_file())
            self.assertTrue((site / "web" / "py" / "files.json").is_file())
            self.assertFalse((site / "web" / "base").exists())
            # Re-assembling over an already-assembled site directory succeeds cleanly.
            stage_web.assemble_site(site, radical_root=RADICAL)
            self.assertTrue((site / "web" / "index.html").is_file())


if __name__ == "__main__":
    unittest.main()
