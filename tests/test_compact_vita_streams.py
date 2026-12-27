"""Unit tests for PS Vita .resS Cubemap compaction and .resource tail trimming."""

import hashlib
import struct
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "tools"))
import compact_vita_streams as cvs  # noqa: E402
import stream_audio  # noqa: E402


def _node(m_type, m_name, byte_size=-1, meta=0, children=None):
    return SimpleNamespace(
        m_Type=m_type,
        m_Name=m_name,
        m_ByteSize=byte_size,
        m_MetaFlag=meta,
        m_Children=children or [],
    )


def _cubemap_typetree(offset_size=8):
    """Minimal Unity 2020.3 Cubemap typetree matching the real layout through m_StreamData."""
    return _node("Cubemap", "Base", children=[
        _node("string", "m_Name", children=[
            _node("Array", "Array", meta=cvs.ALIGN_FLAG, children=[
                _node("int", "size", 4),
                _node("char", "data", 1),
            ]),
        ]),
        _node("int", "m_ForcedFallbackFormat", 4),
        _node("bool", "m_DownscaleFallback", 1),
        _node("bool", "m_IsAlphaChannelOptional", 1, meta=cvs.ALIGN_FLAG),
        _node("int", "m_Width", 4),
        _node("vector", "m_PlatformBlob", children=[
            _node("Array", "Array", meta=cvs.ALIGN_FLAG, children=[
                _node("int", "size", 4),
                _node("UInt8", "data", 1),
            ]),
        ]),
        _node("TypelessData", "image data", meta=cvs.ALIGN_FLAG, children=[
            _node("int", "size", 4),
            _node("UInt8", "data", 1),
        ]),
        _node("StreamingInfo", "m_StreamData", children=[
            _node("UInt64" if offset_size == 8 else "unsigned int", "offset", offset_size),
            _node("unsigned int", "size", 4),
            _node("string", "path", children=[
                _node("Array", "Array", meta=cvs.ALIGN_FLAG, children=[
                    _node("int", "size", 4),
                    _node("char", "data", 1),
                ]),
            ]),
        ]),
    ])


def _pack_aligned_bytes(b: bytes) -> bytes:
    pad = (-len(b)) & 3
    return struct.pack("<I", len(b)) + b + (b"\0" * pad)


def _build_cubemap_blob(name: str, offset: int, size: int, path: str, *,
                        platform_blob: bytes = b"", offset_size: int = 8) -> tuple[bytes, int]:
    buf = bytearray()
    buf += _pack_aligned_bytes(name.encode("utf-8"))
    buf += struct.pack("<iBB2x", 4, 0, 0)
    buf += struct.pack("<i", 128)
    buf += _pack_aligned_bytes(platform_blob)
    buf += _pack_aligned_bytes(b"")  # empty inline image data
    offset_pos = len(buf)
    buf += struct.pack("<Q" if offset_size == 8 else "<I", offset)
    buf += struct.pack("<I", size)
    buf += _pack_aligned_bytes(path.encode("utf-8"))
    return bytes(buf), offset_pos


def _tex_record(file: str, path_id: int, stream_path: str, offset: int, size: int):
    asset = SimpleNamespace(
        data_kind=1,
        stream_path=stream_path,
        data_offset=offset,
        data_size=size,
    )
    return SimpleNamespace(file=file, path_id=path_id, asset=asset)


class CompactVitaStreamsTests(unittest.TestCase):
    def test_find_cubemap_stream_offset_field_64_and_32(self):
        for offset_size in (8, 4):
            blob, expected_pos = _build_cubemap_blob(
                "ReflectionProbe-0", 44739456, 131232, "sharedassets10.assets.resS",
                platform_blob=b"\x01\x02\x03", offset_size=offset_size,
            )
            sd = {"offset": 44739456, "size": 131232, "path": "sharedassets10.assets.resS"}
            rel_pos, fsize = cvs.find_cubemap_stream_offset_field(blob, sd, _cubemap_typetree(offset_size))
            self.assertEqual((rel_pos, fsize), (expected_pos, offset_size))

        # Mismatched expected metadata must fail loudly rather than patch wrong bytes.
        blob, _ = _build_cubemap_blob("Probe", 100, 64, "a.resS")
        with self.assertRaisesRegex(ValueError, "m_StreamData mismatch"):
            cvs.find_cubemap_stream_offset_field(
                blob, {"offset": 104, "size": 64, "path": "a.resS"}, _cubemap_typetree(8),
            )

    def test_plan_compaction_rules_a_and_b(self):
        with tempfile.TemporaryDirectory() as tmp:
            data = Path(tmp)
            # 1. Compactable .resS: 2 substituted Texture2Ds + 2 Cubemaps at tail.
            (data / "sharedassets10.assets.resS").write_bytes(b"\0" * 1000)
            # 2. Non-compactable .resS: has a Mesh alongside substituted Texture2D.
            (data / "mixed.assets.resS").write_bytes(b"\0" * 1000)
            # 3. Already-compact .resS: Cubemap only, no substituted Texture2Ds.
            (data / "level0.resS").write_bytes(b"\0" * 128)
            # 4. Video-tail trimmable resources.resource: AudioClips [0..600), VideoClips [600..1000).
            (data / "resources.resource").write_bytes(b"A" * 600 + b"V" * 400)
            # 5. Non-trimmable .resource: VideoClip before AudioClip.
            (data / "interleaved.resource").write_bytes(b"V" * 200 + b"A" * 300)

            manifest = SimpleNamespace(textures=[
                _tex_record("sharedassets10.assets", 1, "sharedassets10.assets.resS", 0, 400),
                _tex_record("sharedassets10.assets", 2, "sharedassets10.assets.resS", 400, 400),
                _tex_record("mixed.assets", 1, "mixed.assets.resS", 0, 500),
            ])
            inv = {
                "streams": [
                    {"file": "sharedassets10.assets", "path_id": 1, "class": "Texture2D",
                     "path": "sharedassets10.assets.resS", "offset": 0, "size": 400},
                    {"file": "sharedassets10.assets", "path_id": 2, "class": "Texture2D",
                     "path": "sharedassets10.assets.resS", "offset": 400, "size": 400},
                    {"file": "sharedassets10.assets", "path_id": 280, "class": "Cubemap",
                     "path": "sharedassets10.assets.resS", "offset": 800, "size": 100},
                    {"file": "sharedassets10.assets", "path_id": 281, "class": "Cubemap",
                     "path": "sharedassets10.assets.resS", "offset": 900, "size": 100},
                    {"file": "mixed.assets", "path_id": 1, "class": "Texture2D",
                     "path": "mixed.assets.resS", "offset": 0, "size": 500},
                    {"file": "mixed.assets", "path_id": 9, "class": "Mesh",
                     "path": "mixed.assets.resS", "offset": 500, "size": 500},
                    {"file": "level0", "path_id": 1, "class": "Cubemap",
                     "path": "level0.resS", "offset": 0, "size": 128},
                    {"file": "resources.assets", "path_id": 10, "class": "AudioClip",
                     "path": "resources.resource", "offset": 0, "size": 600},
                    {"file": "resources.assets", "path_id": 20, "class": "VideoClip",
                     "path": "resources.resource", "offset": 600, "size": 400},
                    {"file": "resources.assets", "path_id": 30, "class": "VideoClip",
                     "path": "interleaved.resource", "offset": 0, "size": 200},
                    {"file": "resources.assets", "path_id": 31, "class": "AudioClip",
                     "path": "interleaved.resource", "offset": 200, "size": 300},
                ]
            }

            compact_plan, trim_plan = cvs.plan_compaction(manifest, inv, data, skippable=[])
            self.assertEqual([c["stream_name"] for c in compact_plan], ["sharedassets10.assets.resS"])
            item = compact_plan[0]
            # 100 bytes aligned up to 16 -> 112, then 100 bytes -> 212 total.
            self.assertEqual(item["ranges"], [(800, 100, 0), (900, 100, 112)])
            self.assertEqual(item["new_size"], 212)
            self.assertEqual([(c["path_id"], c["new_offset"]) for c in item["cubemaps"]],
                             [(280, 0), (281, 112)])

            self.assertEqual([t["stream_name"] for t in trim_plan], ["resources.resource"])
            self.assertEqual(trim_plan[0]["keep_size"], 600)
            self.assertEqual(trim_plan[0]["orig_size"], 1000)

    def test_write_compacted_and_trimmed_streams(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            src = root / "in.resS"
            payload_a = b"A" * 20
            payload_b = b"B" * 32
            src.write_bytes(b"\xff" * 100 + payload_a + b"\xee" * 50 + payload_b)
            dst = root / "out.resS"
            digests = cvs.write_compacted_stream(src, dst, [(100, 20, 0), (170, 32, 32)])
            out_bytes = dst.read_bytes()
            self.assertEqual(len(out_bytes), 64)
            self.assertEqual(out_bytes[0:20], payload_a)
            self.assertEqual(out_bytes[20:32], b"\0" * 12)
            self.assertEqual(out_bytes[32:64], payload_b)
            self.assertEqual(digests[(100, 20)], hashlib.sha256(payload_a).hexdigest())
            self.assertEqual(digests[(170, 32)], hashlib.sha256(payload_b).hexdigest())

            res_src = root / "resources.resource"
            res_src.write_bytes(b"AUDIO_DATA" + b"VIDEO_TAIL")
            res_dst = root / "trimmed.resource"
            orig_sz, orig_sha, keep_sz, trim_sha = cvs.write_trimmed_stream(res_src, res_dst, 10)
            self.assertEqual((orig_sz, keep_sz), (20, 10))
            self.assertEqual(res_dst.read_bytes(), b"AUDIO_DATA")
            self.assertEqual(orig_sha, hashlib.sha256(b"AUDIO_DATA" + b"VIDEO_TAIL").hexdigest())
            self.assertEqual(trim_sha, hashlib.sha256(b"AUDIO_DATA").hexdigest())

    def test_patch_assets_cubemaps_only_touches_offset_and_preserves_audio_overlay(self):
        """Synthetic serialized file: verifies exact offset-only patching, Texture2D invariance,
        and AudioClip m_LoadType == 2 preservation."""
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            tex_blob = b"TEX2D_IMMUTABLE_BYTES_0123456789"
            cm_blob, cm_off_rel = _build_cubemap_blob("GlassCube", 658603188, 33554424, "resources.assets.resS")
            # AudioClip: length-prefixed aligned name "bgm" (4 + 4 bytes) + int32 m_LoadType.
            clip_name = _pack_aligned_bytes(b"bgm")
            clip_orig = clip_name + struct.pack("<i", 1) + b"\0\0\0\0"
            clip_streamed = clip_name + struct.pack("<i", 2) + b"\0\0\0\0"

            tex_start = 16
            cm_start = tex_start + len(tex_blob)
            clip_start = cm_start + len(cm_blob)
            orig_bytes = (b"HDR!" * 4) + tex_blob + cm_blob + clip_orig
            ovl_bytes = (b"HDR!" * 4) + tex_blob + cm_blob + clip_streamed

            orig_path = root / "orig_resources.assets"
            ovl_path = root / "ovl_resources.assets"
            orig_path.write_bytes(orig_bytes)
            ovl_path.write_bytes(ovl_bytes)

            tree = _cubemap_typetree(8)

            def fake_unity_load(stream):
                data = stream.read() if hasattr(stream, "read") else Path(stream).read_bytes()
                cm_off = struct.unpack_from("<Q", data, cm_start + cm_off_rel)[0]
                load_type = struct.unpack_from("<i", data, clip_start + len(clip_name))[0]
                tex_obj = SimpleNamespace(
                    path_id=10, type=SimpleNamespace(name="Texture2D"),
                    byte_start=tex_start, byte_size=len(tex_blob),
                )
                cm_obj = SimpleNamespace(
                    path_id=2263, type=SimpleNamespace(name="Cubemap", value=89),
                    byte_start=cm_start, byte_size=len(cm_blob),
                    serialized_type=SimpleNamespace(node=tree),
                    parse_as_dict=lambda: {"m_StreamData": {
                        "offset": cm_off, "size": 33554424, "path": "resources.assets.resS",
                    }},
                )
                audio_obj = SimpleNamespace(
                    path_id=500, type=SimpleNamespace(name="AudioClip"),
                    byte_start=clip_start, byte_size=len(clip_orig),
                    read_typetree=lambda: {
                        "m_Name": "bgm",
                        "m_LoadType": load_type,
                        "m_Resource": {"m_Source": "resources.resource", "m_Size": (2 << 20)},
                    },
                )
                return SimpleNamespace(file=SimpleNamespace(
                    header=SimpleNamespace(endian="<"),
                    objects={10: tex_obj, 2263: cm_obj, 500: audio_obj},
                ))

            fake_unitypy = SimpleNamespace(load=fake_unity_load)
            cubemaps = [{
                "path_id": 2263, "path": "resources.assets.resS",
                "old_offset": 658603188, "size": 33554424, "new_offset": 0,
            }]
            with patch.dict(sys.modules, {"UnityPy": fake_unitypy}):
                patched = cvs.patch_assets_cubemaps(
                    ovl_path, cubemaps, orig_assets=orig_path, verify_audio_overlay=True,
                )
                self.assertEqual(len(patched), len(ovl_bytes))
                # Cubemap offset is now 0, Texture2D bytes untouched, AudioClip m_LoadType still 2.
                self.assertEqual(struct.unpack_from("<Q", patched, cm_start + cm_off_rel)[0], 0)
                self.assertEqual(patched[tex_start:tex_start + len(tex_blob)], tex_blob)
                self.assertEqual(struct.unpack_from("<i", patched, clip_start + len(clip_name))[0], 2)

                # If someone mistakenly passes stock unstreamed resources.assets with verify_audio_overlay=True, fail!
                with self.assertRaisesRegex(ValueError, "lost streaming"):
                    cvs.patch_assets_cubemaps(
                        orig_path, cubemaps, orig_assets=orig_path, verify_audio_overlay=True,
                    )

    def test_compact_pack_audio_overlay_build_matching_and_fail_closed(self):
        import json

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            game = root / "game"
            data = game / "SH_Data"
            data.mkdir(parents=True)
            res_bytes = b"GOG_ORIG_RESOURCES_ASSETS"
            res_path = data / "resources.assets"
            res_path.write_bytes(res_bytes)
            res_sha = hashlib.sha256(res_bytes).hexdigest()

            pack = root / "pack"
            pack.mkdir()
            man = pack / "manifest.bin"
            man.write_bytes(b"MAN")
            man_sha = hashlib.sha256(b"MAN").hexdigest()
            staging = {
                "build": "GOG build 59053193918415346",
                "manifest_sha256": man_sha,
                "streams": [],
                "files": {
                    "resources.assets": {
                        "name": "resources.assets",
                        "size": len(res_bytes),
                        "sha256": res_sha,
                    },
                },
            }
            (pack / "staging.json").write_text(json.dumps(staging), encoding="utf-8")

            gog_ovl = root / "gog_ovl.assets"
            gog_ovl.write_bytes(b"GOG_STREAMED_OVERLAY")
            gog_ovl_sha = hashlib.sha256(b"GOG_STREAMED_OVERLAY").hexdigest()
            steam_ovl = root / "steam_ovl.assets"
            steam_ovl.write_bytes(b"STEAM_STREAMED_OVERLAY")
            steam_ovl_sha = hashlib.sha256(b"STEAM_STREAMED_OVERLAY").hexdigest()

            fake_subst = SimpleNamespace(
                verify_pack=lambda _p: (SimpleNamespace(textures=[]), {"manifest.bin": man_sha}),
                skippable_streams=lambda _m, _i: [],
            )
            fake_inv = {"streams": [], "textures": []}

            with patch.dict(sys.modules, {"subst": fake_subst}):
                # Unrecognized resources.assets SHA-256 fails closed.
                with self.assertRaisesRegex(ValueError, "unrecognized SHA-256"):
                    cvs.compact_pack(
                        game, pack, inv=fake_inv, use_audio_overlay=True,
                        audio_overlay=gog_ovl, radical_root=root,
                    )

                with patch.multiple(
                    stream_audio,
                    GOG_ASSETS_SHA=res_sha,
                    GOG_OVERLAY_SHA=gog_ovl_sha,
                    OVERLAY_SHA=steam_ovl_sha,
                ):
                    # Steam overlay supplied for GOG resources.assets must fail closed.
                    with self.assertRaisesRegex(ValueError, "audio overlay .* has SHA-256"):
                        cvs.compact_pack(
                            game, pack, inv=fake_inv, use_audio_overlay=True,
                            audio_overlay=steam_ovl, radical_root=root,
                        )

                    # Matching GOG overlay succeeds.
                    summary = cvs.compact_pack(
                        game, pack, inv=fake_inv, use_audio_overlay=True,
                        audio_overlay=gog_ovl, radical_root=root,
                    )
                    self.assertEqual(summary["streams_compacted"], 0)
                    self.assertTrue(summary["audio_overlay"])


if __name__ == "__main__":
    unittest.main()
