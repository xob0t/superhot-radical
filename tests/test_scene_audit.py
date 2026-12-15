"""Synthetic metadata only. No UnityPy installation or game assets needed."""

import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import scene_audit as audit


class SceneAuditTests(unittest.TestCase):
    def test_inactive_ancestor(self):
        objects = {i: {"m_IsActive": i != 2} for i in (3, 2, 1)}
        transforms = {i: {"m_GameObject": {"m_PathID": i}, "m_Father": {"m_PathID": i - 1}}
                      for i in objects}
        self.assertEqual(audit.hierarchy(objects, transforms), {1})
        transforms[1]["m_Father"]["m_PathID"] = 3
        with self.assertRaisesRegex(ValueError, "cycle"):
            audit.hierarchy(objects, transforms)

    def test_batch_range(self):
        def selected(first, count):
            return audit.batch_range({"firstSubMesh": first, "subMeshCount": count}, 5)

        self.assertEqual(selected(0, 0), range(5))
        self.assertEqual(selected(3, 2), range(3, 5))
        with self.assertRaisesRegex(ValueError, "exceeds"):
            selected(4, 2)

    def test_packed_dimensions_and_stream_alignment(self):
        vd = {"m_VertexCount": 3, "m_Channels": [
            dict(stream=0, offset=0, format=0, dimension=3),
            dict(stream=0, offset=12, format=1, dimension=0x34),
            dict(stream=1, offset=0, format=0, dimension=2),
        ]}
        self.assertEqual(audit.vertex_bytes(vd, 255), 352 + 24)
        self.assertEqual(audit.vertex_bytes(vd, 15), 64 + 24)

    def test_pass_tags_come_from_state(self):
        program = {"m_SubPrograms": [{}]}
        render_pass = {"progVertex": program, "progFragment": program,
                       "m_Tags": {"tags": []}, "m_State": {"m_Tags": {"tags": [("LightMode", "PrePassBase")]}}}
        shader = {"m_SubShaders": [{"m_Passes": []}, {"m_Passes": [render_pass]}]}
        self.assertEqual(audit.pass_modes(shader), ["PREPASSBASE"])


if __name__ == "__main__":
    unittest.main()
