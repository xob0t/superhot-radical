"""Unit tests for SUPERHOT's PS Vita LiveArea recipe (`recovered/livearea.json`),
generator (`tools/superhot_livearea.py`), and `scripts/vita/build.py` integration.

Uses synthetic in-memory images and mock HTTP responses: no network access or game install is needed.
"""

import hashlib
import importlib.util
import io
import json
import shutil
import struct
import sys
import tempfile
import unittest
import urllib.error
import zipfile
from pathlib import Path
from unittest.mock import MagicMock, patch

from PIL import Image, ImageDraw

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO))
sys.path.insert(0, str(REPO / "tools"))

import port  # noqa: E402
import superhot_livearea as LA  # noqa: E402


def _load_vita_build():
    spec = importlib.util.spec_from_file_location("superhot_vita_build_la", REPO / "scripts" / "vita" / "build.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


VITA_BUILD = _load_vita_build()


def _make_jpeg_bytes(size, base_rgb):
    w, h = size
    im = Image.new("RGB", (w, h), base_rgb)
    draw = ImageDraw.Draw(im)
    for i in range(0, w, max(1, w // 12)):
        draw.rectangle([i, 0, min(w - 1, i + w // 24), h - 1], fill=(220, 232, 238))
    draw.polygon(
        [(w // 2, h // 6), (w // 2 + w // 8, h // 2), (w // 2, (5 * h) // 6), (w // 2 - w // 8, h // 2)],
        fill=(215, 32, 36),
    )
    buf = io.BytesIO()
    im.save(buf, format="JPEG", quality=92)
    return buf.getvalue()


def _make_logo_png_bytes(size=(1280, 720)):
    im = Image.new("RGBA", size, (0, 0, 0, 0))
    draw = ImageDraw.Draw(im)
    draw.rectangle([100, 260, size[0] - 100, 460], fill=(255, 255, 255, 255))
    buf = io.BytesIO()
    im.save(buf, format="PNG")
    return buf.getvalue()


def _make_sfo(entries):
    keys = bytearray()
    datas = bytearray()
    index = bytearray()
    for key, val in entries:
        k_off = len(keys)
        keys += key.encode("ascii") + b"\x00"
        raw = val.encode("utf-8") + b"\x00"
        max_len = (len(raw) + 3) & ~3
        d_off = len(datas)
        datas += raw.ljust(max_len, b"\x00")
        index += struct.pack("<HHIII", k_off, 0x0204, len(raw), max_len, d_off)
    while len(keys) & 3:
        keys += b"\x00"
    key_off = 20 + len(index)
    data_off = key_off + len(keys)
    head = struct.pack("<4sIIII", b"\x00PSF", 0x00000101, key_off, data_off, len(entries))
    return bytes(head + index + keys + datas)


def _read_sfo_strings(data):
    _magic, _ver, key_off, data_off, count = struct.unpack_from("<4sIIII", data, 0)
    out = {}
    for i in range(count):
        koff, fmt, dlen, _dmax, doff = struct.unpack_from("<HHIII", data, 20 + i * 16)
        kend = data.index(b"\x00", key_off + koff)
        key = data[key_off + koff:kend].decode("ascii")
        if fmt == 0x0204:
            out[key] = data[data_off + doff:data_off + doff + dlen].rstrip(b"\x00").decode("utf-8")
    return out


class _FakeResponse:
    def __init__(self, payload):
        self._payload = payload

    def read(self):
        return self._payload

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False


class LiveAreaConfigTests(unittest.TestCase):
    def test_shipped_config_is_valid(self):
        cfg = LA.load_config(LA.DEFAULT_CONFIG)
        self.assertEqual(cfg["steam_app_id"], 322500)
        self.assertGreaterEqual(cfg["kmeans"], 1)
        self.assertEqual(set(cfg["sources"]), {"capsule.jpg", "hero.jpg", "logo_2x.png"})
        self.assertEqual(set(cfg["images"]), set(LA.REQUIRED_IMAGES))
        for _local, (remote, sha) in cfg["sources"].items():
            self.assertRegex(sha, r"^[0-9a-f]{64}$")
            self.assertTrue(remote)
        self.assertEqual(cfg["images"]["icon0.png"]["source"], "hero.jpg")
        self.assertEqual(len(cfg["images"]["icon0.png"]["crop"]), 4)
        self.assertEqual(cfg["images"]["bg0.png"]["source"], "hero.jpg")
        self.assertEqual(cfg["images"]["startup.png"]["source"], "logo_2x.png")
        self.assertAlmostEqual(cfg["images"]["startup.png"]["logo"], 0.92)
        self.assertEqual(cfg["images"]["pic0.png"]["source"], "capsule.jpg")

    def test_config_rejects_bad_entries(self):
        base = json.loads(LA.DEFAULT_CONFIG.read_text(encoding="utf-8"))
        tmp = Path(tempfile.mkdtemp(prefix="sh-la-cfg-"))
        self.addCleanup(shutil.rmtree, tmp, ignore_errors=True)

        def write_and_load(doc):
            p = tmp / "livearea.json"
            p.write_text(json.dumps(doc), encoding="utf-8")
            return LA.load_config(p)

        bad_cases = [
            {"steam_app_id": "322500"},
            {"steam_app_id": 0},
            {"kmeans": -1},
            {"sources": {"hero.jpg": ["library_hero.jpg", "not-hex"]}},
            {"sources": {"../escape.jpg": ["x.jpg", "a" * 64]}},
            {"images": {"icon0.png": {"source": "missing.jpg"}}},
            {"images": {**base["images"], "startup.png": {"source": "logo_2x.png", "logo": 0.9, "crop": [0, 0, 10, 10]}}},
            {"images": {**base["images"], "startup.png": {"source": "logo_2x.png", "logo": 1.5}}},
            {"images": {**base["images"], "icon0.png": {"source": "hero.jpg", "crop": [100, 0, 50, 50]}}},
        ]
        for patch_doc in bad_cases:
            doc = dict(base)
            doc.update(patch_doc)
            with self.subTest(patch=patch_doc), self.assertRaises(ValueError):
                write_and_load(doc)


class LiveAreaComposeAndFetchTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="sh-la-test-"))
        self.addCleanup(shutil.rmtree, self.tmp, ignore_errors=True)
        self.livearea = LA._load_radical_livearea()
        self.synth_bytes = {
            "capsule.jpg": _make_jpeg_bytes((616, 353), (235, 240, 244)),
            "hero.jpg": _make_jpeg_bytes((1920, 620), (230, 238, 244)),
            "logo_2x.png": _make_logo_png_bytes((1280, 720)),
        }
        base = json.loads(LA.DEFAULT_CONFIG.read_text(encoding="utf-8"))
        for local_name, payload in self.synth_bytes.items():
            remote_name = base["sources"][local_name][0]
            base["sources"][local_name] = [remote_name, hashlib.sha256(payload).hexdigest()]
        self.cfg_path = self.tmp / "livearea.json"
        self.cfg_path.write_text(json.dumps(base), encoding="utf-8")
        self.cfg = LA.load_config(self.cfg_path)

    def test_sizes_formats_palette_constraints_and_determinism(self):
        files_a = LA.make_livearea_files(self.synth_bytes, self.cfg, log=None)
        files_b = LA.make_livearea_files(self.synth_bytes, self.cfg, log=None)

        self.assertEqual(set(files_a), {"icon0.png", "bg0.png", "startup.png", "pic0.png", "template.xml"})
        for name in sorted(files_a):
            self.assertEqual(files_a[name], files_b[name], f"{name} output is not deterministic")

        expected = {
            "icon0.png": ((128, 128), False),
            "bg0.png": ((840, 500), False),
            "startup.png": ((280, 158), True),
            "pic0.png": ((960, 544), False),
        }
        for name, (size, want_trns) in expected.items():
            info = self.livearea.inspect_png(files_a[name])
            self.assertEqual((info["width"], info["height"]), size, name)
            self.assertEqual(info["color_type"], 3, name)
            self.assertEqual(info["bit_depth"], 8, name)
            self.assertEqual(info["interlace"], 0, name)
            self.assertEqual(info["has_trns"], want_trns, name)
            with Image.open(io.BytesIO(files_a[name])) as im:
                self.assertEqual(im.mode, "P", name)
                self.assertEqual(im.size, size, name)

        self.assertEqual(files_a["template.xml"], self.livearea.TEMPLATE_XML.encode("utf-8"))
        vpk_map = {self.livearea.FLAT_LIVEAREA_MAP[k]: v for k, v in files_a.items()}
        self.assertEqual(len(self.livearea.validate_livearea(vpk_map)), 5)

    def test_crop_out_of_bounds_and_empty_logo_fail_closed(self):
        bad_cfg = LA.load_config(self.cfg_path)
        bad_cfg["images"]["icon0.png"]["crop"] = (0, 0, 2500, 620)
        with self.assertRaises(ValueError):
            LA.make_livearea_files(self.synth_bytes, bad_cfg, log=None)

        blank_logo = io.BytesIO()
        Image.new("RGBA", (128, 64), (0, 0, 0, 0)).save(blank_logo, format="PNG")
        bad_sources = dict(self.synth_bytes, **{"logo_2x.png": blank_logo.getvalue()})
        with self.assertRaises(ValueError):
            LA.make_livearea_files(bad_sources, self.cfg, log=None)

    def test_fetch_sources_verifies_hashes_caches_and_falls_back(self):
        remote_to_bytes = {self.cfg["sources"][k][0]: v for k, v in self.synth_bytes.items()}
        seen_urls = []

        def fake_opener(req, timeout=20):
            url = req.full_url
            seen_urls.append(url)
            if "cdn.akamai.steamstatic.com" in url and url.endswith("/library_hero.jpg"):
                raise urllib.error.URLError("simulated primary outage")
            fname = url.rsplit("/", 1)[-1]
            return _FakeResponse(remote_to_bytes[fname])

        cache_dir = self.tmp / "store"
        paths = LA.fetch_sources(self.cfg, cache_dir, log=None, opener=fake_opener)
        self.assertEqual(set(paths), set(self.synth_bytes))
        self.assertEqual(len(seen_urls), 4)  # 3 downloads + 1 fallback retry

        seen_urls.clear()
        LA.fetch_sources(self.cfg, cache_dir, log=None, opener=fake_opener)
        self.assertEqual(seen_urls, [])

        (cache_dir / "capsule.jpg").write_bytes(b"corrupt")
        LA.fetch_sources(self.cfg, cache_dir, log=None, opener=fake_opener)
        self.assertEqual(len(seen_urls), 1)
        self.assertEqual((cache_dir / "capsule.jpg").read_bytes(), self.synth_bytes["capsule.jpg"])

        with self.assertRaises(LA.StoreImageError) as ctx:
            LA.fetch_sources(
                self.cfg,
                self.tmp / "bad-store",
                log=None,
                opener=lambda req, timeout=20: _FakeResponse(b"wrong-content"),
            )
        self.assertTrue(ctx.exception.changed)

    def test_write_dir_refuses_non_livearea_destination(self):
        files = {
            "icon0.png": b"a",
            "bg0.png": b"b",
            "startup.png": b"c",
            "pic0.png": b"d",
            "template.xml": b"e",
        }
        dst = self.tmp / "existing"
        dst.mkdir()
        sentinel = dst / "important-artifact.bin"
        sentinel.write_bytes(b"keep-me")
        with self.assertRaises(ValueError):
            LA._write_dir_atomically(dst, files)
        self.assertEqual(sentinel.read_bytes(), b"keep-me")

        clean_dst = self.tmp / "clean-livearea"
        LA._write_dir_atomically(clean_dst, files)
        LA._write_dir_atomically(clean_dst, files)
        self.assertEqual((clean_dst / "icon0.png").read_bytes(), b"a")

    def test_build_and_pack_vpk_preserves_param_sfo_and_validates_sce_sys(self):
        remote_to_bytes = {self.cfg["sources"][k][0]: v for k, v in self.synth_bytes.items()}
        opener = lambda req, timeout=20: _FakeResponse(remote_to_bytes[req.full_url.rsplit("/", 1)[-1]])

        out_dir = self.tmp / "livearea"
        LA.build_livearea(
            out_dir=out_dir,
            config_path=self.cfg_path,
            store_dir=self.tmp / "store",
            log=None,
            opener=opener,
        )

        vpk_in = self.tmp / "in.vpk"
        vpk_out = self.tmp / "out.vpk"
        sfo_bytes = _make_sfo([("TITLE_ID", "SPHT00001"), ("TITLE", "SUPERHOT"), ("STITLE", "SUPERHOT")])
        with zipfile.ZipFile(vpk_in, "w") as zf:
            zf.writestr("eboot.bin", b"FAKE-EBOOT")
            zf.writestr("sce_sys/param.sfo", sfo_bytes)
            zf.writestr("radical-game.txt", "title_id SPHT00001\ntitle SUPERHOT\nshort_title SUPERHOT\n")

        digests = self.livearea.pack_vpk_livearea(vpk_in, out_dir, out_vpk=vpk_out)
        self.assertEqual(
            set(digests),
            {
                "sce_sys/icon0.png",
                "sce_sys/pic0.png",
                "sce_sys/livearea/contents/bg0.png",
                "sce_sys/livearea/contents/startup.png",
                "sce_sys/livearea/contents/template.xml",
            },
        )
        with zipfile.ZipFile(vpk_out, "r") as zf:
            names = set(zf.namelist())
            self.assertIn("eboot.bin", names)
            self.assertIn("sce_sys/param.sfo", names)
            sfo = _read_sfo_strings(zf.read("sce_sys/param.sfo"))
            self.assertEqual(sfo, {"TITLE_ID": "SPHT00001", "TITLE": "SUPERHOT", "STITLE": "SUPERHOT"})
            extracted = {p: zf.read(p) for p in digests}
            self.assertEqual(len(self.livearea.validate_livearea(extracted)), 5)

        bad_dir = self.tmp / "bad-livearea"
        shutil.copytree(out_dir, bad_dir)
        rgb_buf = io.BytesIO()
        Image.new("RGB", (840, 500), (10, 20, 30)).save(rgb_buf, format="PNG")
        (bad_dir / "bg0.png").write_bytes(rgb_buf.getvalue())
        with self.assertRaisesRegex(ValueError, "color_type"):
            self.livearea.pack_vpk_livearea(vpk_in, bad_dir, out_vpk=self.tmp / "bad1.vpk")

        shutil.rmtree(bad_dir)
        shutil.copytree(out_dir, bad_dir)
        (bad_dir / "icon0.png").write_bytes(
            self.livearea.encode_png(self.livearea.indexed_png(Image.new("RGB", (64, 64), (10, 20, 30))))
        )
        with self.assertRaisesRegex(ValueError, "128x128"):
            self.livearea.pack_vpk_livearea(vpk_in, bad_dir, out_vpk=self.tmp / "bad2.vpk")


class VitaBuildLiveAreaWiringTests(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="sh-vb-la-"))
        self.addCleanup(shutil.rmtree, self.tmp, ignore_errors=True)
        self.engine = self.tmp / "radical"
        (self.engine / "build").mkdir(parents=True)
        self.game = self.tmp / "SUPERHOT"
        self.schemas = self.tmp / "typetrees"
        self.la_dir = self.tmp / "livearea"

    def test_parse_livearea_args(self):
        fwd, no_la, exp = VITA_BUILD.parse_livearea_args(["--no-livearea", "vpk"])
        self.assertEqual(fwd, ["vpk"])
        self.assertTrue(no_la)
        self.assertIsNone(exp)

        fwd, no_la, exp = VITA_BUILD.parse_livearea_args(["--export-livearea"])
        self.assertEqual(fwd, [])
        self.assertFalse(no_la)
        self.assertEqual(exp, "")

        fwd, no_la, exp = VITA_BUILD.parse_livearea_args(["--export-livearea", "out/la", "vpk"])
        self.assertEqual(fwd, ["vpk"])
        self.assertEqual(exp, "out/la")

        fwd, no_la, exp = VITA_BUILD.parse_livearea_args(["--export-livearea=out/eq"])
        self.assertEqual(fwd, [])
        self.assertEqual(exp, "out/eq")

        # Must not consume a stage name as the directory argument.
        fwd, no_la, exp = VITA_BUILD.parse_livearea_args(["--export-livearea", "vpk"])
        self.assertEqual(fwd, ["vpk"])
        self.assertEqual(exp, "")

    def test_want_livearea_matrix(self):
        self.assertTrue(VITA_BUILD.want_livearea([]))
        self.assertTrue(VITA_BUILD.want_livearea(["package", "vpk"]))
        self.assertTrue(VITA_BUILD.want_livearea(["vpk"]))
        self.assertFalse(VITA_BUILD.want_livearea(["recover", "repair", "link", "il2cpp"]))
        self.assertFalse(VITA_BUILD.want_livearea(["package"]))
        self.assertFalse(VITA_BUILD.want_livearea(["vpk"], no_livearea=True))
        self.assertFalse(VITA_BUILD.want_livearea(["--no-livearea", "vpk"]))
        self.assertFalse(VITA_BUILD.want_livearea(["--vita-livearea", "custom", "vpk"]))
        self.assertFalse(VITA_BUILD.want_livearea(["--vita-livearea=custom", "vpk"]))

    def test_build_command_wires_livearea_and_checks_conflicts(self):
        cmd = VITA_BUILD.build_command(
            self.engine, self.game, ["package", "vpk"], schemas=self.schemas, livearea=self.la_dir
        )
        self.assertIn("--vita-livearea", cmd)
        self.assertEqual(cmd[cmd.index("--vita-livearea") + 1], str(self.la_dir))

        cmd_no_vpk = VITA_BUILD.build_command(
            self.engine, self.game, ["package"], schemas=self.schemas, livearea=self.la_dir
        )
        self.assertNotIn("--vita-livearea", cmd_no_vpk)

        cmd_explicit = VITA_BUILD.build_command(
            self.engine, self.game, ["--vita-livearea", "custom/la", "vpk"], schemas=self.schemas, livearea=self.la_dir
        )
        self.assertEqual(cmd_explicit.count("--vita-livearea"), 1)
        self.assertEqual(cmd_explicit[cmd_explicit.index("--vita-livearea") + 1], "custom/la")

        cmd_stripped = VITA_BUILD.build_command(
            self.engine, self.game, ["--no-livearea", "vpk"], schemas=self.schemas
        )
        self.assertNotIn("--no-livearea", cmd_stripped)
        self.assertNotIn("--vita-livearea", cmd_stripped)

        with self.assertRaises(ValueError):
            VITA_BUILD.build_command(
                self.engine, self.game, ["--no-livearea", "--vita-livearea", "custom", "vpk"], schemas=self.schemas
            )
        with self.assertRaises(ValueError):
            VITA_BUILD.build_command(
                self.engine, self.game, ["--no-livearea", "vpk"], schemas=self.schemas, release=True
            )

    def test_main_auto_exports_livearea_for_vpk_and_supports_standalone_export(self):
        fake_locator = MagicMock(wraps=VITA_BUILD.port.locate())
        fake_locator.radical.return_value = self.engine
        fake_locator.game.return_value = self.game
        fake_run = MagicMock(return_value=MagicMock(returncode=0))

        with (
            patch.object(VITA_BUILD.port, "locate", return_value=fake_locator),
            patch.object(VITA_BUILD.port, "installed_game", return_value=self.game),
            patch.object(VITA_BUILD.port, "cecil", return_value=self.tmp / "Mono.Cecil.dll"),
            patch.object(VITA_BUILD, "ensure_schemas", return_value=self.schemas),
            patch.object(VITA_BUILD, "export_livearea", return_value=self.la_dir) as exp_mock,
            patch.object(VITA_BUILD, "export_trophies", return_value=self.tmp / "TROPHY.TRP"),
            patch.object(VITA_BUILD, "subprocess", run=fake_run),
        ):
            rc = VITA_BUILD.main(["--export-livearea", str(self.la_dir)])
            self.assertEqual(rc, 0)
            exp_mock.assert_called_once_with(self.engine, out_dir=self.la_dir.resolve())
            fake_run.assert_not_called()

            exp_mock.reset_mock()
            rc = VITA_BUILD.main(["vpk"])
            self.assertEqual(rc, 0)
            exp_mock.assert_called_once_with(self.engine, out_dir=VITA_BUILD.LIVEAREA_DIR)
            cmd = fake_run.call_args.args[0]
            self.assertIn("--vita-livearea", cmd)
            self.assertEqual(cmd[cmd.index("--vita-livearea") + 1], str(self.la_dir))

            exp_mock.reset_mock()
            fake_run.reset_mock()
            rc = VITA_BUILD.main(["--no-livearea", "vpk"])
            self.assertEqual(rc, 0)
            exp_mock.assert_not_called()
            cmd = fake_run.call_args.args[0]
            self.assertNotIn("--vita-livearea", cmd)
            self.assertNotIn("--no-livearea", cmd)


if __name__ == "__main__":
    unittest.main()
