"""Contract tests for runtime Material, RenderTexture, Texture2D, and HideAndDontSave cleanup."""

from pathlib import Path
import unittest

REPO = Path(__file__).resolve().parents[1]
POSTFX_COMPAT = REPO / "recovered" / "compat" / "VitaPostFX.cs"
POSTFX_PASS = REPO / "recovered" / "passes" / "VitaPostFX.cs"
SCRIPTOPT_COMPAT = REPO / "recovered" / "compat" / "VitaScriptOpt.cs"
IL = REPO / "work" / "recovered" / "il"


def _extract_method(src: str, signature_prefix: str) -> str:
    idx = src.find(signature_prefix)
    if idx < 0:
        raise AssertionError(f"Could not find {signature_prefix!r}")
    brace_start = src.find("{", idx)
    if brace_start < 0:
        raise AssertionError(f"Could not find opening brace for {signature_prefix!r}")
    depth = 0
    for pos in range(brace_start, len(src)):
        ch = src[pos]
        if ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                return src[idx : pos + 1]
    raise AssertionError(f"Unbalanced braces for {signature_prefix!r}")


class VitaRuntimeMaterialAndRTCleanupTests(unittest.TestCase):
    def test_custom_material_on_screen_destroys_hide_and_dont_save_material_on_destroy(self):
        pass_src = POSTFX_PASS.read_text(encoding="utf-8")
        compat_src = POSTFX_COMPAT.read_text(encoding="utf-8")

        fn = _extract_method(pass_src, "static int PatchCustomMaterialOnScreenCleanup(")
        self.assertIn('module.GetType("CustomMaterialOnScreen")', fn)
        self.assertIn('VitaIl.Field(cmos, "material")', fn)
        self.assertIn('"DestroyRuntimeObject"', fn)
        self.assertIn("MethodAttributes.Family | MethodAttributes.Virtual", fn)
        self.assertIn("OpCodes.Stfld, matField", fn)

        destroy_obj = _extract_method(compat_src, "public static void DestroyRuntimeObject(")
        self.assertIn("UnityEngine.Object.DestroyImmediate(obj);", destroy_obj)

    def test_post_effects_base_and_color_correction_curves_cleanup(self):
        pass_src = POSTFX_PASS.read_text(encoding="utf-8")
        compat_src = POSTFX_COMPAT.read_text(encoding="utf-8")

        fn = _extract_method(pass_src, "static int PatchPostEffectsMaterialCleanup(")
        self.assertIn('"__vitaOwnedMaterials"', fn)
        self.assertIn('"CheckShaderAndCreateMaterial"', fn)
        self.assertIn('"CreateMaterial"', fn)
        self.assertIn('"TrackRuntimeMaterial"', fn)
        self.assertIn('"DestroyRuntimeMaterialList"', fn)
        self.assertIn('"UnityStandardAssets.ImageEffects.ColorCorrectionLookup"', fn)
        self.assertIn('"UnityStandardAssets.ImageEffects.ColorCorrectionCurves"', fn)
        for field_name in ('"rgbChannelTex"', '"rgbDepthChannelTex"', '"zCurveTex"'):
            self.assertIn(field_name, fn)

        track_fn = _extract_method(compat_src, "public static object TrackRuntimeMaterial(")
        self.assertIn("object.ReferenceEquals(list[i], mat)", track_fn)
        destroy_list_fn = _extract_method(compat_src, "public static void DestroyRuntimeMaterialList(")
        self.assertIn("UnityEngine.Object.DestroyImmediate(m);", destroy_list_fn)
        self.assertIn("list.Clear();", destroy_list_fn)

    def test_ascii_text_and_camera_dealpha_destroy_hide_and_dont_save_materials(self):
        pass_src = POSTFX_PASS.read_text(encoding="utf-8")
        fn = _extract_method(pass_src, "static int PatchRuntimeMaterialCleanup(")
        self.assertIn('"AsciiText"', fn)
        self.assertIn('"material"', fn)
        self.assertIn('"CameraDeAlpha"', fn)
        self.assertIn('"mat"', fn)
        self.assertIn('"DestroyRuntimeObject"', fn)

    def test_global_shader_value_control_releases_and_destroys_render_textures(self):
        pass_src = POSTFX_PASS.read_text(encoding="utf-8")
        compat_src = POSTFX_COMPAT.read_text(encoding="utf-8")

        gsvc_pass = _extract_method(pass_src, "static int PatchGlobalShaderValueControl(")
        self.assertIn('"ReleaseOldMenuTexture"', gsvc_pass)
        self.assertIn('"OnGlobalShaderValueControlDestroy"', gsvc_pass)

        destroy_rt = _extract_method(compat_src, "public static void DestroyRuntimeRenderTexture(")
        self.assertIn("RenderTexture.active = null;", destroy_rt)
        self.assertIn("rt.Release();", destroy_rt)
        self.assertIn("UnityEngine.Object.DestroyImmediate(rt);", destroy_rt)

        rel_old = _extract_method(compat_src, "public static void ReleaseOldMenuTexture(")
        self.assertIn("VitaDirectOverlay.ClearMenuTextureIfMatches(old);", rel_old)
        self.assertIn("gsvc.MenuTexture = null;", rel_old)
        self.assertIn("DestroyRuntimeRenderTexture(old);", rel_old)

        on_destroy = _extract_method(compat_src, "public static void OnGlobalShaderValueControlDestroy(")
        self.assertIn("VitaDirectOverlay.ClearMenuTextureIfMatches(menuTex);", on_destroy)
        self.assertIn("DestroyRuntimeRenderTexture(menuTex);", on_destroy)
        self.assertIn('Shader.SetGlobalTexture("_GlobalMonitorTexture", null);', on_destroy)
        self.assertIn("DestroyRuntimeRenderTexture(monTex);", on_destroy)
        self.assertIn("GlobalShaderValueControl.Instance = null;", on_destroy)

    def test_scene_unloaded_clears_compat_static_texture_material_and_mesh_caches(self):
        pfx_src = POSTFX_COMPAT.read_text(encoding="utf-8")
        opt_src = SCRIPTOPT_COMPAT.read_text(encoding="utf-8")

        exit_bb = _extract_method(pfx_src, "void ExitDirectBB()")
        self.assertIn("ClearSceneTextureRefs();", exit_bb)

        clear_refs = _extract_method(pfx_src, "internal static void ClearSceneTextureRefs()")
        self.assertIn("s_BoundMenuTex = null;", clear_refs)
        self.assertIn("s_MenuImage.texture = null;", clear_refs)

        pfx_unload = _extract_method(pfx_src, "internal static void OnSceneUnloaded(")
        self.assertIn("VitaDirectOverlay.ClearSceneTextureRefs();", pfx_unload)
        for sym in (
            "s_LastUITargetTex = null;",
            "s_LastAsciiMat = null;",
            "s_LastOverlayCheckMat = null;",
            "s_LastUICam = null;",
            "s_TextCam = null;",
            "s_DirectBBCamera = null;",
        ):
            self.assertIn(sym, pfx_unload)

        opt_unload = _extract_method(opt_src, "static void OnSceneUnloaded(")
        self.assertIn("ClearGlobalShaderCache();", opt_unload)
        self.assertIn("ReleaseFoldedWeaponMeshes();", opt_unload)
        self.assertIn("VitaPostFX.OnSceneUnloaded(unloadedScene);", opt_unload)

        clear_gsvc = _extract_method(opt_src, "static void ClearGlobalShaderCache()")
        self.assertIn("s_LastGlobalCtrl = null;", clear_gsvc)
        self.assertIn("s_LastT10 = null;", clear_gsvc)

        rel_folded = _extract_method(opt_src, "static void ReleaseFoldedWeaponMeshes()")
        self.assertIn("UnityEngine.Object.DestroyImmediate(kv.Value.Folded);", rel_folded)
        self.assertIn("s_FoldedWeaponMeshes.Clear();", rel_folded)

        # Ensure SceneManager.sceneUnloaded is hooked from VitaPostFX lifecycle entry points.
        on_ascii = _extract_method(pfx_src, "public static void OnAsciiMaterialInit()")
        self.assertIn("VitaScriptOpt.EnsureSceneUnloadedHook();", on_ascii)
        on_late = _extract_method(pfx_src, "public static void OnLateUpdate()")
        self.assertIn("VitaScriptOpt.EnsureSceneUnloadedHook();", on_late)

    @unittest.skipUnless(IL.is_dir(), "requires a repair build")
    def test_repair_logs_record_runtime_material_and_rt_cleanup(self):
        fp_log = (IL.parent / "repair-Assembly-CSharp-firstpass.log").read_text(encoding="utf-8")
        acs_log = (IL.parent / "repair-Assembly-CSharp.log").read_text(encoding="utf-8")

        self.assertIn("VitaPostFX: added CustomMaterialOnScreen::OnDestroy() HideAndDontSave Material cleanup", fp_log)
        self.assertIn("VitaPostFX: added PostEffectsBase & ColorCorrectionCurves OnDestroy() HideFlags.DontSave cleanup", fp_log)
        self.assertIn("VitaPostFX: hooked GlobalShaderValueControl.InitMenuTexture() old RenderTexture release", acs_log)
        self.assertIn("VitaPostFX: added GlobalShaderValueControl.OnDestroy() RenderTexture cleanup", acs_log)
        self.assertIn("VitaPostFX: added AsciiText::OnDestroy() HideAndDontSave Material cleanup", acs_log)
        self.assertIn("VitaPostFX: added CameraDeAlpha::OnDestroy() HideAndDontSave Material cleanup", acs_log)


if __name__ == "__main__":
    unittest.main()
