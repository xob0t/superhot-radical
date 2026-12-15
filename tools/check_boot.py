"""Check managed PC startup from a completed Radical run, without launching the game."""

import argparse
from pathlib import Path
import re
import sys


def number(pattern, text, label):
    match = re.search(pattern, text, re.MULTILINE)
    if not match:
        raise ValueError(f"missing {label}")
    return int(match[1])


def parse_report(report):
    frames = number(r"^Frames completed: (\d+)$", report, "completed frame count")
    bound = number(r"^Engine icalls bound: (\d+) ", report, "bound icall count")
    # The report ends with one row per binding. Its header alone survives a partial write.
    tail = report.partition("\nAll bound icalls (kind, return type, name)\n")[2]
    if not tail.endswith("\n") or len(tail.splitlines()) != bound + 1:
        raise ValueError("incomplete icall-report.txt")
    stubs = number(r"^Icalls called, in first-call order \(\d+: \d+ implemented, (\d+) stubbed\)$",
                   report, "observed stub count")
    table = report.partition("\nScript messages run (first-run order): calls, threw\n")[2]
    rows = table.partition("\n\n")[0].splitlines()[1:]
    if not rows:
        raise ValueError("missing callback counts")
    callbacks = {}
    for row in rows:
        name, calls, threw = row.rsplit(None, 2)
        callbacks[name] = int(calls), int(threw)
    return frames, callbacks, stubs


def check_frames(path, frames):
    with path.open(encoding="utf-8") as stream:
        header = stream.readline().rstrip().split("\t")
        if header[0] != "frame" or len(header) < 2:
            raise ValueError("missing frames.tsv header")
        count = 0
        for line in stream:
            fields = line.rstrip().split("\t")
            if len(fields) != len(header) or fields[0] != str(count) or not line.endswith("\n"):
                raise ValueError(f"incomplete or out-of-order frames.tsv row for frame {count}")
            count += 1
        if not count or count != frames:
            raise ValueError(f"frames.tsv has {count} frames, report has {frames}")


def check_render(run, report, menu, frames):
    # A shared render directory can retain screenshots from older runs.
    shots = re.findall(r"^PASS render: wrote .*?shot-(\d+)-backbuffer\.png ", report, re.MULTILINE)
    selected = [int(n) for n in shots if menu <= int(n) < frames]
    if not selected:
        print("No menu backbuffer readbacks recorded")
        return False
    from PIL import Image

    varied = []
    for frame in selected:
        with Image.open(run.parent / "render" / f"shot-{frame}-backbuffer.png") as image:
            if any(lo != hi for lo, hi in image.convert("RGB").getextrema()):
                varied.append(frame)
    print(f"Non-solid menu readbacks {len(varied)}/{len(selected)} (frames {varied}). "
          "Menu content and input remain unverified.")
    return bool(varied)


def check(run, inspect=False, require_non_solid=False):
    log = (run / "radical.log").read_text(encoding="utf-8", errors="replace")
    report = (run / "icall-report.txt").read_text(encoding="utf-8", errors="replace")
    frames, callbacks, stubs = parse_report(report)
    check_frames(run / "frames.tsv", frames)
    if not re.search(r"^I report +wrote .*icall-report\.txt$", log, re.MULTILINE):
        raise ValueError("incomplete radical.log")
    print(f"{frames} frames, {stubs} distinct stubbed icalls observed")
    for name, (calls, threw) in callbacks.items():
        if threw or name in ("SettingsInit.Awake", "SettingsInit.Start", "SettingsInit.Update"):
            print(f"{name} threw {threw}/{calls}")

    loads = re.findall(r"^I scene +LoadScene\(\d+ '([^']+)', mode=Single\) -> handle .*?"
                       r"\[(?:before )?frame (\d+)\]$", log, re.MULTILINE)
    ok = True
    for method in ("Awake", "Start", "Update"):
        calls, threw = callbacks.get(f"SettingsInit.{method}", (0, 0))
        if not calls or threw:
            print(f"FAIL SettingsInit.{method} did not complete cleanly")
            ok = False
    if ([scene for scene, _ in loads[:2]] != ["PCFirst", "SHMenu"]
            or not 0 <= int(loads[1][1]) < frames
            or any("end of run: active scene 'SHMenu'," not in text for text in (log, report))
            or "NATIVE CRASH:" in report):
        print("FAIL no completed PCFirst -> SHMenu transition")
        return False
    menu = int(loads[1][1])
    if ok:
        print(f"PASS managed boot PCFirst -> SHMenu at frame {menu}")
    if inspect or require_non_solid:
        varied = check_render(run, report, menu, frames)
        if require_non_solid and not varied:
            print("FAIL no non-solid menu backbuffer")
            return False
    return ok


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path, help="Radical run directory, e.g. work/run")
    parser.add_argument("--inspect-render", action="store_true", help="check menu RGB variation with Pillow")
    parser.add_argument("--require-non-solid", action="store_true", help="also fail without a varied menu readback")
    args = parser.parse_args(argv)
    try:
        return 0 if check(args.run, args.inspect_render, args.require_non_solid) else 1
    except (OSError, ValueError, ImportError) as error:
        print(f"Cannot check run: {error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
