# SUPERHOT for PS Vita

PS Vita port of [SUPERHOT](https://store.steampowered.com/app/322500/). Play the campaign, challenges, and
Endless arenas natively on PS Vita at full `960×544` resolution.

You'll need your own Windows copy from **Steam** (build `27089675`) or **GOG** (build `59053193918415346`). No game files are included.

## [Build the game for your Vita in the browser →](https://xob0t.github.io/superhot-radical/web/)

The [web builder](https://xob0t.github.io/superhot-radical/web/) turns your copy into an installable VPK.
It reads your game folder without changing or uploading any files. There's nothing else to install on your computer.

1. On a Vita with HENkaku or Ensō and VitaShell, [install `libshacccg.suprx`](https://cimmerian.gitbook.io/vita-troubleshooting-guide/shader-compiler/extract-libshacccg.suprx)
   in `ur0:data/` or `ur0:data/external/`. You don't need kubridge or FdFix.
2. Find your game folder:
   - **Steam:** right-click **SUPERHOT** and choose **Manage → Browse local files**, then go up one folder so you can see `SUPERHOT`.
   - **GOG:** locate your install folder containing `SH.exe` (for example `C:\GOG Games\SUPERHOT`, or in GOG Galaxy choose **Manage Installation → Show Folder**).
3. Open the web builder in desktop Chrome or Edge and drop that folder onto the page. You can also click
   **Select game folder**. When it's ready, click **Save VPK**.
4. Copy `SUPERHOT.vpk` to `ux0:VPK/` over USB or FTP and install it with VitaShell. Leave **2.5 GB free**
   for installation. Once you delete the VPK, the game takes up about **1.22 GB**.

The first time you start the game, the Vita shows a progress bar while it compiles the shaders. If you close
the game partway through, it resumes from the last checkpoint next time. Later launches reuse the shaders.

### Saves and updates

To update, build a new VPK and install it over the old one. Your progress stays in `ux0:data/radical/` using
the game's standard Unity save format.

### Trophies

There are [25 PS Vita trophies](docs/trophies.md) (`SPHT00001_00`), including a Platinum. To enable them on
retail firmware, install [NoTrpDrm](https://github.com/Rinnegatamante/NoTrpDrm) under `*main` in
`ur0:tai/config.txt` and reboot. The game runs fine without it.

## About the port

SUPERHOT shipped on Unity 2020.3.24f1 (Mono) with 3D PhysX physics and NavMesh. The port runs the game's own
code on [Radical](https://github.com/xob0t/radical), an open source Unity-compatible runtime. The browser
repacks 744 textures for the Vita (`512px` lightmaps, `1024px` cap), compacts Cubemap `.resS` streams, trims
desktop video tails from `resources.resource`, and applies verified in-place streaming-audio, QEM mesh-decimation,
and static-batch patches — shrinking the `4.04 GB` PC install down to `~1.22 GB`. The VPK includes all the game
data, so there's no separate data folder to copy.

### Performance

On real PS Vita hardware at native `960×544`, menus run at **60 fps** and levels run at **30 fps**, with dips
during the heaviest fights in the final level (`CORE`). See
[PS Vita hardware benchmarks](docs/testing.md#ps-vita-hardware-benchmarks).

## Building from source

Radical uses `dn2cpp` to compile the game's Mono assemblies for PC or PS Vita. See
[testing and benchmarks](docs/testing.md), [trophies](docs/trophies.md), and
[how to build a browser release](docs/web-builder.md).

For the experimental Switch homebrew build, see [prepare, cross-compile and stage SUPERHOT](docs/switch.md).

<details>
<summary>Build the Windows x64 version</summary>

Requires a built checkout of [xob0t/radical](https://github.com/xob0t/radical) next to this repository as
`../radical` (or pointed to by `RADICAL_ROOT`) built with `-DRADICAL_PHYSICS3D=ON -DRADICAL_NAVMESH=ON`,
Python 3.11+ with `UnityPy`, `Pillow`, `numpy`, and `lz4`, .NET Framework `csc`, the .NET 11 SDK, and
Radical's pinned `dn2cpp` checkout. Set `SUPERHOT_GAME` to your Steam or GOG `SUPERHOT` folder if it isn't in a
default Steam or GOG library path.

```powershell
python -I port.py build
python -I -m unittest discover -s tests -v
python -I port.py run --frames 120   # hidden automated test run (use `port.py play` for interactive play)
```

</details>

<details>
<summary>Build the PS Vita VPK and stage data</summary>

```powershell
python -I tools/stream_audio.py                                              # 1. Streaming audio overlay -> work/audio-overlay/
python -I tools/build_vita_textures.py                                       # 2. Vita texture pack + Cubemap compaction + video-tail trim + QEM decimation
python -I tools/consolidate_vita_static_batches.py --pack work/textures/pack # 3. Static-batch consolidation for level*
python -I scripts/vita/build.py --release                                    # 4. Build ARMv7 dn2cpp release VPK (omit --release to precompile shaders locally for development)
python -I scripts/vita/stage_data.py [--console <host> | --local work/stage-local]
```

</details>

## Acknowledgements

- SUPERHOT Team for SUPERHOT.
- The [VitaSDK](https://vitasdk.org) team, TheFloW for VitaShell and Team Molecule for HENkaku and Ensō.
- [Pyodide](https://pyodide.org), UnityPy, NumPy, Pillow, python-lz4, Brotli, .NET 11 WebAssembly, LLVM/Clang+LLD WebAssembly, [dn2cpp](https://github.com/takuma-komatsu/dn2cpp), and `qem_decimate.wasm` for the browser build.

This is an independent fan port, unaffiliated with SUPERHOT Team.

## License

The port is licensed under the [MIT License](LICENSE).
