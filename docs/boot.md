# Windows startup and first input

## Visible menu

The tested engine combined these Radical commits in order. Use a separate local checkout based on `caac417d` until the changes land. The commit IDs here refer to the Radical repository.

| Area | Commits |
| --- | --- |
| Startup, mesh decoding and static batches | `30fb8c79` `101c8f0e` `74512d72` |
| Typed invokers and PC compression | `172ea63c` `8e32a5f2` |
| Camera, mixer and object creation | `ff262102` `3ab01ba5` `cc72501f` |
| Textures, materials, blits and shader parsing | `4fdc7604` `84ccb4bd` `fa2d39c7` |
| Legacy input, audio playback and object lifetime | `e3e360bc` `89e4399a` `db0cac14` |
| Material tests, color access and virtual internal calls | `528eda59` `594c3b5c` `a8aa3df6` |

When combining `ff262102` and `cc72501f`, keep all three adjacent functions for the tag getter, object creation and component addition in `runtime/bindings/core.cpp`. The compiler change gives virtual render texture accessors callable entries. Build the offline DLL again before running the texture bindings.

The [paired input check](#first-launch-input) now captures the frame before Return and the last frame at 960 × 544. It verifies the script response through the trace and state records. Inspect the two `render/` folders for the visual result.

- The control showed the piOS reply prompt on frames 2,999 and 3,149. The input run showed the same prompt at 2,999 and the opening chat by 3,149. The three prompt PNGs were byte-identical.
- The silent mixer started 37 voices with no underruns. Listening quality remains unevaluated. At exit the PC build reported 166.36 MiB of audio in memory, 105.1 MiB of device textures and 52.6 MiB of render targets. These figures identify memory risks for the Vita. They measure the PC renderer and mixer.
- The 600-frame integration run implemented 157 of 196 observed calls. Four launch analytics exceptions remained. The earlier timeline below records the failures on smaller sets of engine changes.

## Initial managed boot

Tested on Steam build 27089675, with [Radical 8e32a5f2](https://github.com/xob0t/radical/tree/8e32a5f2) building the offline DLL and [30fb8c79](https://github.com/xob0t/radical/tree/30fb8c79) running it. The package contains a 167.1 MiB x64 DLL built from 75 linked assemblies. This size says nothing about Vita memory use.

### Reproduce the initial boot

Follow the [build instructions](../README.md). Use the default sandbox, with no input script or scene override.

```powershell
$env:RADICAL_STATE_HASH = '1'
$env:RADICAL_ICALL_COUNT = '1'
$env:RADICAL_RENDER_SHOT = '35,80,599'
python -I port.py run --frames 600
python -I tools/check_boot.py work/run --inspect-render
```

The checker verifies complete frame records, successful startup callbacks and the scene transition using `radical.log`, `frames.tsv` and `icall-report.txt`. It reports later callback failures separately. Exit code 0 means managed boot passed, 1 means a check failed and 2 means the evidence could not be read or was incomplete.

The optional `--inspect-render` flag uses Pillow to check RGB variation in menu backbuffers recorded by that run. Use `--require-non-solid` to fail if none vary. A varied image alone cannot establish that the menu is readable or accepts input. State hashes are in `work/run/state.tsv` and frame readbacks in `work/render/`. Copy any evidence worth keeping under `work/` before repeating a run.

### Observed

- The game booted scene 0, `PCFirst`. The account used local storage. `SettingsInit.Awake` and `Start` each ran once, followed by 37 calls to `Update`, all without exceptions.
- The game's asynchronous scene request activated scene 1, `SHMenu`, on frame 37. Radical loaded 61 GameObjects and 193 scripts. Independent 300-frame and 600-frame runs produced identical first 300 state records.
- Back-buffer reads at frames 35, 80 and 599 were entirely black. The menu camera target held one solid color. The 600-frame run reached 138 distinct engine calls, 76 of which still returned stub values.

## First-launch input

The first keyboard test used the same offline package with a local integration of Radical [#677](https://github.com/xob0t/radical/pull/677), [#679](https://github.com/xob0t/radical/pull/679), [#680](https://github.com/xob0t/radical/pull/680), [#683](https://github.com/xob0t/radical/pull/683), [#684](https://github.com/xob0t/radical/pull/684) and the [mixer changes](https://github.com/xob0t/radical/commit/3ab01ba5). The basic startup branch alone lacks the object creation and mixer calls needed for this test.

```powershell
python -I tools/check_input.py capture "$env:SUPERHOT_GAME"
```

Set `SUPERHOT_GAME` to the installation folder and `RADICAL_ROOT` to the combined engine checkout. The tool creates two fresh sandboxes under a unique directory in `work/`. It compares a 3,150-frame control run with a second run that taps Return at frame 3,000. To recheck saved evidence, pass the two directories to `python -I tools/check_input.py compare <control> <return>`.

In two pairs the state hashes matched through frame 2,999 and first differed on the tap. Only the Return run created an audio source for the terminal Enter cue and requested playback on that frame. This verifies the script response. Playback was stubbed and the sampled frames were black. One further pair showed the same input response but failed the strict state comparison at frame 1,159, before the tap. A repeat with detailed state logging matched there. That frame normally creates two incoming-message sounds. The reason for the intermittent timing difference remains open.

## Remaining checks

1. Verify the [first level](rendering.md) through normal play. A diagnostic scene load at frame 120 reached scene 3, but the camera remained black through frame 244. The level timeline threw while looking up the scene name. Cloning, hierarchy queries and renderer access also failed.
2. Test reflection and Lua under AOT. The Windows .NET library tests cover JSON and Lua round trips and a registered callback. In a separate probe, explicitly closing a raw Lua state after opening all libraries asserted with both the original and rewritten libraries.
