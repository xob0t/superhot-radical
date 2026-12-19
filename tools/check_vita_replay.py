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


def check_route(log, report):
    frames, callbacks, _ = check_boot.parse_report(report)
    if frames != FRAMES or "NATIVE CRASH:" in report:
        raise ValueError(f"expected a clean {FRAMES}-frame run, got {frames} frames")
    if "Managed exceptions (0 distinct)" not in report or any(threw for _, threw in callbacks.values()):
        raise ValueError("managed exception during route")
    for marker in ("deterministic time (RADICAL_FIXED_DT): 0.033333",
                   "SHCompat.Pad: native PS Vita InControl device enabled",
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
    written = {int(n) for n in re.findall(r"^PASS render: wrote .*?shot-(\d+)-backbuffer\.png ",
                                           report, re.MULTILINE)}
    if not written.issuperset(SHOTS):
        raise ValueError(f"missing readbacks in report for frames {sorted(set(SHOTS) - written)}")


def body_pixels(path):
    from PIL import Image

    with Image.open(path) as image:
        if image.size != (960, 544):
            raise ValueError(f"expected 960x544, got {image.size} in {path}")
        # The right-wall enemy is isolated below the bullet trail in these frames.
        rgb = image.crop((510, 292, 630, 346)).convert("RGB").tobytes()
    return {i for i, (r, g, b) in enumerate(zip(rgb[::3], rgb[1::3], rgb[2::3]))
            if r - g >= 10 and r - b >= 4}


def check_body(render):
    masks = {f: body_pixels(render / f"shot-{f}-backbuffer.png") for f in SHOTS}
    print("Right-wall body pixels " + ", ".join(f"f{f}={len(m)}" for f, m in masks.items()))
    # The live and early playback controls both exceed 200. Releasing the mimic
    # on settle leaves only 78-99 pixels of debris, versus 288-428 with the body.
    for frame, mask in masks.items():
        if len(mask) < 150:
            raise ValueError(f"body missing at frame {frame} ({len(mask)} red pixels)")
    if len(masks[SETTLED[-1]] - masks[FALL]) < 75:
        raise ValueError("replay silhouette did not move during the fall")


def check(root):
    run = root / "run"
    log = (run / "radical.log").read_text(encoding="utf-8", errors="replace")
    report = (run / "icall-report.txt").read_text(encoding="utf-8", errors="replace")
    check_route(log, report)
    check_boot.check_frames(run / "frames.tsv", FRAMES)
    check_body(root / "render")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", type=Path, help="inspect a completed capture directory without launching")
    parser.add_argument("--game", type=Path, help="folder containing SH_Data (or set SUPERHOT_GAME)")
    parser.add_argument("--package", type=Path, help="alternate offline x64-dn2cpp package directory")
    args = parser.parse_args()
    try:
        check(args.check or capture(args.game, args.package))
    except (OSError, ValueError, ImportError) as error:
        sys.exit(f"FAIL {error}")
    print("PASS first-room replay retained the fallen enemy")
