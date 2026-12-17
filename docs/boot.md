# Windows startup and first input

## Visible menu

Build the engine and offline package with the [Windows instructions](../README.md#build-on-windows). The [virtual call fix](https://github.com/xob0t/radical/commit/a8aa3df6) gives the six width, height and dimension accessors on RenderTexture callable entries. Rebuild the offline DLL to update those entries.

Set `SUPERHOT_GAME` to the installation folder, then run the paired menu check.

```powershell
python -I tools/check_input.py capture "$env:SUPERHOT_GAME"
```

The tool creates two fresh sandboxes under a unique directory in `work/`. It compares a 3,150-frame control run with a second run that taps Return at frame 3,000. To recheck saved evidence, pass the two directories to `python -I tools/check_input.py compare <control> <return>`. Inspect each sandbox's `render/` folder to check the images.

The check follows the terminal Enter clip from its name lookup to the source
that plays it on frame 3,000. The silent mixer must log the cue on that source
and start one voice between frames 3,000 and 3,002. The control must stay
quiet during those frames. A 1,024-sample block at 48 kHz can span three
120 Hz frames. Old traces with stubbed playback fail this check. The voice
counts cover the whole mixer and cannot establish audible quality.

In the combined Windows test at 960 × 544 with [offline analytics disabled](https://github.com/xob0t/superhot-radical/pull/2), both runs entered the menu on frame 37. The runtime reported zero managed exceptions. With the render-buffer bindings in the integration build, it implemented 163 of 197 observed calls. State hashes matched through frame 2,999 and first differed on the tap.

- The control showed the piOS reply prompt on frames 2,999 and 3,149. The input run showed the same prompt at 2,999 and the opening chat by 3,149. The three prompt PNGs were byte-identical.
- The silent mixer started 37 voices with no underruns. Listening quality remains unevaluated. At exit the PC build reported 166.36 MiB of audio in memory, 105.1 MiB of device textures and 52.6 MiB of render targets. These figures identify memory risks for the Vita. They measure the PC renderer and mixer.

## Replay clock

The terminal checks the local hour and minute. A minute change starts a text animation that delays other views and consumes random numbers. This could change the first message at frame 1,159 and shift the first room by a frame even with identical scripted input. The offline build redirects only the terminal clock's time reads. When the hidden launcher sets `RADICAL_FIXED_DT=1`, the display stays at noon. The interactive launcher clears that setting. The pass leaves time reads in other scripts unchanged.

## Mono arithmetic

The Windows build passes `--dn2cpp-float-semantics mono` to the recovered
pipeline. Unity 2020's Mono player evaluates intermediate float expressions in
double precision. Rounding an intermediate result to float32 can change the
outcome of a timer comparison.

On a third-room reload, a 0.3-second timer starts at scaled time
0.000733333349. At Unity frame 3,280 (Radical frame 3,279), the clock reads
0.300733358. Subtracting the two single-precision readings in double
precision gives a value just above the stored duration. Rounding the
difference to float32 first gives equality and delays the change of time
scale by one frame.

Two isolated Unity 2020.3.24f1 runs both read 0.301695849 seconds on
zero-based frame 3,300. The old package read 0.309983349. With Mono arithmetic,
Radical matched the Unity clock at that sample. The third-room check now
requires agreement within one microsecond before movement starts. Old
captures can fail this check even when their positions match.

On [Radical f61b5650](https://github.com/xob0t/radical/commit/f61b5650ecce9fcc4b24e18a755c9c2a2f6e31b2),
the rebuilt Windows package entered the first two rooms at frames 8,951 and
12,843. All three first-clear saves matched the Unity comparison byte for byte.
After Continue, the navigation check passed with maximum errors of 0.000217
units for the player and camera and 0.038511 units for the four agents.
The longer run restarted the second room at 5,893. The clock change fixes
the measured comparison but does not guarantee the same encounter outcome.

## Scene animation seed

The game uses the current scene name's string hash to seed Unity's shared
random generator when it chooses animation variants. The hash can vary
between managed runtimes. The port reproduces the Unity 2020 Mono calculation
at that call site only. Rebuild the offline package after updating the pass.

On a fresh first-clear reload with the same input, terminal clock and initial
seed, all four random-state words matched the Unity 2020.3.24f1 reference
through zero-based frame 4,104. Before the change they diverged on scene entry
at 3,225. Later contacts and random draws still differ. The second-room
completion check remains separate.

## First level through the menu

After building the offline package, run the following from the port checkout.

```powershell
python -I tools/check_intro.py --game "$env:SUPERHOT_GAME"
```

The tool creates a fresh sandbox under `work/intro-*`. It uses keyboard input to answer the message, type through the conversation and start the first level from the menu. It clears inherited Radical switches, including scene overrides and data overlays. Both the original camera passes and the original materials stay in use.

The check requires startup, menu and intro in order, a clean level start and at least 120 updates of the level clock. The 9,800-frame PC run reached the menu at frame 37 and the intro at frame 8,951. This establishes scene entry only. The original run reported ten distinct managed errors during the level, including a timeline exception. The tool prints those failures. Add `--require-clean` to fail on any managed error. Use `--check <capture-folder>` to recheck existing evidence.

## Earlier diagnostics

The following observations record startup on partial builds. The current menu result is above.

### Initial managed boot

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

### First-launch input

The first keyboard test used the same offline package with a local integration of Radical [#677](https://github.com/xob0t/radical/pull/677), [#679](https://github.com/xob0t/radical/pull/679), [#680](https://github.com/xob0t/radical/pull/680), [#683](https://github.com/xob0t/radical/pull/683), [#684](https://github.com/xob0t/radical/pull/684) and the [mixer changes](https://github.com/xob0t/radical/commit/3ab01ba5). The basic startup branch alone lacks the object creation and mixer calls needed for this test.

In two pairs the state hashes matched through frame 2,999 and first differed on the tap. Only the Return run created an audio source for the terminal Enter cue and requested playback on that frame. This verifies the script response. Playback was stubbed and the sampled frames were black. One further pair showed the same input response but failed the strict state comparison at frame 1,159, before the tap. A repeat with detailed state logging matched there. That frame normally creates two incoming-message sounds. The menu clock can trigger this difference when the minute changes during startup. See [Replay clock](#replay-clock).

## First-room movement

Use an engine build with `-DRADICAL_PHYSICS3D=ON` and the Unity 2020 controller,
scene query and Rigidbody bindings. The first successful run used a local
integration build. Older engine revisions can enter the level without moving.

```powershell
python -I tools/check_intro.py --game "$env:SUPERHOT_GAME" --walk --require-clean
```

This uses the normal chat route, holds W from frame 9,431 until frame 9,731
and measures the player and camera at frames 9,430, 9,611 and 9,799. Each
position must be within 0.01 Unity units of the reference. The check rejects
a different level entry frame so the samples stay aligned. Recheck saved
evidence with `--walk --check <capture-folder> --require-clean`.

The reference used Unity 2020.3.24f1 in batch mode with the installed data,
offline managed assemblies and isolated settings. It loaded the same scene at
frame 120 and simulated the W key from frame 600 until 900 at 120 frames per
second. The comparison uses matching scene ages. The integration run completed
9,800 frames without managed exceptions and the largest position difference
was 0.000398 units. This covers one movement sequence. Lighting, character
animation, later interactions and level completion need separate checks.

## First-room navigation

The navigation check extends the normal walk through frame 11,980. It uses
five mouse presses, each held for eight frames, and tracks two moving agents
through 13 position samples. Each path must match a single instance across
frames. The instance IDs can change between runs. Replay a saved capture with
`python -I tools/check_intro.py --navigation --check <capture-folder> --require-clean`.

The reference used the same offline Unity player and scene ages as the walk.
Unity's capture clock fixed the scaled frame time but still reported wall time
for unscaled input updates. For this comparison the private reference probe
supplied the game scripts with a 120 Hz unscaled clock as well. The first
mouse press in Radical was at frame 10,051, corresponding to Unity frame 1,220.

An earlier integration run reached the room at frame 8,951 without a scene override
and finished 11,981 frames without managed exceptions. The largest player
or camera difference was 0.000754 Unity units. The largest agent difference
was 0.262920 units. The 0.30 unit limit detects movement regressions while
allowing the observed path and timing differences. Passing this check does
not establish animation parity or level completion.

The same check failed on [Radical #819](https://github.com/xob0t/radical/pull/819)
and after [#822](https://github.com/xob0t/radical/pull/822) and
[#821](https://github.com/xob0t/radical/pull/821) (reaching `1.016868` units
because `NavMeshObstacleShape.Capsule` carving was unimplemented). With
[Radical #846](https://github.com/xob0t/radical/pull/846) (`a1dd691e`, adding
capsule carving, conforming carved triangulation and Unity 2020 wall-avoidance
parity), the check **passes** with a maximum player/camera error of `0.000396`
and maximum agent error of `0.068797` units (well within the unchanged `0.30`
limit), with zero managed exceptions.

## First-room restart

The restart route uses the opening chat and adds lateral movement to the
navigation input. It checks five more player positions before the restart and
the spawn position afterward. It requires exactly one reload of the intro
between the last two samples, two successful starts of its flow controller
and no intervening visit to the menu. Check saved evidence with
`python -I tools/check_intro.py --restart --check <capture-folder> --require-clean`.

The Windows integration replay entered the room on frame 8,951, reloaded it
on frame 11,884 and returned the player to the starting position by frame
11,980. The largest sampled player or camera error was 0.000396 Unity units.
There were no managed exceptions. A build without legacy Animation playback
stayed in the first room instance and failed this check.

In an offline Unity 2020.3.24f1 run through the chat, the camera animation
completed on frame 11,822 and the player was back at spawn by frame 11,980.
A repeat matched the movement samples but did not restart within that time.
The restart requirement guards the observed Radical path. Encounter timing
in Unity varies. Loading the room directly also changes the flow and can
return to the menu instead. This check leaves level completion unverified.

## First level completion

`python -I tools/check_intro.py --advance --check <capture-folder> --require-clean`
checks a 15,001-frame Windows run through the opening chat, the first level,
the automatic replay and the next scene. It checks player motion through
frame 10,631, requires replay objects before the handover click at frame
12,550 and checks that the next level starts and runs at least 120 updates.
The entry time must be within half a second of the Unity run at 120 Hz.

With matching menu and gameplay inputs the offline Unity 2020.3.24f1 player
entered the second level at frame 12,818. Two Radical runs entered at 12,843,
ran 2,158 updates there and reported no managed exceptions. Both reported
35 distinct stubbed calls. State hashes differed during the menu from frames
4,539 through 8,950 and matched on every frame from first level entry onward.

The two engines still differ. At frame 10,931 the player positions differed by
0.138 Unity units and the victory text was at different points in its cycle.
The replay camera and particles need more work. Direct scene entry skips the
chat and can produce a different encounter outcome in Unity.

### Verification on Radical main

With [Radical 614c8b47](https://github.com/xob0t/radical/commit/614c8b4795ac9ff2baacc6c4e2d32bbb8008ee27)
and both 3D build options enabled, the navigation, restart and completion checks
all passed without managed exceptions. The maximum error was 0.000396 Unity
units for the sampled player and camera positions and 0.262920 units for the
agents. The restart occurred at frame 11,880. The completion run reached the
second level at frame 12,843 and used 436 distinct engine calls, of which
414 were implemented and 22 were stubs.

The Unity reference can also restart the first room with the same inputs.
In one such run it entered the room at frame 8,690 and reloaded it at 10,682.
Compare scene transitions before comparing captures at the same frame.

## Second-level interaction

Run `python -I tools/check_intro.py --game "$env:SUPERHOT_GAME" --alley --require-clean`.
It follows the first clear through the replay, then continues with movement and
a pickup in the alley. Use `--check <capture-folder>` in place of `--game`
to check a saved run. Earlier `--advance` captures still use their original input.

The check compares the player and camera at six points against an isolated
Unity 2020.3.24f1 run with the second level loaded at frame 120. The first
sample is 417 frames after scene entry. The last is at scene age 1,157.
The mouse positions account for the cursor offset from the first level.
The item must be present in the scene at frame 13,365. After the click the
item must leave the scene and the held model must replace the empty hand at
frame 13,435 and still be present at frame 14,000.

On Radical 614c8b47 the normal route entered the alley at frame 12,843.
The 15,001-frame run had no managed exceptions. The maximum player or camera
position error over the whole check was 0.000396 Unity units. The isolated
Unity and Radical captures both showed the pickup. Reflections on the held
model and the animation of the approaching characters differed.

## Continuous second-room restart

Run the opening chat, first room, automatic replay and second room in one
process with a fresh sandbox. Use the second command to check a saved run.

```powershell
python -I tools/check_continuous.py --game "$env:SUPERHOT_GAME"
python -I tools/check_continuous.py --check work/continuous-<id>
```

The script continues the first-clear input with the same mouse deltas and
scene-relative events as the resumed route. It checks every input event,
the first replay before handover, the exact load sequence, both rooms' flow
callbacks and the absence of managed exceptions. It also checks movement in
the first room and 20 player positions in the second, including movement
after the restart. During the transition the camera moves independently.

Two isolated Unity 2020.3.24f1 runs entered the first room at frame 8,951,
the second at 12,843 and reloaded the second at 14,886. All numbers use
zero-based frames at 120 Hz. Radical with [the animation fix](https://github.com/xob0t/radical/pull/792)
and [mixer reverb](https://github.com/xob0t/radical/pull/793) matched those frames.
The maximum second-room player position error was 0.004402 Unity units over
the 15,017-frame test.

The checker also follows four agents across 25 samples before the restart.
Three Unity captures agreed on the coordinates to four decimal places.
Each track requires one distinct object throughout, within 0.10 Unity units
of every reference point, as in the resumed navigation check. A run before
[Radical #802](https://github.com/xob0t/radical/pull/802) matched the restart
frame but one track diverged by 2.209531 units. With the interpolation fix,
the maximum error across all four tracks was 0.008822 units. The completion
check still requires the second replay and entry into the third room.

## Return to the menu

Resume from a first clear, press Escape, then choose Continue again in the
same process. To start with an existing first clear, add `--from-advance work/intro-<id>`
to the first command. The check copies the verified sandbox before running.

```powershell
python -I tools/check_menu_return.py --game "$env:SUPERHOT_GAME"
python -I tools/check_menu_return.py --check work/resume-<id>
```

In Unity 2020.3.24f1 the first visit started at frame 3,225. Escape at
3,650 returned to the menu at 3,877. Return at 6,500 reopened the room at
6,725. Nine clock samples check that scaled time stops during the transition
and continues in the menu. The check also requires the exact inputs, both
room starts, 1,077 room updates and no managed exceptions across 7,150 frames.
[Radical #808](https://github.com/xob0t/radical/pull/808) matched the scene
sequence and all nine times within one microsecond. This check verifies the
round trip independently of completing the room.

A separate run continued with the resumed input script after the second
visit. Both engines took the same fixed steps through frame 8,379. Unity
first restarted at 8,774 and Radical at 9,712. This later gameplay is
outside the 7,150-frame menu check.

## Resumed alley navigation

```powershell
python -I tools/check_resume.py --game "$env:SUPERHOT_GAME" --navigation
python -I tools/check_resume.py --check work/resume-<id> --navigation
```

The first command verifies a first clear, then copies its sandbox and resumes
in a fresh process. Add `--from-advance work/intro-<id>` to reuse a verified
first clear. The second command checks the saved output without running the game.

This route takes the first 5,386 frames of the completion script. Three earlier offline
Unity 2020.3.24f1 runs with the same input agreed on the sampled movements through
frame 5,385. Later timing and restarts varied. At 120 Hz, compare zero-based
Radical frame numbers to Unity's frameCount minus one.

At scene entry, Unity keeps both agents at their authored heights of 1.9500 and
1.8994 for three updates while scaled time is paused. Their heights change to
2.0300 on frame 3,228, the first update with positive delta time. The navigation
check tracks those same two instances into motion and requires each of the eight
entry positions to match within 0.001 Unity units. The second menu timing shifts
all eight samples by one frame. Older captures lack the four entry frames.

[Radical 74ada106](https://github.com/xob0t/radical/commit/74ada106448beaf017ba0e39eaad4a65347bdd71)
passed both timings with a maximum entry error below 0.000065 units. With the
same engine, the uninterrupted route restarted the second room on the expected
frame 14,886. The separate 8,627-frame resume from a fresh first clear restarted
that room at 6,281 and failed the third-room entry check. A restart does not
establish a second clear.

The check requires the alley on frame 3,225 and all 2,161 flow updates, with
no reload or managed errors. It checks the player and camera at 14 points within
0.02 Unity units and follows four distinct agents within 0.10 units. Each track
must keep the same object ID. On [Radical 1693a712](https://github.com/xob0t/radical/commit/1693a712)
the largest errors were 0.000217 for the player and camera and 0.038511 for the
agents. Before [wall avoidance](https://github.com/xob0t/radical/pull/777),
one agent missed its frame 5,055 position by 0.414 units.

This check ends during gameplay. The separate completion and corridor checks
below still require the second clear, replay and handover. On the same build,
the extended resumed route restarted the alley at frame 6,097. Three Unity
runs restarted at 5,783, 5,788 and 6,099.

After [the animation fix](https://github.com/xob0t/radical/pull/792), Radical
02f0d017 restarted at frame 5,322. One fresh Unity run restarted at 5,312
and another continued past 5,385. The early restart fails the navigation
and completion checks. Keep these separate from the continuous run above,
which starts from the opening chat and has different restart timing.

With [Radical #808](https://github.com/xob0t/radical/pull/808), the default
navigation check passed again. Maximum errors were 0.000217 units for the
player and camera and 0.038511 for the four agents. The extended route
restarted at frame 6,098. A fresh Unity comparison restarted at 5,609.
The two runs agreed on the frames with fixed steps through frame 5,214.

### Second menu timing

```powershell
python -I tools/check_resume.py --game "$env:SUPERHOT_GAME" --navigation --menu-frame 3001
python -I tools/check_resume.py --check work/resume-<id> --navigation --menu-frame 3001
```

This separate reference moves the entire input script one frame later,
including Return at the menu. Unity 2020.3.24f1 loaded the room at 3,226.
At the same scene ages all 14 player positions and 19 samples across four
agent paths matched the earlier reference to four decimal places. The check
ends at frame 5,386 and requires the same 2,161 updates, camera positions,
track continuity and tolerances. It rejects the other timing's capture.

With Radical 19e5c984 and the rebuilt Windows package, the maximum error
was 0.000217 units for the player and camera and 0.038511 for the agents.
Longer captures restarted at 6,104 in Unity and 6,282 in Radical. The
default menu frame remains 3,000, where Radical still restarted at 5,322.
Neither navigation timing verifies a clear. The completion and corridor
checks always use the original timing.

## Resume and complete the second level

Run `python -I tools/check_resume.py --game "$env:SUPERHOT_GAME"`. This first runs
the clean `--advance` check. It copies only that run's sandbox to a new directory
under `work/`, starts Radical again and selects Continue with Return at frame
3,000. The original test save stays unchanged. To reuse a verified first clear,
append `--from-advance work/intro-<id>`. To inspect a saved second run without
launching the game, use `python -I tools/check_resume.py --check work/resume-<id>`.

On Radical 614c8b47 the second process entered the alley at frame 3,225. The
check requires a replay before the handover click at 7,255. It entered
`madCorridor` at 7,547 and ended after 7,951 frames with 21 distinct stubbed
calls and no managed exceptions. The check verifies the scene sequence,
scripted input, replay creation and at least 120 updates in each gameplay scene.
In a longer run with no further input, the third level restarted at frame
8,082. A separate relaunch with a copy of the second clear resumed directly
in the third level at frame 3,225.

Before [Radical #755](https://github.com/xob0t/radical/pull/755), a comparison
at 75 frames after entry showed the player falling through the floor in
Radical. Unity held the camera at Y -1.39 above a static nonconvex mesh
collider at Y -3. Radical reached Y -7.73. The resume check measures the
handover only. It does not check whether the third room can be played.

The Unity 2020.3.24f1 reference also resumed the alley at frame 3,225.
With the older pre-[#777](https://github.com/xob0t/radical/pull/777) late-alley
input, both Unity and Radical restarted the alley after missing the fourth
enemy. On Radical `a1dd691e`, the updated completion route in `check_resume.py`
keeps the verified prefix through frame 4,565, clears the third enemy at 4,605
and the fourth over the car hood at 4,835, starts the automatic replay at
5,208, clicks handover at 6,000 and enters `madCorridor` at frame 6,292 with 8
distinct harmless stubs and zero managed exceptions. The legacy navigation
script (`NAV_SOURCE_EVENTS`) stays untouched for `--navigation` and
`check_continuous.py`.

## Offline progress

Rebuild the package with `python -I port.py build` after updating the repair passes.
The legacy serializer discovers attributed properties through assembly enumeration.
The offline build generates the same registration before loading the profile,
including inherited properties. The achievement manager uses the existing managed
JSON serializer for its two lists. Only Unity's serialized fields participate.

The Windows managed tests check discovery, empty and populated lists, null strings
and escaping. To test the saved files, use the [first clear](#first-level-completion)
and [menu return](#return-to-the-menu) checks. Pass the first capture to the menu
check with `--from-advance work/intro-<id>`. Then compare the two completed runs
without launching a player.

```powershell
python -I tools/check_progress.py work/intro-<id> work/resume-<id>
```

The checker repeats both route checks and requires one successful
`PlayerManager.OnApplicationQuit` in each process. It compares SHA-256 digests of
all three save slots in each sandbox with isolated Unity 2020.3.24f1 captures.
The first save after Continue and the reload backup must both match the first
clear's shutdown snapshot. This catches a missing shutdown write even when the
room still loads. A different serialization order also fails the byte comparison.

On Windows all seven files matched. The first clear retained 61 legacy counters,
including five nonzero values, plus the modern achievement and user stat lists.
The menu route exercises persistence without requiring completion of the second room.

## Third-room floor and movement

Run `python -I tools/check_resume.py --game "$env:SUPERHOT_GAME" --corridor`.
This extends the second run to 7,372 frames (`ENTRY + 1080`). It requires the
handover at 6,292 and rejects an extra scene load. It holds W from 6,622 to
6,682 and compares both the player and camera to Unity at eight scene ages,
from 75 through 1,079 frames. Use `--check <capture-folder> --corridor` to
recheck saved output. The earlier resume command still accepts shorter runs.

On Radical `a1dd691e`, the fresh second-clear `--corridor` capture passes with
a maximum position error of `0.000184` Unity units, 8 distinct stubs and zero
managed exceptions, and its sandbox passes both `check_third.py` (`0.000184`)
and `check_third.py --restart` (exact frame `4,091`, `0.000467`) without
relying on any historical save.

In a private Unity 2020.3.24f1 run the scene loaded at frame 120. Holding W
from frame 450 to 510 moved the camera from (7.1690, -1.3900, -18.3000) to
(7.1372, -1.3900, -17.1939). The tolerance is 0.02 Unity units for each
sample. Without mesh collision the same route in Radical restarted twice.
With static triangle meshes enabled it stayed in the corridor through frame
8,626. Maximum position error was 0.000184 Unity units, with no managed
exceptions. Both players displayed the tutorial at frame 395 when the
reference tween clock also used the fixed frame rate. Text width and character
reactions still differed. This check ends before third-level completion.

## Third-room reload

Use a successful capture from `check_resume.py` under this checkout's `work/`.
Both the ordinary second-clear and the longer `--corridor` captures are accepted.

```powershell
python -I tools/check_third.py --game "$env:SUPERHOT_GAME" --from-resume work/resume-<id>
python -I tools/check_third.py --check work/third-<id>
```

The first command verifies the old replay and handover, copies only its sandbox
and starts a fresh process. Continue must enter the third level directly from
the menu at frame 3,225. The check requires exactly 1,080 updates there, no
reload or exception, the [scaled clock sample](#mono-arithmetic), and the
same eight pairs of Unity player and camera positions as the handover check. The second command rechecks a saved run.

On Radical c9e16d29, the 4,305-frame run passed with a maximum error of
0.000184 Unity units using a previous second clear. With a copy of the
same save, the offline Unity 2020.3.24f1 player also loaded the corridor at
3,225. Its player position at the first sample and camera positions at the
remaining seven matched the reference coordinates to four decimal places.
The current second-room input can lead to a restart in both engines. A successful reload only verifies
the existing save and the walk. Completing the second room on the current
build still requires a fresh pass of `check_resume.py`.

### Automatic restart

Use the same verified second clear for a separate 4,150-frame run.

```powershell
python -I tools/check_third.py --game "$env:SUPERHOT_GAME" --from-resume work/resume-<id> --restart
python -I tools/check_third.py --check work/third-<id> --restart
```

This route holds forward through the restart. Two offline Unity 2020.3.24f1
runs reloaded the corridor at frame 4,091. The check requires that frame,
two starts, 925 updates, six scaled time samples and matching player and
camera positions during the walk and on re-entry. It skips paired position
checks while the camera moves independently.

With [automatic transform synchronization](https://github.com/xob0t/radical/pull/783),
the scaled clock matched Unity on all 866 frames from entry to the last
frame before the reload. Before that change, the first clock difference
was at frame 3,697 and the reload came eight frames late. Two fresh runs on
Radical 34f56b9d matched the restart frame with a maximum position error of
0.000467 Unity units.

### Third-level completion

```powershell
python -I tools/check_third.py --game "$env:SUPERHOT_GAME" --from-resume work/resume-<id> --advance
python -I tools/check_third.py --check work/third-<id> --advance
```

Starting from a fresh verified second clear, this 6,500-frame route dodges the
opening corridor shots, picks up the floor pistol, clears both enemies, plays
the automatic replay, clicks handover at frame 5,800 and enters level four
(`CezarySurrenderOrDie_Van_P`, build index 6) at frame 6,093. On Radical
`a1dd691e` it passes with 8 distinct harmless stubs and zero managed
exceptions. Resuming from that third-clear save loads
`CezarySurrenderOrDie_Van_P` directly at frame 3,225, exercises RMB weapon
throw and enemy stun/disarm, and returns to `SHMenu` (including piOS terminal
navigation and Lua mini-apps such as `wireworld`) with zero managed exceptions.

## Direct scene startup

The check starts a separate hidden offline player and an empty sandbox for each
build index. The default selection covers 2 through 33, including the attract
screen and the interlude. The startup scene and menu load normally, then the
test harness requests the selected scene on frame 120.

```powershell
python -I tools/check_scenes.py --game "$env:SUPERHOT_GAME" --scenes 11 15 18
python -I tools/check_scenes.py --check work/scenes-<id> --scenes 11 15 18
```

Use the same selection when checking a saved run. Each process must complete
605 frames, keep the requested scene active, produce two 960 ? 544 readbacks
and finish without managed exceptions or throwing callbacks. The checker reports
stub counts and flat images separately. A scene can wait for state from an
earlier level. In private Unity 2020 comparisons, indices 7, 13, 16, 23, 24, 26,
27 and 31 also showed black at frames 395 and 599. A successful check only
establishes startup. Use normal gameplay routes to check transitions and saves.

Endless scenes 34 through 38 require mode setup. Select them explicitly for
diagnosis. A direct load without that setup currently fails the check in
`EndlessControl.Start`. The checker treats that exception as a failure even
when Unity reproduces it.

### Comparing scene frames

If you have matching private Unity backbuffer captures, put them under
`work/scene-reference/<index>/original-395.png` and `original-599.png`.
Use the same 960 ? 544 resolution, empty profile, scene request on frame 120,
120 Hz clock and frame numbering as the Radical capture. Keep both sets of
images under ignored `work/`. A change in the real-time clock used by a tween
can shift a full-screen overlay even when the simulation times agree.

```powershell
python -I tools/check_scenes.py --check work/scenes-<id> --reference work/scene-reference --scenes 12 20 22 25
```

The same option works with `--game` during capture. Missing, unreadable or
wrong-sized reference frames fail the check. For each pair, RGB MAE is the
mean absolute difference across all red, green and blue values on a scale
from 0 to 255. The percentage counts pixels with a difference greater than 24 in
at least one channel. Both measurements ignore alpha. They help locate
differences for inspection. Edge MAE uses only the outer eight rows and columns,
counting each corner pixel once. The tool reports the mean across frames only
when all requested checks pass. The startup pass count does not certify a
visual match, especially when both frames are black.

A private comparison against Unity 2020.3.24f1 covered both frames in all
32 default scenes on Radical [#789](https://github.com/xob0t/radical/pull/789).
At frame 599 the mean RGB error was 0.95 in scene 20, 0.42 in scene 22 and
3.43 in scene 25. A repeat of scene 12 with the [empty Animator layer fix](https://github.com/xob0t/radical/pull/792)
reduced the error from 4.30 to 0.98. These values describe individual captures.

A later 64-frame comparison used the same private Unity images for
[Radical #797](https://github.com/xob0t/radical/pull/797) and the
[default bump texture branch](https://github.com/xob0t/radical/pull/807) at c3c926e9.
All 32 startup checks passed. Mean RGB error across all 64 frames fell
from 0.8284 to 0.4527. Of the 64 frames, 39 improved and 25 were unchanged.
The mean share of pixels over the threshold fell from 0.703% to 0.409%.

Several rendering changes landed between those builds. A separate comparison
of [the specular fix](https://github.com/xob0t/radical/pull/801) and the
default bump texture branch covered six scenes. In scene 10 at frame 599,
RGB error fell from 5.297 to 0.508.
An unset normal map had supplied half alpha, which tilted the normal when
the shader multiplied red by alpha. Character poses, glass fragments and
shadows still differ in some scenes.

### Screen edges

On the same 64 private Unity frames, mean RGB error fell from 0.4527 on
c3c926e9 to 0.2880 on [Radical #809](https://github.com/xob0t/radical/pull/809).
The outer eight pixels improved from 3.4163 to 0.1953. Mean error decreased
on 50 frames and stayed unchanged on 14. The share of pixels over 24 fell
from 0.4086% to 0.2049%. These builds also differ in joint handling.

A postprocessing pass could sample the opposite side of the screen because
render textures used Repeat. Unity 2020 and Unity 6 both use Clamp and reset
sampling on each temporary checkout. In scene 9 at frame 599, edge error
fell from 11.285 to 0.058. Scene 25 still showed differences away from the
edges, including particles whose positions varied between Unity runs.

### Current startup comparison

After [Radical #822](https://github.com/xob0t/radical/pull/822), all 32
default scenes passed the startup check with a 64-frame mean RGB MAE of
`0.2426`, `0.1529%` pixels over 24 and outer 8-pixel edge MAE `0.1888`.

With [Radical #841](https://github.com/xob0t/radical/pull/841) (world-unit
Legacy Deferred shadow bias, caster-side `normalBias`, slope bias and
negative-scale winding), [#842](https://github.com/xob0t/radical/pull/842)
(non-zero default `NORMAL` and `TANGENT` attributes),
[#843](https://github.com/xob0t/radical/pull/843) (child-first physics
retirement, `PhysicsManager` defaults and `Rigidbody` mass properties),
[#844](https://github.com/xob0t/radical/pull/844) (Legacy Deferred point-light
shadow cubemap atlas), [#845](https://github.com/xob0t/radical/pull/845)
(per-light `Light.shadowResolution`) and
[#846](https://github.com/xob0t/radical/pull/846) (`a1dd691e`, capsule carving
and conforming carved NavMesh steering), all 32 default scenes pass with zero
managed exceptions and:

- **64-frame mean RGB MAE**: `0.1495` (**-38.4%** vs `0.2426`)
- **Pixels over 24**: `0.1297%`
- **Outer 8-pixel edge MAE**: `0.0762` (**-59.6%** vs `0.1888`)

Key per-scene improvements (`f395 / f599` RGB MAE): Scene 15 (`hallOfFame`)
`0.380/0.381 -> 0.039/0.039`, Scene 29 (`TrainFight`) `0.425/0.430 ->
0.053/0.053`, Scene 5 (`madCorridor`) `0.103/0.226 -> 0.025/0.060`, Scene 6
(`CezarySurrenderOrDie_Van_P`) `0.489/0.973 -> 0.133/0.286`, Scene 11
(`CageFight`) `1.082/1.091 -> 0.405/0.405`, Scene 3 (`CezaryAddictIntro_P`)
`0.999/1.091 -> 0.698/0.773`, Scene 21 (`Cezary_dog_ballroom_P`) `0.305/0.322
-> 0.216/0.215` (`0.00%` over 24). Remaining visual error is dominated by
`autoRandomSeed = true` particle placement (Scene 25 `f599` `2.395`, Scene 3)
and the 1-tick unscaled reference clock offset (Scene 12 `0.414`, Scene 8
`0.330`).

On the same `a1dd691e` build, `check_input`, `check_intro --navigation`
(`0.0688`), `--advance`, `--alley`, `check_menu_return`, `check_progress`
(7/7 Unity saves byte-identical), and `check_third` (`0.000184`, `--restart`
exact `f4091`) all pass with zero managed exceptions and only 6–8 harmless
profiler/debug/hint stubs. Three encounter-timing-sensitive routes shifted
under the improved Unity-exact physics and navigation: `check_intro --restart`
kept all 8 pre-restart positions within `0.000396` but stayed alive past
`f11980` (matching Unity's repeat run); `check_resume --navigation` cut
pre-death 4-agent error from `0.0385` to `0.0025` through `f4705` before a
post-shatter RNG bullet hit reloaded the alley at `f5287`/`f5316` (matching
Unity's documented `5312`); and `check_continuous` kept 4-agent error within
`0.0537 <= 0.10` while shifting the restart by +1 frame (`14887` vs `14886`,
`0.0503` player offset at `f14543` across the 1-frame death boundary).

## Offline JSON and Lua

After a Windows build, run the managed and native library tests together.

```powershell
python -I -m unittest discover -s tests -p test_compat.py -v
```

The managed test uses the repaired assemblies with .NET Framework. The native
test compiles a small Windows host against Radical's public IL2CPP loader.
It uses the same installation, pack and DLL verification as the launcher,
then loads the packaged dn2cpp assembly without starting a scene. The test
skips when the Windows package is absent. Set `SUPERHOT_GAME` and `RADICAL_ROOT`
when using nonstandard checkout or installation paths.

In an isolated Unity 2020.3.24f1 run the embedded JSON serializer preserved
a nested object and array. Lua ran a function from source, dumped and
reloaded its bytecode, found both `System.String` and `System.Math`, then
updated a managed view through a Lua function. The packaged Windows build
originally returned nil for both type imports. Lua preloads the desktop
core library by its old name, `mscorlib`. The repair resolves that name to
the assembly containing `System.Object`, which follows the runtime in use.
External assembly files and generated CLR proxy types remain unavailable.

The check uses a managed view because that is how the UI exchanges values
with Lua. Passing a JSON object with overloaded indexers directly to Lua
produced an ambiguous lookup in Unity, .NET Framework and dn2cpp. This test
does not establish compatibility for arbitrary managed objects.

## Remaining checks

1. Compare uninterrupted second-level play and third-level progression against Unity. The original materials and skybox now render on the integration build. Shading and character poses still differ from Unity. [Per-camera callbacks](https://github.com/xob0t/radical/pull/770) fixed the lingering bright effect in the matched frame. The [paired geometry check](rendering.md#windows-geometry-check) documents the earlier investigation.
2. Exercise the later interactive scripts in context. The [library tests](#offline-json-and-lua) cover the two runtimes in isolation. Closing a raw Lua state after opening all libraries hit an assertion in both the original and repaired libraries in a separate test.
