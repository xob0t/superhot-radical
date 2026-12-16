"""Compare recorded Unity BODYPOSE samples with Radical world transforms at the same frames."""

import argparse
from collections import defaultdict
import math
from pathlib import Path
import re
import sys


def pose(position, rotation):
    p, q = tuple(map(float, position)), tuple(map(float, rotation))
    length = math.hypot(*q)
    if len(p) != 3 or len(q) != 4 or not all(map(math.isfinite, (*p, length))) or not length:
        raise ValueError("invalid world position or quaternion")
    return p, tuple(v / length for v in q)


def read_reference(lines, instance):
    samples = defaultdict(dict)
    for line in lines:
        if " BODYPOSE " not in line:
            continue
        row = re.match(r"^(\d+) BODYPOSE (-?\d+) (.+?) \(([^)]*)\) \(([^)]*)\)", line)
        if not row:
            raise ValueError("malformed BODYPOSE row")
        frame, owner = int(row[1]), int(row[2])
        if instance is not None and instance != owner:
            continue
        key = owner, row[3]
        if key in samples[frame]:
            raise ValueError(f"duplicate reference sample for {key} at frame {frame}")
        samples[frame][key] = pose(row[4].split(","), row[5].split(","))
    if not samples:
        raise ValueError("no matching BODYPOSE samples")
    return samples


def read_state(lines, reference):
    names = {name for rows in reference.values() for _, name in rows}
    samples = defaultdict(dict)
    for line in lines:
        if not line.startswith("DETAIL ") or " s=- go " not in line:
            continue
        prefix, _, path = line.rstrip().partition(" path=")
        fields = dict(x.split("=", 1) for x in prefix.split() if "=" in x)
        frame = int(fields["f"])
        if frame not in reference:
            continue
        rows = samples[frame]
        name = path.rsplit("/", 1)[-1]
        if name not in names:
            continue
        obj = int(fields["id"])
        if obj in rows:
            raise ValueError(f"duplicate object {obj} at frame {frame}")
        rows[obj] = name, pose((fields[k] for k in ("px", "py", "pz")),
                               (fields[k] for k in ("rx", "ry", "rz", "rw")))
    return samples


def compare(reference, state, frames=None):
    shared = reference.keys() & state.keys()
    if not shared:
        raise ValueError("no shared frames")
    # Pin IDs before selecting output frames. Nearby instances may cross later.
    start = min(shared)
    ids = {}
    for key, (position, _) in reference[start].items():
        distances = sorted((math.dist(position, p), obj) for obj, (name, (p, _)) in state[start].items()
                           if name == key[1])
        if not distances:
            raise ValueError(f"missing object for {key} at frame {start}")
        if len(distances) > 1 and math.isclose(distances[0][0], distances[1][0], abs_tol=1e-12):
            raise ValueError(f"ambiguous object for {key} at frame {start}")
        obj = distances[0][1]
        if obj in ids.values():
            raise ValueError(f"object {obj} matched multiple reference transforms")
        ids[key] = obj

    for frame in sorted(set(frames or reference)):
        if frame not in state or frame not in reference or reference[frame].keys() != ids.keys():
            raise ValueError(f"missing or inconsistent samples at frame {frame}")
        maxima = defaultdict(list)
        for key, (p, q) in reference[frame].items():
            obj = ids[key]
            if obj not in state[frame] or state[frame][obj][0] != key[1]:
                raise ValueError(f"missing pinned object {obj} for {key} at frame {frame}")
            pos, rot = state[frame][obj][1]
            # Use the shorter chord between unit quaternions to handle q and -q
            # identically, including a zero tolerance for identical rotations.
            chord = min(math.dist(q, rot), math.dist(q, tuple(-v for v in rot)))
            degrees = math.degrees(4 * math.asin(chord / 2))
            maxima[key[0]].append((math.dist(p, pos), degrees))
        for owner, errors in sorted(maxima.items()):
            positions, angles = zip(*errors)
            yield frame, owner, max(positions), max(angles)


def check(state, bodies, instance=None, frames=None, position_limit=None, angle_limit=None):
    for limit in (position_limit, angle_limit):
        if limit is not None and (not math.isfinite(limit) or limit < 0):
            raise ValueError("limits must be finite and nonnegative")
    reference = read_reference(bodies, instance)
    samples = read_state(state, reference)
    for frame, owner, position, degrees in compare(reference, samples, frames):
        print(f"frame {frame} instance {owner} max position {position:.7f} max degrees {degrees:.6f}")
        if ((position_limit is not None and position > position_limit)
                or (angle_limit is not None and degrees > angle_limit)):
            raise ValueError(f"pose outside tolerance at frame {frame} for instance {owner}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("state", type=Path, help="Radical state.tsv with DETAIL samples")
    parser.add_argument("bodies", type=Path, help="Unity bodies.txt with matching frame numbers")
    parser.add_argument("--instance", type=int, help="select one Unity instance ID")
    parser.add_argument("--frames", type=int, nargs="+", help="report only these frames")
    parser.add_argument("--position-limit", type=float, help="maximum distance in Unity units")
    parser.add_argument("--angle-limit", type=float, help="maximum rotation difference in degrees")
    args = parser.parse_args()
    try:
        with args.state.open(encoding="utf-8") as state, args.bodies.open(encoding="utf-8") as bodies:
            check(state, bodies, args.instance, args.frames, args.position_limit, args.angle_limit)
    except (OSError, ValueError, KeyError) as error:
        sys.exit(f"FAIL {error}")
