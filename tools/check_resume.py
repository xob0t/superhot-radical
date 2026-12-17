"""Relaunch from a first-clear test sandbox and verify the second level through handover."""

import argparse
import math
from pathlib import Path
import re
import shutil
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_boot
import check_intro

FRAMES = 6696
THIRD = "madCorridor"
HANDOVER = 6000
# Absolute mouse positions start at zero in the new process. The first six
# alley events match check_intro at the same scene ages, with the cursor reset.
# After Enemy #2 falls at 4255, aim directly at Enemy #3 (4605) and strafe left
# to clear Enemy #4 over the car hood (4835), triggering the automatic replay.
ALLEY_PREFIX = (
    (3000, "tap Return"),
    (3592, "mouse -75 -16"), (3602, "down W"), (3722, "up W"), (3730, "mouse -278 -236"),
    (3752, "mousedown 0"), (3760, "mouseup 0"), (3955, "mouse 247 58"), (4006, "mousedown 0"),
    (4014, "mouseup 0"), (4025, "down W"), (4145, "up W"), (4155, "mouse 413 60"),
    (4255, "mousedown 0"), (4263, "mouseup 0"), (4265, "down D"), (4365, "up D"),
    (4405, "down W"), (4565, "up W"),
)
EVENTS = ALLEY_PREFIX + (
    (4585, "mouse 715 51"), (4605, "mousedown 0"), (4613, "mouseup 0"),
    (4630, "mouse 200 55"), (4640, "down A"), (4800, "up A"),
    (4815, "mouse 378 64"), (4835, "mousedown 0"), (4843, "mouseup 0"),
    (4850, "down D"), (5000, "up D"),
    (HANDOVER, "mousedown 0"), (HANDOVER + 8, "mouseup 0"),
)
# Earlier alley navigation script kept for Unity 2020 NAV_PLAYER / NAV_AGENTS
# and check_continuous comparisons.
NAV_SOURCE_EVENTS = ALLEY_PREFIX + (
    (4585, "mouse 1526 14"), (4625, "mousedown 0"),
    (4633, "mouseup 0"), (4655, "down D"), (4745, "up D"), (4750, "down W"),
    (4880, "up W"), (4915, "mouse 472 58"), (4975, "mousedown 0"), (4983, "mouseup 0"),
    (5005, "down W"), (5095, "up W"), (5125, "mouse 57 51"), (5135, "down W"),
    (5215, "up W"), (5225, "mouse -33 41"), (5275, "mousedown 0"), (5283, "mouseup 0"),
    (5285, "down A"), (5395, "up A"), (5405, "down W"), (5525, "up W"),
    (5555, "mouse 622 28"), (5625, "mousedown 0"), (5633, "mouseup 0"), (5645, "down A"),
    (5765, "up A"), (5805, "down W"), (5975, "up W"),
)
KEYS = "".join(f"frame {f} {event}\n" for f, event in EVENTS)


# Scene ages from an isolated Unity 2020.3.24f1 capture. The first two
# samples are stationary, followed by a half-second walk and a full stop.
ENTRY = 6292
CORRIDOR_FRAMES = ENTRY + 1080
CORRIDOR_EVENTS = ((ENTRY + 330, "down W"), (ENTRY + 390, "up W"))
CORRIDOR_KEYS = KEYS + "".join(f"frame {f} {event}\n" for f, event in CORRIDOR_EVENTS)
CORRIDOR_POSITIONS = {
    75: (7.1690, -1.3900, -18.3000),
    275: (7.1690, -1.3900, -18.3000),
    335: (7.1687, -1.3900, -18.2904),
    360: (7.1607, -1.3900, -18.0092),
    375: (7.1504, -1.3900, -17.6531),
    475: (7.1372, -1.3900, -17.1939),
    775: (7.1372, -1.3900, -17.1939),
    1079: (7.1372, -1.3900, -17.1939),
}


# Unity 2020.3 repeats agreed at these checkpoints. Later scene outcomes vary.
# Frame numbers are zero-based, with the alley entered at 3225.
NAV_PLAYER = {
    3755: (21.2136, 3.6100, 2.5488), 4105: (19.4027, 3.6100, 1.5281),
    4205: (17.7704, 3.6100, 0.4613), 4455: (18.0713, 3.6100, 2.3626),
    4555: (15.8930, 3.6100, -0.0498), 4705: (15.5670, 3.6100, -0.9088),
    4905: (19.9953, 3.6100, -0.6081), 5005: (19.9853, 3.6100, -0.6076),
    5055: (19.1894, 3.6100, -0.5683), 5105: (17.5133, 3.6100, -0.4854),
    5155: (17.4548, 3.6100, -0.6031), 5205: (16.8219, 3.6100, -1.8764),
    5305: (17.0149, 3.6100, -2.2671), 5385: (19.8450, 3.6100, -2.8703),
}

# Unity keeps authored heights for three paused updates. On the first
# advancing update the two Transforms move onto the baked surface.
ENTRY_FRAMES = (3225, 3226, 3227, 3228)


def entry_positions(x, y, z):
    return {f: (x, y if f < ENTRY_FRAMES[-1] else 2.0300, z) for f in ENTRY_FRAMES}


NAV_AGENTS = (
    {**entry_positions(8.3500, 1.9500, -8.0500),
     3755: (9.0837, 2.0300, -5.8237), 3805: (9.8031, 2.0300, -5.1969)},
    {**entry_positions(10.2003, 1.8994, 3.3568),
     3755: (12.3792, 2.0300, 2.5282), 4105: (14.7519, 2.0300, 0.6571),
     4205: (16.3028, 2.0300, -0.0415)},
    {4455: (7.7752, 2.0731, 4.1150), 4555: (11.4844, 2.0300, 2.9000),
     4705: (12.8411, 2.0300, 2.0734), 4905: (17.2576, 2.0300, -0.4643)},
    {4455: (4.9488, 2.0300, -1.5532), 4555: (5.5058, 2.0300, -4.8265),
     4705: (7.1332, 2.0300, -4.7733), 4905: (12.4652, 2.0300, -4.7229),
     5005: (12.8600, 2.0300, -4.7170), 5055: (13.0857, 2.0300, -4.6992),
     5105: (13.5831, 2.0300, -4.7668), 5155: (13.6595, 2.0300, -4.8059),
     5205: (13.9147, 2.0300, -4.9367), 5385: (13.9209, 2.0300, -4.9399)},
)
NAV_SAMPLES = sorted(set(NAV_PLAYER).union(*NAV_AGENTS))
NAV_FRAMES = NAV_SAMPLES[-1] + 1
NAV_EVENTS = tuple((f, event) for f, event in NAV_SOURCE_EVENTS if f < NAV_FRAMES)
MENU_FRAME = EVENTS[0][0]


def navigation_offset(navigation, menu_frame):
    if menu_frame != MENU_FRAME and (not navigation or menu_frame != MENU_FRAME + 1):
        raise ValueError("only the navigation reference supports a one-frame delay")
    return menu_frame - MENU_FRAME


def check_corridor(state, entry=ENTRY):
    return check_positions(state, CORRIDOR_POSITIONS, entry, "corridor")


def check_clock(state, expected):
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


def check_positions(state, positions, entry, label, *, camera=True):
    paths = ("_Player", "_Player/CameraRoot/Camera/_Camera/StandardCamera") if camera else ("_Player",)
    targets = {(entry + age, path): position for age, position in positions.items() for path in paths}
    seen = set()
    worst = 0.0
    for line in state:
        if not line.startswith("DETAIL ") or " s=- go " not in line:
            continue
        prefix, _, path = line.rstrip("\r\n").partition(" path=")
        if path not in paths:
            continue
        fields = dict(pair.split("=", 1) for pair in prefix.split() if "=" in pair)
        frame = int(fields.get("f", "-1"))
        expected = targets.get((frame, path))
        if expected is None:
            continue
        if (frame, path) in seen:
            raise ValueError(f"duplicate {label} sample at {frame} for {path}")
        seen.add((frame, path))
        actual = tuple(float(fields.get(axis, "nan")) for axis in ("px", "py", "pz"))
        distance = math.dist(expected, actual)
        if not math.isfinite(distance) or distance > 0.02:
            raise ValueError(f"{label} position at frame {frame} for {path}: {actual}, expected {expected}")
        worst = max(worst, distance)
    if missing := targets.keys() - seen:
        raise ValueError(f"missing {label} sample {min(missing)}")
    return worst


def copy_sandbox(work, source, destination, *, second_clear=False):
    """Copy a test save without following links to other profiles."""
    work = work.resolve()
    source = source.resolve()
    prefix = "resume-" if second_clear else "intro-"
    if source.parent != work or not source.name.startswith(prefix):
        raise ValueError(f"expected a {prefix} capture under work/")
    sandbox = source / "sandbox"

    def check_links(directory, names):
        for name in names:
            path = Path(directory) / name
            if path.resolve() != path:
                raise ValueError(f"linked path in test sandbox: {path}")
        return ()

    check_links(source, ["sandbox"])
    shutil.copytree(sandbox, destination, ignore=check_links)


def route_spec(corridor, navigation, menu_frame=MENU_FRAME):
    delay = navigation_offset(navigation, menu_frame)
    if navigation:
        if corridor:
            raise ValueError("navigation and corridor are separate runs")
        keys = "".join(f"frame {f + delay} {event}\n" for f, event in NAV_EVENTS)
        return keys, NAV_FRAMES + delay
    return (CORRIDOR_KEYS, CORRIDOR_FRAMES) if corridor else (KEYS, FRAMES)


def capture(game, source=None, corridor=False, navigation=False, menu_frame=MENU_FRAME):
    keys, frames = route_spec(corridor, navigation, menu_frame)
    shots = "2999,3300,3642,3747,3817,4132,4600,4830,5265,5500,6000,6350,6500,6695"
    samples = ""
    if corridor:
        samples = ",".join(str(ENTRY + age) for age in CORRIDOR_POSITIONS)
        shots += "," + samples
    if navigation:
        delay = menu_frame - MENU_FRAME
        samples = ",".join(str(f + delay) for f in NAV_SAMPLES)
        shots = ",".join(str(f + delay) for f in (3755, 4455, 4905, 5055, 5385))
    return capture_resume(game, source, keys, frames, shots, samples)


def capture_resume(game, source, keys, frames, shots, samples):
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
    (root / "keys.txt").write_text(keys, encoding="ascii")
    env = harness.child_env(RADICAL_INPUT_SCRIPT="keys.txt", RADICAL_FIXED_DISPLAY="960x544",
                            RADICAL_STATE_HASH=1, RADICAL_RENDER_SHOT=shots)
    if samples:
        env["RADICAL_STATE_HASH_DETAIL"] = samples
    if port.run(engine, game.resolve(), frames, work=root, env=env):
        raise ValueError("resumed run failed")
    return root


def scene_loads(log):
    return list(re.finditer(r"^I scene +LoadScene\((\d+) '([^']+)', mode=Single\) -> handle .*?"
                            r"\[(?:before )?frame (\d+)\]$", log, re.MULTILINE))


def check_route(log, report, callbacks, corridor=False, navigation=False, menu_frame=MENU_FRAME):
    delay = navigation_offset(navigation, menu_frame)
    loads = scene_loads(log)
    scenes = [(m[1], m[2]) for m in loads]
    expected_scenes = [("0", "PCFirst"), ("1", "SHMenu"), ("4", check_intro.ALLEY)]
    if not navigation:
        expected_scenes.append(("5", THIRD))
    if scenes != expected_scenes:
        raise ValueError(f"unexpected resumed scenes {scenes}")
    if not 0 <= int(loads[1][3]) < menu_frame or int(loads[2][3]) != 3225 + delay:
        raise ValueError("resume timing differs from the Unity reference")
    events = re.findall(r"^I input-script frame (\d+): (.+)$", log, re.MULTILINE)
    script = NAV_EVENTS if navigation else EVENTS
    expected = [script[0], (3002, "up Return (tap)"), *script[1:]]
    if corridor:
        expected.extend(CORRIDOR_EVENTS)
    if [(int(frame), event) for frame, event in events] != [(f + delay, event) for f, event in expected]:
        raise ValueError("incomplete or unexpected input")
    if navigation:
        start = callbacks.get(f"{check_intro.ALLEY}FlowControl.Start")
        updates = callbacks.get(f"{check_intro.ALLEY}FlowControl.Update", (0, 0))
        end = f"end of run: active scene '{check_intro.ALLEY}',"
        if (start != (1, 0) or updates != (NAV_FRAMES - 3225, 0) or end not in log
                or end not in report or "NATIVE CRASH:" in report):
            raise ValueError("incomplete alley navigation")
        return
    third = int(loads[3][3])
    if not HANDOVER < third <= FRAMES - 120:
        raise ValueError(f"unexpected third level entry at {third}")
    if corridor and third != ENTRY:
        raise ValueError(f"corridor replay is out of sync at frame {third}")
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


def read_capture(root, expected):
    run = root / "run"
    log = (run / "radical.log").read_text(encoding="utf-8", errors="replace")
    report = (run / "icall-report.txt").read_text(encoding="utf-8", errors="replace")
    frames, callbacks, stubs = check_boot.parse_report(report)
    if frames != expected:
        raise ValueError(f"expected {expected} frames, got {frames}")
    check_boot.check_frames(run / "frames.tsv", frames)
    errors = check_boot.number(r"^Managed exceptions \((\d+) distinct\)$", report, "managed exceptions")
    if errors or any(threw for _, threw in callbacks.values()):
        raise ValueError("managed errors during resume")
    return log, report, callbacks, stubs


def check_agents(state, delay):
    tracks = [{f + delay: p for f, p in track.items()} for track in NAV_AGENTS]
    limits = {f + delay: 0.001 for f in ENTRY_FRAMES}
    return check_intro.navigation_error(state, "Enemy/EnemyBody", tracks, frame_limits=limits)


def check(root, corridor=False, navigation=False, menu_frame=MENU_FRAME):
    keys, frames = route_spec(corridor, navigation, menu_frame)
    if (root / "keys.txt").read_text(encoding="ascii") != keys:
        raise ValueError("wrong resume script")
    log, report, callbacks, stubs = read_capture(root, frames)
    third = check_route(log, report, callbacks, corridor, navigation, menu_frame)
    if navigation:
        delay = menu_frame - MENU_FRAME
        path = root / "run" / "state.tsv"
        with path.open(encoding="utf-8", errors="replace") as state:
            error = check_positions(state, NAV_PLAYER, delay, "alley")
        with path.open(encoding="utf-8", errors="replace") as state:
            agents = check_agents(state, delay)
        if agents > 0.10:
            raise ValueError(f"alley agent error {agents:.6f} exceeds 0.10 Unity units")
        print(f"PASS resumed movement through frame {frames - 1}. Maximum player/camera error {error:.6f}, "
              f"four agent tracks {agents:.6f} Unity units. Completion untested.")
        return
    if corridor:
        with (root / "run" / "state.tsv").open(encoding="utf-8", errors="replace") as state:
            error = check_corridor(state)
        print(f"PASS corridor walk and stop. Maximum position error {error:.6f} Unity units.")
    print(f"PASS resumed in the alley, completed the replay and entered level three at {third}. "
          f"{stubs} distinct stubs, no managed exceptions.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--game", type=Path, help="folder containing SH_Data")
    mode.add_argument("--check", type=Path, help="check a saved resume capture")
    parser.add_argument("--from-advance", type=Path, help="reuse a successful --advance test sandbox")
    route = parser.add_mutually_exclusive_group()
    route.add_argument("--navigation", action="store_true", help="check four alley paths without testing completion")
    route.add_argument("--corridor", action="store_true", help="check the third room floor, walk and stop")
    parser.add_argument("--menu-frame", type=int, choices=(MENU_FRAME, MENU_FRAME + 1), default=MENU_FRAME,
                        help="use 3001 with --navigation to check the second Unity timing")
    args = parser.parse_args()
    if args.from_advance and not args.game:
        parser.error("--from-advance requires --game")
    try:
        check(args.check or capture(args.game, args.from_advance, args.corridor, args.navigation, args.menu_frame),
              args.corridor, args.navigation, args.menu_frame)
    except (OSError, ValueError) as error:
        sys.exit(f"FAIL {error}")
