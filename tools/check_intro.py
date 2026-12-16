"""Replay the opening chat and optional first-room checks with keyboard and mouse input."""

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

# Normal menu entry is 8,831 frames later than the isolated Unity reference.
MOUSE = [(frame + offset, action) for frame in range(10051, 11012, 240)
         for offset, action in ((0, "mousedown"), (8, "mouseup"))]
NAV_KEYS = WALK_KEYS + "".join(f"frame {frame} {action} 0\n" for frame, action in MOUSE)
NAV_FRAMES = 11981
# Replay the same mouse input while moving across the room. On the restart path,
# the player is still across the room at 11830 and back at spawn by 11980.
# Check this interval since the original chat and encounter timing can vary.
STRAFE = [(10181, "down A"), (10181, "down W"), (10541, "up A"), (10991, "up W"),
          (11191, "down D"), (11511, "up D")]
RESTART_KEYS = WALK_KEYS + "".join(
    f"frame {frame} {action}\n" for frame, action in sorted(STRAFE + [(f, a + " 0") for f, a in MOUSE]))
RESTART_POSITIONS = {10331: (-5.1553, 7.6100, 16.8579), 10631: (-5.1553, 7.6100, 16.8164),
                    10931: (-5.1553, 7.6100, 16.8164), 11231: (-5.3240, 7.6100, 16.8788),
                    11830: (-9.6019, 7.6100, 12.3349), 11980: START}
AGENT_PATHS = (
    {9430: (-1.7877, 8.9943, 4.3642), 9611: (3.8232, 7.3533, 4.6114),
     9731: (8.0141, 6.0564, 5.5626), 10030: (8.0214, 6.0563, 5.6923),
     10331: (8.0534, 6.0559, 6.2527), 10631: (8.0720, 6.0557, 6.5710),
     11980: (8.1209, 6.0551, 7.3779)},
    {9611: (14.1195, 6.0200, 17.9261), 9731: (12.5053, 6.0200, 14.4366),
     10030: (12.5000, 6.0200, 14.4251), 10331: (12.4990, 6.0200, 14.4230),
     10631: (12.4990, 6.0200, 14.4230), 11980: (12.4990, 6.0200, 14.4230)},
)


# This route starts from the same chat and walk. Mouse positions are absolute
# pixels at the fixed replay resolution. The last click hands control back
# after the automatic replay starts.
ALLEY = "CezaryDarkAlley_P"
ADVANCE_FRAMES = 15001
ADVANCE_POSITIONS = {10331: (-4.6655, 7.6100, 12.4038), 10631: (-2.5012, 7.6100, 13.0916)}
ADVANCE_INPUT = (
    (9891, "mouse -180 30"), (9971, "down S"), (10031, "up S"), (10031, "down D"),
    (10151, "up D"), (10171, "mouse -265 16"), (10201, "mousedown 0"), (10209, "mouseup 0"),
    (10221, "down W"), (10321, "up W"), (10381, "mouse -310 22"), (10451, "mousedown 0"),
    (10459, "mouseup 0"), (10461, "down A"), (10497, "up A"), (10511, "mouse -306 19"),
    (10516, "down W"), (10601, "up W"), (10631, "mousedown 0"), (10639, "mouseup 0"),
    (10641, "down A"), (10751, "up A"), (10761, "down W"), (11011, "up W"),
    (11071, "down D"), (11231, "up D"), (12550, "mousedown 0"), (12558, "mouseup 0"),
)
ADVANCE_KEYS = WALK_KEYS + "".join(f"frame {f} {action}\n" for f, action in ADVANCE_INPUT)

# Continue the normal route. Reference samples come from the same scene ages
# in Unity 2020, where the isolated scene started on frame 120.
ALLEY_INPUT = (
    (13210, "mouse -381 3"), (13220, "down W"), (13340, "up W"), (13348, "mouse -584 -217"),
    (13370, "mousedown 0"), (13378, "mouseup 0"), (13600, "mouse -255 71"), (13750, "down W"),
    (13860, "up W"), (13900, "down A"), (14000, "up A"),
)
ALLEY_POSITIONS = {
    13260: (21.8025, 3.6100, 5.2894), 13330: (21.3987, 3.6100, 2.6191),
    13365: (21.2136, 3.6100, 2.5488), 13435: (21.2136, 3.6100, 2.5488),
    13900: (19.3939, 3.6100, 0.1919), 14000: (21.3793, 3.6100, -1.3535),
}


def frame_count(navigation, restart, advance):
    if advance:
        return ADVANCE_FRAMES
    return NAV_FRAMES if navigation or restart else FRAMES


def script(walk=False, navigation=False, restart=False, advance=False, alley=False):
    if alley:
        return ADVANCE_KEYS + "".join(f"frame {f} {event}\n" for f, event in ALLEY_INPUT)
    if advance:
        return ADVANCE_KEYS
    if restart:
        return RESTART_KEYS
    return NAV_KEYS if navigation else WALK_KEYS if walk else KEYS


def capture(game, walk=False, navigation=False, restart=False, advance=False, alley=False):
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    import port

    engine = port.locate().radical(needs=port.API, exe=True)
    harness = port.load_module("coverage_common", engine / "tools/coverage/common.py")
    port.WORK.mkdir(exist_ok=True)
    root = Path(tempfile.mkdtemp(prefix="intro-", dir=port.WORK))
    print(f"Saving run under {root}", flush=True)
    advance = advance or alley
    (root / "keys.txt").write_text(script(walk, navigation, restart, advance, alley), encoding="ascii")
    env = harness.child_env(RADICAL_INPUT_SCRIPT="keys.txt", RADICAL_FIXED_DISPLAY="960x544",
                            RADICAL_STATE_HASH=1, RADICAL_RENDER_SHOT="2999,4250,7250,9050,9799")
    if walk or navigation or restart or advance:
        samples = set(WALK_SAMPLES)
        if navigation:
            samples.update(*AGENT_PATHS)
            env["RADICAL_RENDER_SHOT"] += ",10030,10331,10631,11980"
        if advance:
            samples.update(ADVANCE_POSITIONS)
            env["RADICAL_RENDER_SHOT"] += ",10331,10931,11980,12500,13200,15000"
        if alley:
            samples.update(ALLEY_POSITIONS)
            env["RADICAL_RENDER_SHOT"] += ",13365,13435,13750,14000"
        if restart:
            samples.update(RESTART_POSITIONS)
            env["RADICAL_RENDER_SHOT"] += ",10331,11231,11830,11980"
        env["RADICAL_STATE_HASH_DETAIL"] = ",".join(map(str, sorted(samples)))
        env["RADICAL_RENDER_SHOT"] += ",9430,9611"
    frames = frame_count(navigation, restart, advance)
    if port.run(engine, game.resolve(), frames, work=root, env=env):
        raise ValueError("offline run failed")
    return root


def check_route(log, report, callbacks, restart=False, advance=False):
    loads = re.findall(r"^I scene +LoadScene\((\d+) '([^']+)', mode=Single\) -> handle .*?"
                       r"\[(?:before )?frame (\d+)\]$", log, re.MULTILINE)
    expected = [("0", "PCFirst"), ("1", "SHMenu"), ("3", INTRO)]
    if restart:
        expected.append(("3", INTRO))
    if advance:
        expected.append(("4", ALLEY))
    if [(index, name) for index, name, _ in loads] != expected:
        raise ValueError(f"unexpected scene sequence {loads}")
    menu, intro = int(loads[1][2]), int(loads[2][2])
    if not (0 <= menu < 3000 and 7740 < intro <= FRAMES - 120):
        raise ValueError("expected the menu before Return and at least 120 frames in the intro")
    if "I input-script frame 3000: tap Return" not in log or "I input-script frame 7740: tap A" not in log:
        raise ValueError("missing keyboard replay")
    if restart:
        reload_frame = int(loads[3][2])
        if not 11830 < reload_frame <= 11980:
            raise ValueError(f"room restarted on frame {reload_frame}, expected between the last two samples")
        for frame, event in STRAFE + [(f, a + " 0") for f, a in MOUSE]:
            if f"I input-script frame {frame}: {event}\n" not in log:
                raise ValueError(f"missing {event} at frame {frame}")
        print(f"Room restarted on frame {reload_frame}.")
    if advance:
        handover = ADVANCE_INPUT[-2][0]
        alley = int(loads[3][2])
        # Unity entered the next scene at 12818. Allow half a second at 120 Hz.
        if alley <= handover or abs(alley - 12818) > 60:
            raise ValueError(f"unexpected second level entry on frame {alley}")
        for frame, event in ADVANCE_INPUT:
            if f"I input-script frame {frame}: {event}\n" not in log:
                raise ValueError(f"missing {event} at frame {frame}")
        replay = "AddComponent(SHReplays.SHMimicComponent)"
        if replay not in log.partition(f"I input-script frame {handover}: mousedown 0")[0]:
            raise ValueError("no replay before handover")
        for name, minimum in ((f"{ALLEY}FlowControl.Start", 1), (f"{ALLEY}FlowControl.Update", 120)):
            count, threw = callbacks.get(name, (0, 0))
            if count < minimum or threw:
                raise ValueError(f"{name} threw {threw}/{count} or did not run enough times")
        print(f"Second level entered on frame {alley}.")
    end = f"end of run: active scene '{expected[-1][1]}',"
    if end not in log or end not in report or "NATIVE CRASH:" in report:
        raise ValueError("incomplete intro")
    for name in ("SettingsInit.Awake", "SettingsInit.Start", "SHGUI.Update", f"{INTRO}FlowControl.Start",
                 "TimeControl.LateUpdate"):
        calls, threw = callbacks.get(name, (0, 0))
        minimum = 120 if name == "TimeControl.LateUpdate" else 1
        if restart and name == f"{INTRO}FlowControl.Start":
            minimum = 2
        if calls < minimum or threw:
            raise ValueError(f"{name} threw {threw}/{calls} or did not run enough times")
    return intro


def check_walk(log, intro, state, restart=False, advance=False, alley=False):
    if intro != 8951:
        raise ValueError(f"walk replay is out of sync, intro loaded at {intro}")
    for event in ("9431: down W", "9731: up W"):
        if f"I input-script frame {event}\n" not in log:
            raise ValueError(f"missing W event {event}")
    camera = "_Player/CameraRoot/Camera/_Camera/StandardCamera"
    wanted = {(f, path) for f in WALK_SAMPLES for path in ("_Player", camera)}
    extra = RESTART_POSITIONS if restart else ADVANCE_POSITIONS if advance else {}
    wanted.update((f, "_Player") for f in extra)
    if alley:
        extra = {**extra, **ALLEY_POSITIONS}
        wanted.update((f, path) for f in ALLEY_POSITIONS for path in ("_Player", camera))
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
        key = frame, path
        if key not in wanted:
            continue
        if key in seen:
            raise ValueError(f"duplicate state at {key}")
        seen.add(key)
        pos = tuple(float(fields.get(name, "nan")) for name in ("px", "py", "pz"))
        expected = WALK_SAMPLES[frame] if frame in WALK_SAMPLES else extra[frame]
        error = math.dist(pos, expected)
        if not math.isfinite(error) or error > 0.01:
            raise ValueError(f"{path} at frame {frame} was {pos}, expected {expected}")
        worst = max(worst, error)
    if seen != wanted:
        raise ValueError(f"missing state for {sorted(wanted - seen)}")
    print(f"PASS walking and stopping. Maximum position error {worst:.6f} Unity units.")


def check_navigation(log, state):
    for frame, action in MOUSE:
        if f"I input-script frame {frame}: {action} 0\n" not in log:
            raise ValueError(f"missing {action} at frame {frame}")
    error = navigation_error(state, "Enemy", AGENT_PATHS)
    print(f"Navigation maximum position error {error:.6f} Unity units.")
    if error > 0.30:
        raise ValueError("agent deviated by more than 0.30 Unity units")


def navigation_error(state, path, paths, *, frame_limits=None):
    tracks = {}
    for line in state:
        if not line.startswith("DETAIL ") or " s=- go " not in line or not line.rstrip().endswith(f" path={path}"):
            continue
        fields = dict(pair.split("=", 1) for pair in line.split() if "=" in pair)
        frame = int(fields["f"])
        track = tracks.setdefault(int(fields["id"]), {})
        pos = tuple(float(fields.get(name, "nan")) for name in ("px", "py", "pz"))
        if frame in track or not all(map(math.isfinite, pos)):
            raise ValueError(f"invalid agent sample at frame {frame}")
        track[frame] = pos
    # Other roots share the same name. Require one continuous instance per path.
    worst = 0.0
    used = set()
    for samples in paths:
        candidates = [(max(math.dist(track[f], pos) for f, pos in samples.items()), obj)
                      for obj, track in tracks.items() if obj not in used and samples.keys() <= track.keys()]
        if not candidates:
            raise ValueError("missing continuous navigation track")
        error, obj = min(candidates)
        if frame_limits:
            for f, limit in frame_limits.items():
                if f in samples and math.dist(tracks[obj][f], samples[f]) > limit:
                    raise ValueError(f"agent at frame {f} exceeds {limit} Unity units")
        used.add(obj)
        worst = max(worst, error)
    return worst


def check_alley(log, state):
    for frame, event in ALLEY_INPUT:
        if f"I input-script frame {frame}: {event}\n" not in log:
            raise ValueError(f"missing {event} at frame {frame}")
    container = "_Player/Hands/Standard/Weapon/Container/"
    empty = container + "player-hand-model"
    held = container + "player-pistol-with-hands-model"
    pickup = "Pickups/PistolGunPickup 1"
    expected = {13365: {empty, pickup}, 13435: {held}, 14000: {held}}
    found = {frame: set() for frame in expected}
    for line in state:
        if not line.startswith("DETAIL ") or " s=- go " not in line:
            continue
        prefix, _, path = line.rstrip("\r\n").partition(" path=")
        if path not in (empty, pickup, held):
            continue
        frame = int(dict(pair.split("=", 1) for pair in prefix.split() if "=" in pair)["f"])
        if frame in found:
            if path in found[frame]:
                raise ValueError(f"duplicate {path} at {frame}")
            found[frame].add(path)
    if found != expected:
        raise ValueError(f"unexpected second-level pickup state {found}")


def check(root, require_clean=False, walk=False, navigation=False, restart=False, advance=False, alley=False):
    advance = advance or alley
    expected_keys = script(walk, navigation, restart, advance, alley)
    if (root / "keys.txt").read_text(encoding="ascii") != expected_keys:
        raise ValueError("unexpected input script")
    run = root / "run"
    log = (run / "radical.log").read_text(encoding="utf-8", errors="replace")
    report = (run / "icall-report.txt").read_text(encoding="utf-8", errors="replace")
    frames, callbacks, stubs = check_boot.parse_report(report)
    expected_frames = frame_count(navigation, restart, advance)
    if frames != expected_frames:
        raise ValueError(f"expected {expected_frames} frames, got {frames}")
    check_boot.check_frames(run / "frames.tsv", frames)
    intro = check_route(log, report, callbacks, restart, advance)
    errors = check_boot.number(r"^Managed exceptions \((\d+) distinct\)$", report, "managed exception count")
    print(f"Intro entered on frame {intro}. {stubs} distinct stubs, {errors} distinct managed exceptions.")
    if walk or navigation or restart or advance:
        with (run / "state.tsv").open(encoding="utf-8", errors="replace") as state:
            check_walk(log, intro, state, restart, advance, alley)
            if alley:
                state.seek(0)
                check_alley(log, state)
            if navigation:
                state.seek(0)
                check_navigation(log, state)
    for name, (calls, threw) in callbacks.items():
        if threw:
            print(f"{name} threw {threw}/{calls}")
    if require_clean and (errors or any(threw for _, threw in callbacks.values())):
        raise ValueError("managed errors during the route")
    if alley:
        print("PASS first level, replay, second-level pickup and movement.")
    elif advance:
        print("PASS first level, replay and second level entry.")
    elif restart:
        print("PASS first-room restart. Level completion is untested.")
    else:
        print("PASS keyboard route to intro. Level completion is untested.")
    return callbacks


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--game", type=Path, help="folder containing SH_Data")
    group.add_argument("--check", type=Path, help="previous capture folder containing keys.txt and run/")
    parser.add_argument("--require-clean", action="store_true", help="also fail on any managed exception")
    parser.add_argument("--walk", action="store_true", help="compare W movement and stopping with Unity")
    routes = parser.add_mutually_exclusive_group()
    routes.add_argument("--navigation", action="store_true", help="extend the walk with mouse input and two agent paths")
    routes.add_argument("--restart", action="store_true", help="check lateral movement and the first room restart")
    routes.add_argument("--advance", action="store_true", help="complete the first level and enter the second")
    routes.add_argument("--alley", action="store_true", help="extend the first clear with a pickup and movement")
    args = parser.parse_args()
    try:
        route = (args.walk, args.navigation, args.restart, args.advance, args.alley)
        check(args.check or capture(args.game, *route), args.require_clean, *route)
    except (OSError, ValueError) as error:
        sys.exit(f"FAIL {error}")
