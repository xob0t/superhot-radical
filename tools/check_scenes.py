"""Exercise PC scene startup independently of the story route. Keep all captures private."""

import argparse
from pathlib import Path
import re
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_boot
from check_resume import scene_loads

FRAMES = 605
SHOTS = (395, 599)


def check_startup(index, log, report):
    loads = scene_loads(log)
    if (len(loads) != 3 or [int(m[1]) for m in loads] != [0, 1, index]
            or int(loads[0][3]) != 0 or int(loads[1][3]) >= 120 or int(loads[2][3]) != 120):
        raise ValueError(f"unexpected scene sequence {[(m[1], m[3]) for m in loads]}")
    if f"TEST-ONLY scene load (RADICAL_TEST_CALLS): load-scene {index} at frame 120" not in log:
        raise ValueError("missing scripted scene request")
    name = loads[-1][2]
    end = f"end of run: active scene '{name}', 1 loaded"
    if end not in log or end not in report or "NATIVE CRASH:" in report:
        raise ValueError("scene did not finish normally")
    frames, callbacks, stubs = check_boot.parse_report(report)
    if frames != FRAMES:
        raise ValueError(f"completed {frames} frames, expected {FRAMES}")
    errors = check_boot.number(r"^Managed exceptions \((\d+) distinct\)$", report, "managed exceptions")
    failed = [key for key, (_, threw) in callbacks.items() if threw]
    if errors or failed:
        raise ValueError(f"{errors} managed exceptions, throwing callbacks {failed}")
    shots = re.findall(r"^PASS render: wrote .*?shot-(\d+)-backbuffer\.png \(960x544\)$", report, re.MULTILINE)
    if tuple(map(int, shots)) != SHOTS:
        raise ValueError("missing or unexpected backbuffer readbacks")
    return name, stubs


def check(folder, index):
    from PIL import Image

    run = folder / "run"
    log = (run / "radical.log").read_text(encoding="utf-8", errors="replace")
    report = (run / "icall-report.txt").read_text(encoding="utf-8", errors="replace")
    name, stubs = check_startup(index, log, report)
    check_boot.check_frames(run / "frames.tsv", FRAMES)
    flat = []
    for frame in SHOTS:
        with Image.open(folder / "render" / f"shot-{frame}-backbuffer.png") as image:
            if image.size != (960, 544):
                raise ValueError(f"wrong dimensions at frame {frame}")
            if all(hi - lo <= 1 for lo, hi in image.convert("RGB").getextrema()):
                flat.append(frame)
    # Some scenes wait for state normally provided by the preceding scene.
    return f"{name}, {stubs} distinct stubs" + (f", flat frames {flat}" if flat else "")


def capture(game, root, scenes):
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    import port

    engine = port.locate().radical(needs=port.API, exe=True)
    harness = port.load_module("coverage_common", engine / "tools/coverage/common.py")
    for index in scenes:
        folder = root / str(index)
        folder.mkdir()
        script = folder / "calls.txt"
        script.write_text(f"frame 120 load-scene {index}\n", encoding="ascii")
        env = harness.child_env(RADICAL_FIXED_DISPLAY="960x544", RADICAL_TEST_CALLS=str(script),
                                RADICAL_RENDER_SHOT=",".join(map(str, SHOTS)))
        if port.run(engine, game, FRAMES, work=folder, env=env):
            sys.exit(f"scene {index} run failed")


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--game", type=Path)
    mode.add_argument("--check", type=Path, help="recheck an existing capture directory")
    parser.add_argument("--scenes", type=int, nargs="+", choices=range(2, 39), default=range(2, 34))
    args = parser.parse_args()
    scenes = list(dict.fromkeys(args.scenes))
    root = args.check
    if args.game:
        work = Path(__file__).resolve().parents[1] / "work"
        work.mkdir(exist_ok=True)
        root = Path(tempfile.mkdtemp(prefix="scenes-", dir=work))
        print(f"Private captures in {root}", flush=True)
        capture(args.game.resolve(), root, scenes)
    failed = 0
    for index in scenes:
        try:
            print(f"Scene {index} loaded {check(root / str(index), index)}")
        except (OSError, ValueError) as exc:
            print(f"{index} FAIL {exc}")
            failed += 1
    print(f"{len(scenes) - failed}/{len(scenes)} scene startup checks passed")
    return int(failed != 0)


if __name__ == "__main__":
    sys.exit(main())
