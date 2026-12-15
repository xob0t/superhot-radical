"""Build a private Radical overlay that streams external audio clips larger than 1 MiB."""

import argparse
import hashlib
import os
from pathlib import Path
import shutil
import struct
import tempfile

OVERLAY = Path(__file__).resolve().parents[1] / "work/audio-overlay"
# Steam build 27089675. The output was independently checked against every AudioClip
# typetree and differs from the input only at 36 m_LoadType fields.
ASSETS_SHA = "1178d7104d7ed83d60136cde15434d8422ef9d2f49faa09d2edcdc81221a84d2"
BANK_SHA = "e8d91b4a7eee5cde41ded03d4500cdeb59b50eb010908c299ea6ed74d9d243f1"
OVERLAY_SHA = "4be23f1468763df8bcd29bfc578063ab1a5aa6af80ba4c3c163e184419f43abd"


def verify(path, expected):
    with path.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != expected:
            raise ValueError(f"unexpected SHA-256 for {path}")


def stream_offsets(objects):
    for obj in objects:
        if obj.type.name != "AudioClip":
            continue
        clip = obj.read_typetree()
        resource = clip["m_Resource"]
        if (resource["m_Source"] == "resources.resource" and resource["m_Size"] > 1 << 20
                and clip["m_LoadType"] in (0, 1)):
            # Unity 2020 stores m_LoadType after the length-prefixed, aligned UTF-8 name.
            yield obj.byte_start + 4 + ((len(clip["m_Name"].encode("utf-8")) + 3) & ~3)


def read_offsets(path):
    import UnityPy

    with path.open("rb") as stream:
        return list(stream_offsets(UnityPy.load(stream).file.objects.values()))


def build(game):
    data = game / "SH_Data"
    source = data / "resources.assets"
    verify(source, ASSETS_SHA)
    verify(data / "resources.resource", BANK_SHA)
    if OVERLAY.resolve() != OVERLAY:
        raise ValueError(f"overlay directory is redirected: {OVERLAY}")
    OVERLAY.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=OVERLAY) as tmp:
        staged = Path(tmp) / source.name
        shutil.copyfile(source, staged)
        offsets = read_offsets(staged)
        with staged.open("r+b") as stream:
            for offset in offsets:
                stream.seek(offset)
                stream.write(struct.pack("<i", 2))  # AudioClipLoadType.Streaming
        verify(staged, OVERLAY_SHA)
        staged.replace(OVERLAY / source.name)
    return len(offsets)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game", type=Path, default=os.environ.get("SUPERHOT_GAME"),
                        help="folder containing SH_Data (defaults to SUPERHOT_GAME)")
    args = parser.parse_args()
    if not args.game:
        parser.error("provide --game or set SUPERHOT_GAME")
    try:
        count = build(args.game)
    except (ValueError, OSError) as error:
        parser.error(str(error))
    print(f"Set {count} clips to streaming in {OVERLAY / 'resources.assets'}")


if __name__ == "__main__":
    main()
