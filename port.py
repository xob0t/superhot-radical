"""Build and exercise the offline PC port using a verified local copy of SUPERHOT."""

import argparse
import hashlib
import importlib.util
import io
import os
from pathlib import Path
import subprocess
import sys
from urllib.request import urlopen
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parent
WORK = ROOT / "work"
PACK = ROOT / "recovered"
PACKAGE = WORK / "recovered-build" / "x64-dn2cpp"
SCHEMAS = WORK / "typetrees"
API = {"pipeline": 4, "port_helpers": 1, "run_harness": 3, "vita_target": 10, "vita_staging": 1, "texture_subst": 3, "web_builder": 6, "web_site": 1}
CECIL_URL = "https://api.nuget.org/v3-flatcontainer/mono.cecil/0.10.0-beta6/mono.cecil.0.10.0-beta6.nupkg"
CECIL_SHA = "61a263ba2fcb56cea081d8efce125ab55c42e08b169567d08bce5e58ecb1072d"


def load_module(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def locate():
    override = os.environ.get("RADICAL_ROOT")
    roots = [Path(override)] if override else (
        path for parent in ROOT.parents for path in (parent / "radical", parent / "projects/radical")
    )
    for root in roots:
        helper = root / "tools/port_locate.py"
        if helper.is_file():
            return load_module("port_locate", helper).Locator(ROOT, API)
    sys.exit("Set RADICAL_ROOT to the Radical checkout.")


def cecil():
    env_cecil = os.environ.get("MONO_CECIL")
    if env_cecil:
        path = Path(env_cecil)
        if path.is_file():
            if hashlib.sha256(path.read_bytes()).hexdigest() != CECIL_SHA:
                sys.exit(f"Unexpected Mono.Cecil version in {path}")
            return path
    path = WORK / "Mono.Cecil.dll"
    if not path.exists():
        with urlopen(CECIL_URL, timeout=60) as response, ZipFile(io.BytesIO(response.read())) as archive:
            data = archive.read("lib/net40/Mono.Cecil.dll")
        if hashlib.sha256(data).hexdigest() != CECIL_SHA:
            sys.exit("Unexpected Mono.Cecil download")
        path.write_bytes(data)
    if hashlib.sha256(path.read_bytes()).hexdigest() != CECIL_SHA:
        sys.exit(f"Unexpected Mono.Cecil version in {path}")
    return path


def build(engine, game):
    tools = engine / "tools"
    subprocess.run([sys.executable, "-I", tools / "typetrees/gen_schema.py",
                    "2020.3.24f1", "2020.3.22f1", "--out", SCHEMAS], check=True)
    subprocess.run([sys.executable, "-I", tools / "recovered/build.py", "--pack", PACK,
                    "--work", WORK, "--backend", "dn2cpp", "--game", game,
                    "--dn2cpp-float-semantics", "mono",
                    "recover", "repair", "link", "il2cpp", "package"],
                   env=dict(os.environ, MONO_CECIL=str(cecil())), check=True)


def _harness(engine):
    harness = load_module("coverage_common", engine / "tools/coverage/common.py")
    if not hasattr(harness, "dn2cpp_command"):
        sys.exit(f"Update Radical at {engine} for verified dn2cpp launches.")
    return harness


def verified_assembly(engine, game):
    return _harness(engine).verified_dn2cpp_assembly(game, PACK, PACKAGE)


def launch(engine, game, frames, work, env):
    if env.get("RADICAL_WINDOW") != "normal" and not 1 <= frames <= 2147483647:
        raise ValueError("a hidden run needs a positive frame count")
    cmd = _harness(engine).dn2cpp_command(engine / "build/radical.exe", game, work, SCHEMAS, frames,
                                          pack=PACK, package=PACKAGE)
    work.mkdir(parents=True, exist_ok=True)
    return subprocess.call(cmd, env=env, cwd=work)


def run(engine, game, frames, *, work=WORK, env=None):
    source = os.environ if env is None else env
    forced = dict(RADICAL_WINDOW="hidden", RADICAL_AUDIO="null", RADICAL_FIXED_DT="1")
    env = {k: v for k, v in source.items() if k.upper() not in forced}
    env.update(forced)
    return launch(engine, game, frames, work, env)


def play(engine, game, frames):
    # A manual session must never inherit a scripted route or a test data overlay.
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("RADICAL_")}
    env.update(RADICAL_WINDOW="normal", RADICAL_AUDIO="device")
    return launch(engine, game, frames, WORK / "desktop", env)


def installed_game(locator):
    prog86 = Path(os.environ.get("ProgramFiles(x86)", os.environ.get("ProgramFiles", ".")))
    steam = prog86 / "Steam/steamapps/common/SUPERHOT"
    system_drive = os.environ.get("SystemDrive", "C:")
    gog = Path(f"{system_drive}/GOG Games/SUPERHOT")
    gog_galaxy = prog86 / "GOG Galaxy/Games/SUPERHOT"
    return locator.game("SUPERHOT_GAME", (steam, gog, gog_galaxy))


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("action", choices=("build", "run", "play"),
                        help="build the package, run a hidden test, or play in a normal PC window")
    parser.add_argument("--game", type=Path, help="folder containing SH_Data (or set SUPERHOT_GAME)")
    parser.add_argument("--frames", type=int, help="frame limit (run defaults to 120, play runs until closed)")
    args = parser.parse_args()
    if args.frames is not None and not 1 <= args.frames <= 2147483647:
        parser.error("--frames must be between 1 and 2147483647")
    locator = locate()
    engine = locator.radical(needs=API, exe=args.action != "build")
    game = (args.game or installed_game(locator)).resolve()
    WORK.mkdir(exist_ok=True)
    if args.action == "run":
        return run(engine, game, args.frames or 120)
    if args.action == "play":
        return play(engine, game, args.frames or 0)
    build(engine, game)


if __name__ == "__main__":
    sys.exit(main())
