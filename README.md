# SUPERHOT on Radical

An experimental port for [Radical](https://github.com/xob0t/radical). It compiles the managed code from your own PC installation with dn2cpp and loads the original Unity 2020.3.24f1 data. The current target is Windows x64. This repository contains no game or Unity binaries.

**Status** — On Windows with Radical [#841](https://github.com/xob0t/radical/pull/841)–[#846](https://github.com/xob0t/radical/pull/846) (`a1dd691e`), the scripted routes pass menu input, first-room walk, [first-room navigation](docs/boot.md#first-room-navigation) (`0.0688` max agent error, ≤ 0.30), first-level completion and replay handover, second-level pickup, menu return and byte-identical Unity save round-trip (7/7 files), fresh second-level completion and corridor walk (`0.000184` max error), third-room walk (`0.000184`), automatic restart (exact `f4091`, `0.000467`), third-level completion and replay handover into level four (`CezarySurrenderOrDie_Van_P`, `f6093`), and all 32 direct scene startups (64-frame mean RGB MAE `0.1495`, outer 8-px edge MAE `0.0762`, zero managed exceptions, zero functional icall stubs). All 35 Unity 2020 navigation and 3D physics conformance cases pass. Three encounter-timing-sensitive legacy routes (`check_intro --restart`, `check_continuous`, `check_resume --navigation`) shifted on the improved physics and navigation timing (matching documented Unity run-to-run variance); later story progression beyond level four and PS Vita boot remain open. See [the startup checks and results](docs/boot.md).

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

Both launch modes check the installed build, pack digest and offline DLL. For a manual Windows session, use `python -I port.py play`. This opens Radical with live input, device audio and real-time pacing. Close the window to quit or set a positive `--frames` limit. Manual saves stay in `work/desktop/sandbox/` across runs. This mode clears inherited Radical test switches. The opening chat works, but the first level still has gameplay and rendering issues.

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

In a 3,150-frame Windows test with Return at frame 3,000, the mixer reported 166.36 MiB of audio at exit with default settings and 20.59 MiB with the overlay and compression. State records matched on every frame. Both runs started 37 voices with no underruns. The largest sample difference in separate 48 kHz stereo WAV captures was 0.000032 on a scale of 1. These results cover the Windows mixer with a frame-driven clock. Vita memory use, streaming latency and CPU cost still need measurement.

## ARMv7 code generation

After the Windows build, set `RADICAL_ROOT` and `SUPERHOT_GAME` to the engine and game folders. Use a separate output directory to keep the Windows package intact.

```powershell
$env:MONO_CECIL = (Resolve-Path work/Mono.Cecil.dll).Path
python -I "$env:RADICAL_ROOT/tools/recovered/build.py" --pack "$PWD/recovered" --work "$PWD/work/arm-check" --backend dn2cpp --arch armv7 --dn2cpp-trim-reflection --game "$env:SUPERHOT_GAME" recover repair link il2cpp
```

This stops after dn2cpp writes C++ locally. It produced 315 files from 75 linked assemblies. The 399 MiB of generated source does not predict runtime memory usage. The compiler reported 364 reflection sites it could not resolve statically. Their runtime behavior still needs testing. Keep all generated files private.

## Scope

The [game pack](recovered/game-pack.json) and [managed passes](recovered/passes) adapt copies in the workspace. The local account handles login and storage. Steam, online services, external video export, remote camera streams, native controller plug-ins and native convex decomposition are disabled. In-game replay recording is separate from video export. Input uses the Unity path. Authored collision shapes are preserved.

The [Windows library tests](docs/boot.md#offline-json-and-lua) check both the repaired assemblies and the packaged dn2cpp code. The embedded JSON serializer uses late binding. Lua keeps source execution, bytecode conversion and registered C# calls. Dynamic CLR proxies, external assembly loading, console input, shell commands and process exit are unavailable. Two string helpers use managed operations instead of relying on the Mono string layout.

The [rendering investigation](docs/rendering.md) includes a repeatable asset audit of the first gameplay scene. [Radical #677](https://github.com/xob0t/radical/pull/677) fixes packed vertex dimensions and [#679](https://github.com/xob0t/radical/pull/679) selects the correct submeshes in static batches. The [paired geometry check](docs/rendering.md#windows-geometry-check) shows the room with a private unlit overlay. The original materials now render through [the legacy deferred path in Radical](https://github.com/xob0t/radical/pull/708).

[Radical #678](https://github.com/xob0t/radical/pull/678) adds an optional PhysX backend and [#688](https://github.com/xob0t/radical/pull/688) adds native capsule controllers. The movement and restart checks exercise Unity physics bindings through the player loop. The [Vita compression support](https://github.com/xob0t/radical/pull/699) resolved all seven compression imports in an ARM test program. Full game linking, packaging, memory, performance and input checks on hardware remain open.
