# SUPERHOT browser VPK builder

The [browser builder](https://xob0t.github.io/superhot-radical/web/) accepts Steam build `27089675` (app `322500`)
and builds a self-contained `SUPERHOT.vpk` locally using Pyodide and the Chromium File System Access API.
Nothing is uploaded, and no toolchain or Unity editor is needed.

The card UI and encrypted-base pipeline follow Mother Russia Bleeds (`xob0t/mrb-radical`, `web/`) and
Rubinite (`xob0t/rubinite-radical`, `web/`), reusing Radical's shared `tools/web-builder/`
(`export_base.py`, `livearea.py`, `trp.py`, `base_crypto.py`/`base_crypto.js`, `zip_stream.js`, `worker_helpers.js`).

## How the browser builds the VPK

SUPERHOT shipped on **Unity 2020.3.24f1 (Mono)** with `4.04 GiB` of `SH_Data` (`2.88 GiB` of `.resS` texture and
cubemap streams, `245 MiB` of `.resource` audio/video, and serialized scene/asset files). The browser builder mounts
the player's Steam folder read-only via `WORKERFS` (so the `2.88 GiB` `.resS` files are never copied whole into
browser RAM) and reproduces the exact `1.22 GiB` slim dataset that `scripts/vita/stage_data.py` stages into
`app0:/data` inside `SUPERHOT.vpk`:

| Piece | Source | How the browser handles it |
|---|---|---|
| Game code & shaders | Prebuilt `dn2cpp` ARMv7 `eboot.bin`, `param.sfo`, `cg/`, `cg-jobs.bin` (or `shader-cache.bin`), `typetrees/2020.3.24f1.bin` + `2020.3.22f1.bin`, `radical-game.txt` (`app0:/data`) | Exported from the CLI VPK by `export_base.py`; `eboot.bin` and `cg-jobs.bin` / `shader-cache*` are served encrypted and decrypted in-browser with a key derived from all 107 pinned Steam `SH_Data/Managed/*.dll` files (`recovered/game-pack.json`) |
| Texture substitution pack | `SH_Data` serialized files + `.resS` byte ranges read on demand from `WORKERFS` | Built in-browser by `tools/build_vita_textures.py` + pure-NumPy `tools/texture_codecs.py` + Pillow (`DXT1`, `DXT5`, `BC6H`, `Alpha8`, `RGBA32`, `RGB24`, `DXT1Crunched`, `DXT5Crunched`) with `512px` lightmaps and `1024px` cap, verified texture-by-texture (all 744 textures) against encrypted `plan.json` (`125.8 MiB`) |
| Cubemap `.resS` compaction | Player's 35 Cubemap-bearing `.resS` files (`2.68 GiB`) | Slices only the 65 kept Cubemap byte ranges recorded in encrypted `plan.json` directly from `WORKERFS`, producing `40.0 MiB` verified by SHA-256; all 4 texture-only `.resS` files are omitted |
| In-place patched `.assets` / `level*` | Player's 70 `.assets` / `level*` files (`580 MiB`, including `334 MiB` `resources.assets`) | Applies the encrypted sparse `RSHP` v1 byte patches from `base/asset-patches.bin.enc` (`~8.9 MiB` compressed; encodes streaming audio flags, Cubemap offset relocations, QEM static mesh decimation, and static-batch consolidation). Verified in streaming 4 MiB chunks in Python and streamed into the VPK via zero-copy composite `Blob`s (`web/vpk.js`) |
| Audio stream (`resources.resource`) | Player's `SH_Data/resources.resource` (`245.2 MiB`) | Verifies both full source SHA-256 and trimmed prefix (`184.4 MiB`, dropping 10 unplayable tail VideoClips) in one streaming pass and writes a zero-copy `File.slice()` directly into `SUPERHOT.vpk` |
| Untouched game files | Remaining 56 `SH_Data` files (`288.7 MiB`, excluding `Managed/`, `Plugins/`, `FFMPEGEncoding/`, `StreamingAssets/*.mp4`) | Verified by SHA-256 against `plan.json` and streamed straight from disk in 4 MiB chunks |
| LiveArea artwork | Site-hosted `base/store/` copies of Steam store art pinned by `recovered/livearea.json` | Composed and validated in-browser by `tools/superhot_livearea.py` + Radical's `livearea.py` |
| Native PS Vita trophies | Site-hosted `base/trophies.json` + `base/trophy_icons.zip` | Packed into `sce_sys/trophy/SPHT00001_00/TROPHY.TRP` (25 trophies: 1P/7G/5S/12B) by `tools/superhot_trophies.py` + Radical's `trp.py` |

## Encrypted base

Nothing the game ships is served readable in the static site. At staging time, `scripts/vita/stage_web.py` encrypts
every game-derived file in `web/base/` (`eboot.bin`, `plan.json`, `asset-patches.bin`, and `cg-jobs.bin` or
`shader-cache*`) using Radical's `tools/web-builder/base_crypto.py` with a key derived from all 107 pinned Steam
`SH_Data/Managed/*.dll` files listed in `recovered/game-pack.json`.

Plain files in `web/base/` are limited to non-game-asset metadata and publicly redistributable inputs:
`base-manifest.json`, `param.sfo`, `radical-game.txt`, `version.txt`, `cg/`, `typetrees/`, `game-pack.json`,
`livearea.json`, `trophies.json`, `trophy_icons.zip`, and `store/` (SHA-256-pinned Steam store images).

## Staging the site

```powershell
# 1. Build the audio overlay, Vita texture pack (+ Cubemap compaction + QEM decimation), static-batch
#    consolidation, ARMv7 dn2cpp VPK, and local slim data
python -I tools/stream_audio.py
python -I tools/build_vita_textures.py
python -I tools/consolidate_vita_static_batches.py --pack work/textures/pack
python -I scripts/vita/build.py --release
python -I scripts/vita/stage_data.py --local work/stage-local

# 2. Stage the static site into work/web-site (requires the `cryptography` Python package)
#    Add `--bundle` to also write a deterministic work/web-base/superhot-web-base.tar.gz (+ .sha256)
#    for GitHub Releases / GitHub Pages deployment.
python -I scripts/vita/stage_web.py --staged work/stage-local [--bundle] [--serve 8080]
```

Open `http://127.0.0.1:8080/web/` in desktop Chrome or Edge to test locally.
Pass `--store-images <dir>` / `--trophies-cache <dir>` to reuse cached Steam store artwork and trophy assets offline.
Pass `--allow-stale-radical` only for local test staging when the VPK was built from an older Radical revision (refused with `--bundle`).

## GitHub Pages deployment

The Pages workflow (`.github/workflows/web-builder.yml`) publishes **[https://xob0t.github.io/superhot-radical/web/](https://xob0t.github.io/superhot-radical/web/)** without storing any binaries or game-derived files in git:

1. On a `release` (`published`) event, `release-pin` checks out `main`'s `web/base-release.txt` and triggers a build only if `main` already pins that tag (so a release branch can upload its assets before `main` switches to it).
2. Runs Radical's `tools/web-builder/tests` and SUPERHOT's `tests/test_web_builder.py` + `node --check`.
3. Runs `scripts/vita/stage_web.py --assemble-site site` to assemble the clean static UI and `web/py/` bundle.
4. Downloads `superhot-web-base.tar.gz` and `superhot-web-base.tar.gz.sha256` from the pinned GitHub Release, verifies and extracts them into `site/web/base` via `scripts/vita/stage_web.py --verify-bundle ... --sha256-file ... --extract-to site/web/base`.
5. Uploads and deploys `site/` to GitHub Pages.

For a new game build, publish the encrypted bundle and its checksum on a new `vX.Y.Z` GitHub Release, then update `web/base-release.txt` on `main` to deploy it. For a builder-only change, keep `web/base-release.txt` as-is and let the push to `main` deploy the site.

## Tests

```powershell
python -I -m unittest discover -s tests -p test_web_builder.py -v
node --check web/app.js
node --check web/worker.js
node --check web/pyrun.js
node --check web/vpk.js
```
