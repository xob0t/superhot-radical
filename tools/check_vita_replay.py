"""Check first-room ragdoll playback using the Vita pad and timing on the offline PC build."""

import argparse
from pathlib import Path
import re
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))
import check_boot

FRAMES = 930
LIVE = 505
FALL = 800
SETTLED = (810, 815, 820)
SHOTS = (LIVE, FALL, *SETTLED)
VITA_SHOTS = (LIVE, 795, 805, 815, 825, 835)


def capture(game, package):
    sys.path.insert(0, str(ROOT))
    import port

    locator = port.locate()
    engine = locator.radical(needs=port.API, exe=True)
    game = game or port.installed_game(locator)
    if package:
        port.PACKAGE = package.resolve()  # still checked by port.verified_assembly
    harness = port.load_module("coverage_common", engine / "tools/coverage/common.py")
    scripts = ROOT / "scripts/vita"
    env = harness.child_env(RADICAL_FIXED_DT=30, RADICAL_FIXED_DISPLAY="960x544",
                            RADICAL_INPUT_SCRIPT=scripts / "replay-input.txt",
                            RADICAL_TEST_CALLS=scripts / "replay-calls.txt",
                            RADICAL_RENDER_SHOT=",".join(map(str, SHOTS)), RADICAL_STATE_HASH=1)
    env = {k: v for k, v in env.items() if not k.upper().startswith("SUPERHOT_VITA_")}
    env.update(SUPERHOT_VITA_PAD="1", SUPERHOT_VITA_POSTFX="1")
    port.WORK.mkdir(exist_ok=True)
    root = Path(tempfile.mkdtemp(prefix="vita-replay-", dir=port.WORK))
    print(f"Saving private capture under {root}", flush=True)
    # port.run forces the desktop 120 Hz timestep. Keep child_env's hidden, muted window.
    if port.launch(engine, game.resolve(), FRAMES, root, env):
        raise ValueError("offline PC run failed")
    return root


def check_playthrough(log, report):
    frames, callbacks, _ = check_boot.parse_report(report)
    if frames != FRAMES or "NATIVE CRASH:" in report:
        raise ValueError(f"expected a clean {FRAMES}-frame run, got {frames} frames")
    if "Managed exceptions (0 distinct)" not in report or any(threw for _, threw in callbacks.values()):
        raise ValueError("managed exception during route")
    for marker in ("SHCompat.Pad: native PS Vita InControl device enabled",
                   "SHCompat.VitaPostFX: fixedDeltaTime=0.0333",
                   "end of run: active scene 'CezaryAddictIntro_P'",
                   "AddComponent(SHReplays.SHMimicComponent)"):
        if marker not in log:
            raise ValueError(f"missing {marker}")
    if not re.search(r"LoadScene\(3 'CezaryAddictIntro_P', mode=Single\).*\[frame 60\]", log):
        raise ValueError("missing first-room load at frame 60")
    for frame in (374, 420, 450):
        if f"input-script frame {frame}: button joystick1 5 down" not in log:
            raise ValueError(f"missing pad shot at frame {frame}")
    deaths = log.count("AddComponent(GlassBreaker) on 'Hips'")
    if deaths != 3:
        raise ValueError(f"expected three enemy deaths, got {deaths}")


def check_route(log, report, shots=SHOTS):
    check_playthrough(log, report)
    if "deterministic time (RADICAL_FIXED_DT): 0.033333" not in log:
        raise ValueError("expected fixed 30 Hz playback for image comparison")
    written = {int(n) for n in re.findall(r"^PASS render: wrote .*?shot-(\d+)-backbuffer\.png ",
                                           report, re.MULTILINE)}
    if not written.issuperset(shots):
        raise ValueError(f"missing readbacks in report for frames {sorted(set(shots) - written)}")


def body_pixels(path, box=(510, 292, 630, 346)):
    from PIL import Image

    with Image.open(path) as image:
        if image.size != (960, 544):
            raise ValueError(f"expected 960x544, got {image.size} in {path}")
        rgb = image.crop(box).convert("RGB").tobytes()
    return {i for i, (r, g, b) in enumerate(zip(rgb[::3], rgb[1::3], rgb[2::3]))
            if r - g >= 10 and r - b >= 4}


def check_body(render, shots=SHOTS):
    masks = {f: body_pixels(render / f"shot-{f}-backbuffer.png") for f in shots}
    print("Right-wall body pixels " + ", ".join(f"f{f}={len(m)}" for f, m in masks.items()))
    # The live and early playback controls both exceed 200. Releasing the mimic
    # on settle leaves only 78-99 pixels of debris, versus 288-428 with the body.
    for frame, mask in masks.items():
        if len(mask) < 150:
            raise ValueError(f"body missing at frame {frame} ({len(mask)} red pixels)")
    if len(masks[shots[-1]] - masks[shots[1]]) < 75:
        raise ValueError("replay silhouette did not move during the fall")
    if 815 in shots:
        # The third enemy spawns mid-level with RendererWrapper disabled and then
        # enabled; skipping closing hold keyframes leaves only ~106 shattered limb
        # pixels here instead of ~413 for the intact standing body.
        spawned = body_pixels(render / "shot-815-backbuffer.png", (380, 180, 520, 360))
        print(f"Spawned third-enemy body pixels f815={len(spawned)}")
        if len(spawned) < 250:
            raise ValueError(f"spawned third enemy missing intact parts at frame 815 ({len(spawned)} red pixels)")


def check_glyphs(render):
    from PIL import Image, ImageStat

    # On the native controller route the U in SUPER and H in HOT have a
    # horizontal edge across blank padding. Compare the wall on either side.
    # Check a solid stroke too so completely missing text cannot pass.
    for frame, left, right, top, stroke in ((805, 245, 330, 147, (216, 190, 220, 225)),
                                            (835, 149, 224, 85, (50, 170, 80, 200))):
        with Image.open(render / f"shot-{frame}-backbuffer.png") as im:
            lum = im.convert("L")
        def mean(rect):
            return ImageStat.Stat(lum.crop(rect)).mean[0]
        above = mean((left, top - 4, right, top - 1))
        below = mean((left, top + 2, right, top + 5))
        print(f"Frame {frame} glyph padding brightness change {below - above:.1f}")
        if mean(stroke) < 235 or above > 235:
            raise ValueError(f"missing text or background control at frame {frame}")
        if abs(below - above) > 10:
            raise ValueError(f"visible glyph background at frame {frame}")


def check(root, vita=False):
    run = root if vita else root / "run"
    shots = VITA_SHOTS if vita else SHOTS
    log = (run / "radical.log").read_text(encoding="utf-8", errors="replace")
    report = (run / "icall-report.txt").read_text(encoding="utf-8", errors="replace")
    check_route(log, report, shots)
    check_boot.check_frames(run / "frames.tsv", FRAMES)
    check_body(root if vita else root / "render", shots)
    if vita:
        check_glyphs(root)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--check", type=Path, help="inspect a completed PC capture without launching")
    mode.add_argument("--vita", type=Path, help="check a native Vita replay capture, including glyph transparency")
    parser.add_argument("--game", type=Path, help="folder containing SH_Data (or set SUPERHOT_GAME)")
    parser.add_argument("--package", type=Path, help="alternate offline x64-dn2cpp package directory")
    args = parser.parse_args()
    try:
        check(args.vita or args.check or capture(args.game, args.package), args.vita is not None)
    except (OSError, ValueError, ImportError) as error:
        sys.exit(f"FAIL {error}")
    print("PASS first-room replay retained the fallen enemy")
