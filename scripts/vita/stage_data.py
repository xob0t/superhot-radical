"""Stages SUPERHOT's Unity 2020.3 data and type-tree schemas to the Vita host (Vita3K) or a PS Vita console (--console HOST).

Adapted from xob0t/mrb-radical and xob0t/rubinite-radical (MIT, (c) 2026 xob0t) scripts/vita/stage_data.py.

    python -I scripts/vita/stage_data.py [--game <SUPERHOT folder>] [--schemas work/typetrees]
        [--texture-pack work/textures/pack | --full]
        [--audio-overlay work/audio-overlay/resources.assets | --no-audio-overlay]
        [--console <host> [--probe]] [--local <dir>] [--dry-run] [--force] [--keep N]

- Verifies build identity against recovered/game-pack.json before reading or sending any game file.
- Stages SH_Data without Managed/, Plugins/, FFMPEGEncoding/ (desktop ffmpeg), and StreamingAssets/*.mp4
  (unplayable desktop video clips) to ux0:radical-data/superhot/Data (from game-pack.json's vita.data),
  and schemas 2020.3.24f1 + 2020.3.22f1 to ux0:radical-data/superhot/typetrees.
- Audio overlay (default): swaps resources.assets for tools/stream_audio.py's verified streaming copy
  (verified against the active build's entry in stream_audio.known_overlays()), dropping resident audio
  from ~185 MiB to ~21 MiB.
  When tools/compact_vita_streams.py has compacted resources.assets.resS, compacted/resources.assets
  composes the Cubemap offset patch on top of that verified streaming copy and records
  audio_overlay_sha256 in staging.json.
- Slim by default: includes radical-textures/ and radical-textures.required from tools/build_vita_textures.py,
  omits every .resS stream file that only substituted textures read, replaces Cubemap-compacted .resS
  streams and their patched .assets files from <pack>/compacted/, replaces video-tail-trimmed
  .resource streams from <pack>/trimmed/, and replaces mesh-decimated serialized files from
  <pack>/decimated/ (composing cleanly over compacted .assets when applicable), verifying every
  SHA-256 against staging.json.
- Publishes atomically on the Vita host under flock on stage-superhot.lock (writing stage.request,
  updating symlinks, pruning old versions not held by running Vita3K sessions).
"""

import argparse
import functools
import hashlib
import importlib.util
import json
import os
import posixpath
import shutil
import stat
import sys
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
sys.path.insert(0, str(REPO))
sys.path.insert(0, str(REPO / "tools"))
import consolidate_vita_static_batches  # noqa: E402
import decimate_vita_meshes  # noqa: E402
import port  # noqa: E402
import stream_audio  # noqa: E402

SCHEMAS = ("2020.3.24f1", "2020.3.22f1")
LEFT_OUT_DIRS = ("Managed", "Plugins", "FFMPEGEncoding")
TEXTURE_PACK = REPO / "work" / "textures" / "pack"
AUDIO_OVERLAY = stream_audio.OVERLAY / "resources.assets"
KEEP = 2
LOCK_NAME = "stage-superhot"
CONSOLE_PORT_DEST = "ux0:radical-data/superhot"
CONSOLE_PARTS = ("data", "schemas")
CONSOLE_OWNER = "superhot-radical scripts/vita/stage_data.py"

_radical_cache = None


def radical_root():
    global _radical_cache
    if _radical_cache is None:
        locator = port.locate()
        _radical_cache = locator.radical(
            needs=("pipeline", "vita_target", "vita_staging", "texture_subst"),
            exe=False,
        )
    return _radical_cache


def _load_radical(rel, mod_name):
    p = radical_root() / rel
    spec = importlib.util.spec_from_file_location(mod_name, p)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


@functools.lru_cache(maxsize=None)
def staging():
    return _load_radical("tools/vita/vita_staging.py", "radical_vita_staging")


@functools.lru_cache(maxsize=None)
def local_config():
    return _load_radical("tools/local_config.py", "radical_local_config")


@functools.lru_cache(maxsize=None)
def packs():
    return _load_radical("tools/recovered/pack.py", "radical_pack")


@functools.lru_cache(maxsize=None)
def rec_build():
    sys.path.insert(0, str(radical_root() / "tools" / "recovered"))
    return _load_radical("tools/recovered/build.py", "radical_build")


@functools.lru_cache(maxsize=None)
def subst():
    return _load_radical("tools/texture-subst/subst.py", "radical_subst")


@functools.lru_cache(maxsize=None)
def vita():
    sys.path.insert(0, str(radical_root() / "tools" / "recovered"))
    return _load_radical("tools/recovered/vita.py", "radical_vita")


def vita_host():
    lc = local_config()
    try:
        return lc.vita_ssh()
    except lc.Missing as e:
        sys.exit(f"stage_data.py: {e}")


def ux0():
    lc = local_config()
    try:
        return f"{lc.vita_root()}/data/Vita3K/ux0"
    except lc.Missing as e:
        sys.exit(f"stage_data.py: {e}")


def dest():
    return f"{ux0()}/radical-data"


def port_dest():
    return f"{dest()}/superhot"


def request():
    return f"{port_dest()}/stage.request"


def is_under(p, root):
    try:
        Path(p).relative_to(root)
        return True
    except ValueError:
        return False


def data_files(root, data):
    """Collect SH_Data files excluding Managed/, Plugins/, FFMPEGEncoding/, and desktop .mp4 videos."""
    data = Path(data).resolve(strict=True)
    root = Path(root).resolve(strict=True)
    if not is_under(data, root):
        sys.exit(f"{data} is outside the install {root}")
    out = []
    for dirpath, dirnames, filenames in os.walk(data):
        d = Path(dirpath)
        if d == data:
            dirnames[:] = [n for n in dirnames if n not in LEFT_OUT_DIRS]
        dirnames.sort()
        for n in dirnames:
            r = (d / n).resolve()
            if not is_under(r, data):
                sys.exit(f"{d / n} resolves to {r}, outside {data}")
        for n in sorted(filenames):
            rel = (d / n).relative_to(data).as_posix()
            if rel.lower().startswith("streamingassets/") and rel.lower().endswith(".mp4"):
                continue
            f = d / n
            r = f.resolve(strict=True)
            if not is_under(r, data) or not stat.S_ISREG(os.stat(r).st_mode):
                sys.exit(f"{f} resolves to {r}: not a regular file inside {data}")
            out.append((r, rel))
    return out


def _expected_audio_overlay_sha(orig_assets_sha: str | None) -> str | None:
    if orig_assets_sha and orig_assets_sha in stream_audio.known_overlays():
        return stream_audio.expected_overlay_sha(orig_assets_sha)
    return None


def apply_audio_overlay(files, overlay_path: Path):
    """Replace resources.assets with stream_audio.py's verified streaming overlay."""
    overlay_path = Path(overlay_path).resolve(strict=True)
    got = file_sha256(overlay_path)
    orig_res = next((f for f, name in files if name.lower() == "resources.assets"), None)
    if orig_res is None:
        sys.exit("SH_Data has no resources.assets to replace with the audio overlay")
    orig_sha = file_sha256(orig_res)
    want = _expected_audio_overlay_sha(orig_sha)
    if want is None:
        sys.exit(f"SH_Data/resources.assets has unrecognized SHA-256 {orig_sha}: cannot verify audio overlay")
    if got != want:
        sys.exit(f"audio overlay {overlay_path} has SHA-256 {got}, expected {want}: "
                 "run tools/stream_audio.py again")
    out = []
    for f, name in files:
        if name.lower() == "resources.assets":
            out.append((overlay_path, name))
        else:
            out.append((f, name))
    return out


def file_sha256(f):
    h = hashlib.sha256()
    with open(f, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def _plain_name(name):
    return (isinstance(name, str) and bool(name) and name not in (".", "..")
            and "/" not in name and "\\" not in name and ":" not in name)


def slim(files, pack_dir, build_name, *, want_audio_overlay=True):
    pack_dir = Path(pack_dir)
    s = subst()
    textures_dir = s.DEFAULT_FOLDER
    try:
        staging = json.loads((pack_dir / "staging.json").read_text(encoding="utf-8"))
        m, digests = s.verify_pack(pack_dir / "manifest.bin")
        required = (pack_dir / s.REQUIRED_NAME).read_text(encoding="ascii").strip()
    except (OSError, ValueError, s.SubstError) as e:
        sys.exit(f"the texture pack in {pack_dir} isn't usable ({e}): "
                 "run tools/build_vita_textures.py, or stage --full")
    if m.build != build_name or staging.get("build") != build_name:
        sys.exit(f"the texture pack is for {m.build!r}, the install is {build_name!r}: build the pack again")
    if staging.get("manifest_sha256") != digests["manifest.bin"] or required != digests["manifest.bin"]:
        sys.exit("the texture pack's staging.json or required marker is from another pack: build the pack again")
    recorded = staging["files"]
    top = {name.lower(): f for f, name in files if "/" not in name}
    other = sorted(set(top) ^ set(recorded))
    if other:
        sys.exit(f"the data's files aren't the ones the texture pack was built from ({', '.join(other[:5])}): "
                 "build the pack again")
    with ThreadPoolExecutor(max_workers=6) as pool:
        digests_now = dict(zip(top, pool.map(file_sha256, top.values())))
    changed = sorted(k for k, f in top.items()
                     if f.stat().st_size != recorded[k]["size"] or digests_now[k] != recorded[k]["sha256"])
    if changed:
        sys.exit(f"{', '.join(changed[:5])} changed since the texture pack was built: build the pack again")
    leave = {k.lower() for k in staging.get("streams", [])}

    replacements = {}
    for folder, entries, size_key, sha_key in (
        ("stripped", staging.get("stripped", ()), "stripped_size", "stripped_sha256"),
        ("trimmed", staging.get("trimmed", ()), "stripped_size", "stripped_sha256"),
        ("compacted", staging.get("compacted", ()), "compacted_size", "compacted_sha256"),
    ):
        for entry in entries:
            name = entry.get("name")
            if not _plain_name(name):
                sys.exit(f"staging.json {folder} has an invalid file name: {name!r}")
            key = name.lower()
            if key in replacements:
                sys.exit(f"{name}: listed more than once in staging.json: build the pack again")
            if key in leave:
                sys.exit(f"{name}: listed in both {folder} and streams in staging.json: build the pack again")
            replacements[key] = (folder, entry, size_key, sha_key)

    # Verify compacted .resS streams and their patched .assets files are strictly paired.
    compacted_stream_keys = set()
    referenced_stream_keys = set()
    for key, (folder, entry, _, _) in replacements.items():
        if folder != "compacted":
            continue
        kind = entry.get("kind")
        if kind == "stream":
            compacted_stream_keys.add(key)
        elif kind == "assets":
            streams_ref = entry.get("streams")
            if not isinstance(streams_ref, list) or not streams_ref or not all(_plain_name(n) for n in streams_ref):
                sys.exit(f"staging.json compacted assets {entry['name']} has invalid 'streams' list: run compact_vita_streams.py")
            referenced_stream_keys.update(n.lower() for n in streams_ref)
        else:
            sys.exit(f"staging.json compacted entry {entry['name']} has invalid kind {kind!r}: run compact_vita_streams.py")
    unpaired = sorted(compacted_stream_keys ^ referenced_stream_keys)
    if unpaired:
        sys.exit(f"staging.json compacted streams/assets mismatch ({', '.join(unpaired[:5])}): run compact_vita_streams.py")

    # Apply decimated mesh overlays (either on original files or composed on top of compacted .assets).
    decimated_entries = staging.get("decimated", ())
    if decimated_entries:
        want_dec_sha = decimate_vita_meshes.DECIMATION_RULES_DIGEST
        dec_meta = staging.get("mesh_decimate")
        if not isinstance(dec_meta, dict) or dec_meta.get("rules_sha256") != want_dec_sha:
            sys.exit(
                "staging.json decimated meshes are stale or missing mesh_decimate.rules_sha256: "
                "run tools/decimate_vita_meshes.py"
            )
    decimated_seen = set()
    for entry in decimated_entries:
        name = entry.get("name")
        if not _plain_name(name):
            sys.exit(f"staging.json decimated has an invalid file name: {name!r}")
        if entry.get("rules_sha256") != decimate_vita_meshes.DECIMATION_RULES_DIGEST:
            sys.exit(f"{name}: decimated entry rules_sha256 is stale: run tools/decimate_vita_meshes.py")
        key = name.lower()
        if key in decimated_seen:
            sys.exit(f"{name}: listed more than once in staging.json decimated: run decimate_vita_meshes.py")
        decimated_seen.add(key)
        if key in leave:
            sys.exit(f"{name}: listed in both decimated and streams in staging.json: build the pack again")
        base = entry.get("base", "original")
        if base == "compacted":
            existing = replacements.get(key)
            if existing is None or existing[0] != "compacted" or existing[1].get("kind") != "assets":
                sys.exit(f"{name}: decimated entry expects compacted assets base not in staging.json: run decimate_vita_meshes.py")
            comp_entry = existing[1]
            if entry.get("base_sha256") != comp_entry.get("compacted_sha256"):
                sys.exit(f"{name}: decimated entry was built from a stale compacted base: run decimate_vita_meshes.py")
            if entry.get("streams") != comp_entry.get("streams"):
                sys.exit(f"{name}: decimated entry streams metadata differs from compacted base: run decimate_vita_meshes.py")
            if entry.get("audio_overlay_sha256") != comp_entry.get("audio_overlay_sha256"):
                sys.exit(f"{name}: decimated entry audio_overlay_sha256 differs from compacted base: run decimate_vita_meshes.py")
            replacements[key] = ("decimated", entry, "decimated_size", "decimated_sha256")
        elif base == "original":
            if key in replacements:
                sys.exit(f"{name}: listed in both decimated (base=original) and {replacements[key][0]} in staging.json")
            if entry.get("base_sha256") and entry["base_sha256"] != entry.get("sha256"):
                sys.exit(f"{name}: decimated base_sha256 != original sha256: run decimate_vita_meshes.py")
            replacements[key] = ("decimated", entry, "decimated_size", "decimated_sha256")
        else:
            sys.exit(f"staging.json decimated entry {name} has invalid base {base!r}: run decimate_vita_meshes.py")

    # Apply static-batch consolidated level overlays (on original, compacted, or decimated bases).
    consolidated_entries = staging.get("consolidated", ())
    if consolidated_entries:
        want_rules_sha = consolidate_vita_static_batches.CONSOLIDATION_RULES_DIGEST
        con_meta = staging.get("static_batch_consolidate")
        if not isinstance(con_meta, dict) or con_meta.get("rules_sha256") != want_rules_sha:
            sys.exit(
                "staging.json consolidated levels are stale or missing static_batch_consolidate.rules_sha256: "
                "run tools/consolidate_vita_static_batches.py"
            )
    consolidated_seen = set()
    for entry in consolidated_entries:
        name = entry.get("name")
        if not _plain_name(name):
            sys.exit(f"staging.json consolidated has an invalid file name: {name!r}")
        if entry.get("rules_sha256") != consolidate_vita_static_batches.CONSOLIDATION_RULES_DIGEST:
            sys.exit(f"{name}: consolidated entry rules_sha256 is stale: run tools/consolidate_vita_static_batches.py")
        key = name.lower()
        if key in consolidated_seen:
            sys.exit(f"{name}: listed more than once in staging.json consolidated: run consolidate_vita_static_batches.py")
        consolidated_seen.add(key)
        if key in leave:
            sys.exit(f"{name}: listed in both consolidated and streams in staging.json: build the pack again")
        base = entry.get("base", "original")
        if base == "decimated":
            existing = replacements.get(key)
            if existing is None or existing[0] != "decimated":
                sys.exit(f"{name}: consolidated entry expects decimated base not in staging.json: run consolidate_vita_static_batches.py")
            dec_entry = existing[1]
            if entry.get("base_sha256") != dec_entry.get("decimated_sha256"):
                sys.exit(f"{name}: consolidated entry was built from a stale decimated base: run consolidate_vita_static_batches.py")
            replacements[key] = ("consolidated", entry, "consolidated_size", "consolidated_sha256")
        elif base == "compacted":
            existing = replacements.get(key)
            if existing is None or existing[0] != "compacted" or existing[1].get("kind") != "assets":
                sys.exit(f"{name}: consolidated entry expects compacted assets base not in staging.json: run consolidate_vita_static_batches.py")
            comp_entry = existing[1]
            if entry.get("base_sha256") != comp_entry.get("compacted_sha256"):
                sys.exit(f"{name}: consolidated entry was built from a stale compacted base: run consolidate_vita_static_batches.py")
            replacements[key] = ("consolidated", entry, "consolidated_size", "consolidated_sha256")
        elif base == "original":
            if key in replacements:
                sys.exit(f"{name}: listed in both consolidated (base=original) and {replacements[key][0]} in staging.json")
            if entry.get("base_sha256") and entry["base_sha256"] != entry.get("sha256"):
                sys.exit(f"{name}: consolidated base_sha256 != original sha256: run consolidate_vita_static_batches.py")
            replacements[key] = ("consolidated", entry, "consolidated_size", "consolidated_sha256")
        else:
            sys.exit(f"staging.json consolidated entry {name} has invalid base {base!r}: run consolidate_vita_static_batches.py")

    # Verify resources.assets audio overlay composition when resources.assets is compacted (or decimated on top of compacted).
    audio_overlay_applied = False
    audio_overlay_sha = None
    if "resources.assets" in replacements:
        res_folder, res_entry, _, _ = replacements["resources.assets"]
        if res_folder == "compacted" or (res_folder == "decimated" and res_entry.get("base") == "compacted"):
            ovl_sha = res_entry.get("audio_overlay_sha256")
            if want_audio_overlay:
                res_orig_sha = recorded["resources.assets"]["sha256"] if "resources.assets" in recorded else None
                want_ovl = _expected_audio_overlay_sha(res_orig_sha)
                if want_ovl is None:
                    sys.exit(
                        f"SH_Data/resources.assets has unrecognized SHA-256 {res_orig_sha!r}: "
                        "cannot verify audio overlay in compacted resources.assets"
                    )
                if ovl_sha != want_ovl:
                    sys.exit(
                        f"{res_folder} resources.assets has audio_overlay_sha256={ovl_sha!r}, "
                        f"expected {want_ovl}: run tools/compact_vita_streams.py with audio overlay "
                        "or pass --no-audio-overlay"
                    )
                audio_overlay_applied = True
                audio_overlay_sha = ovl_sha
            else:
                if ovl_sha is not None:
                    sys.exit(
                        f"{res_folder} resources.assets was built with the streaming audio overlay, "
                        "which conflicts with --no-audio-overlay: run tools/compact_vita_streams.py --no-audio-overlay"
                    )

    out = []
    trimmed_saved, compacted_saved = 0, 0
    trimmed_files, compacted_streams, compacted_assets = 0, 0, 0
    decimated_files, decimated_tris_before, decimated_tris_after = 0, 0, 0
    consolidated_files, consolidated_draws_saved = 0, 0
    consolidated_cross_cm_draws_saved, consolidated_shattered_shards_disabled = 0, 0
    for f, name in files:
        key = name.lower()
        if "/" not in name and key in leave:
            continue
        folder, entry, size_key, sha_key = (
            replacements.pop(key, (None, None, None, None)) if "/" not in name else (None, None, None, None)
        )
        if entry is None:
            out.append((f, name))
            continue
        if entry["size"] != recorded[key]["size"] or entry["sha256"] != recorded[key]["sha256"]:
            sys.exit(f"{name}: staging.json replacement references a different source file than recorded: build the pack again")
        folder_root = (pack_dir / folder).resolve()
        copy = pack_dir / folder / entry["name"]
        try:
            copy_res = copy.resolve(strict=True)
        except OSError:
            copy_res = None
        if (copy_res is None or not is_under(copy_res, folder_root) or not copy_res.is_file()
                or copy_res.stat().st_size != entry[size_key] or file_sha256(copy_res) != entry[sha_key]):
            if folder == "consolidated":
                tool = "tools/consolidate_vita_static_batches.py"
            elif folder == "decimated":
                tool = "tools/decimate_vita_meshes.py"
            else:
                tool = "tools/compact_vita_streams.py"
            sys.exit(f"{copy} does not match staging.json ({folder}): run {tool}")
        if folder == "compacted":
            if entry["kind"] == "stream":
                compacted_streams += 1
                compacted_saved += entry["size"] - entry[size_key]
            else:
                compacted_assets += 1
        elif folder == "decimated":
            decimated_files += 1
            decimated_tris_before += int(entry.get("tris_before", 0))
            decimated_tris_after += int(entry.get("tris_after", 0))
            if entry.get("base") == "compacted":
                compacted_assets += 1
        elif folder == "consolidated":
            consolidated_files += 1
            consolidated_draws_saved += int(entry.get("draws_saved", 0))
            consolidated_cross_cm_draws_saved += int(entry.get("cross_cm_draws_saved", 0))
            consolidated_shattered_shards_disabled += int(entry.get("shattered_shards_disabled", 0))
        else:
            trimmed_files += 1
            trimmed_saved += entry["size"] - entry[size_key]
        out.append((copy_res, name))

    if replacements:
        sys.exit(f"the data has none of {sorted(replacements)[:3]}, which staging.json replaces")
    missing_leave = sorted(k for k in leave if k not in top)
    if missing_leave:
        sys.exit(f"the data has none of {missing_leave[:3]}, which staging.json leaves out: build the pack again")

    left_out = sum(top[k].stat().st_size for k in leave)
    if any(n.lower().startswith(textures_dir + "/") or n.lower() == s.REQUIRED_NAME for _, n in files):
        sys.exit(f"the game's data already has a {textures_dir} folder or {s.REQUIRED_NAME}")
    pack = [((pack_dir / n).resolve(strict=True), f"{textures_dir}/{n}") for n, _ in m.containers]
    pack.append(((pack_dir / "manifest.bin").resolve(strict=True), f"{textures_dir}/manifest.bin"))
    pack.append(((pack_dir / s.REQUIRED_NAME).resolve(strict=True), s.REQUIRED_NAME))
    out += pack
    total_of = lambda lst: sum(f.stat().st_size for f, _ in lst)  # noqa: E731
    return out, {
        "before": total_of(files),
        "after": total_of(out),
        "left_out": left_out,
        "trimmed_saved": trimmed_saved,
        "trimmed_files": trimmed_files,
        "compacted_saved": compacted_saved,
        "compacted_streams": compacted_streams,
        "compacted_assets": compacted_assets,
        "decimated_files": decimated_files,
        "decimated_tris_before": decimated_tris_before,
        "decimated_tris_after": decimated_tris_after,
        "consolidated_files": consolidated_files,
        "consolidated_draws_saved": consolidated_draws_saved,
        "consolidated_cross_cm_draws_saved": consolidated_cross_cm_draws_saved,
        "consolidated_shattered_shards_disabled": consolidated_shattered_shards_disabled,
        "pack": total_of(pack),
        "textures": len(m.textures),
        "audio_overlay_applied": audio_overlay_applied,
        "audio_overlay_sha256": audio_overlay_sha,
    }


def schema_files(schemas_dir: Path):
    schemas_dir = Path(schemas_dir).resolve(strict=True)
    out = []
    for ver in SCHEMAS:
        f = schemas_dir / f"{ver}.bin"
        if not f.is_file():
            sys.exit(f"missing schema {f}: run tools/typetrees/gen_schema.py {' '.join(SCHEMAS)}")
        out.append((f.resolve(strict=True), f.name))
    return out


def write_local(files, folder):
    folder = Path(folder).resolve()
    if not is_under(folder, (REPO / "work").resolve()) or folder.exists():
        sys.exit(f"--local takes a new folder under {REPO / 'work'}: {folder}")
    for f, name in files:
        dst = folder / "SH_Data" / name
        dst.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(f, dst)
    print(f"wrote {len(files)} files to {folder / 'SH_Data'}")


def checked_dest(remote):
    return staging().checked_dest(remote, port_dest())


def remote_dir(vp):
    if not packs().VITA_DIR.fullmatch(vp or "") or not vp.startswith("ux0:"):
        sys.exit(f"the pack's vita.data {vp!r} is not a plain folder on ux0:")
    return checked_dest(f"{ux0()}/{vp[len('ux0:'):]}")


def pack_vita_data():
    doc = json.loads((port.PACK / "game-pack.json").read_text(encoding="utf-8"))
    v = doc.get("vita") or {}
    if not v.get("data"):
        sys.exit("recovered/game-pack.json has no vita.data")
    return v["data"]


def destinations(vita_data):
    data_remote = remote_dir(vita_data)
    if not data_remote.endswith("/Data"):
        sys.exit(f"the pack's vita.data {vita_data} doesn't end in /Data: the schemas go beside it")
    return data_remote, checked_dest(posixpath.dirname(data_remote) + "/typetrees")


def console_destinations(vita_data):
    data = vita_data or ""
    if not packs().VITA_DIR.fullmatch(data) or not data.startswith(CONSOLE_PORT_DEST + "/") or ".." in data.split("/"):
        sys.exit(f"the pack's vita.data {data!r} is not a plain folder in {CONSOLE_PORT_DEST}/")
    if not data.endswith("/Data"):
        sys.exit(f"the pack's vita.data {data} doesn't end in /Data: the schemas go beside it")
    return data, posixpath.dirname(data) + "/typetrees"


def vita_path(remote):
    return "ux0:" + remote[len(ux0()) + 1:]


def lock_path():
    return f"{vita().remote_base()}/locks/{LOCK_NAME}.lock"


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0], allow_abbrev=False)
    ap.add_argument("--console", metavar="HOST", help="stage to a PS Vita console instead of the Vita host")
    ap.add_argument("--only", choices=CONSOLE_PARTS, help=argparse.SUPPRESS)
    ap.add_argument("--probe", action="store_true")
    ap.add_argument("--game", type=Path, help="SUPERHOT install folder (defaults to SUPERHOT_GAME)")
    ap.add_argument("--schemas", type=Path, default=port.SCHEMAS, help="type-tree schemas folder")
    ap.add_argument("--texture-pack", type=Path, default=TEXTURE_PACK, help="texture-subst pack folder")
    ap.add_argument("--full", action="store_true", help="stage full textures without texture-subst pack")
    ap.add_argument("--audio-overlay", type=Path, default=AUDIO_OVERLAY,
                    help="stream_audio.py resources.assets copy")
    ap.add_argument("--no-audio-overlay", action="store_true", help="keep stock non-streaming resources.assets")
    ap.add_argument("--local", type=Path, help="write staged data locally under work/")
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--force", action="store_true")
    ap.add_argument("--keep", type=int, default=KEEP)
    a = ap.parse_args(argv)
    if a.keep < 1:
        sys.exit("--keep must be at least 1")
    if a.console and a.local:
        sys.exit("--local and --console don't go together")

    if a.only and not a.console:
        sys.exit("--only is for --console")
    if a.probe and not (a.console and a.dry_run):
        sys.exit("--probe is for --console --dry-run")
    if a.console and not staging().inside_lock() and not (a.dry_run and not a.probe):
        staging().locked_parts(a.console, __file__, sys.argv[1:] if argv is None else argv,
                               [a.only] if a.only else CONSOLE_PARTS, CONSOLE_OWNER)
        return 0

    locator = port.locate()
    game = (a.game or port.installed_game(locator)).resolve()
    pack_obj = packs().load(port.PACK)
    try:
        checked = rec_build().check_game(game, pack_obj)
    except rec_build().Refused as e:
        sys.exit(str(e))
    build_name = checked.build
    print(f"build identity: {build_name} ({game})")

    vita_data = pack_vita_data()
    data_remote, schemas_remote = (None, None) if a.local else (
        console_destinations(vita_data) if a.console else destinations(vita_data)
    )

    files = None if a.only == "schemas" else data_files(game, game / "SH_Data")
    if files is not None:
        audio_overlay_applied = False
        audio_overlay_sha = None
        if not a.full:
            files, info = slim(files, a.texture_pack, build_name, want_audio_overlay=not a.no_audio_overlay)
            audio_overlay_applied = info["audio_overlay_applied"]
            audio_overlay_sha = info.get("audio_overlay_sha256")
            notes = [f"omitted {info['left_out']/2**20:.1f} MiB .resS"]
            if info["compacted_streams"]:
                notes.append(
                    f"compacted {info['compacted_streams']} .resS / {info['compacted_assets']} .assets "
                    f"(-{info['compacted_saved']/2**20:.1f} MiB)"
                )
            if info["trimmed_files"]:
                notes.append(
                    f"trimmed {info['trimmed_files']} stream(s) (-{info['trimmed_saved']/2**20:.1f} MiB)"
                )
            if info["decimated_files"]:
                notes.append(
                    f"decimated {info['decimated_files']} mesh file(s) "
                    f"({info['decimated_tris_before']:,} -> {info['decimated_tris_after']:,} tris)"
                )
            if info["consolidated_files"]:
                extra = []
                if info["consolidated_cross_cm_draws_saved"]:
                    extra.append(f"{info['consolidated_cross_cm_draws_saved']:,} cross-CM")
                if info["consolidated_shattered_shards_disabled"]:
                    extra.append(f"-{info['consolidated_shattered_shards_disabled']:,} shattered shards")
                extra_s = f"; {', '.join(extra)}" if extra else ""
                notes.append(
                    f"consolidated {info['consolidated_files']} level(s) "
                    f"(-{info['consolidated_draws_saved']:,} draws{extra_s})"
                )
            notes.append(f"added {info['pack']/2**20:.1f} MiB pack ({info['textures']} textures)")
            print(f"slim data: {info['before']/2**20:.1f} -> {info['after']/2**20:.1f} MiB "
                  f"({info['after']/2**30:.2f} GiB; {'; '.join(notes)})")
        else:
            total = sum(f.stat().st_size for f, _ in files)
            print(f"full data (no texture pack): {total/2**20:.1f} MiB ({total/2**30:.2f} GiB)")
        if not a.no_audio_overlay:
            if audio_overlay_applied:
                shown = (audio_overlay_sha or "")[:16]
                print(f"audio overlay: verified in compacted resources.assets (sha256 {shown})")
            else:
                if not a.audio_overlay.is_file():
                    stream_audio.build(game)
                files = apply_audio_overlay(files, a.audio_overlay)
                print(f"audio overlay: {a.audio_overlay}")

    if a.local:
        write_local(files, a.local)
        return 0

    schemas = None if a.only == "data" else schema_files(a.schemas)
    if a.console:
        parts = []
        if files is not None:
            parts.append((files, data_remote))
        if schemas is not None:
            parts.append((schemas, schemas_remote))
        staging().console_stage(a.console, parts, owner=CONSOLE_OWNER, dry_run=a.dry_run, probe=a.probe,
                                force=a.force, keep=a.keep)
        return 0

    host = staging().Host(vita_host(), port_dest(), lock_path())
    host.stage((files, data_remote), (schemas, schemas_remote), dry_run=a.dry_run, force=a.force, keep=a.keep)
    return 0


if __name__ == "__main__":
    sys.exit(main())
