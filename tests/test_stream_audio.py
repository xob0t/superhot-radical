"""Synthetic audio metadata and files. No installation or UnityPy required."""

import hashlib
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import stream_audio as audio


def clip(start, name, kind, size, source="resources.resource"):
    tree = dict(m_Name=name, m_LoadType=kind, m_Resource=dict(m_Size=size, m_Source=source))
    return SimpleNamespace(type=SimpleNamespace(name="AudioClip"), byte_start=start, read_typetree=lambda: tree)


class StreamAudioTests(unittest.TestCase):
    def test_selection_and_utf8_alignment(self):
        limit = 1 << 20
        items = [
            SimpleNamespace(type=SimpleNamespace(name="Texture2D")),
            clip(100, "abcd", 0, limit + 1),
            clip(200, "abcé", 1, limit + 1),
            clip(300, "small", 0, limit),
            clip(400, "streaming", 2, limit + 1),
            clip(500, "inline", 1, limit + 1, ""),
        ]
        self.assertEqual(list(audio.stream_offsets(items)), [108, 212])

    def test_verified_publication_and_rejections(self):
        original = b"head\x01\0\0\0tail"
        expected = b"head\x02\0\0\0tail"
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            data = root / "game/SH_Data"
            data.mkdir(parents=True)
            source, bank = data / "resources.assets", data / "resources.resource"
            source.write_bytes(original)
            bank.write_bytes(b"audio")
            overlay = root / "work/audio-overlay"
            with patch.multiple(audio, OVERLAY=overlay, ASSETS_SHA=hashlib.sha256(original).hexdigest(),
                                BANK_SHA=hashlib.sha256(b"audio").hexdigest(),
                                OVERLAY_SHA=hashlib.sha256(expected).hexdigest()), \
                    patch.object(audio, "read_offsets", return_value=[4]) as offsets:
                self.assertEqual(audio.build(data.parent), 1)
                self.assertEqual(source.read_bytes(), original)
                self.assertEqual(bank.read_bytes(), b"audio")
                offsets.return_value = [5]
                with self.assertRaisesRegex(ValueError, "SHA-256"):
                    audio.build(data.parent)
                for path in (source, bank):
                    saved = path.read_bytes()
                    path.write_bytes(b"wrong build")
                    with self.assertRaisesRegex(ValueError, path.name):
                        audio.build(data.parent)
                    path.write_bytes(saved)
                self.assertEqual(offsets.call_count, 2)
                self.assertEqual(list(overlay.iterdir()), [overlay / source.name])
                self.assertEqual((overlay / source.name).read_bytes(), expected)

    def test_gog_build_overlay_mapping_and_build(self):
        self.assertEqual(audio.expected_overlay_sha(audio.ASSETS_SHA), audio.OVERLAY_SHA)
        self.assertEqual(audio.expected_overlay_sha(audio.GOG_ASSETS_SHA), audio.GOG_OVERLAY_SHA)
        self.assertTrue(audio.is_known_overlay_sha(audio.OVERLAY_SHA))
        self.assertTrue(audio.is_known_overlay_sha(audio.GOG_OVERLAY_SHA))
        self.assertFalse(audio.is_known_overlay_sha("0" * 64))
        with self.assertRaisesRegex(ValueError, "SHA-256"):
            audio.expected_overlay_sha("0" * 64)

        gog_orig = b"gog!\x01\0\0\0tail"
        gog_expected = b"gog!\x02\0\0\0tail"
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            data = root / "game/SH_Data"
            data.mkdir(parents=True)
            (data / "resources.assets").write_bytes(gog_orig)
            (data / "resources.resource").write_bytes(b"audio")
            overlay = root / "work/audio-overlay"
            with patch.multiple(audio, OVERLAY=overlay,
                                GOG_ASSETS_SHA=hashlib.sha256(gog_orig).hexdigest(),
                                BANK_SHA=hashlib.sha256(b"audio").hexdigest(),
                                GOG_OVERLAY_SHA=hashlib.sha256(gog_expected).hexdigest()), \
                    patch.object(audio, "read_offsets", return_value=[4]):
                self.assertEqual(audio.build(data.parent), 1)
                self.assertEqual((overlay / "resources.assets").read_bytes(), gog_expected)


if __name__ == "__main__":
    unittest.main()
