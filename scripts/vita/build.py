"""Builds SUPERHOT for the PS Vita (`SPHT00001`) via Radical's dn2cpp pipeline.

Matches the release shader, LiveArea, and trophy policy of xob0t/rubinite-radical and xob0t/mrb-radical:
- Release builds (`--release`) export
  `app0:cg-jobs.bin` (`--first-launch-shaders`) so the PS Vita compiles shaders on first
  launch using `libshacccg.suprx`, resuming from checkpoints if interrupted. Release builds
  refuse precompiled caches, `--no-livearea`, `--no-trophies`, and test controls, and verify
  the resulting VPK.
- Local development builds default to `--precompile-shaders` (uses local PC `psp2cgc` when
  available, or Vita3K fallback, packing `app0:shader-cache.bin`). Pass `--vita-shader-cache DIR`
  for fast iteration without on-device first-launch compilation, or `--no-shaders` for
  on-demand runtime compilation.
- When running the `vpk` stage (including default all-stage builds), this wrapper automatically
  generates verified PS Vita LiveArea art in `work/livearea/` from `recovered/livearea.json`
  (`tools/superhot_livearea.py`) and passes `--vita-livearea` unless `--no-livearea` or an
  explicit `--vita-livearea` is given, and generates `work/trophies/TROPHY.TRP` from
  `trophies.lock` (`tools/superhot_trophies.py`) and passes `--vita-trophy SPHT00001_00=<path>`
  unless `--no-trophies` or an explicit `--vita-trophy` is given. Use `--export-livearea [DIR]`
  or `--export-trophies [DIR]` to generate those assets without building.

Usage:
    python -I scripts/vita/build.py [--release] [--game <SUPERHOT folder>] [stages ...] [build.py options ...]
    python -I scripts/vita/build.py --export-livearea [DIR]
    python -I scripts/vita/build.py --export-trophies [DIR]
    python -I scripts/vita/build.py --precompile-shaders [--no-livearea] [--no-trophies] [--vita-test-controls] [stages ...] [build.py options ...]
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
LIVEAREA_DIR = port.WORK / "livearea"
TROPHIES_DIR = port.WORK / "trophies"
TROPHIES_COMM_ID = "SPHT00001_00"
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
_TRP_MAGIC = b"\xdc\xa2\x4d\x00"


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


def parse_livearea_args(args):
    """Strips LiveArea wrapper flags (`--no-livearea`, `--export-livearea [DIR]`) from `args`."""
    forwarded = []
    no_livearea = False
    export_livearea = None
    i = 0
    while i < len(args):
        a = args[i]
        if a == "--":
            forwarded.extend(args[i:])
            break
        if a == "--no-livearea":
            no_livearea = True
            i += 1
        elif a == "--export-livearea":
            if i + 1 < len(args) and not args[i + 1].startswith("-") and args[i + 1] not in KNOWN_STAGES:
                export_livearea = args[i + 1]
                i += 2
            else:
                export_livearea = ""
                i += 1
        elif a.startswith("--export-livearea="):
            export_livearea = a.split("=", 1)[1]
            i += 1
        else:
            forwarded.append(a)
            i += 1
    return forwarded, no_livearea, export_livearea


def want_livearea(args, *, no_livearea=False):
    """Whether this invocation should auto-generate and inject PS Vita LiveArea art."""
    if no_livearea or _has_opt(args, "no-livearea") or _has_opt(args, "vita-livearea"):
        return False
    return runs_vpk(args)


def export_livearea(engine, out_dir=LIVEAREA_DIR, *, force=False):
    """Generates verified PS Vita LiveArea art in `out_dir` from `recovered/livearea.json`."""
    for p in (str(Path(engine) / "tools" / "web-builder"), str(REPO / "tools")):
        if p not in sys.path:
            sys.path.insert(0, p)
    import superhot_livearea  # noqa: E402
    superhot_livearea._set_idle_priority()
    superhot_livearea.build_livearea(out_dir=Path(out_dir), force=force)
    return Path(out_dir)


def parse_trophy_args(args):
    """Strips trophy wrapper flags (`--no-trophies`, `--export-trophies [DIR]`) from `args`."""
    forwarded = []
    no_trophies = False
    export_trophies_dir = None
    i = 0
    while i < len(args):
        a = args[i]
        if a == "--":
            forwarded.extend(args[i:])
            break
        if a == "--no-trophies":
            no_trophies = True
            i += 1
        elif a == "--export-trophies":
            if i + 1 < len(args) and not args[i + 1].startswith("-") and args[i + 1] not in KNOWN_STAGES:
                export_trophies_dir = args[i + 1]
                i += 2
            else:
                export_trophies_dir = ""
                i += 1
        elif a.startswith("--export-trophies="):
            export_trophies_dir = a.split("=", 1)[1]
            i += 1
        else:
            forwarded.append(a)
            i += 1
    return forwarded, no_trophies, export_trophies_dir


def want_trophies(args, *, no_trophies=False):
    """Whether this invocation should auto-generate and inject PS Vita TROPHY.TRP."""
    if no_trophies or _has_opt(args, "no-trophies") or _has_opt(args, "vita-trophy"):
        return False
    return runs_vpk(args)


def export_trophies(engine, out_dir=TROPHIES_DIR, *, force=False, offline=False):
    """Generates verified PS Vita TROPHY.TRP in `out_dir` from `trophies.lock` (`tools/superhot_trophies.py`)."""
    for p in (str(Path(engine) / "tools" / "web-builder"), str(REPO / "tools")):
        if p not in sys.path:
            sys.path.insert(0, p)
    import superhot_trophies  # noqa: E402
    superhot_trophies._set_idle_priority()
    return superhot_trophies.build_trophies(out_dir=Path(out_dir), force=force, offline=offline)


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
    if has_first:
        return "first-launch"
    if has_cache:
        return "cache"
    if has_none:
        return "on-demand"
    return "precompile"


def verify_release_vpk(vpk_path):
    """Checks that a release VPK ships cg-jobs.bin + TROPHY.TRP and excludes precompiled caches and test controls."""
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
        trophy_member = f"sce_sys/trophy/{TROPHIES_COMM_ID}/TROPHY.TRP"
        if trophy_member not in names:
            raise ValueError(f"Release VPK is missing {trophy_member} ({vpk.name}).")
        trp_info = zf.getinfo(trophy_member)
        if trp_info.file_size < len(_TRP_MAGIC):
            raise ValueError(f"Release VPK has an empty or truncated {trophy_member} ({trp_info.file_size} bytes).")
        with zf.open(trophy_member, "r") as stream:
            trp_magic = stream.read(len(_TRP_MAGIC))
        if trp_magic != _TRP_MAGIC:
            raise ValueError(
                f"Release VPK {trophy_member} has unexpected header {trp_magic!r} (expected {_TRP_MAGIC!r})."
            )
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


def build_command(engine, game, args, *, schemas=None, release=False, livearea=None, trophy=None):
    """Constructs the Radical tools/recovered/build.py invocation for a PS Vita build."""
    bad = reserved(args)
    if bad:
        raise ValueError(f"{', '.join(bad)}: owned by scripts/vita/build.py (recovered/, work/, armv7, dn2cpp)")
    has_no_livearea = _has_opt(args, "no-livearea")
    if has_no_livearea and _has_opt(args, "vita-livearea"):
        raise ValueError("--no-livearea conflicts with --vita-livearea.")
    if release and has_no_livearea:
        raise ValueError("Release builds require PS Vita LiveArea art; remove --no-livearea.")
    has_no_trophies = _has_opt(args, "no-trophies")
    if has_no_trophies and _has_opt(args, "vita-trophy"):
        raise ValueError("--no-trophies conflicts with --vita-trophy.")
    if release and has_no_trophies:
        raise ValueError("Release builds require PS Vita trophies; remove --no-trophies.")
    mode = shader_mode(args, release=release)
    forwarded = _strip_flag(
        _strip_flag(_strip_flag(_strip_flag(args, "release"), "no-shaders"), "no-livearea"),
        "no-trophies",
    )
    extra = []
    if not _has_opt(forwarded, "game"):
        extra += ["--game", str(game)]
    if not _has_opt(forwarded, "vita-opt"):
        extra.append(f"--vita-opt={DEFAULT_VITA_OPT}")
    if livearea is not None and runs_vpk(forwarded) and not _has_opt(forwarded, "vita-livearea"):
        extra += ["--vita-livearea", str(livearea)]
    if trophy is not None and runs_vpk(forwarded) and not _has_opt(forwarded, "vita-trophy"):
        extra += ["--vita-trophy", f"{TROPHIES_COMM_ID}={trophy}"]
    if needs_package_or_vpk(forwarded):
        if mode == "first-launch" and not _has_opt(forwarded, "first-launch-shaders"):
            extra.append("--first-launch-shaders")
        if mode == "precompile" and not _has_opt(forwarded, "precompile-shaders"):
            extra.append("--precompile-shaders")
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
    args, no_livearea, export_la = parse_livearea_args(raw_args)
    args, no_trophies, export_trp = parse_trophy_args(args)
    release = _has_opt(args, "release")
    if no_livearea and _has_opt(args, "vita-livearea"):
        sys.exit("--no-livearea conflicts with --vita-livearea.")
    if release and no_livearea:
        sys.exit("Release builds require PS Vita LiveArea art; remove --no-livearea.")
    if no_trophies and _has_opt(args, "vita-trophy"):
        sys.exit("--no-trophies conflicts with --vita-trophy.")
    if release and no_trophies:
        sys.exit("Release builds require PS Vita trophies; remove --no-trophies.")
    locator = port.locate()

    exported_la_dir = None
    if export_la is not None:
        la_engine = locator.radical(needs=("port_helpers", "web_builder"), exe=False)
        target_dir = Path(export_la).resolve() if export_la else LIVEAREA_DIR
        try:
            exported_la_dir = export_livearea(la_engine, out_dir=target_dir)
        except (ValueError, RuntimeError, OSError) as err:
            sys.exit(f"livearea: {err}")
        print(f"exported LiveArea art: {exported_la_dir}")

    exported_trp_path = None
    if export_trp is not None:
        trp_engine = locator.radical(needs=("port_helpers", "web_builder"), exe=False)
        target_dir = Path(export_trp).resolve() if export_trp else TROPHIES_DIR
        try:
            exported_trp_path = export_trophies(trp_engine, out_dir=target_dir)
        except (ValueError, RuntimeError, OSError) as err:
            sys.exit(f"trophies: {err}")
        print(f"exported PS Vita trophies: {exported_trp_path}")

    if (export_la is not None or export_trp is not None) and not args:
        return 0

    try:
        mode = shader_mode(args, release=release)
    except ValueError as err:
        sys.exit(str(err))
    do_livearea = want_livearea(args, no_livearea=no_livearea)
    do_trophies = want_trophies(args, no_trophies=no_trophies)
    needs = ["pipeline", "port_helpers", "vita_target"]
    if do_livearea or _has_opt(args, "vita-livearea") or do_trophies or _has_opt(args, "vita-trophy"):
        needs.append("web_builder")
    engine = locator.radical(needs=tuple(needs), exe=False)
    game_opt = _opt_value(args, "game")
    game = Path(game_opt) if game_opt else port.installed_game(locator)
    schemas_opt = _opt_value(args, "schemas")
    schemas = Path(schemas_opt) if schemas_opt else port.SCHEMAS
    if needs_package_or_vpk(args) and mode in ("first-launch", "precompile"):
        ensure_schemas(engine, schemas)
    la_dir = None
    if do_livearea:
        if exported_la_dir is not None:
            la_dir = exported_la_dir
        else:
            try:
                la_dir = export_livearea(engine, out_dir=LIVEAREA_DIR)
            except (ValueError, RuntimeError, OSError) as err:
                sys.exit(f"livearea: {err}")
    trp_path = None
    if do_trophies:
        if exported_trp_path is not None:
            trp_path = exported_trp_path
        else:
            try:
                trp_path = export_trophies(engine, out_dir=TROPHIES_DIR)
            except (ValueError, RuntimeError, OSError) as err:
                sys.exit(f"trophies: {err}")
    try:
        cmd = build_command(
            engine, game, args, schemas=schemas, release=release, livearea=la_dir, trophy=trp_path
        )
    except ValueError as err:
        sys.exit(str(err))
    env = dict(os.environ, MONO_CECIL=str(port.cecil()), RADICAL_ROOT=str(engine))
    rc = subprocess.run(cmd, env=env).returncode
    if rc != 0:
        return rc
    if release and runs_vpk(args):
        try:
            jobs_size = verify_release_vpk(VPK)
        except ValueError as err:
            sys.exit(str(err))
        print(
            f"release VPK verified: {VPK} "
            f"(cg-jobs.bin {jobs_size} bytes, {TROPHIES_COMM_ID} TROPHY.TRP, no precompiled cache)"
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
