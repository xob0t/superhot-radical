# SUPERHOT on Radical

An experimental port for [Radical](https://github.com/xob0t/radical). It compiles the managed code from your own PC installation with dn2cpp and loads the original Unity 2020.3.24f1 data. Targets Windows x64 and PS Vita (`SPHT00001`). This repository contains no game or Unity binaries.

**Status** —
- **Windows x64**: With Radical [#841](https://github.com/xob0t/radical/pull/841)–[#846](https://github.com/xob0t/radical/pull/846) (`a1dd691e`), the scripted routes pass menu input, first-room walk, [first-room navigation](docs/boot.md#first-room-navigation) (`0.0688` max agent error, ≤ 0.30), first-level completion and replay handover, second-level pickup, menu return and byte-identical Unity save round-trip (7/7 files), fresh second-level completion and corridor walk (`0.000184` max error), third-room walk (`0.000184`), automatic restart (exact `f4091`, `0.000467`), third-level completion and replay handover into level four (`CezarySurrenderOrDie_Van_P`, `f6093`), and all 32 direct scene startups (64-frame mean RGB MAE `0.1495`, outer 8-px edge MAE `0.0762`, zero managed exceptions, zero functional icall stubs). All 35 Unity 2020 navigation and 3D physics conformance cases pass.
- **PS Vita (`SPHT00001`)**: Boots, stages cleanly in `1.34 GiB` (down from `4.04 GiB` via lossless Cubemap `.resS` compaction and VideoClip tail trimming, [#43](https://github.com/xob0t/superhot-radical/pull/43)) with `512px` lightmaps (`78.8 MiB` peak CDRAM, `0.0 MiB` LPDDR texture spill), ships all `1,831` shader jobs (`app0:cg-jobs.bin`) for resumable on-device first-launch compilation in release builds (or precompiles all `1,831/1,831` GXP shaders locally on PC with `--precompile-shaders` for development, zero runtime cache misses), and runs at **full native `960×544` (`RADICAL_RENDER_SCALE=1.0`)** — **60 FPS in `SHMenu`**, **locked 30 FPS display pacing (`0` missed refreshes, `33.37 ms` max display hold)** across both real-time combat pacing gates (`--first-room` combat + replay handoff + playback and `--subway --require-30` multi-kill attempts; [combat pacing below](#vita-combat-pacing)), and **30 FPS median pacing across all seven heaviest gameplay scenes** (`barAlpha`, `CezaryDesperadosBar_P`, `TrainFight`, `PowerPlant3`, `wareHouse3`, `TheBridge2`, `TirAlley`) with SGX543 HSR-enabled FP16 shaders (crystal highlights, tonal concrete/ambient shading, procedural skybox, glass/emissive polish, grounded enemy contact shadows, and smooth optical vignette), direct-to-backbuffer on-chip overlays (`0.000 ms` steady-state post-FX), and distance-adaptive bullet/trail visibility ([#42](https://github.com/xob0t/superhot-radical/pull/42)–[#54](https://github.com/xob0t/superhot-radical/pull/54), [#69](https://github.com/xob0t/superhot-radical/pull/69) + Radical [#851](https://github.com/xob0t/radical/pull/851), [#853](https://github.com/xob0t/radical/pull/853), [#856](https://github.com/xob0t/radical/pull/856), [#857](https://github.com/xob0t/radical/pull/857), [#859](https://github.com/xob0t/radical/pull/859)–[#862](https://github.com/xob0t/radical/pull/862), [#865](https://github.com/xob0t/radical/pull/865)–[#867](https://github.com/xob0t/radical/pull/867), [#890](https://github.com/xob0t/radical/pull/890)). See the [PS Vita hardware benchmark](#ps-vita-hardware-benchmark) below and [the startup checks and results](docs/boot.md).

## Build on Windows

Use the original SUPERHOT, Steam build 27089675. The game pack pins the executable, Unity player library, startup metadata and managed assemblies. A different build will fail verification.

Use [Radical main](https://github.com/xob0t/radical) for both the compiler and the runtime. Rebuild the package with `python -I port.py build` after updating this checkout. The Windows build uses dn2cpp's Mono arithmetic mode to match the original player's timer comparisons. Older packages can run an extra frame at full speed when the third level starts. See [the timing comparison](docs/boot.md#mono-arithmetic).

1. In a sibling Radical checkout, enable **both 3D physics and navigation**. The default build can load the room without supporting player movement or enemy navigation.

   ```powershell
   cmake -G Ninja -B build -DRADICAL_PHYSICS3D=ON -DRADICAL_NAVMESH=ON
   cmake --build build
   ```

   Use MinGW-w64, Python with UnityPy, .NET Framework's C# compiler, and the .NET 11 SDK and pinned [dn2cpp checkout](https://github.com/xob0t/radical/blob/main/docs/aot-runtime.md#setup-dn2cpp-external-checkout) described by Radical. Set `RADICAL_ROOT` for a different checkout.
2. Set `SUPERHOT_GAME` to the folder containing `SH_Data` if the game is outside Steam's default library. The commands also accept `--game <folder>`.
3. From this checkout run

```powershell
python -I port.py build
python -I -m unittest discover -s tests -v
python -I port.py run --frames 120
```

The build downloads Mono.Cecil 0.10.0-beta6 from NuGet into `work/` on first use and checks its DLL hash. It generates schemas for both the game and its built-in resources. Radical verifies the game, copies the assemblies, applies the port passes, links the dependency closure and produces `work/recovered-build/x64-dn2cpp/GameAssembly.dll`. No Unity editor or downgrade is needed.

Both launch modes check the installed build, pack digest and offline DLL. For a manual Windows session, use `python -I port.py play`. This opens Radical with live input, device audio and real-time pacing. Close the window to quit or set a positive `--frames` limit. Manual saves stay in `work/desktop/sandbox/` across runs. This mode clears inherited Radical test switches.

For automated runs, `python -I port.py run --frames 120` starts Radical hidden with a fixed clock and silent audio. The terminal clock displays noon during these runs so a minute rollover cannot change the replay. Interactive play uses local time. Inspect `work/run/radical.log`, `work/run/icall-report.txt` and `work/run/frames.tsv`. Test saves use `work/sandbox/`. To read a frame back, set `RADICAL_RENDER_SHOT` to a comma-separated list of frame numbers before launching.

To check the first menu interaction, set `SUPERHOT_GAME` and run `python -I tools/check_input.py capture "$env:SUPERHOT_GAME"`. The [input check](docs/boot.md#visible-menu) compares two fresh runs and saves frames from before and after the key press.

## Check gameplay on Windows

Set `SUPERHOT_GAME` and use the engine build above. Each check starts with a fresh sandbox and enters the first room through the opening chat. The resume check then starts a second process with a copy of that test save.

| Check | Command |
|---|---|
| [Walk and stop](docs/boot.md#first-room-movement) | `python -I tools/check_intro.py --game "$env:SUPERHOT_GAME" --walk --require-clean` |
| [Track two moving agents](docs/boot.md#first-room-navigation) | `python -I tools/check_intro.py --game "$env:SUPERHOT_GAME" --navigation --require-clean` |
| [Restart the room](docs/boot.md#first-room-restart) | `python -I tools/check_intro.py --game "$env:SUPERHOT_GAME" --restart --require-clean` |
| [Finish the first level and enter the second](docs/boot.md#first-level-completion) | `python -I tools/check_intro.py --game "$env:SUPERHOT_GAME" --advance --require-clean` |
| [Check the second-level pickup and movement](docs/boot.md#second-level-interaction) | `python -I tools/check_intro.py --game "$env:SUPERHOT_GAME" --alley --require-clean` |
| [Follow the opening through the automatic second-room restart](docs/boot.md#continuous-second-room-restart) | `python -I tools/check_continuous.py --game "$env:SUPERHOT_GAME"` |
| [Exit to the menu and continue again](docs/boot.md#return-to-the-menu) | `python -I tools/check_menu_return.py --game "$env:SUPERHOT_GAME"` |
| [Check resumed movement and four agent paths](docs/boot.md#resumed-alley-navigation) | `python -I tools/check_resume.py --game "$env:SUPERHOT_GAME" --navigation` |
| [Resume, finish the second level and enter the third](docs/boot.md#resume-and-complete-the-second-level) | `python -I tools/check_resume.py --game "$env:SUPERHOT_GAME"` |

Use the [offline progress check](docs/boot.md#offline-progress) to compare a first clear and menu return with Unity's saved profiles.

The [corridor check](docs/boot.md#third-room-floor-and-movement) requires a Radical build with static triangle mesh collision. Add `--corridor` to the resume command to check the floor and movement in the third room.

To check a fresh launch from an existing second clear, run [the third-room reload check](docs/boot.md#third-room-reload) with a successful resume capture from this checkout.

```powershell
python -I tools/check_third.py --game "$env:SUPERHOT_GAME" --from-resume work/resume-<id>
```

Add `--restart` to keep walking and check the automatic restart against Unity.
This requires [Radical #783](https://github.com/xob0t/radical/pull/783) or later.

To [check scene startup](docs/boot.md#direct-scene-startup) independently of story progression,
install Pillow and run `python -I tools/check_scenes.py --game "$env:SUPERHOT_GAME"`.
Use `--scenes 11 15 18` to test specific build indices. Add
`--reference work/scene-reference` to compare the two frames per scene with your
[private Unity captures](docs/boot.md#comparing-scene-frames).

## Optional audio memory test

The game requests audio data for most menu clips at startup. To reduce resident audio, keep compressed clips encoded and stream large clips from the original bank. Set `SUPERHOT_GAME` to the installation folder and use Python 3.11 or newer with UnityPy.

```powershell
python -I tools/stream_audio.py
$env:RADICAL_DATA_OVERLAY = (Resolve-Path work/audio-overlay).Path
$env:RADICAL_AUDIO_KEEP_COMPRESSED = '1'
$env:RADICAL_FIXED_DISPLAY = '960x544'
python -I port.py run --frames 3150
```

The tool verifies the two input files and the output against the pinned build. It changes 36 load flags in a private copy of `resources.assets` under `work/`. The installation and external audio bank stay unchanged. Keep the generated file private. Unset the three environment variables to restore the regular run. The paired input checker starts with its own clean environment.

In a 3,150-frame Windows test with Return at frame 3,000, the mixer reported 166.36 MiB of audio at exit with default settings and 20.59 MiB with the overlay and compression. State records matched on every frame. Both runs started 37 voices with no underruns. The largest sample difference in separate 48 kHz stereo WAV captures was 0.000032 on a scale of 1. On PS Vita, `scripts/vita/stage_data.py` enables this verified streaming overlay by default (`24 kHz`, `16` real voices, `750 ms` buffer, `~21 MiB` resident) and passes all real-time combat pacing gates.

## PS Vita hardware benchmark

Measured on real PS Vita hardware at **full native `960×544`** (`RADICAL_RENDER_SCALE=1.0`, `RADICAL_SKIN_POSE_EPS=0.002`, `SUPERHOT_VITA_DIRECT_BB=1`, `SUPERHOT_VITA_SHADOWS=0`, dynamic `vSyncCount=1` in menus / `2` in 3D gameplay, SGX543 HSR-enabled single-pass FP16 shaders, QEM static mesh decimation removing 3.94M triangles across 55 files, and 1.34 GiB compacted `SH_Data`):

| Scene (Native `960×544`) | Real Vita `frame_ms` (p50 / p95) | Real FPS (p50) | Uncapped (`VSYNC=1`) | SGX543 GPU p50 | Kernel Free (User / CDRAM) | Shader Misses |
|---|---:|---:|---:|---:|---:|---:|
| **`SHMenu`** | `16.67 / 18.80 ms` (p99) | **60.00 FPS** | — | — | `217 / 42 MiB` | 0 |
| **Scene 3** (`CezaryAddictIntro_P`) | `33.36 / 33.46 ms` | **29.98 FPS** | **44.66 FPS** (`22.39 ms` p50) | `15.07 ms` (`postfx 0.000 ms`) | `137 / 26 MiB` | 0 |
| **Scene 4** (`CezaryDarkAlley_P`) | `33.36 / 33.58 ms` | **29.98 FPS** | — | — | `165 / 26 MiB` | 0 |
| **Scene 5** (`madCorridor`) | `33.37 / 33.49 ms` | **29.97 FPS** | — | — | `181 / 26 MiB` | 0 |
| **Scene 33** (`TowerTop3`, heaviest skin) | `33.36 / 33.46 ms` (`max 33.6 ms`) | **29.98 FPS** | — | — | `141 / 26 MiB` | 0 |
| **Scene 37** (`wareHouse3`, heaviest tris) | `33.36 / 33.56 ms` | **29.98 FPS** | **35.26 FPS** (`28.36 ms` p50) | `21.02 ms` (`postfx 0.000 ms`) | `97 / 10 MiB` | 0 |

All runs completed with `0` depth-keep GXM scenes (100% on-chip TBDR depth), `0.0 MiB` LPDDR texture spill, and `0` runtime shader compilations (`libshacccg.suprx` not loaded).

#### Heaviest gameplay levels (`960×544`, `RADICAL_RENDER_SCALE=1.0`, `512px` lightmaps)

Measured in a continuous 7-scene console sweep with visual polish enabled (crystal highlights, concrete tone/ambient shading, procedural skybox, glass/emissive shaders, grounded enemy contact shadows, and smooth optical vignette; peak CDRAM `78.8 MiB`, `0.0 MiB` LPDDR tex spill):

| Heavy Level (`960×544`) | Real Vita `frame_ms` (p50 / p90) | Missed Refreshes |
|---|---:|---:|
| **`barAlpha`** | `16.7 / 33.4 ms` | `0` |
| **`CezaryDesperadosBar_P`** | `33.3 / 33.5 ms` | `0` |
| **`wareHouse3`** | `33.4 / 33.7 ms` (`gpu p90 21.9 ms`) | `0` |
| **`TirAlley`** | `16.7 / 33.4 ms` | `0` |
| **`TheBridge2`** | `33.4 / 35.1 ms` | `19` (down from `83`, `-77%`) |
| **`TrainFight`** | `26.6 / 38.6 ms` | — |
| **`PowerPlant3`** | `33.4 / 43.9 ms` | `51` (down from `132`, `-61%`) |

### Vita combat pacing

The tables above describe typical frame times. A subway playtest on the build from #60 dropped to **18.73 FPS over nine frames** during two consecutive enemy deaths. With incremental 3D physics structural/joint sync, NEON/direct-write animation evaluation, cloned material pass-cache reuse, Vita temporary RT retention, staggered replay mimic/timeline preparation, reduced-rate enemy Animator stepping, ragdoll core-bone `GlassBreaker` filtering, and collision audio burst throttling, both real-time combat pacing gates pass on real PS Vita hardware at full native `960×544` (`RADICAL_RENDER_SCALE=1.0`, unprofiled, `RADICAL_AUDIO=device-silent`):

- **`--first-room` (3 enemy deaths, SUPER/HOT handoff, full replay):** `180–540` max `60.58 ms`, worst 9 `25.74 FPS`, worst 30 `28.56 FPS`; `600–929` max `33.57 ms`, worst 9 `29.95 FPS`, worst 30 `29.96 FPS`; `180–929` max `70.73 ms`, worst 9 `25.74 FPS`, worst 30 `28.56 FPS` — **`0` missed refreshes, `33.37 ms` longest hold** across all three windows (`750` flips).
- **`--subway --require-30` (3 attempts, `[2, 0, 0]` enemy death markers):** `220–412` (2 deaths) max `48.44 ms`, worst 9 `28.53 FPS`, worst 30 `29.52 FPS`; `630–793` max `38.73 ms`, worst 9 `29.12 FPS`, worst 30 `29.59 FPS`; `1040–1193` max `36.50 ms`, worst 9 `29.63 FPS`, worst 30 `29.78 FPS` — **`0` missed refreshes, `33.37 ms` longest hold** across all three attempts (`511` flips).

Compare real-time runs with the same render scale and device clocks. Keep profiling off for timing comparisons.

Use a test-controls VPK and Radical's locked console runner with a sandbox save, screen off, 1,250 frames, `--env RADICAL_AUDIO=device-silent`, `--calls scripts/vita/subway-calls.txt` and `--input scripts/vita/subway-input.txt` (pass absolute paths from this port). The three attempts load scene 8 and use controller movement and attacks. There is no invulnerability or scripted damage. Restore the player VPK after the test.

```sh
python -I tools/check_vita_pacing.py <run>/frames.tsv --subway --require-30
python -I tools/check_vita_pacing.py <playtest>/frames.tsv --window 1300-2916 --window 2940-3599
```

The first command reads the adjacent `radical.log`. It measures each attempt from the start of movement until the save and scene transition. At least one attempt must record two enemy deaths. The marker counts establish coverage per attempt, without identifying the exact frames of the deaths. Repeat real-time runs because enemies can miss the player or die at different times. The second command illustrates selecting inclusive gameplay ranges from a manual capture. Use its own scene boundaries.

The check reports the worst single frame and the slowest rolling nine and thirty frames. The default limits (100 ms, 24 FPS and 27 FPS respectively) catch major stalls. Add `--require-30` to check the Vita display queue as well. Every measured window needs actual flips, zero missed refreshes and a maximum hold of two refresh intervals (33.37 ms, with a 34 ms cutoff). CPU submission times can vary even when the display queue stays on time. Keep screenshots, profiling and fixed timesteps off during timing runs. Exit codes are 0 for within budget, 1 for a timing failure and 2 for insufficient evidence.

### Vita replay regression

After a Windows build, run `python -I tools/check_vita_replay.py` with Pillow installed. The hidden offline run enables the Vita pad and effects, loads scene 3 on frame 60 and uses only controller inputs to win the room. It checks the live enemy, fall and settled body against five 960×544 readbacks, and requires three enemy deaths, playback and a clean 930-frame report. The captures stay under `work/`. Use `--check <capture>` to inspect an existing run.

For a visual check on a test-controls Vita, use the locked runner with `scripts/vita/replay-calls.txt`, `scripts/vita/replay-input.txt`, 930 frames, `RADICAL_FIXED_DT=30` and `RADICAL_RENDER_SHOT=505,785,795,805,815,825,835`. Run `python -I tools/check_vita_replay.py --vita <console-output-directory>` to check the native readbacks. The right-hand enemy should fall and stay visible while the second enemy falls. The check also samples the wall above and inside the U in SUPER and the H in HOT. A brightness jump there catches opaque glyph padding, and an adjacent white stroke confirms the text was drawn. These fixed-step captures test playback only. Measure frame pacing in a separate real-time run.

For first-room pacing, repeat the same 930-frame Vita input and calls with real time, no screenshots and no profiling. Run `python -I tools/check_vita_pacing.py <run>/frames.tsv --first-room`. It requires three deaths, playback and clean completion. It checks combat (180–540), playback (600–929) and the whole interval from the first movement through the replay (180–929), including setup. All three ranges require zero missed refreshes and no display hold longer than 34 ms.

For real-combat CPU-headroom validation (for example `hallOfFame` with `scripts/vita/hof-combat-input.txt`), run:

```powershell
python -I scripts/vita/check_perf.py <run_dir_or_frames_tsv> --scene auto
```

`check_perf.py` rejects idle/non-combat captures via combat-validity markers (`VitaContactShadow`, gunfire, bullet wall hits, and active buffer writes) and reports `cpu_ms` (`work_ms - gpu_wait_ms`), `gpu_wait_ms`, missed refreshes, worst 1.0s FPS, and `device_draws`.

## Build for PS Vita

Use `scripts/vita/build.py`, which follows the same shader and LiveArea policy as `xob0t/rubinite-radical` and `xob0t/mrb-radical`:

- **Release builds (`--release`, and the default):** exports `app0:cg-jobs.bin` (`--first-launch-shaders`) using the generated Unity 2020.3 schemas (`work/typetrees`), with no Sony shader compiler needed at build time. Install `libshacccg.suprx` in `ur0:data/` or `ur0:data/external/` on the PS Vita and let the shader progress bar finish on first launch (if interrupted, it resumes from its last checkpoint; subsequent launches verify `ready.bin` and never load `libshacccg.suprx`). `--release` rejects `--precompile-shaders`, `--vita-shader-cache`, `--no-shaders`, `--no-livearea`, and `--vita-test-controls`, and verifies the resulting VPK.
- **Local development builds (`--precompile-shaders`):** precompiles all `1,831` GXP shaders on PC (using local `psp2cgc` when available, else Vita3K) into `app0:shader-cache.bin` for fast iteration without first-launch compilation on the console.
- **LiveArea art (`recovered/livearea.json` + `tools/superhot_livearea.py`):** automatically generated into `work/livearea/` and bundled into the VPK during the `vpk` stage unless `--no-livearea` or an explicit `--vita-livearea` is passed. Use `python -I scripts/vita/build.py --export-livearea [DIR]` to export LiveArea art without building.

```powershell
# Release VPK (on-device first-launch shader preparation via app0:cg-jobs.bin + LiveArea art)
python -I scripts/vita/build.py --release

# Local dev VPK (PC precompiled app0:shader-cache.bin; add --vita-test-controls for automated routes)
python -I scripts/vita/build.py --precompile-shaders
```

To stage compacted game data (`tools/stream_audio.py`, `tools/build_vita_textures.py` `512px` lightmaps, `tools/compact_vita_streams.py`, `tools/decimate_vita_meshes.py`, and `tools/consolidate_vita_static_batches.py` including `SUPERHOT/Phong`) to the Vita host or a console:

```powershell
python -I scripts/vita/stage_data.py [--console <host>]
```

To stop after local ARMv7 C++ code generation without packaging or building a VPK:

```powershell
python -I scripts/vita/build.py --dn2cpp-trim-reflection recover repair link il2cpp
```

This stops after dn2cpp writes C++ locally. Keep all generated files private.

## PS Vita runtime architecture

Managed compatibility helpers live in `recovered/compat/` (`SHCompat`) and their Mono.Cecil IL passes live in `recovered/passes/`:

- **`VitaPostFX`**: Dual-Kawase bloom, DirectBB on-chip overlays (`VitaDirectOverlay`), `SHGUI` dirty-row diffing & idle `UICamera`/`TextCamera` gating, ASCII overlay blackout fix (`CyberspaceFlowControl.IsInAsciiOverlay` / `hallOfFame` `SHGUItempview`), stuck 4:3 CRT kaszeta bezel failsafe, and dynamic `vSyncCount` (60 FPS menus, locked 30 FPS gameplay).
- **`VitaStaticBatch`**: runtime static batch consolidation for concrete, crystal, emissive, and `SUPERHOT/Phong` world geometry, including micro-amplitude `ObjectSinner` props and decorative `ObjectRotator`/`ObjectSinner` swarms (paired with build-time `tools/consolidate_vita_static_batches.py`).
- **`VitaSpawnEffect`**: zero-spike `MaterialPropertyBlock` `_ColorSwap` spawn/disappear waves for enemies, weapons, and sculptures.
- **`VitaPlayback` & `+10800 VitaPiotrFlushDriver`**: staggered replay mimic setup, deferred held-weapon/throwing/melee/Hotswitch hands recording, Loop #1/#2 clean wrap & out-of-range visibility fixes, and static registry cleanup on `SceneManager.sceneUnloaded`.
- **`VitaMenuCompat`**: `SHMenu` `APPvideo` hang fail-safe, `SHGUIprogressbar` NaN/Infinity guard, and Vita-only hiding of unplayable PC menu/settings entries.
- **`VitaScriptOpt`, `VitaShatter`, `VitaSpawn`, `VitaTunnels`**: shader/animator ID caching, pooled/fade audio reliability, voice priorities (`RADICAL_AUDIO_REAL_VOICES=16`), bullet hum dedup/cap & ambient audio caps, debris/body `AnimHDRPhase` despawn & physics budgets, lazy tunnel text loading, `15 Hz` enemy AnimLOD, and grounded directional enemy contact shadows.

## Scope

The [game pack](recovered/game-pack.json) and [managed passes](recovered/passes) adapt copies in the workspace. The local account handles login and storage. Steam, online services, external video export, remote camera streams, native controller plug-ins and native convex decomposition are disabled. In-game replay recording is separate from video export. Input uses the Unity path. Authored collision shapes are preserved.

The [Windows library tests](docs/boot.md#offline-json-and-lua) check both the repaired assemblies and the packaged dn2cpp code. The embedded JSON serializer uses late binding. Lua keeps source execution, bytecode conversion and registered C# calls. Dynamic CLR proxies, external assembly loading, console input, shell commands and process exit are unavailable. Two string helpers use managed operations instead of relying on the Mono string layout.

The [rendering investigation](docs/rendering.md) includes a repeatable asset audit of the first gameplay scene. [Radical #677](https://github.com/xob0t/radical/pull/677) fixes packed vertex dimensions and [#679](https://github.com/xob0t/radical/pull/679) selects the correct submeshes in static batches. The [paired geometry check](docs/rendering.md#windows-geometry-check) shows the room with a private unlit overlay. The original materials now render through [the legacy deferred path in Radical](https://github.com/xob0t/radical/pull/708).

[Radical #678](https://github.com/xob0t/radical/pull/678) adds an optional PhysX backend and [#688](https://github.com/xob0t/radical/pull/688) adds native capsule controllers. The movement and restart checks exercise Unity physics bindings through the player loop. Full PS Vita linking, `SPHT00001` VPK & LiveArea packaging (`tools/superhot_livearea.py`), compact staging (`tools/compact_vita_streams.py`, `tools/build_vita_textures.py`), QEM static mesh decimation (`tools/decimate_vita_meshes.py`), static batch consolidation (`tools/consolidate_vita_static_batches.py`), and combat pacing/perf validation (`tools/check_vita_pacing.py`, `scripts/vita/check_perf.py`) are implemented and verified above; full end-to-end story playthrough and final Vita control polish remain open.
