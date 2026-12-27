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
# GOG build 59053193918415346. Same resources.resource bank and 36 streaming AudioClips.
GOG_ASSETS_SHA = "92f0d083c657c94c106d972ef33085770e075f967cc7e660d5a491d767c0aad6"
GOG_OVERLAY_SHA = "443c0b6f32d873f47a4e0016a601714e84b9d21ab5ae9706e150b7604673acc3"


def known_overlays():
    """Maps each supported build's resources.assets SHA-256 to its verified streaming overlay SHA-256."""
    return {
        ASSETS_SHA: OVERLAY_SHA,
        GOG_ASSETS_SHA: GOG_OVERLAY_SHA,
    }


def expected_overlay_sha(assets_sha: str) -> str:
    """Returns the verified streaming overlay SHA-256 for `assets_sha`, or raises ValueError."""
    want = known_overlays().get(assets_sha)
    if want is None:
        raise ValueError(f"unexpected SHA-256 for resources.assets ({assets_sha})")
    return want


def is_known_overlay_sha(overlay_sha: str) -> bool:
    """Returns True when `overlay_sha` matches any supported build's verified streaming overlay."""
    return overlay_sha in known_overlays().values()


def file_sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def verify(path, expected):
    if file_sha256(path) != expected:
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
    source_sha = file_sha256(source)
    want_overlay = known_overlays().get(source_sha)
    if want_overlay is None:
        raise ValueError(f"unexpected SHA-256 for {source}")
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
        verify(staged, want_overlay)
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
