"""Reach the first level through the opening chat with ordinary keyboard input."""

import argparse
import math
from pathlib import Path
import re
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_boot

FRAMES = 9800
INTRO = "CezaryAddictIntro_P"
# The chat advances the scripted reply one key at a time. Return submits it
# and later starts the selected menu entry. Stop typing before the level loads.
KEYS = "frame 3000 tap Return\n" + "".join(
    f"frame {3350 + 10 * i} tap {'Return' if i % 13 == 12 else 'A'}\n" for i in range(440)
)


# Match the offline Unity run at scene ages 479, 660 and 848. The first
# sample precedes W, the second is during the hold and the last follows release.
WALK_KEYS = KEYS + "frame 9431 down W\nframe 9731 up W\n"
START = (-8.3000, 7.6100, 18.9500)
STOP = (-5.1552, 7.6100, 16.7703)
WALK_SAMPLES = {9430: START, 9611: STOP, 9799: STOP}


def capture(game, walk=False):
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    import port

    engine = port.locate().radical(needs=port.API, exe=True)
    harness = port.load_module("coverage_common", engine / "tools/coverage/common.py")
    port.WORK.mkdir(exist_ok=True)
    root = Path(tempfile.mkdtemp(prefix="intro-", dir=port.WORK))
    print(f"Saving run under {root}", flush=True)
    (root / "keys.txt").write_text(WALK_KEYS if walk else KEYS, encoding="ascii")
    env = harness.child_env(RADICAL_INPUT_SCRIPT="keys.txt", RADICAL_FIXED_DISPLAY="960x544",
                            RADICAL_STATE_HASH=1, RADICAL_RENDER_SHOT="2999,4250,7250,9050,9799")
    if walk:
        env["RADICAL_STATE_HASH_DETAIL"] = ",".join(map(str, WALK_SAMPLES))
        env["RADICAL_RENDER_SHOT"] += ",9430,9611"
    if port.run(engine, game.resolve(), FRAMES, work=root, env=env):
        raise ValueError("offline run failed")
    return root


def check_route(log, report, callbacks):
    loads = re.findall(r"^I scene +LoadScene\((\d+) '([^']+)', mode=Single\) -> handle .*?"
                       r"\[(?:before )?frame (\d+)\]$", log, re.MULTILINE)
    if [(index, name) for index, name, _ in loads] != [("0", "PCFirst"), ("1", "SHMenu"), ("3", INTRO)]:
        raise ValueError(f"unexpected scene sequence {loads}")
    menu, intro = int(loads[1][2]), int(loads[2][2])
    if not (0 <= menu < 3000 and 7740 < intro <= FRAMES - 120):
        raise ValueError("expected the menu before Return and at least 120 frames in the intro")
    if "I input-script frame 3000: tap Return" not in log or "I input-script frame 7740: tap A" not in log:
        raise ValueError("missing keyboard replay")
    end = f"end of run: active scene '{INTRO}',"
    if end not in log or end not in report or "NATIVE CRASH:" in report:
        raise ValueError("incomplete intro")
    for name in ("SettingsInit.Awake", "SettingsInit.Start", "SHGUI.Update", f"{INTRO}FlowControl.Start",
                 "TimeControl.LateUpdate"):
        calls, threw = callbacks.get(name, (0, 0))
        if calls < (120 if name == "TimeControl.LateUpdate" else 1) or threw:
            raise ValueError(f"{name} threw {threw}/{calls} or did not run enough times")
    return intro


def check_walk(log, intro, state):
    if intro != 8951:
        raise ValueError(f"walk replay is out of sync, intro loaded at {intro}")
    for event in ("9431: down W", "9731: up W"):
        if f"I input-script frame {event}\n" not in log:
            raise ValueError(f"missing W event {event}")
    camera = "_Player/CameraRoot/Camera/_Camera/StandardCamera"
    wanted = {(f, path) for f in WALK_SAMPLES for path in ("_Player", camera)}
    seen = set()
    worst = 0.0
    for line in state:
        if not line.startswith("DETAIL ") or " s=- go " not in line:
            continue
        prefix, _, path = line.rstrip("\r\n").partition(" path=")
        if path not in ("_Player", camera):
            continue
        fields = dict(pair.split("=", 1) for pair in prefix.split() if "=" in pair)
        frame = int(fields.get("f", "-1"))
        if frame not in WALK_SAMPLES:
            continue
        key = frame, path
        if key in seen:
            raise ValueError(f"duplicate state at {key}")
        seen.add(key)
        pos = tuple(float(fields.get(name, "nan")) for name in ("px", "py", "pz"))
        error = math.dist(pos, WALK_SAMPLES[frame])
        if not math.isfinite(error) or error > 0.01:
            raise ValueError(f"{path} at frame {frame} was {pos}, expected {WALK_SAMPLES[frame]}")
        worst = max(worst, error)
    if seen != wanted:
        raise ValueError(f"missing state for {sorted(wanted - seen)}")
    print(f"PASS walking and stopping. Maximum position error {worst:.6f} Unity units.")


def check(root, require_clean=False, walk=False):
    if (root / "keys.txt").read_text(encoding="ascii") != (WALK_KEYS if walk else KEYS):
        raise ValueError("unexpected input script")
    run = root / "run"
    log = (run / "radical.log").read_text(encoding="utf-8", errors="replace")
    report = (run / "icall-report.txt").read_text(encoding="utf-8", errors="replace")
    frames, callbacks, stubs = check_boot.parse_report(report)
    if frames != FRAMES:
        raise ValueError(f"expected {FRAMES} frames, got {frames}")
    check_boot.check_frames(run / "frames.tsv", frames)
    intro = check_route(log, report, callbacks)
    errors = check_boot.number(r"^Managed exceptions \((\d+) distinct\)$", report, "managed exception count")
    print(f"Intro entered on frame {intro}. {stubs} distinct stubs, {errors} distinct managed exceptions.")
    if walk:
        with (run / "state.tsv").open(encoding="utf-8", errors="replace") as state:
            check_walk(log, intro, state)
    for name, (calls, threw) in callbacks.items():
        if threw:
            print(f"{name} threw {threw}/{calls}")
    if require_clean and (errors or any(threw for _, threw in callbacks.values())):
        raise ValueError("managed errors during the route")
    print("PASS keyboard route to intro. Level completion is untested.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--game", type=Path, help="folder containing SH_Data")
    group.add_argument("--check", type=Path, help="previous capture folder containing keys.txt and run/")
    parser.add_argument("--require-clean", action="store_true", help="also fail on any managed exception")
    parser.add_argument("--walk", action="store_true", help="compare W movement and stopping with Unity")
    args = parser.parse_args()
    try:
        check(args.check or capture(args.game, args.walk), args.require_clean, args.walk)
    except (OSError, ValueError) as error:
        sys.exit(f"FAIL {error}")
