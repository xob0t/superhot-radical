"""Real-combat benchmark validator and strict CPU-headroom reporter for PS Vita runs.

Enforces combat-validity assertions so a fake / non-combat idle benchmark can
never pass as a valid performance measurement, and reports strict CPU-headroom
and display-pacing metrics from `frames.tsv` + `radical.log`:
  - `cpu_ms` (`work_ms - gpu_wait_ms`): p50, p90, p95, max, and `% cpu_ms > 33.33 ms`
  - `gpu_wait_ms`: p50 (and p95)
  - `disp_missed`: total missed refreshes in window
  - `% disp_max_ms >= 50 ms` (20 FPS flips / 3+ vblanks)
  - `worst 1.0s FPS` (sliding 30-frame window `1000 * 30 / sum(frame_ms)`)
  - `device_draws`: p50, p95, max

Combat-validity assertions for `hallOfFame` (`--scene hallOfFame` or auto-detected):
  - `VitaContactShadow >= 5`
  - `wpn_pistol_fire >= 5` or `enemy_shotgun_fire >= 2`
  - `bullet_hit_wall >= 5`
  - `buffer writes >= 6` (max per-window average from `I stats` lines)

Usage:
    python -I scripts/vita/check_perf.py <run_dir_or_frames_tsv>
        [--scene auto|hallOfFame|CageFight|core3|generic]
        [--window FIRST-LAST] [--no-combat-check] [--allow-profiled]
        [--max-cpu-p95 MS] [--max-over-budget-pct PCT] [--max-missed N]
        [--json]
"""

import argparse
import csv
import json
import math
import re
import sys
from pathlib import Path

FRAME_BUDGET_MS = 33.33
TWENTY_FPS_HOLD_MS = 50.0
CORE_STRAFE = (515, 580)


def parse_window(value: str) -> tuple[int, int]:
    try:
        a, b = map(int, value.split("-", 1))
    except ValueError:
        raise argparse.ArgumentTypeError("expected FIRST-LAST") from None
    if a < 0 or b - a + 1 < 30:
        raise argparse.ArgumentTypeError("window needs at least 30 consecutive frames")
    return a, b


def percentile(sorted_vals: list[float], pct: float) -> float:
    if not sorted_vals:
        return 0.0
    if len(sorted_vals) == 1:
        return sorted_vals[0]
    k = (len(sorted_vals) - 1) * (pct / 100.0)
    lo = math.floor(k)
    hi = math.ceil(k)
    if lo == hi:
        return sorted_vals[lo]
    return sorted_vals[lo] + (sorted_vals[hi] - sorted_vals[lo]) * (k - lo)


def load_frames_tsv(path: Path) -> dict[int, dict]:
    frames = {}
    with path.open(encoding="utf-8-sig", newline="") as fh:
        rows = csv.DictReader(fh, delimiter="\t")
        req = {"frame", "work_ms", "frame_ms"}
        if not req.issubset(rows.fieldnames or ()):
            raise ValueError(f"{path}: missing required columns {sorted(req - set(rows.fieldnames or ()))}")
        has_gpu = "gpu_wait_ms" in rows.fieldnames
        has_disp = {"disp_flips", "disp_missed", "disp_max_ms"}.issubset(rows.fieldnames)
        has_draws = "device_draws" in rows.fieldnames
        for row in rows:
            f = int(row["frame"])
            work_ms = float(row["work_ms"])
            frame_ms = float(row["frame_ms"])
            gpu_wait_ms = float(row["gpu_wait_ms"]) if has_gpu else 0.0
            cpu_ms = max(0.0, work_ms - gpu_wait_ms)
            frames[f] = {
                "frame": f,
                "work_ms": work_ms,
                "frame_ms": frame_ms,
                "gpu_wait_ms": gpu_wait_ms,
                "cpu_ms": cpu_ms,
                "fixed_steps": int(row["fixed_steps"]) if "fixed_steps" in row else None,
                "has_disp": has_disp,
                "disp_flips": int(row["disp_flips"]) if has_disp else 0,
                "disp_missed": int(row["disp_missed"]) if has_disp else 0,
                "disp_max_ms": float(row["disp_max_ms"]) if has_disp else 0.0,
                "device_draws": int(row["device_draws"]) if has_draws else 0,
            }
    if not frames:
        raise ValueError(f"{path}: no frame rows found")
    return frames


def parse_log_evidence(log_text: str) -> dict:
    scene_loads = []
    for m in re.finditer(r"LoadScene\((\d+) '([^']+)', mode=Single\).*?\[frame (\d+)\]", log_text):
        scene_loads.append((int(m.group(3)), int(m.group(1)), m.group(2)))

    contact_shadows = max(
        len(re.findall(r"new GameObject\('VitaContactShadow'\)", log_text)),
        len(re.findall(r"VitaContactShadow attached", log_text)),
    )

    # Count weapon fires from either Play 'clip' or AudioCachedInstance spawn (avoiding double count per clip).
    pistol_plays = len(re.findall(r"Play 'wpn_pistol_fire'", log_text))
    pistol_objs = len(re.findall(r"AddComponent\(AudioCachedInstance\) on 'audio: wpn_pistol_fire'", log_text))
    pistol_fire = max(pistol_plays, pistol_objs)

    shotgun_plays = len(re.findall(r"Play 'enemy_shotgun_fire'", log_text))
    shotgun_objs = len(re.findall(r"AddComponent\(AudioCachedInstance\) on 'audio: enemy_shotgun_fire'", log_text))
    enemy_shotgun_fire = max(shotgun_plays, shotgun_objs)

    wall_plays = len(re.findall(r"Play 'bullet_hit_wall'", log_text))
    wall_objs = len(re.findall(r"AddComponent\(AudioCachedInstance\) on 'audio: bullet_hit_wall'", log_text))
    bullet_hit_wall = max(wall_plays, wall_objs)

    buf_writes = [float(m.group(1)) for m in re.finditer(r"buffer writes (\d+(?:\.\d+)?)", log_text)]
    max_buffer_writes = max(buf_writes) if buf_writes else 0.0

    is_profiled = ("env RADICAL_PROFILE=1" in log_text) or ("I profile  frame " in log_text)
    is_fixed_dt = ("deterministic time (RADICAL_FIXED_DT)" in log_text) or ("env RADICAL_FIXED_DT=" in log_text)
    has_shots = "env RADICAL_RENDER_SHOT=" in log_text

    return {
        "scene_loads": scene_loads,
        "core3": "messages of TowerTop3FlowControlVariant3:" in log_text,
        "core3_overlay": "level33: from the overlay " in log_text,
        "core3_move": all(f"input-script frame {f}: axis joystick1 0 {x}" in log_text
                          for f, x in ((515, 1), (550, -1), (580, 0))),
        "core3_shot": all(f"input-script frame {f}: button joystick1 5 down" in log_text
                          for f in (535, 566)),
        "core3_pacing_override": bool(re.search(r"\benv SUPERHOT_VITA_(?:FIXED|MAX)_DT=", log_text)),
        "ragdolls": log_text.count("AddComponent(GlassBreaker) on 'Hips'"),
        "contact_shadows": contact_shadows,
        "wpn_pistol_fire": pistol_fire,
        "enemy_shotgun_fire": enemy_shotgun_fire,
        "bullet_hit_wall": bullet_hit_wall,
        "max_buffer_writes": max_buffer_writes,
        "is_profiled": is_profiled,
        "is_fixed_dt": is_fixed_dt,
        "has_shots": has_shots,
    }


def detect_scene(evidence: dict) -> str:
    names = [name for _, _, name in evidence["scene_loads"]]
    if "TowerTop3" in names and evidence["core3_overlay"] and evidence["core3"]:
        return "core3"
    if "hallOfFame" in names:
        return "hallOfFame"
    if "CageFight" in names:
        return "CageFight"
    for n in reversed(names):
        if n not in ("PCFirst", "SHMenu"):
            return n
    return "generic"


def default_window_for(frames: dict[int, dict], evidence: dict, scene: str) -> tuple[int, int]:
    max_f = max(frames)
    if scene == "core3":
        return 505, 644
    if scene == "hallOfFame":
        # Default to the active combat stretch of the first hallOfFame attempt
        # (starting 40 frames after scene load or at f420 if long enough, stopping
        # before any second LoadScene reload).
        hof_loads = [f for f, _, name in evidence["scene_loads"] if name == "hallOfFame"]
        if hof_loads:
            first_load = hof_loads[0]
            next_loads = [f for f, _, _ in evidence["scene_loads"] if f > first_load]
            end_cap = (next_loads[0] - 5) if next_loads else max_f
            start = max(first_load + 60, 420) if end_cap >= 450 else (first_load + 40)
            end = min(end_cap, 595) if (end_cap >= 595 and start == 420) else end_cap
            if end - start + 1 >= 30:
                return start, end
    # Generic fallback: exclude initial 120 boot/load frames.
    start = min(120, max(0, max_f - 30))
    return start, max_f


def check_combat_validity(scene: str, evidence: dict) -> list[str]:
    failures = []
    if scene == "core3":
        loads = evidence["scene_loads"]
        core = [f for f, index, name in loads if index == 33 and name == "TowerTop3"]
        if len(core) != 1 or not 95 <= core[0] <= 110 or any(f > core[0] for f, _, _ in loads):
            failures.append("expected one Core load near frame 102 without a restart")
        if not evidence["core3_overlay"] or not evidence["core3"]:
            failures.append("missing Core stage 3 overlay or flow controller")
        if not evidence["core3_move"] or not evidence["core3_shot"]:
            failures.append("missing scripted movement or fire")
        if evidence["ragdolls"] < 2:
            failures.append("missing the two opening casualties")
    if scene == "hallOfFame":
        if evidence["contact_shadows"] < 5:
            failures.append(f"VitaContactShadow={evidence['contact_shadows']} < 5 (enemies did not engage)")
        if evidence["wpn_pistol_fire"] < 5 and evidence["enemy_shotgun_fire"] < 2:
            failures.append(
                f"wpn_pistol_fire={evidence['wpn_pistol_fire']} (< 5) and "
                f"enemy_shotgun_fire={evidence['enemy_shotgun_fire']} (< 2) (no real gunfight)"
            )
        if evidence["bullet_hit_wall"] < 5:
            failures.append(f"bullet_hit_wall={evidence['bullet_hit_wall']} < 5 (insufficient live projectiles)")
        if evidence["max_buffer_writes"] < 6.0:
            failures.append(f"max buffer writes={evidence['max_buffer_writes']:.1f} < 6.0 (no dynamic combat activity)")
    return failures


def compute_metrics(frames: dict[int, dict], first: int, last: int) -> dict:
    rows = []
    for f in range(first, last + 1):
        if f not in frames:
            raise ValueError(f"missing frame {f} in window {first}-{last}")
        rows.append(frames[f])

    n = len(rows)
    cpu_vals = sorted(r["cpu_ms"] for r in rows)
    gpu_vals = sorted(r["gpu_wait_ms"] for r in rows)
    draw_vals = sorted(r["device_draws"] for r in rows)
    frame_times = [r["frame_ms"] for r in rows]

    over_budget = sum(1 for r in rows if r["cpu_ms"] > FRAME_BUDGET_MS)
    over_budget_pct = 100.0 * over_budget / n

    has_disp = any(r["has_disp"] for r in rows)
    disp_missed = sum(r["disp_missed"] for r in rows)
    disp_flips = sum(r["disp_flips"] for r in rows)
    twenty_fps_frames = sum(1 for r in rows if r["disp_max_ms"] >= TWENTY_FPS_HOLD_MS)
    twenty_fps_pct = 100.0 * twenty_fps_frames / n

    # Worst 1.0s FPS:
    # 1) Worst 30-consecutive-frame window (1.0s at 30 Hz)
    win_len = min(30, n)
    worst_30_start = max(range(n - win_len + 1), key=lambda i: math.fsum(frame_times[i:i + win_len]))
    worst_30_ms = math.fsum(frame_times[worst_30_start:worst_30_start + win_len])
    worst_1s_fps = (1000.0 * win_len / worst_30_ms) if worst_30_ms > 0 else 0.0

    # 2) Worst wall-clock 1000 ms sliding window (handles slow stretches with <30 frames/sec)
    worst_wall_fps = worst_1s_fps
    j = 0
    acc = 0.0
    for i in range(n):
        while j < n and acc < 1000.0:
            acc += frame_times[j]
            j += 1
        if acc >= 1000.0:
            fps_w = 1000.0 * (j - i) / acc
            if fps_w < worst_wall_fps:
                worst_wall_fps = fps_w
        acc -= frame_times[i]

    max_cpu_row = max(rows, key=lambda r: r["cpu_ms"])
    return {
        "window": [first, last],
        "frame_count": n,
        "cpu_ms_p50": round(percentile(cpu_vals, 50), 2),
        "cpu_ms_p90": round(percentile(cpu_vals, 90), 2),
        "cpu_ms_p95": round(percentile(cpu_vals, 95), 2),
        "cpu_ms_max": round(max_cpu_row["cpu_ms"], 2),
        "cpu_ms_max_frame": max_cpu_row["frame"],
        "cpu_over_33_33_count": over_budget,
        "cpu_over_33_33_pct": round(over_budget_pct, 2),
        "gpu_wait_ms_p50": round(percentile(gpu_vals, 50), 2),
        "gpu_wait_ms_p95": round(percentile(gpu_vals, 95), 2),
        "has_disp": has_disp,
        "disp_flips": disp_flips,
        "disp_missed": disp_missed,
        "disp_ge_50ms_count": twenty_fps_frames,
        "disp_ge_50ms_pct": round(twenty_fps_pct, 2),
        "worst_1s_fps": round(min(worst_1s_fps, worst_wall_fps), 2),
        "worst_30f_fps": round(worst_1s_fps, 2),
        "worst_30f_range": [first + worst_30_start, first + worst_30_start + win_len - 1],
        "device_draws_p50": int(round(percentile(draw_vals, 50))),
        "device_draws_p95": int(round(percentile(draw_vals, 95))),
        "device_draws_max": int(draw_vals[-1]) if draw_vals else 0,
    }


def core_strafe_metrics(frames: dict[int, dict]) -> dict:
    """Measure frames that ran physics separately from the total simulation workload."""
    first, last = CORE_STRAFE
    rows = [frames[f] for f in range(first, last + 1)]
    if any(r["fixed_steps"] is None for r in rows):
        raise ValueError("Core stage 3 needs fixed_steps in frames.tsv")
    step_cpu = sorted(r["cpu_ms"] for r in rows if r["fixed_steps"])
    duration = math.fsum(r["frame_ms"] for r in rows)
    if not math.isfinite(duration) or duration <= 0:
        raise ValueError("invalid Core stage 3 movement duration")
    return {
        "window": [first, last],
        "fps": round(1000 * len(rows) / duration, 2),
        "disp_missed": sum(r["disp_missed"] for r in rows),
        "fixed_steps": sum(r["fixed_steps"] for r in rows),
        "step_frames": len(step_cpu),
        "step_frame_cpu_ms_p50": round(percentile(step_cpu, 50), 2) if step_cpu else None,
        "step_frame_cpu_ms_p95": round(percentile(step_cpu, 95), 2) if step_cpu else None,
    }


def resolve_inputs(target: Path) -> tuple[Path, Path]:
    if target.is_dir():
        frames_path = target / "frames.tsv"
        if not frames_path.is_file() and (target / "run" / "frames.tsv").is_file():
            frames_path = target / "run" / "frames.tsv"
    else:
        frames_path = target
    log_path = frames_path.with_name("radical.log")
    if not frames_path.is_file():
        raise FileNotFoundError(f"missing {frames_path}")
    if not log_path.is_file():
        raise FileNotFoundError(f"missing adjacent {log_path}")
    return frames_path, log_path


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("target", type=Path, help="Vita/PC run directory or frames.tsv path")
    ap.add_argument("--scene", default="auto", choices=("auto", "hallOfFame", "CageFight", "core3", "generic"))
    ap.add_argument("--window", type=parse_window, metavar="FIRST-LAST", help="inclusive frame range")
    ap.add_argument("--no-combat-check", action="store_true", help="skip combat-validity assertions")
    ap.add_argument("--allow-profiled", action="store_true", help="allow profiled/fixed-dt/screenshot runs")
    ap.add_argument("--max-cpu-p95", type=float, default=None, help="fail if cpu_ms p95 exceeds this ms limit")
    ap.add_argument("--max-over-budget-pct", type=float, default=None, help="fail if %% cpu_ms > 33.33 ms exceeds limit")
    ap.add_argument("--max-missed", type=int, default=None, help="fail if disp_missed exceeds N")
    ap.add_argument("--json", action="store_true", help="emit JSON report")
    args = ap.parse_args(argv)

    try:
        frames_path, log_path = resolve_inputs(args.target)
        frames = load_frames_tsv(frames_path)
        log_text = log_path.read_text(encoding="utf-8", errors="replace")
        run_file = log_path.with_name("run.txt")
        if run_file.is_file():
            log_text += "\n" + run_file.read_text(encoding="utf-8", errors="replace")
        evidence = parse_log_evidence(log_text)
        scene = detect_scene(evidence) if args.scene == "auto" else args.scene
        first, last = args.window if args.window else default_window_for(frames, evidence, scene)
        metrics = compute_metrics(frames, first, last)
        if scene == "core3" and first <= CORE_STRAFE[0] and last >= CORE_STRAFE[1]:
            metrics["strafe"] = core_strafe_metrics(frames)
    except (OSError, ValueError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2

    failures = []
    if not args.allow_profiled:
        if evidence["is_profiled"]:
            failures.append("run had RADICAL_PROFILE=1 enabled (unprofiled run required for real timings)")
        if evidence["is_fixed_dt"]:
            failures.append("run had RADICAL_FIXED_DT enabled (real-time run required)")
        if evidence["has_shots"]:
            failures.append("run had RADICAL_RENDER_SHOT enabled (readbacks invalidate timings)")

    if scene == "core3" and not args.no_combat_check:
        if "strafe" not in metrics:
            failures.append("Core stage 3 window must include the movement burst at 515-580")
        elif not metrics["strafe"]["step_frames"]:
            failures.append("no physics steps during Core stage 3 movement")
        if evidence["core3_pacing_override"] and not args.allow_profiled:
            failures.append("Core stage 3 needs default physics timing (use --allow-profiled for diagnostics)")
        if not metrics["has_disp"] or metrics["disp_flips"] <= 0:
            failures.append("Core stage 3 requires Vita display counters")
        if args.max_missed is None:
            args.max_missed = 0

    if not args.no_combat_check:
        failures.extend(check_combat_validity(scene, evidence))

    if args.max_cpu_p95 is not None and metrics["cpu_ms_p95"] > args.max_cpu_p95:
        failures.append(f"cpu_ms p95={metrics['cpu_ms_p95']:.2f} ms > limit {args.max_cpu_p95:.2f} ms")
    if args.max_over_budget_pct is not None and metrics["cpu_over_33_33_pct"] > args.max_over_budget_pct:
        failures.append(f"% cpu_ms > 33.33 ms = {metrics['cpu_over_33_33_pct']:.2f}% > limit {args.max_over_budget_pct:.2f}%")
    if args.max_missed is not None and metrics["disp_missed"] > args.max_missed:
        failures.append(f"disp_missed={metrics['disp_missed']} > limit {args.max_missed}")

    report = {
        "scene": scene,
        "frames_tsv": str(frames_path),
        "combat_evidence": {
            "core3": evidence["core3"],
            "ragdolls": evidence["ragdolls"],
            "VitaContactShadow": evidence["contact_shadows"],
            "wpn_pistol_fire": evidence["wpn_pistol_fire"],
            "enemy_shotgun_fire": evidence["enemy_shotgun_fire"],
            "bullet_hit_wall": evidence["bullet_hit_wall"],
            "max_buffer_writes": evidence["max_buffer_writes"],
        },
        "metrics": metrics,
        "passed": len(failures) == 0,
        "failures": failures,
    }

    if args.json:
        print(json.dumps(report, indent=2))
    else:
        print(f"Scene: {scene}  Window: f{first}-f{last} ({metrics['frame_count']} frames)")
        if "strafe" in metrics:
            burst = metrics["strafe"]
            print(
                f"Core strafe: f{CORE_STRAFE[0]}-f{CORE_STRAFE[1]}  {burst['fps']:.2f} FPS  "
                f"disp_missed={burst['disp_missed']}  {burst['fixed_steps']} steps in {burst['step_frames']} frames  "
                f"step-frame CPU ms p50={burst['step_frame_cpu_ms_p50']} p95={burst['step_frame_cpu_ms_p95']}"
            )
        print(
            f"Combat evidence: VitaContactShadow={evidence['contact_shadows']}  "
            f"wpn_pistol_fire={evidence['wpn_pistol_fire']}  "
            f"enemy_shotgun_fire={evidence['enemy_shotgun_fire']}  "
            f"bullet_hit_wall={evidence['bullet_hit_wall']}  "
            f"buffer_writes={evidence['max_buffer_writes']:.1f}"
        )
        print(
            f"CPU headroom: cpu_ms p50={metrics['cpu_ms_p50']:.2f}  p90={metrics['cpu_ms_p90']:.2f}  "
            f"p95={metrics['cpu_ms_p95']:.2f}  max={metrics['cpu_ms_max']:.2f} (f{metrics['cpu_ms_max_frame']})  "
            f">33.33ms={metrics['cpu_over_33_33_pct']:.1f}% ({metrics['cpu_over_33_33_count']}/{metrics['frame_count']})"
        )
        print(
            f"GPU/Draws:    gpu_wait_ms p50={metrics['gpu_wait_ms_p50']:.2f}  p95={metrics['gpu_wait_ms_p95']:.2f}  "
            f"device_draws p50={metrics['device_draws_p50']}  p95={metrics['device_draws_p95']}  max={metrics['device_draws_max']}"
        )
        print(
            f"Display:      disp_missed={metrics['disp_missed']}  "
            f"disp_max_ms>=50ms={metrics['disp_ge_50ms_pct']:.1f}% ({metrics['disp_ge_50ms_count']}/{metrics['frame_count']})  "
            f"worst_1.0s_FPS={metrics['worst_1s_fps']:.2f} (30f f{metrics['worst_30f_range'][0]}-f{metrics['worst_30f_range'][1]}: {metrics['worst_30f_fps']:.2f})"
        )
        if failures:
            for msg in failures:
                print(f"FAIL: {msg}")
        else:
            print("PASS")

    return 0 if not failures else 1


if __name__ == "__main__":
    raise SystemExit(main())
