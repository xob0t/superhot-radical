"""Unit tests for PS Vita texture substitution rules (tools/build_vita_textures.py)."""

import sys
import unittest
from pathlib import Path
import numpy as np

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "tools"))
import build_vita_textures as bvt  # noqa: E402


class VitaTextureRuleTests(unittest.TestCase):
    def test_alpha8_font_atlases_capped_at_1024(self):
        # 8192x8192 CJK SDF atlas exceeds SGX543's 4096 max texture limit.
        fmt, w, h, mips, why = bvt.decide("NotoSansCJKkr-Bold SDF Atlas", 8192, 8192, bvt.TF_ALPHA8, 1, 1)
        self.assertEqual((fmt, w, h, mips, why), ("A8", 1024, 1024, 1, "alpha8-cap"))

        fmt, w, h, mips, why = bvt.decide("RobotoRegular_SDF Atlas", 4096, 4096, bvt.TF_ALPHA8, 1, 1)
        self.assertEqual((fmt, w, h, mips, why), ("A8", 1024, 1024, 1, "alpha8-cap"))

        fmt, w, h, mips, why = bvt.decide("small_r8", 512, 256, bvt.TF_R8, 1, 1)
        self.assertEqual((fmt, w, h, mips, why), ("R8", 512, 256, 1, None))

    def test_lightmaps_halved_in_dxt5(self):
        opaque = np.full((8, 8, 4), 255, dtype=np.uint8)
        fmt, w, h, mips, why = bvt.decide("Lightmap-0_comp_light", 2048, 2048, 12, 12, 1, opaque)
        self.assertEqual((fmt, w, h, mips, why), ("DXT5", 512, 512, 10, "lightmap-cap"))

        fmt, w, h, mips, why = bvt.decide("Lightmap-3_comp_dir", 2048, 2048, 12, 12, 1, opaque, lightmap_cap=1024)
        self.assertEqual((fmt, w, h, mips, why), ("DXT5", 1024, 1024, 11, "lightmap-cap"))

    def test_normal_maps_preserve_dxt5_and_cap_1024(self):
        opaque = np.full((8, 8, 4), 255, dtype=np.uint8)
        fmt, w, h, mips, why = bvt.decide("suit_man_VERD_diffuse_NRM", 4096, 4096, 12, 13, 1, opaque)
        self.assertEqual((fmt, w, h, mips, why), ("DXT5", 1024, 1024, 11, "cap"))

    def test_diffuse_and_bc6h_conversion(self):
        opaque = np.full((8, 8, 4), 255, dtype=np.uint8)
        fmt, w, h, mips, why = bvt.decide("doublebeton_diffuse-czystezacieki", 4096, 4096, 10, 13, 1, opaque)
        self.assertEqual((fmt, w, h, mips, why), ("DXT1", 1024, 1024, 11, "cap"))

        # BC6H (format 24) must convert to Vita-native DXT1/DXT5.
        fmt, w, h, mips, why = bvt.decide("ReflectionProbe-0", 2048, 1024, bvt.TF_BC6H, 1, 1, opaque)
        self.assertEqual((fmt, w, h, mips, why), ("DXT1", 1024, 512, 1, "bc6h-vita"))

    def test_luts_and_small_textures_stay_rgba8(self):
        fmt, w, h, mips, why = bvt.decide("ColorCorrectionLUT", 256, 16, 4, 1, 1)
        self.assertEqual((fmt, w, h, mips, why), ("RGBA8", 256, 16, 1, "lut"))

        fmt, w, h, mips, why = bvt.decide("tiny_strip", 2, 2, 4, 1, 1)
        self.assertEqual((fmt, w, h, mips, why), ("RGBA8", 2, 2, 1, "small"))

        fmt, w, h, mips, why = bvt.decide("crosshair_pt", 32, 32, 4, 1, bvt.POINT)
        self.assertEqual((fmt, w, h, mips, why), ("RGBA8", 32, 32, 1, "small-point"))

    def test_alpha8_point_font_atlases_never_use_nearest_downscale(self):
        # 2048x1024 claconKorean stays 1024x512 A8 (0.5 MiB CDRAM) in decide().
        fmt, w, h, mips, why = bvt.decide("claconKorean", 2048, 1024, bvt.TF_ALPHA8, 1, bvt.POINT)
        self.assertEqual((fmt, w, h, mips, why), ("A8", 1024, 512, 1, "alpha8-cap"))

        # Odd-coordinate 1px horizontal and vertical strokes in a bitmap font atlas must survive
        # 2x downscaling with BOX filtering (NEAREST would drop odd rows/columns to 0).
        src = np.zeros((16, 16, 4), dtype=np.uint8)
        src[..., :3] = 255
        src[3, 2:10, 3] = 255   # 1px horizontal stroke on odd row y=3
        src[2:10, 5, 3] = 255   # 1px vertical stroke on odd column x=5

        for tf in (bvt.TF_ALPHA8, bvt.TF_R8):
            out = bvt.resample(src, 8, 8, point=True, texture_format=tf)
            self.assertEqual(out.shape, (8, 8, 4))
            # Downscaled row y=1 (from rows 2..3) must preserve the horizontal stroke.
            self.assertTrue((out[1, 1:5, 3] >= 120).all(), f"tf={tf}: horizontal stroke dropped")
            # Downscaled col x=2 (from cols 4..5) must preserve the vertical stroke.
            self.assertTrue((out[1:5, 2, 3] >= 120).all(), f"tf={tf}: vertical stroke dropped")
            # Empty region outside the strokes must remain 0 (zero BOX ringing/bleed).
            self.assertEqual(int(out[6:, :, 3].max()), 0, f"tf={tf}: unexpected bleed")

        # Non-Alpha8/R8 point textures still use exact NEAREST downscaling.
        src_rgba = np.zeros((8, 8, 4), dtype=np.uint8)
        src_rgba[1, :, 3] = 255
        out_rgba = bvt.resample(src_rgba, 4, 4, point=True, texture_format=4)
        self.assertTrue(set(np.unique(out_rgba[..., 3])).issubset({0, 255}))


if __name__ == "__main__":
    unittest.main()
