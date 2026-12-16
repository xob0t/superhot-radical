"""Exercise PC scene startup independently of the story route. Keep all captures private."""

import argparse
from pathlib import Path
import re
from statistics import mean
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_boot
from check_resume import scene_loads

FRAMES = 605
SHOTS = (395, 599)
EDGE = 8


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


def compare_frame(image, reference):
    from PIL import Image, ImageChops, ImageStat

    with Image.open(reference) as original:
        if original.size != image.size:
            raise ValueError(f"{reference.name} is {original.size}, expected {image.size}")
        diff = ImageChops.difference(image.convert("RGB"), original.convert("RGB"))
    stats = ImageStat.Stat(diff)
    mae = mean(stats.mean)
    # Subtract the interior once so corner pixels count only once.
    edge_mae = mae
    if image.width > 2 * EDGE and image.height > 2 * EDGE:
        inside = diff.crop((EDGE, EDGE, image.width - EDGE, image.height - EDGE))
        pixels = diff.width * diff.height - inside.width * inside.height
        edge_mae = (sum(stats.sum) - sum(ImageStat.Stat(inside).sum)) / (3 * pixels)
    r, g, b = diff.split()
    peak = ImageChops.lighter(r, ImageChops.lighter(g, b))
    changed = sum(peak.histogram()[25:])
    return mae, 100 * changed / (image.width * image.height), edge_mae


def check(folder, index, reference=None, measurements=None):
    from PIL import Image

    run = folder / "run"
    log = (run / "radical.log").read_text(encoding="utf-8", errors="replace")
    report = (run / "icall-report.txt").read_text(encoding="utf-8", errors="replace")
    name, stubs = check_startup(index, log, report)
    check_boot.check_frames(run / "frames.tsv", FRAMES)
    flat = []
    comparisons = []
    for frame in SHOTS:
        with Image.open(folder / "render" / f"shot-{frame}-backbuffer.png") as image:
            if image.size != (960, 544):
                raise ValueError(f"wrong dimensions at frame {frame}")
            if all(hi - lo <= 1 for lo, hi in image.convert("RGB").getextrema()):
                flat.append(frame)
            if reference is not None:
                path = reference / str(index) / f"original-{frame}.png"
                mae, percent, edge = compare_frame(image, path)
                if measurements is not None:
                    measurements.append((mae, percent, edge))
                comparisons.append(f"f{frame} RGB MAE {mae:.3f}, {percent:.2f}% pixels over 24, "
                                   f"edge MAE {edge:.3f}")
    # Some scenes wait for state normally provided by the preceding scene.
    summary = f"{name}, {stubs} distinct stubs" + (f", flat frames {flat}" if flat else "")
    return "; ".join([summary, *comparisons])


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
    parser.add_argument("--reference", type=Path,
                        help="compare private Unity frames in <folder>/<index>/original-<frame>.png")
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
    measurements = []
    for index in scenes:
        try:
            print(f"Scene {index} loaded {check(root / str(index), index, args.reference, measurements)}")
        except (OSError, ValueError) as exc:
            print(f"{index} FAIL {exc}")
            failed += 1
    print(f"{len(scenes) - failed}/{len(scenes)} scene startup checks passed")
    if measurements and not failed:
        mae, percent, edge = map(mean, zip(*measurements))
        print(f"{len(measurements)} frames compared, mean RGB MAE {mae:.4f}, "
              f"{percent:.4f}% pixels over 24, outer {EDGE} px MAE {edge:.4f}")
    return int(failed != 0)


if __name__ == "__main__":
    sys.exit(main())
