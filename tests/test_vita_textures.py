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


if __name__ == "__main__":
    unittest.main()
