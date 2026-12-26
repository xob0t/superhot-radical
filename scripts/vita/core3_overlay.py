"""Prepare a first-life-only Core stage 3 benchmark overlay from the local Vita pack."""
import argparse
import hashlib
import json
from pathlib import Path


def build_overlay(pack, output):
    import UnityPy

    entries = json.loads((pack / "staging.json").read_text(encoding="utf-8"))["consolidated"]
    record, = [e for e in entries if e["name"] == "level33"]
    source = (pack / "consolidated" / "level33").read_bytes()
    if hashlib.sha256(source).hexdigest() != record["consolidated_sha256"]:
        raise ValueError("level33 does not match staging.json")

    # Awake selects the initial controller by name. Swap just the final digit
    # of the two inactive roots. Their authored timelines and children stay put.
    names = {f"LevelFlowControlLevel{i}": str(3 - i) for i in (0, 3)}
    modified = bytearray(source)
    found = set()
    for obj in UnityPy.load(source).file.objects.values():
        if obj.type.name != "GameObject":
            continue
        go = obj.read()
        name = go.m_Name
        if name not in names:
            continue
        data = obj.get_raw_data()
        token = name.encode("ascii")
        if name in found or go.m_IsActive or data.count(token) != 1:
            raise ValueError(f"unexpected flow root {name}")
        found.add(name)
        offset = obj.byte_start + data.index(token) + len(token) - 1
        if modified[offset] != token[-1]:
            raise ValueError("unexpected object offset")
        modified[offset] = ord(names[name])
    if found != set(names):
        raise ValueError("missing Core flow roots")
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_bytes(modified)
    print(f"{output}  sha256 {hashlib.sha256(modified).hexdigest()}")


if __name__ == "__main__":
    work = Path(__file__).resolve().parents[2] / "work"
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pack", type=Path, default=work / "textures" / "pack")
    args = parser.parse_args()
    build_overlay(args.pack, work / "core3-overlay" / "level33")
