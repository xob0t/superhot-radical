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
        for name in ("suit_man_VERD_diffuse_NRM", "beton_square_normal", "beton-pory-bump"):
            self.assertTrue(bvt.is_normal_map(name), f"{name} must be detected as a normal map")
        fmt, w, h, mips, why = bvt.decide("suit_man_VERD_diffuse_NRM", 4096, 4096, 12, 13, 1, opaque)
        self.assertEqual((fmt, w, h, mips, why), ("DXT5", 1024, 1024, 11, "cap"))
        fmt, w, h, mips, why = bvt.decide("beton-pory-bump", 4096, 4096, 29, 13, 1, opaque)
        self.assertEqual((fmt, w, h, mips, why), ("DXT5", 1024, 1024, 11, "cap"))
        self.assertFalse(bvt.is_normal_map("doublebeton_diffuse-czystezacieki"))

    def test_normal_map_resample_and_mip_chain_never_premultiply_alpha(self):
        # DXT5nm packs normal X into A and Y into G; premultiplying RGB by A zeroes G whenever A == 0.
        src = np.zeros((16, 16, 4), dtype=np.uint8)
        src[..., 1] = 128  # Y = 0.5 everywhere
        src[..., 3] = 0    # X = 0 (alpha == 0) in most texels
        src[:4, :4, 3] = 255

        # Straight-alpha resample preserves exact G == 128 even where A == 0.
        straight = bvt.resample(src, 8, 8, point=False, premultiply_alpha=False)
        self.assertEqual(straight.shape, (8, 8, 4))
        self.assertEqual(int(straight[..., 1].min()), 128)
        self.assertEqual(int(straight[..., 1].max()), 128)
        self.assertEqual(int(straight[6, 6, 3]), 0)
        self.assertEqual(int(straight[6, 6, 1]), 128)

        # Standard premultiplied resample zeroes G where A == 0 (for regular diffuse/cutout textures).
        premult = bvt.resample(src, 8, 8, point=False, premultiply_alpha=True)
        self.assertEqual(int(premult[6, 6, 1]), 0)

        # encode_mip_chain with premultiply_alpha=False preserves G == 128 across every mip level
        # both on legacy subst.py (fallback via _downsample_straight + encode) and when subst.mip_chain
        # accepts premultiply_alpha.
        from types import SimpleNamespace

        recorded_levels = []

        def fake_encode(level, fmt):
            recorded_levels.append(level.copy())
            return level.tobytes()

        legacy_subst = SimpleNamespace(
            encode=fake_encode,
            mip_chain=lambda rgba, fmt, mips: (_ for _ in ()).throw(AssertionError("must not call premult mip_chain")),
        )
        bvt.encode_mip_chain(legacy_subst, straight, "DXT5", 4, premultiply_alpha=False)
        self.assertEqual([lv.shape[:2] for lv in recorded_levels], [(8, 8), (4, 4), (2, 2), (1, 1)])
        for lv in recorded_levels:
            self.assertEqual(int(lv[..., 1].min()), 128)
            self.assertEqual(int(lv[..., 1].max()), 128)

        delegated = []

        def modern_mip_chain(rgba, fmt, mips, *, premultiply_alpha=True):
            delegated.append((fmt, mips, premultiply_alpha))
            return b"ok"

        modern_subst = SimpleNamespace(encode=fake_encode, mip_chain=modern_mip_chain)
        self.assertEqual(bvt.encode_mip_chain(modern_subst, straight, "DXT5", 4, premultiply_alpha=False), b"ok")
        self.assertEqual(delegated, [("DXT5", 4, False)])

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
