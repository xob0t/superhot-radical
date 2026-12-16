"""Verify offline progress across an existing first clear and menu return. Never launches a player."""

import argparse
import hashlib
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_intro
import check_menu_return

# SHA-256 of complete files from isolated Unity 2020.3.24f1 runs of the two routes.
# The first save after Continue and its backup both retain the preceding quit snapshot.
FIRST_CLEAR = {
    "super.hot": "4f8ffe32058ba5bf95e7b32a30af7c0430b0319e56f4fdeebe2fc15cdaa71f85",
    "super_2.hot": "f45e13b36f9428d5657951c274898f70178ed9b4279efdca4d83eef156e794d9",
    "super_3.hot": "15c108c96169f9d989983dfab8a0932898b329cc3556f8ffdc77f4fff268030f",
}
MENU_RETURN = {
    "super.hot": FIRST_CLEAR["super_3.hot"],
    "super_2.hot": "ceebff62ecc59852c017a5bda386d8d64712eafc24ae2e83da0377809b994d8a",
    "super_3.hot": "60b8da679b89731697e057caee0c51b518b5a0f945bb3f04e57f8cf10535e890",
}


def check_files(folder, expected):
    for name, digest in expected.items():
        path = folder / name
        if hashlib.sha256(path.read_bytes()).hexdigest() != digest:
            raise ValueError(f"{path} differs from the Unity save")


def check(first, resumed):
    first_calls = check_intro.check(first, require_clean=True, advance=True)
    resume_calls = check_menu_return.check(resumed)
    for root, calls, digests in ((first, first_calls, FIRST_CLEAR), (resumed, resume_calls, MENU_RETURN)):
        if calls.get("PlayerManager.OnApplicationQuit") != (1, 0):
            raise ValueError(f"{root} expected one successful PlayerManager.OnApplicationQuit")
        check_files(root / "sandbox/SUPERHOT_Team/SUPERHOT", digests)
    check_files(resumed / "sandbox/SUPERHOT_Team/SUPERHOT_bak", {"super.hot": FIRST_CLEAR["super_3.hot"]})
    print("PASS both quit callbacks, six Unity save snapshots and the resumed backup.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("first", type=Path, help="first-clear capture from check_intro.py --advance")
    parser.add_argument("resumed", type=Path, help="check_menu_return.py capture resumed from that first clear")
    args = parser.parse_args()
    try:
        check(args.first, args.resumed)
    except (OSError, ValueError) as error:
        sys.exit(f"FAIL {error}")
