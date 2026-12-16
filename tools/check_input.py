"""Compare control and Return runs, or capture a fresh pair with the verified offline port."""

import argparse
import csv
from pathlib import Path
import re
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_boot

TAP = 3000
FRAMES = 3150
TRACE = range(TAP - 1, TAP + 11)
SCRIPT = f"frame {TAP} tap Return"
CUE = "R_terminal_cursor_Enter"
STATE = re.compile(r"STATE f=(\d+) h=[0-9a-f]{16} n=\d+")


def capture(game):
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    import port

    engine = port.locate().radical(needs=port.API, exe=True)
    harness = port.load_module("coverage_common", engine / "tools/coverage/common.py")
    env = harness.child_env(RADICAL_INPUT_SCRIPT="keys.txt", RADICAL_STATE_HASH=1,
                            RADICAL_FIXED_DISPLAY="960x544",
                            RADICAL_RENDER_SHOT=f"{TAP - 1},{FRAMES - 1}",
                            RADICAL_ICALL_TRACE="trace.txt",
                            RADICAL_ICALL_TRACE_FRAMES=f"{TRACE[0]}-{TRACE[-1]}")
    port.WORK.mkdir(exist_ok=True)
    root = Path(tempfile.mkdtemp(prefix="input-", dir=port.WORK))
    print(f"Saving paired runs under {root}", flush=True)
    for name, script in (("control", ""), ("return", SCRIPT + "\n")):
        folder = root / name
        folder.mkdir()
        (folder / "keys.txt").write_text(script, encoding="ascii")
        if port.run(engine, game.resolve(), FRAMES, work=folder, env=env):
            raise ValueError(f"{name} run failed")
    return root / "control", root / "return"


def check_trace(path, pressed):
    text = path.read_text(encoding="utf-8")
    sections = re.split(r"^frame (\d+)\n", text, flags=re.MULTILINE)
    if list(map(int, sections[1::2])) != list(TRACE) or not all(sections[2::2]):
        raise ValueError(f"{path} lacks the complete trace window")
    frame = dict(zip(TRACE, sections[2::2]))[TAP].splitlines()
    poll = "UnityEngine.Input::GetKeyDownInt(UnityEngine.KeyCode)(13)"
    if poll not in frame:
        raise ValueError(f"{path} lacks a Return poll on frame {TAP}")
    if not pressed:
        if CUE in text:
            raise ValueError(f"{CUE} also appeared in the control")
        return
    # IDs vary between builds. Track the clip used to name the new GameObject,
    # then the source receiving that clip after AddComponent.
    calls = iter(frame)
    for expected in (poll, "UnityEngine.Random::RandomRangeInt(System.Int32,System.Int32)(1, 4)"):
        if expected not in calls:
            raise ValueError(f"missing {expected} on frame {TAP}")
    clip = target = None
    for line in calls:
        match = re.fullmatch(r"UnityEngine\.Object::GetName\(UnityEngine\.Object\)\((AudioClip#-?\d+)\)", line)
        if match:
            clip = match[1]
        if line.startswith("UnityEngine.Object::SetName("):
            target = re.search(rf'\((GameObject#-?\d+), .*"audio: {CUE}"\)$', line)
        if target:
            break
    if not target:
        raise ValueError(f"missing SetName for {CUE} on frame {TAP}")
    add = ("UnityEngine.GameObject::Internal_AddComponentWithType(System.Type)"
           f"({target[1]}, typeof(UnityEngine.AudioSource))")
    if add not in calls:
        raise ValueError(f"missing AudioSource creation for {CUE}")
    assignment = next((s for s in calls if "AudioSource::set_clip(" in s), "")
    bound = re.fullmatch(r"UnityEngine\.AudioSource::set_clip\(UnityEngine\.AudioClip\)"
                         r"\(AudioSource#(-?\d+), (AudioClip#-?\d+)\)", assignment)
    if not bound or bound[2] != clip:
        raise ValueError(f"missing or mismatched clip assignment for {CUE}")
    play = ("UnityEngine.AudioSource::PlayHelper(UnityEngine.AudioSource,System.UInt64)"
            f"(AudioSource#{bound[1]}, 0)")
    if play not in calls:
        raise ValueError(f"missing implemented PlayHelper on the source for {CUE}")
    return bound[1]


def check_audio(run, log, source):
    if not re.search(r"^I audio +engine: output null, frame-driven clock,", log, re.MULTILINE):
        raise ValueError("expected a frame-driven null mixer")
    plays = re.findall(rf"^I audio +Play '{CUE}' on source (-?\d+) ", log, re.MULTILINE)
    if plays != ([] if source is None else [source]):
        raise ValueError(f"unexpected mixer source for {CUE}")
    if source is not None:
        after_tap = log.partition(f"I input-script frame {TAP}: tap Return\n")[2]
        during_tap, release, _ = after_tap.partition(f"I input-script frame {TAP + 2}: up Return (tap)\n")
        if not release or f"Play '{CUE}' on source {source} " not in during_tap:
            raise ValueError(f"missing mixer play during Return for {CUE}")
    # A 1024-sample block at 48 kHz spans up to three 120 Hz frames. The
    # counters are aggregate, so require an isolated play and a quiet control.
    window = [str(f) for f in range(TAP, TAP + 3)]
    with (run / "frames.tsv").open(encoding="utf-8", newline="") as stream:
        rows = [row for row in csv.DictReader(stream, delimiter="\t") if row.get("frame") in window]
    expected = ["0", "0", "0"] if source is None else ["1", "0", "0"]
    starts = [row.get("au_starts") for row in rows]
    if ([row["frame"] for row in rows] != window
            or [row.get("au_plays") for row in rows] != expected
            or any(count not in ("0", "1") for count in starts)
            or starts.count("1") != expected.count("1")):
        raise ValueError(f"unexpected audio requests or voice starts at frame {TAP}")


def read_run(folder, pressed):
    print(f"Checking {folder}")
    run = folder / "run"
    if not check_boot.check(run):
        raise ValueError(f"{folder} failed managed boot")
    if (folder / "keys.txt").read_text(encoding="ascii").strip() != (SCRIPT if pressed else ""):
        raise ValueError(f"unexpected input script in {folder}")
    log = (run / "radical.log").read_text(encoding="utf-8", errors="replace")
    events = check_boot.number(r"^I input-script +.*keys\.txt: (\d+) events$", log, "input event count")
    if events != (2 if pressed else 0):
        raise ValueError(f"unexpected input event count in {folder}")
    states = (run / "state.tsv").read_text(encoding="ascii").splitlines()
    records = map(STATE.fullmatch, states)
    if len(states) != FRAMES or any(not m or int(m[1]) != i for i, m in enumerate(records)):
        raise ValueError(f"{folder} lacks {FRAMES} ordered state records")
    source = check_trace(folder / "trace.txt", pressed)
    check_audio(run, log, source)
    return states


def compare(control, pressed):
    a, b = read_run(control, False), read_run(pressed, True)
    first = next((i for i in range(FRAMES) if a[i] != b[i]), None)
    if first != TAP:
        raise ValueError(f"expected first state difference at frame {TAP}, got {first}")
    print(f"PASS states match through {TAP - 1} and first differ at {TAP}. "
          f"Only Return requested {CUE} on that frame and started a voice in the null mixer.")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="action", required=True)
    saved = commands.add_parser("compare", help="check two existing --work directories")
    saved.add_argument("control", type=Path)
    saved.add_argument("pressed", type=Path)
    fresh = commands.add_parser("capture", help="run and check a new pair under work/")
    fresh.add_argument("game", type=Path, help="folder containing SH_Data")
    args = parser.parse_args(argv)
    try:
        pair = capture(args.game) if args.action == "capture" else (args.control, args.pressed)
        compare(*pair)
        if args.action == "capture":
            print(f"Inspect the prompt and response in each render directory at frames {TAP - 1} and {FRAMES - 1}.")
    except (OSError, ValueError) as error:
        print(f"FAIL {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
