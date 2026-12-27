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
import ftplib
import functools
import hashlib
import importlib.util
import io
import json
import os
import posixpath
import re
import secrets
import shlex
import shutil
import stat
import subprocess
import sys
import tarfile
import time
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

RECORD = ".radical-stage"
MANIFEST = ".radical-stage.json"
SCHEMAS = ("2020.3.24f1", "2020.3.22f1")
LEFT_OUT_DIRS = ("Managed", "Plugins", "FFMPEGEncoding")
TEXTURE_PACK = REPO / "work" / "textures" / "pack"
AUDIO_OVERLAY = stream_audio.OVERLAY / "resources.assets"
KEEP = 2
LOCK_NAME = "stage-superhot"
CONSOLE_PORT_DEST = "ux0:radical-data/superhot"
CONSOLE_MARGIN = 256 << 20
CONSOLE_CLUSTER = 128 << 10
CONSOLE_PARTS = ("data", "schemas")
CONSOLE_OWNER = "superhot-radical scripts/vita/stage_data.py"
LOCK_RECEIPTS = ("RADICAL_LOCKS", "RUB_LOCKS")

_radical_cache = None


def radical_root():
    global _radical_cache
    if _radical_cache is None:
        locator = port.locate()
        _radical_cache = locator.radical(
            needs=("pipeline", "vita_target", "texture_subst"),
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


VERIFY_FN = r"""
import hashlib, json, os, sys
def verify(d):
    try:
        m = json.load(open(os.path.join(d, ".radical-stage.json")))
    except (OSError, ValueError):
        return "no readable manifest"
    files = m.get("files") if isinstance(m, dict) else None
    if (not isinstance(files, list) or not isinstance(m.get("digest"), str) or not m["digest"] or
            not all(isinstance(f, dict) and isinstance(f.get("name"), str) and type(f.get("size")) is int and
                    isinstance(f.get("sha256"), str) for f in files)):
        return "a malformed manifest"
    want = {f["name"]: f for f in files}
    have = set()
    for root, dirs, files in os.walk(d):
        for n in files:
            rel = os.path.relpath(os.path.join(root, n), d).replace(os.sep, "/")
            if rel not in (".radical-stage.json", ".radical-stage"):
                have.add(rel)
    bad = sorted(have ^ set(want))
    for name, f in want.items():
        p = os.path.join(d, name)
        if name in have and (os.path.islink(p) or os.path.getsize(p) != f["size"]):
            bad.append(name)
        elif name in have:
            h = hashlib.sha256()
            with open(p, "rb") as fh:
                for chunk in iter(lambda: fh.read(1 << 20), b""):
                    h.update(chunk)
            if h.hexdigest() != f["sha256"]:
                bad.append(name)
    if bad:
        return "staged copy differs from its manifest: " + ", ".join(bad[:10])
    with open(os.path.join(d, ".radical-stage"), "w") as fh:
        fh.write(m["digest"] + "\n")
    return None
"""

VERIFY = VERIFY_FN + r"""
why = verify(sys.argv[1])
if why:
    print(why)
    sys.exit(1)
"""

PUBLISH = VERIFY_FN + r"""
import fcntl, re, secrets, shutil, signal
signal.signal(signal.SIGHUP, signal.SIG_IGN)
signal.signal(signal.SIGPIPE, signal.SIG_IGN)
a = json.loads(sys.argv[1])
out = []

def say(line):
    out.append(line)

def record(d):
    try:
        return open(os.path.join(d, ".radical-stage")).read().strip()
    except OSError:
        return ""

def remove_free(path):
    fd = os.open(path + ".hold", os.O_WRONLY | os.O_CREAT | os.O_APPEND, 0o644)
    try:
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            say("kept " + os.path.basename(path) + ": a run holds it")
            return
        shutil.rmtree(path)
        os.unlink(path + ".hold")
        say("removed " + os.path.basename(path))
    finally:
        os.close(fd)

def requested():
    names = {}
    try:
        for line in open(a["request"]):
            k, _, v = line.strip().partition(" ")
            if k in ("data", "schemas") and v.startswith(a["ux0"] + "/"):
                names[k] = os.path.basename(v)
    except OSError:
        pass
    return names

def finish(code):
    try:
        print("\n".join(out), flush=True)
    except OSError:
        pass
    sys.exit(code)

current = requested()
chosen = {}
for e in a["entries"]:
    dest, digest, tmp, key = e["dest"], e["digest"], e["tmp"], e["key"]
    parent, base = os.path.dirname(dest), os.path.basename(dest)
    os.makedirs(parent, exist_ok=True)
    pat = re.compile(re.escape(base) + r"\.v-" + digest[:16] + r"(\.r[0-9a-f]{12})?$")
    cands = sorted(n for n in os.listdir(parent) if pat.match(n) and os.path.isdir(os.path.join(parent, n))
                   and not os.path.islink(os.path.join(parent, n)))
    if current.get(key) in cands:
        cands.remove(current[key])
        cands.insert(0, current[key])
    if tmp:
        for c in cands:
            why = verify(os.path.join(parent, c))
            if why is None:
                chosen[key] = c
                break
            say(c + " on the Vita host does not match its manifest (" + why + ")")
            try:
                os.unlink(os.path.join(parent, c, ".radical-stage"))
            except OSError:
                pass
        if key in chosen:
            shutil.rmtree(tmp)
            say("verified the existing " + chosen[key])
        else:
            name = base + ".v-" + digest[:16]
            if os.path.lexists(os.path.join(parent, name)):
                name += ".r" + secrets.token_hex(6)
            os.rename(tmp, os.path.join(parent, name))
            chosen[key] = name
            say("installed " + name)
    else:
        for c in cands:
            if record(os.path.join(parent, c)) == digest:
                chosen[key] = c
                break
        if key not in chosen:
            say("no verified " + base + ".v-" + digest[:16] + " on the Vita host; send it again (--force)")
            finish(3)

req = a["request"]
os.makedirs(os.path.dirname(req), exist_ok=True)
tmp_req = req + ".tmp-" + str(os.getpid())
with open(tmp_req, "w") as fh:
    fh.write("# scripts/vita/stage_data.py (superhot-radical): the staged versions, read once by a run\n")
    for e in a["entries"]:
        fh.write(e["key"] + " " + a["ux0"] + "/" + os.path.relpath(os.path.join(os.path.dirname(e["dest"]),
                                                                             chosen[e["key"]]), a["root"]) + "\n")
    fh.flush()
    os.fsync(fh.fileno())
os.rename(tmp_req, req)
dfd = os.open(os.path.dirname(req), os.O_RDONLY)
os.fsync(dfd)
os.close(dfd)
say("requested " + ", ".join(e["key"] + " " + chosen[e["key"]] for e in a["entries"]))

for e in a["entries"]:
    dest = e["dest"]
    new = dest + ".link-new"
    if os.path.lexists(new):
        os.unlink(new)
    os.symlink(chosen[e["key"]], new)
    if os.path.isdir(dest) and not os.path.islink(dest):
        os.rename(dest, dest + ".v-old-" + str(os.getpid()))
    os.rename(new, dest)

for e in a["entries"]:
    dest, key = e["dest"], e["key"]
    parent, base = os.path.dirname(dest), os.path.basename(dest)
    vers = [n for n in os.listdir(parent) if n.startswith(base + ".v-") and not n.endswith(".hold")
            and ".tmp-" not in n and os.path.isdir(os.path.join(parent, n)) and not os.path.islink(os.path.join(parent, n))]
    vers.sort(key=lambda n: os.path.getmtime(os.path.join(parent, n)), reverse=True)
    others = [n for n in vers if n != chosen[key]]
    unverified = [n for n in others if not record(os.path.join(parent, n))]
    verified = [n for n in others if n not in unverified]
    for n in unverified + verified[a["keep"] - 1:]:
        remove_free(os.path.join(parent, n))
finish(0)
"""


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


def manifest(files):
    entries = [{"name": name, "size": f.stat().st_size, "sha256": file_sha256(f)} for f, name in files]
    h = hashlib.sha256()
    for e in entries:
        h.update(f"{e['name']}\0{e['size']}\0{e['sha256']}\n".encode("utf-8"))
    return {"digest": h.hexdigest(), "files": entries}


def checked_dest(remote):
    norm = posixpath.normpath(remote)
    if norm != remote or not re.fullmatch(r"/[A-Za-z0-9_./-]+", remote) or ".." in remote.split("/"):
        sys.exit(f"refusing to stage to {remote!r}: not a plain path")
    if not remote.startswith(port_dest() + "/"):
        sys.exit(f"refusing to stage to {remote}: only {port_dest()}/... is this tool's")
    return remote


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


def ssh(command, stdin=None, check=True):
    r = subprocess.run(["ssh", vita_host(), command], input=stdin, capture_output=True)
    if check and r.returncode != 0:
        sys.exit(f"ssh {vita_host()}: exit {r.returncode}: {(r.stdout + r.stderr).decode('utf-8', 'replace').strip()}")
    return r.stdout.decode("utf-8", "replace")


def vita_path(remote):
    return "ux0:" + remote[len(ux0()) + 1:]


def lock_path():
    return f"{vita().remote_base()}/locks/{LOCK_NAME}.lock"


def on_vita_host(remote, digest):
    q = shlex.quote(f"{remote}.v-{digest[:16]}")
    out = ssh(f"for d in {q} {q}.r????????????; do [ -d \"$d\" ] && [ ! -L \"$d\" ] && "
              f"cat \"$d/{RECORD}\" 2>/dev/null; done; true")
    return digest in out.split()


def send(files, remote, key, dry_run, force=False):
    remote = checked_dest(remote)
    total = sum(f.stat().st_size for f, _ in files)
    print(f"hashing {len(files)} files, {total / 2**20:.1f} MiB ...", flush=True)
    m = manifest(files)
    want = m["digest"]
    entry = {"key": key, "dest": remote, "digest": want, "tmp": ""}
    if not force and on_vita_host(remote, want):
        print(f"{len(files)} files, {total / 2**20:.1f} MiB: already on {vita_host()}:{remote}.v-{want[:16]}")
        return None if dry_run else entry
    print(f"{len(files)} files, {total / 2**20:.1f} MiB -> {vita_host()}:{remote} (sha256 {want[:16]})", flush=True)
    if dry_run:
        return None
    version = f"{remote}.v-{want[:16]}"
    tmp = f"{version}.tmp-{secrets.token_hex(6)}"
    proc = subprocess.Popen(["ssh", vita_host(), f"mkdir -p {shlex.quote(tmp)} && tar xzf - -C {shlex.quote(tmp)}"],
                            stdin=subprocess.PIPE)
    with tarfile.open(fileobj=proc.stdin, mode="w|gz", compresslevel=1) as tar:
        for f, name in files:
            tar.add(str(f), arcname=name, recursive=False)
        data = json.dumps(m).encode("utf-8")
        info = tarfile.TarInfo(MANIFEST)
        info.size = len(data)
        tar.addfile(info, io.BytesIO(data))
    proc.stdin.close()
    if proc.wait() != 0:
        ssh(f"rm -rf {shlex.quote(tmp)}", check=False)
        sys.exit(f"ssh {vita_host()}: the copy failed (exit {proc.returncode})")
    r = subprocess.run(["ssh", vita_host(), f"python3 -c {shlex.quote(VERIFY)} {shlex.quote(tmp)}"])
    if r.returncode != 0:
        ssh(f"rm -rf {shlex.quote(tmp)}", check=False)
        sys.exit(f"the copy on {vita_host()} didn't verify; nothing was replaced")
    entry["tmp"] = tmp
    return entry


def publish(entries, keep=KEEP):
    args = json.dumps({"entries": entries, "keep": keep, "request": request(),
                       "ux0": "ux0:radical-data", "root": dest()})
    cmd = (f"mkdir -p {shlex.quote(vita().remote_base())}/locks && "
           f"exec flock -w 1800 {shlex.quote(lock_path())} "
           f"python3 -c {shlex.quote(PUBLISH)} {shlex.quote(args)}")
    r = subprocess.run(["ssh", vita_host(), cmd], capture_output=True)
    text = (r.stdout + r.stderr).decode("utf-8", "replace").strip()
    if text:
        print(text)
    if r.returncode != 0:
        tmps = " ".join(shlex.quote(e["tmp"]) for e in entries if e["tmp"])
        if tmps:
            cleanup = (f"mkdir -p {shlex.quote(vita().remote_base())}/locks && "
                       f"exec flock -w 1800 {shlex.quote(lock_path())} rm -rf -- {tmps}")
            ssh(cleanup, check=False)
        sys.exit(f"ssh {vita_host()}: publish failed (exit {r.returncode})")


@functools.lru_cache(maxsize=None)
def console_device():
    return _load_radical("tools/vita-console/device.py", "radical_vita_console_device")


def inside_lock():
    return any("vita-device" in (os.environ.get(v) or "").split(",") for v in LOCK_RECEIPTS)


def console_stage(a, parts):
    device = console_device()
    c = None
    if not a.dry_run or a.probe:
        try:
            c = device.Console(a.console)
            if not a.dry_run:
                device.reconcile(c)
        except device.Failed as e:
            sys.exit(f"{a.console}: {e}")
    try:
        for files, dest_dir in parts:
            total = sum(f.stat().st_size for f, _ in files)
            print(f"hashing {len(files)} files, {total / 2**20:.1f} MiB ...", flush=True)
            m = manifest(files)
            want = m["digest"]
            if c is None:
                print(f"{len(files)} files, {total / 2**20:.1f} MiB -> {dest_dir} (version {want[:16]}); dry run")
                continue
            have = (c.get_or_none(f"{dest_dir}/{RECORD}") or b"").decode("utf-8", "replace").strip()
            if have == want and not a.force:
                print(f"{len(files)} files, {total / 2**20:.1f} MiB: already on {c.host}:{dest_dir} (sha256 {want[:16]})")
                continue
            sizes = {e["name"]: e["size"] for e in m["files"]}
            need = total + CONSOLE_CLUSTER * len(files) + CONSOLE_MARGIN
            if a.dry_run:
                print(f"{len(files)} files, {total / 2**20:.1f} MiB -> {c.host}:{dest_dir}; needs {need / 2**20:.0f} MiB (dry run)")
                continue
            mx, free, how = c.df("ux0:")
            if free < need:
                sys.exit(f"not enough room on {c.host}'s ux0: {free / 2**20:.0f} MiB free, {need / 2**20:.0f} MiB needed")
            tmp = f"{dest_dir}.v-{want[:16]}.tmp-console"
            c.mkdirs(tmp)
            c.put_bytes(device.owner_marker(CONSOLE_OWNER, want), f"{tmp}/{device.OWNER_FILE}")
            made, sent, t0, shown = set(), 0, time.time(), 0
            for f, name in files:
                parent = posixpath.dirname(name)
                if parent not in made:
                    c.mkdirs(f"{tmp}/{parent}" if parent else tmp)
                    made.add(parent)
                for attempt in (1, 2):
                    try:
                        c.put(f, f"{tmp}/{name}", blocksize=1 << 20)
                        break
                    except (OSError, EOFError, ftplib.Error) as e:
                        if attempt == 2:
                            sys.exit(f"sending {name} to {c.host} failed twice: {e}")
                        c.close()
                sent += sizes[name]
                if sent - shown >= 64 << 20 or sent == total:
                    shown = sent
                    dt = max(time.time() - t0, 0.001)
                    print(f"  {sent / 2**20:.0f} of {total / 2**20:.0f} MiB ({sent / 2**20 / dt:.2f} MiB/s)", flush=True)
            meta = json.dumps(m).encode("utf-8")
            c.put_bytes(meta, f"{tmp}/{MANIFEST}")
            hashes, _, secs = c.hash(tmp, seconds=int(total / (2 << 20)) + 600)
            want_map = {e["name"]: (e["size"], e["sha256"]) for e in m["files"]}
            for own in (RECORD, MANIFEST, device.OWNER_FILE):
                hashes.pop(own, None)
            bad = sorted(n for n in set(want_map) ^ set(hashes) if True) + sorted(
                n for n, v in want_map.items() if n in hashes and hashes[n] != v
            )
            print(f"  hashed on console: {len(hashes)} files in {secs:.1f} s; {len(bad)} differ")
            if bad:
                device.remove_tree(c, tmp)
                sys.exit(f"copy on {c.host} failed verification ({', '.join(bad[:10])}); removed")
            c.put_bytes((want + "\n").encode(), f"{tmp}/{RECORD}")
            device.publish(c, dest_dir, tmp, want, RECORD, CONSOLE_OWNER, a.keep)
    finally:
        if c is not None:
            c.close()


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

    if a.console and not inside_lock() and not (a.dry_run and not a.probe):
        env = console_device().wrapper_env(a.console)
        lock_py = radical_root() / "tools" / "vita-console" / "lock.py"
        for part in ([a.only] if a.only else CONSOLE_PARTS):
            cmd = [sys.executable, "-I", str(lock_py), "run", "vita-device",
                   f"superhot-radical stage_data: {part} to {a.console}", "--wait", "3600", "--",
                   sys.executable, "-I", str(Path(__file__).resolve()), *sys.argv[1:], "--only", part]
            rc = subprocess.run(cmd, env=env).returncode
            if rc != 0:
                sys.exit(f"staging {part} to {a.console} failed (exit {rc})")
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
        console_stage(a, parts)
        return 0

    entries = []
    e_data = send(files, data_remote, "data", a.dry_run, a.force)
    e_schemas = send(schemas, schemas_remote, "schemas", a.dry_run, a.force)
    if a.dry_run:
        return 0
    entries = [e for e in (e_data, e_schemas) if e is not None]
    publish(entries, keep=a.keep)
    return 0


if __name__ == "__main__":
    sys.exit(main())
