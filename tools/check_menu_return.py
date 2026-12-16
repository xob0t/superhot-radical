"""Return to the menu from a resumed room, then continue again in the same process."""

import argparse
from pathlib import Path
import re
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_resume as resume

ALLEY = resume.check_intro.ALLEY
FRAMES = 7150
EVENTS = [(3000, "tap Return"), (3650, "down Escape"), (3658, "up Escape"), (6500, "tap Return")]
KEYS = "".join(f"frame {f} {event}\n" for f, event in EVENTS)

# Zero-based samples from Unity 2020.3.24f1. Scaled time stops during the exit transition.
CLOCK = {
    3650: 0.019387500, 3724: 0.022779167, 3750: 0.022779167, 3876: 0.022779167,
    3877: 0.022825000, 4100: 0.033045834, 6500: 0.143045836, 6725: 0.153358337,
    7149: 0.172791670,
}


def check_route(log, report, callbacks):
    loads = [(m[1], m[2], int(m[3])) for m in resume.scene_loads(log)]
    if loads != [("0", "PCFirst", 0), ("1", "SHMenu", 37), ("4", ALLEY, 3225),
                 ("1", "SHMenu", 3877), ("4", ALLEY, 6725)]:
        raise ValueError(f"unexpected menu return sequence {loads}")
    events = re.findall(r"^I input-script frame (\d+): (.+)$", log, re.MULTILINE)
    expected = [EVENTS[0], (3002, "up Return (tap)"), *EVENTS[1:], (6502, "up Return (tap)")]
    if [(int(f), e) for f, e in events] != expected:
        raise ValueError("unexpected menu return input")
    for method, count in (("Start", 2), ("Update", 3877 - 3225 + FRAMES - 6725)):
        if callbacks.get(f"{ALLEY}FlowControl.{method}") != (count, 0):
            raise ValueError(f"unexpected {method} count across both visits")
    end = f"end of run: active scene '{ALLEY}',"
    if end not in log or end not in report or "NATIVE CRASH:" in report:
        raise ValueError("incomplete second visit")


def check(root):
    if (root / "keys.txt").read_text(encoding="ascii") != KEYS:
        raise ValueError("wrong menu return script")
    log, report, callbacks, stubs = resume.read_capture(root, FRAMES)
    check_route(log, report, callbacks)
    with (root / "run" / "state.tsv").open(encoding="utf-8") as state:
        resume.check_clock(state, CLOCK)
    print(f"PASS menu return at 3877 and second visit at 6725. {stubs} distinct stubs, no managed exceptions.")
    return callbacks


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--game", type=Path)
    mode.add_argument("--check", type=Path)
    parser.add_argument("--from-advance", type=Path, help="reuse a verified first clear with --game")
    args = parser.parse_args()
    if args.check and args.from_advance:
        parser.error("--from-advance requires --game")
    try:
        check(args.check or resume.capture_resume(args.game, args.from_advance, KEYS, FRAMES,
                                                  "3649,4100,7149", ",".join(map(str, CLOCK))))
    except (OSError, ValueError) as error:
        sys.exit(f"FAIL {error}")
