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
CORRIDOR = (761, 765, 767)
FALL = 800
SETTLED = (810, 815, 820)
THROW_HAND = 859
LOOP1_END = 864
LOOP2_CLEAN = 900
SHOTS = (LIVE, *CORRIDOR, FALL, *SETTLED, THROW_HAND, LOOP1_END, LOOP2_CLEAN)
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
                   "SHCompat.VitaPiotrFlushDriver has [DefaultExecutionOrder(10800)]",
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


def check_spawned_enemy(path):
    """Require one standing figure, excluding detached shards and the bullet trail."""
    from PIL import Image

    with Image.open(path) as image:
        # Native playback can put the figure at x=517..540 inside the O.
        crop = image.crop((380, 180, 550, 360)).convert("RGB")
    # In shadow red and blue can nearly tie (e.g. 61, 50, 59 on the legs).
    # The room is blue-grey, while the crystal still has a clear green deficit.
    remaining = set()
    for y in range(crop.height):
        for x in range(crop.width):
            r, g, b = crop.getpixel((x, y))
            if r - g >= 8 and r >= b:
                remaining.add((x, y))
    largest = 0
    while remaining:
        todo = [remaining.pop()]
        top = bottom = todo[0][1]
        area = 0
        while todo:
            x, y = todo.pop()
            area += 1
            top, bottom = min(top, y), max(bottom, y)
            # Foreshortened limbs can be only one diagonal pixel thick.
            for nx in range(x - 1, x + 2):
                for ny in range(y - 1, y + 2):
                    if (nx, ny) in remaining:
                        remaining.remove((nx, ny))
                        todo.append((nx, ny))
        if bottom - top + 1 >= 40:
            largest = max(largest, area)
    print(f"Spawned third-enemy connected pixels f815={largest}")
    if largest < 250:
        raise ValueError(f"spawned third enemy missing intact parts at frame 815 ({largest} connected pixels)")


def dark_pixels(path, box):
    from PIL import Image

    with Image.open(path) as image:
        if image.size != (960, 544):
            raise ValueError(f"expected 960x544, got {image.size} in {path}")
        rgb = image.crop(box).convert("RGB").tobytes()
    return sum(1 for r, g, b in zip(rgb[::3], rgb[1::3], rgb[2::3])
               if r < 45 and g < 45 and b < 45)


def clipped_by_title(path):
    """The right stroke of the white O can cover the settled body at f835."""
    from PIL import Image

    with Image.open(path) as image:
        crop = image.crop((550, 292, 650, 346)).convert("RGB")
    # Require a visible segment of the body ending against the solid glyph,
    # rather than accepting an empty region or isolated shards near the wall.
    rows = area = 0
    for y in range(crop.height):
        red = []
        for x in range(crop.width - 11):
            r, g, b = crop.getpixel((x, y))
            if r - g >= 10 and r - b >= 4:
                red.append(x)
            elif red and red[-1] == x - 1 and all(
                    min(crop.getpixel((i, y))) >= 245 for i in range(x, x + 12)):
                rows += 1
                area += sum(i >= x - 12 for i in red)
                break
        else:
            rows = area = 0
        if rows >= 12 and area >= 60:
            return True
    return False


def check_body(render, shots=SHOTS):
    shot_set = set(shots)
    corridor_frames = [f for f in CORRIDOR if f in shot_set]
    if corridor_frames:
        # Enemy 0 must stay inside the corridor opening (inside the 'O' of HOT) across
        # replay frames 761..767 rather than wall-sliding sideways behind the left wall
        # (regression from recording before PejAiAnimator/ResetPosition/FinalIK).
        corridor_counts = {
            f: len(body_pixels(render / f"shot-{f}-backbuffer.png", (500, 220, 570, 340)))
            for f in corridor_frames
        }
        print("Corridor Enemy 0 red pixels " + ", ".join(f"f{f}={c}" for f, c in corridor_counts.items()))
        for frame, count in corridor_counts.items():
            if count < 250:
                raise ValueError(
                    f"Enemy 0 missing from corridor at frame {frame} ({count} red pixels; wall-slide regression)"
                )
    body_shots = tuple(f for f in shots if f not in (*CORRIDOR, THROW_HAND, LOOP2_CLEAN))
    masks = {f: body_pixels(render / f"shot-{f}-backbuffer.png") for f in body_shots}
    print("Right-wall body pixels " + ", ".join(f"f{f}={len(m)}" for f, m in masks.items()))
    # The live and early playback controls both exceed 200. Releasing the mimic
    # on settle leaves only 78-99 pixels of debris, versus 288-428 with the body.
    move_ref = SETTLED[-1] if SETTLED[-1] in masks else body_shots[-1]
    for frame, mask in masks.items():
        if (frame == 835 and len(mask) < 150 and len(masks.get(825, ())) >= 250
                and clipped_by_title(render / "shot-835-backbuffer.png")):
            # Measure motion on the last clear view. The title edge moves too.
            move_ref = 825
            continue
        if len(mask) < 150:
            raise ValueError(f"body missing at frame {frame} ({len(mask)} red pixels)")
    if len(masks[move_ref] - masks[body_shots[1]]) < 75:
        raise ValueError("replay silhouette did not move during the fall")
    if 815 in shots:
        check_spawned_enemy(render / "shot-815-backbuffer.png")


def check_hands_and_loops(render, shots=SHOTS):
    shot_set = set(shots)
    # 1. Held weapon black-pixel presence across live gameplay, Loop #1, and Loop #2.
    weapon_frames = [f for f in (LIVE, FALL, 815, LOOP2_CLEAN) if f in shot_set]
    if weapon_frames:
        counts = {}
        for f in weapon_frames:
            path = render / f"shot-{f}-backbuffer.png"
            counts[f] = dark_pixels(path, (520, 320, 840, 544))
            ul = dark_pixels(path, (0, 0, 320, 320))
            if ul >= 500:
                raise ValueError(f"giant black triangle or left-side stretched glitch at frame {f} ({ul} dark pixels)")
        print("Held weapon dark pixels " + ", ".join(f"f{f}={c}" for f, c in counts.items()))
        for f, c in counts.items():
            if c < 2000:
                raise ValueError(f"held weapon missing at frame {f} ({c} dark pixels)")

    # 2. Unarmed throwing hand (Takedown/male) in Loop #1 without left-side/stretched glitch.
    if THROW_HAND in shot_set:
        path = render / f"shot-{THROW_HAND}-backbuffer.png"
        hand = dark_pixels(path, (360, 280, 620, 544))
        ul = dark_pixels(path, (0, 0, 320, 320))
        print(f"Throwing hand dark pixels f{THROW_HAND}={hand}, ul={ul}")
        if hand < 4000:
            raise ValueError(f"throwing hand missing at frame {THROW_HAND} ({hand} dark pixels)")
        if ul >= 500:
            raise ValueError(f"left-side stretched hand glitch at frame {THROW_HAND} ({ul} dark pixels)")

    # 3. Loop #1 T_end frame has no giant black triangle (camera/body continuity checked in check_body).
    if LOOP1_END in shot_set:
        path = render / f"shot-{LOOP1_END}-backbuffer.png"
        ul = dark_pixels(path, (0, 0, 320, 320))
        print(f"Loop #1 T_end upper-left dark pixels f{LOOP1_END}={ul}")
        if ul >= 500:
            raise ValueError(f"giant black triangle at Loop #1 T_end frame {LOOP1_END} ({ul} dark pixels)")

    # 4. Loop #2 clean start has zero stray floating red shards.
    if LOOP2_CLEAN in shot_set:
        path = render / f"shot-{LOOP2_CLEAN}-backbuffer.png"
        stray = len(body_pixels(path, (0, 120, 720, 480)))
        print(f"Loop #2 clean start stray red pixels f{LOOP2_CLEAN}={stray}")
        if stray > 50:
            raise ValueError(f"stray floating red shards at Loop #2 frame {LOOP2_CLEAN} ({stray} red pixels)")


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
    render = root if vita else root / "render"
    check_body(render, shots)
    check_hands_and_loops(render, shots)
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
