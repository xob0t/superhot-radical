# Testing and Benchmarks

Reference for automated verification, diagnostics, and measured PS Vita hardware benchmarks. Set `SUPERHOT_GAME` to your Steam (`27089675`) or GOG (`59053193918415346`) install folder (and `RADICAL_ROOT` if Radical is not at `../radical`). Keep all captures and overlays under ignored `work/`.

## Unit and Compatibility Tests

```powershell
python -I -m unittest discover -s tests -v                  # Full suite (passes, staging, shaders, tools, compat)
python -I -m unittest discover -s tests -p test_compat.py -v # Managed + native dn2cpp JSON/Lua/progress checks
```

`test_compat.py` tests repaired assemblies under .NET Framework and compiles a small native Windows host against Radical's public IL2CPP loader to verify JSON serialization, KopiLua source/bytecode/C# interop, and progress registration (skips native portion if `port.py build` has not been run).

## SUPERHOT Combat Replay in Radical's Gate

Keep this checkout beside Radical as `superhot-radical` or set `gate.ports.superhot` in Radical's local config. Radical reads [gate.json](../gate.json) from the selected port commit. Set `SUPERHOT_GAME` to the installed game directory to include SUPERHOT in default runs and integration batches. Without it, `--list` shows how to opt in and `--games superhot` reports the missing setup. Other games can run without this checkout, the game, PhysX or Pillow.

Install the [PC build prerequisites](../README.md#building-from-source), including Pillow. From the Radical checkout, use `--replay 3` to check determinism or `--routes` to compare an engine change.

```powershell
python -I tools/gate/gate.py --games superhot --replay 3
python -I tools/gate/gate.py --games superhot --routes first-room-replay
```

The gate runs `port.py build` against the selected install to create the offline dn2cpp package and Unity 2020 schemas. The port checks the game against its pack and the host checks the DLL against the package manifest.

The first-room route runs 930 frames at 30 Hz on PC with Vita controls and post effects. [check_vita_replay.py](../tools/check_vita_replay.py) runs with `--check` to verify three shots, three enemy deaths, playback and visible bodies and weapons. Each fresh run writes `check.log`. The gate compares every frame's state hash and 11 screenshots. For console performance, see [PS Vita Gates](#ps-vita-gates).

## Windows Gameplay and Visual Checks

Build Radical with `-DRADICAL_PHYSICS3D=ON -DRADICAL_NAVMESH=ON` and run `python -I port.py build` first. Each check launches hidden, muted, fixed-step sandboxes under `work/` and accepts `--check <capture-dir>` (or `compare <control> <pressed>` for `check_input.py`) to re-validate saved evidence.

| Check | Command | What it verifies |
|---|---|---|
| Menu input & audio cue | `python -I tools/check_input.py capture "$env:SUPERHOT_GAME"` | Control vs Return tap at frame 3000; state hash divergence, prompt PNGs, and Enter audio voice |
| First-room entry / walk | `python -I tools/check_intro.py --game "$env:SUPERHOT_GAME" --walk --require-clean` | Chat route into room 1, W movement within `0.01` units of Unity |
| First-room navigation | `python -I tools/check_intro.py --game "$env:SUPERHOT_GAME" --navigation --require-clean` | Walk + mouse input, 2 moving agents (`<= 0.30` units) |
| First-room restart | `python -I tools/check_intro.py --game "$env:SUPERHOT_GAME" --restart --require-clean` | Lateral move, single room reload, spawn reset |
| Level 1 -> Level 2 | `python -I tools/check_intro.py --game "$env:SUPERHOT_GAME" --advance --require-clean` | First clear, automatic replay handover, level 2 start |
| Level 2 pickup | `python -I tools/check_intro.py --game "$env:SUPERHOT_GAME" --alley --require-clean` | Alley movement (`<= 0.01` units) and weapon pickup |
| Continuous L1 -> L2 restart | `python -I tools/check_continuous.py --game "$env:SUPERHOT_GAME"` | Single-process chat, L1 clear, L2 positions & 4 agents (`<= 0.10`), automatic restart |
| Menu return | `python -I tools/check_menu_return.py --game "$env:SUPERHOT_GAME"` | Continue, Escape to menu, Continue again, 9 scaled-clock samples (add `--from-advance work/intro-<id>`) |
| Save round-trip | `python -I tools/check_progress.py work/intro-<id> work/resume-<id>` | Byte-identical SHA-256 across all 7 Unity save files and shutdown writes |
| Resumed L2 navigation | `python -I tools/check_resume.py --game "$env:SUPERHOT_GAME" --navigation` | Fresh-process Continue into alley, 4 agents (`<= 0.10`), `--menu-frame 3001` variant |
| Resumed L2 -> L3 & corridor | `python -I tools/check_resume.py --game "$env:SUPERHOT_GAME" --corridor` | L2 clear, replay handover, `madCorridor` mesh floor & movement (`<= 0.02`; omit `--corridor` for handover only) |
| Level 3 reload / restart / L4 | `python -I tools/check_third.py --game "$env:SUPERHOT_GAME" --from-resume work/resume-<id> [--restart \| --advance]` | Direct L3 Continue, scaled clock parity (`<= 1 us`), `--restart` (frame `4091`), or `--advance` into level 4 (`CezarySurrenderOrDie_Van_P`) |
| Direct scene startup | `python -I tools/check_scenes.py --game "$env:SUPERHOT_GAME" [--scenes 11 15 18]` | Startup & 2 `960×544` frames (395, 599) across scenes 2–33 (requires Pillow; scenes 34–38 need Endless mode setup) |

- **Unity visual comparison:** Pass `--reference work/scene-reference` to `check_scenes.py` with matching private `960×544` Unity captures at `<index>/original-395.png` and `original-599.png` to report RGB MAE, `% > 24`, and outer 8-px edge MAE.
- **Audio streaming memory check:** Generate `work/audio-overlay/` via `python -I tools/stream_audio.py`, then run with `RADICAL_DATA_OVERLAY=(Resolve-Path work/audio-overlay).Path`, `RADICAL_AUDIO_KEEP_COMPRESSED=1`, `RADICAL_FIXED_DISPLAY=960x544` (`166.36 MiB -> 20.59 MiB` resident audio, identical state hashes, max WAV diff `0.000032`). Unset all three vars afterward.
- **Diagnostic tools:**
  - `python -I tools/check_boot.py work/run [--inspect-render] [--require-non-solid]` — verify frame logs, startup callbacks, and optional menu RGB variation.
  - `python -I tools/scene_audit.py --game "$env:SUPERHOT_GAME" [--scene 3]` — read-only JSON inventory of scene renderers, meshes, materials, and cameras (needs `UnityPy`).
  - `python -I tools/check_geometry.py "$env:SUPERHOT_GAME"` — paired scene 3 draw-sample diagnostic against an unlit overlay.
  - `python -I tools/check_poses.py state.tsv bodies.txt [--instance ID] [--frames ...] [--position-limit N] [--angle-limit DEG]` — compare Radical `DETAIL` world transforms against Unity `BODYPOSE` logs.

## PS Vita Gates

Run timing gates unprofiled, real-time (no `RADICAL_FIXED_DT`, no screenshots), with a `--vita-test-controls` VPK and Radical's locked console runner (`--screen off`, sandbox save). Restore the release VPK afterward.

### Core stage 3 combat

The entrance to TowerTop3 is too light to qualify this fight. Use a sandbox save that resumes Core
from the menu and a local pack containing the consolidated scene. Run
`python -I scripts/vita/core3_overlay.py` to generate `work/core3-overlay/level33`.
The script verifies the source against staging.json and exchanges two inactive controller names
in the copy, so the first spawn plays the third timeline. Do not put this fixture in the retail pack.
Only the first life is valid because the names also affect restart selection.

Under the target console's lock, put that single file in the title's test save sandbox under
`core3-overlay/level33` after seeding the save. Use the locked console runner with
`--frames 645 --screen off --input scripts/vita/core3-input.txt --env RADICAL_AUDIO=device-silent`
and `--env RADICAL_DATA_OVERLAY=ux0:data/radical-test/SPHT00001/core3-overlay`. Leave fixed time,
screenshots and profiling off. Clean up the sandbox after the run.

`python -I scripts/vita/check_perf.py <run-directory> --scene core3` checks frames 505 through 644
including the full-speed strafe and shots. The overlay and third controller also select this
check in auto mode. It requires both opening casualties, both strafe directions, both shots,
physics activity and no restart. The default display budget is zero missed refreshes.

Compare the separate 515–580 strafe results before attributing a gain to an optimization.
Check fixed step counts alongside FPS, missed refreshes and CPU time for frames that ran physics.
A shorter fight can produce fewer simulation steps and a better average without reducing the
cost of those frames. Runs overriding `SUPERHOT_VITA_FIXED_DT` or `SUPERHOT_VITA_MAX_DT` are
diagnostics only. Use `--allow-profiled` to inspect them.

For a same-build comparison, set both `SUPERHOT_VITA_CORE_POSES=0` and
`SUPERHOT_VITA_CORE_BONES=0` on the control run. The first switch restores the
usual distant enemy update schedule. The second keeps interpolating fallen
enemies behind the player. Neither switch changes the fixed timestep.

Use `scripts/vita/core3-turn-input.txt` separately on the offline PC build with
the same Core save and overlay, Vita pad and post effects, and a 30 Hz fixed
clock. This route turns back toward the two opening casualties. Compare
frames 570, 580, 590, 600, 609 and 620 with and without the bone change.
Check that both falls continue and smoothing resumes as the player turns.
The turn route is a visual check and does not qualify for the timing gate.

### Replay Regression (`tools/check_vita_replay.py`)

```powershell
# Hidden PC check with Vita pad/post-FX (scene 3, 930 frames, 3 deaths + playback + 11 readbacks)
python -I tools/check_vita_replay.py [--check <capture-dir>]

# Native PS Vita capture validation (use scripts/vita/replay-calls.txt, replay-input.txt,
# 930 frames, RADICAL_FIXED_DT=30, RADICAL_RENDER_SHOT=505,795,805,815,825,835)
python -I tools/check_vita_replay.py --vita <console-output-dir>
```

Verifies enemy fall/settlement visibility and transparent SUPER/HOT glyph padding (requires Pillow).

### Combat Display Pacing (`tools/check_vita_pacing.py`)

```powershell
# Subway (scene 8, 3 attempts, 1250 frames, RADICAL_AUDIO=device-silent,
# scripts/vita/subway-calls.txt + subway-input.txt)
python -I tools/check_vita_pacing.py <run>/frames.tsv --subway --require-30

# First room (930 frames, real-time, scripts/vita/replay-calls.txt + replay-input.txt)
python -I tools/check_vita_pacing.py <run>/frames.tsv --first-room

# Custom inclusive gameplay windows from a manual capture
python -I tools/check_vita_pacing.py <run>/frames.tsv --window 1300-2916 --window 2940-3599
```

Default limits: `100 ms` max frame, `24 FPS` worst 9 frames, `27 FPS` worst 30 frames. `--require-30` (implied by `--first-room`) additionally enforces actual flips, `0` missed refreshes, and `<= 34 ms` max display hold. Exit codes: `0` pass, `1` timing failure, `2` insufficient evidence.

### Real-Combat CPU Headroom (`scripts/vita/check_perf.py`)

```powershell
python -I scripts/vita/check_perf.py <run_dir_or_frames_tsv> --scene auto
```

Rejects idle/non-combat captures via combat-validity markers (`VitaContactShadow >= 5`, gunfire, `bullet_hit_wall >= 5`, active buffer writes; e.g. `hallOfFame` with `scripts/vita/hof-combat-input.txt`) and reports `cpu_ms` (`work_ms - gpu_wait_ms`), `gpu_wait_ms`, missed refreshes, worst 1.0 s FPS, and `device_draws`.

## PS Vita Hardware Benchmarks

Measured on retail PS Vita hardware at **native `960×544`** (`RADICAL_RENDER_SCALE=1.0`, `RADICAL_SKIN_POSE_EPS=0.002`, `SUPERHOT_VITA_DIRECT_BB=1`, `SUPERHOT_VITA_SHADOWS=0`, dynamic `vSyncCount=1` menu / `2` gameplay, `512px` lightmaps, compacted `1.34 GiB` `SH_Data`, `0` depth-keep GXM scenes, `0.0 MiB` LPDDR texture spill, `0` shader misses):

### Representative Scenes

| Scene (`960×544`) | `frame_ms` (p50 / p95) | FPS (p50) | Uncapped (`VSYNC=1`) | SGX543 GPU p50 | Free RAM (User / CDRAM) |
|---|---:|---:|---:|---:|---:|
| `SHMenu` | `16.67 / 18.80 ms` (p99) | **60.00** | — | — | `217 / 42 MiB` |
| `CezaryAddictIntro_P` (3) | `33.36 / 33.46 ms` | **29.98** | **44.66 FPS** (`22.39 ms`) | `15.07 ms` | `137 / 26 MiB` |
| `CezaryDarkAlley_P` (4) | `33.36 / 33.58 ms` | **29.98** | — | — | `165 / 26 MiB` |
| `madCorridor` (5) | `33.37 / 33.49 ms` | **29.97** | — | — | `181 / 26 MiB` |
| `TowerTop3` (33, heaviest skin) | `33.36 / 33.46 ms` | **29.98** | — | — | `141 / 26 MiB` |
| `wareHouse3` (37, heaviest tris) | `33.36 / 33.56 ms` | **29.98** | **35.26 FPS** (`28.36 ms`) | `21.02 ms` | `97 / 10 MiB` |

### Seven Heaviest Gameplay Levels (continuous console sweep, `78.8 MiB` peak CDRAM)

| Level (`960×544`) | `frame_ms` (p50 / p90) | Missed Refreshes |
|---|---:|---:|
| `barAlpha` | `16.7 / 33.4 ms` | `0` |
| `CezaryDesperadosBar_P` | `33.3 / 33.5 ms` | `0` |
| `wareHouse3` | `33.4 / 33.7 ms` (`gpu p90 21.9 ms`) | `0` |
| `TirAlley` | `16.7 / 33.4 ms` | `0` |
| `TheBridge2` | `33.4 / 35.1 ms` | `19` |
| `TrainFight` | `26.6 / 38.6 ms` | — |
| `PowerPlant3` | `33.4 / 43.9 ms` | `51` |

### Real-Time Combat Pacing Gates (`RADICAL_AUDIO=device-silent`, unprofiled)

- **`--first-room` (3 deaths, SUPER/HOT handoff, replay; `750` flips):** combat (`180–540`) max `60.58 ms`, worst 9 `25.74 FPS`, worst 30 `28.56 FPS`; playback (`600–929`) max `33.57 ms`, worst 9 `29.95 FPS`, worst 30 `29.96 FPS`; full (`180–929`) max `70.73 ms` — **`0` missed refreshes, `33.37 ms` max display hold**.
- **`--subway --require-30` (3 attempts, `[2, 0, 0]` death markers; `511` flips):** attempt 1 (`220–412`, 2 deaths) max `48.44 ms`, worst 9 `28.53 FPS`, worst 30 `29.52 FPS`; attempt 2 (`630–793`) max `38.73 ms`, worst 9 `29.12 FPS`, worst 30 `29.59 FPS`; attempt 3 (`1040–1193`) max `36.50 ms`, worst 9 `29.63 FPS`, worst 30 `29.78 FPS` — **`0` missed refreshes, `33.37 ms` max display hold**.
