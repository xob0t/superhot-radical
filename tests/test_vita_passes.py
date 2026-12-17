"""Contract checks for PS Vita game-pack config, trimmed assemblies, and Vita passes."""

import json
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
PACK = REPO / "recovered" / "game-pack.json"
WORK = REPO / "work"
IL = WORK / "recovered" / "il"


class VitaPackAndPassTests(unittest.TestCase):
    def test_game_pack_vita_block_and_trimmed_assemblies(self):
        doc = json.loads(PACK.read_text(encoding="utf-8"))
        vita = doc["vita"]
        self.assertEqual(vita["title_id"], "SPHT00001")
        self.assertEqual(vita["title"], "SUPERHOT")
        self.assertEqual(vita["short_title"], "SUPERHOT")
        self.assertEqual(vita["data"], "ux0:radical-data/superhot/Data")
        self.assertEqual(vita["platform"], "WindowsPlayer")
        self.assertIs(vita["physics3d"], True)
        self.assertIs(vita["navmesh"], True)
        self.assertEqual(vita["gc_time_slice_ms"], 3)
        self.assertEqual(vita["env"]["RADICAL_AUDIO_PRELOAD"], "0")
        self.assertEqual(vita["env"]["RADICAL_AUDIO_KEEP_COMPRESSED"], "1")
        self.assertEqual(vita["env"]["RADICAL_VITA_GXM_PREWARM_LPDDR_MIB"], "16")

        names = [a["name"] for a in doc["assemblies"]]
        self.assertIn("SHCompat", names)
        for dropped in ("Unity.Timeline", "UnityEngine.XR.LegacyInputHelpers", "UnityEngine.SpatialTracking"):
            self.assertNotIn(dropped, names)

        acs = next(a for a in doc["assemblies"] if a["name"] == "Assembly-CSharp")
        for p in ("VitaTunnelsLazy", "VitaInput", "ReflectionPreserve"):
            self.assertIn(p, acs["passes"])

    @unittest.skipUnless(IL.is_dir(), "requires a repair build")
    def test_repair_logs_record_vita_passes(self):
        self.assertTrue((IL / "SHCompat.dll").is_file())
        acs_log = (IL.parent / "repair-Assembly-CSharp.log").read_text(encoding="utf-8")
        self.assertIn("VitaTunnelsLazy: guarded TunnelsManager.LoadAllTextFrames()", acs_log)
        self.assertIn("VitaTunnelsLazy: guarded TunnelsManager.GetTexts(string)", acs_log)
        self.assertIn("VitaInput: added InControl.SHVitaInputDevice and wired InputManager.SetupInternal", acs_log)
        self.assertIn("VitaInput: guarded InControlManager.OnEnable customProfile AttachDevice", acs_log)
        self.assertIn("ReflectionPreserve: Assembly-CSharp: preserved", acs_log)


if __name__ == "__main__":
    unittest.main()
