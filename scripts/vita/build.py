"""Builds SUPERHOT for the PS Vita (`SPHT00001`) via Radical's dn2cpp pipeline.

Matches the release shader policy of xob0t/rubinite-radical and xob0t/mrb-radical:
- Release builds (`--release`, and the default when no shader mode is passed) export
  `app0:cg-jobs.bin` (`--first-launch-shaders`) so the PS Vita compiles shaders on first
  launch using `libshacccg.suprx`, resuming from checkpoints if interrupted. Release builds
  refuse precompiled caches and test controls, and verify the resulting VPK.
- Local development builds can pass `--precompile-shaders` (uses local PC `psp2cgc` when
  available, or Vita3K fallback, packing `app0:shader-cache.bin`) or `--vita-shader-cache DIR`
  for fast iteration without on-device first-launch compilation, or `--no-shaders` for
  on-demand runtime compilation.

Usage:
    python -I scripts/vita/build.py [--release] [--game <SUPERHOT folder>] [stages ...] [build.py options ...]
    python -I scripts/vita/build.py --precompile-shaders [--vita-test-controls] [stages ...] [build.py options ...]
"""

import os
from pathlib import Path
import subprocess
import sys
import zipfile

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
sys.path.insert(0, str(REPO))
import port  # noqa: E402

RESERVED = ("pack", "work", "arch", "backend")
DEFAULT_VITA_OPT = "-O2"
SCHEMAS = ("2020.3.24f1", "2020.3.22f1")
VPK = port.WORK / "recovered-build" / "armv7-dn2cpp" / "vpk" / "radical_vita_game.vpk"
KNOWN_STAGES = ("tools", "recover", "repair", "link", "il2cpp", "package", "vpk")
_VALUE_OPTS = frozenset({
    "--arch", "--config", "--backend", "--game", "--dn2cpp", "--dotnet", "--preserve-list",
    "--rewind", "--signatures", "--engine", "--cecil", "--unity", "--rewind-output",
    "--recovered", "--vita-host", "--vita-jobs", "--vita-heap-mb", "--vita-opt",
    "--vita-gc-time-slice-ms", "--vita-livearea", "--vita-trophy", "--vita-shader-cache",
    "--dn2cpp-float-semantics", "--schemas", "--radical-exe", "--precompile-backend",
    "--psp2cgc", "--precompile-jobs",
})
_RCGJ_MAGIC = b"RCGJ"


def _head(args):
    return args[:args.index("--")] if "--" in args else list(args)


def _has_opt(args, name):
    flag = f"--{name}"
    prefix = f"--{name}="
    return any(a == flag or a.startswith(prefix) for a in _head(args))


def _opt_value(args, name):
    head = _head(args)
    flag = f"--{name}"
    prefix = f"--{name}="
    for i, a in enumerate(head):
        if a == flag and i + 1 < len(head):
            return head[i + 1]
        if a.startswith(prefix):
            return a.split("=", 1)[1]
    return None


def _strip_flag(args, name):
    flag = f"--{name}"
    out = []
    for i, a in enumerate(args):
        if a == "--":
            out.extend(args[i:])
            break
        if a == flag:
            continue
        out.append(a)
    return out


def _stages_in(args):
    head = _head(args)
    return [
        a for i, a in enumerate(head)
        if a in KNOWN_STAGES and (i == 0 or head[i - 1] not in _VALUE_OPTS)
    ]


def reserved(args):
    """Arguments that would override wrapper-owned options (--pack, --work, --arch, --backend)."""
    out = []
    for a in _head(args):
        if not a.startswith("--") or len(a) < 3:
            continue
        name = a[2:].split("=", 1)[0]
        if any(r.startswith(name) for r in RESERVED):
            out.append(a)
    return out


def needs_package_or_vpk(args):
    stages = _stages_in(args)
    return (not stages) or ("package" in stages) or ("vpk" in stages)


def runs_vpk(args):
    stages = _stages_in(args)
    return (not stages) or ("vpk" in stages)


def shader_mode(args, *, release=False):
    """Resolves the Vita shader preparation mode for `args`.

    Returns one of:
    - "first-launch": export app0:cg-jobs.bin (--first-launch-shaders) for on-device compilation
    - "precompile": precompile GXP blobs on PC (--precompile-shaders) into app0:shader-cache.bin
    - "cache": pack an explicit precompiled directory (--vita-shader-cache)
    - "on-demand": ship neither (runtime compilation on demand; local dev only)
    """
    has_first = _has_opt(args, "first-launch-shaders")
    has_precomp = _has_opt(args, "precompile-shaders")
    has_cache = _has_opt(args, "vita-shader-cache")
    has_none = _has_opt(args, "no-shaders")
    chosen = sum(bool(x) for x in (has_first, has_precomp, has_cache, has_none))
    if chosen > 1:
        raise ValueError(
            "Choose at most one of --first-launch-shaders, --precompile-shaders, "
            "--vita-shader-cache, or --no-shaders."
        )
    if release:
        if has_precomp or has_cache:
            raise ValueError(
                "Precompiled shaders are for local builds only. Rebuild with --first-launch-shaders."
            )
        if has_none:
            raise ValueError(
                "Release builds need cg-jobs.bin. Rebuild with --first-launch-shaders."
            )
        if _has_opt(args, "vita-test-controls"):
            raise ValueError("Release builds cannot enable --vita-test-controls.")
        return "first-launch"
    if has_precomp:
        return "precompile"
    if has_cache:
        return "cache"
    if has_none:
        return "on-demand"
    return "first-launch"


def verify_release_vpk(vpk_path):
    """Checks that a release VPK ships cg-jobs.bin and excludes precompiled caches and test controls."""
    vpk = Path(vpk_path)
    if not vpk.is_file():
        raise ValueError(f"Release VPK missing: {vpk}")
    with zipfile.ZipFile(vpk, "r") as zf:
        names = set(zf.namelist())
        lower = {n.lower(): n for n in names}
        precomp = sorted(n for n in names if n.lower() == "shader-cache.bin" or n.lower().startswith("shader-cache/"))
        if precomp:
            raise ValueError(
                "Precompiled shaders are for local builds only. Rebuild with --first-launch-shaders "
                f"(found {', '.join(precomp)} in {vpk.name})."
            )
        if "cg-jobs.bin" not in lower:
            raise ValueError(f"Release VPK needs cg-jobs.bin. Rebuild with --first-launch-shaders ({vpk.name}).")
        jobs_name = lower["cg-jobs.bin"]
        jobs_info = zf.getinfo(jobs_name)
        if jobs_info.file_size < len(_RCGJ_MAGIC):
            raise ValueError(f"Release VPK has an empty or truncated cg-jobs.bin ({jobs_info.file_size} bytes).")
        with zf.open(jobs_name, "r") as stream:
            magic = stream.read(len(_RCGJ_MAGIC))
        if magic != _RCGJ_MAGIC:
            raise ValueError(f"Release VPK cg-jobs.bin has unexpected header {magic!r} (expected {_RCGJ_MAGIC!r}).")
        if "radical-game.txt" not in lower:
            raise ValueError(f"Release VPK is missing radical-game.txt ({vpk.name}).")
        cfg = zf.read(lower["radical-game.txt"]).decode("utf-8", errors="replace")
        for line in cfg.splitlines():
            parts = line.strip().split()
            if not parts:
                continue
            key = parts[0].lower()
            if key == "shader_cache":
                raise ValueError(f"Release VPK radical-game.txt sets shader_cache: {line.strip()}")
            if key == "test_controls" and len(parts) > 1 and parts[1].lower() not in ("0", "false", "off"):
                raise ValueError(f"Release VPK radical-game.txt enables test_controls: {line.strip()}")
    return jobs_info.file_size


def ensure_schemas(engine, schemas_dir):
    """Generates Unity 2020.3.24f1 and 2020.3.22f1 type-tree schemas when missing."""
    schemas = Path(schemas_dir)
    if all((schemas / f"{v}.bin").is_file() for v in SCHEMAS):
        return schemas
    cmd = [sys.executable, "-I", str(Path(engine) / "tools" / "typetrees" / "gen_schema.py"),
           *SCHEMAS, "--out", str(schemas)]
    subprocess.run(cmd, check=True)
    return schemas


def build_command(engine, game, args, *, schemas=None, release=False):
    """Constructs the Radical tools/recovered/build.py invocation for a PS Vita build."""
    bad = reserved(args)
    if bad:
        raise ValueError(f"{', '.join(bad)}: owned by scripts/vita/build.py (recovered/, work/, armv7, dn2cpp)")
    mode = shader_mode(args, release=release)
    forwarded = _strip_flag(_strip_flag(args, "release"), "no-shaders")
    extra = []
    if not _has_opt(forwarded, "game"):
        extra += ["--game", str(game)]
    if not _has_opt(forwarded, "vita-opt"):
        extra.append(f"--vita-opt={DEFAULT_VITA_OPT}")
    if needs_package_or_vpk(forwarded):
        if mode == "first-launch" and not _has_opt(forwarded, "first-launch-shaders"):
            extra.append("--first-launch-shaders")
        if mode in ("first-launch", "precompile"):
            if not _has_opt(forwarded, "schemas"):
                extra += ["--schemas", str(port.SCHEMAS if schemas is None else schemas)]
            if not _has_opt(forwarded, "radical-exe"):
                exe = Path(engine) / "build" / ("radical.exe" if os.name == "nt" else "radical")
                if exe.is_file():
                    extra += ["--radical-exe", str(exe)]
    return [
        sys.executable, "-I", str(Path(engine) / "tools" / "recovered" / "build.py"),
        "--pack", str(port.PACK),
        "--work", str(port.WORK),
        "--backend", "dn2cpp",
        "--arch", "armv7",
        *extra,
        *forwarded,
    ]


def main(argv=None):
    raw_args = list(sys.argv[1:] if argv is None else argv)
    if raw_args and raw_args[0] in ("-h", "--help"):
        print(__doc__.strip())
        return 0
    release = _has_opt(raw_args, "release")
    try:
        mode = shader_mode(raw_args, release=release)
    except ValueError as err:
        sys.exit(str(err))
    locator = port.locate()
    engine = locator.radical(needs=("pipeline", "port_helpers", "vita_target"), exe=False)
    game_opt = _opt_value(raw_args, "game")
    game = Path(game_opt) if game_opt else port.installed_game(locator)
    schemas_opt = _opt_value(raw_args, "schemas")
    schemas = Path(schemas_opt) if schemas_opt else port.SCHEMAS
    if needs_package_or_vpk(raw_args) and mode in ("first-launch", "precompile"):
        ensure_schemas(engine, schemas)
    try:
        cmd = build_command(engine, game, raw_args, schemas=schemas, release=release)
    except ValueError as err:
        sys.exit(str(err))
    env = dict(os.environ, MONO_CECIL=str(port.cecil()), RADICAL_ROOT=str(engine))
    rc = subprocess.run(cmd, env=env).returncode
    if rc != 0:
        return rc
    if release and runs_vpk(raw_args):
        try:
            jobs_size = verify_release_vpk(VPK)
        except ValueError as err:
            sys.exit(str(err))
        print(f"release VPK verified: {VPK} (cg-jobs.bin {jobs_size} bytes, no precompiled cache)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
