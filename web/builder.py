# Layout after xob0t/mrb-radical's web/builder.py and xob0t/rubinite-radical's web/builder.py (MIT, (c) 2026 xob0t).
"""Builds SUPERHOT's PS Vita data, texture pack, cg-jobs.bin, LiveArea art, and 25-trophy TRP
100% client-side in the browser from the player's own Steam or GOG copy of the game (zero encryption,
zero hosted plan.json / asset-patches.bin / cg-jobs.bin / eboot.bin).

web/worker.js runs this under Pyodide next to:
- tools/build_vita_textures.py, tools/texture_codecs.py, tools/asset_patches.py
- tools/stream_audio.py, tools/compact_vita_streams.py, tools/decimate_vita_meshes.py,
  tools/consolidate_vita_static_batches.py
- tools/superhot_livearea.py, tools/superhot_trophies.py
- Radical's tools/texture-subst/{subst, texture_fallback}.py, tools/web-builder/{cg_jobs, livearea, trp}.py,
  and tools/recovered/{unityfs, engine_classes}.py
- UnityPy's pure-Python reader + tpk_ar (unpacked from py/packages.zip)

What it produces matches scripts/vita/stage_data.py + scripts/vita/build.py for app0:/data:
- "pack": Vita texture substitution pack (radical-textures/manifest.bin + textures.bin) + required marker;
- "compact-stream": Cubemap-compacted .resS streams built on demand by slicing only kept Cubemap byte ranges
  from WORKERFS (never loading 3 GiB into browser RAM);
- "trimmed": video-tail-trimmed resources.resource streamed as a zero-copy File.slice();
- "game-patch": same-size in-place sparse RSHP patches computed client-side (36 streaming audio clips,
  Cubemap m_StreamData.offset compaction, QEM mesh decimation via qem_decimate.wasm, and level* static
  batch consolidation) without buffering 334 MiB resources.assets in browser RAM;
- "game": untouched SH_Data files streamed straight from player disk;
- "cg-jobs.bin": first-launch shader compilation jobs (1,907 jobs) generated client-side from SH_Data;
- LiveArea art and 25-trophy TROPHY.TRP.
"""

import collections
import gc
import hashlib
import json
import os
import re
import shutil
import struct
import sys
import time
from pathlib import Path

DATA_DIR = "SH_Data"
LEFT_OUT_DIRS = ("Managed", "Plugins", "FFMPEGEncoding")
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


def _resolve_game_file(index: dict[str, Path], _root: Path, rel: str) -> Path | None:
    return index.get(rel.replace("\\", "/").lower())


def _read_build_settings_scene_count(ggm_path: Path) -> int:
    """Reads Unity BuildSettings (ClassID 141) scene count from globalgamemanagers."""
    import UnityPy

    env = UnityPy.load(ggm_path.read_bytes())
    for obj in env.objects:
        if obj.type.name == "BuildSettings" or obj.class_id == 141:
            d = obj.read_typetree()
            scenes = d.get("scenes")
            if isinstance(scenes, list) and len(scenes) > 0:
                return len(scenes)
    raise Refused(f"{ggm_path.name}: missing or empty BuildSettings scene list")


def _read_serialized_externals(path: Path) -> list[str]:
    """Reads external serialized-file dependencies from a Unity serialized file header/metadata only."""
    import struct
    from UnityPy.files import SerializedFile
    from UnityPy.streams import EndianBinaryReader

    with open(path, "rb") as fh:
        hdr = fh.read(48)
        if len(hdr) < 20:
            raise ValueError("truncated serialized file")
        meta_size, file_size, version, data_offset = struct.unpack(">IIII", hdr[:16])
        if version >= 22:
            if len(hdr) < 48:
                raise ValueError("truncated v22 serialized header")
            meta_size, file_size, data_offset = struct.unpack(">IQQ", hdr[20:40])
            read_len = max(48 + meta_size, min(file_size, data_offset))
        else:
            read_len = max(20 + meta_size, min(file_size, data_offset))
        fh.seek(0)
        buf = fh.read(min(read_len, 64 << 20))
    sf = SerializedFile(EndianBinaryReader(buf))
    return [getattr(ext, "path", "") or "" for ext in getattr(sf, "externals", ())]


def _validate_install_data_inventory(game_index: dict[str, Path], game: Path) -> str | None:
    """Checks required SH_Data serialized files, all BuildSettings scenes (level0..level{N-1}),
    and their transitive serialized external dependencies (e.g. sharedassets*.assets)."""
    for rel in (
        f"{DATA_DIR}/globalgamemanagers",
        f"{DATA_DIR}/globalgamemanagers.assets",
        f"{DATA_DIR}/resources.assets",
        f"{DATA_DIR}/Resources/unity_builtin_extra",
        f"{DATA_DIR}/Resources/unity default resources",
    ):
        target = _resolve_game_file(game_index, game, rel)
        if target is None or not target.is_file():
            return f"{rel} is missing"
    ggm = _resolve_game_file(game_index, game, f"{DATA_DIR}/globalgamemanagers")
    try:
        scene_count = _read_build_settings_scene_count(ggm)
    except Exception as exc:  # noqa: BLE001
        return f"{DATA_DIR}/globalgamemanagers could not be parsed ({exc})"

    queue = [
        "globalgamemanagers",
        "globalgamemanagers.assets",
        "resources.assets",
        *(f"level{idx}" for idx in range(scene_count)),
    ]
    seen: set[str] = set()
    while queue:
        sub = queue.pop()
        low = sub.lower()
        if low in seen:
            continue
        seen.add(low)
        rel = f"{DATA_DIR}/{sub}"
        target = _resolve_game_file(game_index, game, rel)
        if target is None or not target.is_file():
            return f"{rel} is missing"
        try:
            exts = _read_serialized_externals(target)
        except Exception as exc:  # noqa: BLE001
            return f"{rel} could not be parsed ({exc})"
        for ep in exts:
            ep = ep.replace("\\", "/")
            if not ep or ep.lower().startswith("library/"):
                continue
            if ep.lower().startswith("resources/"):
                dep = "Resources/" + ep.split("/", 1)[1]
                if dep.lower() not in seen:
                    queue.append(dep)
            elif "/" not in ep:
                if ep.lower() not in seen:
                    queue.append(ep)
    return None


def inspect(game_dir, game_pack_path, site_build=None):
    """Checks the player's install (Steam or GOG) against supported builds in `game-pack.json`.

    `site_build` may be `None` (all builds in `game-pack.json`), a single build name string, or an
    iterable of build names from `base-manifest.json`'s `builds` list.
    Returns {"ok": True, "build": matched_name} or {"ok": False, "error": why}.
    """
    if hasattr(site_build, "to_py"):
        site_build = site_build.to_py()
    game = Path(game_dir)
    gp = json.loads(Path(game_pack_path).read_text(encoding="utf-8"))
    game_cfg = gp.get("game") if isinstance(gp, dict) else None
    if not isinstance(game_cfg, dict) or not isinstance(game_cfg.get("builds"), list) or not game_cfg["builds"]:
        return {"ok": False, "error": "This site's game-pack.json is malformed. Reload the page."}
    binary = game_cfg.get("binary")
    managed_dir = game_cfg.get("managed_dir")
    if not isinstance(binary, str) or not binary or not isinstance(managed_dir, str) or not managed_dir:
        return {"ok": False, "error": "This site's game-pack.json is incomplete. Reload the page."}

    by_name = {}
    for b in game_cfg["builds"]:
        if isinstance(b, dict) and isinstance(b.get("name"), str) and b["name"]:
            by_name[b["name"]] = b

    if site_build is None:
        candidates = list(game_cfg["builds"])
    elif isinstance(site_build, str):
        build = by_name.get(site_build)
        if build is None:
            return {"ok": False, "error": f"This site's files don't agree ({site_build} isn't in game-pack.json). Reload the page."}
        candidates = [build]
    else:
        try:
            wanted = list(site_build)
        except TypeError:
            return {"ok": False, "error": "This site's manifest has an invalid builds list. Reload the page."}
        if not wanted or not all(isinstance(n, str) and n for n in wanted) or len(set(wanted)) != len(wanted):
            return {"ok": False, "error": "This site's manifest has an invalid builds list. Reload the page."}
        missing = [n for n in wanted if n not in by_name]
        if missing:
            return {"ok": False, "error": f"This site's files don't agree ({', '.join(missing)} isn't in game-pack.json). Reload the page."}
        candidates = [by_name[n] for n in wanted]

    managed_prefix = managed_dir.rstrip("/") + "/"
    validated = []
    for build in candidates:
        bname = build.get("name") if isinstance(build, dict) else None
        raw_files = build.get("files") if isinstance(build, dict) else None
        bin_sha = build.get("binary") if isinstance(build, dict) else None
        if (not isinstance(bname, str) or not bname or not isinstance(raw_files, dict)
                or not raw_files or not isinstance(bin_sha, str) or not HEX64_RE.fullmatch(bin_sha)):
            return {"ok": False, "error": f"This site's game-pack.json has incomplete pins for {bname}. Reload the page."}
        expected = dict(raw_files)
        expected[binary] = bin_sha
        if not any(k.startswith(managed_prefix) and k.endswith("/Assembly-CSharp.dll") for k in expected):
            return {"ok": False, "error": f"This site's game-pack.json does not pin Assembly-CSharp.dll for {bname}. Reload the page."}
        for rel, sha in expected.items():
            if not isinstance(rel, str) or not rel or not isinstance(sha, str) or not HEX64_RE.fullmatch(sha):
                return {"ok": False, "error": f"This site's game-pack.json has a malformed pin for {rel!r}. Reload the page."}
        validated.append((bname, expected))

    try:
        game_index = _index_game_files(game)
    except Refused as e:
        return {"ok": False, "error": str(e)}

    sha_cache: dict[str, str] = {}

    def cached_sha(path: Path) -> str:
        key = str(path)
        got = sha_cache.get(key)
        if got is None:
            got = sha256_file(path)
            sha_cache[key] = got
        return got

    matched_name = None
    best_mismatch = None  # (matched_count, present_count, bname, why)
    for bname, expected in validated:
        order = sorted(
            expected,
            key=lambda rel: (not rel.endswith(("Assembly-CSharp.dll", "globalgamemanagers")), rel),
        )
        matched_count = 0
        why = None
        for rel in order:
            target = _resolve_game_file(game_index, game, rel)
            if target is None or not target.is_file():
                why = f"{rel} is missing"
                break
            if cached_sha(target) != expected[rel]:
                why = f"{rel} differs"
                break
            matched_count += 1
        if why is None:
            matched_name = bname
            break
        present_count = sum(1 for rel in expected if _resolve_game_file(game_index, game, rel) is not None)
        cand_score = (matched_count, present_count, bname, why)
        if best_mismatch is None or cand_score[:2] > best_mismatch[:2]:
            best_mismatch = cand_score

    if matched_name is None:
        supported = " or ".join(bname for bname, _ in validated)
        why = best_mismatch[3] if best_mismatch is not None else "no supported build matched"
        return {
            "ok": False,
            "error": (
                f"This builder supports {supported} of SUPERHOT. Your copy doesn't match ({why}). "
                "Verify the game files in Steam (Library, SUPERHOT, Properties, Installed Files) "
                "or GOG Galaxy (Manage Installation, Verify / Repair) and select the folder again."
            ),
        }

    missing_why = _validate_install_data_inventory(game_index, game)
    if missing_why is not None:
        return {
            "ok": False,
            "error": (
                f"Your SUPERHOT installation is incomplete ({missing_why}). "
                "Verify the game files in Steam (Library, SUPERHOT, Properties, Installed Files) "
                "or GOG Galaxy (Manage Installation, Verify / Repair) and select the folder again."
            ),
        }
    return {"ok": True, "build": matched_name}


def scan_aot_hints(game_dir):
    """Scans SH_Data for RadicalDn2Cpp's engine-classes.txt (~0.04s)."""
    import engine_classes

    steam_data = Path(game_dir) / DATA_DIR
    names, unreadable = engine_classes.scan(steam_data)
    if unreadable:
        first_name, why = unreadable[0]
        raise Refused(f"failed to read {first_name} while scanning engine classes: {why}")
    ec_text = "\n".join(sorted(names)) + ("\n" if names else "")
    return {
        "engine_classes": ec_text.encode("utf-8"),
        "engine_class_count": len(names),
    }


def _eligible_texture_entry(entry) -> bool:
    info = entry.get("info") or {}
    return (
        not bool(info.get("readable", False))
        and int(info.get("width", 0)) > 0
        and int(info.get("height", 0)) > 0
    )


def _write_compacted_stream(src: Path, dst: Path, ranges: list) -> bytes:
    """Packs `ranges` `[(old_off, size, new_off), ...]` from `src` into `dst` and returns output bytes."""
    dst.parent.mkdir(parents=True, exist_ok=True)
    pos = 0
    out = bytearray()
    with open(src, "rb") as fin:
        for item in ranges:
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


def build_texture_pack(data_dir, build_name, inv, out_dir, log, progress, frac=(0.04, 0.56), only_files=None):
    """Builds SUPERHOT's Vita texture substitution pack directly from `SH_Data` (zero plan.json needed)."""
    import build_vita_textures as bvt
    import subst

    formats = {
        "DXT1": subst.DXT1, "DXT1A": subst.DXT1A, "DXT5": subst.DXT5,
        "RGBA4444": subst.RGBA4444, "RGBA8": subst.RGBA8, "A8": subst.A8, "R8": subst.R8,
    }
    textures = [
        t for t in inv.get("textures", ())
        if _eligible_texture_entry(t) and (only_files is None or t["file"] in only_files)
    ]
    jobs = bvt.plan_jobs(
        textures, Path(data_dir), None, None,
        bvt.VITA_MAX_TEXTURE, bvt.VITA_MAX_LIGHTMAP, bvt.VITA_MAX_ALPHA8,
    )
    writer = subst.Writer(build_name, lz4=True)
    total = sum(int(t["info"].get("data_size", 0)) for t in textures) or 1
    done_bytes = 0
    t0 = time.time()
    seen = set()
    by_format = collections.Counter()
    lo, hi = frac
    for i, job in enumerate(jobs):
        for key, info, fmt, w, h, mips, texels, decision in bvt.iter_file(job):
            if info is None:
                raise Refused(f"{key[0]} {key[1]} ({decision.get('name', '?')}): not decoded: {decision.get('error')}")
            asset = subst.AssetInfo(**info)
            writer.add(key[0], key[1], asset, formats[fmt], w, h, mips, texels, approved_readable=False)
            seen.add(key)
            by_format[fmt] += len(texels)
            done_bytes += int(info.get("data_size", 0))
        gc.collect()
        progress(lo + (hi - lo) * min(1.0, done_bytes / total), f"Textures: {len(seen)} of {len(textures)}")
        if i % 4 == 0 or i == len(jobs) - 1:
            log(f"  {i + 1}/{len(jobs)} jobs, {len(seen)} textures ({time.time() - t0:.0f} s)")

    writer.items.sort(key=lambda it: (it[0], it[1]))
    manifest_path = writer.write(out_dir)
    m, digests = subst.verify_pack(manifest_path)
    return m, digests[manifest_path.name], {
        "textures": len(m.textures),
        "containers": [cname for cname, _ in m.containers],
        "seconds": round(time.time() - t0, 1),
        "texel_bytes": dict(by_format),
        "stored": sum(s for _, s in m.containers),
    }


def make_cg_jobs(data_dir, base_dir, out_dir, log=print):
    """Generates app0:cg-jobs.bin client-side from SH_Data + base/builtin-cg.json + base/cg/cg-programs.txt."""
    import cg_jobs

    t0 = time.time()
    base = Path(base_dir)
    builtin_path = base / "builtin-cg.json"
    cg_manifest = base / "cg" / "cg-programs.txt"
    if not builtin_path.is_file():
        raise Refused("the site has no builtin-cg.json; reload the page")
    if not cg_manifest.is_file():
        raise Refused("the site has no cg/cg-programs.txt; reload the page")
    catalog = cg_jobs.load_builtin_cg(json.loads(builtin_path.read_text(encoding="utf-8")))
    jobs = cg_jobs.generate_cg_jobs_from_data_dir(Path(data_dir), builtin_cg=catalog, cg_manifest=cg_manifest)
    blob = cg_jobs.encode_cg_jobs(jobs)
    dst = Path(out_dir) / "cg-jobs.bin"
    dst.parent.mkdir(parents=True, exist_ok=True)
    dst.write_bytes(blob)
    log(f"cg-jobs.bin: {len(jobs)} shader jobs, {len(blob) / 2**20:.2f} MiB ({time.time() - t0:.1f} s)")
    return [["cg-jobs.bin", "out", str(dst)]], {"jobs": len(jobs), "bytes": len(blob)}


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


def _list_sh_data_files(steam_data: Path) -> list[tuple[str, Path]]:
    """Lists all SH_Data files matching scripts/vita/stage_data.py exclusions (Managed/Plugins/FFMPEG/mp4)."""
    out = []
    for dirpath, dirnames, filenames in os.walk(steam_data):
        d = Path(dirpath)
        if d == steam_data:
            dirnames[:] = [n for n in dirnames if n not in LEFT_OUT_DIRS]
        dirnames.sort()
        for n in sorted(filenames):
            rel = (d / n).relative_to(steam_data).as_posix()
            low = rel.lower()
            if low.startswith("streamingassets/") and low.endswith(".mp4"):
                continue
            out.append((rel, d / n))
    return out


def split_texture_work(work_plan: dict, count: int) -> list[dict]:
    """LPT-partitions distinct texture-bearing files across `count` workers by total source byte size."""
    count = max(1, int(count))
    weights: dict[str, int] = {}
    for entry in work_plan.get("textures", ()):
        if not _eligible_texture_entry(entry):
            continue
        fname = entry["file"]
        weights[fname] = weights.get(fname, 0) + int((entry.get("info") or {}).get("data_size", 0))
    buckets = [{"files": [], "weight": 0} for _ in range(count)]
    for fname, w in sorted(weights.items(), key=lambda kv: (-kv[1], kv[0])):
        target = min(range(count), key=lambda idx: (buckets[idx]["weight"], idx))
        buckets[target]["files"].append(fname)
        buckets[target]["weight"] += w
    return [{"files": b["files"]} for b in buckets]


def prepare_part(game_dir, out_dir, index, count, work_plan_json, log, progress):
    """Packs textures for one disjoint LPT-scheduled worker slice into `<out_dir>/part-<index>`."""
    work_plan = json.loads(work_plan_json)
    names = set(split_texture_work(work_plan, count)[index]["files"])
    if not names:
        progress(1.0, "Batch complete")
        return []
    steam_data = Path(game_dir) / DATA_DIR
    pack_dir = Path(out_dir) / f"part-{index}"
    _, _, stats = build_texture_pack(
        steam_data, work_plan["build"], work_plan, pack_dir, log, progress, (0.0, 1.0), only_files=names,
    )
    gc.collect()
    progress(1.0, "Batch complete")
    return [str(pack_dir / name) for name in ["manifest.bin", *stats["containers"]]]


def merge_parts(build_name, expected_textures, out_dir, count, progress):
    """Consumes temporary worker packs without recompressing LZ4 blocks, preserving sorted manifest order."""
    import subst

    t0 = time.time()
    out = Path(out_dir)
    pack_dir = out / "data" / subst.DEFAULT_FOLDER
    writer = subst.Writer(build_name, lz4=True)
    expected = {(t["file"], t["path_id"]) for t in expected_textures}
    by_format = collections.Counter()
    try:
        for i in range(count):
            folder = out / f"part-{i}"
            if not folder.exists():
                continue
            manifest = subst.read_manifest((folder / "manifest.bin").read_bytes())
            if manifest.build != writer.build or [name for name, _ in manifest.containers] != [subst.CONTAINER]:
                raise Refused(f"unexpected texture pack from worker {i + 1}")
            with (folder / subst.CONTAINER).open("rb") as f:
                for r in manifest.textures:
                    key = (r.file, r.path_id)
                    if key not in expected:
                        raise Refused(f"unexpected or duplicate texture {r.file} {r.path_id}")
                    expected.remove(key)
                    f.seek(r.offset)
                    block = f.read(r.stored_size)
                    if len(block) != r.stored_size or hashlib.sha256(block).digest() != r.sha256:
                        raise Refused(f"damaged texture {r.file} {r.path_id} from worker {i + 1}")
                    writer.add_stored(
                        r.file, r.path_id, r.asset, r.fmt, r.width, r.height, r.mips,
                        block, r.codec, layout=r.layout, approved_readable=r.asset.readable,
                    )
                    by_format[subst.FORMAT_NAMES[r.fmt]] += r.texel_bytes
            (folder / subst.CONTAINER).unlink()
            (folder / "manifest.bin").unlink()
            folder.rmdir()
            progress(0.02 + 0.04 * (i + 1) / max(1, count), "Joining texture packs")
        if expected:
            raise Refused(f"{len(expected)} missing textures from workers")
    finally:
        for i in range(count):
            folder = out / f"part-{i}"
            if folder.exists():
                shutil.rmtree(folder, ignore_errors=True)
    writer.items.sort(key=lambda it: (it[0], it[1]))
    manifest_path = writer.write(pack_dir)
    m, digests = subst.verify_pack(manifest_path)
    return m, digests[manifest_path.name], {
        "textures": len(m.textures),
        "containers": [cname for cname, _ in m.containers],
        "seconds": round(time.time() - t0, 1),
        "texel_bytes": dict(by_format),
        "stored": sum(s for _, s in m.containers),
    }


def check_inputs(game_dir, base_dir, build_name, log, progress, metadata=None):
    """Scans SH_Data inventory once (shared by texture pack + stream compaction) and validates referenced streams."""
    import subst

    t_start = time.time()
    game = Path(game_dir)
    steam_data = game / DATA_DIR
    base = Path(base_dir)
    if not (steam_data / "globalgamemanagers").is_file():
        raise Refused(f"{DATA_DIR}/globalgamemanagers is missing")
    if not build_name:
        gp_path = base / "game-pack.json"
        if gp_path.is_file():
            verdict = inspect(game_dir, gp_path)
            if verdict.get("ok"):
                build_name = verdict["build"]
            else:
                gp = json.loads(gp_path.read_text(encoding="utf-8"))
                build_name = gp["game"]["builds"][0]["name"]
        else:
            raise Refused("build_name is required when base/game-pack.json is absent")

    progress(0.01, "Scanning SH_Data texture & stream inventory")
    t0 = time.time()
    inv = subst.inventory(steam_data)
    top_sizes = {p.name.lower(): p.stat().st_size for p in steam_data.iterdir() if p.is_file()}
    missing_streams = set()
    max_stream_end: dict[str, int] = {}
    for s in inv.get("streams", ()):
        key = subst.stream_key(s["path"])
        if key not in top_sizes:
            missing_streams.add(key)
            continue
        off = int(s["offset"])
        sz = int(s["size"])
        if off < 0 or sz < 0:
            raise Refused(f"Corrupt stream reference for {key} (offset={off}, size={sz})")
        end_pos = off + sz
        if end_pos > max_stream_end.get(key, 0):
            max_stream_end[key] = end_pos
    if missing_streams:
        missing_list = sorted(missing_streams)
        raise Refused(
            f"Incomplete SUPERHOT install: missing referenced stream file(s): {', '.join(missing_list[:5])}"
        )
    truncated_streams = [
        f"{key} ({top_sizes[key]} < {req_end} bytes)"
        for key, req_end in sorted(max_stream_end.items())
        if top_sizes[key] < req_end
    ]
    if truncated_streams:
        raise Refused(
            f"Incomplete SUPERHOT install: truncated stream file(s): {', '.join(truncated_streams[:5])}"
        )
    log(f"inventory: {len(inv.get('textures', ()))} textures scanned ({time.time() - t0:.1f} s)")

    if metadata is None:
        metadata = scan_aot_hints(game_dir)

    eligible_textures = [t for t in inv.get("textures", ()) if _eligible_texture_entry(t)]
    compact_textures = [
        {
            "file": t["file"],
            "path_id": t["path_id"],
            "info": {
                "readable": False,
                "width": int(t["info"]["width"]),
                "height": int(t["info"]["height"]),
                "data_size": int(t["info"].get("data_size", 0)),
            },
        }
        for t in eligible_textures
    ]
    plan_json = json.dumps({"build": build_name, "textures": compact_textures}, separators=(",", ":"))
    return {
        "t_start": t_start,
        "game": game,
        "steam_data": steam_data,
        "base": base,
        "build_name": build_name,
        "inv": inv,
        "eligible_textures": eligible_textures,
        "worker_plan_json": plan_json,
        "metadata": metadata,
    }


def worker_plan_json(inputs):
    return inputs["worker_plan_json"]


def prepare_coordinator_work(inputs, out_dir, log, run_cg_jobs=True):
    """Runs independent cg-jobs.bin, LiveArea art, and trophy generation on the coordinator while helpers pack textures."""
    out = Path(out_dir)
    if run_cg_jobs:
        inputs["cg_jobs"] = make_cg_jobs(inputs["steam_data"], inputs["base"], out, log=log)
    inputs["art"] = (
        make_livearea(inputs["base"], out, log),
        make_trophies(inputs["base"], out, log),
    )


def finish_build(
    inputs,
    out_dir,
    log=print,
    progress=lambda f, t: None,
    parts=0,
    only_textures=None,
    qem_runner=None,
    run_mesh_decimation=True,
    run_static_batch=True,
    run_cg_jobs=True,
):
    """Finalizes VPK data preparation using worker texture packs when `parts > 0`, or serial execution otherwise."""
    import asset_patches
    import compact_vita_streams
    import consolidate_vita_static_batches
    import decimate_vita_meshes
    import stream_audio
    import subst

    t_start = inputs["t_start"]
    game = inputs["game"]
    steam_data = inputs["steam_data"]
    base = inputs["base"]
    build_name = inputs["build_name"]
    inv = inputs["inv"]
    out = Path(out_dir)
    out_data = out / "data"

    vpk = []
    summary = {"build": build_name}

    # 2. Build or merge Vita texture substitution pack (DXT/A8/RGBA8, 512px lightmaps, 1024px cap).
    pack_dir = out_data / subst.DEFAULT_FOLDER
    if parts:
        manifest, manifest_sha, tex_stats = merge_parts(
            build_name, inputs["eligible_textures"], out, parts, progress,
        )
    else:
        manifest, manifest_sha, tex_stats = build_texture_pack(
            steam_data, build_name, inv, pack_dir, log, progress, (0.04, 0.56), only_files=only_textures,
        )
    summary["texture_pack"] = tex_stats | {"manifest_sha256": manifest_sha}
    log(
        f"texture pack: {tex_stats['textures']} textures, {tex_stats['stored'] / 2**20:.1f} MiB stored, "
        f"manifest {manifest_sha[:12]}... ({tex_stats['seconds']:.0f} s)"
    )
    vpk.append([f"data/{subst.DEFAULT_FOLDER}/manifest.bin", "out", str(pack_dir / "manifest.bin")])
    for cname in tex_stats["containers"]:
        vpk.append([f"data/{subst.DEFAULT_FOLDER}/{cname}", "out", str(pack_dir / cname)])
    req_path = out_data / REQUIRED_PACK_MARKER
    req_path.parent.mkdir(parents=True, exist_ok=True)
    req_path.write_bytes((manifest_sha + "\n").encode("ascii"))
    vpk.append([f"data/{REQUIRED_PACK_MARKER}", "out", str(req_path)])

    # 3. Plan Cubemap .resS compaction + resources.resource video-tail trimming.
    p_base = 0.08 if parts else 0.57
    p_scale = (1.0 - p_base) / 0.43 if parts else 1.0
    p_at = lambda f: p_base + (f - 0.57) * p_scale  # noqa: E731

    progress(p_at(0.57), "Compacting cubemap streams")
    t0 = time.time()
    skippable = subst.skippable_streams(manifest, inv)
    skip_lower = {s.lower() for s in skippable}
    cplan, tplan = compact_vita_streams.plan_compaction(manifest, inv, steam_data, skippable)
    inputs["inv"] = None
    del inv
    gc.collect()

    compacted_streams_lower = set()
    for idx, item in enumerate(cplan):
        sname = item["stream_name"]
        compacted_streams_lower.add(sname.lower())
        src = steam_data / sname
        dst = out_data / sname
        _write_compacted_stream(src, dst, item["ranges"])
        vpk.append([f"data/{sname}", "out", str(dst)])
        progress(p_at(0.57 + 0.04 * (idx + 1) / max(1, len(cplan))), f"Compacting streams: {idx + 1} of {len(cplan)}")

    trimmed_by_lower = {}
    for item in tplan:
        sname = item["stream_name"]
        trimmed_by_lower[sname.lower()] = int(item["keep_size"])
        src = steam_data / sname
        rel_in_game = src.relative_to(game).as_posix()
        vpk.append([f"data/{sname}", "game-slice", rel_in_game, 0, int(item["keep_size"])])
    log(
        f"streams: {len(skip_lower)} skipped, {len(compacted_streams_lower)} compacted, "
        f"{len(trimmed_by_lower)} trimmed ({time.time() - t0:.1f} s)"
    )

    # 4. Compose sparse in-place RSHP patches in O(file) RAM (never buffering 334 MiB resources.assets).
    sparse_by_file: dict[str, dict[int, bytes]] = {}

    # 4a. Streaming audio overlay on resources.assets (36 large AudioClips -> Streaming).
    res_path = steam_data / "resources.assets"
    if res_path.is_file():
        audio_offs = stream_audio.read_offsets(res_path)
        if audio_offs:
            sparse_by_file["resources.assets"] = {off: struct.pack("<i", 2) for off in audio_offs}
            log(f"audio overlay: {len(audio_offs)} clips set to streaming in resources.assets")

    # 4b. Cubemap m_StreamData.offset sparse edits.
    cubemaps_by_file: dict[str, list[dict]] = {}
    for item in cplan:
        for c in item["cubemaps"]:
            cubemaps_by_file.setdefault(c["file"], []).append(c)
    for fname, cbs in sorted(cubemaps_by_file.items()):
        edits = compact_vita_streams.compute_cubemap_sparse_edits(steam_data / fname, cbs)
        sparse_by_file.setdefault(fname, {}).update(edits)

    # 4c. QEM static mesh decimation via qem_decimate.wasm (or native helper in desktop tests).
    if run_mesh_decimation:
        progress(p_at(0.62), "Decimating static meshes (QEM)")
        t0 = time.time()
        dec_edits, dec_stats = decimate_vita_meshes.plan_decimation_sparse(
            steam_data,
            qem_runner=qem_runner,
            on_file=lambda idx_f, total_f, fn: progress(
                p_at(0.62 + 0.16 * idx_f / max(1, total_f)),
                f"Decimating meshes ({idx_f + 1}/{total_f}): {fn}",
            ),
        )
        for fname, edits in dec_edits.items():
            sparse_by_file.setdefault(fname, {}).update(edits)
        summary["decimation"] = dec_stats
        log(
            f"mesh decimation: {dec_stats['files']} files, {dec_stats['meshes']} meshes, "
            f"{dec_stats['tris_before']} -> {dec_stats['tris_after']} tris ({time.time() - t0:.1f} s)"
        )
        gc.collect()

    # 4d. Static-batch consolidation on level* files (each <= 9 MiB) + emit RSHP patch files.
    progress(p_at(0.79), "Consolidating level static batches")
    t0 = time.time()
    patch_dir = out / "patches"
    patch_dir.mkdir(parents=True, exist_ok=True)
    raw_patches: dict[str, bytes] = {}
    con_levels = 0
    con_draws_saved = 0

    if run_static_batch:
        level_files = sorted(
            p for p in steam_data.iterdir()
            if p.is_file() and p.name.startswith("level") and "." not in p.name
        )
        for idx_l, p in enumerate(level_files):
            orig = p.read_bytes()
            cur = orig
            if p.name in sparse_by_file:
                p0 = asset_patches.encode_sparse_edits(len(orig), sparse_by_file[p.name])
                cur = asset_patches.apply_patch_bytes(orig, p0)
            patched_lvl, lsum = consolidate_vita_static_batches.consolidate_level_bytes(cur, steam_data, p.name)
            if lsum["draws_saved"] > 0:
                raw_patches[p.name] = asset_patches.encode_patch(orig, patched_lvl)
                con_levels += 1
                con_draws_saved += int(lsum["draws_saved"])
            progress(
                p_at(0.79 + 0.08 * (idx_l + 1) / max(1, len(level_files))),
                f"Consolidating static batches ({idx_l + 1}/{len(level_files)})",
            )
        summary["consolidation"] = {"levels": con_levels, "draws_saved": con_draws_saved}
        log(f"static batch consolidation: {con_levels} levels, {con_draws_saved} draws saved ({time.time() - t0:.1f} s)")
        gc.collect()

    patched_lower = set()
    all_patched_names = sorted(set(sparse_by_file) | set(raw_patches))
    for fname in all_patched_names:
        src = steam_data / fname
        if fname in raw_patches:
            patch_bytes = raw_patches[fname]
        else:
            patch_bytes = asset_patches.encode_sparse_edits(src.stat().st_size, sparse_by_file[fname])
        p_dst = patch_dir / f"{fname}.rshp"
        p_dst.parent.mkdir(parents=True, exist_ok=True)
        p_dst.write_bytes(patch_bytes)
        rel_in_game = src.relative_to(game).as_posix()
        vpk.append([f"data/{fname}", "game-patch", rel_in_game, str(p_dst)])
        patched_lower.add(fname.lower())
    log(f"sparse asset patches: {len(all_patched_names)} files prepared in stream")

    # 5. Add all remaining untouched SH_Data files as direct zero-copy disk streams.
    untouched = 0
    for rel, src in _list_sh_data_files(steam_data):
        low = rel.lower()
        if "/" not in rel and (
            low in skip_lower
            or low in compacted_streams_lower
            or low in trimmed_by_lower
            or low in patched_lower
        ):
            continue
        rel_in_game = src.relative_to(game).as_posix()
        vpk.append([f"data/{rel}", "game", rel_in_game])
        untouched += 1
    summary["untouched_files"] = untouched

    # 6. First-launch shader jobs (cg-jobs.bin) generated client-side.
    # Serial fallback clears /out, including any speculative coordinator outputs.
    if run_cg_jobs:
        progress(p_at(0.88), "Preparing shader compilation jobs (cg-jobs.bin)")
        if parts and "cg_jobs" in inputs and Path(inputs["cg_jobs"][0][0][2]).is_file():
            cg_entries, cg_stats = inputs["cg_jobs"]
        else:
            cg_entries, cg_stats = make_cg_jobs(steam_data, base, out, log=log)
        vpk += cg_entries
        summary["cg_jobs"] = cg_stats

    # 7. LiveArea artwork from pinned store images.
    progress(p_at(0.94), "LiveArea art")
    if parts and "art" in inputs and all(Path(e[2]).is_file() for e in (*inputs["art"][0], *inputs["art"][1])):
        livearea_entries, trophy_entries = inputs["art"]
    else:
        livearea_entries = make_livearea(base, out, log)
        trophy_entries = make_trophies(base, out, log)
    vpk += livearea_entries

    # 8. Native PS Vita trophies (TROPHY.TRP).
    progress(p_at(0.97), "PS Vita trophies")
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
    return {"entries": vpk, "summary": summary, "aot_metadata": inputs["metadata"]}


def build(
    game_dir,
    base_dir,
    out_dir,
    log=print,
    progress=lambda f, t: None,
    only_textures=None,
    qem_runner=None,
    build_name=None,
    run_mesh_decimation=True,
    run_static_batch=True,
    run_cg_jobs=True,
):
    """Serial end-to-end data preparation entrypoint."""
    inputs = check_inputs(game_dir, base_dir, build_name, log, progress)
    return finish_build(
        inputs,
        out_dir,
        log=log,
        progress=progress,
        parts=0,
        only_textures=only_textures,
        qem_runner=qem_runner,
        run_mesh_decimation=run_mesh_decimation,
        run_static_batch=run_static_batch,
        run_cg_jobs=run_cg_jobs,
    )
