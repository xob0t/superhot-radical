"""Regression tests for PS Vita Dual-Kawase bloom pipeline and SGX543MP4+ Cg shader optimizations."""

import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
CG_DIR = ROOT / "recovered" / "cg"
POSTFX_CS = ROOT / "recovered" / "compat" / "VitaPostFX.cs"


def _strip_comments(text):
    return "\n".join(line.split("//", 1)[0] for line in text.splitlines())


class VitaBloomAndShaderOptTests(unittest.TestCase):
    def test_3d_bloom_uses_5_gxm_scenes_and_branchless_passes(self):
        src = POSTFX_CS.read_text(encoding="utf-8")
        kawase = src.split("void RenderVitaKawase(", 1)[1].split("void RenderPcEquivalent(", 1)[0]

        # Menu mode stays 3-pass dual-scale CRT bloom (pass 2 -> pass 3 -> pass 9).
        menu_part, part_3d = kawase.split("return;", 1)
        self.assertIn("Graphics.Blit(source, m_BloomQ, m_BlurMat, 2);", menu_part)
        self.assertIn("Graphics.Blit(m_BloomQ, m_BloomE, m_BlurMat, 3);", menu_part)
        self.assertIn("Graphics.Blit(source, destination, m_CompositeMat, 9);", menu_part)
        self.assertNotIn("s_SaturationId", kawase, "branchless split passes need no _Saturation uniform")

        # 3D mode runs 5 post-FX GXM scenes (down0-3d pass 1 -> down1 pass 4 -> down2 pass 4 ->
        # up1 pass 4 -> composite pass 12 reading 120x68 m_BloomE directly; up2 eliminated).
        blits_3d = re.findall(r"Graphics\.Blit\([^;]+\);", part_3d)
        self.assertEqual(len(blits_3d), 5, f"expected 5 3D bloom blits, got {blits_3d}")
        self.assertIn("Graphics.Blit(source, m_BloomQ, m_BlurMat, 1);", part_3d)
        self.assertIn("Graphics.Blit(m_BloomQ, m_BloomE, m_BlurMat, 4);", part_3d)
        self.assertIn("Graphics.Blit(m_BloomE, m_BloomS, m_BlurMat, 4);", part_3d)
        self.assertIn("Graphics.Blit(m_BloomS, m_BloomE, m_BlurMat, 4);", part_3d)
        self.assertNotIn("Graphics.Blit(m_BloomE, m_BloomQ", part_3d, "redundant 240x136 up2 pass must stay eliminated")
        self.assertIn("m_CompositeMat.SetTexture(s_LowRezId, m_BloomE);", part_3d)
        self.assertIn("Graphics.Blit(source, destination, m_CompositeMat, 12);", part_3d)

        # Both down0 shaders are 100% branchless (no dynamic _Saturation branch).
        for name in ("vita-bloom-down0-3d.frag.cg", "vita-bloom-down0.frag.cg"):
            code = _strip_comments((CG_DIR / name).read_text(encoding="utf-8"))
            self.assertNotIn("_Saturation", code, f"{name} must not branch on _Saturation")
            self.assertNotRegex(code, r"\bif\s*\(", f"{name} must be branchless")

    def test_monitor_screen_precomputes_flipbook_uvs_in_vs_for_zero_dependent_reads(self):
        vs_code = _strip_comments((CG_DIR / "monitor-screen.vert.cg").read_text(encoding="utf-8"))
        fs_code = _strip_comments((CG_DIR / "monitor-screen.frag.cg").read_text(encoding="utf-8"))

        for sym in ("o_uv0 : TEXCOORD0", "o_uv1 : TEXCOORD1", "_NumX", "_NumY", "_PlaybackSpeed",
                    "_GlobalScaledTime", "_GlobalUnscaledTime"):
            self.assertIn(sym, vs_code)

        # Fragment shader samples TEXCOORD0 and TEXCOORD1 directly (dep=0) with zero sin/cos/floor/div.
        self.assertEqual(re.findall(r"tex2D\([^)]+\)", fs_code),
                         ["tex2D(_MainTex, uv0)", "tex2D(_MainTex, uv1)"])
        self.assertNotRegex(fs_code, r"\b(?:sin|cos|floor|rsqrt|pow)\s*\(")
        self.assertNotIn(" / ", fs_code)

    def test_crystal_and_concrete_guard_rare_effects_and_avoid_lightdir_rsqrt(self):
        crys_fs = _strip_comments((CG_DIR / "crystal-final.frag.cg").read_text(encoding="utf-8"))
        self.assertIn("if (st_w > half(0.001))", crys_fs, "diagonal stripe div must be uniform-guarded")
        self.assertIn("half ndh64 = ndh32 * ndh32;", crys_fs, "ndh^64 must square ndh^32")
        self.assertIn("if (cs_mag > half(0.001))", crys_fs, "_ColorSwap flash must be uniform-guarded")
        self.assertIn("uniform half4 _Color;", crys_fs, "crystal color uniforms should use FP16 half4")

        conc_fs = _strip_comments((CG_DIR / "concrete-final.frag.cg").read_text(encoding="utf-8"))
        self.assertIn("if (cs_mag > half(0.001))", conc_fs, "concrete _ColorSwap flash must be uniform-guarded")
        # Camera uploads are float32. Preserve the original half precision at the point of use.
        for field in ("_LocalFogColor", "_LocalGroundFogColor"):
            self.assertIn(f"#define {field} half4(u_PerCamera.{field})", conc_fs)

        # Directional/PrePassFinal shaders must not redundantly rsqrt/normalize unit _WorldSpaceLightPos0.
        for name in (
            "concrete-final.vert.cg",
            "concrete-cutout-final.vert.cg",
            "crystal-final.vert.cg",
            "fov-indep-final.vert.cg",
            "fov-indep-lit.vert.cg",
            "phong-final.vert.cg",
            "phong-fwd.vert.cg",
            "particle-crystal-final.vert.cg",
            "standard-fwd.vert.cg",
            "probuilder-diffuse-final.frag.cg",
            "probuilder-diffuse-fwd.frag.cg",
            "skybox-procedural.frag.cg",
            "concrete-alpha.frag.cg",
            "legacy-diffuse-final.frag.cg",
            "legacy-cutout-final.frag.cg",
        ):
            code = _strip_comments((CG_DIR / name).read_text(encoding="utf-8"))
            self.assertNotRegex(
                code,
                r"_WorldSpaceLightPos0[^\n;]*(?:rsqrt|normalize)|(?:rsqrt|normalize)\s*\([^\n;]*_WorldSpaceLightPos0",
                f"{name} must not redundantly normalize unit _WorldSpaceLightPos0",
            )

    def test_psp2cgc_w4_o4_zero_warnings_on_optimized_shaders(self):
        psp2cgc = os.environ.get("RADICAL_PSP2CGC") or shutil.which("psp2cgc")
        if not psp2cgc:
            self.skipTest("psp2cgc not installed on PATH")
        cases = (
            ("vita-bloom-down0-3d.frag.cg", "sce_fp_psp2", ()),
            ("vita-bloom-down0.frag.cg", "sce_fp_psp2", ("HAS__Threshhold", "HAS__TintColor")),
            ("vita-bloom-down1.frag.cg", "sce_fp_psp2", ()),
            ("vita-bloom-up.frag.cg", "sce_fp_psp2", ()),
            ("vita-bloom-composite.frag.cg", "sce_fp_psp2", ("HAS__Offsets",)),
            ("vita-bloom-menu-composite.frag.cg", "sce_fp_psp2", ("HAS__FgOverlap_ST",)),
            ("monitor-screen.vert.cg", "sce_vp_psp2", ("HAS__MainTex_ST", "HAS_unity_WorldToObject")),
            ("monitor-screen.frag.cg", "sce_fp_psp2", ("HAS__LocalFogColor", "HAS__LocalGroundFogColor")),
            ("crystal-final.vert.cg", "sce_vp_psp2", ("HAS__MainTex_ST", "HAS_unity_WorldToObject")),
            ("fov-indep-final.vert.cg", "sce_vp_psp2", ("HAS__CustomProjectionMatrix", "HAS_unity_MatrixV", "HAS__MainTex_ST", "HAS_unity_WorldToObject")),
            ("crystal-final.frag.cg", "sce_fp_psp2", (
                "HAS__Color", "HAS__GlobalRedColor", "HAS__EmissionColor", "HAS__AlbedoPower",
                "HAS__ReceivedLightPower", "HAS__SpecColor", "HAS__SuperSpecColor", "HAS__SpecularPower",
                "HAS__SuperSpecularPower", "HAS__PrimaryRimColor", "HAS__RimPower", "HAS__ReflectionPower",
                "HAS__DarkReflectionPower", "HAS__UseGradientMap", "HAS__Focus", "HAS__HotswitchFocus",
                "HAS__StripeFocusColor", "HAS__FinalValueClamp", "HAS__GlobalScale", "HAS__LightColor0",
                "HAS__StripePower", "HAS__GlobalCrystalStripesPower", "HAS__HDRPhase", "HAS__HDRPhaseB",
                "HAS__ColorSwap", "HAS__ColorSwapFlag", "HAS__BlackFocus", "HAS__GlobalUnscaledTime",
                "HAS__CurrentScreenRatio", "HAS__GlobalRegularPassPower", "HAS__GlobalRedvisionPassPower",
                "HAS__IsEnemy",
            )),
            ("concrete-final.vert.cg", "sce_vp_psp2", (
                "LIGHTMAP_ON", "HAS__MainTex_ST", "HAS__DetailTexStub_ST", "HAS__GlobalUnscaledTime",
                "HAS_unity_LightmapST", "HAS__LightColor0", "HAS_unity_WorldToObject",
            )),
            ("concrete-final.frag.cg", "sce_fp_psp2", (
                "LIGHTMAP_ON", "HAS_unity_Lightmap_HDR", "HAS__LocalLightmapMaxValue",
                "HAS__LocalFogColor", "HAS__LocalGroundFogColor", "HAS__ColorSwap",
                "HAS__ColorSwapFlag", "HAS__HoverAvailable", "HAS__Hover",
            )),
            ("concrete-cutout-final.vert.cg", "sce_vp_psp2", (
                "LIGHTMAP_ON", "HAS__MainTex_ST", "HAS_unity_LightmapST", "HAS__LightColor0", "HAS_unity_WorldToObject",
            )),
            ("concrete-cutout-final.frag.cg", "sce_fp_psp2", (
                "LIGHTMAP_ON", "HAS_unity_Lightmap_HDR", "HAS__Cutoff", "HAS__LocalFogColor", "HAS__LocalGroundFogColor",
            )),
            ("emissive.frag.cg", "sce_fp_psp2", (
                "HAS__Color", "HAS__HDRscale", "HAS__GlobalRegularPassPower", "HAS__GlobalRedvisionPassPower",
                "HAS__UseFog", "HAS__LocalShowFog", "HAS__LocalFogColor", "HAS__LocalFogScale",
                "HAS__LocalFogPower", "HAS__LocalGroundFogColor",
            )),
            ("black-crystal.frag.cg", "sce_fp_psp2", ("HAS__Focus", "HAS__HDRPhase", "HAS__ColorSwap", "HAS__ColorSwapFlag")),
            ("phong-final.frag.cg", "sce_fp_psp2", (
                "LIGHTMAP_ON", "HAS_unity_Lightmap_HDR", "HAS__Color", "HAS__DiffusePower",
                "HAS__Contrast", "HAS__GlobalContrast", "HAS__Brightness", "HAS__GlobalBrightness",
                "HAS__RampColor", "HAS__RampSize", "HAS__RampPower", "HAS__ReflectionPower",
                "HAS__GlobalEmmisive", "HAS__LocalFogColor", "HAS__LocalGroundFogColor",
            )),
            ("phong-fwd.frag.cg", "sce_fp_psp2", (
                "LIGHTMAP_ON", "HAS_unity_Lightmap_HDR", "HAS__Color", "HAS__DiffusePower",
                "HAS__Contrast", "HAS__GlobalContrast", "HAS__Brightness", "HAS__GlobalBrightness",
                "HAS__RampColor", "HAS__RampSize", "HAS__RampPower", "HAS__ReflectionPower",
                "HAS__GlossValue", "HAS__GlobalEmmisive", "HAS__LocalFogColor", "HAS__LocalGroundFogColor",
            )),
            ("probuilder-diffuse-final.frag.cg", "sce_fp_psp2", (
                "LIGHTMAP_ON", "HAS_unity_Lightmap_HDR", "HAS__WorldSpaceLightPos0",
                "HAS__LocalFogColor", "HAS__LocalGroundFogColor",
            )),
            ("probuilder-diffuse-fwd.frag.cg", "sce_fp_psp2", (
                "HAS__WorldSpaceLightPos0", "HAS__LightColor0", "HAS__LocalFogColor", "HAS__LocalGroundFogColor",
            )),
            ("skybox-procedural.frag.cg", "sce_fp_psp2", ("HAS__WorldSpaceLightPos0", "HAS__SunSize")),
            ("skybox-emissive.frag.cg", "sce_fp_psp2", (
                "HAS__GlobalUnscaledTime", "HAS__Color", "HAS__EmissionPower", "HAS__GlobalRegularPassPower",
            )),
            ("concrete-alpha.frag.cg", "sce_fp_psp2", (
                "LIGHTMAP_ON", "HAS_unity_Lightmap_HDR", "HAS__GlobalConcreteAlbedo",
                "HAS__LocalShowFog", "HAS__LocalFogColor", "HAS__LocalFogScale", "HAS__LocalFogPower",
                "HAS__WorldSpaceCameraPos",
            )),
        )
        with tempfile.TemporaryDirectory(prefix="sh-cg-w4-") as td:
            for name, profile, defs in cases:
                out = Path(td) / f"{name}.gxp"
                cmd = [
                    psp2cgc, "-profile", profile, "-entry", "main", "-fx",
                    "-O4", "-W4", "-lang", "en", "-nocolor", "-o", str(out),
                    *(f"-D{d}" for d in defs),
                    str(CG_DIR / name),
                ]
                r = subprocess.run(cmd, capture_output=True, text=True)
                msg = (r.stdout + r.stderr).strip()
                self.assertEqual(r.returncode, 0, f"{name} failed: {msg}")
                self.assertEqual(msg, "", f"{name} emitted -W4 warnings: {msg}")


if __name__ == "__main__":
    unittest.main()
