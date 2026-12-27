"""Unit tests for PS Vita in-place static mesh index-buffer decimation."""

import io
import struct
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

import numpy as np

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "tools"))
import decimate_vita_meshes as dvm  # noqa: E402


def _node(m_type, m_name, byte_size=-1, meta=0, children=None):
    return SimpleNamespace(
        m_Type=m_type,
        m_Name=m_name,
        m_ByteSize=byte_size,
        m_MetaFlag=meta,
        m_Children=children or [],
    )


def _pack_aligned_bytes(b: bytes) -> bytes:
    pad = (-len(b)) & 3
    return struct.pack("<I", len(b)) + b + (b"\0" * pad)


def _mesh_typetree():
    """Minimal Unity 2020.3 Mesh typetree matching the real layout through m_IndexBuffer."""
    return _node("Mesh", "Base", children=[
        _node("string", "m_Name", children=[
            _node("Array", "Array", meta=dvm.ALIGN_FLAG, children=[
                _node("int", "size", 4),
                _node("char", "data", 1),
            ]),
        ]),
        _node("vector", "m_SubMeshes", children=[
            _node("Array", "Array", meta=dvm.ALIGN_FLAG, children=[
                _node("int", "size", 4),
                _node("SubMesh", "data", 48, children=[
                    _node("unsigned int", "firstByte", 4),
                    _node("unsigned int", "indexCount", 4),
                    _node("int", "topology", 4),
                    _node("unsigned int", "baseVertex", 4),
                    _node("unsigned int", "firstVertex", 4),
                    _node("unsigned int", "vertexCount", 4),
                    _node("AABB", "localAABB", 24),
                ]),
            ]),
        ]),
        _node("UInt8", "m_MeshCompression", 1),
        _node("bool", "m_IsReadable", 1),
        _node("bool", "m_KeepVertices", 1),
        _node("bool", "m_KeepIndices", 1, meta=dvm.ALIGN_FLAG),
        _node("int", "m_IndexFormat", 4),
        _node("vector", "m_IndexBuffer", children=[
            _node("Array", "Array", meta=dvm.ALIGN_FLAG, children=[
                _node("int", "size", 4),
                _node("UInt8", "data", 1),
            ]),
        ]),
    ])


def _build_mesh_blob(name: str, submeshes: list[dict], index_format: int, index_buf: bytes):
    """Build a synthetic serialized Mesh blob matching `_mesh_typetree()`."""
    buf = bytearray()
    buf += _pack_aligned_bytes(name.encode("utf-8"))
    buf += struct.pack("<i", len(submeshes))
    ic_positions = []
    for sm in submeshes:
        buf += struct.pack("<I", sm["firstByte"])
        ic_positions.append(len(buf))
        buf += struct.pack("<I", sm["indexCount"])
        buf += struct.pack("<i", sm["topology"])
        buf += struct.pack("<III", sm.get("baseVertex", 0), sm.get("firstVertex", 0), sm.get("vertexCount", 0))
        buf += b"\0" * 24  # localAABB
    buf += struct.pack("<BBBB", 0, 0, 1, 1)  # compression, readable, keepV, keepI (4 bytes aligned)
    buf += struct.pack("<i", index_format)
    buf += struct.pack("<i", len(index_buf))
    ib_pos = len(buf)
    buf += index_buf
    pad = (-len(index_buf)) & 3
    buf += b"\0" * pad
    return bytes(buf), ic_positions, ib_pos


def _make_split_uv1_grid(nx: int = 16, ny: int = 16):
    """Build a flat unit square [0,1]^2 with a hard UV1 lightmap chart seam along x=0.5."""
    verts_pos = []
    verts_nrm = []
    verts_uv1 = []
    verts_chart = []
    tris = []

    half = nx // 2
    for chart_id, (x_start, x_end, u_off) in enumerate(((0, half, 0.05), (half, nx, 0.55))):
        grid = {}
        for ix in range(x_start, x_end + 1):
            for iy in range(ny + 1):
                vi = len(verts_pos)
                x = ix / nx
                y = iy / ny
                verts_pos.append((x, y, 0.0))
                verts_nrm.append((0.0, 0.0, 1.0))
                verts_uv1.append((u_off + (ix - x_start) / nx * 0.4, 0.05 + y * 0.4))
                verts_chart.append(chart_id)
                grid[(ix, iy)] = vi
        for ix in range(x_start, x_end):
            for iy in range(ny):
                v00 = grid[(ix, iy)]
                v10 = grid[(ix + 1, iy)]
                v11 = grid[(ix + 1, iy + 1)]
                v01 = grid[(ix, iy + 1)]
                tris.extend([v00, v10, v11, v00, v11, v01])

    return (
        np.array(verts_pos, dtype="<f4"),
        np.array(verts_nrm, dtype="<f4"),
        np.array(verts_uv1, dtype="<f4"),
        np.array(verts_chart, dtype=np.int32),
        np.array(tris, dtype=np.uint32),
    )


def _make_fragmented_uv0_cylinder(rings: int = 24, segs: int = 32):
    """Build a closed smooth cylinder whose UV0 is uniquely split per quad (like SUPERHOT radiators)."""
    pos, nrm, uv0, uv1, tris = [], [], [], [], []
    # Build per-quad vertices (so every quad has distinct UV0 tile, while pos/nrm/uv1 match spatially!).
    for r in range(rings):
        z0 = r / rings
        z1 = (r + 1) / rings
        for s in range(segs):
            a0 = 2.0 * np.pi * s / segs
            a1 = 2.0 * np.pi * ((s + 1) % segs) / segs
            pts = [
                (np.cos(a0), np.sin(a0), z0, s / segs, z0),
                (np.cos(a1), np.sin(a1), z0, (s + 1) / segs, z0),
                (np.cos(a1), np.sin(a1), z1, (s + 1) / segs, z1),
                (np.cos(a0), np.sin(a0), z1, s / segs, z1),
            ]
            base = len(pos)
            tile_u = (r * segs + s) * 0.013
            for k, (x, y, z, u1, v1) in enumerate(pts):
                pos.append((x, y, z))
                nrm.append((x, y, 0.0))
                uv0.append((tile_u + (k in (1, 2)) * 0.005, (k in (2, 3)) * 0.005))
                uv1.append((0.1 + 0.8 * u1, 0.1 + 0.8 * v1))
            tris.extend([base + 0, base + 1, base + 2, base + 0, base + 2, base + 3])
    return (
        np.array(pos, dtype="<f4"),
        np.array(nrm, dtype="<f4"),
        np.array(uv0, dtype="<f4"),
        np.array(uv1, dtype="<f4"),
        np.array(tris, dtype=np.uint32),
    )


class DecimateVitaMeshesTests(unittest.TestCase):
    def test_find_mesh_patch_fields_16_and_32_bit(self):
        tree = _mesh_typetree()
        for idx_fmt, dtype in ((0, "<u2"), (1, "<u4")):
            elem = 2 if idx_fmt == 0 else 4
            ib0 = np.array([0, 1, 2, 0, 2, 3], dtype=dtype).tobytes()
            ib1 = np.array([4, 5, 6], dtype=dtype).tobytes()
            ib = ib0 + ib1
            sms = [
                {"firstByte": 0, "indexCount": 6, "topology": 0, "baseVertex": 0, "firstVertex": 0, "vertexCount": 4},
                {"firstByte": len(ib0), "indexCount": 3, "topology": 0, "baseVertex": 0, "firstVertex": 4, "vertexCount": 3},
            ]
            blob, ic_pos, ib_pos = _build_mesh_blob("TestMesh", sms, idx_fmt, ib)
            parsed = {"m_SubMeshes": sms, "m_IndexFormat": idx_fmt, "m_IndexBuffer": ib}
            fields = dvm.find_mesh_patch_fields(blob, parsed, tree)
            self.assertEqual(fields["index_format"], idx_fmt)
            self.assertEqual(fields["index_buf_pos"], ib_pos)
            self.assertEqual(fields["index_buf_len"], len(ib))
            self.assertEqual([s["indexCount_pos"] for s in fields["submeshes"]], ic_pos)
            self.assertEqual(fields["submeshes"][1]["firstByte"], 6 * elem)

            # Mismatched parsed metadata must fail loudly.
            bad_parsed = {"m_SubMeshes": [dict(sms[0], indexCount=9), sms[1]], "m_IndexFormat": idx_fmt, "m_IndexBuffer": ib}
            with self.assertRaisesRegex(ValueError, "mismatch"):
                dvm.find_mesh_patch_fields(blob, bad_parsed, tree)

    def test_decode_vertex_attributes_packed_f16_and_streamed_multistream(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            vcount = 4
            # Stream 0: pos (3x f32, off 0), normal (4x f16, off 12, dim=52 = 0x34!), uv0 (2x f16, off 20) -> stride 24.
            # Stream 1 (aligned to 16 bytes -> 24*4 = 96 already multiple of 16): uv1 (2x f32, off 0) -> stride 8.
            s0 = bytearray()
            s1 = bytearray()
            want_pos = np.array([[1, 2, 3], [4, 5, 6], [7, 8, 9], [10, 11, 12]], dtype="<f4")
            want_nrm = np.array([[0, 1, 0], [1, 0, 0], [0, 0, 1], [0, -1, 0]], dtype="<f4")
            want_uv0 = np.array([[0.25, 0.5], [0.75, 0.25], [0.5, 0.5], [0.0, 1.0]], dtype="<f4")
            want_uv1 = np.array([[0.1, 0.2], [0.3, 0.4], [0.5, 0.6], [0.7, 0.8]], dtype="<f4")
            for i in range(vcount):
                s0 += want_pos[i].tobytes()
                s0 += np.array([*want_nrm[i], 0.0], dtype="<f2").tobytes()
                s0 += want_uv0[i].astype("<f2").tobytes()
                s1 += want_uv1[i].tobytes()
            stream_bytes = bytes(s0) + bytes(s1)
            (root / "level99.resS").write_bytes(b"\xaa" * 64 + stream_bytes)

            channels = [
                {"stream": 0, "offset": 0, "format": 0, "dimension": 3},     # 0: Pos
                {"stream": 0, "offset": 12, "format": 1, "dimension": 52},   # 1: Normal (low4=4, hi4=3)
                {"stream": 0, "offset": 0, "format": 0, "dimension": 0},     # 2: Tangent (absent)
                {"stream": 0, "offset": 0, "format": 0, "dimension": 0},     # 3: Color (absent)
                {"stream": 0, "offset": 20, "format": 1, "dimension": 2},    # 4: UV0
                {"stream": 1, "offset": 0, "format": 0, "dimension": 2},     # 5: UV1
            ]
            parsed = {
                "m_VertexData": {"m_VertexCount": vcount, "m_Channels": channels, "m_DataSize": b""},
                "m_StreamData": {"offset": 64, "size": len(stream_bytes), "path": "level99.resS"},
            }
            vc, pos, nrm, uv0, uv1 = dvm.decode_vertex_attributes(root, parsed)
            self.assertEqual(vc, vcount)
            np.testing.assert_allclose(pos, want_pos)
            np.testing.assert_allclose(nrm, want_nrm, atol=1e-3)
            np.testing.assert_allclose(uv0, want_uv0, atol=1e-3)
            np.testing.assert_allclose(uv1, want_uv1)

    def test_safety_exclusion_rules(self):
        base = {
            "m_IsReadable": False,
            "m_BindPose": [],
            "m_MeshCompression": 0,
            "m_Shapes": {"shapes": [], "vertices": []},
            "m_BakedConvexCollisionMesh": [],
            "m_BakedTriangleCollisionMesh": [],
        }
        colliders = {("level3", 100)}
        skinned = {("level3", 200)}
        particles = {("level3", 300)}
        static_readable = {("sharedassets3.assets", 117), ("level3", 100), ("level3", 200), ("level3", 300)}

        self.assertEqual(dvm.is_mesh_eligible("level3", 6, base, colliders, skinned), (True, None))
        self.assertEqual(dvm.is_mesh_eligible("LEVEL3", 100, base, colliders, skinned), (False, "MeshCollider"))
        self.assertEqual(dvm.is_mesh_eligible("level3", 200, base, colliders, skinned), (False, "SkinnedMeshRenderer"))
        self.assertEqual(
            dvm.is_mesh_eligible("level3", 300, base, colliders, skinned, particle_meshes=particles),
            (False, "ParticleSystemRenderer"),
        )
        # m_IsReadable stays excluded unless verified in static_readable_meshes.
        self.assertEqual(dvm.is_mesh_eligible("level3", 6, dict(base, m_IsReadable=True), colliders, skinned), (False, "IsReadable"))
        self.assertEqual(
            dvm.is_mesh_eligible(
                "sharedassets3.assets", 117, dict(base, m_IsReadable=True), colliders, skinned,
                static_readable_meshes=set(),
            ),
            (False, "IsReadable"),
        )
        self.assertEqual(
            dvm.is_mesh_eligible(
                "SHAREDASSETS3.ASSETS", 117, dict(base, m_IsReadable=True), colliders, skinned,
                static_readable_meshes=static_readable, particle_meshes=particles,
            ),
            (True, None),
        )
        # Hard safety exclusions ALWAYS win over static_readable_meshes.
        self.assertEqual(
            dvm.is_mesh_eligible(
                "level3", 100, dict(base, m_IsReadable=True), colliders, skinned,
                static_readable_meshes=static_readable, particle_meshes=particles,
            ),
            (False, "MeshCollider"),
        )
        self.assertEqual(
            dvm.is_mesh_eligible(
                "level3", 200, dict(base, m_IsReadable=True), colliders, skinned,
                static_readable_meshes=static_readable, particle_meshes=particles,
            ),
            (False, "SkinnedMeshRenderer"),
        )
        self.assertEqual(
            dvm.is_mesh_eligible(
                "level3", 300, dict(base, m_IsReadable=True), colliders, skinned,
                static_readable_meshes=static_readable, particle_meshes=particles,
            ),
            (False, "ParticleSystemRenderer"),
        )
        self.assertEqual(dvm.is_mesh_eligible("level3", 6, dict(base, m_BindPose=[1]), colliders, skinned), (False, "BindPose"))
        self.assertEqual(dvm.is_mesh_eligible("level3", 6, dict(base, m_MeshCompression=1), colliders, skinned), (False, "Compressed"))
        self.assertEqual(
            dvm.is_mesh_eligible("level3", 6, dict(base, m_Shapes={"shapes": [1], "vertices": []}), colliders, skinned),
            (False, "BlendShapes"),
        )
        self.assertEqual(
            dvm.is_mesh_eligible("level3", 6, dict(base, m_BakedTriangleCollisionMesh=b"\x01"), colliders, skinned),
            (False, "BakedCollision"),
        )

    def test_compute_target_tris_proportional_and_clamped(self):
        # Default proportional target clamped to [target_tris, target_cap].
        self.assertEqual(dvm.compute_target_tris(500, 200, 0.18, 2500), 200)
        self.assertEqual(dvm.compute_target_tris(2492, 200, 0.18, 2500), int(2492 * 0.18))
        self.assertEqual(dvm.compute_target_tris(38230, 200, 0.18, 2500), 2500)
        # Backward-compatible fixed target when min_ratio == 0.0.
        self.assertEqual(dvm.compute_target_tris(38230, 2000, 0.0, 2500), 2000)

    def test_scan_mesh_references_static_readable_hierarchy_and_lightmaps(self):
        def mk_obj(pid, tname, data=None, raw=b""):
            return SimpleNamespace(
                path_id=pid,
                type=SimpleNamespace(name=tname),
                parse_as_dict=(lambda d=data or {}: d),
                get_raw_data=(lambda r=raw: r),
            )

        def mb_raw(go_pid, sc_fid, sc_pid):
            return struct.pack("<iqIiq", 0, go_pid, 1, sc_fid, sc_pid)

        # Synthetic files:
        # - sharedassets3.assets holds MonoScripts + readable meshes 10..16.
        # - level3 uses:
        #   * mesh 10: pure static prop (MeshFilter + MeshRenderer lm=1, no MBs) -> ALLOWED, lightmapped
        #   * mesh 11: static prop under safe ObjectRotator ancestor, lm=65535 -> ALLOWED, non-lightmapped
        #   * mesh 12: child of Rigidbody ancestor -> EXCLUDED
        #   * mesh 13: child of FracturedObject ancestor -> EXCLUDED
        #   * mesh 14: has unknown MonoScript -> EXCLUDED (fail-closed)
        #   * mesh 15: also referenced by MeshCollider -> EXCLUDED (collider)
        #   * mesh 16: used in level3 AND in resources.assets prefab -> EXCLUDED (non-level usage)
        #   * mesh 17: referenced by ParticleSystemRenderer -> EXCLUDED (particle)
        sh_objs = {
            1: mk_obj(1, "MonoScript", {"m_ClassName": "ObjectRotator"}),
            2: mk_obj(2, "MonoScript", {"m_ClassName": "FracturedObject"}),
        }
        lvl_objs = {
            # GO 100 (pure static, mesh 10)
            101: mk_obj(101, "Transform", {"m_GameObject": {"m_FileID": 0, "m_PathID": 100}, "m_Father": {"m_FileID": 0, "m_PathID": 0}}),
            102: mk_obj(102, "MeshFilter", {"m_GameObject": {"m_FileID": 0, "m_PathID": 100}, "m_Mesh": {"m_FileID": 1, "m_PathID": 10}}),
            103: mk_obj(103, "MeshRenderer", {"m_GameObject": {"m_FileID": 0, "m_PathID": 100}, "m_LightmapIndex": 1}),
            # GO 200 (parent with ObjectRotator) -> child GO 210 (mesh 11, non-lightmapped)
            201: mk_obj(201, "Transform", {"m_GameObject": {"m_FileID": 0, "m_PathID": 200}, "m_Father": {"m_FileID": 0, "m_PathID": 0}}),
            202: mk_obj(202, "MonoBehaviour", raw=mb_raw(200, 1, 1)),
            211: mk_obj(211, "Transform", {"m_GameObject": {"m_FileID": 0, "m_PathID": 210}, "m_Father": {"m_FileID": 0, "m_PathID": 201}}),
            212: mk_obj(212, "MeshFilter", {"m_GameObject": {"m_FileID": 0, "m_PathID": 210}, "m_Mesh": {"m_FileID": 1, "m_PathID": 11}}),
            213: mk_obj(213, "MeshRenderer", {"m_GameObject": {"m_FileID": 0, "m_PathID": 210}, "m_LightmapIndex": 65535}),
            # GO 300 (parent with Rigidbody) -> child GO 310 (mesh 12)
            301: mk_obj(301, "Transform", {"m_GameObject": {"m_FileID": 0, "m_PathID": 300}, "m_Father": {"m_FileID": 0, "m_PathID": 0}}),
            302: mk_obj(302, "Rigidbody", {"m_GameObject": {"m_FileID": 0, "m_PathID": 300}}),
            311: mk_obj(311, "Transform", {"m_GameObject": {"m_FileID": 0, "m_PathID": 310}, "m_Father": {"m_FileID": 0, "m_PathID": 301}}),
            312: mk_obj(312, "MeshFilter", {"m_GameObject": {"m_FileID": 0, "m_PathID": 310}, "m_Mesh": {"m_FileID": 1, "m_PathID": 12}}),
            313: mk_obj(313, "MeshRenderer", {"m_GameObject": {"m_FileID": 0, "m_PathID": 310}, "m_LightmapIndex": 0}),
            # GO 400 (parent with FracturedObject) -> child GO 410 (mesh 13)
            401: mk_obj(401, "Transform", {"m_GameObject": {"m_FileID": 0, "m_PathID": 400}, "m_Father": {"m_FileID": 0, "m_PathID": 0}}),
            402: mk_obj(402, "MonoBehaviour", raw=mb_raw(400, 1, 2)),
            411: mk_obj(411, "Transform", {"m_GameObject": {"m_FileID": 0, "m_PathID": 410}, "m_Father": {"m_FileID": 0, "m_PathID": 401}}),
            412: mk_obj(412, "MeshFilter", {"m_GameObject": {"m_FileID": 0, "m_PathID": 410}, "m_Mesh": {"m_FileID": 1, "m_PathID": 13}}),
            413: mk_obj(413, "MeshRenderer", {"m_GameObject": {"m_FileID": 0, "m_PathID": 410}, "m_LightmapIndex": 0}),
            # GO 500 (unknown MonoScript 999 -> fail closed, mesh 14)
            501: mk_obj(501, "Transform", {"m_GameObject": {"m_FileID": 0, "m_PathID": 500}, "m_Father": {"m_FileID": 0, "m_PathID": 0}}),
            502: mk_obj(502, "MonoBehaviour", raw=mb_raw(500, 1, 999)),
            503: mk_obj(503, "MeshFilter", {"m_GameObject": {"m_FileID": 0, "m_PathID": 500}, "m_Mesh": {"m_FileID": 1, "m_PathID": 14}}),
            504: mk_obj(504, "MeshRenderer", {"m_GameObject": {"m_FileID": 0, "m_PathID": 500}, "m_LightmapIndex": 0}),
            # GO 600 (MeshCollider on mesh 15)
            601: mk_obj(601, "MeshFilter", {"m_GameObject": {"m_FileID": 0, "m_PathID": 600}, "m_Mesh": {"m_FileID": 1, "m_PathID": 15}}),
            602: mk_obj(602, "MeshRenderer", {"m_GameObject": {"m_FileID": 0, "m_PathID": 600}, "m_LightmapIndex": 0}),
            603: mk_obj(603, "MeshCollider", {"m_GameObject": {"m_FileID": 0, "m_PathID": 600}, "m_Mesh": {"m_FileID": 1, "m_PathID": 15}}),
            # GO 700 (mesh 16 also used in resources.assets)
            701: mk_obj(701, "MeshFilter", {"m_GameObject": {"m_FileID": 0, "m_PathID": 700}, "m_Mesh": {"m_FileID": 1, "m_PathID": 16}}),
            702: mk_obj(702, "MeshRenderer", {"m_GameObject": {"m_FileID": 0, "m_PathID": 700}, "m_LightmapIndex": 0}),
            # GO 800 (ParticleSystemRenderer using mesh 17)
            801: mk_obj(801, "ParticleSystemRenderer", {"m_Mesh": {"m_FileID": 1, "m_PathID": 17}}),
        }
        res_objs = {
            901: mk_obj(901, "MeshFilter", {"m_GameObject": {"m_FileID": 0, "m_PathID": 900}, "m_Mesh": {"m_FileID": 1, "m_PathID": 16}}),
            902: mk_obj(902, "MeshRenderer", {"m_GameObject": {"m_FileID": 0, "m_PathID": 900}, "m_LightmapIndex": 65535}),
        }

        exts = [SimpleNamespace(path="sharedassets3.assets")]
        fake_files = {
            "sharedassets3.assets": SimpleNamespace(name="sharedassets3.assets", externals=[], objects=sh_objs),
            "level3": SimpleNamespace(name="level3", externals=exts, objects=lvl_objs),
            "resources.assets": SimpleNamespace(name="resources.assets", externals=exts, objects=res_objs),
        }

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for name in fake_files:
                (root / name).write_bytes(b"fake")
            fake_unitypy = SimpleNamespace(load=lambda p: SimpleNamespace(file=fake_files[Path(p).name]))
            with patch.dict(sys.modules, {"UnityPy": fake_unitypy}):
                colliders, skinned, particles, static_rd, non_lm, excl_sms = dvm.scan_mesh_references(root)

        self.assertEqual(colliders, {("sharedassets3.assets", 15)})
        self.assertEqual(skinned, set())
        self.assertEqual(particles, {("sharedassets3.assets", 17)})
        self.assertEqual(
            static_rd,
            {("sharedassets3.assets", 10), ("sharedassets3.assets", 11)},
        )
        self.assertIn(("sharedassets3.assets", 11), non_lm)
        self.assertNotIn(("sharedassets3.assets", 10), non_lm)
        self.assertEqual(excl_sms, set())

    def test_scan_mesh_references_excludes_static_batched_wire_submeshes(self):
        def mk_obj(pid, tname, data=None, raw=b""):
            return SimpleNamespace(
                path_id=pid,
                type=SimpleNamespace(name=tname),
                parse_as_dict=(lambda d=data or {}: d),
                get_raw_data=(lambda r=raw: r),
            )

        def mb_raw(go_pid, sc_fid, sc_pid):
            return struct.pack("<iqIiq", 0, go_pid, 1, sc_fid, sc_pid)

        sh_objs = {
            1: mk_obj(1, "MonoScript", {"m_ClassName": "Wire"}),
        }
        lvl_objs = {
            # GO 100: static-batched Wire (by Wire component) -> submesh 1 of Combined Mesh 26
            100: mk_obj(100, "GameObject", {"m_Name": "CableSegment"}),
            101: mk_obj(101, "MonoBehaviour", raw=mb_raw(100, 1, 1)),
            102: mk_obj(102, "MeshFilter", {"m_GameObject": {"m_FileID": 0, "m_PathID": 100}, "m_Mesh": {"m_FileID": 0, "m_PathID": 26}}),
            103: mk_obj(103, "MeshRenderer", {
                "m_GameObject": {"m_FileID": 0, "m_PathID": 100},
                "m_LightmapIndex": 0,
                "m_StaticBatchInfo": {"firstSubMesh": 1, "subMeshCount": 1},
            }),
            # GO 200: static-batched Wire (by GO name 'Wire 1 (7)', no script) -> submesh 0 of Combined Mesh 26
            200: mk_obj(200, "GameObject", {"m_Name": "Wire 1 (7)"}),
            201: mk_obj(201, "MeshFilter", {"m_GameObject": {"m_FileID": 0, "m_PathID": 200}, "m_Mesh": {"m_FileID": 0, "m_PathID": 26}}),
            202: mk_obj(202, "MeshRenderer", {
                "m_GameObject": {"m_FileID": 0, "m_PathID": 200},
                "m_LightmapIndex": 0,
                "m_StaticBatchInfo": {"firstSubMesh": 0, "subMeshCount": 1},
            }),
            # GO 300: normal static-batched wall sharing Combined Mesh 26 submesh 2 -> NOT excluded!
            300: mk_obj(300, "GameObject", {"m_Name": "ConcreteWall"}),
            301: mk_obj(301, "MeshFilter", {"m_GameObject": {"m_FileID": 0, "m_PathID": 300}, "m_Mesh": {"m_FileID": 0, "m_PathID": 26}}),
            302: mk_obj(302, "MeshRenderer", {
                "m_GameObject": {"m_FileID": 0, "m_PathID": 300},
                "m_LightmapIndex": 0,
                "m_StaticBatchInfo": {"firstSubMesh": 2, "subMeshCount": 1},
            }),
            # GO 400: non-batched Wire mesh 44 (subMeshCount=0) -> whole mesh excluded (si=None)
            400: mk_obj(400, "GameObject", {"m_Name": "Wire 1 (1)"}),
            401: mk_obj(401, "MeshFilter", {"m_GameObject": {"m_FileID": 0, "m_PathID": 400}, "m_Mesh": {"m_FileID": 0, "m_PathID": 44}}),
            402: mk_obj(402, "MeshRenderer", {
                "m_GameObject": {"m_FileID": 0, "m_PathID": 400},
                "m_LightmapIndex": 0,
                "m_StaticBatchInfo": {"firstSubMesh": 0, "subMeshCount": 0},
            }),
        }
        exts = [SimpleNamespace(path="sharedassets30.assets")]
        fake_files = {
            "sharedassets30.assets": SimpleNamespace(name="sharedassets30.assets", externals=[], objects=sh_objs),
            "level30": SimpleNamespace(name="level30", externals=exts, objects=lvl_objs),
        }
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for name in fake_files:
                (root / name).write_bytes(b"fake")
            fake_unitypy = SimpleNamespace(load=lambda p: SimpleNamespace(file=fake_files[Path(p).name]))
            with patch.dict(sys.modules, {"UnityPy": fake_unitypy}):
                _, _, _, _, _, excl_sms = dvm.scan_mesh_references(root)

        self.assertTrue(dvm.is_submesh_excluded("level30", 26, 0, excl_sms))
        self.assertTrue(dvm.is_submesh_excluded("level30", 26, 1, excl_sms))
        self.assertFalse(dvm.is_submesh_excluded("level30", 26, 2, excl_sms))
        self.assertTrue(dvm.is_submesh_excluded("level30", 44, 0, excl_sms))
        self.assertTrue(dvm.is_submesh_excluded("level30", 44, 3, excl_sms))

    def test_quality_guards_reject_area_explosion_collapse_and_chord_explosions(self):
        # 2x2 unit square split into 2x2 quads (8 triangles, total area=4.0,
        # orig_max_edge=sqrt(2)~1.414, aabb_diag=2*sqrt(2)~2.828) plus extra
        # vertices for synthetic explosion/collapse/out-of-AABB/chord tests.
        pos = np.array([
            [0.0, 0.0, 0.0],   # 0
            [1.0, 0.0, 0.0],   # 1
            [2.0, 0.0, 0.0],   # 2
            [0.0, 1.0, 0.0],   # 3
            [1.0, 1.0, 0.0],   # 4
            [2.0, 1.0, 0.0],   # 5
            [0.0, 2.0, 0.0],   # 6
            [1.0, 2.0, 0.0],   # 7
            [2.0, 2.0, 0.0],   # 8
            [10.0, 0.0, 0.0],  # 9 (far vertex outside AABB for chord/area explosion)
            [0.0, 10.0, 0.0],  # 10
            [4.0, 0.0, 0.0],   # 11 (outside AABB, area-matched long sliver)
            [0.0, 2.0, 0.0],   # 12
        ], dtype="<f4")
        # Original: 8 triangles covering [0,2]x[0,2], area=4.0, max_edge=sqrt(2)=1.4142, aabb_diag=2*sqrt(2)=2.8284
        orig = np.array([
            0, 1, 4, 0, 4, 3,
            1, 2, 5, 1, 5, 4,
            3, 4, 7, 3, 7, 6,
            4, 5, 8, 4, 8, 7,
        ], dtype=np.uint32)

        # Valid 1: partial planar collapse (area=3.5, ratio=0.875, edge_ratio=1.414).
        valid = np.array([
            0, 2, 4,   # area 1.0, max edge 2.0 (ratio 1.414)
            0, 4, 6,   # area 1.0
            4, 2, 8,   # area 1.0
            4, 8, 7,   # area 0.5
        ], dtype=np.uint32)
        ok, reason, m = dvm.check_decimation_quality(pos, orig, valid)
        self.assertTrue(ok, f"expected valid quality, got {reason} {m}")
        self.assertIsNone(reason)
        self.assertAlmostEqual(m["area_ratio"], 0.875, places=4)
        self.assertAlmostEqual(m["aabb_diag"], float(2.0 * np.sqrt(2.0)), places=4)

        # Valid 2: clean lossless planar collapse (8 flat tris -> 2 flat tris spanning [0,2]x[0,2]).
        # Exact area (ratio=1.0), edge_ratio=2.0, within AABB (new_diag_ratio=1.0) -> MUST PASS!
        clean_flat = np.array([0, 2, 8, 0, 8, 6], dtype=np.uint32)
        ok, reason, m = dvm.check_decimation_quality(pos, orig, clean_flat)
        self.assertTrue(ok, f"expected clean flat collapse to pass, got {reason} {m}")
        self.assertAlmostEqual(m["area_ratio"], 1.0, places=4)
        self.assertAlmostEqual(m["edge_ratio"], 2.0, places=4)

        # Area collapse (< 0.80x): area=2.0 -> ratio 0.50 -> rejected as AreaCollapse.
        collapsed = np.array([0, 1, 4, 0, 4, 3, 1, 2, 5, 1, 5, 4], dtype=np.uint32)
        ok, reason, m = dvm.check_decimation_quality(pos, orig, collapsed)
        self.assertFalse(ok)
        self.assertEqual(reason, "AreaCollapse")
        self.assertAlmostEqual(m["area_ratio"], 0.50, places=4)

        # Area explosion (> 1.25x): big chord triangle (area=50.0 -> ratio 12.5x) -> rejected as AreaExplosion.
        exploded = np.array([0, 9, 10], dtype=np.uint32)
        ok, reason, m = dvm.check_decimation_quality(pos, orig, exploded)
        self.assertFalse(ok)
        self.assertEqual(reason, "AreaExplosion")
        self.assertGreater(m["area_ratio"], 1.25)

        # Out-of-AABB edge jump with exact preserved area (4.0 -> 4.0) -> rejected as MaxEdgeExplosion.
        oob_edge = np.array([0, 11, 12], dtype=np.uint32)  # base=4, height=2 => area=4.0, edge=sqrt(20)~4.47 > diag 2.83
        ok, reason, m = dvm.check_decimation_quality(pos, orig, oob_edge)
        self.assertFalse(ok)
        self.assertEqual(reason, "MaxEdgeExplosion")
        self.assertAlmostEqual(m["area_ratio"], 1.0, places=4)
        self.assertGreater(m["new_diag_ratio"], 1.0)

        # Extreme >10x edge explosion spanning >35% of AABB diagonal (fine 12x12 grid -> 2 full-span tris):
        # orig_max_edge = sqrt(2)/12, new_max_edge = sqrt(2) -> edge_ratio=12.0 > 10.0, new_diag_ratio=1.0 > 0.35.
        gpos, _, _, _, gtris = _make_split_uv1_grid(12, 12)
        # Find exact 4 outer corners (0,0), (1,0), (1,1), (0,1).
        c00 = int(np.where((gpos[:, 0] == 0.0) & (gpos[:, 1] == 0.0))[0][0])
        c10 = int(np.where((gpos[:, 0] == 1.0) & (gpos[:, 1] == 0.0))[0][0])
        c11 = int(np.where((gpos[:, 0] == 1.0) & (gpos[:, 1] == 1.0))[0][0])
        c01 = int(np.where((gpos[:, 0] == 0.0) & (gpos[:, 1] == 1.0))[0][0])
        ok, reason, m = dvm.check_decimation_quality(gpos, gtris, np.array([c00, c10, c11, c00, c11, c01], dtype=np.uint32))
        self.assertFalse(ok)
        self.assertEqual(reason, "MaxEdgeExplosion")
        self.assertGreater(m["edge_ratio"], dvm.MAX_EDGE_RATIO)
        self.assertGreater(m["new_diag_ratio"], dvm.MAX_EDGE_DIAG_RATIO)

        # Curved-conduit / wire chord inflation: area_ratio in (1.15, 1.25], edge_ratio > 1.50,
        # and new_diag_ratio > 0.30 -> rejected as ChordExplosion.
        # Add an overlapping extra triangle (area=4.8 -> ratio 1.20) with edge=2*sqrt(2) (er=2.0, nDR=1.0).
        chord_pos = np.vstack([pos, [[0.0, 0.0, 0.0], [1.6, 0.0, 0.0], [0.0, 1.0, 0.0]]]).astype("<f4")
        chord_inflated = np.array([0, 2, 8, 0, 8, 6, 13, 14, 15], dtype=np.uint32)  # area = 4.0 + 0.8 = 4.8 (1.20x)
        ok, reason, m = dvm.check_decimation_quality(chord_pos, orig, chord_inflated)
        self.assertFalse(ok)
        self.assertEqual(reason, "ChordExplosion")
        self.assertAlmostEqual(m["area_ratio"], 1.20, places=4)
        self.assertGreater(m["new_diag_ratio"], dvm.MAX_CHORD_DIAG_RATIO)

        # High-detail submesh with localized edge growth (new_diag_ratio <= 0.30) and area_ratio=1.18
        # (e.g. dense 38k->2.5k radiator mesh) -> MUST PASS!
        ok, reason, m = dvm.check_decimation_quality(
            chord_pos, orig, chord_inflated, max_chord_diag_ratio=1.05,
        )
        self.assertTrue(ok, f"expected localized edge growth below chord diag cap to pass, got {reason} {m}")

        # Non-finite (NaN) vertex coordinates must be cleanly rejected.
        nan_pos = pos.copy()
        nan_pos[11] = [np.nan, 0.0, 0.0]
        ok, reason, _ = dvm.check_decimation_quality(nan_pos, orig, np.array([0, 1, 11], dtype=np.uint32))
        self.assertFalse(ok)
        self.assertEqual(reason, "NonFiniteOutput")

    @staticmethod
    def _slats_and_panel(details=0, gap=0.0):
        # Repeated thin boxes with hard edges and compact lightmap islands.
        pos, nrm, uv1, tris = [], [], [], []

        def box(size, center, open_back=False):
            for k in range(3):
                for sign in (-1, 1):
                    if open_back and k == 2 and sign < 0:
                        continue
                    base = len(pos)
                    for a, b in ((0, 0), (1, 0), (1, 1), (0, 1)):
                        v = np.roll([sign * .5, sign * (a - .5), b - .5], k)
                        pos.append(v * size + center)
                        nrm.append(np.roll([sign, 0, 0], k))
                        uv1.append([.009 * k + .004 * a, .009 * sign + .004 * b])
                    tris.extend(base + j for j in (0, 1, 2, 0, 2, 3))

        for i in range(24):
            box([.25, .05, .02], [0, i * .07, 0])
        if details:
            base = len(pos)
            pos.extend([[-.5, 0, -gap], [.5, 0, -gap], [.5, 1, -gap], [-.5, 1, -gap]])
            nrm.extend([[0, 0, 1]] * 4)
            uv1.extend([[0, 0], [.004, 0], [.004, .004], [0, .004]])
            tris.extend(base + j for j in (0, 1, 2, 0, 2, 3))
            for i in range(details):
                box([.045, .045, .012], [.25, i * .05 + .03, .006], open_back=True)
        return (np.array(pos, "<f4"), np.array(nrm, "<f4"),
                np.array(uv1, "<f4"), np.array(tris, "<u4"))

    def test_qem_thin_slats_keep_hard_faces_and_charts(self):
        pos, nrm, uv1, tris = self._slats_and_panel()
        with dvm.QemWorker(dvm.ensure_qem_helper()) as worker:
            out, _ = worker.decimate(pos, tris, target_tris=12, nrm=nrm, uv1=uv1)
        np.testing.assert_array_equal(out, tris)

    def test_shared_atlas_keeps_open_slats_among_large_charts(self):
        # Remove one end cap from each slat. Five banks of small charts
        # can collapse across corners, while two large-chart banks dilute
        # the damage to 120 of 840 faces, below the 25% oblique cutoff.
        pos, nrm, uv1, tris = self._slats_and_panel()
        slats = tris.reshape(-1, 6, 6)[:, 1:, :].ravel()
        offsets = np.arange(7, dtype=np.uint32)
        indices = (slats + offsets[:, None] * len(pos)).ravel()
        banks = np.tile(pos, (7, 1))
        banks[:, 0] += np.repeat(offsets, len(pos)) * .3
        atlas = np.tile(uv1, (7, 1))
        atlas[5 * len(pos):] *= 16
        with dvm.QemWorker(dvm.ensure_qem_helper()) as worker:
            out, _ = worker.decimate(banks, indices, 12, nrm=np.tile(nrm, (7, 1)), uv1=atlas)
        np.testing.assert_array_equal(out, indices)

    def test_relief_keeps_fronts_and_requires_dense_world_space_backing(self):
        with dvm.QemWorker(dvm.ensure_qem_helper()) as worker:
            for count, gap, world in ((16, 0, True), (15, 0, True), (16, .03, True), (16, 0, False)):
                with self.subTest(count=count, gap=gap, world=world):
                    pos, nrm, uv1, tris = self._slats_and_panel(count, gap)
                    out, _ = worker.decimate(pos, tris, target_tris=12, nrm=nrm, uv1=uv1, world_space=world)
                    expected = tris
                    if count == 16 and gap == 0 and world:
                        # The last two triangles of each five-sided detail face forward.
                        fronts = tris[-count * 30:].reshape(count, 30)[:, -6:]
                        expected = np.concatenate([tris[:-count * 30], fronts.ravel()])
                    np.testing.assert_array_equal(out, expected)

    def test_local_relief_uses_relative_depth_and_requires_dense_repetition(self):
        with dvm.QemWorker(dvm.ensure_qem_helper()) as worker:
            for count in (63, 64):
                pos, nrm, uv1, tris = self._slats_and_panel(count)
                # Arrange four columns on the same backing panel.
                for i, box in enumerate(pos[-count * 20:].reshape(count, 20, 3)):
                    box[:, 0] += -.6 + .2 * (i // 16)
                    box[:, 1] -= .8 * (i // 16)
                fronts = tris[-count * 30:].reshape(count, 30)[:, -6:]
                expected = np.concatenate([tris[:-count * 30], fronts.ravel()]) if count == 64 else tris
                for scale in (.01, 1., 100.):
                    with self.subTest(count=count, scale=scale):
                        out, _ = worker.decimate(pos * scale, tris, 12, nrm=nrm, uv1=uv1)
                        np.testing.assert_array_equal(out, expected)

    def test_qem_compact_uv1_patch_simplifies_micro_charts(self):
        # Small prop packed inside a 0.03 x 0.03 lightmap patch with split micro-charts:
        # compact_uv1 allows bridging nearby micro-charts cleanly down to target.
        pos, nrm, uv1, _, tris = _make_split_uv1_grid(16, 16)
        compact_uv1 = (uv1 * np.float32(0.03)).astype("<f4")
        exe = dvm.ensure_qem_helper()
        with dvm.QemWorker(exe) as worker:
            out, err = worker.decimate(pos, tris, target_tris=8, nrm=nrm, uv1=compact_uv1, max_error=0.015)
        out_tris = out.reshape(-1, 3)
        self.assertLessEqual(len(out_tris), 10)
        self.assertGreaterEqual(len(out_tris), 2)
        self.assertLess(err, 1e-4)
        self.assertFalse(np.any((out_tris[:, 0] == out_tris[:, 1]) | (out_tris[:, 1] == out_tris[:, 2]) | (out_tris[:, 2] == out_tris[:, 0])))

    def test_qem_preserves_uv1_charts_borders_and_is_deterministic(self):
        pos, nrm, uv1, charts, tris = _make_split_uv1_grid(16, 16)
        exe = dvm.ensure_qem_helper()
        with dvm.QemWorker(exe) as worker:
            out1, err1 = worker.decimate(pos, tris, target_tris=20, nrm=nrm, uv1=uv1, max_error=0.02)
            out2, err2 = worker.decimate(pos, tris, target_tris=20, nrm=nrm, uv1=uv1, max_error=0.02)

        np.testing.assert_array_equal(out1, out2)
        self.assertEqual(err1, err2)
        out_tris = out1.reshape(-1, 3)
        self.assertLessEqual(len(out_tris), 20)
        self.assertGreaterEqual(len(out_tris), 4)
        self.assertLess(err1, 1e-4)

        # Zero degenerate triangles and zero cross-UV1-chart triangles (zero lightmap bleeding!).
        for a, b, c in out_tris:
            self.assertEqual(len({int(a), int(b), int(c)}), 3)
            self.assertEqual(charts[a], charts[b])
            self.assertEqual(charts[b], charts[c])

        # Total surface area of unit square preserved (border corners stay intact!).
        p0, p1, p2 = pos[out_tris[:, 0]], pos[out_tris[:, 1]], pos[out_tris[:, 2]]
        area = 0.5 * np.linalg.norm(np.cross(p1 - p0, p2 - p0), axis=1).sum()
        self.assertAlmostEqual(float(area), 1.0, places=4)

    def test_qem_welds_fragmented_uv0_cylinder(self):
        pos, nrm, uv0, uv1, tris = _make_fragmented_uv0_cylinder(24, 32)
        orig_tris = len(tris) // 3
        self.assertEqual(orig_tris, 24 * 32 * 2)
        exe = dvm.ensure_qem_helper()
        with dvm.QemWorker(exe) as worker:
            out, err = worker.decimate(pos, tris, target_tris=200, nrm=nrm, uv0=uv0, uv1=uv1, max_error=0.02)
        out_tris = out.reshape(-1, 3)
        self.assertLessEqual(len(out_tris), 220)
        self.assertLess(len(out_tris), orig_tris // 5)
        self.assertLessEqual(err, 0.0201)
        self.assertFalse(np.any((out_tris[:, 0] == out_tris[:, 1]) | (out_tris[:, 1] == out_tris[:, 2]) | (out_tris[:, 2] == out_tris[:, 0])))

    def test_patch_assets_meshes_inplace_16_and_32_bit_and_verification(self):
        tree = _mesh_typetree()
        for idx_fmt, dtype in ((0, "<u2"), (1, "<u4")):
            with tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                tex_blob = b"TEX2D_IMMUTABLE_PAYLOAD_12345678"
                other_mesh_blob = b"UNTOUCHED_MESH_BYTES_ABCDEF01234"
                ib0 = np.array([0, 1, 2, 0, 2, 3, 1, 3, 4, 2, 4, 5], dtype=dtype).tobytes()
                ib1 = np.array([0, 1, 2], dtype=dtype).tobytes()
                sms = [
                    {"firstByte": 0, "indexCount": 12, "topology": 0, "baseVertex": 10, "firstVertex": 0, "vertexCount": 6},
                    {"firstByte": len(ib0), "indexCount": 3, "topology": 0, "baseVertex": 0, "firstVertex": 0, "vertexCount": 3},
                ]
                mesh_blob, ic_pos, ib_pos = _build_mesh_blob("Radiator", sms, idx_fmt, ib0 + ib1)

                tex_start = 16
                other_start = tex_start + len(tex_blob)
                mesh_start = other_start + len(other_mesh_blob)
                orig_bytes = (b"HDR!" * 4) + tex_blob + other_mesh_blob + mesh_blob
                src_path = root / "level3"
                src_path.write_bytes(orig_bytes)

                def fake_load(stream):
                    data = stream.read() if hasattr(stream, "read") else Path(stream).read_bytes()
                    ic0 = struct.unpack_from("<I", data, mesh_start + ic_pos[0])[0]
                    ic1 = struct.unpack_from("<I", data, mesh_start + ic_pos[1])[0]
                    ib_now = data[mesh_start + ib_pos:mesh_start + ib_pos + len(ib0) + len(ib1)]
                    cur_sms = [
                        dict(sms[0], indexCount=ic0),
                        dict(sms[1], indexCount=ic1),
                    ]
                    tex_obj = SimpleNamespace(
                        path_id=1, type=SimpleNamespace(name="Texture2D"),
                        byte_start=tex_start, byte_size=len(tex_blob),
                    )
                    other_obj = SimpleNamespace(
                        path_id=2, type=SimpleNamespace(name="Mesh"),
                        byte_start=other_start, byte_size=len(other_mesh_blob),
                    )
                    mesh_obj = SimpleNamespace(
                        path_id=6, type=SimpleNamespace(name="Mesh", value=43),
                        byte_start=mesh_start, byte_size=len(mesh_blob),
                        serialized_type=SimpleNamespace(node=tree),
                        parse_as_dict=lambda: {
                            "m_SubMeshes": cur_sms,
                            "m_IndexFormat": idx_fmt,
                            "m_IndexBuffer": ib_now,
                            "m_VertexData": {"m_VertexCount": 20},
                        },
                    )
                    return SimpleNamespace(file=SimpleNamespace(
                        header=SimpleNamespace(endian="<"),
                        objects={1: tex_obj, 2: other_obj, 6: mesh_obj},
                    ))

                fake_unitypy = SimpleNamespace(load=fake_load)
                new_ib0 = np.array([0, 1, 2, 0, 2, 5], dtype=dtype).tobytes()
                with patch.dict(sys.modules, {"UnityPy": fake_unitypy}):
                    patched = dvm.patch_assets_meshes(src_path, {6: {0: new_ib0}})
                    self.assertEqual(len(patched), len(orig_bytes))
                    # indexCount updated to 6, submesh 1 untouched, trailing bytes zeroed, Texture2D untouched.
                    self.assertEqual(struct.unpack_from("<I", patched, mesh_start + ic_pos[0])[0], 6)
                    self.assertEqual(struct.unpack_from("<I", patched, mesh_start + ic_pos[1])[0], 3)
                    self.assertEqual(patched[mesh_start + ib_pos:mesh_start + ib_pos + len(new_ib0)], new_ib0)
                    self.assertEqual(
                        patched[mesh_start + ib_pos + len(new_ib0):mesh_start + ib_pos + len(ib0)],
                        b"\0" * (len(ib0) - len(new_ib0)),
                    )
                    self.assertEqual(
                        patched[mesh_start + ib_pos + len(ib0):mesh_start + ib_pos + len(ib0) + len(ib1)],
                        ib1,
                    )
                    self.assertEqual(patched[tex_start:tex_start + len(tex_blob)], tex_blob)
                    self.assertEqual(patched[other_start:other_start + len(other_mesh_blob)], other_mesh_blob)

                    # Out-of-bounds index (+ baseVertex=10 >= vcount=20) must fail self-verification.
                    oob_ib0 = np.array([0, 1, 10], dtype=dtype).tobytes()
                    with self.assertRaisesRegex(ValueError, "out-of-bounds"):
                        dvm.patch_assets_meshes(src_path, {6: {0: oob_ib0}})

                    # Degenerate triangle must fail self-verification.
                    deg_ib0 = np.array([0, 1, 1], dtype=dtype).tobytes()
                    with self.assertRaisesRegex(ValueError, "degenerate"):
                        dvm.patch_assets_meshes(src_path, {6: {0: deg_ib0}})

    def test_decimation_version_and_rules_digest(self):
        self.assertGreaterEqual(dvm.DECIMATION_VERSION, 2)
        d1 = dvm.DECIMATION_RULES_DIGEST
        d2 = dvm.decimation_rules_digest()
        self.assertEqual(d1, d2)
        self.assertEqual(len(d1), 64)
        self.assertTrue(all(c in "0123456789abcdef" for c in d1))

    def test_qem_micro_uv1_chart_bridging_vs_large_chart_lock(self):
        # Build a flat strip split into 16 tiny UV1 charts (each span 0.01 <= 0.04)
        # spread across total UV1 range [0.05, 0.35] (tot_span = 0.30 > 0.06, so
        # compact_uv1 is False). Per-chart micro-UV1 bridging must simplify the
        # micro-charts cleanly while preserving total area and zero degenerates.
        pos, nrm, uv1, tris = [], [], [], []
        n_strips = 16
        for i in range(n_strips):
            x0, x1 = i / n_strips, (i + 1) / n_strips
            # Keep adjacent strip charts within 0.02 UV1 distance (each chart span 0.01)
            # while total UV1 span across all 16 strips is 16 * 0.02 = 0.32 > 0.06!
            u0 = 0.05 + i * 0.02
            u1 = u0 + 0.01
            base = len(pos)
            for j in range(4):
                y0, y1 = j / 4.0, (j + 1) / 4.0
                v0, v1 = 0.1 + j * 0.0025, 0.1 + (j + 1) * 0.0025
                b = len(pos)
                pos.extend([(x0, y0, 0.0), (x1, y0, 0.0), (x1, y1, 0.0), (x0, y1, 0.0)])
                nrm.extend([(0.0, 0.0, 1.0)] * 4)
                uv1.extend([(u0, v0), (u1, v0), (u1, v1), (u0, v1)])
                tris.extend([b, b + 1, b + 2, b, b + 2, b + 3])
        pos_a = np.array(pos, dtype="<f4")
        nrm_a = np.array(nrm, dtype="<f4")
        uv1_a = np.array(uv1, dtype="<f4")
        tris_a = np.array(tris, dtype=np.uint32)
        orig_tris = len(tris_a) // 3
        self.assertEqual(orig_tris, 128)

        exe = dvm.ensure_qem_helper()
        with dvm.QemWorker(exe) as worker:
            out, err = worker.decimate(pos_a, tris_a, target_tris=12, nrm=nrm_a, uv1=uv1_a, max_error=0.015)
        out_tris = out.reshape(-1, 3)
        self.assertLess(len(out_tris), orig_tris // 3)
        self.assertLess(err, 1e-4)
        p0, p1, p2 = pos_a[out_tris[:, 0]], pos_a[out_tris[:, 1]], pos_a[out_tris[:, 2]]
        area = 0.5 * np.linalg.norm(np.cross(p1 - p0, p2 - p0), axis=1).sum()
        self.assertAlmostEqual(float(area), 1.0, places=3)

    def test_real_scenes_level30_level32_level38_decimation_and_chord_guards(self):
        try:
            import UnityPy  # noqa: F401
        except ImportError:
            self.skipTest("UnityPy is not installed")
        sys.path.insert(0, str(REPO / "tests"))
        import test_vita_static_batch_scenes as batch_scenes

        sh_data = batch_scenes.locate_sh_data()
        if sh_data is None:
            self.skipTest("SUPERHOT SH_Data directory not available")

        with tempfile.TemporaryDirectory() as tmp:
            summary = dvm.decimate_dir(
                sh_data,
                Path(tmp),
                only_files={"level30", "level32", "level38"},
            )
        by_file = {f["file"]: f for f in summary["files"]}
        self.assertIn("level30", by_file)
        self.assertIn("level32", by_file)
        self.assertIn("level38", by_file)

        # level30 (TowerBorder): uniform cables + biurowiec-mini-01 + Cube_002 cleanly decimated (>200k saved).
        lv30_saved = by_file["level30"]["tris_before"] - by_file["level30"]["tris_after"]
        self.assertGreaterEqual(lv30_saved, 200_000)

        # level32 (TowerCorridor): corridor cable bundles + server racks cleanly decimated (>400k saved).
        lv32_saved = by_file["level32"]["tris_before"] - by_file["level32"]["tris_after"]
        self.assertGreaterEqual(lv32_saved, 400_000)

        # level38 (PowerPlant3): heavy pipes/buildings decimated (>300k saved), while curved-conduit
        # chord explosions (Cylinder_004/002 AreaExplosion + Cylinder_002/001 ChordExplosion) remain rejected.
        lv38_saved = by_file["level38"]["tris_before"] - by_file["level38"]["tris_after"]
        self.assertGreaterEqual(lv38_saved, 300_000)
        self.assertGreaterEqual(summary["quality_rejected"].get("AreaExplosion", 0), 16)
        self.assertGreaterEqual(summary["quality_rejected"].get("ChordExplosion", 0), 12)
        self.assertGreaterEqual(summary["dense_meshes_excluded"].get("WireSubMesh", 0), 8)

    def test_real_scenes_level33_and_level28_repeated_props_and_area_fallback(self):
        try:
            import UnityPy
        except ImportError:
            self.skipTest("UnityPy is not installed")
        sys.path.insert(0, str(REPO / "tests"))
        import test_vita_static_batch_scenes as batch_scenes

        sh_data = batch_scenes.locate_sh_data()
        if sh_data is None:
            self.skipTest("SUPERHOT SH_Data directory not available")

        # Verify find_repeated_static_submeshes catches level33's 55x server walls + 22x lamps.
        env33 = UnityPy.load(str(sh_data / "level33"))
        rep33 = dvm.find_repeated_static_submeshes(env33.file)
        self.assertGreaterEqual(len(rep33), 75)

        with tempfile.TemporaryDirectory() as tmp:
            summary = dvm.decimate_dir(
                sh_data,
                Path(tmp),
                only_files={"level28", "level33", "sharedassets32.assets"},
            )
            by_file = {f["file"]: f for f in summary["files"]}
            self.assertIn("level33", by_file)
            self.assertIn("level28", by_file)

            # Budget for protected rack faces separately. The old 58k ceiling
            # included missing panels and triangles spanning UV islands.
            lv33_saved = by_file["level33"]["tris_before"] - by_file["level33"]["tris_after"]
            self.assertGreaterEqual(lv33_saved, 173_000)

            dec33_env = UnityPy.load(io.BytesIO((Path(tmp) / "level33").read_bytes()))
            mf_mesh = {}
            sms_by_mesh = {}
            rack_meshes = {}
            for pid, obj in dec33_env.file.objects.items():
                if obj.type.name == "MeshFilter":
                    d = obj.parse_as_dict()
                    if d["m_Mesh"]["m_FileID"] == 0:
                        mf_mesh[d["m_GameObject"]["m_PathID"]] = d["m_Mesh"]["m_PathID"]
                elif obj.type.name == "Mesh":
                    sms_by_mesh[pid] = obj.parse_as_dict().get("m_SubMeshes") or []
            rack_go = {pid for pid, obj in dec33_env.file.objects.items()
                       if obj.type.name == "GameObject" and "routers" in obj.read().m_Name}

            def check_rack_faces(mesh, sm, pos, nrm):
                idx = np.frombuffer(bytes(mesh["m_IndexBuffer"]), offset=sm["firstByte"],
                                    count=sm["indexCount"], dtype="<u4" if mesh["m_IndexFormat"] else "<u2")
                idx = idx.astype(np.int64).reshape(-1, 3) + sm.get("baseVertex", 0)
                self.assertGreater(len(idx), 0)
                verts = pos[idx]
                norm = np.cross(verts[:, 1] - verts[:, 0], verts[:, 2] - verts[:, 0])
                dots = (norm[:, None, :] * nrm[idx]).sum(axis=2)
                self.assertTrue(np.all(dots >= -0.2 * np.linalg.norm(norm, axis=1)[:, None]))
                return len(idx)

            rack_count = rack_tris = 0
            active_static_tris = 0
            for obj in dec33_env.file.objects.values():
                if obj.type.name != "MeshRenderer":
                    continue
                d = obj.parse_as_dict()
                sbi = d.get("m_StaticBatchInfo") or {}
                if not d.get("m_Enabled", True) or sbi.get("subMeshCount", 0) <= 0:
                    continue
                mpid = mf_mesh.get(d["m_GameObject"]["m_PathID"], 0)
                sms = sms_by_mesh.get(mpid, [])
                fs = int(sbi["firstSubMesh"])
                sc = int(sbi["subMeshCount"])
                for si in range(fs, min(fs + sc, len(sms))):
                    active_static_tris += int(sms[si]["indexCount"]) // 3
                    if d["m_GameObject"]["m_PathID"] in rack_go:
                        rack_count += 1
                        if mpid not in rack_meshes:
                            mesh = dec33_env.file.objects[mpid].parse_as_dict()
                            _, pos, nrm, _, _ = dvm.decode_vertex_attributes(sh_data, mesh)
                            rack_meshes[mpid] = (mesh, pos, nrm)
                        mesh, pos, nrm = rack_meshes[mpid]
                        sm = sms[si]
                        rack_tris += check_rack_faces(mesh, sm, pos, nrm)
            self.assertEqual(rack_count, 11)
            self.assertLessEqual(rack_tris, 27_500)
            self.assertLessEqual(active_static_tris - rack_tris, 48_000)
            self.assertLessEqual(active_static_tris, 75_000)

            # The double cabinet also occurs outside the static batches. Follow
            # the external reference, including copies with no baked lightmap.
            shared = set()
            for obj in dec33_env.file.objects.values():
                if obj.type.name != "MeshFilter":
                    continue
                d = obj.parse_as_dict()
                ref = d["m_Mesh"]
                if d["m_GameObject"]["m_PathID"] in rack_go and ref["m_FileID"]:
                    file = dec33_env.file.externals[ref["m_FileID"] - 1].path
                    shared.add((file, ref["m_PathID"]))
            self.assertTrue(shared)
            for file, pid in shared:
                asset = UnityPy.load(io.BytesIO((Path(tmp) / file).read_bytes())).file
                mesh = asset.objects[pid].parse_as_dict()
                _, pos, nrm, _, _ = dvm.decode_vertex_attributes(sh_data, mesh)
                self.assertEqual(len(mesh["m_SubMeshes"]), 1)
                sm = mesh["m_SubMeshes"][0]
                self.assertLessEqual(check_rack_faces(mesh, sm, pos, nrm), 7_000)

            # level28: progressive AreaCollapse fallback saves >= 13k tris without AreaCollapse regression.
            lv28_saved = by_file["level28"]["tris_before"] - by_file["level28"]["tris_after"]
            self.assertGreaterEqual(lv28_saved, 13_000)


if __name__ == "__main__":
    unittest.main()
