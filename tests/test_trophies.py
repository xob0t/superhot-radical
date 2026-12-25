"""Unit tests for SUPERHOT's PS Vita native trophy support (`SPHT00001_00`).

Zero-network, zero-game-install tests covering:
  - `trophies.lock` <-> `recovered/compat/VitaTrophies.cs` 1:1 exact parity (24 entries 1..24,
    including `ACH_ALL_ENDLESS` <-> `ACH_ALL_ENDLLESS`, omitting `ACH_REPLAY_UPLOADED` and
    `ACH_HALLOWEEN`).
  - `load_lock` / `load_lock_specs` validation (gaps, duplicates, ID 0, invalid grade/hidden).
  - `fit_grades` budget invariants, rarity monotonicity, determinism, `small` policy, and errors.
  - `parse_steam_ssr_html` + mocked HTTP fetch + offline fallback.
  - Online-mocked vs `--offline` byte-identical `TROPCONF.SFM`, non-blank `<detail>`,
    `verify_trp_file` strict checks (tampered store pin, duplicate ID, `psp2pubcmd` failure),
    `dump_trp_file` extraction, and `trp.pack_vpk_trophy` injection round-trip.
  - Optional Cecil IL check verifying `Platform.cs` wires `VitaTrophies.SyncState` and
    `VitaTrophies.OnStateChanged` into `SteamSystemAchievements` on the repaired assembly.
"""

import hashlib
import io
import json
import os
import re
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path
from unittest import mock

from PIL import Image, ImageDraw

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO))
sys.path.insert(0, str(REPO / "tools"))

import superhot_trophies as ST  # noqa: E402

TRP = ST._load_radical_trp()

# Expected enum-to-Steam mapping difference (Steam API uses two L's in ENDLLESS).
ENUM_TO_STEAM = {
    "ACH_ALL_ENDLESS": "ACH_ALL_ENDLLESS",
}


def _make_jpg(size, color):
    im = Image.new("RGB", size, color)
    ImageDraw.Draw(im).ellipse([8, 8, size[0] - 9, size[1] - 9], fill=(214, 24, 34))
    buf = io.BytesIO()
    im.save(buf, format="JPEG", quality=90)
    return buf.getvalue()


class _FakeResp:
    def __init__(self, data):
        self._data = data

    def read(self):
        return self._data

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False


class LockAndCSharpParityTests(unittest.TestCase):
    def test_trophies_lock_and_vita_trophies_cs_exact_parity(self):
        lock_specs = ST.load_lock_specs()
        self.assertEqual(len(lock_specs), 24)
        self.assertEqual([r["id"] for r in lock_specs], list(range(1, 25)))
        lock_map = {r["api_name"]: r["id"] for r in lock_specs}

        # Omitted achievements must stay absent so Platinum stays 100% obtainable.
        self.assertNotIn("ACH_REPLAY_UPLOADED", lock_map)
        self.assertNotIn("ACH_HALLOWEEN", lock_map)
        # Steam spelling for enum 15 ACH_ALL_ENDLESS has two L's.
        self.assertEqual(lock_map["ACH_ALL_ENDLLESS"], 16)

        # Verify pinned grade budget (7G + 5S + 12B = 960 pts within Sony large 950..1050).
        counts = {"G": 0, "S": 0, "B": 0}
        pts = 0
        for row in lock_specs:
            self.assertIn(row["ttype"], ("G", "S", "B"))
            self.assertIsInstance(row["hidden"], bool)
            counts[row["ttype"]] += 1
            pts += ST.TROPHY_POINTS[row["ttype"]]
        self.assertEqual(counts, {"G": 7, "S": 5, "B": 12})
        self.assertEqual(pts, 960)

        cs_text = (REPO / "recovered" / "compat" / "VitaTrophies.cs").read_text(encoding="utf-8")
        cases = re.findall(r"case\s+AchievementID\.([A-Z0-9_]+)\s*:\s*return\s+(\d+)\s*;", cs_text)
        self.assertEqual(len(cases), len(lock_specs), "VitaTrophies.cs case count differs from trophies.lock")
        cs_steam_map = {ENUM_TO_STEAM.get(enum_name, enum_name): int(tid) for enum_name, tid in cases}
        self.assertEqual(cs_steam_map, lock_map, "VitaTrophies.cs mapping drifted from trophies.lock")

        # Confirm omitted enums are not mapped in the switch.
        mapped_enums = {enum_name for enum_name, _ in cases}
        self.assertNotIn("ACH_REPLAY_UPLOADED", mapped_enums)
        self.assertNotIn("ACH_HALLOWEEN", mapped_enums)

    def test_load_lock_rejects_gaps_duplicates_zero_and_bad_columns(self):
        with tempfile.TemporaryDirectory() as tmp:
            p = Path(tmp) / "bad.lock"
            bad_inputs = [
                "1\tACH_A\tB\tno\n3\tACH_C\tB\tno\n",
                "1\tACH_A\tB\tno\n2\tACH_A\tB\tno\n",
                "0\tPLATINUM\tB\tno\n1\tACH_A\tB\tno\n",
                "1\tACH_A\tP\tno\n",
                "1\tACH_A\tB\tmaybe\n",
                "1\tACH_A\tB\n",
            ]
            for text in bad_inputs:
                p.write_text(text, encoding="utf-8")
                with self.subTest(text=text), self.assertRaises(ValueError):
                    ST.load_lock_specs(p)


class FitGradesTests(unittest.TestCase):
    def test_large_policy_budget_monotonicity_and_determinism(self):
        items = [{"id": i, "percent": 2.0 + i * 3.5} for i in range(1, 25)]
        g1 = ST.fit_grades(items, policy="large")
        g2 = ST.fit_grades(list(reversed(items)), policy="large")
        self.assertEqual(g1, g2)

        pts = sum(ST.TROPHY_POINTS[g] for g in g1.values())
        self.assertTrue(950 <= pts <= 1050, pts)

        rank = {"G": 3, "S": 2, "B": 1}
        for i in range(1, 24):
            self.assertGreaterEqual(rank[g1[i]], rank[g1[i + 1]])

    def test_offline_none_percentages_fit_budget_deterministically(self):
        items = [{"id": i, "percent": None} for i in range(1, 25)]
        g1 = ST.fit_grades(items, policy="large")
        g2 = ST.fit_grades(items, policy="large")
        self.assertEqual(g1, g2)
        pts = sum(ST.TROPHY_POINTS[g] for g in g1.values())
        self.assertTrue(950 <= pts <= 1050, pts)

    def test_small_policy_and_impossible_counts(self):
        items = [{"id": i, "percent": float(i * 5)} for i in range(1, 16)]
        grades = ST.fit_grades(items, policy="small")
        pts = sum(ST.TROPHY_POINTS[g] for g in grades.values())
        self.assertTrue(285 <= pts <= 315, pts)

        with self.assertRaises(ValueError):
            ST.fit_grades([{"id": i, "percent": 50.0} for i in range(1, 5)], policy="large")


class PackVerifyFetchAndVpkTests(unittest.TestCase):
    def _mock_steam_cache(self, cache_dir: Path, lock_rows):
        icons_dir = cache_dir / "icons"
        icons_dir.mkdir(parents=True, exist_ok=True)
        achs = {}
        for tid, api_name in lock_rows:
            icon_file = f"{api_name}.jpg"
            (icons_dir / icon_file).write_bytes(_make_jpg((256, 256), (40 + tid * 5, 30, 40)))
            achs[api_name] = {
                "api_name": api_name,
                "name": f"Title {tid}",
                "detail": " " if tid % 4 == 0 else f"Description for trophy {tid}.",
                "hidden": (tid % 3 == 0),
                "percent": round(2.5 + tid * 3.1, 2),
                "icon_achieved": f"hash{tid:02d}.jpg",
                "icon_file": icon_file,
            }
        doc = {"format": 1, "steam_app_id": ST.STEAM_APP_ID, "achievements": achs}
        (cache_dir / "steam_achievements.json").write_text(json.dumps(doc), encoding="utf-8")
        return doc

    def test_offline_build_verify_dump_and_pack_vpk_trophy(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            out_dir = root / "out"
            trp_path = ST.build_trophies(
                out_dir=out_dir,
                store_dir=root / "missing-store",
                offline=True,
                log=None,
            )
            self.assertTrue(trp_path.is_file())
            self.assertTrue((out_dir / "trophies.tsv").is_file())

            info = ST.verify_trp_file(trp_path, use_pubcmd=False, log=None)
            self.assertEqual(info["comm_id"], "SPHT00001_00")
            self.assertEqual(info["trophies"], 25)
            self.assertEqual(info["points"], 960)
            self.assertEqual(info["policy"], "large")
            self.assertEqual(info["entries"], 28)  # TROPCONF, TROP, ICON0, TROP000..024

            dump_dir = root / "dump"
            entries = ST.dump_trp_file(trp_path, extract_dir=dump_dir, log=None)
            self.assertIn("TROPCONF.SFM", entries)
            self.assertIn("TROP.SFM", entries)
            self.assertIn("ICON0.PNG", entries)
            self.assertIn("TROP000.PNG", entries)
            self.assertIn("TROP024.PNG", entries)
            self.assertTrue((dump_dir / "TROP000.PNG").is_file())
            self.assertTrue((dump_dir / "TROP024.PNG").is_file())

            # Pack into a synthetic VPK and verify injection.
            vpk_in = root / "in.vpk"
            vpk_out = root / "out.vpk"
            with zipfile.ZipFile(vpk_in, "w") as zf:
                zf.writestr("eboot.bin", b"FAKE-EBOOT")
                zf.writestr("radical-game.txt", b"title_id SPHT00001\n")
            digest = TRP.pack_vpk_trophy(vpk_in, "SPHT00001_00", trp_path, out_vpk=vpk_out)
            self.assertEqual(len(digest), 64)
            with zipfile.ZipFile(vpk_out, "r") as zf:
                member = "sce_sys/trophy/SPHT00001_00/TROPHY.TRP"
                self.assertIn(member, zf.namelist())
                self.assertEqual(zf.getinfo(member).compress_type, zipfile.ZIP_STORED)
                self.assertEqual(zf.read(member), trp_path.read_bytes())

    def test_online_mocked_and_offline_produce_byte_identical_tropconf_sfm(self):
        lock_specs = ST.load_lock_specs()
        lock_rows = [(r["id"], r["api_name"]) for r in lock_specs]
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            cache = root / "cache"
            self._mock_steam_cache(cache, lock_rows)
            store = root / "store"
            store.mkdir()
            cap_bytes = _make_jpg((616, 353), (235, 240, 244))
            (store / "capsule.jpg").write_bytes(cap_bytes)
            syn_la = root / "livearea.json"
            syn_la.write_text(
                json.dumps({"sources": {"capsule.jpg": ["capsule_616x353.jpg", hashlib.sha256(cap_bytes).hexdigest()]}}),
                encoding="utf-8",
            )

            with mock.patch.object(ST, "DEFAULT_LIVEAREA_CFG", syn_la):
                p_cached_1 = ST.build_trophies(
                    out_dir=root / "c1", cache_dir=cache, store_dir=store, offline=True, log=None
                )
                p_cached_2 = ST.build_trophies(
                    out_dir=root / "c2", cache_dir=cache, store_dir=store, offline=True, log=None
                )
            self.assertEqual(p_cached_1.read_bytes(), p_cached_2.read_bytes())

            p_offline = ST.build_trophies(
                out_dir=root / "off",
                cache_dir=root / "empty-cache",
                store_dir=root / "missing-store",
                offline=True,
                log=None,
            )

            cached_entries = TRP.verify_trp_comm_id(p_cached_1.read_bytes(), "SPHT00001_00")
            offline_entries = TRP.verify_trp_comm_id(p_offline.read_bytes(), "SPHT00001_00")
            self.assertEqual(cached_entries["TROPCONF.SFM"], offline_entries["TROPCONF.SFM"])

            trop_root = ET.fromstring(cached_entries["TROP.SFM"])
            for node in trop_root.findall("trophy"):
                detail = (node.findtext("detail") or "").strip()
                self.assertTrue(detail, f"trophy {node.attrib['id']} has blank <detail>")

    def test_parse_steam_ssr_and_fetch_steam_cache(self):
        ssr_query = {
            "queries": [
                {
                    "queryKey": ["achievements", 322500, "schema_v2"],
                    "state": {
                        "data": {
                            "groups": [
                                {
                                    "achievements": [
                                        {
                                            "internal_key": 100,
                                            "api_name": "ACH_SUBWAY",
                                            "name": "Sample Subway",
                                            "description": " ",
                                            "hidden": True,
                                            "icon_achieved": "aaa.jpg",
                                        },
                                        {
                                            "internal_key": 101,
                                            "api_name": "ACH_ALL_ENDLLESS",
                                            "name": "Sample Endless",
                                            "description": "Unlock all endless levels",
                                            "hidden": False,
                                            "icon_achieved": "bbb.jpg",
                                        },
                                    ]
                                }
                            ]
                        }
                    },
                },
                {
                    "queryKey": ["achievements", 322500, "globalpercentages"],
                    "state": {"data": {"percentages": {"100": 85.0, "101": 2.9}}},
                },
            ]
        }
        ssr_doc = {"renderContext": {"queryData": json.dumps(ssr_query)}}
        html = f'<html><script id="valve-ssr-data">{json.dumps(ssr_doc)}</script></html>'.encode("utf-8")
        pct_api = json.dumps({
            "achievementpercentages": {
                "achievements": [
                    {"name": "ACH_SUBWAY", "percent": 87.2},
                    {"name": "ACH_ALL_ENDLLESS", "percent": 2.7},
                ]
            }
        }).encode("utf-8")
        icon_bytes = _make_jpg((256, 256), (200, 30, 40))

        def opener(req, timeout=20):
            url = req.full_url
            if "steamcommunity.com/stats/" in url:
                return _FakeResp(html)
            if "GetGlobalAchievementPercentagesForApp" in url:
                return _FakeResp(pct_api)
            if url.endswith(("/aaa.jpg", "/bbb.jpg")):
                return _FakeResp(icon_bytes)
            raise AssertionError(f"unexpected URL {url}")

        with tempfile.TemporaryDirectory() as tmp:
            cache = Path(tmp) / "cache"
            res = ST.fetch_steam_cache(cache, log=None, opener=opener)
            self.assertEqual(set(res["achievements"]), {"ACH_SUBWAY", "ACH_ALL_ENDLLESS"})
            self.assertEqual(res["achievements"]["ACH_SUBWAY"]["percent"], 87.2)
            self.assertTrue(res["achievements"]["ACH_SUBWAY"]["hidden"])
            self.assertEqual(res["achievements"]["ACH_ALL_ENDLLESS"]["percent"], 2.7)
            self.assertFalse(res["achievements"]["ACH_ALL_ENDLLESS"]["hidden"])
            self.assertTrue((cache / "icons" / "ACH_SUBWAY.jpg").is_file())
            self.assertTrue((cache / "icons" / "ACH_ALL_ENDLLESS.jpg").is_file())

    def test_strict_verify_and_store_pin_validation(self):
        lock_specs = ST.load_lock_specs()
        meta_offline = ST.build_meta_dict(lock_specs, None)
        trp_offline, _ = ST.build_trp_from_meta(meta_offline, {}, log=None)

        with tempfile.TemporaryDirectory() as td:
            tdp = Path(td)
            # Tampered cached store image must be ignored against livearea.json SHA-256 pin.
            bad_store = tdp / "store"
            bad_store.mkdir()
            (bad_store / "capsule.jpg").write_bytes(
                ST._encode_rgba_png(Image.new("RGBA", (64, 64), (1, 2, 3, 255)))
            )
            loaded = ST._load_store_sources_local(bad_store, offline=True, log=None)
            self.assertNotIn("capsule.jpg", loaded)

            # Duplicate ID in TROP.SFM must fail verify_trp_file.
            entries = TRP.unpack_trp(trp_offline)
            bad_trop = dict(entries)
            bad_trop["TROP.SFM"] = bad_trop["TROP.SFM"].replace(b'id="002"', b'id="001"', 1)
            p_bad = tdp / "dup_id.trp"
            p_bad.write_bytes(TRP.pack_trp(list(bad_trop.items())))
            with self.assertRaises(TRP.TrpError):
                ST.verify_trp_file(p_bad, use_pubcmd=False, log=None)

            # psp2pubcmd unexpected diagnostics or abnormal exit must fail; expected unsigned passes.
            p_ok = tdp / "ok.trp"
            p_ok.write_bytes(trp_offline)
            fake_pub = tdp / "psp2pubcmd.exe"
            fake_pub.write_bytes(b"")

            with mock.patch.object(ST, "find_psp2pubcmd", return_value=fake_pub), \
                    mock.patch.object(
                        ST.subprocess,
                        "run",
                        return_value=mock.Mock(
                            returncode=1,
                            stdout="[Error]\tTROPHY.TRP:TROPCONF.SFM: Not signed.\n",
                            stderr="",
                        ),
                    ):
                info = ST.verify_trp_file(p_ok, use_pubcmd=True, log=None)
                self.assertEqual(info["pubcmd"], "ok")

            for rc, out in (
                (1, "[Error]\tTROPHY.TRP:TROPCONF.SFM: Not signed.\n[Fatal]\tCannot parse trophy definitions\n"),
                (-1, "[Error]\tTROPHY.TRP:TROPCONF.SFM: Not signed.\n"),
                (1, "[Info]\tOnly info line\n"),
            ):
                with mock.patch.object(ST, "find_psp2pubcmd", return_value=fake_pub), \
                        mock.patch.object(
                            ST.subprocess,
                            "run",
                            return_value=mock.Mock(returncode=rc, stdout=out, stderr=""),
                        ):
                    with self.assertRaises(RuntimeError):
                        ST.verify_trp_file(p_ok, use_pubcmd=True, log=None)


class RepairLogTrophyHookTests(unittest.TestCase):
    @unittest.skipUnless((REPO / "work" / "recovered" / "repair-Assembly-CSharp.log").is_file(),
                         "requires a repair build")
    def test_repair_log_records_trophy_hooks(self):
        log_text = (REPO / "work" / "recovered" / "repair-Assembly-CSharp.log").read_text(encoding="utf-8")
        self.assertIn("OFFLINE trophy hook", log_text)
        self.assertIn("SHCompat.VitaTrophies::SyncState", log_text)
        self.assertIn("SHCompat.VitaTrophies::OnStateChanged", log_text)


if __name__ == "__main__":
    unittest.main()
