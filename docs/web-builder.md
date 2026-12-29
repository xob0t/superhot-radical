# SUPERHOT browser VPK builder

The [browser builder](https://xob0t.github.io/superhot-radical/web/) accepts **Steam** build `27089675` (app `322500`)
or **GOG** build `59053193918415346` (gameId `1456141688`)
and builds a self-contained `SUPERHOT.vpk` locally using `.NET 11` Browser WASM, Radical's open-source
`llvm.wasm` + Prebuilt Engine SDK (`sdk-3d`), Pyodide, `qem_decimate.wasm`, and the Chromium File System Access API.
Nothing is uploaded, and no toolchain, Unity editor, encrypted game files, or hosted `eboot.bin` are needed.

## How the browser builds the VPK

SUPERHOT shipped on **Unity 2020.3.24f1 (Mono)** with `4.04 GiB` of `SH_Data` (`3.05 GiB` of `.resS` texture and
cubemap streams, `245 MiB` of `.resource` audio/video, and serialized scene/asset files). The browser builder mounts
the player's Steam or GOG folder read-only via `WORKERFS` (ignoring any extra GOG Electron launcher files in the root so only `SH.exe`, `UnityPlayer.dll`, and `SH_Data/` are mounted, and the `.resS` files and `334 MiB` `resources.assets` are never
copied whole into browser RAM) and builds the entire PS Vita VPK locally:

| Piece | Source | How the browser builds it |
|---|---|---|
| PS Vita executable (`eboot.bin`) | Player's `SH_Data/Managed/*.dll` + open-source `recovered/compat/*.cs` + `recovered/passes/*.cs` | `ShAotWasm` (`.NET 11` Browser WASM) runs SUPERHOT's Cecil passes, compiles `SHCompat.dll` with Roslyn, and transpiles to C++17 via `RadicalDn2Cpp`; `llvm.wasm` compiles all TUs in parallel Web Workers and links via `ld.lld --target2=rel` against Radical's open-source `sdk-3d.tar.gz` (PhysX 5 + Detour NavMesh), then `vita-elf-create.wasm` → `relpack.js` → `fself.js` emits `eboot.bin` (~19.7 MiB) |
| First-launch shader jobs (`cg-jobs.bin`) | Player's `SH_Data` + open-source `base/builtin-cg.json` + `base/cg/` | Generated client-side by Radical's `tools/web-builder/cg_jobs.py` (1,907 jobs) |
| Texture substitution pack | `SH_Data` serialized files + `.resS` ranges read on demand from `WORKERFS` | Built client-side by `tools/build_vita_textures.py`, Pillow, and Radical's `tools/web-builder/dxt.js` (V8-JIT) and `tools/texture-subst/texture_fallback.py` (Unity Crunch and BC1/BC3 fallback) across up to `min(4, floor(hardwareConcurrency / 2), floor(deviceMemory / 2))` parallel Pyodide Web Workers with automatic 1-worker fallback (`512px` lightmaps, `1024px` cap, straight-alpha DXT5nm normal maps) |
| Cubemap `.resS` compaction & video trim | Player's 35 Cubemap-bearing `.resS` files + `resources.resource` | Planned and sliced directly from `WORKERFS` (`compact_vita_streams.py`), omitting 4 texture-only `.resS` files and trimming 10 unplayable tail VideoClips via zero-copy `File.slice()` |
| In-place patched `.assets` / `level*` | Player's 70 `.assets` / `level*` files (`580 MiB`, including `334 MiB` `resources.assets`) | Computed client-side as sparse `RSHP` v1 byte patches (`stream_audio.py`, `compact_vita_streams.py`, `decimate_vita_meshes.py` via `qem_decimate.wasm`, `consolidate_vita_static_batches.py`) in O(edits) RAM and streamed into the VPK via zero-copy composite `Blob`s (`web/vpk.js`) |
| LiveArea artwork | Site-hosted `base/store/` copies of Steam store art pinned by `recovered/livearea.json` | Composed and validated in-browser by `tools/superhot_livearea.py` + Radical's `livearea.py` |
| Native PS Vita trophies | Site-hosted `base/trophies.json` + `base/trophy_icons.zip` | Packed into `sce_sys/trophy/SPHT00001_00/TROPHY.TRP` (25 trophies: 1P/7G/5S/12B) by `tools/superhot_trophies.py` + Radical's `trp.py` |

## Zero-encryption format-3 open-source base

Zero game binaries, zero game assets, and zero encrypted files are hosted in `web/base/`. `scripts/vita/stage_web.py`
and `web/vpk.js` strictly forbid `eboot.bin`, `plan.json`, `asset-patches.bin`, `cg-jobs.bin`, `shader-cache*`,
`il2cpp_data/`, and `.enc` files, and verify every staged file by size and SHA-256 against `base-manifest.json`.

## GitHub Pages deployment

The Pages workflow (`.github/workflows/web-builder.yml`) builds and deploys **[https://xob0t.github.io/superhot-radical/web/](https://xob0t.github.io/superhot-radical/web/)** automatically on matching path changes pushed to `main` (and on manual `workflow_dispatch`):

1. Runs Radical's `tools/web-builder/tests` and SUPERHOT's `tests/test_web_builder.py` + `node --check`.
2. Publishes `tools/web-aot/ShAotWasm.csproj` (`.NET 11` Browser WASM) and compiles `tools/qem_decimate.cpp` to `qem_decimate.wasm` using verified `wasi-sdk-29.0`.
3. Downloads Radical's pinned open-source `aot-toolchain-v2` release (`llvm.wasm.gz`, `vita-elf-create.wasm`, `headers.tar.gz`, `sdk-3d.tar.gz`, `bcl-win-11.tar.gz`) and generates Unity `2020.3.24f1` + `2020.3.22f1` type-tree schemas.
4. Runs `scripts/vita/stage_web.py --assemble-site`, `--stage-open-base`, and `--verify-base`.
5. Uploads and deploys `site/` to GitHub Pages.

The 3D SDK must bind secondary GXM uniform buffers for camera globals and skinning. The v1 SDK links SUPERHOT successfully, but the game freezes when the first room draws. Staging checks for both vertex and fragment buffer bindings in the pinned engine object. To update an affected installation, rebuild and reinstall the VPK. The engine is linked into `eboot.bin`.

### Timing and resource use

The build log uses local clock time on every line. It reports the elapsed time from selecting the game folder to readiness and a separate duration for writing the VPK. Time spent in the save picker is excluded. The builder reuses verified Cg shader sources from install verification when saving and checks the remaining archive inputs before packing starts.

The site compiles the open-source `.NET` translator (`ShAotWasm`) to WebAssembly during publication, retaining IL for reflection-driven repair passes. The player's assemblies are processed locally. On desktops reporting at least 8 GiB of memory and eight logical CPUs, the builder loads the translator and reads the managed DLLs while scanning Unity engine classes, then runs managed translation alongside Pyodide data preparation. Smaller or unknown devices run data preparation and translation consecutively. Both Pyodide and `.NET` workers exit and release their heaps before Clang starts. Large desktops use up to eight Clang workers (one per two reported logical CPUs), while other devices use at most four, subject to the memory limit.

Within Pyodide data preparation, each worker buffers small `WORKERFS` reads in a bounded per-file window (`bufferWorkerReads`) to avoid redundant synchronous file reads during Unity asset scans. Helper workers boot while the coordinator scans the texture inventory, and pack disjoint LPT-scheduled texture slices using V8-JIT `tools/web-builder/dxt.js` while the coordinator builds `cg-jobs.bin`, LiveArea artwork, and trophies. A single-worker fallback runs these steps in sequence without repeating the inventory scan, while validation refusals fail immediately without retrying. DLL reads are limited to eight at a time and retain sorted assembly order. The translator unlinks each generated file from its virtual filesystem as it transfers the output. Clang instantiates shared templates when building the precompiled header (`-fpch-instantiate-templates`), keeping the existing ARM optimization level, and logs header, parallel compilation, and link times separately.

## Tests

```powershell
python -I -m unittest discover -s tests -p test_web_builder.py -v
node --check web/app.js
node --check web/worker.js
node --check web/aot_sh_worker.js
node --check web/pyrun.js
node --check web/vpk.js
node --check tools/web-aot/sh_aot_wasm.mjs
```

## Full browser check

After staging and verifying the site, run the shared check from the port checkout with a local copy of the game. This exercises folder selection, translation, data conversion, ARM compilation and saving to a temporary file. It checks the VPK and prints its SHA-256 digest without launching the game.

```sh
python -m pip install playwright
python -I ../radical/tools/web-builder/check_web.py --site work/web-site --game "<game folder>" --channel msedge
```

Use the directory passed to `--assemble-site` for `--site`. Substitute `--channel chrome` to use Chrome.
