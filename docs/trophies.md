# PS Vita Native Trophies (`SPHT00001_00`)

SUPERHOT's 24 PlayStation-obtainable Steam achievements (app `322500`) are packaged as a native `SceNpTrophy` set (`SPHT00001_00`: 25 trophies = 1 Platinum + 7 Gold + 5 Silver + 12 Bronze = 960 pts, Sony `"large"` budget `950–1,050`), wired from `SteamSystemAchievements` to Radical's built-in `Radical.Trophy` icalls.

> **WARNING — Local offline use only:** Unsigned homebrew trophy packs (`SPHT00001_00`) are not registered on Sony's servers and must **never** be synced to PlayStation Network.

## Console Prerequisite (`NoTrpDrm`)

- **PS Vita on retail firmware (HENkaku / Ensō):** install [NoTrpDrm](https://github.com/Rinnegatamante/NoTrpDrm) under `*main` in `ur0:tai/config.txt` and reboot. **NoNpDrm is not a substitute** — it does not patch trophy signature checks. Without NoTrpDrm, Radical logs the setup failure and disables trophies cleanly with zero gameplay impact.
- **Vita3K:** accepts unsigned trophy packs directly with no plugin required.
- Pass `RADICAL_TROPHIES=0` to disable native trophies explicitly.

## Trophy ID Lock (`trophies.lock`)

`trophies.lock` pins the permanent `1..24` -> Steam API name mapping, grades (`7G/5S/12B = 960 pts`, rarity-ordered from Steam global unlock percentages), and `hidden` (`yes`/`no`) flags so cached online builds and `--offline` fallback builds produce byte-identical `TROPCONF.SFM`. **Never renumber shipped IDs** — `SceNpTrophy` indexes unlocks by numeric ID (`0..127`).

- **ID `0` (`SUPERHOT Platinum`):** auto-awarded by `SceNpTrophy` once trophies `1..24` unlock.
- **Exact Steam key spelling:** `GameAchievements.AchievementID.ACH_ALL_ENDLESS` (enum 15) maps to Steam's exact API name `ACH_ALL_ENDLLESS` (two `L`s).
- **Intentionally omitted achievements:**
  - `ACH_REPLAY_UPLOADED` (enum 17) — Killstagram is suppressed on PS Vita; including it would make Platinum unobtainable.
  - `ACH_HALLOWEEN` (enum 25) — seasonal event achievement (`ps4=0`).
- **Content hygiene:** Steam achievement titles, descriptions, global unlock percentages, and icons are fetched on demand into `work/trophies/cache/` (gitignored) and are never committed to git.

## CLI Usage & VPK Integration

`tools/superhot_trophies.py` builds `work/trophies/TROPHY.TRP` on Radical's `tools/web-builder/trp.py` + Pillow:

```powershell
# 1. Fetch public Steam achievement metadata, percentages, and icons into work/trophies/cache/
python -I tools/superhot_trophies.py fetch

# 2. Build work/trophies/TROPHY.TRP + work/trophies/trophies.tsv (--offline supported)
python -I tools/superhot_trophies.py build

# 3. Verify TRP v2 integrity, SFM/PNG constraints, and Sony psp2pubcmd.exe (when installed)
python -I tools/superhot_trophies.py verify

# Inspect or extract entries from TROPHY.TRP
python -I tools/superhot_trophies.py dump work/trophies/TROPHY.TRP --extract work/trophies/dump
```

- **Icons & blank descriptions:** `ICON0.PNG` (`320×176` RGBA) crops pinned Steam store art from `work/livearea-store/` (`recovered/livearea.json`, procedural white/crimson fallback offline or custom `--icon0 PATH`); `TROP000.PNG` (`240×240` RGBA) is a deterministic Pillow Platinum crystal emblem; `TROP001..024.PNG` (`240×240` RGBA) resize cached Steam icons (grade-framed placeholders offline). Blank Steam descriptions fall back to the punctuated title (required by `psp2pubcmd`).
- **Automatic VPK packaging (`scripts/vita/build.py`):** automatically builds `work/trophies/TROPHY.TRP` and forwards `--vita-trophy SPHT00001_00=<path>` on `vpk` builds (including `--release`, which also verifies `sce_sys/trophy/SPHT00001_00/TROPHY.TRP` inside the VPK). Pass `--no-trophies` to opt out on local dev builds, `--vita-trophy SPHT00001_00=<path>` to supply a custom pack, or `--export-trophies [DIR]` to generate the pack standalone.

## Runtime Wiring & Verification

- **`recovered/compat/VitaTrophies.cs`:** declares `Radical.Trophy.Unlock(int)` and `Radical.Trophy.Available()`, maps all 24 `GameAchievements.AchievementID` values 1:1 with `trophies.lock` (`-1` for `ACH_REPLAY_UPLOADED`, `ACH_HALLOWEEN`, and unknown), and wraps all icalls in `try/catch` gated by `Available()`.
- **`recovered/passes/Platform.cs` (`OfflineAchievements`):**
  - Hooks `SteamSystemAchievements.SyncWithLocalState` -> `SHCompat.VitaTrophies.SyncState(localState)` (save-load catch-up in both init orderings and legacy save migration; Radical's Vita worker deduplicates against `sceNpTrophyGetTrophyUnlockState`).
  - Hooks `SteamSystemAchievements.OnAchievementStateChanged` -> `SHCompat.VitaTrophies.OnStateChanged(state, changeType)` (every live unlock).
- **Local PC verification:** run `python -I -m unittest discover -s tests -p "test_*.py" -v`, `python -I tools/superhot_trophies.py verify`, and a headless PC run with `RADICAL_TROPHIES_TEST=1` (logs `trophy: unlock id=<N> (pc stub)` in `work/run/radical.log`).
