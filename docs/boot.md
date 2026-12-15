# Managed boot on Windows

Tested on Steam build 27089675, with [Radical 8e32a5f2](https://github.com/xob0t/radical/tree/8e32a5f2) building the offline DLL and [30fb8c79](https://github.com/xob0t/radical/tree/30fb8c79) running it. The package contains a 167.1 MiB x64 DLL built from 75 linked assemblies. This size says nothing about Vita memory use.

## Reproduce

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

## Observed

- The game booted scene 0, `PCFirst`. The account used local storage. `SettingsInit.Awake` and `Start` each ran once, followed by 37 calls to `Update`, all without exceptions.
- The game's asynchronous scene request activated scene 1, `SHMenu`, on frame 37. Radical loaded 61 GameObjects and 193 scripts. Independent 300-frame and 600-frame runs produced identical first 300 state records.
- Back-buffer reads at frames 35, 80 and 599 were entirely black. The menu camera target held one solid color. The 600-frame run reached 138 distinct engine calls, 76 of which still returned stub values.

## Next checks

1. Trace the first `AudioManager.Awake` failure and the missing sound lookups in text and menu startup. Both `AudioManager.Update` and `Crosshair2D.Update` threw on all 563 menu frames.
2. Check the Unity 2020 camera and texture calls. Two render texture requests reported an unsupported format. `AsciiText.Start` reported an unreadable texture. Verify a visible, responsive menu before testing the [first level](rendering.md).
3. Test reflection and Lua under AOT. The Windows .NET library tests cover JSON and Lua round trips and a registered callback. In a separate probe, explicitly closing a raw Lua state after opening all libraries asserted with both the original and rewritten libraries.
