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
        newest = doc["game"]["builds"][-1]
        self.assertEqual(newest["name"], "Steam build 27089675")
        files = newest["files"]
        for rel, sha in files.items():
            self.assertEqual(len(sha), 64, rel)
            int(sha, 16)
        self.assertIn("SH_Data/Managed/Assembly-CSharp.dll", files)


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
    def _make_open_base_fixture(self, root: Path) -> Path:
        tc_dir = root / "aot-tc"
        tc_dir.mkdir(parents=True)
        pin = stage_web.load_aot_toolchain_pin()
        fake_pin = json.loads(json.dumps(pin))
        for name, spec in fake_pin["artifacts"].items():
            payload = f"synthetic-{name}".encode("ascii")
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
            version="v1.0.0-test",
            repo=fake_repo,
            pin_path=fake_pin_path,
        )
        return base_out

    def test_assemble_site_stage_open_base_and_js_validation(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            site = root / "site"
            stage_web.assemble_site(site, radical_root=RADICAL)
            for rel in (
                "index.html", ".nojekyll", stage_web.SITE_MARKER,
                "web/index.html", "web/app.js", "web/worker.js", "web/aot_sh_worker.js",
                "web/pyrun.js", "web/vpk.js", "web/sh_aot_wasm.mjs", "web/aot-toolchain.json",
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
                aot_worker_url = (site / "web" / "aot_sh_worker.js").as_uri()
                loader_url = (site / "web" / "sh_aot_wasm.mjs").as_uri()
                cg_text = (base / "cg" / "cg-programs.txt").read_text(encoding="utf-8")
                script = f"""
import assert from 'node:assert/strict';
// Provide minimal Worker global so importing aot_sh_worker.js links the real ES module graph
// (catching missing exports such as AotCompilePool vs createBrowserCompilePool).
globalThis.self = {{
  location: {{ href: 'https://example.invalid/web/aot_sh_worker.js' }},
  addEventListener() {{}},
  postMessage() {{}},
}};
import {{ readBaseManifest, parseDeclaredCgPrograms, writeVpk }} from {json.dumps(vpk_url)};
import {{ runBuild }} from {json.dumps(pyrun_url)};
import {{ loadShAotWasm }} from {json.dumps(loader_url)};
await import({json.dumps(aot_worker_url)});

// Verify runBuild passes undefined (not null, which Pyodide 314 turns into JsNull) for only_textures.
let seenOnlyArg = 'UNSET';
const fakePy = {{
  globals: {{
    get(name) {{
      assert.equal(name, 'builder');
      return {{
        build(_gameDir, _baseDir, _outDir, _log, _progress, onlyArg, _qemRunner) {{
          seenOnlyArg = onlyArg;
          return {{ toJs: () => ({{ entries: [], summary: {{}} }}) }};
        }},
      }};
    }},
  }},
}};
runBuild(fakePy, {{ gameDir: '/game', log: () => {{}}, progress: () => {{}}, qemRunner: () => new Uint8Array(0) }});
assert.equal(seenOnlyArg, undefined);

const ok = readBaseManifest({json.dumps(manifest)});
assert.equal(ok.titleId, 'SPHT00001');
assert.equal(ok.aotToolchain.sdk_variant, '3d');
assert.equal(ok.vpkEntries.some(([d]) => d === 'eboot.bin'), false);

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

const fakeZip = {{ addBytes: async () => {{}}, addBlob: async () => {{}}, finish: async () => 0 }};
await assert.rejects(
  () => writeVpk(fakeZip, {{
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

            # Verify app.js checks buildSeq immediately after awaiting entry.file.arrayBuffer()
            # and before terminating workers on stale catch/finally paths.
            app_js = (REPO / "web" / "app.js").read_text(encoding="utf-8")
            self.assertIn("const buf = await entry.file.arrayBuffer();\n      if (seq !== buildSeq) return;", app_js)
            self.assertIn("if (seq === buildSeq) terminateAotWorker();", app_js)
            self.assertIn("} catch (e) {\n    if (seq !== buildSeq) return;\n    terminateAotWorker();", app_js)

            # Behavioral Node regression: cancelled build's rejected deferred arrayBuffer()
            # must NOT terminate an active retry's AOT worker.
            node = shutil.which("node")
            if node:
                app_path = REPO / "web" / "app.js"
                site_dir = root / "cancel-site"
                stage_web.assemble_site(site_dir, radical_root=RADICAL)
                app_url = (site_dir / "web" / "app.js").as_uri()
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
globalThis.fetch = async () => ({{ ok: true, json: async () => ({json.dumps(json.loads(orig))}) }});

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
      activeAotBuild = {{ worker: this, id: msg.id }};
    }} else if (this.url.includes('worker.js')) {{
      if (msg.fn === 'check') {{
        queueMicrotask(() => this._emit('message', {{ data: {{ id: msg.id, result: {{ ok: true, build: 'Steam build 27089675', engineClassCount: 56 }} }} }}));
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
for (let i = 0; i < 20; i++) await new Promise((r) => setTimeout(r, 5));
// Cancel Build 1 while DLL 1 is pending.
onCancel();
assert.equal(aotWorkers.length, 0);

// Build 2 (retry): starts and enters buildEboot on a new AOT worker.
byId('dir-input').files = [
  {{ name: 'SH.exe', webkitRelativePath: 'SUPERHOT/SH.exe', size: 4, arrayBuffer: async () => new ArrayBuffer(4) }},
  {{ name: 'globalgamemanagers', webkitRelativePath: 'SUPERHOT/SH_Data/globalgamemanagers', size: 4, arrayBuffer: async () => new ArrayBuffer(4) }},
  {{ name: 'Assembly-CSharp.dll', webkitRelativePath: 'SUPERHOT/SH_Data/Managed/Assembly-CSharp.dll', size: 4, arrayBuffer: async () => new ArrayBuffer(4) }},
];
const p2 = onChange();
for (let i = 0; i < 20 && !activeAotBuild; i++) await new Promise((r) => setTimeout(r, 5));
assert.equal(aotWorkers.length, 1);
assert.equal(aotWorkers[0].terminated, false);

// Now Build 1's deferred DLL read rejects! It MUST NOT terminate Build 2's active AOT worker.
rejectDll1(new Error('stale file read error'));
await p1;
await new Promise((r) => setTimeout(r, 20));
assert.equal(aotWorkers[0].terminated, false, 'stale cancelled build terminated retry AOT worker');

// Complete Build 2 cleanly so no dangling intervals remain.
activeAotBuild.worker._emit('message', {{ data: {{ id: activeAotBuild.id, result: {{ ebootBytes: new ArrayBuffer(8) }} }} }});
await p2;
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


if __name__ == "__main__":
    unittest.main()
