# Layout after xob0t/mrb-radical's web/builder.py and xob0t/rubinite-radical's web/builder.py (MIT, (c) 2026 xob0t).
"""Builds SUPERHOT's PS Vita data, texture pack, LiveArea art, and 25-trophy TRP in the browser
from the player's own Steam copy of the game (docs/web-builder.md).

web/worker.js runs this under Pyodide next to:
- tools/build_vita_textures.py, tools/texture_codecs.py, tools/asset_patches.py
- tools/superhot_livearea.py, tools/superhot_trophies.py
- Radical's tools/texture-subst/subst.py and tools/web-builder/{livearea, trp}.py
- UnityPy's pure-Python reader + tpk_ar (unpacked from py/packages.zip)

What it produces matches scripts/vita/stage_data.py for the self-contained VPK's app0:/data:
- "game": untouched SH_Data files verified by SHA-256 and streamed straight from player disk;
- "trimmed": video-tail-trimmed audio stream (resources.resource) verified in a single sequential pass
  and streamed directly via zero-copy File.slice();
- "compact-stream": Cubemap-compacted .resS streams built on demand by slicing only the kept Cubemap
  byte ranges from the mounted WORKERFS .resS files (never loading 2.8 GiB into browser RAM);
- "patched": same-size in-place patched .assets/level* files (streaming audio overlay, Cubemap offset
  compaction, QEM static mesh decimation, static-batch consolidation) verified in streaming 4 MiB chunks
  against encrypted base/asset-patches.bin and streamed into the VPK via zero-copy composite Blobs;
- "pack": the Vita texture substitution pack (radical-textures/manifest.bin + textures.bin), checked
  texture-by-texture against plan.json;
- "required": radical-textures.required (the manifest's SHA-256).
Every generated, patched, trimmed, and copied file is verified by size and SHA-256 against plan.json.
"""

import collections
import gc
import hashlib
import json
import os
import re
import sys
import time
from pathlib import Path

DATA_DIR = "SH_Data"
PLAN_FORMAT = 1
STORE_DIR = "store"
HEX64_RE = re.compile(r"^[0-9a-f]{64}$")
REQUIRED_PACK_MARKER = "radical-textures.required"


class Refused(Exception):
    pass


def setup(stand_ins=None):
    """Installs tools/texture_codecs.py stand-ins for etcpak and texture2ddecoder (and empty astc_encoder /
    fmod_toolkit) in Pyodide or when `stand_ins=True` on desktop Python (for headless/unit tests)."""
    import texture_codecs

    if stand_ins is None:
        stand_ins = sys.platform == "emscripten"
    if stand_ins:
        for name in ("etcpak", "texture2ddecoder", "astc_encoder", "fmod_toolkit"):
            mod = sys.modules.get(name)
            if mod is not None and not (getattr(mod, "__doc__", None) or "").startswith("tools/texture_codecs.py"):
                del sys.modules[name]
        return texture_codecs.install()
    return []


def sha256_file(path, chunk=4 << 20):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(chunk), b""):
            h.update(block)
    return h.hexdigest()


def load_plan(base_dir):
    plan = json.loads((Path(base_dir) / "plan.json").read_text(encoding="utf-8"))
    if plan.get("format") != PLAN_FORMAT:
        raise Refused(f"plan.json format {plan.get('format')!r}, this builder reads {PLAN_FORMAT}")
    return plan


def _index_game_files(root: Path) -> dict[str, Path]:
    """Maps lowercased POSIX paths under `root` to their on-disk Paths, refusing case-folded duplicates."""
    index = {}
    root_path = Path(root)
    if not root_path.is_dir():
        return index
    for p in sorted(root_path.rglob("*")):
        if not p.is_file():
            continue
        rel = p.relative_to(root_path).as_posix()
        low = rel.lower()
        if low in index:
            raise Refused(
                f"game folder contains case-colliding files: "
                f"{index[low].relative_to(root_path).as_posix()!r} and {rel!r}"
            )
        index[low] = p
    return index


def _resolve_game_file(index: dict[str, Path], root: Path, rel: str) -> Path | None:
    direct = Path(root) / rel
    if direct.is_file():
        return direct
    return index.get(rel.replace("\\", "/").lower())


def inspect(game_dir, game_pack_path, site_build):
    """Checks the player's Steam install against the pinned build `site_build` in `game-pack.json`.

    Returns {"ok": True, "build": name} or {"ok": False, "error": why}.
    """
    game = Path(game_dir)
    gp = json.loads(Path(game_pack_path).read_text(encoding="utf-8"))
    game_cfg = gp.get("game") if isinstance(gp, dict) else None
    if not isinstance(game_cfg, dict) or not isinstance(game_cfg.get("builds"), list):
        return {"ok": False, "error": "This site's game-pack.json is malformed. Reload the page."}
    binary = game_cfg.get("binary")
    managed_dir = game_cfg.get("managed_dir")
    if not isinstance(binary, str) or not binary or not isinstance(managed_dir, str) or not managed_dir:
        return {"ok": False, "error": "This site's game-pack.json is incomplete. Reload the page."}
    build = next((b for b in game_cfg["builds"] if isinstance(b, dict) and b.get("name") == site_build), None)
    if build is None:
        return {"ok": False, "error": f"This site's files don't agree ({site_build} isn't in game-pack.json). Reload the page."}
    raw_files = build.get("files")
    bin_sha = build.get("binary")
    if not isinstance(raw_files, dict) or not raw_files or not isinstance(bin_sha, str) or not HEX64_RE.fullmatch(bin_sha):
        return {"ok": False, "error": f"This site's game-pack.json has incomplete pins for {site_build}. Reload the page."}
    expected = dict(raw_files)
    expected[binary] = bin_sha
    managed_prefix = managed_dir.rstrip("/") + "/"
    if not any(k.startswith(managed_prefix) and k.endswith("/Assembly-CSharp.dll") for k in expected):
        return {"ok": False, "error": f"This site's game-pack.json does not pin Assembly-CSharp.dll for {site_build}. Reload the page."}
    for rel, sha in expected.items():
        if not isinstance(rel, str) or not rel or not isinstance(sha, str) or not HEX64_RE.fullmatch(sha):
            return {"ok": False, "error": f"This site's game-pack.json has a malformed pin for {rel!r}. Reload the page."}

    try:
        game_index = _index_game_files(game)
    except Refused as e:
        return {"ok": False, "error": str(e)}

    order = sorted(
        expected,
        key=lambda rel: (not rel.endswith(("Assembly-CSharp.dll", "globalgamemanagers")), rel),
    )
    for rel in order:
        target = _resolve_game_file(game_index, game, rel)
        if target is None or not target.is_file():
            why = f"{rel} is missing"
        elif sha256_file(target) != expected[rel]:
            why = f"{rel} differs"
        else:
            continue
        return {
            "ok": False,
            "error": (
                f"This builder supports {site_build} of SUPERHOT. Your copy doesn't match ({why}). "
                "Verify the game files in Steam (Library, SUPERHOT, Properties, Installed Files) "
                "and select the folder again."
            ),
        }
    return {"ok": True, "build": site_build}


def _texture_records(plan):
    keys = plan["texture_pack"]["fields"]
    return {(r[0], r[1]): dict(zip(keys, r)) for r in plan["texture_pack"]["records"]}


def _check_texture(key, rec, fmt, w, h, mips, texels, info, subst_mod):
    got = {
        "name": info["name"],
        "format": fmt,
        "width": w,
        "height": h,
        "mips": mips,
        "texels_sha256": hashlib.sha256(texels).hexdigest(),
        "source_sha256": info["source_sha256"].hex(),
        "data_size": info["data_size"],
        "inline": info["data_kind"] == subst_mod.INLINE,
        "asset_width": info["width"],
        "asset_height": info["height"],
        "texture_format": info["texture_format"],
        "mip_count": info["mip_count"],
        "complete_image_size": info["complete_image_size"],
        "stream_path": info["stream_path"],
        "data_offset": info["data_offset"],
        "readable": bool(info["readable"]),
    }
    missing_fields = [k for k in got if k not in rec]
    if missing_fields:
        raise Refused(f"{key[0]} {key[1]} ({rec.get('name', '?')}): plan.json missing fields {missing_fields}")
    diff = [f"{k} {got[k]!r} (want {rec.get(k)!r})" for k in got if got[k] != rec[k]]
    if diff:
        raise Refused(f"{key[0]} {key[1]} ({rec['name']}): " + ", ".join(diff))


def _write_checked(path, data, entry):
    sha = hashlib.sha256(data).hexdigest()
    if len(data) != entry["size"] or sha != entry["sha256"]:
        raise Refused(
            f"{entry['path']}: made {len(data)} bytes, SHA-256 {sha[:12]}..., the command-line build has "
            f"{entry['size']} bytes, {entry['sha256'][:12]}..."
        )
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)


def _verify_trimmed_stream(src: Path, keep_size: int, chunk: int = 4 << 20) -> tuple[int, str, str]:
    """Computes `(orig_size, orig_sha256, prefix_sha256)` in one sequential streaming read."""
    orig_size = src.stat().st_size
    if not (0 < keep_size < orig_size):
        raise Refused(f"{src.name}: invalid trimmed size {keep_size} for {orig_size}-byte file")
    h_orig = hashlib.sha256()
    h_pref = hashlib.sha256()
    seen = 0
    with open(src, "rb") as fh:
        for block in iter(lambda: fh.read(chunk), b""):
            h_orig.update(block)
            if seen < keep_size:
                take = block[:keep_size - seen]
                h_pref.update(take)
                seen += len(take)
    return orig_size, h_orig.hexdigest(), h_pref.hexdigest()


def _write_compacted_stream(src: Path, dst: Path, ranges: list) -> bytes:
    """Packs `ranges` `[[old_off, size, new_off], ...]` from `src` into `dst` and returns output bytes."""
    dst.parent.mkdir(parents=True, exist_ok=True)
    pos = 0
    out = bytearray()
    with open(src, "rb") as fin:
        for item in ranges:
            if not isinstance(item, (list, tuple)) or len(item) != 3:
                raise Refused(f"{src.name}: malformed compact-stream range {item!r}")
            old_off, size, new_off = int(item[0]), int(item[1]), int(item[2])
            if old_off < 0 or size <= 0 or new_off < pos:
                raise Refused(f"{src.name}: invalid compact-stream range {(old_off, size, new_off)!r}")
            if new_off > pos:
                out += b"\x00" * (new_off - pos)
                pos = new_off
            fin.seek(old_off)
            chunk = fin.read(size)
            if len(chunk) != size:
                raise Refused(f"{src.name}: short read {len(chunk)} != {size} at {old_off}")
            out += chunk
            pos += size
    data = bytes(out)
    dst.write_bytes(data)
    return data


def build_texture_pack(data_dir, plan, out_dir, log, progress, frac=(0.18, 0.88), only_files=None):
    """Builds SUPERHOT's Vita texture substitution pack from `data_dir` (`SH_Data`), checking every texture
    against `plan.json`."""
    import build_vita_textures as bvt
    import subst

    want = _texture_records(plan)
    pack_spec = plan.get("texture_pack") or {}
    pack_build = pack_spec.get("build")
    if not isinstance(pack_build, str) or not pack_build:
        raise Refused("plan.json is missing texture_pack.build; reload the page")
    want_containers = pack_spec.get("containers")
    if not isinstance(want_containers, list) or not want_containers or not all(isinstance(c, str) and c for c in want_containers):
        raise Refused("plan.json is missing texture_pack.containers; reload the page")
    max_size = int(pack_spec.get("max_size", bvt.VITA_MAX_TEXTURE))
    lightmap_cap = int(pack_spec.get("lightmap_cap", bvt.VITA_MAX_LIGHTMAP))
    alpha8_cap = int(pack_spec.get("alpha8_cap", bvt.VITA_MAX_ALPHA8))

    formats = {
        "DXT1": subst.DXT1, "DXT1A": subst.DXT1A, "DXT5": subst.DXT5,
        "RGBA4444": subst.RGBA4444, "RGBA8": subst.RGBA8, "A8": subst.A8, "R8": subst.R8,
    }
    textures = [
        {"file": f, "path_id": pid, "info": {"data_size": r["data_size"], "readable": False}}
        for (f, pid), r in sorted(want.items())
        if only_files is None or f in only_files
    ]
    jobs = bvt.plan_jobs(textures, Path(data_dir), None, None, max_size, lightmap_cap, alpha8_cap)
    writer = subst.Writer(pack_build, lz4=True)
    total = sum(t["info"]["data_size"] for t in textures) or 1
    done_bytes = 0
    t0 = time.time()
    seen = set()
    by_format = collections.Counter()
    lo, hi = frac
    for i, job in enumerate(jobs):
        for key, info, fmt, w, h, mips, texels, decision in bvt.build_file(job):
            rec = want.get(key)
            if info is None:
                raise Refused(f"{key[0]} {key[1]} ({decision['name']}): not decoded: {decision['error']}")
            if rec is None:
                raise Refused(f"{key[0]} {key[1]} ({decision['name']}): not in the command-line pack")
            _check_texture(key, rec, fmt, w, h, mips, texels, info, subst)
            asset = subst.AssetInfo(**info)
            writer.add(key[0], key[1], asset, formats[fmt], w, h, mips, texels, approved_readable=False)
            seen.add(key)
            by_format[fmt] += len(texels)
            done_bytes += rec["data_size"]
        gc.collect()
        progress(lo + (hi - lo) * done_bytes / total, f"Textures: {len(seen)} of {len(textures)}")
        if i % 4 == 0 or i == len(jobs) - 1:
            log(f"  {i + 1}/{len(jobs)} jobs, {len(seen)} textures ({time.time() - t0:.0f} s)")
    missing = sorted({(t["file"], t["path_id"]) for t in textures} - seen)
    if missing:
        raise Refused(f"{len(missing)} textures of the command-line pack weren't made, first {missing[0]}")
    order = {(r[0], r[1]): i for i, r in enumerate(plan["texture_pack"]["records"])}
    writer.items.sort(key=lambda it: order[(it[0], it[1])])
    manifest = writer.write(out_dir)
    m, digests = subst.verify_pack(manifest)
    if m.build != pack_build:
        raise Refused(f"rebuilt pack build {m.build!r} != expected {pack_build!r}")
    got_containers = [cname for cname, _ in m.containers]
    if got_containers != want_containers:
        raise Refused(f"rebuilt pack containers {got_containers!r} != expected {want_containers!r}")
    return digests[manifest.name], {
        "textures": len(m.textures),
        "containers": got_containers,
        "seconds": round(time.time() - t0, 1),
        "texel_bytes": dict(by_format),
        "stored": sum(s for _, s in m.containers),
    }


def make_livearea(base_dir, out_dir, log=print):
    """Generates LiveArea art from the site's SHA-256-pinned `base/store/` images and `base/livearea.json`."""
    import livearea
    import superhot_livearea

    base = Path(base_dir)
    cfg = superhot_livearea.load_config(base / "livearea.json")
    sources = {}
    for name, (_remote, sha) in cfg["sources"].items():
        p = base / STORE_DIR / name
        if not p.is_file():
            raise Refused(f"the site has no {STORE_DIR}/{name}; reload the page")
        blob = p.read_bytes()
        if hashlib.sha256(blob).hexdigest() != sha:
            raise Refused(f"the site's {STORE_DIR}/{name} isn't the pinned image; reload the page")
        sources[name] = blob
    entries = []
    for name, data in superhot_livearea.make_livearea_files(sources, cfg, log=log).items():
        vpk_name = livearea.FLAT_LIVEAREA_MAP[name]
        dst = Path(out_dir) / vpk_name
        dst.parent.mkdir(parents=True, exist_ok=True)
        dst.write_bytes(data)
        entries.append([vpk_name, "out", str(dst)])
    return entries


def make_trophies(base_dir, out_dir, log=print):
    """Packs `sce_sys/trophy/SPHT00001_00/TROPHY.TRP` from staged `base/trophies.json` + `base/trophy_icons.zip`."""
    import superhot_trophies

    base = Path(base_dir)
    if not (base / "trophies.json").is_file():
        raise Refused("the site has no trophies.json; reload the page")
    trp_bytes = superhot_trophies.build_trp_from_web_base(base, log=log)
    vpk_name = f"sce_sys/trophy/{superhot_trophies.NP_COMM_ID}/TROPHY.TRP"
    dst = Path(out_dir) / vpk_name
    dst.parent.mkdir(parents=True, exist_ok=True)
    dst.write_bytes(trp_bytes)
    return [[vpk_name, "out", str(dst)]]


def build(game_dir, base_dir, out_dir, log=print, progress=lambda f, t: None, only_textures=None):
    """Builds all VPK data, LiveArea art, and trophy entries from the mounted Steam install + decrypted base.

    Returns {"entries": [...], "summary": {...}}.
    """
    import asset_patches

    t_start = time.time()
    game = Path(game_dir)
    steam_data = game / DATA_DIR
    base = Path(base_dir)
    out = Path(out_dir)
    out_data = out / "data"
    plan = load_plan(base)

    entries_by_how = collections.defaultdict(list)
    for e in plan["data"]:
        entries_by_how[e["how"]].append(e)
    allowed = {"game", "trimmed", "compact-stream", "patched", "pack", "required"}
    unknown = set(entries_by_how) - allowed
    if unknown:
        raise Refused(f"plan.json names files this builder can't make ({sorted(unknown)}); reload the page")

    copies = entries_by_how["game"]
    if not copies:
        raise Refused("plan.json has no game entries; reload the page")
    req_paths = [e["path"].lower() for e in entries_by_how["required"]]
    if req_paths != [REQUIRED_PACK_MARKER]:
        raise Refused(f"plan.json must list exactly [{REQUIRED_PACK_MARKER!r}] for required, got {req_paths!r}")

    vpk = []
    summary = {"build": plan["build"]}
    steam_index = _index_game_files(steam_data)

    # 1. Verify untouched SH_Data files in place (streamed directly from disk into VPK).
    progress(0.01, "Checking game files")
    total_copies = sum(e["size"] for e in copies) or 1
    done = 0
    t0 = time.time()
    for e in copies:
        src = _resolve_game_file(steam_index, steam_data, e["path"])
        if src is None or not src.is_file():
            raise Refused(f"{DATA_DIR}/{e['path']} is missing")
        if src.stat().st_size != e["size"] or sha256_file(src) != e["sha256"]:
            raise Refused(f"{DATA_DIR}/{e['path']} doesn't match {plan['build']}")
        done += e["size"]
        progress(0.01 + 0.05 * done / total_copies, "Checking game files")
        rel_in_game = src.relative_to(game).as_posix()
        vpk.append([f"data/{e['path']}", "game", rel_in_game])
    log(f"{len(copies)} untouched game files verified, {total_copies / 2**20:.1f} MiB ({time.time() - t0:.0f} s)")

    # 2. Verify video-tail-trimmed stream files (resources.resource) via single-pass hash; stream as zero-copy slice.
    trimmed = entries_by_how["trimmed"]
    if trimmed:
        progress(0.06, "Checking audio stream")
        t0 = time.time()
        for e in trimmed:
            src = _resolve_game_file(steam_index, steam_data, e["path"])
            if src is None or not src.is_file():
                raise Refused(f"{DATA_DIR}/{e['path']} is missing")
            orig_sz, orig_sha, pref_sha = _verify_trimmed_stream(src, int(e["size"]))
            if orig_sz != e["source_size"] or orig_sha != e["source_sha256"]:
                raise Refused(f"{DATA_DIR}/{e['path']} doesn't match {plan['build']}")
            if pref_sha != e["sha256"]:
                raise Refused(f"{DATA_DIR}/{e['path']}: trimmed prefix hash mismatch")
            rel_in_game = src.relative_to(game).as_posix()
            vpk.append([f"data/{e['path']}", "game-slice", rel_in_game, 0, int(e["size"])])
        log(
            f"{len(trimmed)} trimmed stream(s) verified, "
            f"{sum(e['size'] for e in trimmed) / 2**20:.1f} MiB ({time.time() - t0:.0f} s)"
        )

    # 3. Build Cubemap-compacted .resS streams by reading only kept byte ranges from WORKERFS.
    comp_streams = entries_by_how["compact-stream"]
    if comp_streams:
        progress(0.09, "Compacting cubemap streams")
        t0 = time.time()
        for idx, e in enumerate(comp_streams):
            src = _resolve_game_file(steam_index, steam_data, e["path"])
            if src is None or not src.is_file():
                raise Refused(f"{DATA_DIR}/{e['path']} is missing")
            if src.stat().st_size != e["source_size"]:
                raise Refused(f"{DATA_DIR}/{e['path']} doesn't match {plan['build']} (size mismatch)")
            if e.get("verify_source_sha256", False) and sha256_file(src) != e["source_sha256"]:
                raise Refused(f"{DATA_DIR}/{e['path']} doesn't match {plan['build']}")
            dst = out_data / e["path"]
            data = _write_compacted_stream(src, dst, e.get("ranges") or [])
            if len(data) != e["size"] or hashlib.sha256(data).hexdigest() != e["sha256"]:
                raise Refused(f"compacted {e['path']} doesn't match command-line output")
            vpk.append([f"data/{e['path']}", "out", str(dst)])
            progress(0.09 + 0.04 * (idx + 1) / len(comp_streams), f"Compacting streams: {idx + 1} of {len(comp_streams)}")
        log(
            f"{len(comp_streams)} cubemap streams compacted, "
            f"{sum(e['size'] for e in comp_streams) / 2**20:.1f} MiB ({time.time() - t0:.0f} s)"
        )

    # 4. Verify in-place patched .assets / level* files in streaming 4 MiB chunks (zero full-file RAM copy).
    patched_entries = entries_by_how["patched"]
    patches_archive_path = base / "asset-patches.bin"
    if not patches_archive_path.is_file():
        raise Refused("the site has no asset-patches.bin; reload the page")
    try:
        patches_map = asset_patches.unpack_patches_archive(patches_archive_path.read_bytes())
    except asset_patches.PatchError as exc:
        raise Refused(f"base/asset-patches.bin is damaged: {exc}") from None
    patches_by_lower = {k.lower(): v for k, v in patches_map.items()}
    want_patched_lower = {e["path"].lower() for e in patched_entries}
    if set(patches_by_lower) != want_patched_lower:
        raise Refused("plan.json patched entries do not match base/asset-patches.bin; reload the page")

    if patched_entries:
        progress(0.13, "Verifying asset patches")
        t0 = time.time()
        patch_dir = out / "patches"
        patch_dir.mkdir(parents=True, exist_ok=True)
        total_patched = sum(e["size"] for e in patched_entries) or 1
        done_patched = 0
        for idx, e in enumerate(patched_entries):
            rel = e["path"]
            src = _resolve_game_file(steam_index, steam_data, rel)
            if src is None or not src.is_file():
                raise Refused(f"{DATA_DIR}/{rel} is missing")
            patch_bytes = patches_by_lower[rel.lower()]
            try:
                fsize, src_sha, dst_sha = asset_patches.verify_and_hash_patched_file(src, patch_bytes)
            except asset_patches.PatchError as exc:
                raise Refused(f"{DATA_DIR}/{rel}: {exc}") from None
            if fsize != e["source_size"] or src_sha != e["source_sha256"]:
                raise Refused(f"{DATA_DIR}/{rel} doesn't match {plan['build']}")
            if fsize != e["size"] or dst_sha != e["sha256"]:
                raise Refused(
                    f"patched {rel}: SHA-256 {dst_sha[:12]}... != expected {e['sha256'][:12]}..."
                )
            p_dst = patch_dir / f"{rel}.rshp"
            p_dst.parent.mkdir(parents=True, exist_ok=True)
            p_dst.write_bytes(patch_bytes)
            rel_in_game = src.relative_to(game).as_posix()
            vpk.append([f"data/{rel}", "game-patch", rel_in_game, str(p_dst)])
            done_patched += fsize
            progress(0.13 + 0.05 * done_patched / total_patched, f"Verifying patches: {idx + 1} of {len(patched_entries)}")
        log(
            f"{len(patched_entries)} patched assets verified in stream, "
            f"{total_patched / 2**20:.1f} MiB ({time.time() - t0:.0f} s)"
        )

    # 5. Build Vita texture substitution pack (DXT/A8/RGBA8, 512px lightmaps, 1024px cap).
    pack_dir = out_data / "radical-textures"
    manifest_sha, stats = build_texture_pack(
        steam_data, plan, pack_dir, log, progress, (0.18, 0.94), only_files=only_textures,
    )
    same_manifest = manifest_sha == plan["texture_pack"]["manifest_sha256"]
    summary["texture_pack"] = stats | {"manifest_sha256": manifest_sha, "same_as_command_line": same_manifest}
    log(
        f"texture pack: {stats['textures']} textures, {stats['stored'] / 2**20:.1f} MiB stored, "
        f"manifest {manifest_sha[:12]}... ({'exact match' if same_manifest else 'matching texels & metadata, different LZ4 framing'}; "
        f"{stats['seconds']:.0f} s)"
    )
    expected_pack_paths = {"radical-textures/manifest.bin"} | {f"radical-textures/{c}".lower() for c in stats["containers"]}
    listed_pack_paths = {e["path"].lower() for e in entries_by_how["pack"]}
    if listed_pack_paths != expected_pack_paths:
        raise Refused(
            f"plan.json texture pack entries {sorted(listed_pack_paths)!r} != expected {sorted(expected_pack_paths)!r}"
        )
    for e in entries_by_how["pack"]:
        p = out_data / e["path"]
        if not p.is_file():
            raise Refused(f"the texture pack has no {e['path']}")
        if same_manifest and sha256_file(p) != e["sha256"]:
            raise Refused(f"{e['path']}: doesn't match the command-line pack")
        vpk.append([f"data/{e['path']}", "out", str(p)])
    for e in entries_by_how["required"]:
        p = out_data / e["path"]
        req_bytes = (manifest_sha + "\n").encode("ascii")
        if same_manifest:
            _write_checked(p, req_bytes, e)
        else:
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_bytes(req_bytes)
        vpk.append([f"data/{e['path']}", "out", str(p)])

    # 6. LiveArea artwork from pinned store images.
    progress(0.95, "LiveArea art")
    vpk += make_livearea(base, out, log)

    # 7. Native PS Vita trophies (TROPHY.TRP).
    progress(0.98, "PS Vita trophies")
    trophy_entries = make_trophies(base, out, log)
    vpk += trophy_entries
    summary["trophies"] = {
        "path": trophy_entries[0][0],
        "bytes": os.path.getsize(trophy_entries[0][2]),
    }

    names = [v[0] for v in vpk]
    dup = [n for n, c in collections.Counter(n.lower() for n in names).items() if c > 1]
    if dup:
        raise Refused(f"two files named {dup[0]}")
    summary["seconds"] = round(time.time() - t_start, 1)
    summary["data_bytes"] = sum(os.path.getsize(v[2]) if v[1] == "out" else 0 for v in vpk)
    progress(1.0, "Ready to save the VPK")
    return {"entries": vpk, "summary": summary}
