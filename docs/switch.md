# Experimental Switch homebrew build

Use your own Windows Steam copy of SUPERHOT (build `27089675`). These steps generate
the game code, link it into a homebrew NRO and assemble a local SD card directory.
They do not launch the game or write to a device. Keep generated code, schemas, the
NRO and game files private and under ignored `work/`. Gameplay is unverified.

## Prepare on Windows

Start in this port's root with Python 3.11+, UnityPy, .NET Framework `csc` and the
.NET 11 SDK. Set `RADICAL_ROOT` to a Radical checkout with the `switch-arm64`
recovered build target. Use [Radical's pinned, patched dn2cpp](https://github.com/xob0t/radical/blob/main/docs/aot-runtime.md#setup-and-updating-the-dn2cpp-pin)
in Radical's `work/dn2cpp` or set `RADICAL_DN2CPP_ROOT`. The first build fetches
and verifies the port's pinned Mono.Cecil if it is missing.

```powershell
python -I scripts/switch/build.py prepare --game "<folder containing SH_Data>"
```

Both commands also accept `SUPERHOT_GAME` instead of `--game`. The default
workspace is `work/switch`. Use `--work work/<name>` to keep multiple builds separate.
The pipeline checks the game pack's build hashes and runs recover, repair, link,
il2cpp and package with dn2cpp's Mono floating-point semantics. The two
outputs serve different build steps.

- `work/switch/recovered-build/switch-arm64-dn2cpp/` with the generated `cpp/`
  and build records. The command prints this directory as `RADICAL_SWITCH_GAME`.
- `work/switch/typetrees/` with the Unity 2020.3.24f1 and 2020.3.22f1 schemas.

## Cross-compile on Linux

Copy the package directory to the Linux build environment. In a
`devkitpro/devkita64` environment with Radical's Switch build dependencies,
set `RADICAL_ROOT` to the Linux path of the matching Switch engine checkout,
`RADICAL_SWITCH_GAME` to the package directory **containing** `cpp/`, and
`DN2CPP_ROOT` to the corresponding patched dn2cpp source tree. Follow [the Radical graphics guide](https://github.com/xob0t/radical/blob/main/docs/switch-dxvk.md)
to build the native DXVK prefix, then set `DXVK_PREFIX` to that directory.
Use absolute paths inside the container for all four variables.
Without it the engine uses the null renderer. Run the following
commands from the port root.

```sh
cmake -S "$RADICAL_ROOT" -B work/switch/native -G Ninja \
  -DCMAKE_TOOLCHAIN_FILE="$DEVKITPRO/cmake/Switch.cmake" \
  -DCMAKE_BUILD_TYPE=Release \
  -DRADICAL_SWITCH_GAME="$RADICAL_SWITCH_GAME" -DRADICAL_SWITCH_ID=superhot \
  -DRADICAL_PHYSICS3D=ON -DRADICAL_NAVMESH=ON -DDN2CPP_ROOT="$DN2CPP_ROOT" \
  -DRADICAL_SWITCH_DXVK_DIR="$DXVK_PREFIX"
cmake --build work/switch/native --target radical_switch_nro
```

SUPERHOT uses PhysX 3D and Detour navigation. Keep both enabled. Copy the
resulting `work/switch/native/radical_switch.nro` back to the Windows port's `work/switch/`.

## Stage locally

```powershell
python -I scripts/switch/build.py stage --game "<folder containing SH_Data>" --nro work/switch/radical_switch.nro
```

Use the NRO built with this game's package. Staging checks its NRO header but
cannot identify the linked game. It rechecks the install, checks both schema
headers (override their directory with `--schemas`) and assembles the SD card tree.

```text
work/switch/sdmc/switch/superhot/
    radical.nro
    Data/                 original contents selected from SH_Data/
    schemas/              2020.3.24f1.bin and 2020.3.22f1.bin
```

Allow 4.14 GB for data plus the NRO and schemas. All 176 original data files
are copied unchanged, including scenes 0 through 38, external texture and audio
streams, Unity configuration, built-in resources and StreamingAssets movies.
Staging excludes Managed, Plugins, FFMPEGEncoding, desktop executables and local
additions. There are no Vita texture, mesh, audio or shader conversions. Move an
existing staged directory aside before restaging. The tool never merges saves or
old data into a new copy.

For an automated run, put `--frames 300 --shot 30,299` on one line in `run.txt`
beside the NRO. The host mutes the game and isolates saves under `run/sandbox/`.
Remove `run.txt` for normal play.

## Runtime assumptions

- The pack builds SHCompat, offline account and Steam replacements, JSON, Lua and
  progress fixes into the NRO. No loose replacement DLLs or launcher files are
  needed. The host uses `Data/StreamingAssets` and provides a writable persistent
  data path separately. Do not copy PC saves or a Vita configuration.
- Keep Unity's `WindowsPlayer` platform and the Switch host's Windows joystick
  layout. The port disables the native XInput plugin and preserves InControl
  profiles for Unity legacy input. When the registry has no Windows product
  name, the platform pass lets InControl use Unity's operating system name
  so it can still identify the keyboard and Xbox profiles. The host reports `Controller (Xbox One For Windows)`,
  which matches the game's Xbox One Windows profiles.
  Switch B/A/Y/X map by position to Xbox A/B/X/Y, ZL/ZR to the triggers, and
  minus/plus to Back/Start. Leave `SUPERHOT_VITA_PAD` and `SUPERHOT_VITA_POSTFX`
  unset. Verify controls and rendering on a running build separately.

Run the packaging tests without the game or SDK using
`python -I -m unittest discover -s tests -p test_switch.py -v`.
