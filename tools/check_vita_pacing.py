"""Catch short combat stalls in an unprofiled Vita frames.tsv capture."""

import argparse
import csv
import math
import re
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_vita_replay as replay


def window(value):
    try:
        first, last = map(int, value.split("-"))
    except ValueError:
        raise argparse.ArgumentTypeError("expected FIRST-LAST") from None
    if first < 0 or last - first + 1 < 30:
        raise argparse.ArgumentTypeError("each gameplay window needs at least 30 frames")
    return first, last


def positive(value):
    number = float(value)
    if not math.isfinite(number) or number <= 0:
        raise argparse.ArgumentTypeError("expected a finite positive number")
    return number


def read_frames(stream, display=None):
    rows = csv.DictReader(stream, delimiter="\t")
    if not {"frame", "frame_ms"}.issubset(rows.fieldnames or []):
        raise ValueError("expected frame and frame_ms columns")
    if display is not None and not {"disp_flips", "disp_missed", "disp_max_ms"}.issubset(rows.fieldnames):
        raise ValueError("30 FPS requires Vita display counters")
    frames = {}
    previous = -1
    for row in rows:
        try:
            frame, ms = int(row["frame"]), float(row["frame_ms"])
        except (TypeError, ValueError):
            raise ValueError(f"invalid frame or timing on line {rows.line_num}") from None
        if frame <= previous or not math.isfinite(ms) or ms <= 0:
            raise ValueError(f"out-of-order frame or invalid timing on line {rows.line_num}")
        frames[frame] = ms
        if display is not None:
            try:
                flips, missed = int(row["disp_flips"]), int(row["disp_missed"])
                longest = float(row["disp_max_ms"])
            except (TypeError, ValueError):
                raise ValueError(f"invalid display counters on frame {frame}") from None
            # The very first flip establishes the clock and has no elapsed time.
            first_flip = frame == 0 and flips == 1 and missed == 0 and longest == 0
            if (min(flips, missed, longest) < 0 or not math.isfinite(longest)
                    or (bool(flips) != bool(longest) and not first_flip) or (missed and not flips)):
                raise ValueError(f"inconsistent display counters on frame {frame}")
            display[frame] = flips, missed, longest
        previous = frame
    return frames


def require_realtime(line):
    if any(marker in line for marker in ("deterministic time (RADICAL_FIXED_DT)",
                                         "env RADICAL_FIXED_DT=", "env RADICAL_PROFILE=1",
                                         "env RADICAL_RENDER_SHOT=")):
        raise ValueError("pacing requires real time without profiling or screenshots")


def first_room_windows(log, report):
    require_realtime(log)
    replay.check_playthrough(log, report)
    if "PASS render: wrote " in report:
        raise ValueError("readbacks invalidate pacing evidence")
    # Movement starts at 180. Keep a continuous range including the switch
    # to replay so a stall across a reporting boundary cannot be missed.
    return [(180, 540), (600, replay.FRAMES - 1), (180, replay.FRAMES - 1)]


def subway_windows(lines):
    """Group death markers by scene, even on fast frames with no slow-frame log."""
    starts = (150, 560, 970)
    counts = {}
    ends = {}
    active = None
    for line in lines:
        require_realtime(line)
        load = re.search(r"\bLoadScene\((\d+) '.*\[frame (\d+)\]", line)
        if load:
            scene, frame = map(int, load.groups())
            if active is not None:
                # Save/return to menu begins one frame before LoadScene.
                ends[active] = frame - 2
                if ends[active] < active + 70 + 29:
                    raise ValueError(f"attempt at {active} changed scene early at {frame}")
            active = frame if scene == 8 else None
            if active is not None:
                counts[active] = 0
        elif active is not None and "AddComponent(GlassBreaker) on 'Hips'" in line:
            counts[active] += 1
    if tuple(counts) != starts:
        raise ValueError(f"expected subway loads at {starts}, saw {tuple(counts)}")
    print(f"Enemy death markers by attempt {list(counts.values())}")
    if max(counts.values()) < 2:
        raise ValueError("no attempt recorded two enemy deaths, repeat the run")
    return [(start + 70, ends.get(start, 1249)) for start in starts]


def check(frames, first, last, args, display=None):
    try:
        times = [frames[i] for i in range(first, last + 1)]
    except KeyError as error:
        raise ValueError(f"missing frame {error.args[0]} in {first}-{last}") from None

    peak = max(times)
    passed = peak <= args.max_ms
    print(f"Frames {first}-{last}  max {peak:.2f} ms at {first + times.index(peak)} "
          f"(limit {args.max_ms:g} ms)")
    for length, minimum in ((9, args.min_fps_9), (30, args.min_fps_30)):
        # Use elapsed time across each complete interval. Averaging instantaneous
        # FPS would understate the effect of the longest frames.
        starts = range(len(times) - length + 1)
        start = max(starts, key=lambda i: math.fsum(times[i:i + length]))
        elapsed = math.fsum(times[start:start + length])
        fps = 1000 * length / elapsed
        passed &= fps >= minimum
        print(f"  Worst {length} frames {first + start}-{first + start + length - 1}  "
              f"{elapsed:.2f} ms  {fps:.2f} FPS (minimum {minimum:g})")
    if display is not None:
        # The display queue can present several pictures during one CPU frame
        # and none during another. Measure the actual time on screen.
        segments = [display[i] for i in range(first, last + 1)]
        flips = sum(s[0] for s in segments)
        missed = sum(s[1] for s in segments)
        hold = max(s[2] for s in segments)
        if not flips:
            raise ValueError(f"no displayed frames in {first}-{last}")
        print(f"  Display {flips} flips, {missed} missed refreshes, longest hold {hold:.2f} ms")
        # Two 59.94 Hz refreshes are 33.37 ms. A third is already 50.05 ms.
        passed &= missed == 0 and hold <= 34.0
    print("PASS" if passed else "FAIL")
    return passed


def main(argv=None):
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.ArgumentDefaultsHelpFormatter,
        epilog="Choose gameplay ranges before comparing builds. Separate attempts with repeated "
               "--window options so no rolling interval crosses a reload. The default thresholds "
               "detect large dips and do not establish a locked 30 FPS. Exit 1 on a budget "
               "breach, 2 on invalid or incomplete evidence.")
    parser.add_argument("frames", type=Path, help="Vita frames.tsv")
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--window", action="append", type=window, metavar="FIRST-LAST",
                      help="inclusive gameplay frames, at least 30 consecutive rows per window")
    mode.add_argument("--subway", action="store_true",
                      help="check the three subway attempts using the adjacent radical.log")
    mode.add_argument("--first-room", action="store_true",
                      help="require real-time combat and replay, including the transition, at 30 FPS")
    parser.add_argument("--max-ms", type=positive, default=100, help="maximum single frame time in ms")
    parser.add_argument("--require-30", action="store_true",
                        help="also require zero missed refreshes and at most two refreshes per displayed picture")
    parser.add_argument("--min-fps-9", type=positive, default=24, help="minimum FPS over any 9 frames")
    parser.add_argument("--min-fps-30", type=positive, default=27, help="minimum FPS over any 30 frames")
    args = parser.parse_args(argv)
    if args.first_room:
        args.require_30 = True
    try:
        display = {} if args.require_30 else None
        with args.frames.open(encoding="utf-8-sig", newline="") as stream:
            frames = read_frames(stream, display)
        windows = args.window
        if args.first_room:
            log = args.frames.with_name("radical.log").read_text(encoding="utf-8", errors="replace")
            report = args.frames.with_name("icall-report.txt").read_text(encoding="utf-8", errors="replace")
            windows = first_room_windows(log, report)
            if len(frames) != replay.FRAMES or min(frames) != 0 or max(frames) != replay.FRAMES - 1:
                raise ValueError("expected the complete 930-frame first-room capture")
        if args.subway:
            with args.frames.with_name("radical.log").open(encoding="utf-8", errors="replace") as log:
                windows = subway_windows(log)
        results = [check(frames, first, last, args, display) for first, last in windows]
    except (OSError, ValueError, csv.Error) as error:
        parser.error(str(error))
    return 0 if all(results) else 1


if __name__ == "__main__":
    raise SystemExit(main())
