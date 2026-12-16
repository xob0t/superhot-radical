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

# Keep walking through the automatic restart. Ages are relative to the first entry.
RESTART_FRAME = 4091
RESTART_FRAMES = 4150
RESTART_WALK = [(3555, "down W"), (4095, "up W")]
RESTART_KEYS = "".join(f"frame {f} {event}\n" for f, event in [EVENTS[0], *RESTART_WALK])
RESTART_POSITIONS = {
    **{age: pos for age, pos in resume.CORRIDOR_POSITIONS.items() if age <= 375},
    425: (7.0893, -1.3900, -15.5259),
    465: (7.0319, -1.3900, -13.5267),
    470: (7.0248, -1.3900, -13.2768),
    RESTART_FRAME - ENTRY: (7.1690, -1.3900, -18.3000),
}
CLOCK = {3300: 0.30169584901523194}
RESTART_CLOCK = {
    **CLOCK, 3696: 1.159216570, 3697: 1.160883237,
    4085: 1.792549963, 4090: 1.800883297, RESTART_FRAME: 1.800929130,
}


def capture(game, source, restart=False):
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
    (root / "keys.txt").write_text(RESTART_KEYS if restart else KEYS, encoding="ascii")
    positions = RESTART_POSITIONS if restart else resume.CORRIDOR_POSITIONS
    clock = RESTART_CLOCK if restart else CLOCK
    samples = ",".join(map(str, sorted({ENTRY + age for age in positions} | clock.keys())))
    env = harness.child_env(RADICAL_INPUT_SCRIPT="keys.txt", RADICAL_FIXED_DISPLAY="960x544",
                            RADICAL_STATE_HASH=1, RADICAL_STATE_HASH_DETAIL=samples, RADICAL_RENDER_SHOT=samples)
    if port.run(engine, game.resolve(), RESTART_FRAMES if restart else FRAMES, work=root, env=env):
        raise ValueError("third-room reload failed")
    return root


def check_route(log, report, callbacks, restart=False):
    loads = resume.scene_loads(log)
    expected = [("0", "PCFirst"), ("1", "SHMenu"), ("5", resume.THIRD)]
    if restart:
        expected.append(("5", resume.THIRD))
    if [(m[1], m[2]) for m in loads] != expected:
        raise ValueError("unexpected third-room scene sequence")
    if restart and int(loads[3][3]) != RESTART_FRAME:
        raise ValueError("unexpected third-room restart timing")
    if not 0 <= int(loads[1][3]) < EVENTS[0][0] or int(loads[2][3]) != ENTRY:
        raise ValueError("unexpected resume timing")
    inputs = re.findall(r"^I input-script frame (\d+): (.+)$", log, re.MULTILINE)
    walk = RESTART_WALK if restart else WALK
    if [(int(f), event) for f, event in inputs] != [EVENTS[0], (3002, "up Return (tap)"), *walk]:
        raise ValueError("unexpected reload input")
    frames = RESTART_FRAMES if restart else FRAMES
    for method, count in (("Start", 2 if restart else 1), ("Update", frames - ENTRY)):
        if callbacks.get(f"{resume.THIRD}FlowControl.{method}") != (count, 0):
            raise ValueError(f"unexpected third-room {method} count")
    end = f"end of run: active scene '{resume.THIRD}',"
    if end not in log or end not in report or "NATIVE CRASH:" in report:
        raise ValueError("incomplete third room")


def check_clock(state, restart=False):
    # An extra normal-speed tick adds 0.0082875 s even with identical positions.
    expected = RESTART_CLOCK if restart else CLOCK
    seen = set()
    for line in state:
        if not line.startswith("DETAIL ") or " s=- globals " not in line:
            continue
        fields = dict(item.split("=", 1) for item in line.split() if "=" in item)
        frame = int(fields.get("f", "-1"))
        if frame in expected:
            actual = float(fields.get("time", "nan"))
            if frame in seen or not math.isclose(actual, expected[frame], abs_tol=1e-6):
                raise ValueError(f"unexpected scaled time {actual} at frame {frame}")
            seen.add(frame)
    if missing := expected.keys() - seen:
        raise ValueError(f"missing clock sample at frame {min(missing)}")


def check(root, restart=False):
    if (root / "keys.txt").read_text(encoding="ascii") != (RESTART_KEYS if restart else KEYS):
        raise ValueError("wrong reload script")
    log, report, callbacks, stubs = resume.read_capture(root, RESTART_FRAMES if restart else FRAMES)
    check_route(log, report, callbacks, restart)
    with (root / "run" / "state.tsv").open(encoding="utf-8") as state:
        check_clock(state, restart)
        state.seek(0)
        positions = RESTART_POSITIONS if restart else resume.CORRIDOR_POSITIONS
        error = resume.check_positions(state, positions, ENTRY, "corridor")
    outcome = f"restart at frame {RESTART_FRAME}" if restart else "walk and stop"
    print(f"PASS third-room reload, {outcome}. Maximum position error {error:.6f} Unity units. "
          f"{stubs} distinct stubs, no managed exceptions.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--game", type=Path, help="folder containing SH_Data")
    mode.add_argument("--check", type=Path, help="check a saved third-room run")
    parser.add_argument("--from-resume", type=Path, help="verified second clear under work/resume-*")
    parser.add_argument("--restart", action="store_true", help="keep walking and check the automatic restart")
    args = parser.parse_args()
    if bool(args.from_resume) != bool(args.game):
        parser.error("use --game with --from-resume or --check alone")
    try:
        check(args.check or capture(args.game, args.from_resume, args.restart), args.restart)
    except (OSError, ValueError) as error:
        sys.exit(f"FAIL {error}")
