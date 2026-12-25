# superhot-radical

[SUPERHOT](https://store.steampowered.com/app/322500/) on [Radical](https://github.com/xob0t/radical), for PC and the PS Vita.

> **Play on PS Vita — [Open the Browser VPK Builder](https://xob0t.github.io/superhot-radical/)**
>
> Build a self-contained `SUPERHOT.vpk` directly in your browser from your own Steam PC copy — no compiler, no Unity editor, and no uploads.

SUPERHOT shipped on **Unity 2020.3.24f1 (Mono)** with **3D PhysX physics** and **NavMesh**. Radical compiles your own PC copy's Mono assemblies cleanly to C++17 with its clean-room zero-Unity `dn2cpp` AOT backend and open `vitasdk`, and loads the original Unity data — **no Unity `libil2cpp`, no Sony SDK, and no game files** are in this repository.

## Browser VPK Builder (PS Vita)

**[https://xob0t.github.io/superhot-radical/](https://xob0t.github.io/superhot-radical/)**

Build a self-contained `SUPERHOT.vpk` directly in desktop Chrome, Edge, or another Chromium browser from your own Steam PC copy (Steam build `27089675`, app `322500`) — no compiler, no Unity editor, and no uploads:

- Everything runs locally in your browser via Pyodide Web Workers, `WORKERFS`, and the File System Access API. **Nothing leaves your computer.**
- Game-derived base files (`eboot.bin`, `plan.json`, `asset-patches.bin`, and `cg-jobs.bin` / `shader-cache.bin`) are served encrypted and decrypted locally with a key derived from your shipped Steam `SH_Data/Managed/*.dll` files (`recovered/game-pack.json`).
- Compacts the `4.04 GiB` PC `SH_Data` install down to `~1.22 GiB` (building the Vita texture substitution pack with `512px` lightmaps and `1024px` cap, compacting Cubemap `.resS` streams, trimming desktop video tails from `resources.resource`, and applying verified in-place streaming-audio, QEM mesh-decimation, and static-batch patches), composes LiveArea art and `TROPHY.TRP`, and streams `SUPERHOT.vpk` to disk.
- Copy `SUPERHOT.vpk` to `ux0:VPK/` over USB or FTP and install it in VitaShell (~2.6 GB free while installing, ~1.25 GB installed).

GitHub Pages fetches and SHA-256/manifest-verifies `superhot-web-base.tar.gz` from [GitHub Releases](https://github.com/xob0t/superhot-radical/releases) at deploy time (pinned by `web/base-release.txt`). See [docs/web-builder.md](docs/web-builder.md) to stage a local site (`python -I scripts/vita/stage_web.py --serve`) or produce a release base bundle (`--bundle`).

## Status

- **PS Vita (`SPHT00001`):**
  - Stages in **`~1.22 GiB`** (down from `4.04 GiB`) with `512px` lightmaps (`78.8 MiB` peak CDRAM, `0.0 MiB` LPDDR texture spill, `0` shader misses) and runs at **full native `960×544`** (`RADICAL_RENDER_SCALE=1.0`).
  - **Performance:** **60 FPS** in `SHMenu`, **locked 30 FPS display pacing** (`0` missed refreshes, `33.37 ms` max display hold) across both real-time combat pacing gates (`--first-room` and `--subway`), and **30 FPS median pacing** across all seven heaviest gameplay levels (`barAlpha`, `CezaryDesperadosBar_P`, `wareHouse3`, `TirAlley`, `TheBridge2`, `TrainFight`, `PowerPlant3`). See [docs/testing.md](docs/testing.md#ps-vita-hardware-benchmarks).
  - **PS Vita features:**
    - Persistent saves under `ux0:data/radical/` (byte-identical Unity save format).
    - Native PS Vita InControl gamepad (`SHVitaInputDevice`: Left Stick moves, Right Stick aims, `R` shoots/uses, `L` jumps, face buttons handle actions/throw/Hotswitch, D-Pad navigates piOS menus, `Start`/`Select` pause, front touch guarded so it never switches to keyboard/mouse mode) and Vita-only hiding of PC-only graphics/video menu items.
    - Cleanroom SGX543 FP16 Cg shaders (`recovered/cg/`), Dual-Kawase bloom, direct-to-backbuffer overlays, `SHGUI` dirty-row diffing, and in-game replay recording/playback.
    - Auto-generated LiveArea artwork (`tools/superhot_livearea.py`) and **25 native PS Vita trophies** (`SPHT00001_00`: 1 Platinum, 7 Gold, 5 Silver, 12 Bronze = 960 pts; see [docs/trophies.md](docs/trophies.md)).
  - **PS Vita requirements:** HENkaku or Ensō and VitaShell. Release VPKs ship `app0:cg-jobs.bin` for resumable first-launch shader compilation using **`libshacccg.suprx`** (in `ur0:data/` or `ur0:data/external/`; cached on disk and never loaded on subsequent launches). **`kubridge` and `FdFix` are not required.** On retail firmware, install **NoTrpDrm** under `*main` in `ur0:tai/config.txt` if you want native PS Vita trophy popups (local offline use only — never sync homebrew trophies to PSN; without NoTrpDrm gameplay continues unaffected).
- **Windows x64:** Passes scripted gameplay routes through level 4 (`CezarySurrenderOrDie_Van_P`), byte-identical Unity save round-trip (`7/7` files), all 32 direct scene startups (`0.1495` 64-frame mean RGB MAE vs Unity, `0.0762` outer 8-px edge MAE, zero managed exceptions), and all 35 Unity 2020 navigation/3D physics conformance cases.

## Building from source

If you only want to play on PS Vita, use the **[Browser VPK Builder](https://xob0t.github.io/superhot-radical/)** above — you do not need to build anything from source.

There are no game files in this repository. You bring your own copy of SUPERHOT (Steam build `27089675`), and the pipeline only reads it. You need a built checkout of [xob0t/radical](https://github.com/xob0t/radical) next to this repo (`../radical`) or pointed to by `RADICAL_ROOT` (built with `-DRADICAL_PHYSICS3D=ON -DRADICAL_NAVMESH=ON`), Python 3.11+ with `UnityPy`, `Pillow`, `numpy`, `lz4`, and `cryptography` (for web-base staging), .NET Framework `csc`, the .NET 11 SDK, and Radical's pinned `dn2cpp` checkout. Set `SUPERHOT_GAME` to the folder containing `SH_Data` (or pass `--game <folder>`).

```powershell
# Windows x64 build, unit tests, and automated run (or `port.py play` for interactive desktop play)
python -I port.py build
python -I -m unittest discover -s tests -v
python -I port.py run --frames 120

# PS Vita asset pipeline + release VPK (cg-jobs.bin + LiveArea + TROPHY.TRP) + staging
python -I tools/stream_audio.py                                        # 1. Streaming audio overlay -> work/audio-overlay/
python -I tools/build_vita_textures.py                                 # 2. Vita texture pack + Cubemap compaction + video-tail trim + QEM mesh decimation
python -I tools/consolidate_vita_static_batches.py --pack work/textures/pack  # 3. Static-batch submesh consolidation for level*
python -I scripts/vita/build.py --release                              # 4. Build ARMv7 dn2cpp VPK (or --precompile-shaders for local dev)
python -I scripts/vita/stage_data.py [--console <host> | --local work/stage-local]  # 5. Stage slim data + schemas
```

## What's in this repo

- `port.py`: Windows x64 `dn2cpp` build, hidden test runner (`run`), and interactive launcher (`play`).
- `recovered/`: game pack (`game-pack.json`, pinning Steam build `27089675`), LiveArea recipe (`livearea.json`), IL passes (`passes/`), runtime compat/perf/Vita helpers (`compat/` -> `SHCompat`), and Vita Cg shaders (`cg/`).
- `tools/`: Vita texture substitution pack (`build_vita_textures.py`, `texture_codecs.py`), streaming audio overlay (`stream_audio.py`), Cubemap/video stream compaction (`compact_vita_streams.py`), QEM mesh decimation (`decimate_vita_meshes.py`, `qem_decimate.cpp`), static-batch consolidation (`consolidate_vita_static_batches.py`), sparse web-builder patches (`asset_patches.py`), LiveArea generator (`superhot_livearea.py`), native `TROPHY.TRP` packager (`superhot_trophies.py`), and Windows/Vita verification checks.
- `scripts/vita/`: ARMv7 `dn2cpp` VPK build wrapper (`build.py`), Vita3K/console data stager (`stage_data.py`), Vita3K runner (`run.py`), combat perf gate (`check_perf.py`), and browser builder stager/bundler (`stage_web.py`).
- `web/`: static [browser VPK builder](https://xob0t.github.io/superhot-radical/) ([docs/web-builder.md](docs/web-builder.md)).
- `docs/`: testing & Vita hardware benchmarks ([docs/testing.md](docs/testing.md)), native PS Vita trophies ([docs/trophies.md](docs/trophies.md)), and browser VPK builder architecture ([docs/web-builder.md](docs/web-builder.md)).

## Licence

MIT ([LICENSE](LICENSE)).
