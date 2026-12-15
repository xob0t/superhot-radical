"""Compare the first room with its authored passes and a private unlit control on PC."""

import argparse
import csv
from pathlib import Path
import shutil
import struct
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent))
from stream_audio import ASSETS_SHA, verify

# Build 27089675, file-local shader references. Verify the sources and the full
# results so a different layout or a change outside those references fails closed.
FILES = {
    "sharedassets1.assets": (
        "c009b38bc24e2096fd70d3ad4dacf61434e312ae1f8ab35b751a538474a652ff",
        "b5db6223c374318bd272ccca2039c57e66c25e4c054a5f404a430283fbcc47ac"),
    "sharedassets3.assets": (
        "4de52c81549b33d3f8a51b7cb1f1ebf319aa01dda6b9ef2f84097295eae11cac",
        "88a1d8e2dac1fedb9eae929b5bde20cf14c1994ad4c4e4d5276ae1c381e5e26a"),
}


def replacements(name, asset):
    files = [name] + [item.name for item in asset.externals]
    # Unity 2020 stores the shader PPtr immediately after the aligned UTF-8 name.
    for obj in asset.objects.values():
        if obj.type.name != "Material":
            continue
        material = obj.read_typetree()
        ptr = material["m_Shader"]
        if (files[ptr["m_FileID"]], ptr["m_PathID"]) != ("sharedassets1.assets", 14):
            continue
        size = len(material["m_Name"].encode("utf-8"))
        offset = obj.byte_start + 4 + ((size + 3) & ~3)
        yield offset, struct.pack("<iq", files.index("resources.assets"), 1447)  # Unlit/Texture


def overlay(data, output):
    import UnityPy

    verify(data / "resources.assets", ASSETS_SHA)
    output.mkdir()
    for name, (before, after) in FILES.items():
        target = output / name
        shutil.copyfile(data / name, target)
        verify(target, before)
        with target.open("rb") as source:
            changes = list(replacements(name, UnityPy.load(source).file))
        with target.open("r+b") as stream:
            for offset, raw in changes:
                stream.seek(offset)
                stream.write(raw)
        verify(target, after)


def coverage(rows):
    camera = [row for row in rows if row["frame"] == "599" and row["label"] == "StandardCamera"
              and row["kind"] == "draw" and row["color"] == "1"]
    if not camera:
        raise ValueError("missing StandardCamera color draws at frame 599")
    draws = [row for row in camera if row["program"].split("#")[0] == "Unlit/Texture"]
    return len(draws), sum(int(row["pc_pixels"]) for row in draws)


def capture(game):
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    import port

    engine = port.locate().radical(needs=port.API, exe=True)
    harness = port.load_module("coverage_common", engine / "tools/coverage/common.py")
    port.WORK.mkdir(exist_ok=True)
    root = Path(tempfile.mkdtemp(prefix="geometry-", dir=port.WORK))
    print(f"Saving private comparison under {root}", flush=True)
    overlay(game / "SH_Data", root / "overlay")
    script = root / "scene.txt"
    script.write_text("frame 120 load-scene 3\n", encoding="ascii")
    results = []
    for name in ("original", "unlit"):
        folder = root / name
        folder.mkdir()
        env = harness.child_env(RADICAL_FIXED_DISPLAY="960x544", RADICAL_RENDER_SHOT="599",
                                RADICAL_TEST_CALLS=str(script), RADICAL_DRAW_LOG=1,
                                RADICAL_GPU_COST=1, RADICAL_GPU_COST_DUMP="598-600")
        if name == "unlit":
            env["RADICAL_DATA_OVERLAY"] = str(root / "overlay")
        if port.run(engine, game, 605, work=folder, env=env):
            raise ValueError(f"{name} run failed")
        with (folder / "run/gpu-cost-draws.tsv").open(encoding="utf-8") as stream:
            draws, samples = coverage(csv.DictReader(stream, delimiter="\t"))
        print(f"{name}: {draws} unlit camera draws, {samples} passing samples")
        results.append(samples)
    if results[1] <= results[0]:
        raise ValueError("no increase in unlit sample coverage at frame 599")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game", type=Path, help="folder containing SH_Data")
    args = parser.parse_args()
    try:
        capture(args.game.resolve())
    except (ValueError, OSError) as error:
        parser.error(str(error))
