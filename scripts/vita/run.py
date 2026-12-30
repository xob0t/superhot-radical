"""Runs SUPERHOT's Vita build on Vita3K on the Vita host (Radical's tools/recovered/vita_emu.sh),
holding staged data versions via stage.request.

Adapted from xob0t/mrb-radical and xob0t/rubinite-radical (MIT, (c) 2026 xob0t) scripts/vita/run.py.

    python -I scripts/vita/run.py [--vpk <vpk>] [--out work/vita/emu] [vita_emu.sh options ...]
"""

import argparse
import importlib.util
import shutil
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
DEFAULT_VPK = REPO / "work" / "recovered-build" / "armv7-dn2cpp" / "vpk" / "radical_vita_game.vpk"
DEFAULT_OUT = REPO / "work" / "vita" / "emu"


def stage_data():
    spec = importlib.util.spec_from_file_location("superhot_stage_data", HERE / "stage_data.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def own_envs(rest):
    names = set()
    for i, arg in enumerate(rest):
        if arg == "--env" and i + 1 < len(rest):
            names.add(rest[i + 1].split("=", 1)[0])
        elif arg.startswith("--env="):
            names.add(arg[len("--env="):].split("=", 1)[0])
    return names


def find_bash(radical=None):
    if radical is not None:
        helper = Path(radical) / "tools" / "find_bash.py"
        if helper.is_file():
            spec = importlib.util.spec_from_file_location("radical_find_bash", helper)
            mod = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(mod)
            return mod.find_bash() or "bash"
    return shutil.which("bash") or "bash"


def command(radical, vpk, out, rest, req=None, lock=None):
    cmd = [find_bash(radical), str(Path(radical) / "tools" / "recovered" / "vita_emu.sh"),
           "--vpk", str(vpk), "--out", str(out)]
    if req:
        cmd += ["--stage-request", req, "--stage-lock", lock]
    return cmd + list(rest)


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--vpk", default=str(DEFAULT_VPK))
    ap.add_argument("--out", default=str(DEFAULT_OUT))
    a, rest = ap.parse_known_args(argv)
    st = stage_data()
    st.destinations(st.pack_vita_data())
    own = own_envs(rest) & {"RADICAL_DATA", "RADICAL_SCHEMAS"}
    req = None if own else st.vita_path(st.request())
    if req:
        print(f"holding what {req} names, for the run")
    cmd = command(st.radical_root(), Path(a.vpk).resolve(), Path(a.out).resolve(), rest, req, st.LOCK_NAME)
    sys.stdout.flush()
    return subprocess.run(cmd).returncode


if __name__ == "__main__":
    sys.exit(main())
