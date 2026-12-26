"""Prepare SUPERHOT's Switch C++ package or stage a locally built NRO and original assets."""

import argparse
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
import port  # noqa: E402

WORK = port.WORK / "switch"
SCHEMAS = ("2020.3.24f1", "2020.3.22f1")


def data_names():
    # Original SH_Data inventory of Steam build 27089675. A closed list keeps
    # desktop code, overlays and unrelated local additions out of the SD tree.
    yield from (
        "app.info", "boot.config", "globalgamemanagers", "globalgamemanagers.assets",
        "globalgamemanagers.assets.resS", "resources.assets", "resources.assets.resS",
        "resources.resource", "RuntimeInitializeOnLoads.json", "ScriptingAssemblies.json",
        "Resources/unity default resources", "Resources/unity_builtin_extra",
        "StreamingAssets/AttractSceneClipH264.mp4", "StreamingAssets/Events-SPRH.0-0E4F819A.man",
        "StreamingAssets/IDENT.mp4", "StreamingAssets/SaveIcon.png",
        "StreamingAssets/unity5trailer_short.mp4", "StreamingAssets/your_video_here.txt",
    )
    for suffix in ("", "2", "3", "5", "8", "10", "11"):
        yield f"StreamingAssets/Movies/ss{suffix}.mp4"
    for i in range(39):
        yield f"level{i}"
        yield f"sharedassets{i}.assets"
        # Only files with external streams have a .resS companion.
        if i not in (1, 7, 24):
            yield f"level{i}.resS"
        if i not in (2, 7):
            yield f"sharedassets{i}.assets.resS"


def checked_install(engine, game):
    pipeline = port.load_module("recovered_build", engine / "tools/recovered/build.py")
    try:
        return pipeline, pipeline.check_game(game, pipeline.packs.load(port.PACK))
    except pipeline.Refused as exc:
        sys.exit(str(exc))


def prepare(engine, game, work):
    checked_install(engine, game)
    work.mkdir(parents=True, exist_ok=True)
    tools = engine / "tools"
    subprocess.run([sys.executable, "-I", tools / "typetrees/gen_schema.py", *SCHEMAS,
                    "--out", work / "typetrees"], check=True)
    subprocess.run([sys.executable, "-I", tools / "recovered/build.py", "--pack", port.PACK,
                    "--work", work, "--arch", "switch-arm64", "--backend", "dn2cpp", "--game", game,
                    "--dn2cpp-float-semantics", "mono", "recover", "repair", "link", "il2cpp", "package"],
                   env=dict(os.environ, MONO_CECIL=str(port.cecil())), check=True)
    package = work / "recovered-build/switch-arm64-dn2cpp"
    if not (package / "cpp/generated.cpp").is_file():
        sys.exit(f"Missing generated C++ in {package / 'cpp'}")
    print(f"RADICAL_SWITCH_GAME={package}")


def stage(engine, game, work, nro, schemas):
    target = work / "sdmc/switch/superhot"
    if not target.resolve().is_relative_to(work) or target.resolve().is_relative_to(game):
        sys.exit(f"Expected a local staging directory outside the game install: {target}")
    if target.exists() or target.is_symlink():
        sys.exit(f"Already staged at {target}. Move it aside or choose another --work directory.")
    pipeline, checked = checked_install(engine, game)
    try:
        data = pipeline.install_dir(game, "SH_Data")
        files = {Path("Data") / name: pipeline.install_file(data, name) for name in data_names()}
    except pipeline.Refused as exc:
        sys.exit(str(exc))

    with nro.open("rb") as f:
        if f.read(20)[16:] != b"NRO0":
            sys.exit(f"Expected a Switch NRO at {nro}")
    files[Path("radical.nro")] = nro
    for version in SCHEMAS:
        schema = schemas / f"{version}.bin"
        header = struct.pack("<4sII", b"RTTS", 1, len(version)) + version.encode("ascii")
        with schema.open("rb") as f:
            if f.read(len(header)) != header:
                sys.exit(f"Expected a {version} type-tree schema at {schema}")
        files[Path("schemas") / schema.name] = schema

    # Publish only a complete copy. Never merge old overlays or overwrite saves.
    target.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=target.parent) as tmp:
        staged = Path(tmp) / "superhot"
        for rel, source in files.items():
            dest = staged / rel
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, dest)
        staged.rename(target)
    print(f"{checked.build}: staged {len(files)} files at {target}")


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    commands = parser.add_subparsers(dest="action", required=True)
    build = commands.add_parser("prepare", allow_abbrev=False, help="generate schemas and the dn2cpp package")
    copy = commands.add_parser("stage", allow_abbrev=False, help="assemble a local sdmc tree")
    for command in (build, copy):
        command.add_argument("--game", type=Path, help="Steam folder containing SH_Data (or SUPERHOT_GAME)")
        command.add_argument("--work", type=Path, default=WORK, help="workspace (default: work/switch)")
    copy.add_argument("--nro", type=Path, required=True, help="SUPERHOT NRO from the Linux cross-build")
    copy.add_argument("--schemas", type=Path, help="prepared schemas (default: <work>/typetrees)")
    args = parser.parse_args()
    locator = port.locate()
    engine = locator.radical(needs=("pipeline", "port_helpers"), exe=False)
    game = (args.game or port.installed_game(locator)).resolve()
    work = args.work.resolve()
    if not work.is_relative_to(port.WORK.resolve()) or work.is_relative_to(game):
        parser.error("--work must be under this port's work/ and outside the game install")
    try:
        if args.action == "prepare":
            prepare(engine, game, work)
        else:
            stage(engine, game, work, args.nro, args.schemas or work / "typetrees")
    except subprocess.CalledProcessError as exc:
        sys.exit(exc.returncode)
    except OSError as exc:
        sys.exit(str(exc))


if __name__ == "__main__":
    main()
