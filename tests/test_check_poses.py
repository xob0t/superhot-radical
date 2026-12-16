"""Synthetic recorded transforms, independent of Unity and the game installation."""

from contextlib import redirect_stdout
import io
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import check_poses as poses


def reference(frame, owner, x, name="Node", rotation="0, 0, 0, 1"):
    return f"{frame} BODYPOSE {owner} {name} ({x}, 0, 0) ({rotation}) (1, 0, 0, 0) -\n"


def detail(frame, obj, x, name="Node", rotation="rx=0 ry=0 rz=0 rw=1"):
    return f"DETAIL f={frame} s=- go id={obj} sub=0 px={x} py=0 pz=0 {rotation} path=Root/{name}\n"


class PoseTest(unittest.TestCase):
    def compare(self, state, bodies, **kwargs):
        output = io.StringIO()
        with redirect_stdout(output):
            poses.check(state, bodies, **kwargs)
        return output.getvalue().splitlines()

    def test_binds_at_first_shared_frame_before_filtering_output(self):
        bodies = [reference(f, owner, x) for f in (1, 2, 3) for owner, x in ((-1, 0), (-2, 4))]
        state = [detail(2, 80, 4), detail(2, 60, 0), detail(3, 60, 3), detail(3, 80, 0)]
        rows = self.compare(state, bodies, frames=[3])
        self.assertEqual(rows, ["frame 3 instance -2 max position 4.0000000 max degrees 0.000000",
                                "frame 3 instance -1 max position 3.0000000 max degrees 0.000000"])
        self.assertEqual(self.compare(state, bodies, instance=-1, frames=[3]), rows[1:])
        with self.assertRaises(ValueError):
            self.compare(state, bodies)  # frame 1 has no Radical samples
        with self.assertRaises(ValueError):
            self.compare(state, bodies[:-1], frames=[3])

    def test_world_rotation_and_distance_maxima_are_independent(self):
        bodies = [reference(0, 1, 0), reference(0, 1, 0, "Second Node")]
        state = [detail(0, 1, 2), detail(0, 2, 0, "Second Node", "rx=3 ry=0 rz=0 rw=3")]
        self.assertEqual(self.compare(state, bodies, position_limit=2, angle_limit=91),
                         ["frame 0 instance 1 max position 2.0000000 max degrees 90.000000"])
        for limits in (dict(position_limit=1.99), dict(angle_limit=89), dict(angle_limit=float("nan")),
                       dict(position_limit=-1)):
            with self.assertRaises(ValueError):
                self.compare(state, bodies, **limits)

    def test_negated_quaternion(self):
        rows = self.compare([detail(0, 3, 0, rotation="rx=-1 ry=0 rz=0 rw=-1")],
                            [reference(0, 1, 0, rotation="1, 0, 0, 1")], angle_limit=0)
        self.assertEqual(len(rows), 1)

    def test_rejects_missing_duplicate_ambiguous_and_invalid_evidence(self):
        body = reference(0, 1, 0)
        row = detail(0, 10, 0)
        for state, bodies in (([], [body]), ([row], []), ([row], [body, body]),
                              ([row, row], [body]), ([row], [body, reference(0, 2, 1)]),
                              ([detail(0, 10, -1), detail(0, 11, 1)], [body]),
                              ([row, detail(1, 11, 0)], [body, reference(1, 1, 0)]),
                              ([row], [reference(0, 1, "inf")]), ([detail(0, 10, "nan")], [body]),
                              ([row.replace("rw=1", "rw=0")], [body]),
                              ([row], [reference(0, 1, 0, rotation="1, 0, nan, 0")])):
            with self.subTest(state=state, bodies=bodies), self.assertRaises(ValueError):
                self.compare(state, bodies)
