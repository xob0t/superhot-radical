"""Check the opening, first clear and automatic second-room restart in a single process."""

import argparse
from pathlib import Path
import re
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_intro as intro
import check_resume as resume

ENTRY = 12843
RESTART = 14886
FRAMES = 15017

# Zero-based samples from an uninterrupted offline Unity 2020.3.24f1 run.
# The camera moves independently of the player during the transition.
POSITIONS = {
    ENTRY: (21.8500, 3.6100, 5.8000), 13243: (21.8340, 3.6100, 5.6280),
    13343: (21.2136, 3.6100, 2.5488), 13543: (21.2136, 3.6100, 2.5488),
    13743: (18.5635, 3.6100, 0.9797), 13943: (17.6269, 3.6100, 1.6805),
    14143: (16.7902, 3.6100, 0.5938), 14243: (15.4455, 3.6100, -0.1016),
    14343: (15.6046, 3.6100, -1.2651), 14443: (17.3312, 3.6100, -1.0076),
    14543: (19.6985, 3.6100, -0.6526), 14643: (19.6985, 3.6100, -0.6526),
    14743: (19.7665, 3.6100, -0.6567), 14843: (20.3614, 3.6100, -0.6918),
    14883: (20.5247, 3.6100, -0.7015), RESTART: (21.8500, 3.6100, 5.8000),
    14906: (21.8596, 3.6100, 5.7970), 14986: (23.4694, 3.6100, 5.0165),
    15006: (23.5523, 3.6100, 4.7190), 15016: (23.5523, 3.6100, 4.6297),
}


def script():
    # The resumed process starts its mouse at zero. Preserve the deltas here.
    last = next(event for _, event in reversed(intro.ADVANCE_INPUT) if event.startswith("mouse "))
    x, y = map(int, last.split()[1:])
    lines = [intro.ADVANCE_KEYS]
    for frame, event in resume.EVENTS[1:]:
        frame += ENTRY - 3225
        if frame >= FRAMES:
            break
        if event.startswith("mouse "):
            dx, dy = map(int, event.split()[1:])
            event = f"mouse {x + dx} {y + dy}"
        lines.append(f"frame {frame} {event}\n")
    return "".join(lines)


def capture(game):
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    import port

    engine = port.locate().radical(needs=port.API, exe=True)
    harness = port.load_module("coverage_common", engine / "tools/coverage/common.py")
    port.WORK.mkdir(exist_ok=True)
    root = Path(tempfile.mkdtemp(prefix="continuous-", dir=port.WORK))
    print(f"Saving continuous run under {root}", flush=True)
    (root / "keys.txt").write_text(script(), encoding="ascii")
    samples = sorted(POSITIONS.keys() | intro.WALK_SAMPLES.keys() | intro.ADVANCE_POSITIONS.keys())
    env = harness.child_env(RADICAL_INPUT_SCRIPT="keys.txt", RADICAL_FIXED_DISPLAY="960x544",
                            RADICAL_STATE_HASH=1, RADICAL_STATE_HASH_DETAIL=",".join(map(str, samples)))
    if port.run(engine, game.resolve(), FRAMES, work=root, env=env):
        raise ValueError("continuous run failed")
    return root


def check_route(log, report, callbacks):
    loads = resume.scene_loads(log)
    expected = [("0", "PCFirst", 0), ("1", "SHMenu", 37), ("3", intro.INTRO, 8951),
                ("4", intro.ALLEY, ENTRY), ("4", intro.ALLEY, RESTART)]
    if [(m[1], m[2], int(m[3])) for m in loads] != expected:
        raise ValueError("unexpected scene sequence or restart timing")
    events = []
    for row in script().splitlines():
        _, frame, event = row.split(" ", 2)
        events.append((frame, event))
        if event.startswith("tap "):
            events.append((str(int(frame) + 2), f"up {event[4:]} (tap)"))
    if re.findall(r"^I input-script frame (\d+): (.+)$", log, re.MULTILINE) != events:
        raise ValueError("unexpected continuous input")
    before, _, after = log[loads[2].end():loads[3].start()].partition(
        f"I input-script frame {intro.ADVANCE_INPUT[-2][0]}: mousedown 0\n")
    if not after or "AddComponent(SHReplays.SHMimicComponent)" not in before:
        raise ValueError("missing first-room replay before handover")
    for scene, starts, updates in ((intro.INTRO, 1, ENTRY - 8951), (intro.ALLEY, 2, FRAMES - ENTRY)):
        for method, count in (("Start", starts), ("Update", updates)):
            if callbacks.get(f"{scene}FlowControl.{method}") != (count, 0):
                raise ValueError(f"unexpected {scene} {method} count")
    end = f"end of run: active scene '{intro.ALLEY}',"
    if end not in log or end not in report or "NATIVE CRASH:" in report:
        raise ValueError("incomplete second-room restart")


def check(root):
    if (root / "keys.txt").read_text(encoding="ascii") != script():
        raise ValueError("wrong continuous script")
    log, report, callbacks, stubs = resume.read_capture(root, FRAMES)
    check_route(log, report, callbacks)
    with (root / "run" / "state.tsv").open(encoding="utf-8") as state:
        intro.check_walk(log, 8951, state, advance=True)
        state.seek(0)
        error = resume.check_positions(state, POSITIONS, 0, "continuous alley", camera=False)
    print(f"PASS continuous first clear and second-room restart at {RESTART}. "
          f"Maximum alley player error {error:.6f} Unity units. {stubs} distinct stubs, no managed exceptions.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--game", type=Path, help="folder containing SH_Data")
    mode.add_argument("--check", type=Path, help="check an existing continuous run")
    args = parser.parse_args()
    try:
        check(args.check or capture(args.game))
    except (OSError, ValueError) as error:
        sys.exit(f"FAIL {error}")
