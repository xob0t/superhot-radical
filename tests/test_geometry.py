"""Synthetic material references and D3D11 sample counts."""

from pathlib import Path
import struct
import sys
from types import SimpleNamespace
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import check_geometry as geometry


def material(file_id, path_id):
    tree = {"m_Name": "abc\u00e9", "m_Shader": {"m_FileID": file_id, "m_PathID": path_id}}
    return SimpleNamespace(type=SimpleNamespace(name="Material"), byte_start=100,
                           read_typetree=lambda: tree)


class GeometryTests(unittest.TestCase):
    def test_local_and_external_shader_ids(self):
        shared = "sharedassets1.assets"
        asset = SimpleNamespace(externals=[SimpleNamespace(name="resources.assets")],
                                objects={1: material(0, 14), 2: material(1, 14), 3: material(0, 15)})
        change = (112, struct.pack("<iq", 1, 1447))
        self.assertEqual(list(geometry.replacements(shared, asset)), [change])
        self.assertEqual(list(geometry.replacements("other", asset)), [])
        asset.externals.append(SimpleNamespace(name=shared))
        asset.objects[4] = material(2, 14)
        self.assertEqual(list(geometry.replacements("other", asset)), [change])

    def test_count_camera_color_writes_only(self):
        row = dict(frame="599", kind="draw", label="StandardCamera", color="1",
                   program="Unlit/Texture#0", pc_pixels="19")
        rows = [row, dict(row, pc_pixels="0"), dict(row, label="PostProcess"),
                dict(row, frame="600"), dict(row, program="Unlit/Texture2#0"),
                dict(row, color="0"), dict(row, kind="copy")]
        self.assertEqual(geometry.coverage(rows), (2, 19))
        self.assertEqual(geometry.coverage([dict(row, program="Glass#0")]), (0, 0))
        with self.assertRaisesRegex(ValueError, "missing StandardCamera"):
            geometry.coverage([])
