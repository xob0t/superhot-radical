"""Relaunch from a first-clear test sandbox and verify the second level through handover."""

import argparse
from pathlib import Path
import re
import shutil
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_boot
import check_intro

FRAMES = 7951
THIRD = "madCorridor"
HANDOVER = 7255
# Absolute mouse positions start at zero in the new process. The first six
# alley events match check_intro at the same scene ages, with the cursor reset.
EVENTS = (
    (3000, "tap Return"),
    (3592, "mouse -75 -16"), (3602, "down W"), (3722, "up W"), (3730, "mouse -278 -236"),
    (3752, "mousedown 0"), (3760, "mouseup 0"), (3955, "mouse 247 58"), (4006, "mousedown 0"),
    (4014, "mouseup 0"), (4025, "down W"), (4145, "up W"), (4155, "mouse 413 60"),
    (4255, "mousedown 0"), (4263, "mouseup 0"), (4265, "down D"), (4365, "up D"),
    (4405, "down W"), (4565, "up W"), (4585, "mouse 1526 14"), (4625, "mousedown 0"),
    (4633, "mouseup 0"), (4655, "down D"), (4745, "up D"), (4750, "down W"),
    (4880, "up W"), (4915, "mouse 472 58"), (4975, "mousedown 0"), (4983, "mouseup 0"),
    (5005, "down W"), (5095, "up W"), (5125, "mouse 57 51"), (5135, "down W"),
    (5215, "up W"), (5225, "mouse -33 41"), (5275, "mousedown 0"), (5283, "mouseup 0"),
    (5285, "down A"), (5395, "up A"), (5405, "down W"), (5525, "up W"),
    (5555, "mouse 622 28"), (5625, "mousedown 0"), (5633, "mouseup 0"), (5645, "down A"),
    (5765, "up A"), (5805, "down W"), (5975, "up W"),
    (HANDOVER, "mousedown 0"), (HANDOVER + 8, "mouseup 0"),
)
KEYS = "".join(f"frame {f} {event}\n" for f, event in EVENTS)


def copy_sandbox(work, source, destination):
    """Copy a test save without following links to other profiles."""
    work = work.resolve()
    source = source.resolve()
    if source.parent != work or not source.name.startswith("intro-"):
        raise ValueError("expected a check_intro capture under work/")
    sandbox = source / "sandbox"

    def check_links(directory, names):
        for name in names:
            path = Path(directory) / name
            if path.resolve() != path:
                raise ValueError(f"linked path in test sandbox: {path}")
        return ()

    check_links(source, ["sandbox"])
    shutil.copytree(sandbox, destination, ignore=check_links)


def capture(game, source=None):
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    import port

    if source is None:
        source = check_intro.capture(game, advance=True)
    check_intro.check(source, require_clean=True, advance=True)
    engine = port.locate().radical(needs=port.API, exe=True)
    harness = port.load_module("coverage_common", engine / "tools/coverage/common.py")
    root = Path(tempfile.mkdtemp(prefix="resume-", dir=port.WORK))
    print(f"Saving resumed run under {root}", flush=True)
    copy_sandbox(port.WORK, source, root / "sandbox")
    (root / "keys.txt").write_text(KEYS, encoding="ascii")
    env = harness.child_env(RADICAL_INPUT_SCRIPT="keys.txt", RADICAL_FIXED_DISPLAY="960x544",
                            RADICAL_STATE_HASH=1, RADICAL_RENDER_SHOT="2999,3300,3642,3747,3817,4132,4615,4965,5265,5615,6405,7005,7605,7700,7800,7900,7950")
    if port.run(engine, game.resolve(), FRAMES, work=root, env=env):
        raise ValueError("resumed run failed")
    return root


def check_route(log, report, callbacks):
    loads = list(re.finditer(r"^I scene +LoadScene\((\d+) '([^']+)', mode=Single\) -> handle .*?"
                             r"\[(?:before )?frame (\d+)\]$", log, re.MULTILINE))
    scenes = [(m[1], m[2]) for m in loads]
    if scenes != [("0", "PCFirst"), ("1", "SHMenu"), ("4", check_intro.ALLEY), ("5", THIRD)]:
        raise ValueError(f"unexpected resumed scenes {scenes}")
    if not 0 <= int(loads[1][3]) < 3000 or int(loads[2][3]) != 3225:
        raise ValueError("resume timing differs from the Unity reference")
    third = int(loads[3][3])
    if not HANDOVER < third <= FRAMES - 120:
        raise ValueError(f"unexpected third level entry at {third}")
    events = re.findall(r"^I input-script frame (\d+): (.+)$", log, re.MULTILINE)
    expected = [EVENTS[0], (3002, "up Return (tap)"), *EVENTS[1:]]
    if [(int(frame), event) for frame, event in events] != expected:
        raise ValueError("incomplete or unexpected input")
    before, _, after = log[loads[2].end():loads[3].start()].partition(
        f"I input-script frame {HANDOVER}: mousedown 0\n")
    if not after or "AddComponent(SHReplays.SHMimicComponent)" not in before:
        raise ValueError("no alley replay before handover")
    for scene in (check_intro.ALLEY, THIRD):
        for method, minimum in (("Start", 1), ("Update", 120)):
            name = f"{scene}FlowControl.{method}"
            calls, threw = callbacks.get(name, (0, 0))
            if calls < minimum or threw:
                raise ValueError(f"unexpected {name} counts {calls}, {threw} threw")
    end = f"end of run: active scene '{THIRD}',"
    if end not in log or end not in report or "NATIVE CRASH:" in report:
        raise ValueError("incomplete third level")
    return third


def check(root):
    if (root / "keys.txt").read_text(encoding="ascii") != KEYS:
        raise ValueError("wrong resume script")
    run = root / "run"
    log = (run / "radical.log").read_text(encoding="utf-8", errors="replace")
    report = (run / "icall-report.txt").read_text(encoding="utf-8", errors="replace")
    frames, callbacks, stubs = check_boot.parse_report(report)
    if frames != FRAMES:
        raise ValueError(f"expected {FRAMES} frames, got {frames}")
    check_boot.check_frames(run / "frames.tsv", frames)
    third = check_route(log, report, callbacks)
    errors = check_boot.number(r"^Managed exceptions \((\d+) distinct\)$", report, "managed exceptions")
    if errors or any(threw for _, threw in callbacks.values()):
        raise ValueError("managed errors during resume")
    print(f"PASS resumed in the alley, completed the replay and entered level three at {third}. "
          f"{stubs} distinct stubs, no managed exceptions.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--game", type=Path, help="folder containing SH_Data")
    mode.add_argument("--check", type=Path, help="check a saved resume capture")
    parser.add_argument("--from-advance", type=Path, help="reuse a successful --advance test sandbox")
    args = parser.parse_args()
    if args.from_advance and not args.game:
        parser.error("--from-advance requires --game")
    try:
        check(args.check or capture(args.game, args.from_advance))
    except (OSError, ValueError) as error:
        sys.exit(f"FAIL {error}")
