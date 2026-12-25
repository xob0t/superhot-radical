# SUPERHOT on Radical

Code-only port of SUPERHOT (Unity `2020.3.24f1`, Steam build `27089675`) for [Radical](https://github.com/xob0t/radical), targeting **Windows x64** and **PS Vita (`SPHT00001`)**. Compiles your own PC install's managed assemblies to C++ via Radical's `dn2cpp` AOT pipeline and loads the original Unity data. No game, Unity, or Sony binaries live in this repository.

## Status

- **Windows x64:** Passes scripted gameplay routes through level 4 (`CezarySurrenderOrDie_Van_P`), byte-identical Unity save round-trip (`7/7` files), all 32 direct scene startups (`0.1495` 64-frame mean RGB MAE vs Unity, `0.0762` outer 8-px edge MAE, zero managed exceptions), and all 35 Unity 2020 navigation/3D physics conformance cases.
- **PS Vita (`SPHT00001`):** Stages in `1.34 GiB` (down from `4.04 GiB`) with `512px` lightmaps (`78.8 MiB` peak CDRAM, `0.0 MiB` LPDDR texture spill, `0` shader misses) and runs at **full native `960×544`** (`RADICAL_RENDER_SCALE=1.0`): **60 FPS** in `SHMenu`, **locked 30 FPS display pacing** (`0` missed refreshes, `33.37 ms` max hold) across both real-time combat pacing gates, and **30 FPS median pacing** across all seven heaviest gameplay scenes. See [docs/testing.md](docs/testing.md#ps-vita-hardware-benchmarks).
- **Open work:** Full end-to-end campaign playthrough verification beyond level 4 and final Vita control polish.

## Setup and Windows Build

Requires a sibling checkout of [xob0t/radical](https://github.com/xob0t/radical) (or `RADICAL_ROOT`), MinGW-w64, Python 3.11+ with `UnityPy` (and `Pillow` for visual checks/LiveArea), .NET Framework `csc`, the .NET 11 SDK, and Radical's pinned [dn2cpp checkout](https://github.com/xob0t/radical/blob/main/docs/aot-runtime.md#setup-dn2cpp-external-checkout). Set `SUPERHOT_GAME` to the folder containing `SH_Data` (or pass `--game <folder>`); Steam's default library path is checked automatically.

1. Build Radical with **both 3D physics and NavMesh enabled**:
   ```powershell
   cmake -G Ninja -B build -DRADICAL_PHYSICS3D=ON -DRADICAL_NAVMESH=ON
   cmake --build build
   ```
2. Build, test, and run SUPERHOT from this checkout:
   ```powershell
   python -I port.py build
   python -I -m unittest discover -s tests -v
   python -I port.py run --frames 120
   ```

`port.py build` fetches SHA-256-verified `Mono.Cecil 0.10.0-beta6` into `work/`, generates Unity `2020.3.24f1`/`2020.3.22f1` type-tree schemas, verifies the pinned Steam build, runs the managed passes, and links `work/recovered-build/x64-dn2cpp/GameAssembly.dll`. Rebuild after pulling changes to passes or compat code.

- **Automated runs (`port.py run --frames N`):** Hidden window, silent audio, fixed timestep (`RADICAL_FIXED_DT=1`), noon terminal clock, saves in `work/sandbox/`, outputs in `work/run/` (`radical.log`, `icall-report.txt`, `frames.tsv`). Set `RADICAL_RENDER_SHOT=f1,f2` for backbuffer readbacks.
- **Interactive play (`port.py play`):** Normal window, device audio, real-time pacing, persistent saves in `work/desktop/sandbox/`, clears inherited `RADICAL_*` test switches.

## PS Vita Build, LiveArea, Trophies, and Deploy

`scripts/vita/build.py` builds `work/recovered-build/armv7-dn2cpp/vpk/radical_vita_game.vpk` (`SPHT00001`):

```powershell
# Release VPK (default): exports app0:cg-jobs.bin (1,831 jobs) + LiveArea art + TROPHY.TRP; verifies VPK
python -I scripts/vita/build.py --release

# Local dev VPK: precompiles GXP shaders on PC (psp2cgc or Vita3K) into app0:shader-cache.bin
# Add --vita-test-controls for automated console/Vita3K routes
python -I scripts/vita/build.py --precompile-shaders

# Export LiveArea art or PS Vita trophies standalone
python -I scripts/vita/build.py --export-livearea
python -I scripts/vita/build.py --export-trophies

# Stop after local ARMv7 C++ generation (no remote VPK build)
python -I scripts/vita/build.py --dn2cpp-trim-reflection recover repair link il2cpp
```

- **Shader policy:** Release VPKs ship `app0:cg-jobs.bin` for resumable on-device first-launch compilation (requires `libshacccg.suprx` in `ur0:data/` or `ur0:data/external/`; subsequent launches verify `ready.bin` and never load `libshacccg.suprx`). `--release` rejects `--precompile-shaders`, `--vita-shader-cache`, `--no-shaders`, `--no-livearea`, `--no-trophies`, and `--vita-test-controls`.
- **LiveArea (`recovered/livearea.json`, `tools/superhot_livearea.py`):** Automatically generated into `work/livearea/` and bundled during `vpk` unless `--no-livearea` or `--vita-livearea DIR` is passed.
- **Native Trophies (`trophies.lock`, `tools/superhot_trophies.py`, [docs/trophies.md](docs/trophies.md)):** Automatically builds `work/trophies/TROPHY.TRP` (`SPHT00001_00`: 1P/7G/5S/12B = 960 pts) and bundles it during `vpk` unless `--no-trophies` or `--vita-trophy` is passed. Requires `NoTrpDrm` on retail PS Vita firmware (local offline use only).
- **Vita3K test run:** `python -I scripts/vita/run.py [--vpk <vpk>] [--out work/vita/emu] [vita_emu.sh options ...]`.

## PS Vita Asset Pipeline

Run these steps once per install update to compact `SH_Data` from `4.04 GiB` to `1.34 GiB` and stage it to `ux0:radical-data/superhot/` (all generated files stay under `work/`, leaving the game install untouched):

```powershell
python -I tools/stream_audio.py                                        # 1. Stream 36 large clips (>1 MiB) -> work/audio-overlay/ (~21 MiB resident)
python -I tools/build_vita_textures.py                                 # 2. DXT/A8 pack (512px lightmaps, 1024px cap) + Cubemap .resS compaction + video-tail trim + QEM mesh decimation
python -I tools/consolidate_vita_static_batches.py --pack work/textures/pack  # 3. In-place static-batch submesh consolidation for level* files
python -I scripts/vita/stage_data.py [--console <host>]                # 4. Verify SHA-256 manifests and stage slim data + schemas to Vita3K or console
```

`build_vita_textures.py` automatically invokes `tools/compact_vita_streams.py` (lossless Cubemap `.resS` compaction over the audio overlay + `.resource` video-tail trimming) and `tools/decimate_vita_meshes.py` (in-place non-collider static mesh index-buffer decimation). Pass `--no-compact-streams` or `--no-decimate-meshes` to skip them. `stage_data.py` verifies every file hash against `staging.json` and skips desktop-only `Managed/`, `Plugins/`, `FFMPEGEncoding/`, and `StreamingAssets/*.mp4`.

## Runtime Architecture and Scope

`recovered/game-pack.json` pins Steam build `27089675`, Vita runtime defaults (`RADICAL_RENDER_SCALE=1.0`, `RADICAL_SKIN_POSE_EPS=0.002`, `24 kHz` / `16` real voices / `750 ms` streaming audio, `gc_time_slice_ms=3`), and assembly passes.

- **Disabled desktop/store features (`Platform` pass + `forbid_native`):** Steamworks, online services, external video export (`ReplayRecorder`/FFMPEG), remote camera streams, native controller/VR plugins, and native convex decomposition. Local account storage, Unity input, in-game replays, and authored colliders are preserved.
- **Managed AOT & determinism (`JsonAot`, `LuaAot`, `LuaInterfaceAot`, `ProgressAot`, `ReflectionCompat`, `ReflectionPreserve`, `StringCompat`):** Late-bound JSON/progress registration, KopiLua source/bytecode/C# interop (no dynamic CLR proxies or external assembly loading), managed string helpers, `--dn2cpp-float-semantics mono` (matches Unity 2020 Mono double-precision intermediate timer comparisons), fixed noon terminal clock under `RADICAL_FIXED_DT=1`, and Unity 2020 Mono scene-name hash seeding.
- **Vita shaders (`recovered/cg/cg-programs.txt`):** Cleanroom SGX543 HSR-enabled FP16 Cg programs (concrete, crystal, procedural skybox, glass, emissive, Dual-Kawase bloom, direct-to-backbuffer overlays, distance-adaptive trails).
- **Vita runtime helpers (`recovered/compat/` -> `SHCompat`, wired by `recovered/passes/`):**
  - `VitaPostFX`: Dual-Kawase bloom, DirectBB on-chip overlays (`VitaDirectOverlay`), `SHGUI` dirty-row diffing & idle UI camera gating, cutscene/ASCII blackout and 4:3 CRT bezel failsafes, dynamic `vSyncCount` (60 FPS menus, 30 FPS gameplay).
  - `VitaStaticBatch`: Runtime static-batch consolidation for remaining readable world props, micro-amplitude `ObjectSinner` props, and decorative `ObjectRotator`/`ObjectSinner` swarms (paired with build-time `consolidate_vita_static_batches.py`).
  - `VitaSpawnEffect`: Zero-spike `MaterialPropertyBlock` `_ColorSwap` spawn/disappear waves.
  - `VitaPlayback` & `VitaPiotrFlushDriver` (`+10800`): Staggered replay mimic setup, deferred held-weapon/throwing/melee/Hotswitch hands recording, clean loop wrap, and static registry cleanup on scene unload.
  - `VitaMenuCompat`: `SHMenu` `APPvideo` hang fail-safe, `SHGUIprogressbar` NaN/Infinity guard, and Vita-only hiding of PC-only menu/settings items.
  - `Pad`, `VitaScriptOpt`, `VitaShatter`, `VitaSpawn`, `VitaMusic`, `VitaTunnels`, `VitaTextBounds`, `VitaTextWarmup`: Vita gamepad input, `AudioMixer.SetFloat` dedup, FinalIK iteration caps, pooled/fade audio & bullet-hum/ambient caps, shatter debris/physics budgets, lazy on-demand tunnel text decoding, `15 Hz` enemy AnimLOD, and directional contact shadows.

## Testing and Performance Gates

```powershell
# Unit + offline JSON/Lua compat tests
python -I -m unittest discover -s tests -v

# Representative Windows route & visual checks (requires SUPERHOT_GAME)
python -I tools/check_intro.py --game "$env:SUPERHOT_GAME" --advance --require-clean
python -I tools/check_scenes.py --game "$env:SUPERHOT_GAME"

# Vita replay, real-time combat pacing, and CPU-headroom gates
python -I tools/check_vita_replay.py
python -I tools/check_vita_pacing.py <run>/frames.tsv --subway --require-30
python -I scripts/vita/check_perf.py <run_dir_or_frames_tsv> --scene auto
```

See [docs/testing.md](docs/testing.md) for the complete Windows route matrix, diagnostic tools, Vita console test parameters, and measured PS Vita hardware benchmarks.
