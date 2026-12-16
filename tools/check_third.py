"""Check a fresh launch from a previously verified second clear."""

import argparse
import math
from pathlib import Path
import re
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_resume as resume

ENTRY = 3225
FRAMES = ENTRY + max(resume.CORRIDOR_POSITIONS) + 1
WALK = [(ENTRY + f - resume.ENTRY, event) for f, event in resume.CORRIDOR_EVENTS]
EVENTS = [resume.EVENTS[0], *WALK]
KEYS = "".join(f"frame {f} {event}\n" for f, event in EVENTS)


def capture(game, source):
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    import port

    # Require a genuine alley replay and handover before copying any save.
    keys = (source / "keys.txt").read_text(encoding="ascii")
    resume.check(source, corridor=keys == resume.CORRIDOR_KEYS)
    engine = port.locate().radical(needs=port.API, exe=True)
    harness = port.load_module("coverage_common", engine / "tools/coverage/common.py")
    root = Path(tempfile.mkdtemp(prefix="third-", dir=port.WORK))
    print(f"Saving third-room reload under {root}", flush=True)
    resume.copy_sandbox(port.WORK, source, root / "sandbox", second_clear=True)
    (root / "keys.txt").write_text(KEYS, encoding="ascii")
    samples = ",".join(str(ENTRY + age) for age in resume.CORRIDOR_POSITIONS)
    env = harness.child_env(RADICAL_INPUT_SCRIPT="keys.txt", RADICAL_FIXED_DISPLAY="960x544",
                            RADICAL_STATE_HASH=1, RADICAL_STATE_HASH_DETAIL=samples, RADICAL_RENDER_SHOT=samples)
    if port.run(engine, game.resolve(), FRAMES, work=root, env=env):
        raise ValueError("third-room reload failed")
    return root


def check_route(log, report, callbacks):
    loads = resume.scene_loads(log)
    if [(m[1], m[2]) for m in loads] != [("0", "PCFirst"), ("1", "SHMenu"), ("5", resume.THIRD)]:
        raise ValueError("expected a single load of the third room from the menu")
    if not 0 <= int(loads[1][3]) < EVENTS[0][0] or int(loads[2][3]) != ENTRY:
        raise ValueError("unexpected resume timing")
    inputs = re.findall(r"^I input-script frame (\d+): (.+)$", log, re.MULTILINE)
    if [(int(f), event) for f, event in inputs] != [EVENTS[0], (3002, "up Return (tap)"), *WALK]:
        raise ValueError("unexpected reload input")
    for method, count in (("Start", 1), ("Update", FRAMES - ENTRY)):
        if callbacks.get(f"{resume.THIRD}FlowControl.{method}") != (count, 0):
            raise ValueError(f"unexpected third-room {method} count")
    end = f"end of run: active scene '{resume.THIRD}',"
    if end not in log or end not in report or "NATIVE CRASH:" in report:
        raise ValueError("incomplete third room")


def check_clock(state):
    # Unity frameCount 3301, after the opening time scale change and before movement.
    # One extra normal-speed tick adds 0.0082875 s even with identical positions.
    frame = ENTRY + 75
    for line in state:
        if line.startswith(f"DETAIL f={frame} s=- globals "):
            fields = dict(item.split("=", 1) for item in line.split() if "=" in item)
            actual = float(fields.get("time", "nan"))
            if not math.isclose(actual, 0.30169584901523194, abs_tol=1e-6):
                raise ValueError(f"unexpected scaled time {actual} at frame {frame}")
            return
    raise ValueError(f"missing clock sample at frame {frame}")


def check(root):
    if (root / "keys.txt").read_text(encoding="ascii") != KEYS:
        raise ValueError("wrong reload script")
    log, report, callbacks, stubs = resume.read_capture(root, FRAMES)
    check_route(log, report, callbacks)
    with (root / "run" / "state.tsv").open(encoding="utf-8") as state:
        check_clock(state)
        state.seek(0)
        error = resume.check_corridor(state, ENTRY)
    print(f"PASS third-room reload, walk and stop. Maximum position error {error:.6f} Unity units. "
          f"{stubs} distinct stubs, no managed exceptions.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--game", type=Path, help="folder containing SH_Data")
    mode.add_argument("--check", type=Path, help="check a saved third-room run")
    parser.add_argument("--from-resume", type=Path, help="verified second clear under work/resume-*")
    args = parser.parse_args()
    if bool(args.from_resume) != bool(args.game):
        parser.error("use --game with --from-resume or --check alone")
    try:
        check(args.check or capture(args.game, args.from_resume))
    except (OSError, ValueError) as error:
        sys.exit(f"FAIL {error}")
