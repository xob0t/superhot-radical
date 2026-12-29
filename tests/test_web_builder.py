"""Unit tests for SUPERHOT's zero-encryption, 100% open-source browser VPK builder
(web/, tools/web-aot/, scripts/vita/stage_web.py, tools/texture_codecs.py, tools/asset_patches.py,
tools/build_vita_textures.py, and tools/superhot_trophies.py).

Run with:
    python -I -m unittest discover -s tests -p test_web_builder.py -v
"""

import hashlib
import io
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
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
import build_vita_textures as bvt  # noqa: E402
import builder  # noqa: E402
import export_base  # noqa: E402
import livearea  # noqa: E402
import stage_web  # noqa: E402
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
    def test_game_pack_schema_and_pins(self):
        doc = stage_web.load_game_pack()
        self.assertEqual(doc["format"], 1)
        self.assertEqual(doc["vita"]["title_id"], "SPHT00001")
        builds = {b["name"]: b for b in doc["game"]["builds"]}
        self.assertIn("Steam build 27089675", builds)
        self.assertIn("GOG build 59053193918415346", builds)
        for bname, b in builds.items():
            self.assertEqual(len(b["binary"]), 64, bname)
            int(b["binary"], 16)
            files = b["files"]
            for rel, sha in files.items():
                self.assertEqual(len(sha), 64, f"{bname}:{rel}")
                int(sha, 16)
            self.assertIn("SH_Data/Managed/Assembly-CSharp.dll", files)
        self.assertIn(
            "SH_Data/Managed/com.rlabrecque.steamworks.net.dll",
            builds["Steam build 27089675"]["files"],
        )
        self.assertIn(
            "SH_Data/Managed/GalaxyCSharp.dll",
            builds["GOG build 59053193918415346"]["files"],
        )
        by_asm = {a["name"]: a for a in doc["assemblies"]}
        self.assertIn("GalaxyCSharp", by_asm["Assembly-CSharp"]["forbid"])
        self.assertIn("com.rlabrecque.steamworks.net", by_asm["Assembly-CSharp"]["forbid"])
        self.assertIn("Galaxy64", by_asm["Assembly-CSharp"]["forbid_native"])
        self.assertIn("GalaxyCSharpGlue", by_asm["Assembly-CSharp"]["forbid_native"])
        self.assertIn("GalaxyCSharp", by_asm["Assembly-CSharp-firstpass"]["forbid"])
        self.assertIn("Galaxy64", by_asm["Assembly-CSharp-firstpass"]["forbid_native"])
        self.assertIn("GalaxyCSharpGlue", by_asm["Assembly-CSharp-firstpass"]["forbid_native"])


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

    def test_strided_rgba_matches_packed_bytes(self):
        pixels = np.random.default_rng(42).integers(0, 256, (8, 24, 4), dtype=np.uint8)
        for view in (pixels[:, ::2], memoryview(pixels[::-1])):
            h, w = view.shape[:2]
            for compress in (texture_codecs.compress_bc1, texture_codecs.compress_bc3):
                with self.subTest(strides=view.strides, codec=compress.__name__):
                    self.assertEqual(compress(view, w, h), compress(view.tobytes(), w, h))

    def test_strided_rgba_reaches_browser_encoder(self):
        from unittest.mock import patch

        pixels = np.arange(8 * 8 * 4, dtype=np.uint8).reshape(8, 8, 4)[:, ::2]
        for compress, fmt, size in ((texture_codecs.compress_bc1, "DXT1", 16),
                                    (texture_codecs.compress_bc3, "DXT5", 32)):
            with patch.object(texture_codecs, "superhot_dxt") as dxt:
                result = compress(memoryview(pixels), 4, 8)
                dxt.encode.assert_called_once()
                src, w, h, mode, dst = dxt.encode.call_args.args
                self.assertEqual((w, h, mode, dst.nbytes), (4, 8, fmt, size))
                self.assertTrue(src.c_contiguous)
                self.assertEqual((src.ndim, src.format, src.tobytes()), (1, "B", pixels.tobytes()))
                self.assertEqual(len(result), size)

    def test_setup_stand_ins(self):
        installed = builder.setup(stand_ins=True)
        self.assertIn("etcpak", installed)
        self.assertIn("texture2ddecoder", installed)


class TestAssetPatches(unittest.TestCase):
    def test_sparse_patch_and_direct_sparse_edits_round_trip(self):
        rng = np.random.default_rng(42)
        orig = bytearray(rng.integers(1, 255, size=2000, dtype=np.uint8).tobytes())
        target = bytearray(orig)
        target[0:6] = b"PATCH!"
        target[100:260] = b"\x00" * 160
        target[260:272] = b"MID_PAYLOAD!"
        target[500:540] = b"\x00" * 40
        target[1990:2000] = b"END_MARKER"

        patch = asset_patches.encode_patch(bytes(orig), bytes(target))
        self.assertEqual(asset_patches.apply_patch_bytes(bytes(orig), patch), bytes(target))

        # encode_sparse_edits produces an RSHP patch without needing orig bytes in RAM.
        direct_patch = asset_patches.encode_sparse_edits(
            len(orig),
            {
                0: b"PATCH!",
                100: b"\x00" * 160,
                260: b"MID_PAYLOAD!",
                500: b"\x00" * 40,
                1990: b"END_MARKER",
            },
        )
        self.assertEqual(asset_patches.apply_patch_bytes(bytes(orig), direct_patch), bytes(target))

        # Reject overlapping or out-of-bounds sparse edits.
        with self.assertRaises(asset_patches.PatchError):
            asset_patches.encode_sparse_edits(100, {10: b"abcd", 12: b"ef"})
        with self.assertRaises(asset_patches.PatchError):
            asset_patches.encode_sparse_edits(100, {98: b"abcd"})

        # Streaming verification across tiny prime chunk boundaries matches full SHA-256 exactly.
        with tempfile.TemporaryDirectory() as td:
            src_path = Path(td) / "sample.assets"
            src_path.write_bytes(bytes(orig))
            for chunk_sz in (13, 64, 512, 4096):
                sz, src_sha, dst_sha = asset_patches.verify_and_hash_patched_file(
                    src_path, direct_patch, chunk_size=chunk_sz,
                )
                self.assertEqual(sz, len(orig))
                self.assertEqual(src_sha, sha256_bytes(bytes(orig)))
                self.assertEqual(dst_sha, sha256_bytes(bytes(target)))

        # Node.js applySparsePatchToBlob parity check.
        node = shutil.which("node")
        if node:
            vpk_url = (REPO / "web" / "vpk.js").as_uri()
            script = f"""
import assert from 'node:assert/strict';
import {{ applySparsePatchToBlob }} from {json.dumps(vpk_url)};
const orig = Buffer.from({json.dumps(bytes(orig).hex())}, 'hex');
const want = Buffer.from({json.dumps(bytes(target).hex())}, 'hex');
const patch = Buffer.from({json.dumps(direct_patch.hex())}, 'hex');
const patched = applySparsePatchToBlob(new Blob([orig]), patch);
const got = Buffer.from(await patched.arrayBuffer());
assert.equal(got.compare(want), 0);
console.log('RSHP_JS_OK');
"""
            r = subprocess.run([node, "--input-type=module", "-e", script], capture_output=True, text=True, check=False)
            self.assertEqual(r.returncode, 0, f"stdout={r.stdout}\nstderr={r.stderr}")
            self.assertEqual(r.stdout.strip(), "RSHP_JS_OK")


class TestBuilderHelpers(unittest.TestCase):
    def test_inspect_accepts_and_rejects(self):
        from unittest.mock import patch

        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            game = root / "SUPERHOT"
            (game / "SH_Data" / "Managed").mkdir(parents=True)
            (game / "SH_Data" / "Resources").mkdir(parents=True)
            sh_exe = b"MZ-SH-EXE"
            asm = b"MZ-ASM-CSHARP"
            ggm = b"GGM-DATA"
            (game / "SH.exe").write_bytes(sh_exe)
            (game / "SH_Data" / "Managed" / "Assembly-CSharp.dll").write_bytes(asm)
            (game / "SH_Data" / "globalgamemanagers").write_bytes(ggm)
            (game / "SH_Data" / "globalgamemanagers.assets").write_bytes(b"GGMA")
            (game / "SH_Data" / "resources.assets").write_bytes(b"RES")
            (game / "SH_Data" / "Resources" / "unity_builtin_extra").write_bytes(b"UBE")
            (game / "SH_Data" / "Resources" / "unity default resources").write_bytes(b"UDR")
            (game / "SH_Data" / "level0").write_bytes(b"LVL0")
            (game / "SH_Data" / "level1").write_bytes(b"LVL1")
            (game / "SH_Data" / "sharedassets0.assets").write_bytes(b"SA0")
            gp = root / "game-pack.json"
            gp.write_text(json.dumps({
                "format": 1,
                "game": {
                    "binary": "SH.exe",
                    "managed_dir": "SH_Data/Managed",
                    "builds": [{
                        "name": "Synthetic build 1",
                        "binary": sha256_bytes(sh_exe),
                        "files": {
                            "SH_Data/Managed/Assembly-CSharp.dll": sha256_bytes(asm),
                            "SH_Data/globalgamemanagers": sha256_bytes(ggm),
                        },
                    }],
                },
            }), encoding="utf-8")

            def fake_exts(p: Path):
                return ["sharedassets0.assets"] if p.name == "level0" else []

            with patch.object(builder, "_read_build_settings_scene_count", return_value=2), \
                    patch.object(builder, "_read_serialized_externals", side_effect=fake_exts):
                ok = builder.inspect(game, gp, "Synthetic build 1")
                self.assertTrue(ok["ok"], ok)
                self.assertEqual(ok["build"], "Synthetic build 1")

                # Missing scene declared by BuildSettings must be rejected before compilation.
                (game / "SH_Data" / "level0").unlink()
                missing_scene = builder.inspect(game, gp, "Synthetic build 1")
                self.assertFalse(missing_scene["ok"])
                self.assertIn("level0", missing_scene["error"])
                (game / "SH_Data" / "level0").write_bytes(b"LVL0")

                # Missing serialized external dependency (e.g. sharedassets0.assets) must be rejected.
                (game / "SH_Data" / "sharedassets0.assets").unlink()
                missing_sa = builder.inspect(game, gp, "Synthetic build 1")
                self.assertFalse(missing_sa["ok"])
                self.assertIn("sharedassets0.assets", missing_sa["error"])
                (game / "SH_Data" / "sharedassets0.assets").write_bytes(b"SA0")

                # Missing required serialized file must be rejected.
                (game / "SH_Data" / "resources.assets").unlink()
                missing_res = builder.inspect(game, gp, "Synthetic build 1")
                self.assertFalse(missing_res["ok"])
                self.assertIn("resources.assets", missing_res["error"])
                (game / "SH_Data" / "resources.assets").write_bytes(b"RES")

            # Unparseable globalgamemanagers (no BuildSettings) must fail closed.
            bad_ggm = builder.inspect(game, gp, "Synthetic build 1")
            self.assertFalse(bad_ggm["ok"])
            self.assertIn("globalgamemanagers", bad_ggm["error"])

            (game / "SH_Data" / "Managed" / "Assembly-CSharp.dll").write_bytes(b"TAMPERED")
            bad = builder.inspect(game, gp, "Synthetic build 1")
            self.assertFalse(bad["ok"])
            self.assertIn("Assembly-CSharp.dll", bad["error"])

    def test_inspect_multi_build_steam_and_gog_and_root_exclusions(self):
        from unittest.mock import patch

        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            sh_exe = b"MZ-SHARED-SH-EXE"
            steam_asm = b"MZ-STEAM-ASM"
            steam_ggm = b"STEAM-GGM"
            steam_sdk = b"STEAMWORKS-NET"
            gog_asm = b"MZ-GOG-ASM"
            gog_ggm = b"GOG-GGM"
            gog_sdk = b"GALAXY-CSHARP"

            gp = root / "game-pack.json"
            gp.write_text(json.dumps({
                "format": 1,
                "game": {
                    "binary": "SH.exe",
                    "managed_dir": "SH_Data/Managed",
                    "builds": [
                        {
                            "name": "Steam build 27089675",
                            "binary": sha256_bytes(sh_exe),
                            "files": {
                                "SH_Data/Managed/Assembly-CSharp.dll": sha256_bytes(steam_asm),
                                "SH_Data/Managed/com.rlabrecque.steamworks.net.dll": sha256_bytes(steam_sdk),
                                "SH_Data/globalgamemanagers": sha256_bytes(steam_ggm),
                            },
                        },
                        {
                            "name": "GOG build 59053193918415346",
                            "binary": sha256_bytes(sh_exe),
                            "files": {
                                "SH_Data/Managed/Assembly-CSharp.dll": sha256_bytes(gog_asm),
                                "SH_Data/Managed/GalaxyCSharp.dll": sha256_bytes(gog_sdk),
                                "SH_Data/globalgamemanagers": sha256_bytes(gog_ggm),
                            },
                        },
                    ],
                },
            }), encoding="utf-8")

            def make_install(name, asm, sdk_name, sdk_bytes, ggm, extra=()):
                g = root / name
                (g / "SH_Data" / "Managed").mkdir(parents=True)
                (g / "SH_Data" / "Resources").mkdir(parents=True)
                (g / "SH.exe").write_bytes(sh_exe)
                (g / "SH_Data" / "Managed" / "Assembly-CSharp.dll").write_bytes(asm)
                (g / "SH_Data" / "Managed" / sdk_name).write_bytes(sdk_bytes)
                (g / "SH_Data" / "globalgamemanagers").write_bytes(ggm)
                (g / "SH_Data" / "globalgamemanagers.assets").write_bytes(b"GGMA")
                (g / "SH_Data" / "resources.assets").write_bytes(b"RES")
                (g / "SH_Data" / "Resources" / "unity_builtin_extra").write_bytes(b"UBE")
                (g / "SH_Data" / "Resources" / "unity default resources").write_bytes(b"UDR")
                (g / "SH_Data" / "level0").write_bytes(b"LVL0")
                for rel, data in extra:
                    p = g / rel
                    p.parent.mkdir(parents=True, exist_ok=True)
                    p.write_bytes(data)
                return g

            steam_game = make_install(
                "SteamSH", steam_asm, "com.rlabrecque.steamworks.net.dll", steam_sdk, steam_ggm,
            )
            gog_game = make_install(
                "GogSH", gog_asm, "GalaxyCSharp.dll", gog_sdk, gog_ggm,
                extra=[
                    ("SUPERHOT.exe", b"ELECTRON-LAUNCHER"),
                    ("goggame-1456141688.info", b"{}"),
                    ("locales/en-US.pak", b"PAK"),
                    ("ffmpeg.dll", b"FFMPEG"),
                ],
            )
            all_builds = ["Steam build 27089675", "GOG build 59053193918415346"]

            with patch.object(builder, "_read_build_settings_scene_count", return_value=1), \
                    patch.object(builder, "_read_serialized_externals", return_value=[]):
                # Multi-build list matches Steam and GOG to their exact build names.
                res_steam = builder.inspect(steam_game, gp, all_builds)
                self.assertTrue(res_steam["ok"], res_steam)
                self.assertEqual(res_steam["build"], "Steam build 27089675")

                res_gog = builder.inspect(gog_game, gp, all_builds)
                self.assertTrue(res_gog["ok"], res_gog)
                self.assertEqual(res_gog["build"], "GOG build 59053193918415346")

                # site_build=None checks all builds in game-pack.json.
                res_gog_none = builder.inspect(gog_game, gp, None)
                self.assertTrue(res_gog_none["ok"], res_gog_none)
                self.assertEqual(res_gog_none["build"], "GOG build 59053193918415346")

                # Unknown build name in site manifest fails closed.
                bad_site = builder.inspect(gog_game, gp, ["Unknown build 999"])
                self.assertFalse(bad_site["ok"])
                self.assertIn("Unknown build 999", bad_site["error"])

                # Tampered GOG GalaxyCSharp.dll fails and names both supported builds.
                (gog_game / "SH_Data" / "Managed" / "GalaxyCSharp.dll").write_bytes(b"TAMPERED")
                bad_gog = builder.inspect(gog_game, gp, all_builds)
                self.assertFalse(bad_gog["ok"])
                self.assertIn("GalaxyCSharp.dll", bad_gog["error"])
                self.assertIn("GOG build 59053193918415346", bad_gog["error"])

            # Verify web/app.js scanFileEntries excludes GOG Electron root files & desktop plugins.
            node = shutil.which("node")
            if node:
                site_dir = root / "site"
                stage_web.assemble_site(site_dir, radical_root=RADICAL)
                app_js = site_dir / "web" / "app.js"
                with app_js.open("a", encoding="utf-8") as fh:
                    fh.write("\nexport { scanFileEntries, entriesFromFileList };\n")
                script = r"""
import assert from 'node:assert/strict';
const ids = 'favicon version heading hint status drop drop-label drag-hint save save-label cancel progress log-box log dir-input meter step counter';
globalThis.document = {
  body: { classList: { toggle() {} } },
  querySelectorAll: () => ids.split(' ').map((id) => ({ id, href: '', classList: { toggle() {} }, addEventListener() {} })),
  addEventListener() {},
};
globalThis.window = { showSaveFilePicker() {} };
globalThis.fetch = async () => ({ ok: false });
const { scanFileEntries, entriesFromFileList } = await import(process.argv[1]);
const rawFiles = [
  'SUPERHOT/SH.exe',
  'SUPERHOT/UnityPlayer.dll',
  'SUPERHOT/SUPERHOT.exe',
  'SUPERHOT/goggame-1456141688.info',
  'SUPERHOT/ffmpeg.dll',
  'SUPERHOT/chrome_100_percent.pak',
  'SUPERHOT/locales/en-US.pak',
  'SUPERHOT/resources/app.asar',
  'SUPERHOT/SH_Data/globalgamemanagers',
  'SUPERHOT/SH_Data/Managed/Assembly-CSharp.dll',
  'SUPERHOT/SH_Data/Managed/GalaxyCSharp.dll',
  'SUPERHOT/SH_Data/Plugins/x86_64/Galaxy64.dll',
  'SUPERHOT/SH_Data/Plugins/x86_64/GalaxyCSharpGlue.dll',
  'SUPERHOT/SH_Data/FFMPEGEncoding/ffmpeg.exe',
  'SUPERHOT/SH_Data/StreamingAssets/IDENT.mp4',
  'SUPERHOT/SH_Data/StreamingAssets/SaveIcon.png',
].map((p) => ({ name: p.split('/').pop(), webkitRelativePath: p, size: 4 }));
const { rootName, entries } = entriesFromFileList(rawFiles);
const picked = scanFileEntries(rootName, entries).map((e) => e.relPath).sort();
assert.deepEqual(picked, [
  'SH.exe',
  'SH_Data/Managed/Assembly-CSharp.dll',
  'SH_Data/Managed/GalaxyCSharp.dll',
  'SH_Data/StreamingAssets/SaveIcon.png',
  'SH_Data/globalgamemanagers',
  'UnityPlayer.dll',
]);
console.log('GOG_SCAN_OK');
"""
                r = subprocess.run([node, "--input-type=module", "-e", script, app_js.as_uri()],
                                   capture_output=True, text=True, check=False)
                self.assertEqual(r.returncode, 0, f"stdout={r.stdout}\nstderr={r.stderr}")
                self.assertEqual(r.stdout.strip(), "GOG_SCAN_OK")

    def test_isolated_pyodide_layout_imports(self):
        with tempfile.TemporaryDirectory() as td:
            site = Path(td) / "site"
            stage_web.assemble_site(site, radical_root=RADICAL)
            py_dir = site / "web" / "py"
            code = (
                f"import sys; sys.path.insert(0, {str(py_dir)!r}); "
                "import builder, build_vita_textures, texture_codecs, asset_patches, "
                "stream_audio, compact_vita_streams, decimate_vita_meshes, consolidate_vita_static_batches, "
                "superhot_livearea, superhot_trophies, subst, cg_jobs, livearea, trp, unityfs, engine_classes; "
                "builder.setup(stand_ins=True); "
                "import etcpak, texture2ddecoder, texture_fallback; "
                "assert texture2ddecoder.unpack_unity_crunch is texture_fallback.unpack_unity_crunch; "
                "assert len(etcpak.compress_bc1(bytes(64), 4, 4)) == 8; "
                "assert len(etcpak.compress_bc3(bytes(64), 4, 4)) == 16; "
                "print('PY_IMPORTS_OK')"
            )
            r = subprocess.run([sys.executable, "-I", "-B", "-c", code], capture_output=True, text=True, check=False)
            self.assertEqual(r.returncode, 0, f"stdout={r.stdout}\nstderr={r.stderr}")
            self.assertEqual(r.stdout.strip(), "PY_IMPORTS_OK")

    def test_store_images_livearea_and_trophies(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            base = root / "base"
            (base / "store").mkdir(parents=True)
            out = root / "out"
            cap = make_png_bytes((616, 353), (220, 20, 20))
            hero = make_png_bytes((1920, 620), (240, 240, 240))
            logo = make_png_bytes((1200, 300), (10, 10, 10))
            blobs = {"capsule.jpg": cap, "hero.jpg": hero, "logo_2x.png": logo}
            la_cfg = json.loads(stage_web.LIVEAREA_JSON.read_text(encoding="utf-8"))
            for name, data in blobs.items():
                (base / "store" / name).write_bytes(data)
                la_cfg["sources"][name][1] = sha256_bytes(data)
            (base / "livearea.json").write_text(json.dumps(la_cfg) + "\n", encoding="utf-8")

            entries = builder.make_livearea(base, out, log=lambda *_: None)
            self.assertEqual(len(entries), 5)
            vpk_la = {dst: Path(src).read_bytes() for dst, _k, src in entries}
            livearea.validate_livearea(vpk_la)

            trp_json, trp_zip = stage_web.trophy_assets(
                root / "trophies-tmp",
                cache_dir=root / "empty-cache",
                store_dir=root / "empty-store",
                offline=True,
            )
            (base / "trophies.json").write_bytes(trp_json)
            (base / "trophy_icons.zip").write_bytes(trp_zip)
            trp_entries = builder.make_trophies(base, out, log=lambda *_: None)
            self.assertEqual(len(trp_entries), 1)
            trp_bytes = Path(trp_entries[0][2]).read_bytes()
            verified = trp.verify_trp_comm_id(trp_bytes, "SPHT00001_00")
            self.assertIn("TROPCONF.SFM", verified)
            self.assertIn("TROP.SFM", verified)


class TestOpenBaseAndJsModules(unittest.TestCase):
    def test_staging_rejects_sdk_missing_either_secondary_buffer_binding(self):
        for missing, present in (("Vertex", "Fragment"), ("Fragment", "Vertex")):
            with self.subTest(missing=missing), tempfile.TemporaryDirectory() as td:
                with self.assertRaisesRegex(ValueError, f"sceGxmSet{missing}UniformBuffer"):
                    self._make_open_base_fixture(Path(td), engine=f"sceGxmSet{present}UniformBuffer\0".encode())

    def _make_open_base_fixture(
        self, root: Path, *, engine: bytes = b"sceGxmSetVertexUniformBuffer\0sceGxmSetFragmentUniformBuffer\0"
    ) -> Path:
        tc_dir = root / "aot-tc"
        tc_dir.mkdir(parents=True)
        pin = stage_web.load_aot_toolchain_pin()
        fake_pin = json.loads(json.dumps(pin))
        for name, spec in fake_pin["artifacts"].items():
            payload = f"synthetic-{name}".encode("ascii")
            if name == "sdk.tar.gz":
                payload = stage_web._make_deterministic_tar_gz([("lib/radical_engine_prelowered.o", engine)])
            (tc_dir / spec["asset"]).write_bytes(payload)
            spec["size"] = len(payload)
            spec["sha256"] = sha256_bytes(payload)
        fake_pin_path = root / "aot-toolchain.json"
        fake_pin_path.write_text(json.dumps(fake_pin) + "\n", encoding="utf-8")

        wasm_fw = root / "sh-aot-wasm" / "wwwroot" / "_framework"
        wasm_fw.mkdir(parents=True)
        (wasm_fw / "dotnet.js").write_bytes(b"export const dotnet = {};\n")
        (wasm_fw / "dotnet.native.wasm").write_bytes(b"\x00asm\x01\x00\x00\x00")
        (wasm_fw / "dotnet.native.wasm.br").write_bytes(b"skip-br")
        (wasm_fw / "dotnet.native.wasm.gz").write_bytes(b"skip-gz")

        qem_wasm = root / "qem_decimate.wasm"
        qem_wasm.write_bytes(b"\x00asm\x01\x00\x00\x00")

        schemas_dir = root / "typetrees"
        schemas_dir.mkdir()
        for sv in stage_web.SCHEMAS:
            (schemas_dir / f"{sv}.bin").write_bytes(f"RTTS-{sv}".encode("ascii"))

        # Synthetic repo copy with patched livearea.json hashes so store_images works 100% offline.
        store_dir = root / "store-src"
        store_dir.mkdir()
        la_cfg = json.loads(stage_web.LIVEAREA_JSON.read_text(encoding="utf-8"))
        for name in la_cfg["sources"]:
            blob = f"store-img-{name}".encode("ascii")
            (store_dir / name).write_bytes(blob)
            la_cfg["sources"][name][1] = sha256_bytes(blob)

        fake_repo = root / "repo"
        shutil.copytree(REPO / "recovered" / "cg", fake_repo / "recovered" / "cg")
        shutil.copytree(REPO / "recovered" / "compat", fake_repo / "recovered" / "compat")
        shutil.copy2(REPO / "recovered" / "game-pack.json", fake_repo / "recovered" / "game-pack.json")
        (fake_repo / "recovered" / "livearea.json").write_text(json.dumps(la_cfg) + "\n", encoding="utf-8")

        base_out = root / "site" / "web" / "base"
        stage_web.stage_open_base(
            base_out,
            radical_root=RADICAL,
            aot_toolchain_dir=tc_dir,
            sh_aot_wasm_dir=root / "sh-aot-wasm",
            qem_wasm_path=qem_wasm,
            schemas_dir=schemas_dir,
            store_images_dir=store_dir,
            trophies_cache_dir=root / "empty-trophies-cache",
            offline_trophies=True,
            version="v1.7.2",
            repo=fake_repo,
            pin_path=fake_pin_path,
        )
        self.assertEqual((base_out / "version.txt").read_text(encoding="utf-8").strip(), "v1.7.2")
        self.assertIn(b"01.72\x00", (base_out / "param.sfo").read_bytes())
        return base_out

    def test_assemble_site_stage_open_base_and_js_validation(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            site = root / "site"
            stage_web.assemble_site(site, radical_root=RADICAL)
            for rel in (
                "index.html", ".nojekyll", stage_web.SITE_MARKER,
                "web/index.html", "web/app.js", "web/dxt.js", "web/worker.js", "web/aot_sh_worker.js",
                "web/pyrun.js", "web/py_runtime.js", "web/style.css", "web/vpk.js", "web/sh_aot_wasm.mjs", "web/aot-toolchain.json",
                "web/zip_stream.js", "web/worker_helpers.js", "web/aot_tar.js", "web/aot_compile.js",
                "web/aot_pool.js", "web/aot_worker.js", "web/wasi_vfs.js", "web/relpack.js", "web/fself.js",
                "web/py/files.json", "web/py/packages.zip", "web/py/cg_jobs.py", "web/py/engine_classes.py",
            ):
                self.assertTrue((site / rel).is_file(), f"missing staged file: {rel}")
            self.assertFalse((site / "web" / "base_crypto.js").exists())
            self.assertFalse((site / "web" / "base-release.txt").exists())

            # Destination safeguards: refuse tracked web/ directory and unrelated non-empty dirs.
            with self.assertRaisesRegex(ValueError, "tracked repository path"):
                stage_web.assemble_site(REPO / "web", radical_root=RADICAL)
            with self.assertRaisesRegex(ValueError, "protected directory"):
                stage_web.assemble_site(REPO, radical_root=RADICAL)
            unrelated = root / "unrelated"
            unrelated.mkdir()
            (unrelated / "index.html").write_text("keep", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "without expected markers"):
                stage_web.assemble_site(unrelated, radical_root=RADICAL)
            self.assertEqual((unrelated / "index.html").read_text(encoding="utf-8"), "keep")
            # Re-assembling over already-staged site succeeds.
            stage_web.assemble_site(site, radical_root=RADICAL)

            base = self._make_open_base_fixture(root)
            manifest = stage_web.validate_base_dir(base, radical_root=RADICAL)
            self.assertEqual(manifest["format"], 3)
            self.assertEqual(manifest["aot_mode"], "browser")
            self.assertEqual(manifest["aot_backend"], "dn2cpp")
            self.assertEqual(manifest["title_id"], "SPHT00001")
            self.assertEqual(manifest["aot_toolchain"]["sdk_variant"], "3d")
            self.assertNotIn("encryption", manifest)
            self.assertEqual(export_base.read_sfo_title_id((base / "param.sfo").read_bytes()), "SPHT00001")

            # validate_base_dir rejects duplicate/mismatched builds and unknown primary build.
            mpath = base / "base-manifest.json"
            orig_m_text = mpath.read_text(encoding="utf-8")
            try:
                for mut in (
                    lambda d: d.__setitem__("builds", [d["build"], d["build"]]),
                    lambda d: d.__setitem__("builds", [d["build"]]),
                    lambda d: d.__setitem__("build", "Unknown build 999"),
                ):
                    bad_m = json.loads(orig_m_text)
                    mut(bad_m)
                    mpath.write_text(json.dumps(bad_m), encoding="utf-8")
                    with self.assertRaisesRegex(ValueError, "game-pack.json"):
                        stage_web.validate_base_dir(base, radical_root=RADICAL)
            finally:
                mpath.write_text(orig_m_text, encoding="utf-8")

            paths = {e["path"] for e in manifest["files"]}
            for forbidden in ("eboot.bin", "plan.json", "asset-patches.bin", "cg-jobs.bin", "shader-cache.bin"):
                self.assertNotIn(forbidden, paths)
            self.assertFalse(any(p.endswith(".enc") for p in paths))
            self.assertIn("aot/qem_decimate.wasm", paths)
            self.assertIn("aot/sh-aot-wasm/_framework/dotnet.js", paths)
            self.assertNotIn("aot/sh-aot-wasm/_framework/dotnet.native.wasm.br", paths)
            self.assertEqual(stage_web.pack_sh_aot_sources(), stage_web.pack_sh_aot_sources())

            # Validate Node syntax + vpk.js format-3 checks + cg-programs.txt keyword rules + sh_aot_wasm.mjs loader.
            node = shutil.which("node")
            if node:
                for jf in (
                    REPO / "web" / "app.js",
                    RADICAL / "tools/web-builder/dxt.js",
                    REPO / "web" / "worker.js",
                    REPO / "web" / "aot_sh_worker.js",
                    REPO / "web" / "pyrun.js",
                    REPO / "web" / "vpk.js",
                    REPO / "tools" / "web-aot" / "sh_aot_wasm.mjs",
                ):
                    r = subprocess.run([node, "--check", str(jf)], capture_output=True, text=True, check=False)
                    self.assertEqual(r.returncode, 0, f"{jf}: {r.stderr}")

                vpk_url = (site / "web" / "vpk.js").as_uri()
                pyrun_url = (site / "web" / "pyrun.js").as_uri()
                dxt_url = (site / "web" / "dxt.js").as_uri()
                aot_worker_url = (site / "web" / "aot_sh_worker.js").as_uri()
                loader_url = (site / "web" / "sh_aot_wasm.mjs").as_uri()
                cg_text = (base / "cg" / "cg-programs.txt").read_text(encoding="utf-8")

                # Prepare reference DXT1 / DXT1A / DXT5 outputs from Python for byte-exact parity against web/dxt.js.
                import subst as rad_subst

                rng = np.random.default_rng(2026)
                dxt_rgba = rng.integers(0, 256, size=(12, 12, 4), dtype=np.uint8)
                dxt_rgba[0:4, 0:4, :] = (214, 24, 34, 255)   # solid block
                dxt_rgba[4:8, 0:4, 3] = 0                    # fully transparent block
                dxt_rgba[8:12, 0:4, 3] = np.where((np.arange(16).reshape(4, 4) & 1) == 0, 255, 0)
                want_dxt1 = texture_codecs.compress_bc1(dxt_rgba.tobytes(), 12, 12)
                want_dxt5 = texture_codecs.compress_bc3(dxt_rgba.tobytes(), 12, 12)
                want_dxt1a = rad_subst.bc1a_encode(
                    dxt_rgba,
                    lambda a: texture_codecs.compress_bc1(np.ascontiguousarray(a).tobytes(), a.shape[1], a.shape[0]),
                )

                script = f"""
import assert from 'node:assert/strict';
// Provide minimal Worker global so importing aot_sh_worker.js links the real ES module graph
// (catching missing exports such as AotCompilePool vs createBrowserCompilePool).
globalThis.self = {{
  location: {{ href: 'https://example.invalid/web/aot_sh_worker.js' }},
  addEventListener() {{}},
  postMessage() {{}},
}};
import {{ readBaseManifest, parseDeclaredCgPrograms }} from {json.dumps(vpk_url)};
import {{ writeGamePackage }} from {json.dumps((site / 'web/browser_build.js').as_uri())};
import * as pyrun from {json.dumps(pyrun_url)};
import {{ encodeBlocks }} from {json.dumps(dxt_url)};
import {{ loadShAotWasm }} from {json.dumps(loader_url)};
await import({json.dumps(aot_worker_url)});

// Verify web/dxt.js matches texture_codecs.py and subst.bc1a_encode byte-for-byte.
const dxtIn = new Uint8Array(Buffer.from({json.dumps(dxt_rgba.tobytes().hex())}, 'hex'));
for (const [fmt, wantHex, outLen] of [
  ['DXT1', {json.dumps(want_dxt1.hex())}, 72],
  ['DXT1A', {json.dumps(want_dxt1a.hex())}, 72],
  ['DXT5', {json.dumps(want_dxt5.hex())}, 144],
]) {{
  const out = new Uint8Array(outLen);
  encodeBlocks(dxtIn, 12, 12, fmt, out);
  assert.equal(Buffer.from(out).toString('hex'), wantHex, `dxt.js mismatch for ${{fmt}}`);
}}

// Verify that short WORKERFS reads share a window without mixing different File objects.
let reads = 0;
const fs = {{ stream_ops: {{ read(stream, dest, offset, length, pos) {{
  reads++;
  const data = stream.node.contents.data.subarray(pos, pos + length);
  dest.set(data, offset);
  return data.length;
}} }} }};
pyrun.bufferWorkerReads(fs, 8, 2);
const stream = (baseVal) => ({{ node: {{ contents: {{ size: 12, data: Uint8Array.from({{ length: 12 }}, (_, i) => i + baseVal) }} }} }});
const first = stream(0), second = stream(30), third = stream(60);
const dest = new Uint8Array(20);
const readWin = (s, pos, size) => {{
  dest.fill(255);
  const n = fs.stream_ops.read(s, dest, 2, size, pos);
  assert.equal(n, Math.min(size, Math.max(0, 12 - pos)));
  assert.deepEqual(dest.slice(2, 2 + n), s.node.contents.data.slice(pos, pos + n));
  assert.equal(dest[1], 255);
  assert.equal(dest[n + 2], 255);
}};
readWin(first, 0, 2);
readWin(first, 3, 4);
readWin(first, 12, 3);
readWin(first, 1, 0);
assert.equal(reads, 1);
readWin(second, 0, 4);
readWin(third, 0, 4);
readWin(first, 0, 4);
assert.equal(reads, 4);
readWin(first, 7, 3);
readWin(first, 11, 4);
readWin(first, 1, 11);
readWin(first, 0, 1);

// Verify runBuild passes undefined (not null) for onlyTextures and shares checkInputs on serial fallback.
let seenOnlyArg = 'UNSET', inventoryCalls = 0;
const fakePy = {{
  globals: {{
    get(name) {{
      assert.equal(name, 'builder');
      return {{
        check_inputs(_gameDir, _baseDir, _buildName, _log, _progress, roots) {{
          assert.equal(roots, 42);
          inventoryCalls++;
          return {{ destroy() {{}} }};
        }},
        finish_build(_inputs, _outDir, _log, _progress, _parts, onlyArg, _qemRunner) {{
          seenOnlyArg = onlyArg;
          return {{ toJs: () => ({{ entries: [], summary: {{}} }}), destroy() {{}} }};
        }},
        destroy() {{}},
      }};
    }},
  }},
}};
await pyrun.runBuild(fakePy, {{ metadata: 42, gameDir: '/game', buildName: 'b', log: () => {{}}, progress: () => {{}}, qemRunner: () => new Uint8Array(0) }});
assert.equal(seenOnlyArg, undefined);
assert.equal(inventoryCalls, 1);
await pyrun.runBuild(fakePy, {{
  metadata: 42, gameDir: '/game', buildName: 'b', log: () => {{}}, progress: () => {{}},
  prepare(checkInputs) {{
    assert.equal(inventoryCalls, 1);
    assert.equal(checkInputs(), checkInputs());
    return 0;
  }},
}});
assert.equal(inventoryCalls, 2);
// Coordinator validation refusals wrap in BuildFailure and abort without retrying.
let failCalls = 0;
const refusingPy = {{
  globals: {{
    get() {{
      return {{
        check_inputs() {{ failCalls++; throw new Error('missing stream file'); }},
        destroy() {{}},
      }};
    }},
  }},
}};
await assert.rejects(
  () => pyrun.runBuild(refusingPy, {{
    gameDir: '/game', buildName: 'b', log: () => {{}}, progress: () => {{}},
    prepare(checkInputs) {{
      try {{ checkInputs(); }} catch (err) {{
        assert.ok(err instanceof pyrun.BuildFailure);
        throw err;
      }}
      return 0;
    }},
  }}),
  /missing stream file/,
);
assert.equal(failCalls, 1);

const ok = readBaseManifest({json.dumps(manifest)});
assert.equal(ok.titleId, 'SPHT00001');
assert.equal(ok.aotToolchain.sdk_variant, '3d');
assert.equal(ok.vpkEntries.some(([d]) => d === 'eboot.bin'), false);
assert.ok(Array.isArray(ok.builds) && ok.builds.length >= 2 && ok.builds.includes(ok.build));

// Multi-build manifest validation: legacy single-build works; empty/duplicate/non-string/mismatched/missing fail.
const legacyM = structuredClone({json.dumps(manifest)});
delete legacyM.builds;
assert.deepEqual(readBaseManifest(legacyM).builds, [legacyM.build]);
for (const mutate of [
  (m) => {{ m.builds = []; }},
  (m) => {{ m.builds = [m.build, m.build]; }},
  (m) => {{ m.builds = [m.build, 42]; }},
  (m) => {{ m.builds = ['Only Other Build']; }},
  (m) => {{ delete m.builds; delete m.build; }},
]) {{
  const m = structuredClone({json.dumps(manifest)});
  mutate(m);
  assert.throws(() => readBaseManifest(m));
}}

// Verify pyrun.checkInstall passes pinned.builds when present and falls back to pinned.build on legacy manifests.
const seenBuildArgs = [];
const fsDirs = new Set();
const fakeCheckPy = {{
  FS: {{
    analyzePath: (p) => ({{ exists: fsDirs.has(p) }}),
    mkdir: (p) => {{ fsDirs.add(p); }},
    mkdirTree: (p) => {{ fsDirs.add(p); }},
    writeFile: () => {{}},
  }},
  globals: {{
    get(name) {{
      assert.equal(name, 'builder');
      return {{
        inspect(_g, _b, buildArg) {{
          seenBuildArgs.push(buildArg);
          return {{ toJs: () => ({{ ok: true, build: 'GOG build 59053193918415346' }}), destroy() {{}} }};
        }},
        destroy() {{}},
      }};
    }},
  }},
}};
const emptyBytes = new Uint8Array(0);
const emptySha = 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855';
const liveareaBytes = new TextEncoder().encode(JSON.stringify({{ sources: {{ 'capsule.jpg': {{ sha256: emptySha }} }} }}));
const liveareaSha = await (async () => {{
  const dig = new Uint8Array(await crypto.subtle.digest('SHA-256', liveareaBytes));
  return [...dig].map((b) => b.toString(16).padStart(2, '0')).join('');
}})();
const cgBytes = new TextEncoder().encode('radical-cg-programs 1\\nprogram\\tSH/Test\\t0\\t-\\ta.vert.cg\\tb.frag.cg\\n');
const cgSha = await (async () => {{
  const dig = new Uint8Array(await crypto.subtle.digest('SHA-256', cgBytes));
  return [...dig].map((b) => b.toString(16).padStart(2, '0')).join('');
}})();
const fakeFiles = [
  {{ path: 'game-pack.json', size: 0, sha256: emptySha }},
  {{ path: 'livearea.json', size: liveareaBytes.byteLength, sha256: liveareaSha }},
  {{ path: 'trophies.json', size: 0, sha256: emptySha }},
  {{ path: 'trophy_icons.zip', size: 0, sha256: emptySha }},
  {{ path: 'builtin-cg.json', size: 0, sha256: emptySha }},
  {{ path: 'cg/cg-programs.txt', size: cgBytes.byteLength, sha256: cgSha }},
  {{ path: 'cg/a.vert.cg', size: 0, sha256: emptySha }},
  {{ path: 'cg/b.frag.cg', size: 0, sha256: emptySha }},
  {{ path: 'store/capsule.jpg', size: 0, sha256: emptySha }},
];
const fakeFetch = async (rel) => {{
  if (rel.endsWith('livearea.json')) return liveareaBytes;
  if (rel.endsWith('cg-programs.txt')) return cgBytes;
  return emptyBytes;
}};
await pyrun.checkInstall(fakeCheckPy, {{ fetchBytes: fakeFetch, pinned: {{ build: 'Steam', builds: ['Steam', 'GOG'], files: fakeFiles }}, gameDir: '/game' }});
await pyrun.checkInstall(fakeCheckPy, {{ fetchBytes: fakeFetch, pinned: {{ build: 'Steam', files: fakeFiles }}, gameDir: '/game' }});
assert.deepEqual(seenBuildArgs, [['Steam', 'GOG'], 'Steam']);

const declaredCg = parseDeclaredCgPrograms({json.dumps(cg_text)});
assert.ok(declaredCg.size > 50);
for (const badKw of ['A A', 'A,B', 'A!']) {{
  assert.throws(
    () => parseDeclaredCgPrograms(`radical-cg-programs 1\\nprogram\\tSH/Test\\t0\\t${{badKw}}\\tblit.vert.cg\\temissive.frag.cg\\n`),
    /Invalid keywords/,
  );
}}
assert.throws(
  () => parseDeclaredCgPrograms('radical-cg-programs 1\\nprogram\\tSH/Test\\t0\\tA B\\tblit.vert.cg\\temissive.frag.cg\\nprogram\\tSH/Test\\t0\\tB A\\tblit.vert.cg\\temissive.frag.cg\\n'),
  /Duplicate program declaration/,
);
// Seventh-column blend validation matches Radical pack.py.
assert.ok(parseDeclaredCgPrograms('radical-cg-programs 1\\nprogram\\tSH/Test\\t0\\t-\\tblit.vert.cg\\temissive.frag.cg\\tblend=SrcAlpha:OneMinusSrcAlpha op=Add\\n').size === 2);
for (const badBlend of ['op=Add', 'blend=SrcAlpha:Bogus', 'blend=SrcAlpha:One blend=One:Zero', 'foo=bar']) {{
  assert.throws(
    () => parseDeclaredCgPrograms(`radical-cg-programs 1\\nprogram\\tSH/Test\\t0\\t-\\tblit.vert.cg\\temissive.frag.cg\\t${{badBlend}}\\n`),
    /Invalid blend/,
  );
}}

for (const bad of ['eboot.bin', 'plan.json', 'asset-patches.bin', 'cg-jobs.bin', 'param.sfo.enc', 'il2cpp_data/Metadata/global-metadata.dat']) {{
  const m = structuredClone({json.dumps(manifest)});
  m.files.push({{ path: bad, size: 4, sha256: '9'.repeat(64) }});
  assert.throws(() => readBaseManifest(m), /forbidden game-derived/);
}}
for (const bad of ['aot/extra.bin', 'cg/extra.json', 'aot/sh-aot-wasm/_framework/leak.json', 'store/Assembly-CSharp.dll', 'store/resources.assets']) {{
  const m = structuredClone({json.dumps(manifest)});
  m.files.push({{ path: bad, size: 4, sha256: '9'.repeat(64) }});
  assert.throws(() => readBaseManifest(m), /unlisted path/);
}}

const target = {{ createWritable: () => assert.fail('Opened file before checking names') }};
await assert.rejects(
  () => writeGamePackage(target, {{
    parseCg: parseDeclaredCgPrograms,
    base: ok,
    ebootBytes: new Uint8Array([1, 2, 3, 4]),
    readBase: async () => new Uint8Array(1),
    outputs: [['EBOOT.BIN', new Uint8Array(1)]],
    gameFiles: [],
  }}),
  /Duplicate VPK entry path/,
);

const fakeDotnetJs = `
const scriptUrl = import.meta.url;
export const dotnet = {{
  _loader: null,
  withModuleConfig() {{ return this; }},
  withResourceLoader(fn) {{ this._loader = fn; return this; }},
  async create() {{
    const baseDir = scriptUrl.slice(0, scriptUrl.lastIndexOf('/') + 1);
    const rtUrl = this._loader('dotnetjs', 'dotnet.runtime.fake.js', new URL('dotnet.runtime.fake.js', baseDir).toString());
    if (typeof rtUrl !== 'string') throw new Error('dotnetjs must return string URL');
    const rtMod = await import(rtUrl);
    if (rtMod.tag !== 'verified-sh-rt') throw new Error('wrong runtime module');
    const wasmResp = await this._loader('dotnetwasm', 'dotnet.native.wasm', new URL('dotnet.native.wasm', baseDir).toString());
    if (!(wasmResp instanceof Response)) throw new Error('dotnetwasm must return Response');
    let threw = false;
    try {{ this._loader('dotnetjs', 'evil.js', 'https://example.invalid/_framework/evil.js'); }} catch (e) {{ threw = /Unverified \\.NET JS module/.test(String(e)); }}
    if (!threw) throw new Error('unverified dotnetjs was not rejected');
    return {{
      Module: {{ FS: {{}} }},
      async getAssemblyExports(name) {{
        if (name !== 'dn2cpp.dll') throw new Error('wrong assembly ' + name);
        return {{ ShAotExports: {{ RunFullShManagedPipeline: () => 0 }} }};
      }},
    }};
  }},
}};
`;
const enc = new TextEncoder();
const blobs = new Map([
  ['dotnet.js', enc.encode(fakeDotnetJs)],
  ['dotnet.runtime.fake.js', enc.encode("export const tag = 'verified-sh-rt';\\n")],
  ['dotnet.native.wasm', new Uint8Array([0, 97, 115, 109])],
]);
const loaded = await loadShAotWasm('https://verified-only.invalid/base/aot/sh-aot-wasm/_framework/', {{
  frameworkJsNames: ['dotnet.js', 'dotnet.runtime.fake.js'],
  verifyResource: async (name) => {{
    const b = blobs.get(name);
    if (!b) throw new Error(`unexpected ${{name}}`);
    return b;
  }},
}});
assert.equal(typeof loaded.runPipeline, 'function');
console.log('SH_JS_OK');
"""
                script_path = root / "check_sh_js.mjs"
                script_path.write_text(script, encoding="utf-8")
                r = subprocess.run([node, str(script_path)], capture_output=True, text=True, check=False)
                self.assertEqual(r.returncode, 0, f"stdout={r.stdout}\nstderr={r.stderr}")
                self.assertEqual(r.stdout.strip(), "SH_JS_OK")

    def test_validate_open_base_rejects_tamper_forbidden_and_bad_cg(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            base = self._make_open_base_fixture(root)
            stage_web.validate_base_dir(base, radical_root=RADICAL)

            # Stray unmanifested file rejected.
            stray = base / "stray.txt"
            stray.write_bytes(b"oops")
            with self.assertRaisesRegex(ValueError, "unexpected files"):
                stage_web.validate_base_dir(base, radical_root=RADICAL)
            stray.unlink()

            mpath = base / "base-manifest.json"
            orig = mpath.read_text(encoding="utf-8")

            # Forbidden hosted files rejected.
            for bad_rel in ("eboot.bin", "plan.json", "asset-patches.bin", "cg-jobs.bin"):
                m = json.loads(orig)
                bp = base / bad_rel
                bp.write_bytes(b"BAD")
                m["files"].append({"path": bad_rel, "size": 3, "sha256": sha256_bytes(b"BAD")})
                mpath.write_text(json.dumps(m), encoding="utf-8")
                with self.assertRaisesRegex(ValueError, "forbidden"):
                    stage_web.validate_base_dir(base, radical_root=RADICAL)
                bp.unlink()

            # Undeclared cg/unused-test.cg rejected.
            m = json.loads(orig)
            ucg = base / "cg" / "unused-test.cg"
            ucg.write_bytes(b"void main() {}")
            m["files"].append({"path": "cg/unused-test.cg", "size": 14, "sha256": sha256_bytes(b"void main() {}")})
            mpath.write_text(json.dumps(m), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "shader files do not match"):
                stage_web.validate_base_dir(base, radical_root=RADICAL)
            ucg.unlink()

            # Bad keywords, bad blend fields, and duplicate declarations rejected.
            for bad_kw in ("A A", "A,B", "A!"):
                with self.assertRaisesRegex(ValueError, "bad keywords"):
                    stage_web.parse_cg_programs_manifest(
                        f"radical-cg-programs 1\nprogram\tSH/Test\t0\t{bad_kw}\tblit.vert.cg\temissive.frag.cg\n"
                    )
            for bad_blend in ("op=Add", "blend=SrcAlpha:Bogus", "blend=SrcAlpha:One blend=One:Zero", "foo=bar"):
                with self.assertRaises(ValueError):
                    stage_web.parse_cg_programs_manifest(
                        f"radical-cg-programs 1\nprogram\tSH/Test\t0\t-\tblit.vert.cg\temissive.frag.cg\t{bad_blend}\n"
                    )
            self.assertEqual(
                len(stage_web.parse_cg_programs_manifest(
                    "radical-cg-programs 1\nprogram\tSH/Test\t0\t-\tblit.vert.cg\temissive.frag.cg\tblend=SrcAlpha:OneMinusSrcAlpha op=Add\n"
                )),
                2,
            )
            with self.assertRaisesRegex(ValueError, "duplicate program"):
                stage_web.parse_cg_programs_manifest(
                    "radical-cg-programs 1\n"
                    "program\tSH/Test\t0\tA B\tblit.vert.cg\temissive.frag.cg\n"
                    "program\tSH/Test\t0\tB A\tblit.vert.cg\temissive.frag.cg\n"
                )

            # Unreferenced store/ files (even if also added to staged livearea.json) must be rejected.
            m = json.loads(orig)
            smuggled = base / "store" / "Assembly-CSharp.dll"
            smuggled.write_bytes(b"SMUGGLED")
            la_path = base / "livearea.json"
            orig_la = la_path.read_bytes()
            la_doc = json.loads(orig_la.decode("utf-8"))
            la_doc["sources"]["Assembly-CSharp.dll"] = ["Assembly-CSharp.dll", sha256_bytes(b"SMUGGLED")]
            la_bytes = (json.dumps(la_doc) + "\n").encode("utf-8")
            la_path.write_bytes(la_bytes)
            for e in m["files"]:
                if e["path"] == "livearea.json":
                    e["size"] = len(la_bytes)
                    e["sha256"] = sha256_bytes(la_bytes)
            m["files"].append({"path": "store/Assembly-CSharp.dll", "size": 8, "sha256": sha256_bytes(b"SMUGGLED")})
            mpath.write_text(json.dumps(m), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "unlisted path|pinned allowlist"):
                stage_web.validate_base_dir(base, radical_root=RADICAL)
            la_path.write_bytes(orig_la)
            smuggled.unlink()

            # Behavioral Node regression: cancelled build's rejected deferred arrayBuffer()
            # must NOT terminate an active retry's AOT worker.
            node = shutil.which("node")
            if node:
                site_dir = root / "cancel-site"
                stage_web.assemble_site(site_dir, radical_root=RADICAL)
                app_url = (site_dir / "web" / "app.js").as_uri()
                manifest_json = json.loads(orig)
                manifest_json["files"] = [
                    e for e in manifest_json["files"]
                    if not (e["path"].startswith("cg/") or e["path"].startswith("typetrees/"))
                    or e["path"] in ("cg/cg-programs.txt", "typetrees/2020.3.24f1.bin", "typetrees/2020.3.22f1.bin")
                ]
                cancel_script = f"""
import assert from 'node:assert/strict';
const listeners = new Map();
function mkEl(id) {{
  const map = new Map();
  return {{
    id, textContent: '', href: '', hidden: false, disabled: false, open: false, value: '', files: [],
    className: '', style: {{}}, dataset: {{}},
    classList: {{ toggle() {{}}, add() {{}}, remove() {{}} }},
    addEventListener(t, fn) {{ map.set(t, fn); listeners.set(id + ':' + t, fn); }},
    click() {{ const fn = map.get('click'); if (fn) fn(); }},
  }};
}}
const els = new Map();
const byId = (id) => {{ if (!els.has(id)) els.set(id, mkEl(id)); return els.get(id); }};
for (const id of [
  'favicon', 'version', 'heading', 'hint', 'status', 'dir-input', 'save', 'save-label',
  'cancel', 'cancel-label', 'drop', 'drop-label', 'drag-hint', 'progress', 'meter',
  'step', 'counter', 'log-box', 'log', 'shader-req', 'shader-launch',
]) byId(id);
globalThis.document = {{
  body: {{ classList: {{ toggle() {{}} }} }},
  getElementById: byId,
  querySelectorAll: () => [...els.values()],
  addEventListener() {{}},
}};
globalThis.window = {{ showSaveFilePicker: () => {{}} }};
Object.defineProperty(globalThis, 'navigator', {{
  value: {{ deviceMemory: 8, hardwareConcurrency: 16 }},
  configurable: true,
}});
const baseDir = {json.dumps(str(base))};
import fs from 'node:fs';
import path from 'node:path';
globalThis.fetch = async (url) => {{
  const rel = String(url).replace(/^base\\//, '');
  if (rel === 'base-manifest.json') return {{ ok: true, json: async () => ({json.dumps(json.loads(orig))}) }};
  const data = fs.readFileSync(path.join(baseDir, rel));
  return {{ ok: true, arrayBuffer: async () => data.buffer.slice(data.byteOffset, data.byteOffset + data.byteLength) }};
}};

let aotWorkers = [];
let activeAotBuild = null;
class MockWorker {{
  constructor(url) {{
    this.url = String(url);
    this.terminated = false;
    this._ls = new Map();
    if (this.url.includes('aot_sh_worker')) aotWorkers.push(this);
  }}
  addEventListener(t, fn) {{
    if (!this._ls.has(t)) this._ls.set(t, []);
    this._ls.get(t).push(fn);
  }}
  _emit(t, ev) {{
    for (const fn of this._ls.get(t) || []) fn(ev);
  }}
  postMessage(msg) {{
    if (this.url.includes('aot_sh_worker')) {{
      if (msg.fn === 'prepareManaged') {{
        queueMicrotask(() => this._emit('message', {{ data: {{ id: msg.id, result: undefined }} }}));
      }} else if (msg.fn === 'buildManaged') {{
        activeAotBuild = {{ worker: this, id: msg.id, fn: msg.fn }};
      }} else if (msg.fn === 'buildEboot') {{
        queueMicrotask(() => this._emit('message', {{ data: {{ id: msg.id, result: {{ ebootBytes: new ArrayBuffer(8) }} }} }}));
      }}
    }} else if (this.url.includes('worker.js')) {{
      if (msg.fn === 'check') {{
        queueMicrotask(() => this._emit('message', {{ data: {{ id: msg.id, result: {{ ok: true, build: 'Steam build 27089675', cgEntries: [] }} }} }}));
      }} else if (msg.fn === 'scanMetadata') {{
        queueMicrotask(() => this._emit('message', {{ data: {{ id: msg.id, result: {{ engineClassesBytes: new ArrayBuffer(4), engineClassCount: 56 }} }} }}));
      }} else if (msg.fn === 'build') {{
        queueMicrotask(() => this._emit('message', {{ data: {{ id: msg.id, result: {{ summary: {{ texture_pack: {{ textures: 1 }}, cg_jobs: {{ jobs: 1 }} }}, outputs: [], game: [], gameSlices: [], patched: [] }} }} }}));
      }}
    }}
  }}
  terminate() {{ this.terminated = true; }}
}}
globalThis.Worker = MockWorker;

await import({json.dumps(app_url)});
const onChange = listeners.get('dir-input:change');
const onCancel = listeners.get('cancel:click');
assert.ok(onChange && onCancel);

// Build 1: hangs on Assembly-CSharp.dll arrayBuffer().
let rejectDll1;
const dll1Promise = new Promise((_res, rej) => {{ rejectDll1 = rej; }});
byId('dir-input').files = [
  {{ name: 'SH.exe', webkitRelativePath: 'SUPERHOT/SH.exe', size: 4, arrayBuffer: async () => new ArrayBuffer(4) }},
  {{ name: 'globalgamemanagers', webkitRelativePath: 'SUPERHOT/SH_Data/globalgamemanagers', size: 4, arrayBuffer: async () => new ArrayBuffer(4) }},
  {{ name: 'Assembly-CSharp.dll', webkitRelativePath: 'SUPERHOT/SH_Data/Managed/Assembly-CSharp.dll', size: 4, arrayBuffer: () => dll1Promise }},
];
const p1 = onChange();
for (let i = 0; i < 30 && aotWorkers.length === 0; i++) await new Promise((r) => setTimeout(r, 5));
// Cancel Build 1 while DLL 1 is pending.
onCancel();
const build1Workers = aotWorkers.length;

// Build 2 (retry): starts and enters buildManaged on a new AOT worker.
byId('dir-input').files = [
  {{ name: 'SH.exe', webkitRelativePath: 'SUPERHOT/SH.exe', size: 4, arrayBuffer: async () => new ArrayBuffer(4) }},
  {{ name: 'globalgamemanagers', webkitRelativePath: 'SUPERHOT/SH_Data/globalgamemanagers', size: 4, arrayBuffer: async () => new ArrayBuffer(4) }},
  {{ name: 'Assembly-CSharp.dll', webkitRelativePath: 'SUPERHOT/SH_Data/Managed/Assembly-CSharp.dll', size: 4, arrayBuffer: async () => new ArrayBuffer(4) }},
];
const p2 = onChange();
for (let i = 0; i < 40 && !activeAotBuild; i++) await new Promise((r) => setTimeout(r, 5));
assert.ok(activeAotBuild, 'Build 2 did not reach buildManaged');
assert.equal(activeAotBuild.worker.terminated, false);
assert.equal(aotWorkers.length, build1Workers + 1);

// Now Build 1's deferred DLL read rejects! It MUST NOT terminate Build 2's active AOT worker.
rejectDll1(new Error('stale file read error'));
await p1;
await new Promise((r) => setTimeout(r, 20));
assert.equal(activeAotBuild.worker.terminated, false, 'stale cancelled build terminated retry AOT worker');

// Complete Build 2 cleanly (buildManaged -> terminates .NET worker -> buildEboot in fresh worker).
const b2 = new Uint8Array([1]);
activeAotBuild.worker._emit('message', {{
  data: {{
    id: activeAotBuild.id,
    result: {{
      generatedH: b2, cppFiles: new Map([['a.cpp', new Uint8Array([2])]]),
      headersGz: new Uint8Array([3]), sdkGz: new Uint8Array([4]),
      llvmGz: new Uint8Array([5]), vecWasm: new Uint8Array([6]),
      llvmUncomp: {{ size: 1, sha256: '0'.repeat(64) }},
    }},
  }},
}});
await p2;
assert.equal(activeAotBuild.worker.terminated, true, '.NET worker was not terminated before Clang');
assert.equal(aotWorkers.length, build1Workers + 2, 'buildEboot must run in a fresh worker');
console.log('CANCEL_RETRY_OK');
"""
                cscript = root / "check_cancel_retry.mjs"
                cscript.write_text(cancel_script, encoding="utf-8")
                r = subprocess.run([node, str(cscript)], capture_output=True, text=True, check=False)
                self.assertEqual(r.returncode, 0, f"stdout={r.stdout}\nstderr={r.stderr}")
                self.assertEqual(r.stdout.strip(), "CANCEL_RETRY_OK")

            # Tampered file sha256 rejected.
            mpath.write_text(orig, encoding="utf-8")
            sfo_p = base / "param.sfo"
            saved = sfo_p.read_bytes()
            sfo_p.write_bytes(bytes([saved[0] ^ 0xFF]) + saved[1:])
            with self.assertRaisesRegex(ValueError, "sha256"):
                stage_web.validate_base_dir(base, radical_root=RADICAL)
            sfo_p.write_bytes(saved)

    @unittest.skipUnless(shutil.which("node"), "Node is required")
    def test_managed_output_transfers_owned_buffers_and_releases_files(self):
        with tempfile.TemporaryDirectory() as td:
            site = stage_web.assemble_site(Path(td) / "site", radical_root=RADICAL)
            loader = (site / "web/sh_aot_wasm.mjs").as_uri()
            # A small .NET loader fixture with the same owned-array readFile contract as MEMFS.
            root = Path(td)
            (root / "dotnet.js").write_text("export const dotnet = globalThis.dotnet;", encoding="utf-8")
            (root / "package.json").write_text('{"type":"module"}', encoding="utf-8")
            script = r"""
import assert from 'node:assert/strict';
const { loadShAotWasm } = await import(process.argv[1]);
const names = new Set(['generated.h', 'a.cpp', 'b.cpp']);
const reads = new Map();
let previous = null;
const FS = {
  mkdirTree() {}, rmdir() {},
  readdir(path) { return path.endsWith('/out') ? [...names] : []; },
  readFile(path) {
    assert.ok(!names.has(previous));
    previous = path.split('/').pop();
    const bytes = Uint8Array.of(reads.size, 17);
    reads.set(previous, bytes);
    return bytes;
  },
  unlink(path) { assert.ok(names.delete(path.split('/').pop())); },
};
globalThis.dotnet = {
  withModuleConfig() { return this; },
  async create() {
    return {
      Module: { FS },
      getAssemblyExports: async () => ({
        ShAotExports: { RunFullShManagedPipeline: () => 0 },
      }),
    };
  },
};
const app = await loadShAotWasm(process.argv[2]);
const out = app.runPipeline({ managedDlls: [], bclDlls: [], compatSources: [] });
assert.equal(names.size, 0);
assert.equal(out.generatedH, reads.get('generated.h'));
for (const [name, bytes] of out.cppFiles) assert.equal(bytes, reads.get(name));
const transfer = [...reads.values()].map((bytes) => bytes.buffer);
const moved = structuredClone(out, { transfer });
assert.equal(moved.cppFiles.size, 2);
assert.deepEqual([...moved.cppFiles.get('b.cpp')], [2, 17]);
assert.ok(transfer.every((b) => b.byteLength === 0));
"""
            subprocess.run([shutil.which("node"), "--input-type=module", "-e", script, loader, root.as_uri()], check=True)

    @unittest.skipUnless(shutil.which("node"), "Node is required")
    def test_packing_failure_cancels_pending_dll_read_and_respects_machine_limits(self):
        # Exercise web/app.js with a delayed DLL read, failing data worker, low-RAM/low-core devices,
        # and out-of-order concurrent DLL reads. Only the worker/DOM boundary is mocked.
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            stage_web.assemble_site(root / "site", radical_root=RADICAL)
            app = root / "site" / "web" / "app.js"
            with app.open("a", encoding="utf-8") as f:
                f.write("""
export { startFromEntries, ui, readManagedDlls, buildSeq };
loadBase = async () => ({ raw: {}, titleId: 'SPHT00001', build: 'test', radicalSources: '0'.repeat(64), aotToolchain: { sdk_variant: '3d' }, vpkEntries: [] });
callPy = async (fn) => {
  if (fn === 'build') {
    if (globalThis.sequential) assert.equal(globalThis.calls.length, 0);
    throw Error('packing failed');
  }
  if (fn === 'scanMetadata') assert.ok(!globalThis.sequential);
  return { ok: true, build: 'test', cgEntries: [] };
};
""")
            script = r"""
import assert from 'node:assert/strict';
globalThis.assert = assert;
const ids = 'favicon version heading hint status drop drop-label drag-hint save save-label cancel progress log-box log dir-input meter step counter';
globalThis.document = {
  body: { classList: { toggle() {} } },
  querySelectorAll: () => ids.split(' ').map((id) => ({ id, href: '', classList: { toggle() {} }, addEventListener() {} })),
  addEventListener() {},
};
globalThis.window = { showSaveFilePicker() {} };
globalThis.fetch = async () => ({ ok: false });
Object.defineProperty(globalThis, 'navigator', { value: { deviceMemory: 8, hardwareConcurrency: 16 }, configurable: true });
globalThis.calls = [];
let stopped = 0;
globalThis.Worker = class {
  addEventListener(name, fn) { this[name] = fn; }
  postMessage({ id, fn }) {
    calls.push(fn);
    queueMicrotask(() => this.message({ data: { id } }));
  }
  terminate() { stopped++; }
};
const page = await import(process.argv[1]);
const { startFromEntries, ui, readManagedDlls } = page;
let finish, reads = 0;
const delayed = new Promise((resolve) => { finish = resolve; });
const file = { arrayBuffer() { reads++; return delayed; } };
const dllPaths = [
  'SH_Data/Managed/Assembly-CSharp.dll',
  ...Array.from({ length: 9 }, (_, i) => `SH_Data/Managed/${i}.dll`),
];
await startFromEntries('test', ['SH.exe', 'SH_Data/globalgamemanagers', ...dllPaths]
  .map((relPath) => ({ relPath, file })));
assert.equal(ui.state, 'failed');
assert.match(ui.log.at(-1), /^\[\d{2}:\d{2}:\d{2}\] Build failed: packing failed/);
finish(new ArrayBuffer(1));
await new Promise((resolve) => setImmediate(resolve));
assert.equal(reads, 8); // No second batch after failure.
assert.deepEqual(calls, ['prepareManaged']);
assert.equal(stopped, 1);

// Smaller or unknown machines must finish packing before starting .NET.
globalThis.sequential = true;
calls.length = 0;
for (const [memory, cores] of [[2, 2], [4, 16], [8, 4], [undefined, 16]]) {
  navigator.deviceMemory = memory;
  navigator.hardwareConcurrency = cores;
  await startFromEntries('test', ['SH.exe', 'SH_Data/globalgamemanagers', 'SH_Data/Managed/Assembly-CSharp.dll']
    .map((relPath) => ({ relPath, file })));
  assert.equal(ui.state, 'failed');
  assert.match(ui.log.at(-1), /packing failed/);
  assert.deepEqual(calls, []);
}

// Concurrent reads complete out of order. The compiler must get sorted names.
let active = 0, peak = 0;
const names = Array.from({ length: 19 }, (_, i) => `${String(i).padStart(2, '0')}.dll`);
const files = new Map([...names].reverse().map((name) => [`SH_Data/Managed/${name}`, {
  async arrayBuffer() {
    peak = Math.max(peak, ++active);
    await new Promise((resolve) => setTimeout(resolve, 20 - parseInt(name, 10)));
    active--;
    return name;
  },
}]));
const dlls = await readManagedDlls(page.buildSeq, files);
assert.ok(peak > 1 && peak <= 8);
assert.deepEqual(dlls, names.map((n) => [n, n]));
"""
            subprocess.run([shutil.which("node"), "--input-type=module", "-e", script, app.as_uri()], check=True)

    def test_parallel_texture_parts_merge_matches_serial_and_coordinator_refusal_contract(self):
        from unittest.mock import patch
        import subst

        rng = np.random.default_rng(77)
        # 4 synthetic textures across 3 files so 2 workers get disjoint slices.
        fake_records = {}
        inv_textures = []
        for idx, (fname, pid, fmt_name) in enumerate([
            ("level0", 10, "DXT1"),
            ("level1", 20, "DXT5"),
            ("level1", 21, "RGBA8"),
            ("sharedassets0.assets", 30, "A8"),
        ]):
            rgba = rng.integers(0, 256, size=(8, 8, 4), dtype=np.uint8)
            raw = rgba.tobytes()
            sha = hashlib.sha256(raw).digest()
            info_dict = {
                "name": f"tex_{idx}",
                "width": 8,
                "height": 8,
                "texture_format": 1 if fmt_name == "A8" else 4,
                "mip_count": 1,
                "complete_image_size": len(raw),
                "data_kind": subst.INLINE,
                "stream_path": None,
                "data_offset": 0,
                "data_size": len(raw) * (idx + 1),
                "source_sha256": sha,
                "readable": False,
            }
            fmt_id = getattr(subst, fmt_name)
            texels = subst.encode(rgba, fmt_id)
            fake_records[(fname, pid)] = ((fname, pid), info_dict, fmt_name, 8, 8, 1, texels, {"name": f"tex_{idx}"})
            inv_textures.append({
                "file": fname,
                "path_id": pid,
                "info": {
                    "readable": False,
                    "width": 8,
                    "height": 8,
                    "data_size": len(raw) * (idx + 1),
                },
            })

        def fake_build_file(job):
            _data_dir, fname, _only, path_ids, *_rest = job
            return [fake_records[(fname, pid)] for pid in sorted(path_ids)]

        work_plan = {"build": "Synthetic build 1", "textures": inv_textures}
        plan_json = json.dumps(work_plan, separators=(",", ":"))
        splits = builder.split_texture_work(work_plan, 2)
        self.assertEqual(len(splits), 2)
        self.assertEqual(set(splits[0]["files"]) & set(splits[1]["files"]), set())
        self.assertEqual(set(splits[0]["files"]) | set(splits[1]["files"]), {"level0", "level1", "sharedassets0.assets"})

        with tempfile.TemporaryDirectory() as td, patch.object(bvt, "iter_file", side_effect=fake_build_file):
            root = Path(td)
            game = root / "game"
            (game / "SH_Data").mkdir(parents=True)

            serial_out = root / "serial"
            m_ser, sha_ser, stats_ser = builder.build_texture_pack(
                game / "SH_Data", work_plan["build"], work_plan, serial_out,
                log=lambda *_: None, progress=lambda *_: None,
            )

            par_out = root / "parallel"
            for i in range(2):
                paths = builder.prepare_part(
                    game, par_out, i, 2, plan_json, log=lambda *_: None, progress=lambda *_: None,
                )
                self.assertTrue(paths)
            m_par, sha_par, stats_par = builder.merge_parts(
                work_plan["build"], inv_textures, par_out, 2, progress=lambda *_: None,
            )

            self.assertEqual(sha_par, sha_ser)
            self.assertEqual(stats_par["textures"], stats_ser["textures"])
            self.assertEqual(
                (par_out / "data" / subst.DEFAULT_FOLDER / "manifest.bin").read_bytes(),
                (serial_out / "manifest.bin").read_bytes(),
            )
            self.assertEqual(
                (par_out / "data" / subst.DEFAULT_FOLDER / "textures.bin").read_bytes(),
                (serial_out / "textures.bin").read_bytes(),
            )

        # MemoryError during texture decode must propagate (never convert to Refused) so
        # parallel Pyodide helper OOMs fall back to 1-worker serial mode.
        class _FakeTex:
            m_Name = "big_atlas"
            m_Width = 8192
            m_Height = 8192
            m_IsReadable = False

        class _FakeObj:
            path_id = 10
            assets_file = type("_F", (), {"name": "level0"})()
            type = type("_T", (), {"name": "Texture2D"})()

            def read(self):
                return _FakeTex()

        class _FakeEnv:
            objects = [_FakeObj()]

        with patch("UnityPy.load", return_value=_FakeEnv()), \
             patch.object(bvt, "texture_bytes", side_effect=MemoryError("pyodide oom")):
            job = (".", "level0", None, {10}, "", 1024, 512, 1024)
            with self.assertRaises(MemoryError):
                list(bvt.iter_file(job))

        # Non-iterable / duplicate site_build returns a clean structured error (never TypeError).
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            base = root / "base"
            base.mkdir()
            shutil.copy2(REPO / "recovered" / "game-pack.json", base / "game-pack.json")
            for bad_site_build in (123, ["Steam build 27089675", "Steam build 27089675"]):
                res = builder.inspect(root, base / "game-pack.json", bad_site_build)
                self.assertFalse(res["ok"])
                self.assertIn("invalid builds list", res["error"])

        # Verify worker.js propagates coordinator validation refusals without retrying,
        # py_runtime.js ignores post-termination messages, and browser_compile.js passes the same
        # PCH template instantiation flags to both the compile pool and buildVitaEboot.
        worker_js = (REPO / "web" / "worker.js").read_text(encoding="utf-8")
        self.assertIn("if (error instanceof BuildFailure || error?.type === 'Refused') throw error;", worker_js)
        self.assertIn("bufferWorkerReads(py.FS.filesystems.WORKERFS);", worker_js)
        pyrun_js = (RADICAL / "tools/web-builder/py_runtime.js").read_text(encoding="utf-8")
        self.assertIn("if (dead) return;", pyrun_js)
        aot_worker_js = (RADICAL / "tools/web-builder/browser_compile.js").read_text(encoding="utf-8")
        self.assertIn("extraCcFlags = ['-fpch-instantiate-templates']", aot_worker_js)
        self.assertIn("extraFlags: extraCcFlags", aot_worker_js)
        self.assertIn("ARM timings: header", aot_worker_js)
        csproj = (REPO / "tools" / "web-aot" / "ShAotWasm.csproj").read_text(encoding="utf-8")
        self.assertIn("<RunAOTCompilation>true</RunAOTCompilation>", csproj)
        self.assertIn("<WasmStripILAfterAOT>false</WasmStripILAfterAOT>", csproj)
        self.assertIn("<TrimMode>partial</TrimMode>", csproj)


if __name__ == "__main__":
    unittest.main()
