"""Validate recovered/cg/cg-programs.txt and its standalone PS Vita Cg shader sources."""

import importlib.util
from itertools import product
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest

import numpy as np

ROOT = Path(__file__).resolve().parents[1]
CG_DIR = ROOT / "recovered" / "cg"
MANIFEST = CG_DIR / "cg-programs.txt"

CG_HEADER = "radical-cg-programs 1"
CG_FILE_NAME = re.compile(r"^[A-Za-z0-9_.\-]+(/[A-Za-z0-9_.\-]+)*$")
CG_KEYWORD = re.compile(r"^[A-Za-z0-9_]{1,128}$")
CG_BLEND_FACTORS = frozenset({
    "Zero",
    "One",
    "DstColor",
    "SrcColor",
    "OneMinusDstColor",
    "SrcAlpha",
    "OneMinusSrcColor",
    "DstAlpha",
    "OneMinusDstAlpha",
    "SrcAlphaSaturate",
    "OneMinusSrcAlpha",
})
CG_BLEND_OPS = frozenset({"Add", "Subtract", "ReverseSubtract", "Min", "Max"})
HARDCODED_ZERO_ALPHA_RETURN_RE = re.compile(
    r"\breturn\s+half4\s*\([^;]*,\s*(?:half\s*\(\s*0(?:\.0+)?\s*\)|0(?:\.0+)?f?)\s*\)\s*;"
)
# Passes verified against SH_Data serialized Unity ShaderLab state to use non-SrcAlpha
# pass blending (One:Zero, One:One, or Standard's dynamic _SrcBlend:One where only
# alpha=0 debug Collider uses SrcAlpha), so hardcoding 0.0 alpha for Vita HDR-in-alpha
# bloom cannot make them invisible and leaving no blend override keeps GXM's plain HSR path.
ZERO_ALPHA_VERIFIED_PASS_ALLOWLIST = frozenset({
    ("XULM/Dogball - animated 0.1b pod eksplozje też", 3),
    ("ProBuilder/Diffuse Vertex Color", 0),
    ("ProBuilder/Diffuse Vertex Color", 1),
    ("ProBuilder/Diffuse Vertex Color", 3),
    ("SUPERHOT/Phong", 0),
    ("SUPERHOT/Phong", 1),
    ("SUPERHOT/Phong", 3),
    ("Legacy Shaders/Diffuse", 3),
    ("Legacy Shaders/Transparent/Cutout/Diffuse", 0),
    ("Legacy Shaders/Transparent/Cutout/Diffuse", 1),
    ("Legacy Shaders/Transparent/Cutout/Diffuse", 3),
    ("Standard", 1),
    ("Hidden/BlurAndFlares", 1),
})

REQUIRED_ENTRIES = (
    # Menu, ASCII terminal & UI
    ("XULM/postprocess/ascii", 0),
    ("Custom/BlitSHGUI", 0),
    ("Typogenic/Unlit Font", 0),
    ("SH/Text Shader", 0),
    ("SUPERHOT/Text Shader", 0),
    ("XULM/postprocess/Vignette from mask", 0),
    ("XULM/postprocess/Gradient Color Correction", 0),
    ("XULM/postprocess/Gradient Color Correction Subtitle", 0),
    ("XULM/postprocess/Fade", 0),
    ("XULM/postprocess/Gamma", 0),
    ("XULM/postprocess/clampHDR", 0),
    ("XULM/postprocess/menuImage", 0),
    ("XULM/postprocess/mosaic", 0),
    ("XULM/postprocess/mosaic Static", 0),
    ("XULM/postprocess/Static", 0),
    ("XULM/postprocess/redPunchEffect", 0),
    ("XULM/postprocess/postReplayEffect", 0),
    ("XULM/postprocess/show Alpha", 0),
    ("XULM/postprocess/znaczek", 0),
    # Cheap Vita Dual-Kawase Bloom
    ("Hidden/BlurAndFlares", 1),
    ("Hidden/BlurAndFlares", 2),
    ("Hidden/BlurAndFlares", 3),
    ("Hidden/BlurAndFlares", 4),
    ("Hidden/Dof/DepthOfFieldHdr", 9),
    ("Hidden/Dof/DepthOfFieldHdr", 12),
    # Core 3D Legacy Deferred & Forward
    ("XULM/Concrete (ColorCorrected + ScreenSpaceStripes) 0.86 POSTBETA", 0),
    ("XULM/Concrete (ColorCorrected + ScreenSpaceStripes) 0.86 POSTBETA", 1),
    ("XULM/Concrete DYNAMIC (ColorCorrected + ScreenSpaceStripes) 0.86 POSTBETA", 0),
    ("XULM/Concrete DYNAMIC (ColorCorrected + ScreenSpaceStripes) 0.86 POSTBETA", 1),
    ("XULM/Concrete Cutout 0.2", 0),
    ("XULM/Concrete Cutout 0.2", 1),
    ("XULM/Concrete AlphaBlend 0.2", 0),
    ("XULM/Concrete AlphaBlend 0.2", 1),
    ("XULM/Generic Crystal 0.8 postbeta", 0),
    ("XULM/Generic Crystal 0.8 postbeta", 1),
    ("XULM/FINAL Glass XULM 2.5 (gradient map + minus)", 1),
    ("XULM/FINAL Glass XULM 2.5 (gradient map + minus)", 2),
    ("XULM/FULL FORWARD/Black Crystal OPAQUE Fragment Always On Top FOV INDEPENDENT", 0),
    ("XULM/FULL FORWARD/Black Crystal OPAQUE Fragment Always On Top FOV INDEPENDENT", 1),
    ("XULM/FULL FORWARD/Black Crystal OPAQUE Fragment Always On Top FOV INDEPENDENT", 2),
    ("XULM/FULL FORWARD/Black Crystal OPAQUE Fragment Always On Top FOV INDEPENDENT", 3),
    ("XULM/Emissive", 0),
    ("XULM/Emissive", 2),
    ("XULM/Emissive", 3),
    ("XULM/Skybox (emission)", 0),
    ("XULM/EnemyBallsParticles 0.3", 0),
    ("XULM/EnemyBallsParticles 0.3", 1),
    ("XULM/DogBallsParticles 0.5", 0),
    ("XULM/DogBallsParticles 0.5", 1),
    ("XULM/Dogball - animated 0.1b pod eksplozje też", 0),
    ("XULM/Dogball - animated 0.1b pod eksplozje też", 1),
    ("XULM/Dogball - animated 0.1b pod eksplozje też", 3),
    ("XULM/Dogball - animated 0.1b pod eksplozje też", 4),
    ("ProBuilder/Diffuse Vertex Color", 0),
    ("ProBuilder/Diffuse Vertex Color", 2),
    ("ProBuilder/Diffuse Vertex Color", 3),
    ("ProBuilder/UnlitVertexColor", 0),
    ("SUPERHOT/Phong", 0),
    ("SUPERHOT/Phong", 2),
    ("SUPERHOT/Phong", 3),
)


def _find_radical_pack_module():
    override = os.environ.get("RADICAL_ROOT")
    candidates = [Path(override)] if override else [
        p / rel for p in ROOT.parents for rel in ("radical", "projects/radical")
    ]
    for root in candidates:
        pack_py = root / "tools" / "recovered" / "pack.py"
        if pack_py.is_file():
            spec = importlib.util.spec_from_file_location("radical_pack", pack_py)
            mod = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(mod)
            return mod
    return None


def _parse_blend_field(field, lineno):
    parsed = {}
    for item in field.split(" "):
        if "=" not in item:
            raise AssertionError(f"line {lineno}: bad blend item {item!r}")
        k, v = item.split("=", 1)
        if k not in ("blend", "blend_alpha", "op", "op_alpha"):
            raise AssertionError(f"line {lineno}: unknown blend key {k!r}")
        if k in parsed:
            raise AssertionError(f"line {lineno}: duplicate blend key {k!r}")
        if k in ("blend", "blend_alpha"):
            if ":" not in v:
                raise AssertionError(f"line {lineno}: bad {k} value {v!r}")
            src, dst = v.split(":", 1)
            if src not in CG_BLEND_FACTORS or dst not in CG_BLEND_FACTORS:
                raise AssertionError(f"line {lineno}: bad {k} factors {v!r}")
        elif v not in CG_BLEND_OPS:
            raise AssertionError(f"line {lineno}: bad {k} op {v!r}")
        parsed[k] = v
    if "blend" not in parsed:
        raise AssertionError(f"line {lineno}: blend field requires blend=<src>:<dst>")
    return parsed


def _parse_manifest(path):
    raw = path.read_bytes()
    text = raw.decode("utf-8")
    seen = set()
    entries = []
    files = set()
    header = False
    for lineno, line in enumerate(text.replace("\r\n", "\n").split("\n"), 1):
        if not line or line.startswith("#"):
            continue
        if not header:
            if line != CG_HEADER:
                raise AssertionError(f"line {lineno}: expected {CG_HEADER!r}, got {line!r}")
            header = True
            continue
        parts = line.split("\t")
        if len(parts) not in (6, 7) or parts[0] != "program":
            raise AssertionError(f"line {lineno}: bad program entry")
        shader, pass_str, kws_str, vs, fs = parts[1:6]
        blend = _parse_blend_field(parts[6], lineno) if len(parts) == 7 else None
        if not shader or len(shader) > 256 or shader != shader.strip(" "):
            raise AssertionError(f"line {lineno}: bad shader name {shader!r}")
        if not re.fullmatch(r"0|[1-9][0-9]{0,2}", pass_str) or int(pass_str) > 255:
            raise AssertionError(f"line {lineno}: bad pass {pass_str!r}")
        kws = () if kws_str == "-" else tuple(kws_str.split(" "))
        if not all(CG_KEYWORD.fullmatch(k) for k in kws) or len(set(kws)) != len(kws):
            raise AssertionError(f"line {lineno}: bad keywords {kws_str!r}")
        key = (shader, int(pass_str), tuple(sorted(kws)))
        if key in seen:
            raise AssertionError(f"line {lineno}: duplicate program {key!r}")
        seen.add(key)
        for name in (vs, fs):
            if not CG_FILE_NAME.fullmatch(name) or ".." in name.split("/") or name == "cg-programs.txt":
                raise AssertionError(f"line {lineno}: bad file name {name!r}")
            files.add(name)
        entries.append((shader, int(pass_str), kws, vs, fs, blend))
    if not header:
        raise AssertionError("missing header line")
    return entries, files


class CgProgramsTests(unittest.TestCase):
    def test_manifest_parses_and_covers_core_shaders(self):
        self.assertTrue(MANIFEST.is_file(), f"missing {MANIFEST}")
        entries, files = _parse_manifest(MANIFEST)
        self.assertGreaterEqual(len(entries), 100)
        present = {(sh, pa) for sh, pa, _kws, _vs, _fs, _bl in entries}
        for req in REQUIRED_ENTRIES:
            self.assertIn(req, present, f"missing required shader pass {req!r}")
        on_disk = {p.name for p in CG_DIR.glob("*.cg")}
        self.assertEqual(files, on_disk, "unreferenced or missing .cg files in recovered/cg/")

    def test_cg_sources_are_standalone_balanced_and_gxm_safe(self):
        _entries, files = _parse_manifest(MANIFEST)
        for name in sorted(files):
            path = CG_DIR / name
            data = path.read_bytes()
            self.assertTrue(data.strip(), f"{name} is empty")
            self.assertNotIn(b"\0", data, f"{name} contains NUL byte")
            self.assertLessEqual(len(data), 256 << 10, f"{name} exceeds 256 KiB")
            text = data.decode("utf-8")
            self.assertIn("main(", text, f"{name} missing main entry point")
            self.assertNotIn("UnityCG.cginc", text, f"{name} includes UnityCG.cginc")
            depth = 0
            for lineno, line in enumerate(text.splitlines(), 1):
                code = line.split("//", 1)[0].strip()
                if code.startswith("#if"):
                    depth += 1
                elif code.startswith("#endif"):
                    depth -= 1
                self.assertGreaterEqual(depth, 0, f"{name}:{lineno}: unmatched #endif")
                self.assertNotIn("samplerCUBE", code, f"{name}:{lineno}: GXM does not support samplerCUBE")
                self.assertNotIn("texCUBE", code, f"{name}:{lineno}: GXM does not support texCUBE")
            self.assertEqual(depth, 0, f"{name}: unclosed #if block (depth={depth})")
            # cg_defines() only emits HAS_* for constant-buffer uniforms, never for sampler2D textures.
            for m in re.finditer(r"^\s*uniform\s+sampler2D\s+(\w+)\s*;", text, re.M):
                tex_name = m.group(1)
                self.assertNotRegex(
                    text,
                    rf"\bHAS_{re.escape(tex_name)}\b",
                    f"{name}: sampler2D {tex_name} must not be guarded by HAS_{tex_name}",
                )

    def test_typogenic_smoothness_scales_the_sdf_pixel_width(self):
        # At smoothness 0.85 an absolute half-width leaves ~11% opacity even
        # in blank atlas padding. The outline and face use the same pixel size.
        text = (CG_DIR / "typogenic-font.frag.cg").read_text(encoding="utf-8")
        self.assertIn("float dist = tex2D(_MainTex, uv).a", text)
        self.assertIn("float pixel = abs(ddx(dist)) + abs(ddy(dist))", text)
        self.assertIn("float slope = 0.5 / max(_Smoothness * pixel, 1e-4)", text)
        for threshold in ("_Thickness", "_OutlineThickness"):
            self.assertIn(f"smoothstep(0.0, 1.0, (dist - {threshold}) * slope + 0.5)", text)
        self.assertEqual(text.count("tex2D("), 1)

    def test_forward_glass_preserves_daylight_and_flash_without_texture_reads(self):
        # The additive pane material (e.g. MAIN szklo glass TEGO UZYWAMY) can have
        # _ReflectionPower > 1 and _BlikPower == 0. It must still reflect daylight at
        # normal incidence AND restore dual-band studio-window reflection streaks.
        src = (CG_DIR / "glass-forward.frag.cg").read_text(encoding="utf-8")
        self.assertNotRegex(src, r"\b(?:sampler\w*|tex\w*|clip|pow|rsqrt)\s*\(")
        self.assertIn("saturate((half)max(_ReflectionPower, _RimPower) * half(0.20))", src)
        self.assertIn("half daylight = ((base + sky) + sky * (rxy.y + half(2.0) * fresnel)) * dark_band;", src)
        self.assertIn("max(_BlikPower, _ReflectionPower * 0.22)", src)
        self.assertIn("streak1", src)
        self.assertIn("streak2", src)
        self.assertIn("dark_band", src)
        self.assertIn("_GlobalRegularPassPower", src)
        final_src = (CG_DIR / "glass-final.frag.cg").read_text(encoding="utf-8")
        self.assertNotRegex(final_src, r"\b(?:sampler\w*|tex\w*|clip|pow|rsqrt)\s*\(")
        self.assertIn("max(_BlikPower, _ReflectionPower * 0.22)", final_src)
        self.assertIn("streak2", final_src)

    def test_particle_and_overlay_alpha_and_phase_contracts(self):
        # XULM/Dogball - animated uses _Phase / _UseVertexColorPhase on _AnimTextureFadeIn.r,
        # never raw tex.a (which leaves the idle muzzle flash quad opaque).
        for name in ("dogball-anim.frag.cg", "dogball-anim-base.frag.cg"):
            text = (CG_DIR / name).read_text(encoding="utf-8")
            self.assertIn("_Phase", text, f"{name} must evaluate _Phase")
            self.assertIn("_UseVertexColorPhase", text, f"{name} must evaluate _UseVertexColorPhase")
            self.assertIn("_Cutoff", text, f"{name} must clip against _Cutoff")
            self.assertNotIn("tex.a", text, f"{name} must not clip on _AnimTextureFadeIn alpha")
        # Pass 3 vertex shader must forward vertex colour for _UseVertexColorPhase=1 explosions.
        base_vs = (CG_DIR / "dogball-anim-base.vert.cg").read_text(encoding="utf-8")
        self.assertIn(": COLOR0", base_vs)
        # SUPERHOT/Overlay/Multiply uses Blend Zero SrcColor and must lerp toward 1.0 when alpha is 0.
        mul_fs = (CG_DIR / "overlay-multiply.frag.cg").read_text(encoding="utf-8")
        self.assertIn("lerp(half4(1.0", mul_fs)
        # XULM/Dogball - simple must preserve _MainTex.a (not multiply by _Color.a) and include _SpecularColor.
        simple_fs = (CG_DIR / "dogball-simple.frag.cg").read_text(encoding="utf-8")
        self.assertIn("_SpecularColor", simple_fs)
        self.assertIn("half4(rgb, tex.a)", simple_fs)

    def test_single_pass_profile_has_no_deferred_buffer_fetches(self):
        # Single-pass Vita profile: zero Cg shaders may declare or sample _LightBuffer or
        # _CameraNormalsTexture so Radical's single-pass PrePassFinal bypass stays active
        # across the entire game.
        for path in sorted(CG_DIR.glob("*.cg")):
            text = path.read_text(encoding="utf-8")
            self.assertNotIn("_LightBuffer", text, f"{path.name} must not reference _LightBuffer")
            self.assertNotIn("_CameraNormalsTexture", text, f"{path.name} must not reference _CameraNormalsTexture")
        # Single-pass cutout PrePassFinal shaders must still clip against _Cutoff for exact depth-writes.
        for name in ("concrete-cutout-final.frag.cg", "legacy-cutout-final.frag.cg", "particle-crystal-final.frag.cg"):
            text = (CG_DIR / name).read_text(encoding="utf-8")
            self.assertIn("clip(", text, f"{name} must clip alpha for single-pass cutout depth-writes")
            self.assertIn("_Cutoff", text, f"{name} must clip against _Cutoff")

    def test_opaque_hsr_contracts(self):
        # Opaque concrete must never call clip() or reference _Cutoff (disables SGX543 HSR across 90% of frame).
        concrete_code = "\n".join(
            line.split("//", 1)[0]
            for line in (CG_DIR / "concrete-final.frag.cg").read_text(encoding="utf-8").splitlines()
        )
        self.assertNotIn("clip(", concrete_code, "concrete-final.frag.cg must not call clip() (breaks SGX543 HSR)")
        self.assertNotIn("_Cutoff", concrete_code, "concrete-final.frag.cg must not declare _Cutoff")
        # Opaque Standard materials always declare _Cutoff; only _ALPHATEST_ON may clip.
        std_code = "\n".join(
            line.split("//", 1)[0]
            for line in (CG_DIR / "standard-fwd.frag.cg").read_text(encoding="utf-8").splitlines()
        )
        self.assertNotIn("defined(HAS__Cutoff)", std_code, "standard-fwd.frag.cg must not gate clip() on HAS__Cutoff")
        self.assertIn("#ifdef _ALPHATEST_ON", std_code, "standard-fwd.frag.cg must gate clip() on _ALPHATEST_ON only")
        # Legacy Cutout Diffuse pass 0 must route to legacy-cutout-final.frag.cg, not standard-fwd.frag.cg.
        entries, _files = _parse_manifest(MANIFEST)
        legacy_p0 = [fs for sh, pa, _kws, _vs, fs, _bl in entries
                     if sh == "Legacy Shaders/Transparent/Cutout/Diffuse" and pa == 0]
        self.assertEqual(legacy_p0, ["legacy-cutout-final.frag.cg"])

    def test_gpu_geometry_pass_coverage(self):
        entries, _ = _parse_manifest(MANIFEST)
        by_shader = {}
        for shader, _, _, vs, _, _ in entries:
            by_shader.setdefault(shader, set()).add(vs)
        crystal = "XULM/Generic Crystal 0.8 postbeta"
        particles = {crystal, "XULM/EnemyBallsParticles 0.3", "XULM/DogBallsParticles 0.5"}
        instanced = particles | {
            "XULM/Concrete (ColorCorrected + ScreenSpaceStripes) 0.86 POSTBETA",
            "XULM/Concrete DYNAMIC (ColorCorrected + ScreenSpaceStripes) 0.86 POSTBETA",
            "XULM/Concrete Cutout 0.2",
            "XULM/FINAL Glass XULM 2.5 (gradient map + minus)",
        }
        # These are the resolved SkinnedMeshRenderer shaders in the scenes and resources.
        skinned = {crystal, "Standard",
                   "XULM/FULL FORWARD/Black Crystal OPAQUE Fragment Always On Top FOV INDEPENDENT"}
        for shader in instanced | skinned:
            for vs in by_shader[shader]:
                with self.subTest(shader=shader, vs=vs):
                    src = (CG_DIR / vs).read_text(encoding="utf-8")
                    if shader in instanced:
                        for i in range(4, 8 if shader in particles else 7):
                            self.assertRegex(src, rf"float4 \w+ : TEXCOORD{i},")
                    if shader in skinned:
                        self.assertIn("uniform float4 u_SkinBones[192] : BUFFER[0];", src)
                        self.assertIn("weights / dot(weights, float4(1, 1, 1, 1))", src)
                        self.assertIn("deform(position,", src)
        # The Vita port cannot put a fragment-only Unity field in a vertex camera block.
        for vs in ("crystal-final", "concrete-final", "monitor-screen", "fov-indep-final"):
            src = (CG_DIR / (vs + ".vert.cg")).read_text(encoding="utf-8")
            self.assertIn("uniform float _LocalGroundFogZero;", src)
            self.assertNotIn("u_PerCamera._LocalGroundFogZero", src)

    def test_gxp_offload_reflection(self):
        cgc = os.environ.get("RADICAL_PSP2CGC") or shutil.which("psp2cgc")
        cgnm = shutil.which("psp2cgnm")
        if not cgc or not cgnm:
            self.skipTest("requires psp2cgc and psp2cgnm")
        # Compile a populated variant of each standalone program. The full variant
        # sweep uses --export-cg-jobs with the installed game, which CI need not have.
        mandatory = {"crystal-final", "concrete-final", "monitor-screen", "emissive", "phong-final"}
        for name in mandatory:
            for stage in ("vert", "frag"):
                src = (CG_DIR / f"{name}.{stage}.cg").read_text(encoding="utf-8")
                self.assertIn("uniform CameraGlobals u_PerCamera : BUFFER[1];", src)
        # Default UB sizes before moving camera fields, for the variants below.
        old_bytes = {"crystal-final.vert.cg": 304, "concrete-final.vert.cg": 384,
                     "monitor-screen.vert.cg": 208, "glass.vert.cg": 208}
        (ROOT / "work").mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=ROOT / "work") as tmp:
            for path in sorted(CG_DIR.glob("*.cg")):
                src = path.read_text(encoding="utf-8")
                if "BUFFER[" not in src:
                    continue
                with self.subTest(name=path.name):
                    profile = "sce_vp_psp2" if path.name.endswith(".vert.cg") else "sce_fp_psp2"
                    defines = set(re.findall(r"\bHAS_\w+", src)) - {"HAS_glstate_matrix_mvp"}
                    out = Path(tmp) / "shader.gxp"
                    r = subprocess.run([cgc, "-profile", profile, "-entry", "main", "-fx", "-W4", "-O4",
                                        "-nofastmath", "-nofastint", "-nocolor", "-lang", "en",
                                        *(f"-D{x}" for x in sorted(defines)), "-o", out, path],
                                       capture_output=True, text=True)
                    self.assertEqual((r.returncode, r.stdout.strip(), r.stderr.strip()), (0, "", ""))
                    nm = subprocess.check_output([cgnm, out], text=True)
                    self.assertRegex(nm, r"(?m)^unibuf 1 [1-9]\d*$")
                    fields = set(re.findall(r"\bu_PerCamera\.(\w+)", src))
                    if "HAS__CustomProjectionMatrix" in defines:
                        fields.discard("unity_MatrixVP")
                    self.assertTrue(fields)
                    for field in fields:
                        self.assertRegex(nm, rf"(?m)^uni u_PerCamera\.{field} float[1-4] \d+ \d+ 1$")
                        self.assertNotRegex(nm, rf"(?m)^uni {field} .* default$")
                    if "u_SkinBones" in src:
                        self.assertIn("unibuf 0 3072", nm)
                        self.assertIn("uni u_SkinBones float4 192 0 0", nm)
                        for semantic in ("BLENDINDICES0", "BLENDWEIGHT0"):
                            self.assertRegex(nm, rf"(?m)^attr \w+ {semantic} float4 ")
                    if "row0 : TEXCOORD4" in src:
                        for i in range(4, 8 if "tint : TEXCOORD7" in src else 7):
                            self.assertRegex(nm, rf"(?m)^attr \w+ TEXCOORD{i} float4 ")
                    if path.name in old_bytes:
                        # GXP 1.5 stores the default uniform word count at 0x64.
                        blob = out.read_bytes()
                        self.assertEqual(blob[:4], b"GXP\0")
                        size = 4 * int.from_bytes(blob[0x64:0x68], "little")
                        self.assertGreater(size, 0)
                        self.assertLessEqual(size, old_bytes[path.name] - 64)

    def test_uniform_scale_normal_passes(self):
        # Only these shader users passed the hierarchy audit across all scenes and prefabs.
        # Recheck the transforms before sharing one of these vertex programs with another shader.
        fov = "XULM/Generic Crystal 0.8 fovindepepndent"
        users = {
            "concrete-cutout-final.vert.cg": {"XULM/Concrete Cutout 0.2"},
            "dogball-anim-base.vert.cg": {"XULM/Dogball - animated 0.1b pod eksplozje też"},
            "fov-indep-base.vert.cg": {fov},
            "fov-indep-final.vert.cg": {fov},
            "fov-indep-lit.vert.cg": {
                "XULM/FULL FORWARD/Black Crystal OPAQUE Fragment Always On Top FOV INDEPENDENT"},
            "monitor-screen.vert.cg": {"XULM/Monitor screen (from custom texture)"},
            "particle-crystal-final.vert.cg": {"XULM/EnemyBallsParticles 0.3", "XULM/DogBallsParticles 0.5"},
        }
        entries, _ = _parse_manifest(MANIFEST)
        for name, shaders in users.items():
            with self.subTest(name=name):
                self.assertEqual({sh for sh, _, _, vs, _, _ in entries if vs == name}, shaders)
                src = (CG_DIR / name).read_text(encoding="utf-8")
                self.assertNotIn("unity_WorldToObject", src)
                for i, axis in enumerate("xyz"):
                    self.assertIn(f"unity_ObjectToWorld[{i}].xyz * normal.{axis}", src)
                self.assertIn("rsqrt(max(dot(wn, wn)", src)

        # Stretched katana shards use Generic Crystal. The shared base also draws stretched walls.
        for name in ("crystal-final.vert.cg", "prepass-base.vert.cg", "concrete-final.vert.cg",
                     "forward-lit.vert.cg", "glass.vert.cg", "phong-final.vert.cg", "phong-fwd.vert.cg",
                     "prepass-final.vert.cg", "probuilder-diffuse.vert.cg", "standard-fwd.vert.cg"):
            self.assertIn("dot(normal, unity_WorldToObject[0].xyz)", (CG_DIR / name).read_text(encoding="utf-8"))

    def test_uniform_scale_normals_match_inverse_transpose_with_reflections(self):
        # M^T M = s^2 I for all axis signs, hence M n = s^2 M^-T n with a positive multiplier.
        rotation = np.array([[1, 2, 2], [2, 1, -2], [-2, 2, -1]]) / 3.0
        normals = np.array([[1, 0, 0], [1, -2, 3], [-3, 2, 1]]).T

        def unit(columns):
            return columns / np.linalg.norm(columns, axis=0)

        for scale, signs in product((0.01, 1.0, 3.5), product((-1, 1), repeat=3)):
            with self.subTest(scale=scale, signs=signs):
                matrix = rotation * scale * signs
                np.testing.assert_allclose(unit(matrix @ normals), unit(np.linalg.inv(matrix).T @ normals),
                                           atol=1e-12, rtol=0)
        stretched = rotation * (0.5, 0.5, 1.0)
        self.assertFalse(np.allclose(unit(stretched @ normals), unit(np.linalg.inv(stretched).T @ normals)))

    def test_crystal_highlights_preserve_material_tint_and_fetch_budget(self):
        # The broad and narrow lobes have different colours on enemy materials.
        crystal = (CG_DIR / "crystal-final.frag.cg").read_text(encoding="utf-8")
        self.assertIn("#ifdef HAS__SuperSpecColor", crystal)
        self.assertIn("#define _SuperSpecColor _SpecColor", crystal)
        self.assertIn("_SpecColor.rgb", crystal)
        self.assertIn("_SuperSpecColor.rgb", crystal)
        self.assertIn("_SuperSpecularPower", crystal)
        # The held weapon approximates its gradient per vertex. Sampling a ramp
        # after computing illumination would introduce a dependent texture read.
        # crystal-final.frag.cg keeps 1 unconditional non-dependent _MainTex fetch;
        # _GradientMap and _GlobalGlitchMap are behind coherent per-material uniform guards
        # (0 extra fetches on standard red enemies).
        for name, reads in (("black-crystal.frag.cg", 0), ("fov-indep-lit.vert.cg", 0),
                            ("crystal-final.frag.cg", 3)):
            text = (CG_DIR / name).read_text(encoding="utf-8")
            code = "\n".join(line.split("//", 1)[0] for line in text.splitlines())
            self.assertEqual(len(re.findall(r"\btex\w*\s*\(", code)), reads, name)
            if name.endswith(".frag.cg"):
                self.assertNotRegex(code, r"\b(?:normalize|pow|rsqrt|clip)\s*\(")

    def test_fov_independent_uses_custom_projection_directly_and_near_depth_seal(self):
        # SHCompat.VitaPostFX builds _CustomProjectionMatrix directly for the active render target
        # (Reversed-Z [1, 0], Y-flipped for offscreen RTs, upright for direct-to-backbuffer), so
        # FOV-independent vertex shaders must not apply a _ProjectionParams.x Y-flip workaround.
        for name in (
            "fov-indep-pos.vert.cg",
            "fov-indep-lit.vert.cg",
            "fov-indep-base.vert.cg",
            "fov-indep-final.vert.cg",
            "fov-indep-near-depth.vert.cg",
        ):
            text = (CG_DIR / name).read_text(encoding="utf-8")
            self.assertNotIn("HAS__ProjectionParams", text, f"{name} must not declare HAS__ProjectionParams")
            self.assertNotIn("_ProjectionParams", text, f"{name} must not flip Y via _ProjectionParams")
        # Pass 3 of Black Crystal Always On Top seals viewmodel depth to the Reversed-Z near plane
        # in the vertex shader (matching PC DXBC `mov oDepth, l(1.0)` without fragment oDepth/HSR cost).
        near_vs = (CG_DIR / "fov-indep-near-depth.vert.cg").read_text(encoding="utf-8")
        self.assertIn("float4(c.xy, c.w * 0.999999, c.w)", near_vs)
        entries, _files = _parse_manifest(MANIFEST)
        p3 = [(vs, fs) for sh, pa, _kws, vs, fs, _bl in entries
              if sh == "XULM/FULL FORWARD/Black Crystal OPAQUE Fragment Always On Top FOV INDEPENDENT" and pa == 3]
        self.assertEqual(p3, [("fov-indep-near-depth.vert.cg", "transparent-zero.frag.cg")])

    def test_concrete_fog_is_per_pixel_via_linear_view_depth(self):
        # Architectural concrete quads (e.g. level6 263m street) must never evaluate nonlinear
        # smoothstep fog per vertex (which turns near floor quads 100% solid fog color).
        for vs_name, fs_name in (
            ("concrete-final.vert.cg", "concrete-final.frag.cg"),
            ("concrete-cutout-final.vert.cg", "concrete-cutout-final.frag.cg"),
        ):
            vs_text = (CG_DIR / vs_name).read_text(encoding="utf-8")
            fs_text = (CG_DIR / fs_name).read_text(encoding="utf-8")
            self.assertNotIn("_LocalFogColor", vs_text, f"{vs_name} must not bake fog color per vertex")
            self.assertIn("c.w / max(_LocalFogScale", vs_text, f"{vs_name} must pass linear view depth c.w")
            self.assertIn("_LocalFogColor", fs_text, f"{fs_name} must apply distance fog per pixel")
            self.assertIn("lerp(col, (half3)_LocalFogColor.rgb", fs_text, f"{fs_name} must lerp fog per pixel")

    def test_concrete_lean_fetches_and_skybox_procedural_vs_colors(self):
        # Concrete stays at <=3 non-dependent texture fetches (no tiled pore fetch thrashing SGX543 L1),
        # uses the contrast-preserving 2-MAD highlight knee (zero shadow lift), additive VS sun key,
        # concave cyan distance fog, and vertical ground fog.
        c_vs = (CG_DIR / "concrete-final.vert.cg").read_text(encoding="utf-8")
        c_fs = (CG_DIR / "concrete-final.frag.cg").read_text(encoding="utf-8")
        self.assertNotIn("_GlobalConcretePoreAlbedoTexture", c_fs)
        self.assertIn("o_amb_scaled", c_vs)
        self.assertIn("HAS__LightColor0", c_vs)
        self.assertIn("_LocalGroundFogZero", c_vs)
        self.assertIn("_LocalGroundFogScale", c_vs)
        self.assertNotIn("half(1.32) - half(0.32) * sc", c_fs)
        self.assertIn("col - ex * ex * half(0.36)", c_fs)
        self.assertIn("half(2.5) - half(1.5) * ft", c_fs)
        self.assertIn("HAS__LocalGroundFogColor", c_fs)
        # Skybox/Procedural binds _SkyTint/_GroundColor/_Exposure on VS only.
        s_vs = (CG_DIR / "skybox-procedural.vert.cg").read_text(encoding="utf-8")
        s_fs = (CG_DIR / "skybox-procedural.frag.cg").read_text(encoding="utf-8")
        self.assertIn("HAS__SkyTint", s_vs)
        self.assertIn("HAS__GroundColor", s_vs)
        self.assertIn("HAS__Exposure", s_vs)
        self.assertNotIn("HAS__SkyTint", s_fs)
        self.assertIn("o_horizon_exp", s_vs)
        self.assertIn("horizon_exp", s_fs)
        # Emissive shader passes linear depth from emissive.vert.cg for optional fog.
        e_vs = (CG_DIR / "emissive.vert.cg").read_text(encoding="utf-8")
        e_fs = (CG_DIR / "emissive.frag.cg").read_text(encoding="utf-8")
        self.assertIn("o_depth", e_vs)
        self.assertIn("HAS__UseFog", e_fs)
        self.assertIn("lerp(col, (half3)_LocalFogColor.rgb", e_fs)

    def test_ascii_half_texel_glyph_clamp_and_hdr_alpha_bloom_contracts(self):
        # post-ascii.frag.cg must clamp glyph_off to [0.5 * inv_stored, glyph_scale - 0.5 * inv_stored]
        # so bilinear _FontTexture sampling stays solid on box-drawing glyphs with zero neighbor bleed.
        ascii_fs = (CG_DIR / "post-ascii.frag.cg").read_text(encoding="utf-8")
        self.assertIn("inv_stored", ascii_fs)
        self.assertIn("half_texel", ascii_fs)
        self.assertIn("clamp(cell_frac * glyph_scale, half_texel", ascii_fs)

        # Core 3D opaque shaders pack HDR bloom weight into .a (concrete uses lowered 0.98/0.92/0.92
        # knee, crystal packs bevel glints above 0.96 + _ColorSwap spawn flash, skybox-emissive caps at 0.90).
        for name in (
            "concrete-final.frag.cg",
            "concrete-cutout-final.frag.cg",
        ):
            src = (CG_DIR / name).read_text(encoding="utf-8")
            self.assertIn("half3(0.98, 0.92, 0.92)", src, f"{name} must use lowered concrete bloom knee")
            self.assertIn("bloom_a", src, f"{name} must output packed bloom_a in .a")

        for name in (
            "crystal-final.frag.cg",
            "emissive.frag.cg",
            "monitor-screen.frag.cg",
            "police.frag.cg",
            "skybox-emissive.frag.cg",
            "skybox-procedural.frag.cg",
            "particle-crystal-final.frag.cg",
        ):
            src = (CG_DIR / name).read_text(encoding="utf-8")
            self.assertIn("bloom_a", src, f"{name} must output packed bloom_a in .a")

        sky_fs = (CG_DIR / "skybox-emissive.frag.cg").read_text(encoding="utf-8")
        self.assertIn("half(0.90)", sky_fs)

        crystal_fs = (CG_DIR / "crystal-final.frag.cg").read_text(encoding="utf-8")
        self.assertIn("HAS__DarkReflectionPower", crystal_fs)
        self.assertIn("env_band", crystal_fs)
        self.assertIn("HAS__HotswitchFocus", crystal_fs)
        self.assertIn("spos_diag", crystal_fs)
        for sym in ("HAS__ColorSwap", "HAS__ColorSwapFlag", "HAS__HDRPhase", "HAS__HDRPhaseB", "HAS__BlackFocus"):
            self.assertIn(sym, crystal_fs, f"crystal-final.frag.cg missing {sym}")
        self.assertIn("half(0.96)", crystal_fs)

        concrete_fs = (CG_DIR / "concrete-final.frag.cg").read_text(encoding="utf-8")
        for sym in ("HAS__ColorSwap", "HAS__ColorSwapFlag"):
            self.assertIn(sym, concrete_fs, f"concrete-final.frag.cg missing {sym}")

        particle_fs = (CG_DIR / "particle-crystal-final.frag.cg").read_text(encoding="utf-8")
        self.assertIn("half3(0.88, 0.85, 0.85)", particle_fs)

        unlit_fs = (CG_DIR / "unlit-color.frag.cg").read_text(encoding="utf-8")
        self.assertIn("bloom_a", unlit_fs)
        trail_fs = (CG_DIR / "trail-dist-alpha.frag.cg").read_text(encoding="utf-8")
        for sym in ("HAS__CStart", "HAS__CEnd", "HAS__PStart", "HAS__PEnd"):
            self.assertIn(sym, trail_fs)
        self.assertEqual(trail_fs.count("tex2D("), 0)

        glitch_fs = (CG_DIR / "post-displacement-glitch.frag.cg").read_text(encoding="utf-8")
        for sym in ("_DisplacementMap", "_DisplacementPower", "_Power", "saturate(uv + off)"):
            self.assertIn(sym, glitch_fs)
        self.assertFalse((CG_DIR / "post-red-effect.frag.cg").exists(),
                         "obsolete post-red-effect.frag.cg must be deleted")
        typo_fs = (CG_DIR / "typogenic-font.frag.cg").read_text(encoding="utf-8")
        self.assertIn("title_w", typo_fs)
        self.assertIn("halo_a", typo_fs)

        # Glossy obsidian held weapons crush flat faces to pure black (-0.08) and pack specular
        # bevel glints into bloom_a (written via blend_alpha=One:Zero while RGB is opaque One:Zero).
        bc_fs = (CG_DIR / "black-crystal.frag.cg").read_text(encoding="utf-8")
        self.assertIn("half3(0.08, 0.08, 0.08)", bc_fs)
        self.assertIn("env_band", bc_fs)
        self.assertIn("bloom_a", bc_fs)
        self.assertIn("return half4(col, bloom_a);", bc_fs)
        for name in ("glass-forward.frag.cg", "glass-final.frag.cg"):
            src = (CG_DIR / name).read_text(encoding="utf-8")
            self.assertIn("bloom_a", src, f"{name} must pack dynamic bloom_a (not constant 1.0)")

        # Dual-Kawase bloom passes 1/2/3/4 use vita-bloom-blur.vert.cg to precompute all 4 non-dependent
        # tap UVs from VS _Offsets (fixing the real-Vita defines:none FP bug on BlurAndFlares).
        entries, _files = _parse_manifest(MANIFEST)
        for pa in (1, 2, 3, 4):
            vs_list = [vs for sh, p, _kws, vs, _fs, _bl in entries
                       if sh == "Hidden/BlurAndFlares" and p == pa]
            self.assertEqual(vs_list, ["vita-bloom-blur.vert.cg"], f"BlurAndFlares pass {pa} must use vita-bloom-blur.vert.cg")
        blur_vs = (CG_DIR / "vita-bloom-blur.vert.cg").read_text(encoding="utf-8")
        self.assertIn("HAS__Offsets", blur_vs)
        self.assertIn("HAS__MainTex_TexelSize", blur_vs)
        for tc in ("TEXCOORD0", "TEXCOORD1", "TEXCOORD2", "TEXCOORD3"):
            self.assertIn(tc, blur_vs)

        # Dual-Kawase bloom shaders stay lean (4 non-dependent taps down/up, 2 taps 3D composite,
        # 3 taps dual-scale menu/ASCII composite, no pow/rsqrt/clip).
        for name, max_taps in (
            ("vita-bloom-down0-3d.frag.cg", 4),
            ("vita-bloom-down0.frag.cg", 4),
            ("vita-bloom-down1.frag.cg", 4),
            ("vita-bloom-up.frag.cg", 4),
            ("vita-bloom-composite.frag.cg", 2),
            ("vita-bloom-menu-composite.frag.cg", 3),
        ):
            src = (CG_DIR / name).read_text(encoding="utf-8")
            code = "\n".join(line.split("//", 1)[0] for line in src.splitlines())
            self.assertEqual(len(re.findall(r"\btex2D\s*\(", code)), max_taps, name)
            self.assertNotRegex(code, r"\b(?:pow|rsqrt|clip)\s*\(", name)
        down0_3d = (CG_DIR / "vita-bloom-down0-3d.frag.cg").read_text(encoding="utf-8")
        self.assertIn("s0.rgb * s0.a", down0_3d)
        self.assertIn("half(0.88)", down0_3d)
        self.assertIn("half(0.72)", down0_3d)
        self.assertIn("TEXCOORD3", down0_3d)
        self.assertIn("half(0.0));", down0_3d)
        self.assertNotIn("if (", down0_3d)
        self.assertNotIn("HAS_", down0_3d, "BlurAndFlares pass 1 reflects zero FP uniforms")
        down0 = (CG_DIR / "vita-bloom-down0.frag.cg").read_text(encoding="utf-8")
        self.assertIn("TEXCOORD3", down0)
        self.assertIn("lerp(avg, peak, half(0.85))", down0)
        self.assertIn("hdr_boost", down0)
        self.assertIn("red_hit", down0)
        self.assertIn("half(0.02)", down0)
        self.assertIn("half(4.5)", down0)
        self.assertIn("(r0 + r1 + r2 + r3) * half(0.25)", down0)
        self.assertNotIn("r_max", down0, "down0 must not max-dilate red ASCII glyphs")
        self.assertIn("half3(0.28, 0.005, 0.022)", down0)
        self.assertIn("half(1.0));", down0)
        self.assertNotIn("if (", down0)
        down1 = (CG_DIR / "vita-bloom-down1.frag.cg").read_text(encoding="utf-8")
        self.assertNotIn("red_dom", down1, "down1 must stay pure 4-tap average without red max dilation")
        self.assertIn("c * half(0.25)", down1)
        self.assertNotIn("HAS_", down1, "BlurAndFlares pass 3 reflects zero FP uniforms")
        comp = (CG_DIR / "vita-bloom-composite.frag.cg").read_text(encoding="utf-8")
        self.assertIn("tex2D(_MainTex, uv)", comp)
        self.assertIn("tex2D(_LowRez, uv)", comp)
        self.assertIn("half(1.15) - half(0.35) * scene", comp)
        self.assertIn("half(0.78) + col * (half(0.66) - half(0.44) * col)", comp)
        self.assertIn("half3(0.17, 0.35, 0.45)", comp)
        self.assertIn("_Offsets.y", comp)
        mcomp = (CG_DIR / "vita-bloom-menu-composite.frag.cg").read_text(encoding="utf-8")
        self.assertIn("tex2D(_MainTex, uv)", mcomp)
        self.assertIn("tex2D(_LowRez, uv)", mcomp)
        self.assertIn("tex2D(_FgOverlap, uv)", mcomp)
        self.assertIn("HAS__FgOverlap_ST", mcomp)
        self.assertIn("red_px", mcomp)
        self.assertIn("half3(1.65, 0.025, 0.22)", mcomp)
        self.assertNotIn("half(3.0) - half(2.0) * col", mcomp)
        self.assertNotIn("half(0.78) + col *", mcomp)
        menu_p9 = [(vs, fs) for sh, pa, _kws, vs, fs, _bl in entries
                   if sh == "Hidden/Dof/DepthOfFieldHdr" and pa == 9]
        self.assertEqual(menu_p9, [("blit.vert.cg", "vita-bloom-menu-composite.frag.cg")])

        # Transparent 3D alpha-blended shaders with mask=15 preserve sceneRT.a via blend_alpha=Zero:One.
        manifest_text = MANIFEST.read_text(encoding="utf-8")
        for sh in (
            "XULM/Concrete AlphaBlend 0.2",
            "XULM/Dogball - forever 0.1",
            "ProBuilder/UnlitVertexColor",
        ):
            self.assertIn(f"{sh}\t", manifest_text)
        self.assertGreaterEqual(manifest_text.count("blend_alpha=Zero:One"), 6)

    def test_post_replay_effect_program_covers_mosaic_gradient_and_red_boost(self):
        entries, _files = _parse_manifest(MANIFEST)
        replay_p0 = [fs for sh, pa, _kws, _vs, fs, _bl in entries
                     if sh == "XULM/postprocess/postReplayEffect" and pa == 0]
        self.assertEqual(replay_p0, ["post-replay-effect.frag.cg"])
        glitch_p0 = [fs for sh, pa, _kws, _vs, fs, _bl in entries
                     if sh == "XULM/postprocess/displacementGlitch" and pa == 0]
        self.assertEqual(glitch_p0, ["post-displacement-glitch.frag.cg"])
        for suffix in ("first pass", "second pass"):
            trail_p0 = [(vs, fs, bl) for sh, pa, _kws, vs, fs, bl in entries
                        if sh == f"SUPERHOT/Transparency/Emissive Distance-based Transparency ({suffix})" and pa == 0]
            self.assertEqual(len(trail_p0), 1)
            self.assertEqual(trail_p0[0][0], "trail-dist-alpha.vert.cg")
            self.assertEqual(trail_p0[0][1], "trail-dist-alpha.frag.cg")
            self.assertEqual(trail_p0[0][2].get("blend_alpha"), "SrcAlpha:One")
        unlit_p0 = [bl for sh, pa, _kws, _vs, _fs, bl in entries
                    if sh == "XULM/Unlit 2-sided" and pa == 0]
        self.assertEqual(len(unlit_p0), 1)
        self.assertEqual(unlit_p0[0].get("blend_alpha"), "One:Zero")
        src = (CG_DIR / "post-replay-effect.frag.cg").read_text(encoding="utf-8")
        for sym in ("_MainTex", "_GradientMap", "_GradientMapPower", "_FactorX", "_FactorY",
                    "_RedPower", "_EnemyRedPower", "_GlobalPower"):
            self.assertIn(sym, src)
        self.assertNotRegex(src, r"\bHAS__GradientMap\b", "sampler2D uniforms never get HAS_* defines")

    def test_vita_shader_parity_contracts(self):
        entries, _files = _parse_manifest(MANIFEST)
        by_sp = {(sh, pa): (vs, fs, bl) for sh, pa, _kws, vs, fs, bl in entries}

        # Batch 1: Post-process replacements & SH/Text Shader.
        self.assertEqual(by_sp[("XULM/postprocess/redPunchEffect", 0)][1], "post-red-punch.frag.cg")
        self.assertEqual(by_sp[("XULM/postprocess/redEnding", 0)][1], "post-red-punch.frag.cg")
        self.assertEqual(by_sp[("XULM/postprocess/RealRedEnding", 0)][1], "post-real-red-ending.frag.cg")
        self.assertEqual(by_sp[("XULM/postprocess/postDywanyEffect", 0)][1], "post-dywany.frag.cg")

        rp = (CG_DIR / "post-red-punch.frag.cg").read_text(encoding="utf-8")
        for sym in ("_MainTex", "_GradientMap", "_FactorX", "_FactorY", "_GlobalScreenWidth",
                    "_GlobalScreenHeight", "_GradientMapPower", "_RedPower", "_EnemyRedPower", "_Power"):
            self.assertIn(sym, rp)
        rre = (CG_DIR / "post-real-red-ending.frag.cg").read_text(encoding="utf-8")
        for sym in ("_MainTex", "_CrystalMask", "_VignetteMask", "_GlobalGlitchMap",
                    "_GlobalUnscaledTime", "_Power"):
            self.assertIn(sym, rre)
        dyw = (CG_DIR / "post-dywany.frag.cg").read_text(encoding="utf-8")
        for sym in ("_MainTex", "_GradientMap", "_GradientMapPower", "_GlobalPower", "HAS_color"):
            self.assertIn(sym, dyw)
        mi = (CG_DIR / "post-menu-image.frag.cg").read_text(encoding="utf-8")
        mi_code = "\n".join(l.split("//", 1)[0] for l in mi.splitlines())
        for sym in ("0.666666687", "0.75", "_FishEyeIntensityX", "_FishEyeIntensityY",
                    "0.15625", "1.0 - (warped.y - _EndY)", "saturate(inside * power)"):
            self.assertIn(sym, mi_code)
        self.assertNotIn("img.a", mi_code)
        sht = (CG_DIR / "sh-text.frag.cg").read_text(encoding="utf-8")
        self.assertIn("half4(color.rgb * a, color.a)", sht)
        self.assertEqual(by_sp[("SH/Text Shader", 0)][:2], ("unlit-tex-vcolor.vert.cg", "sh-text.frag.cg"))
        supert = (CG_DIR / "superhot-text.frag.cg").read_text(encoding="utf-8")
        self.assertIn("half4(color.rgb, color.a * a)", supert)
        self.assertEqual(by_sp[("SUPERHOT/Text Shader", 0)][:2], ("unlit-tex-vcolor.vert.cg", "superhot-text.frag.cg"))

        # Batch 2: SUPERHOT/Phong, Generic Crystal, Concrete secret-terminal hover.
        self.assertEqual(by_sp[("SUPERHOT/Phong", 0)][:2], ("phong-fwd.vert.cg", "phong-fwd.frag.cg"))
        self.assertEqual(by_sp[("SUPERHOT/Phong", 3)][:2], ("phong-final.vert.cg", "phong-final.frag.cg"))
        for name in ("phong-final.frag.cg", "phong-fwd.frag.cg"):
            src = (CG_DIR / name).read_text(encoding="utf-8")
            for sym in ("_DiffusePower", "_Contrast", "_Brightness", "_RampSize", "_RampColor",
                        "_RampPower", "_ReflectionPower", "_LocalFogColor", "_LocalGroundFogColor"):
                self.assertIn(sym, src, f"{name} missing {sym}")
        for name in ("phong-final.vert.cg", "phong-fwd.vert.cg"):
            src = (CG_DIR / name).read_text(encoding="utf-8")
            for sym in ("_CameraForward", "_LocalShowFog", "_LocalShowGroundFog", "_LocalGroundFogZero"):
                self.assertIn(sym, src, f"{name} missing {sym}")

        crys_fs = (CG_DIR / "crystal-final.frag.cg").read_text(encoding="utf-8")
        for sym in ("_GradientMap", "_UseGradientMap", "_GlobalGlitchMap", "_GlobalRedvisionPassPower",
                    "_IsEnemy", "_BlackFocus", "_HotswitchFocus", "_GlobalUnscaledTime"):
            self.assertIn(sym, crys_fs)
        for name in ("crystal-final.vert.cg", "fov-indep-final.vert.cg"):
            src = (CG_DIR / name).read_text(encoding="utf-8")
            for sym in ("_LocalShowGroundFog", "_LocalGroundFogZero", "_LocalGroundFogScale", "_LocalGroundFogColor"):
                self.assertIn(sym, src, f"{name} missing {sym}")

        conc_vs = (CG_DIR / "concrete-final.vert.cg").read_text(encoding="utf-8")
        conc_fs = (CG_DIR / "concrete-final.frag.cg").read_text(encoding="utf-8")
        self.assertIn("_DetailTexStub_ST", conc_vs)
        self.assertIn("o_uv_code", conc_vs)
        for sym in ("_GlobalCodeTexture", "_HoverAvailable", "_Hover", "if (h_avail + h_act > half(0.001))"):
            self.assertIn(sym, conc_fs)

        # Batch 3: Police, Monitor screen, Dogball simple, Overlay Blur/Bloom, Katana Trail, Emissive, ProBuilder Diffuse.
        for pa in (0, 3):
            self.assertEqual(by_sp[("XULM/Self illumin + diffuse + NOFOG + POLICE", pa)][:2],
                             ("police.vert.cg", "police.frag.cg"))
            self.assertEqual(by_sp[("XULM/Monitor screen (from custom texture)", pa)][:2],
                             ("monitor-screen.vert.cg", "monitor-screen.frag.cg"))
        pol_fs = (CG_DIR / "police.frag.cg").read_text(encoding="utf-8")
        self.assertIn("_Time.y * 30.0", pol_fs)
        self.assertIn("bloom_a", pol_fs)

        mon_vs = (CG_DIR / "monitor-screen.vert.cg").read_text(encoding="utf-8")
        mon_fs = (CG_DIR / "monitor-screen.frag.cg").read_text(encoding="utf-8")
        for sym in ("0.1323", "w.y * 7.0 + w.z * 1.3", "_LocalShowFog", "_LocalShowGroundFog",
                    "_NumX", "_NumY", "_PlaybackSpeed", "_GlobalScaledTime", "_TimeOffset",
                    "_PositionOffset", "_GlobalUnscaledTime", "o_uv0", "o_uv1"):
            self.assertIn(sym, mon_vs)
        for sym in ("tex2D(_MainTex, uv0)", "tex2D(_MainTex, uv1)",
                    "_LocalFogColor", "_LocalGroundFogColor", "bloom_a"):
            self.assertIn(sym, mon_fs)
        mon_fs_code = "\n".join(l.split("//", 1)[0] for l in mon_fs.splitlines())
        self.assertNotRegex(mon_fs_code, r"\b(?:sin|cos|floor|rsqrt|pow)\s*\(")

        for pa in (0, 3):
            self.assertEqual(by_sp[("XULM/Dogball - simple 0.1", pa)][:2],
                             ("dogball-simple.vert.cg", "dogball-simple.frag.cg"))
        db_vs = (CG_DIR / "dogball-simple.vert.cg").read_text(encoding="utf-8")
        db_fs = (CG_DIR / "dogball-simple.frag.cg").read_text(encoding="utf-8")
        self.assertIn("_ProjectionParams", db_vs)
        self.assertLess(db_fs.index("tex2D(_NoiseTex"), db_fs.index("clip("),
                        "dogball-simple.frag.cg must fetch _NoiseTex before clip() for dep=0")

        self.assertEqual(by_sp[("SUPERHOT/Overlay/Blur", 0)][:2], ("overlay-blur.vert.cg", "overlay-blur.frag.cg"))
        self.assertEqual(by_sp[("SUPERHOT/Overlay/Bloom", 0)][:2], ("overlay-bloom.vert.cg", "overlay-bloom.frag.cg"))
        for name in ("overlay-blur.frag.cg", "overlay-bloom.frag.cg"):
            code = "\n".join(l.split("//", 1)[0] for l in (CG_DIR / name).read_text(encoding="utf-8").splitlines())
            self.assertEqual(len(re.findall(r"\btex2D\s*\(", code)), 5, name)
            self.assertIn("TEXCOORD4", code, name)

        for sh in ("SUPERHOT/Transparency/Katana Trail (first pass)",
                   "SUPERHOT/Transparency/Katana Trail (second pass)"):
            self.assertEqual(by_sp[(sh, 2)][:2], ("katana-trail.vert.cg", "katana-trail.frag.cg"))
        kt_vs = (CG_DIR / "katana-trail.vert.cg").read_text(encoding="utf-8")
        kt_fs = (CG_DIR / "katana-trail.frag.cg").read_text(encoding="utf-8")
        for sym in ("_ParentA", "_ParentB"):
            self.assertIn(sym, kt_vs)
        for sym in ("_Circumradius", "_Distance", "col.a * half(2.0)"):
            self.assertIn(sym, kt_fs)

        em_vs = (CG_DIR / "emissive.vert.cg").read_text(encoding="utf-8")
        em_fs = (CG_DIR / "emissive.frag.cg").read_text(encoding="utf-8")
        self.assertIn("_LocalShowGroundFog", em_vs)
        self.assertIn("_LocalGroundFogColor", em_fs)
        self.assertIn("_GlobalRedvisionPassPower", em_fs)

        self.assertEqual(by_sp[("ProBuilder/Diffuse Vertex Color", 0)][:2],
                         ("probuilder-diffuse.vert.cg", "probuilder-diffuse-fwd.frag.cg"))
        self.assertEqual(by_sp[("ProBuilder/Diffuse Vertex Color", 3)][:2],
                         ("probuilder-diffuse.vert.cg", "probuilder-diffuse-final.frag.cg"))
        for name in ("probuilder-diffuse-final.frag.cg", "probuilder-diffuse-fwd.frag.cg"):
            src = (CG_DIR / name).read_text(encoding="utf-8")
            self.assertIn("_LocalFogColor", src)
            self.assertIn("_LocalGroundFogColor", src)

    def test_post_static_and_mosaic_static_match_stock_ripple_and_mosaic_contracts(self):
        entries, _files = _parse_manifest(MANIFEST)
        static_p0 = [fs for sh, pa, _kws, _vs, fs, _bl in entries
                     if sh == "XULM/postprocess/Static" and pa == 0]
        self.assertEqual(static_p0, ["post-static.frag.cg"])
        mosaic_static_p0 = [fs for sh, pa, _kws, _vs, fs, _bl in entries
                            if sh == "XULM/postprocess/mosaic Static" and pa == 0]
        self.assertEqual(mosaic_static_p0, ["post-mosaic-static.frag.cg"])

        static_src = (CG_DIR / "post-static.frag.cg").read_text(encoding="utf-8")
        static_code = "\n".join(line.split("//", 1)[0] for line in static_src.splitlines())
        for sym in (
            "_MainTex",
            "HAS__GlobalUnscaledTime",
            "HAS__Power",
            "HAS__SinPower",
            "HAS__SinScale",
            "HAS__SinOffset",
            "HAS__YOffset",
            "HAS__WavePeak",
            "HAS__TimePower",
        ):
            self.assertIn(sym, static_src, f"post-static.frag.cg missing {sym}")
        # Must reproduce stock ripple + vertical _YOffset jolt, never fake noise grain.
        self.assertNotIn("43758.5453", static_code)
        self.assertNotIn("78.233", static_code)
        self.assertNotRegex(static_code, r"\bpow\s*\(", "use FP16 multiply chain instead of pow()")
        self.assertIn("d * d2 * d4 * d8", static_code)
        self.assertIn("disp - trunc(disp)", static_code)
        self.assertIn("power >= half(0.999)", static_code)

        ms_src = (CG_DIR / "post-mosaic-static.frag.cg").read_text(encoding="utf-8")
        ms_code = "\n".join(line.split("//", 1)[0] for line in ms_src.splitlines())
        for sym in (
            "_MainTex",
            "HAS__GlobalScreenWidth",
            "HAS__GlobalScreenHeight",
            "HAS__GlobalUnscaledTime",
            "HAS__Power",
        ):
            self.assertIn(sym, ms_src, f"post-mosaic-static.frag.cg missing {sym}")
        self.assertNotIn("43758.5453", ms_code)
        self.assertEqual(len(re.findall(r"\btex2D\s*\(", ms_code)), 1)

    def test_zero_alpha_fragment_shaders_never_inherit_src_alpha_blend(self):
        # Black Crystal Always On Top pass 1 serializes Blend SrcAlpha OneMinusSrcAlpha in Unity,
        # while black-crystal.frag.cg outputs bloom_a (0.0 on flat faces, >0 on specular bevels)
        # under Vita HDR-in-alpha bloom. It must explicitly override color blend to One:Zero
        # (100% opaque RGB so held weapons never turn invisible!) and alpha blend to One:Zero
        # (writes bevel bloom_a cleanly while flat faces write 0.0), while depth-only passes 0/2/3
        # keep their transparent-zero pass blend intact.
        entries, _files = _parse_manifest(MANIFEST)
        by_shader_pass = {(sh, pa): (vs, fs, bl) for sh, pa, _kws, vs, fs, bl in entries}

        bc_shader = "XULM/FULL FORWARD/Black Crystal OPAQUE Fragment Always On Top FOV INDEPENDENT"
        bc_vs, bc_fs, bc_bl = by_shader_pass[(bc_shader, 1)]
        self.assertEqual((bc_vs, bc_fs), ("fov-indep-lit.vert.cg", "black-crystal.frag.cg"))
        self.assertIsNotNone(bc_bl, "Black Crystal pass 1 must override Unity's SrcAlpha blend")
        self.assertEqual(bc_bl.get("blend"), "One:Zero")
        self.assertEqual(bc_bl.get("blend_alpha"), "One:Zero")
        for depth_pass in (0, 2, 3):
            _vs, fs, bl = by_shader_pass[(bc_shader, depth_pass)]
            self.assertEqual(fs, "transparent-zero.frag.cg")
            self.assertIsNone(bl, f"Black Crystal depth/no-op pass {depth_pass} must keep pass blend")

        # XULM/Concrete AlphaBlend 0.2 pass 1 serializes Blend SrcAlpha One (cm=14); overriding
        # to blend=One:One blend_alpha=Zero:One keeps additive light from being multiplied by 0.0
        # under forward-add.frag.cg's hardcoded alpha=0.0.
        ca_vs, ca_fs, ca_bl = by_shader_pass[("XULM/Concrete AlphaBlend 0.2", 1)]
        self.assertEqual((ca_vs, ca_fs), ("forward-lit.vert.cg", "forward-add.frag.cg"))
        self.assertIsNotNone(ca_bl, "Concrete AlphaBlend pass 1 must override SrcAlpha:One blend")
        self.assertEqual(ca_bl.get("blend"), "One:One")
        self.assertEqual(ca_bl.get("blend_alpha"), "Zero:One")

        # Every non-depth-only .frag.cg in cg-programs.txt whose return hardcodes alpha=0.0 must
        # either specify an explicit non-SrcAlpha blend= + blend_alpha= override or be in the
        # audited non-SrcAlpha pass allowlist (or use transparent-zero.frag.cg).
        frag_zero_alpha = {}
        for path in sorted(CG_DIR.glob("*.frag.cg")):
            code = "\n".join(line.split("//", 1)[0] for line in path.read_text(encoding="utf-8").splitlines())
            frag_zero_alpha[path.name] = bool(HARDCODED_ZERO_ALPHA_RETURN_RE.search(code))
        self.assertTrue(frag_zero_alpha["forward-add.frag.cg"])

        allowlisted_seen = set()
        for sh, pa, _kws, _vs, fs, bl in entries:
            if not frag_zero_alpha.get(fs, False):
                continue
            if fs == "transparent-zero.frag.cg":
                continue
            if bl is not None:
                self.assertIn("blend_alpha", bl, f"{sh} pass {pa} ({fs}) must set blend_alpha=")
                self.assertNotIn(
                    "SrcAlpha",
                    bl["blend"],
                    f"{sh} pass {pa} ({fs}) outputs alpha=0.0 and must not use SrcAlpha in blend={bl['blend']}",
                )
            else:
                self.assertIn(
                    (sh, pa),
                    ZERO_ALPHA_VERIFIED_PASS_ALLOWLIST,
                    f"{sh} pass {pa} ({fs}) hardcodes alpha=0.0 without a non-SrcAlpha blend= override",
                )
                allowlisted_seen.add((sh, pa))
        self.assertEqual(
            allowlisted_seen,
            ZERO_ALPHA_VERIFIED_PASS_ALLOWLIST,
            "stale entries in ZERO_ALPHA_VERIFIED_PASS_ALLOWLIST",
        )

    def test_ground_fog_uses_symmetric_cubic_band_and_hdr_boost(self):
        # Stock PC ground fog is a symmetric cubic band centered at _LocalGroundFogZero:
        #   t = abs(_LocalGroundFogZero - w.y) / _LocalGroundFogScale
        #   gf = (1 - saturate(t^3)) * show_fog * _LocalShowGroundFog
        #   hdr_mult = 1 + 5 * gf^2 * _LocalGroundFogColor.a
        # Never regress to a one-sided linear half-space saturate((_LocalGroundFogZero - w.y) / scale).
        vs_with_zero = []
        fs_with_color = []
        for path in sorted(CG_DIR.glob("*.cg")):
            code = "\n".join(line.split("//", 1)[0] for line in path.read_text(encoding="utf-8").splitlines())
            if "_LocalGroundFogZero" in code:
                vs_with_zero.append((path.name, code))
                self.assertNotIn(
                    "saturate((_LocalGroundFogZero -",
                    code,
                    f"{path.name} must not clamp one-sided (_LocalGroundFogZero - w.y)",
                )
                if "_LocalGroundFogColor" in code:
                    # VS-only ground-fog shader (crystal-final / fov-indep-final).
                    self.assertIn("abs(_LocalGroundFogZero -", code, f"{path.name} must use symmetric abs()")
                    self.assertIn("gf_t * gf_t * gf_t", code, f"{path.name} must use cubic falloff")
                    self.assertIn("_LocalGroundFogColor.a", code, f"{path.name} must apply HDR alpha boost")
                else:
                    # VS -> FS split shader: outputs unclamped signed gf_u (2.0 when disabled) for exact per-pixel FS band.
                    self.assertIn("float gf_u = (show_gf > 0.5)", code, f"{path.name} must output signed gf_u")
                    self.assertIn("(_LocalGroundFogZero - w.y) / max(abs(_LocalGroundFogScale)", code, path.name)
            elif "_LocalGroundFogColor" in code:
                fs_with_color.append((path.name, code))
                self.assertIn("saturate(abs(", code, f"{path.name} must evaluate symmetric abs() per pixel")
                self.assertIn("gf_t * gf_t * gf_t", code, f"{path.name} must evaluate cubic falloff per pixel")
                self.assertIn("_LocalGroundFogColor.a", code, f"{path.name} must apply HDR alpha boost")
        self.assertEqual(
            {name for name, _ in vs_with_zero},
            {
                "concrete-cutout-final.vert.cg",
                "concrete-final.vert.cg",
                "crystal-final.vert.cg",
                "emissive.vert.cg",
                "fov-indep-final.vert.cg",
                "monitor-screen.vert.cg",
                "phong-final.vert.cg",
                "phong-fwd.vert.cg",
                "probuilder-diffuse.vert.cg",
            },
        )
        self.assertEqual(
            {name for name, _ in fs_with_color},
            {
                "concrete-cutout-final.frag.cg",
                "concrete-final.frag.cg",
                "emissive.frag.cg",
                "monitor-screen.frag.cg",
                "phong-final.frag.cg",
                "phong-fwd.frag.cg",
                "probuilder-diffuse-final.frag.cg",
                "probuilder-diffuse-fwd.frag.cg",
            },
        )

    def test_pack_py_validates_manifest_and_digest(self):
        pack = _find_radical_pack_module()
        if pack is None:
            self.skipTest("Radical checkout not found for tools/recovered/pack.py validation")
        files = pack.cg_program_files(MANIFEST)
        digest = pack.cg_programs_digest(MANIFEST)
        self.assertEqual(len(files), len(list(CG_DIR.glob("*.cg"))))
        self.assertRegex(digest, r"^[0-9a-f]{64}$")


if __name__ == "__main__":
    unittest.main()
