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
        self.assertEqual(vita["env"]["RADICAL_RENDER_SCALE"], "0.75")

        names = [a["name"] for a in doc["assemblies"]]
        self.assertIn("SHCompat", names)
        for dropped in ("Unity.Timeline", "UnityEngine.XR.LegacyInputHelpers", "UnityEngine.SpatialTracking"):
            self.assertNotIn(dropped, names)

        acs = next(a for a in doc["assemblies"] if a["name"] == "Assembly-CSharp")
        for p in ("VitaTunnelsLazy", "VitaInput", "VitaPostFX", "ReflectionPreserve"):
            self.assertIn(p, acs["passes"])
        self.assertLess(acs["passes"].index("VitaPostFX"), acs["passes"].index("ReflectionPreserve"))

        firstpass = next(a for a in doc["assemblies"] if a["name"] == "Assembly-CSharp-firstpass")
        for p in ("VitaPostFX", "ReflectionPreserve"):
            self.assertIn(p, firstpass["passes"])
        self.assertLess(firstpass["passes"].index("VitaPostFX"), firstpass["passes"].index("ReflectionPreserve"))

    def test_vita_postfx_sources_and_cg_invariants(self):
        compat_src = (REPO / "recovered" / "compat" / "VitaPostFX.cs").read_text(encoding="utf-8")
        pass_src = (REPO / "recovered" / "passes" / "VitaPostFX.cs").read_text(encoding="utf-8")

        self.assertIn('Radical.Runtime.Target()', compat_src)
        self.assertIn('"vita"', compat_src)
        self.assertIn("VitaMenuRTWidth = 960", compat_src)
        self.assertIn("VitaMenuRTHeight = 544", compat_src)
        self.assertIn("SUPERHOT_VITA_SHADOW_CASCADES", compat_src)
        self.assertIn("SUPERHOT_VITA_SHADOWS", compat_src)
        self.assertIn("s_ShadowsEnabled = false;", compat_src)
        self.assertIn("ShouldDisableMonitorCapture", compat_src)
        self.assertIn("ShouldSkipSHGUIPrint", compat_src)
        self.assertIn("OnLateUpdate", compat_src)

        self.assertIn("CustomMaterialOnScreen", pass_src)
        self.assertIn("UnityStandardAssets.ImageEffects.PostEffectsBase", pass_src)
        self.assertIn("GlobalShaderValueControl", pass_src)
        self.assertIn("GetMenuRTQuality", pass_src)
        self.assertIn("get_ScaleFactor", pass_src)
        self.assertIn("Utilities.Replays.ReplayRecorder", pass_src)
        self.assertIn("ScreenCaptureToMonitorTexture", pass_src)
        self.assertIn("MonitorScreenController", pass_src)
        self.assertIn("ApplyShadowSettings", pass_src)

    @unittest.skipUnless(IL.is_dir(), "requires a repair build")
    def test_repair_logs_record_vita_passes(self):
        self.assertTrue((IL / "SHCompat.dll").is_file())
        acs_log = (IL.parent / "repair-Assembly-CSharp.log").read_text(encoding="utf-8")
        self.assertIn("VitaTunnelsLazy: guarded TunnelsManager.LoadAllTextFrames()", acs_log)
        self.assertIn("VitaTunnelsLazy: guarded TunnelsManager.GetTexts(string)", acs_log)
        self.assertIn("VitaInput: added InControl.SHVitaInputDevice and wired InputManager.SetupInternal", acs_log)
        self.assertIn("VitaInput: guarded InControlManager.OnEnable customProfile AttachDevice", acs_log)
        self.assertIn("VitaPostFX: guarded SMAA::OnRenderImage()", acs_log)
        self.assertIn("VitaPostFX: guarded Filmic::OnRenderImage()", acs_log)
        self.assertIn("VitaPostFX: guarded Utilities.Replays.ReplayRecorder::OnRenderImage()", acs_log)
        self.assertIn("VitaPostFX: guarded ReplaySetup::ApplyReplaySetup()", acs_log)
        self.assertIn("VitaPostFX: gated ScreenCaptureToMonitorTexture on-demand in Awake/OnEnable", acs_log)
        self.assertIn("VitaPostFX: gated ScreenCaptureToMonitorTexture::OnRenderImage()", acs_log)
        self.assertIn("VitaPostFX: wired MonitorScreenController.UpdateMaterialValues() on-demand monitor capture", acs_log)
        self.assertIn("VitaPostFX: added unchanged-frame deduplication to SHGUI.Print()", acs_log)
        self.assertIn("VitaPostFX: guarded GlobalShaderValueControl.updateSometimes() AA/CA toggles", acs_log)
        self.assertIn("VitaPostFX: guarded GlobalShaderValueControl.GetMenuRTQuality() for 960x544 Vita UI RT", acs_log)
        self.assertIn("VitaPostFX: guarded SHQualitySettings.MenuRTQuality.get_ScaleFactor() for Vita UI scale", acs_log)
        self.assertIn("VitaPostFX: added GlobalShaderValueControl.LateUpdate() UI overlay sync", acs_log)
        self.assertIn("VitaPostFX: wired ApplyShadowSettings() in SettingsInit::Init()", acs_log)
        self.assertIn("VitaPostFX: wired ApplyShadowSettings() in GlobalShaderValueControl::Awake()", acs_log)
        self.assertIn("VitaPostFX: wired ApplyShadowSettings() in SetShadowDistance::Start()", acs_log)
        self.assertIn("VitaPostFX: wired ApplyShadowSettings() in OverrideShadowDistance::Start()", acs_log)
        self.assertIn("ReflectionPreserve: Assembly-CSharp: preserved", acs_log)
        for kept in (
            "AsciiText",
            "VideoPlayer",
            "BlitRenderTexture",
            "CopyToScreenRT",
        ):
            self.assertNotIn(f"VitaPostFX: guarded {kept}", acs_log)

        fp_log = (IL.parent / "repair-Assembly-CSharp-firstpass.log").read_text(encoding="utf-8")
        self.assertIn("VitaPostFX: guarded PostEffectsBase.CheckSupport(bool)", fp_log)
        for disabled in (
            "UnityStandardAssets.ImageEffects.PostEffectsBase::OnEnable()",
            "UnityStandardAssets.ImageEffects.Antialiasing::OnRenderImage()",
            "UnityStandardAssets.ImageEffects.Bloom::OnRenderImage()",
            "UnityStandardAssets.ImageEffects.BloomHotswitch::OnRenderImage()",
            "UnityStandardAssets.ImageEffects.DepthOfField::OnEnable()",
            "UnityStandardAssets.ImageEffects.DepthOfField::OnRenderImage()",
            "UnityStandardAssets.ImageEffects.Fisheye::OnRenderImage()",
            "UnityStandardAssets.ImageEffects.VignetteAndChromaticAberration::OnRenderImage()",
            "GlowEffect::OnRenderImage()",
            "MotionBlur::OnRenderImage()",
            "SSAOEffect::OnRenderImage()",
        ):
            self.assertIn(f"VitaPostFX: guarded {disabled}", fp_log)
        self.assertIn("VitaPostFX: added Vita no-op culling to CustomMaterialOnScreen", fp_log)
        self.assertNotIn("VitaPostFX: guarded CustomMaterialOnScreen::OnRenderImage()", fp_log)


if __name__ == "__main__":
    unittest.main()
