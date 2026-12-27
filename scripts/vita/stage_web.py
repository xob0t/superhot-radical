"""Stages SUPERHOT's 100% open-source, zero-encryption PS Vita browser VPK builder (format 3).

Zero encrypted game files, zero hosted `eboot.bin`, `plan.json`, `asset-patches.bin`, or `cg-jobs.bin`.
Everything staged under `site/web/base/` is open-source tooling, Radical metadata, pinned Steam store art,
and trophy metadata; the player's browser compiles `eboot.bin` (ShAotWasm + llvm.wasm + sdk-3d +
vita-elf-create.wasm + relpack.js + fself.js), packs Vita textures, compacts Cubemap .resS streams,
decimates static meshes via `qem_decimate.wasm`, consolidates static batches, generates `cg-jobs.bin`,
composes LiveArea art and `TROPHY.TRP`, and streams `SUPERHOT.vpk` directly to disk.

Usage:
    RADICAL_ROOT=<radical> python -I scripts/vita/stage_web.py --assemble-site <site_dir> [--radical <radical>]
    RADICAL_ROOT=<radical> python -I scripts/vita/stage_web.py --stage-open-base <base_dir> \
        --aot-toolchain-dir <dir> --sh-aot-wasm-dir <dir> --qem-wasm <qem_decimate.wasm> \
        --schemas <dir> [--store-images <dir>] [--trophies-cache <dir>] [--offline-trophies] \
        [--radical <radical>] [--version <ver>]
    RADICAL_ROOT=<radical> python -I scripts/vita/stage_web.py --verify-base <base_dir> [--radical <radical>]
    RADICAL_ROOT=<radical> python -I scripts/vita/stage_web.py --serve [PORT] [--out work/web-site]
"""

import argparse
import functools
import gzip
import hashlib
import http.server
import importlib.util
import io
import json
import os
import posixpath
import re
import secrets
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile
import zipfile
from pathlib import Path
from types import SimpleNamespace

sys.dont_write_bytecode = True

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
if str(REPO) not in sys.path:
    sys.path.insert(0, str(REPO))
if str(REPO / "tools") not in sys.path:
    sys.path.insert(0, str(REPO / "tools"))

import port  # noqa: E402
import superhot_livearea  # noqa: E402
import superhot_trophies  # noqa: E402

DEFAULT_OUT = REPO / "work" / "web-site"
GAME_PACK_PATH = REPO / "recovered" / "game-pack.json"
LIVEAREA_JSON = REPO / "recovered" / "livearea.json"
AOT_TOOLCHAIN_JSON = REPO / "web" / "aot-toolchain.json"
SCHEMAS = ("2020.3.24f1", "2020.3.22f1")
TITLE_ID = "SPHT00001"
TITLE = "SUPERHOT"
SHORT_TITLE = "SUPERHOT"
STORE_DIR = "store"
SITE_MARKER = ".radical-web-site"

HEX64_RE = re.compile(r"^[0-9a-f]{64}$")
REL_PATH_RE = re.compile(r"^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*$")
FLAT_CG_RE = re.compile(r"^cg/[A-Za-z0-9_.-]+\.cg$")
FLAT_FW_RE = re.compile(r"^aot/sh-aot-wasm/_framework/[A-Za-z0-9_.-]+\.(?:js|wasm)$")
ALLOWED_STORE_PATHS = frozenset((
    "store/capsule.jpg",
    "store/hero.jpg",
    "store/logo_2x.png",
))
CG_KEYWORD_RE = re.compile(r"^[A-Za-z0-9_]{1,128}$")
CG_MAX_MANIFEST_BYTES = 1 << 20
CG_MAX_SOURCE_BYTES = 256 << 10
CG_MAX_PROGRAMS = 4096
CG_BLEND_FACTORS = frozenset((
    "Zero", "One", "DstColor", "SrcColor", "OneMinusDstColor", "SrcAlpha", "OneMinusSrcColor",
    "DstAlpha", "OneMinusDstAlpha", "SrcAlphaSaturate", "OneMinusSrcAlpha",
))
CG_BLEND_OPS = frozenset(("Add", "Subtract", "ReverseSubtract", "Min", "Max"))

REQUIRED_AOT_FILES = (
    "aot/sources.tar.gz",
    "aot/bcl-win-11.tar.gz",
    "aot/headers.tar.gz",
    "aot/sdk.tar.gz",
    "aot/llvm.wasm.gz",
    "aot/vita-elf-create.wasm",
    "aot/qem_decimate.wasm",
)

ALLOWED_EXACT_BASE_PATHS = frozenset((
    "param.sfo",
    "radical-game.txt",
    "version.txt",
    "game-pack.json",
    "livearea.json",
    "trophies.json",
    "trophy_icons.zip",
    "builtin-cg.json",
    "cg/cg-programs.txt",
    *(f"typetrees/{v}.bin" for v in SCHEMAS),
    *REQUIRED_AOT_FILES,
    *ALLOWED_STORE_PATHS,
))

FORBIDDEN_BASENAMES = frozenset((
    "eboot.bin",
    "eboot.bin.enc",
    "plan.json",
    "plan.json.enc",
    "asset-patches.bin",
    "asset-patches.bin.enc",
    "cg-jobs.bin",
    "cg-jobs.bin.enc",
    "shader-cache.bin",
    "shader-cache.bin.enc",
))

# Python modules copied into web/py/ (site relative path -> this repo's path).
PORT_PY = {
    "builder.py": "web/builder.py",
    "build_vita_textures.py": "tools/build_vita_textures.py",
    "texture_codecs.py": "tools/texture_codecs.py",
    "asset_patches.py": "tools/asset_patches.py",
    "stream_audio.py": "tools/stream_audio.py",
    "compact_vita_streams.py": "tools/compact_vita_streams.py",
    "decimate_vita_meshes.py": "tools/decimate_vita_meshes.py",
    "consolidate_vita_static_batches.py": "tools/consolidate_vita_static_batches.py",
    "superhot_livearea.py": "tools/superhot_livearea.py",
    "superhot_trophies.py": "tools/superhot_trophies.py",
}
RADICAL_PY = {
    "subst.py": "tools/texture-subst/subst.py",
    "cg_jobs.py": "tools/web-builder/cg_jobs.py",
    "livearea.py": "tools/web-builder/livearea.py",
    "trp.py": "tools/web-builder/trp.py",
    "unityfs.py": "tools/recovered/unityfs.py",
    "engine_classes.py": "tools/recovered/engine_classes.py",
}
RADICAL_JS = (
    "zip_stream.js",
    "worker_helpers.js",
    "aot_tar.js",
    "aot_compile.js",
    "aot_pool.js",
    "aot_worker.js",
    "wasi_vfs.js",
    "relpack.js",
    "fself.js",
)
WEB_FILES = (
    "index.html",
    "style.css",
    "favicon.svg",
    "favicon-rec.svg",
    "app.js",
    "dxt.js",
    "worker.js",
    "aot_sh_worker.js",
    "pyrun.js",
    "vpk.js",
    "aot-toolchain.json",
)
PY_PACKAGES = ("UnityPy", "tpk_ar")


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(4 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


_file_sha256 = sha256_file


def git_version(repo: Path = REPO) -> str:
    r = subprocess.run(
        ["git", "-C", str(repo), "describe", "--tags", "--always", "--dirty"],
        capture_output=True, text=True, check=False,
    )
    return r.stdout.strip() if r.returncode == 0 and r.stdout.strip() else "dev"


class StoreImagesChanged(SystemExit):
    pass


def load_game_pack(path: Path = GAME_PACK_PATH) -> dict:
    doc = json.loads(Path(path).read_text(encoding="utf-8"))
    if not isinstance(doc, dict) or doc.get("format") != 1:
        raise SystemExit(f"{path}: malformed game-pack.json")
    game_cfg = doc.get("game")
    if not isinstance(game_cfg, dict):
        raise SystemExit(f"{path}: missing game section")
    binary = game_cfg.get("binary")
    managed_dir = game_cfg.get("managed_dir")
    builds = game_cfg.get("builds")
    if not isinstance(binary, str) or not binary or not isinstance(managed_dir, str) or not managed_dir:
        raise SystemExit(f"{path}: game.binary and game.managed_dir are required")
    if not isinstance(builds, list) or not builds:
        raise SystemExit(f"{path}: game.builds must be a non-empty list")
    managed_prefix = managed_dir.rstrip("/") + "/"
    for b in builds:
        if not isinstance(b, dict) or not isinstance(b.get("name"), str) or not b["name"]:
            raise SystemExit(f"{path}: malformed build entry")
        if not isinstance(b.get("binary"), str) or not HEX64_RE.fullmatch(b["binary"]):
            raise SystemExit(f"{path}: build {b['name']!r} has invalid binary SHA-256")
        files = b.get("files")
        if not isinstance(files, dict) or not files:
            raise SystemExit(f"{path}: build {b['name']!r} has empty files map")
        for rel, sha in files.items():
            if not isinstance(rel, str) or not rel or not isinstance(sha, str) or not HEX64_RE.fullmatch(sha):
                raise SystemExit(f"{path}: build {b['name']!r} has malformed pin for {rel!r}")
        if not any(rel.startswith(managed_prefix) and rel.endswith("/Assembly-CSharp.dll") for rel in files):
            raise SystemExit(f"{path}: build {b['name']!r} does not pin {managed_prefix}Assembly-CSharp.dll")
    return doc


def load_aot_toolchain_pin(pin_path: Path | None = None) -> dict:
    path = Path(pin_path) if pin_path is not None else AOT_TOOLCHAIN_JSON
    doc = json.loads(path.read_text(encoding="utf-8"))
    if doc.get("format") != 1 or doc.get("sdk_variant") != "3d":
        raise ValueError(f"{path}: invalid format or sdk_variant (expected 3d)")
    arts = doc.get("artifacts")
    if not isinstance(arts, dict):
        raise ValueError(f"{path}: missing artifacts map")
    for req in ("llvm.wasm.gz", "vita-elf-create.wasm", "headers.tar.gz", "sdk.tar.gz", "bcl-win-11.tar.gz"):
        spec = arts.get(req)
        if (not isinstance(spec, dict) or not isinstance(spec.get("size"), int)
                or spec["size"] <= 0 or not HEX64_RE.fullmatch(str(spec.get("sha256", "")))):
            raise ValueError(f"{path}: invalid artifact pin for {req}")
    llvm_spec = arts["llvm.wasm.gz"]
    if (not isinstance(llvm_spec.get("uncompressed_size"), int) or llvm_spec["uncompressed_size"] <= 0
            or not HEX64_RE.fullmatch(str(llvm_spec.get("uncompressed_sha256", "")))):
        raise ValueError(f"{path}: llvm.wasm.gz pin missing uncompressed_size/uncompressed_sha256")
    return doc


def _cg_blend_error(field: str) -> str | None:
    seen = set()
    for item in field.split(" "):
        k, eq, v = item.partition("=")
        if not eq or k not in ("blend", "blend_alpha", "op", "op_alpha"):
            return f"bad blend item {item!r} (blend=, blend_alpha=, op= or op_alpha=)"
        if k in seen:
            return f"{k} given twice"
        seen.add(k)
        if k.startswith("blend"):
            src, colon, dst = v.partition(":")
            ok = bool(colon) and src in CG_BLEND_FACTORS and dst in CG_BLEND_FACTORS
        else:
            ok = v in CG_BLEND_OPS
        if not ok:
            return f"bad {k} {v!r}"
    if "blend" not in seen:
        return "a blend field needs blend=<src>:<dst>"
    return None


def parse_cg_programs_manifest(text: str) -> set[str]:
    if len(text.encode("utf-8")) > CG_MAX_MANIFEST_BYTES:
        raise ValueError("cg-programs.txt exceeds 1 MiB limit")
    declared = set()
    seen_programs = set()
    saw_header = False
    programs = 0
    for lineno, raw in enumerate(text.replace("\r\n", "\n").split("\n"), 1):
        if not raw or raw.startswith("#"):
            continue
        if any(ord(c) < 32 and c != "\t" for c in raw):
            raise ValueError(f"cg-programs.txt line {lineno}: control character")
        if not saw_header:
            if raw != "radical-cg-programs 1":
                raise ValueError(f"cg-programs.txt line {lineno}: unexpected header {raw!r}")
            saw_header = True
            continue
        cols = raw.split("\t")
        if len(cols) not in (6, 7) or cols[0] != "program":
            raise ValueError(f"cg-programs.txt line {lineno}: malformed row {raw!r}")
        if len(cols) == 7:
            why = _cg_blend_error(cols[6])
            if why:
                raise ValueError(f"cg-programs.txt line {lineno}: {why}")
        shader, pass_str, kws_str = cols[1], cols[2], cols[3]
        if not shader or len(shader) > 256 or shader != shader.strip(" "):
            raise ValueError(f"cg-programs.txt line {lineno}: bad shader name {shader!r}")
        if not re.fullmatch(r"0|[1-9][0-9]{0,2}", pass_str) or int(pass_str) > 255:
            raise ValueError(f"cg-programs.txt line {lineno}: bad pass index {pass_str!r}")
        if kws_str == "-":
            kw_key = ()
        else:
            kws = kws_str.split(" ")
            if any(not CG_KEYWORD_RE.fullmatch(k) for k in kws) or len(set(kws)) != len(kws):
                raise ValueError(f"cg-programs.txt line {lineno}: bad keywords {kws_str!r}")
            kw_key = tuple(sorted(kws))
        prog_key = (shader, int(pass_str), kw_key)
        if prog_key in seen_programs:
            raise ValueError(f"cg-programs.txt line {lineno}: duplicate program declaration for {shader!r} pass {pass_str}")
        seen_programs.add(prog_key)
        for fname in (cols[4], cols[5]):
            rel = f"cg/{fname}"
            if not FLAT_CG_RE.fullmatch(rel) or len(fname) > 200:
                raise ValueError(f"cg-programs.txt line {lineno}: unsafe shader filename {fname!r}")
            declared.add(rel)
        programs += 1
        if programs > CG_MAX_PROGRAMS:
            raise ValueError(f"cg-programs.txt: more than {CG_MAX_PROGRAMS} programs")
    if not saw_header:
        raise ValueError('cg-programs.txt: missing "radical-cg-programs 1" header')
    if not seen_programs:
        raise ValueError("cg-programs.txt: declares zero shader programs")
    return declared


def store_images(livearea_json: Path, from_dir=None, cache_dir=None, opener=None, log=print) -> dict[str, bytes]:
    """Returns `{source_name: bytes}` of SUPERHOT's pinned Steam store images, verified against `recovered/livearea.json`."""
    cfg = superhot_livearea.load_config(livearea_json)
    fix = (
        "Nothing was staged or deployed; the site already online is unchanged. Inspect the updated image, "
        "update its SHA-256 in recovered/livearea.json, verify tools/superhot_livearea.py, and stage again."
    )
    out = {}
    if from_dir is not None:
        folder = Path(from_dir)
        for name, (remote, pinned) in cfg["sources"].items():
            path = next((folder / n for n in (name, remote) if (folder / n).is_file()), None)
            if path is None:
                raise StoreImagesChanged(f"STORE IMAGE MISSING: {folder} has no {name} (Steam's {remote}). {fix}")
            data = path.read_bytes()
            got = sha256_bytes(data)
            if got != pinned:
                raise StoreImagesChanged(
                    f"STORE IMAGE CHANGED: {path} has SHA-256 {got}, recovered/livearea.json pins {pinned} "
                    f"for Steam's {remote}. {fix}"
                )
            out[name] = data
        return out
    if cache_dir is None:
        raise ValueError("store_images needs cache_dir to download into")
    try:
        paths_map = superhot_livearea.fetch_sources(cfg, cache_dir, force=True, log=log, opener=opener)
    except superhot_livearea.StoreImageError as e:
        if e.changed:
            url, got = e.changed[0]
            raise StoreImagesChanged(
                f"STORE IMAGE CHANGED: Steam's {e.remote_name} ({url}) has SHA-256 {got}, "
                f"recovered/livearea.json pins {e.pinned}. {fix}"
            ) from None
        raise StoreImagesChanged(
            f"STORE IMAGE MISSING: no Steam CDN served {e.remote_name} for app {e.app_id} ("
            + "; ".join(f"{url}: {err}" for url, err in e.failed)
            + "). Nothing was staged or deployed."
        ) from None
    for name, path in paths_map.items():
        data = Path(path).read_bytes()
        if sha256_bytes(data) != cfg["sources"][name][1]:
            raise StoreImagesChanged(f"STORE IMAGE CHANGED: {path} isn't the pinned {name}. {fix}")
        out[name] = data
    return out


def trophy_assets(out_dir: Path, *, cache_dir=None, store_dir=None, offline=False) -> tuple[bytes, bytes]:
    dst = Path(out_dir)
    dst.mkdir(parents=True, exist_ok=True)
    meta_path = dst / "trophies.json"
    zip_path = dst / "trophy_icons.zip"
    superhot_trophies.export_meta(
        out_path=meta_path,
        icons_zip=zip_path,
        lock_path=superhot_trophies.DEFAULT_LOCK,
        cache_dir=Path(cache_dir) if cache_dir is not None else None,
        store_dir=Path(store_dir) if store_dir is not None else superhot_trophies.DEFAULT_STORE_DIR,
        offline=offline,
    )
    return meta_path.read_bytes(), zip_path.read_bytes()


def python_bundle() -> tuple[bytes, dict]:
    """Zips the pure-Python packages Pyodide doesn't ship (`UnityPy` without native extensions, `tpk_ar`)."""
    import importlib
    import importlib.metadata as md

    buf = io.BytesIO()
    versions = {}
    with zipfile.ZipFile(buf, "w", zipfile.ZIP_DEFLATED) as zf:
        for name in PY_PACKAGES:
            mod = importlib.import_module(name)
            root = Path(mod.__file__).parent
            for f in sorted(root.rglob("*")):
                if f.is_dir() or "__pycache__" in f.parts or f.suffix in (".pyd", ".so", ".pyc", ".dll"):
                    continue
                info = zipfile.ZipInfo(f"{name}/{f.relative_to(root).as_posix()}", (1980, 1, 1, 0, 0, 0))
                info.compress_type = zipfile.ZIP_DEFLATED
                zf.writestr(info, f.read_bytes())
            dist = md.distribution(name)
            versions[name] = dist.version
            for lic in [p for p in (dist.files or []) if "LICENSE" in str(p).upper() or "COPYING" in str(p).upper()]:
                info = zipfile.ZipInfo(f"licenses/{name}/{Path(str(lic)).name}", (1980, 1, 1, 0, 0, 0))
                info.compress_type = zipfile.ZIP_DEFLATED
                zf.writestr(info, Path(dist.locate_file(lic)).read_bytes())
    return buf.getvalue(), versions


def _is_safe_rel_path(rel: str) -> bool:
    if not isinstance(rel, str) or not rel or rel.startswith("/") or "\\" in rel:
        return False
    if any(ord(ch) < 32 for ch in rel):
        return False
    parts = rel.split("/")
    if any(p in ("", ".", "..") or ":" in p for p in parts):
        return False
    return posixpath.normpath(rel) == rel and bool(REL_PATH_RE.fullmatch(rel))


def _is_nonneg_int(val) -> bool:
    return isinstance(val, int) and not isinstance(val, bool) and val >= 0


def _is_link_or_reparse(path: Path) -> bool:
    try:
        st = os.lstat(path)
    except OSError:
        return False
    return stat.S_ISLNK(st.st_mode) or bool(getattr(st, "st_file_attributes", 0) & 0x400)


def _ensure_safe_output_dir(dst_dir: Path, *, kind: str, marker_files: tuple[str, ...], repo: Path = REPO) -> Path:
    """Refuses protected roots, tracked repo directories outside work/, symlinks/junctions, or unrelated folders."""
    abs_raw = Path(os.path.abspath(os.fspath(dst_dir)))
    for cur in (abs_raw, *abs_raw.parents):
        if _is_link_or_reparse(cur):
            raise ValueError(f"refusing to write {kind} through symlink or reparse point: {cur}")
    dst = abs_raw.resolve(strict=False)
    if dst.parent == dst:
        raise ValueError(f"refusing to write {kind} to filesystem root: {dst}")
    cwd = Path.cwd().resolve()
    repo_root = Path(repo).resolve()
    work_root = (repo_root / "work").resolve()
    try:
        home = Path.home().resolve()
    except RuntimeError:
        home = None
    for protected in (cwd, repo_root, home):
        if protected is not None and (dst == protected or protected.is_relative_to(dst)):
            raise ValueError(f"refusing to overwrite protected directory {dst} for {kind}")
    if dst.is_relative_to(repo_root) and not (dst != work_root and dst.is_relative_to(work_root)):
        raise ValueError(f"refusing to overwrite tracked repository path {dst} for {kind}")
    if dst.exists():
        if not dst.is_dir():
            raise ValueError(f"destination exists and is not a directory: {dst}")
        if (dst / ".git").exists():
            raise ValueError(f"refusing to overwrite git checkout {dst} for {kind}")
        if any(dst.iterdir()):
            missing = [m for m in marker_files if not (dst / m).is_file()]
            if missing:
                raise ValueError(
                    f"refusing to overwrite non-empty {kind} directory {dst} without expected markers "
                    f"(missing {', '.join(missing)})"
                )
    return dst


def _replace_dir_atomically(src_dir: Path, dst_dir: Path):
    """Atomically swaps `src_dir` into `dst_dir` with rollback on Windows/POSIX."""
    dst = Path(dst_dir)
    if _is_link_or_reparse(dst):
        raise ValueError(f"destination is a symlink or reparse point: {dst}")
    had_dst = dst.exists()
    if had_dst and not dst.is_dir():
        raise ValueError(f"destination exists and is not a directory: {dst}")
    backup = dst.parent / f".{dst.name}.bak-{secrets.token_hex(6)}"
    if had_dst:
        os.replace(dst, backup)
    try:
        os.replace(src_dir, dst)
    except BaseException:
        if had_dst and backup.exists() and not dst.exists():
            os.replace(backup, dst)
        raise
    if had_dst and backup.exists():
        shutil.rmtree(backup, ignore_errors=True)


def _make_deterministic_tar_gz(entries: list[tuple[str, bytes]]) -> bytes:
    buf = io.BytesIO()
    with gzip.GzipFile(filename="", mode="wb", fileobj=buf, mtime=0) as gz:
        with tarfile.open(fileobj=gz, mode="w", format=tarfile.USTAR_FORMAT) as tf:
            for name, data in sorted(entries, key=lambda kv: kv[0]):
                if not _is_safe_rel_path(name):
                    raise ValueError(f"unsafe tar member path: {name!r}")
                info = tarfile.TarInfo(name=name)
                info.size = len(data)
                info.mtime = 0
                info.mode = 0o644
                info.uid = 0
                info.gid = 0
                info.uname = ""
                info.gname = ""
                tf.addfile(info, io.BytesIO(data))
    return buf.getvalue()


def pack_sh_aot_sources(repo: Path = REPO) -> bytes:
    """Packs SUPERHOT's open-source SHCompat C# sources into a deterministic tar.gz."""
    compat_dir = Path(repo) / "recovered" / "compat"
    cs_files = sorted(compat_dir.glob("*.cs"))
    if not cs_files:
        raise FileNotFoundError(f"No SHCompat .cs sources found in {compat_dir}")
    entries = [(f"compat/{f.name}", f.read_bytes()) for f in cs_files]
    return _make_deterministic_tar_gz(entries)


def _load_radical_web_builder(radical_root: Path):
    wb_dir = Path(radical_root) / "tools" / "web-builder"
    if str(wb_dir) not in sys.path:
        sys.path.insert(0, str(wb_dir))
    import export_base  # noqa: E402
    import export_builtin_cg  # noqa: E402
    return export_base, export_builtin_cg


def assemble_site(out_dir: Path, radical_root: Path, repo: Path = REPO) -> Path:
    """Stages the static browser UI, Radical JS tools, and Pyodide Python bundle (without web/base/)."""
    dst = _ensure_safe_output_dir(
        Path(out_dir),
        kind="static site",
        marker_files=(SITE_MARKER, ".nojekyll", "web/py/files.json"),
        repo=repo,
    )
    radical = Path(radical_root).resolve()
    repo_root = Path(repo).resolve()
    bundle, versions = python_bundle()

    dst.parent.mkdir(parents=True, exist_ok=True)
    tmp = dst.parent / f".{dst.name}.tmp-{secrets.token_hex(6)}"
    try:
        tmp.mkdir(parents=False, exist_ok=False)
        web = tmp / "web"
        web.mkdir(parents=True, exist_ok=True)
        for name in WEB_FILES:
            shutil.copy2(repo_root / "web" / name, web / name)
        shutil.copy2(repo_root / "tools" / "web-aot" / "sh_aot_wasm.mjs", web / "sh_aot_wasm.mjs")
        for name in RADICAL_JS:
            shutil.copy2(radical / "tools" / "web-builder" / name, web / name)

        py = web / "py"
        py.mkdir(exist_ok=True)
        listing = []
        for site_rel, src_rel in list(PORT_PY.items()) + [(k, None) for k in RADICAL_PY]:
            data = (repo_root / src_rel).read_bytes() if src_rel else (radical / RADICAL_PY[site_rel]).read_bytes()
            dst_f = py / site_rel
            dst_f.parent.mkdir(parents=True, exist_ok=True)
            dst_f.write_bytes(data)
            listing.append({"path": site_rel, "size": len(data), "sha256": sha256_bytes(data)})
        (py / "packages.zip").write_bytes(bundle)
        listing.append({"path": "packages.zip", "size": len(bundle), "sha256": sha256_bytes(bundle)})
        (py / "files.json").write_text(
            json.dumps({"files": listing, "packages": versions}, indent=1) + "\n",
            encoding="utf-8",
        )
        (tmp / "index.html").write_text(
            '<!doctype html><meta http-equiv="refresh" content="0; url=web/">\n',
            encoding="utf-8",
        )
        (tmp / ".nojekyll").write_text("", encoding="utf-8")
        (tmp / SITE_MARKER).write_text("superhot-radical-web-site\n", encoding="utf-8")
        _replace_dir_atomically(tmp, dst)
        tmp = None
    finally:
        if tmp is not None and tmp.exists():
            shutil.rmtree(tmp, ignore_errors=True)
    return dst


def stage_open_base(
    base_dir: Path,
    *,
    radical_root: Path,
    aot_toolchain_dir: Path,
    sh_aot_wasm_dir: Path,
    qem_wasm_path: Path,
    schemas_dir: Path,
    store_images_dir: Path | None = None,
    trophies_cache_dir: Path | None = None,
    offline_trophies: bool = False,
    version: str | None = None,
    repo: Path = REPO,
    pin_path: Path | None = None,
) -> dict:
    """Builds a 100% open-source, zero-encryption format-3 web/base/ directory."""
    dst = _ensure_safe_output_dir(
        Path(base_dir),
        kind="web base",
        marker_files=("base-manifest.json", "param.sfo"),
        repo=repo,
    )
    radical = Path(radical_root).resolve()
    repo_root = Path(repo).resolve()
    export_base, export_builtin_cg = _load_radical_web_builder(radical)

    pin = load_aot_toolchain_pin(pin_path)
    tc_dir = Path(aot_toolchain_dir)
    wasm_fw = Path(sh_aot_wasm_dir) / "wwwroot" / "_framework"
    if not wasm_fw.is_dir():
        wasm_fw = Path(sh_aot_wasm_dir) / "_framework"
    if not (wasm_fw / "dotnet.js").is_file():
        raise FileNotFoundError(f"Missing published ShAotWasm _framework/dotnet.js under {sh_aot_wasm_dir}")
    qem_p = Path(qem_wasm_path)
    if not qem_p.is_file():
        raise FileNotFoundError(f"Missing qem_decimate.wasm: {qem_p}")
    qem_bytes = qem_p.read_bytes()
    if len(qem_bytes) < 8 or qem_bytes[:4] != b"\x00asm":
        raise ValueError(f"{qem_p}: not a valid WebAssembly binary")

    ver = version if version is not None else git_version(repo_root)
    radical_sources = export_base._radical_sources_digest(radical)
    gp_doc = load_game_pack(repo_root / "recovered" / "game-pack.json")
    build_names = [b["name"] for b in gp_doc["game"]["builds"]]
    build_name = build_names[0]
    vita_cfg = gp_doc["vita"]
    gp_ns = SimpleNamespace(
        name=gp_doc["name"],
        vita=SimpleNamespace(
            title_id=vita_cfg["title_id"],
            title=vita_cfg["title"],
            short_title=vita_cfg.get("short_title"),
            platform=vita_cfg["platform"],
            cg_programs=vita_cfg.get("cg_programs"),
            env=vita_cfg.get("env"),
        ),
    )

    param_sfo = export_base.make_param_sfo(
        TITLE,
        TITLE_ID,
        short_title=SHORT_TITLE,
        extended_memory=True,
    )
    radical_game_txt = export_base.make_packaged_game_txt(
        gp_ns,
        layout="app0",
        texture_pack_rel=None,
    )
    builtin_cg_doc = export_builtin_cg.extract_builtin_cg(radical)
    builtin_cg_bytes = (json.dumps(builtin_cg_doc, separators=(",", ":"), sort_keys=True) + "\n").encode("utf-8")
    sources_gz = pack_sh_aot_sources(repo_root)

    with tempfile.TemporaryDirectory(prefix="sh-stage-assets-") as asset_tmp:
        asset_tmp_p = Path(asset_tmp)
        store_cache = asset_tmp_p / "store-cache"
        store_map = store_images(
            repo_root / "recovered" / "livearea.json",
            from_dir=store_images_dir,
            cache_dir=store_cache,
        )
        trp_meta_bytes, trp_icons_bytes = trophy_assets(
            asset_tmp_p / "trophies",
            cache_dir=trophies_cache_dir,
            store_dir=store_images_dir if store_images_dir is not None else store_cache,
            offline=offline_trophies,
        )

    dst.parent.mkdir(parents=True, exist_ok=True)
    tmp = dst.parent / f".{dst.name}.tmp-{secrets.token_hex(6)}"
    try:
        tmp.mkdir(parents=False, exist_ok=False)
        files_list = []

        def write_entry(rel: str, data: bytes):
            if not _is_safe_rel_path(rel):
                raise ValueError(f"unsafe relative path: {rel!r}")
            p = tmp / rel
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_bytes(data)
            files_list.append({
                "path": rel,
                "size": len(data),
                "sha256": sha256_bytes(data),
            })

        write_entry("param.sfo", param_sfo)
        write_entry("radical-game.txt", radical_game_txt)
        write_entry("version.txt", (ver + "\n").encode("utf-8"))
        write_entry("game-pack.json", (repo_root / "recovered" / "game-pack.json").read_bytes())
        write_entry("livearea.json", (repo_root / "recovered" / "livearea.json").read_bytes())
        write_entry("trophies.json", trp_meta_bytes)
        write_entry("trophy_icons.zip", trp_icons_bytes)
        write_entry("builtin-cg.json", builtin_cg_bytes)

        for name, data in sorted(store_map.items()):
            write_entry(f"{STORE_DIR}/{name}", data)

        schemas_p = Path(schemas_dir)
        for sv in SCHEMAS:
            sp = schemas_p / f"{sv}.bin"
            if not sp.is_file():
                raise FileNotFoundError(f"Missing type-tree schema {sp}")
            write_entry(f"typetrees/{sv}.bin", sp.read_bytes())

        cg_dir = repo_root / "recovered" / "cg"
        cg_manifest_bytes = (cg_dir / "cg-programs.txt").read_bytes()
        declared_cg = parse_cg_programs_manifest(cg_manifest_bytes.decode("utf-8"))
        write_entry("cg/cg-programs.txt", cg_manifest_bytes)
        for rel in sorted(declared_cg):
            src_cg = cg_dir / rel.split("/", 1)[1]
            if not src_cg.is_file():
                raise FileNotFoundError(f"Missing declared Cg program {src_cg}")
            write_entry(rel, src_cg.read_bytes())

        write_entry("aot/sources.tar.gz", sources_gz)
        write_entry("aot/qem_decimate.wasm", qem_bytes)

        for dst_name, spec in sorted(pin["artifacts"].items()):
            src_art = tc_dir / spec["asset"]
            if not src_art.is_file():
                raise FileNotFoundError(f"Missing AOT toolchain asset {src_art}")
            blob = src_art.read_bytes()
            if len(blob) != spec["size"] or sha256_bytes(blob) != spec["sha256"]:
                raise ValueError(
                    f"AOT toolchain asset {src_art} digest mismatch: "
                    f"size={len(blob)} (want {spec['size']}), sha256={sha256_bytes(blob)} (want {spec['sha256']})"
                )
            write_entry(f"aot/{dst_name}", blob)

        fw_count = 0
        for p in sorted(wasm_fw.iterdir()):
            if not p.is_file() or _is_link_or_reparse(p):
                continue
            if p.suffix not in (".js", ".wasm"):
                continue
            write_entry(f"aot/sh-aot-wasm/_framework/{p.name}", p.read_bytes())
            fw_count += 1
        if fw_count == 0:
            raise ValueError(f"No .js/.wasm files found in {wasm_fw}")

        files_list.sort(key=lambda e: e["path"])
        llvm_pin = pin["artifacts"]["llvm.wasm.gz"]
        manifest = {
            "format": 3,
            "aot_mode": "browser",
            "aot_backend": "dn2cpp",
            "layout": "app0",
            "title_id": TITLE_ID,
            "build": build_name,
            "builds": build_names,
            "provenance": {
                "radical_sources": radical_sources,
            },
            "aot_toolchain": {
                "repo": pin["repo"],
                "tag": pin["tag"],
                "sdk_variant": pin["sdk_variant"],
                "llvm_uncompressed": {
                    "size": llvm_pin["uncompressed_size"],
                    "sha256": llvm_pin["uncompressed_sha256"],
                },
            },
            "web": {
                "version": ver,
            },
            "files": files_list,
        }
        (tmp / "base-manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
        validate_base_dir(tmp, radical_root=radical)
        _replace_dir_atomically(tmp, dst)
        tmp = None
        return manifest
    finally:
        if tmp is not None and tmp.exists():
            shutil.rmtree(tmp, ignore_errors=True)


def validate_base_dir(base_dir: Path, *, radical_root: Path | None = None) -> dict:
    """Validates a staged format-3 open-source SUPERHOT web/base/ directory fail-closed."""
    base = Path(base_dir)
    if _is_link_or_reparse(base) or not base.is_dir():
        raise ValueError(f"{base}: web base must be a real directory")
    manifest_path = base / "base-manifest.json"
    if not manifest_path.is_file():
        raise ValueError(f"{manifest_path}: missing base-manifest.json")
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    if not isinstance(manifest, dict):
        raise ValueError(f"{manifest_path}: manifest must be a JSON object")
    if manifest.get("format") != 3 or manifest.get("aot_mode") != "browser":
        raise ValueError(f"{manifest_path}: expected format 3 with aot_mode='browser'")
    if "encryption" in manifest:
        raise ValueError(f"{manifest_path}: must not declare encryption")
    if manifest.get("title_id") != TITLE_ID:
        raise ValueError(f"{manifest_path}: expected title_id {TITLE_ID!r}, got {manifest.get('title_id')!r}")
    if manifest.get("aot_backend") != "dn2cpp" or manifest.get("layout") != "app0":
        raise ValueError(f"{manifest_path}: expected dn2cpp/app0 base")
    prov = manifest.get("provenance") or {}
    if not isinstance(prov.get("radical_sources"), str) or not HEX64_RE.fullmatch(prov["radical_sources"]):
        raise ValueError(f"{manifest_path}: missing valid provenance.radical_sources")
    tc = manifest.get("aot_toolchain") or {}
    uncomp = tc.get("llvm_uncompressed") or {}
    if (tc.get("sdk_variant") != "3d" or not _is_nonneg_int(uncomp.get("size")) or uncomp["size"] <= 0
            or not isinstance(uncomp.get("sha256"), str) or not HEX64_RE.fullmatch(uncomp["sha256"])):
        raise ValueError(f"{manifest_path}: missing valid aot_toolchain (sdk_variant='3d', llvm_uncompressed)")

    entries = manifest.get("files")
    if not isinstance(entries, list) or not entries:
        raise ValueError(f"{manifest_path}: files list must be non-empty")

    by_path = {}
    seen_lower = set()
    for entry in entries:
        if not isinstance(entry, dict):
            raise ValueError(f"{manifest_path}: malformed file entry")
        if "encrypted" in entry:
            raise ValueError(f"{manifest_path}: must not contain encrypted entry {entry.get('path')!r}")
        rel = entry.get("path")
        size = entry.get("size")
        sha = entry.get("sha256")
        if not _is_safe_rel_path(rel) or rel == "base-manifest.json":
            raise ValueError(f"{manifest_path}: unsafe or reserved path {rel!r}")
        low = rel.lower()
        if low in seen_lower:
            raise ValueError(f"{manifest_path}: duplicate manifest path {rel!r}")
        seen_lower.add(low)
        if not _is_nonneg_int(size) or not isinstance(sha, str) or not HEX64_RE.fullmatch(sha):
            raise ValueError(f"{manifest_path}: invalid size/sha256 for {rel!r}")
        bname = low.rsplit("/", 1)[-1]
        if low.endswith(".enc") or low.startswith("il2cpp_data/") or low.startswith("shader-cache") or bname in FORBIDDEN_BASENAMES:
            raise ValueError(f"{manifest_path}: forbidden game-derived path {rel!r}")
        if (rel not in ALLOWED_EXACT_BASE_PATHS
                and not FLAT_CG_RE.fullmatch(rel)
                and not FLAT_FW_RE.fullmatch(rel)):
            raise ValueError(f"{manifest_path}: unlisted path {rel!r}")
        by_path[rel] = (size, sha)

    missing = sorted(ALLOWED_EXACT_BASE_PATHS - set(by_path))
    if missing:
        raise ValueError(f"{manifest_path}: missing required files: {', '.join(missing)}")
    if "aot/sh-aot-wasm/_framework/dotnet.js" not in by_path:
        raise ValueError(f"{manifest_path}: missing aot/sh-aot-wasm/_framework/dotnet.js")

    actual_files = set()
    for p in base.rglob("*"):
        if _is_link_or_reparse(p):
            raise ValueError(f"{p}: symlinks/reparse points are not allowed in web base")
        st = os.lstat(p)
        if stat.S_ISDIR(st.st_mode):
            continue
        if not stat.S_ISREG(st.st_mode):
            raise ValueError(f"{p}: non-regular file in web base")
        rel = p.relative_to(base).as_posix()
        if not _is_safe_rel_path(rel):
            raise ValueError(f"{p}: unsafe relative path {rel!r}")
        actual_files.add(rel)

    expected_files = set(by_path) | {"base-manifest.json"}
    extra = sorted(actual_files - expected_files)
    if extra:
        raise ValueError(f"{base}: unexpected files not listed in base-manifest.json: {', '.join(extra)}")
    absent = sorted(expected_files - actual_files)
    if absent:
        raise ValueError(f"{base}: files missing on disk: {', '.join(absent)}")

    for rel, (want_size, want_sha) in sorted(by_path.items()):
        p = base / rel
        if p.stat().st_size != want_size:
            raise ValueError(f"{p}: size {p.stat().st_size} != manifest {want_size}")
        got_sha = sha256_file(p)
        if got_sha != want_sha:
            raise ValueError(f"{p}: sha256 {got_sha} != manifest {want_sha}")

    gp_doc = load_game_pack(base / "game-pack.json")
    gp_builds = [b["name"] for b in gp_doc["game"]["builds"]]
    if manifest.get("build") not in gp_builds:
        raise ValueError(
            f"{manifest_path}: build {manifest.get('build')!r} is not in game-pack.json ({gp_builds})"
        )
    if "builds" in manifest:
        m_builds = manifest.get("builds")
        if (not isinstance(m_builds, list) or not m_builds
                or not all(isinstance(b, str) and b for b in m_builds)
                or len(m_builds) != len(set(m_builds))
                or set(m_builds) != set(gp_builds)):
            raise ValueError(
                f"{manifest_path}: builds {m_builds!r} does not match game-pack.json ({gp_builds})"
            )

    la_cfg = superhot_livearea.load_config(base / "livearea.json")
    want_store = {f"{STORE_DIR}/{name}": sha for name, (_remote, sha) in la_cfg["sources"].items()}
    if set(want_store) != ALLOWED_STORE_PATHS:
        raise ValueError(
            f"{base / 'livearea.json'}: store sources do not match pinned allowlist "
            f"(got={sorted(want_store)}, expected={sorted(ALLOWED_STORE_PATHS)})"
        )
    actual_store = {rel for rel in by_path if rel.startswith(f"{STORE_DIR}/")}
    if actual_store != ALLOWED_STORE_PATHS:
        raise ValueError(
            f"{base}: store/ files do not match pinned allowlist "
            f"(missing={sorted(ALLOWED_STORE_PATHS - actual_store)}, extra={sorted(actual_store - ALLOWED_STORE_PATHS)})"
        )
    for store_rel, want_sha in sorted(want_store.items()):
        if by_path[store_rel][1] != want_sha:
            raise ValueError(f"{base / store_rel}: sha256 {by_path[store_rel][1]} != livearea.json pin {want_sha}")

    cg_manifest_path = base / "cg" / "cg-programs.txt"
    declared_cg = parse_cg_programs_manifest(cg_manifest_path.read_text(encoding="utf-8"))
    for rel in sorted(declared_cg):
        cg_bytes = (base / rel).read_bytes()
        if not cg_bytes or len(cg_bytes) > CG_MAX_SOURCE_BYTES or b"\0" in cg_bytes or not cg_bytes.strip(b" \t\r\n"):
            raise ValueError(f"{base / rel}: shader source is empty, contains NUL, or exceeds 256 KiB")
    if radical_root is not None:
        pack_py = Path(radical_root) / "tools" / "recovered" / "pack.py"
        if pack_py.is_file():
            spec = importlib.util.spec_from_file_location("_radical_pack_cg_check", pack_py)
            mod = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(mod)
            try:
                mod.cg_program_files(cg_manifest_path, where="base/cg/cg-programs.txt")
            except mod.PackError as exc:
                raise ValueError(str(exc)) from None
    manifest_cg = {p for p in by_path if FLAT_CG_RE.fullmatch(p)}
    if manifest_cg != declared_cg:
        raise ValueError(
            f"{base}: shader files do not match cg-programs.txt "
            f"(extra={sorted(manifest_cg - declared_cg)}, missing={sorted(declared_cg - manifest_cg)})"
        )

    return manifest


def _serve(site_dir: Path, host: str = "127.0.0.1", port_num: int = 8080):
    class _NoCacheHandler(http.server.SimpleHTTPRequestHandler):
        def end_headers(self):
            self.send_header("Cache-Control", "no-store")
            super().end_headers()

    handler = functools.partial(_NoCacheHandler, directory=str(site_dir))
    server = http.server.ThreadingHTTPServer((host, port_num), handler)
    print(f"Serving {site_dir} at http://{host}:{port_num}/web/ (Ctrl+C to stop)", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("\nStopped.", flush=True)
    finally:
        server.server_close()


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--assemble-site", metavar="SITE_DIR", help="stage clean static UI/scripts into SITE_DIR")
    ap.add_argument("--stage-open-base", metavar="BASE_DIR", help="build format-3 open-source web/base/ into BASE_DIR")
    ap.add_argument("--verify-base", metavar="BASE_DIR", help="validate a staged format-3 web/base/ directory")
    ap.add_argument("--radical", help="Radical checkout")
    ap.add_argument("--aot-toolchain-dir", help="directory containing pinned aot-toolchain-v1 assets (with sdk-3d.tar.gz)")
    ap.add_argument("--sh-aot-wasm-dir", help="published ShAotWasm directory containing wwwroot/_framework")
    ap.add_argument("--qem-wasm", help="path to compiled qem_decimate.wasm")
    ap.add_argument("--schemas", help="directory containing 2020.3.24f1.bin and 2020.3.22f1.bin")
    ap.add_argument("--store-images", help="local directory holding pinned Steam store images")
    ap.add_argument("--trophies-cache", help="cache directory for trophy icons")
    ap.add_argument("--offline-trophies", action="store_true", help="only use cached trophy icons")
    ap.add_argument("--version", help="override version string written to version.txt")
    ap.add_argument("--out", default=str(DEFAULT_OUT), help="site directory for --serve (default work/web-site)")
    ap.add_argument("--serve", nargs="?", const=8080, type=int, metavar="PORT", help="serve site locally")
    a = ap.parse_args(argv)

    if a.verify_base:
        rad = Path(a.radical).resolve() if a.radical else None
        if rad is None:
            try:
                rad = port.locate().radical(needs=("web_builder",), exe=False)
            except SystemExit:
                rad = None
        try:
            manifest = validate_base_dir(Path(a.verify_base), radical_root=rad)
        except (OSError, ValueError) as exc:
            sys.exit(f"invalid web base {a.verify_base}: {exc}")
        print(
            f"Verified open-source base {a.verify_base}: {len(manifest['files'])} files "
            f"(format {manifest['format']}, title {manifest['title_id']}, sdk {manifest['aot_toolchain']['sdk_variant']})",
            flush=True,
        )
        return

    radical = (
        Path(a.radical).resolve()
        if a.radical
        else port.locate().radical(needs=("texture_subst", "web_builder"), exe=False)
    )

    if a.assemble_site:
        assemble_site(Path(a.assemble_site), radical_root=radical)
        print(f"Assembled clean open-source site UI into {a.assemble_site}", flush=True)

    if a.stage_open_base:
        missing_opts = [
            flag for flag, val in (
                ("--aot-toolchain-dir", a.aot_toolchain_dir),
                ("--sh-aot-wasm-dir", a.sh_aot_wasm_dir),
                ("--qem-wasm", a.qem_wasm),
            ) if not val
        ]
        if missing_opts:
            sys.exit(f"--stage-open-base requires {', '.join(missing_opts)}")
        schemas = Path(a.schemas) if a.schemas else radical / "work" / "typetrees"
        manifest = stage_open_base(
            Path(a.stage_open_base),
            radical_root=radical,
            aot_toolchain_dir=Path(a.aot_toolchain_dir),
            sh_aot_wasm_dir=Path(a.sh_aot_wasm_dir),
            qem_wasm_path=Path(a.qem_wasm),
            schemas_dir=schemas,
            store_images_dir=Path(a.store_images) if a.store_images else None,
            trophies_cache_dir=Path(a.trophies_cache) if a.trophies_cache else None,
            offline_trophies=a.offline_trophies,
            version=a.version,
        )
        print(
            f"Staged open-source base into {a.stage_open_base}: {len(manifest['files'])} files "
            f"(format {manifest['format']}, title {manifest['title_id']})",
            flush=True,
        )

    if a.serve is not None:
        _serve(Path(a.assemble_site or a.out), port_num=a.serve)


if __name__ == "__main__":
    main()
