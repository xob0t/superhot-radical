# Adapted from xob0t/rubinite-radical/tools/rubinite_livearea.py and xob0t/mrb-radical/tools/mrb_livearea.py
# (MIT, (c) 2026 xob0t); Steam store source hashes from xob0t/superhot-vita/port.toml (MIT, (c) 2026 xob0t).
"""PS Vita LiveArea artwork generator for SUPERHOT (SPHT00001).

Reads the declarative recipe in `recovered/livearea.json`, downloads SUPERHOT's SHA-256-pinned Steam
store images into `work/livearea-store/`, crops/composites the LiveArea set with k-means palette
refinement (preserving the crisp white concrete, cyan highlights, and faceted crimson tones in 8-bit
indexed PNGs), and validates every output against Radical's `tools/web-builder/livearea.py`
(`validate_livearea()`).

    python -I tools/superhot_livearea.py [--out work/livearea] [--store-dir work/livearea-store]
                                         [--force] [--pack-vpk <vpk>] [--out-vpk <vpk>]

Clean-room MIT implementation using stdlib + Pillow + Radical's `livearea` only.
"""

import argparse
import ctypes
import hashlib
import http.client
import io
import json
import os
import re
import secrets
import shutil
import sys
import urllib.error
import urllib.request
from pathlib import Path

from PIL import Image, ImageFilter

HERE = Path(__file__).resolve().parent
REPO = HERE.parent
DEFAULT_CONFIG = REPO / "recovered" / "livearea.json"
DEFAULT_STORE_DIR = REPO / "work" / "livearea-store"
DEFAULT_OUT_DIR = REPO / "work" / "livearea"

STEAM_CDN_TEMPLATES = (
    "https://cdn.akamai.steamstatic.com/steam/apps/{app_id}/",
    "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{app_id}/",
)

SIZES = {
    "icon0.png": (128, 128),
    "bg0.png": (840, 500),
    "startup.png": (280, 158),
    "pic0.png": (960, 544),
}
REQUIRED_IMAGES = ("icon0.png", "bg0.png", "startup.png", "pic0.png")

DEFAULT_KMEANS = 8  # refinement passes over the median-cut palette
GATE_SHADOW_BLUR = 2
HEX64_RE = re.compile(r"^[0-9a-f]{64}$")
SAFE_NAME_RE = re.compile(r"^[A-Za-z0-9_][A-Za-z0-9_.-]*$")


def _load_radical_livearea():
    """Imports Radical's `tools/web-builder/livearea.py`, locating Radical via port.py if needed."""
    try:
        import livearea as livearea_mod
        return livearea_mod
    except ImportError:
        repo_str = str(REPO)
        if repo_str not in sys.path:
            sys.path.insert(0, repo_str)
        import port  # noqa: E402
        radical_root = port.locate().radical(needs=("web_builder",), exe=False)
        wb_dir = str(Path(radical_root) / "tools" / "web-builder")
        if wb_dir not in sys.path:
            sys.path.insert(0, wb_dir)
        import livearea as livearea_mod  # noqa: E402
        return livearea_mod


def _set_idle_priority():
    """Lowers process priority on Windows so image generation stays unobtrusive."""
    if os.name == "nt":
        try:
            k32 = ctypes.windll.kernel32
            k32.GetCurrentProcess.restype = ctypes.c_void_p
            k32.SetPriorityClass.argtypes = (ctypes.c_void_p, ctypes.c_uint32)
            k32.SetPriorityClass(k32.GetCurrentProcess(), 0x00000040)  # IDLE_PRIORITY_CLASS
        except OSError:
            pass


def _is_safe_name(name):
    return isinstance(name, str) and bool(SAFE_NAME_RE.fullmatch(name)) and not name.endswith(".")


def load_config(path=DEFAULT_CONFIG):
    """Loads and validates `recovered/livearea.json`."""
    cfg_path = Path(path)
    doc = json.loads(cfg_path.read_text(encoding="utf-8"))
    if not isinstance(doc, dict):
        raise ValueError(f"{cfg_path}: expected JSON object")

    app_id = doc.get("steam_app_id")
    if isinstance(app_id, bool) or not isinstance(app_id, int) or app_id <= 0:
        raise ValueError(f"{cfg_path}: steam_app_id must be a positive integer")

    kmeans = doc.get("kmeans", DEFAULT_KMEANS)
    if isinstance(kmeans, bool) or not isinstance(kmeans, int) or kmeans < 0:
        raise ValueError(f"{cfg_path}: kmeans must be a non-negative integer")

    sources = doc.get("sources")
    if not isinstance(sources, dict) or not sources:
        raise ValueError(f"{cfg_path}: sources must be a non-empty object")
    clean_sources = {}
    for local_name, entry in sources.items():
        if not _is_safe_name(local_name):
            raise ValueError(f"{cfg_path}: unsafe source filename {local_name!r}")
        if not isinstance(entry, list) or len(entry) != 2:
            raise ValueError(f"{cfg_path}: source {local_name!r} must be [remote_filename, sha256]")
        remote_name, sha = entry
        if not _is_safe_name(remote_name):
            raise ValueError(f"{cfg_path}: unsafe remote filename {remote_name!r} for {local_name!r}")
        if not isinstance(sha, str) or not HEX64_RE.fullmatch(sha):
            raise ValueError(f"{cfg_path}: invalid sha256 {sha!r} for {local_name!r}")
        clean_sources[local_name] = (remote_name, sha)

    images = doc.get("images")
    if not isinstance(images, dict):
        raise ValueError(f"{cfg_path}: images must be an object")
    missing = [name for name in REQUIRED_IMAGES if name not in images]
    if missing:
        raise ValueError(f"{cfg_path}: images missing required entries: {', '.join(missing)}")
    extra = sorted(set(images) - set(SIZES))
    if extra:
        raise ValueError(f"{cfg_path}: unexpected image entries: {', '.join(extra)}")

    clean_images = {}
    for img_name, spec in images.items():
        if not isinstance(spec, dict):
            raise ValueError(f"{cfg_path}: image {img_name!r} spec must be an object")
        src = spec.get("source")
        if src not in clean_sources:
            raise ValueError(f"{cfg_path}: image {img_name!r} references unknown source {src!r}")
        if "logo" in spec and "crop" in spec:
            raise ValueError(f"{cfg_path}: image {img_name!r} cannot specify both 'logo' and 'crop'")
        clean_spec = {"source": src}
        if "logo" in spec:
            scale = spec["logo"]
            if isinstance(scale, bool) or not isinstance(scale, (int, float)) or not (0.0 < float(scale) <= 1.0):
                raise ValueError(f"{cfg_path}: image {img_name!r} logo scale must be in (0, 1]")
            clean_spec["logo"] = float(scale)
        if "crop" in spec:
            crop = spec["crop"]
            if (
                not isinstance(crop, list)
                or len(crop) != 4
                or any(isinstance(v, bool) or not isinstance(v, int) for v in crop)
            ):
                raise ValueError(f"{cfg_path}: image {img_name!r} crop must be [x0, y0, x1, y1] ints")
            x0, y0, x1, y1 = crop
            if x0 < 0 or y0 < 0 or x1 <= x0 or y1 <= y0:
                raise ValueError(f"{cfg_path}: image {img_name!r} crop {crop!r} has invalid bounds")
            clean_spec["crop"] = (x0, y0, x1, y1)
        clean_images[img_name] = clean_spec

    return {
        "steam_app_id": app_id,
        "kmeans": kmeans,
        "sources": clean_sources,
        "images": clean_images,
    }


def _is_valid_image_bytes(data):
    try:
        with Image.open(io.BytesIO(data)) as im:
            im.load()
        return True
    except (OSError, ValueError):
        return False


def _open_image(entry, mode):
    if isinstance(entry, Image.Image):
        return entry.convert(mode)
    if isinstance(entry, (bytes, bytearray, memoryview)):
        with Image.open(io.BytesIO(bytes(entry))) as im:
            return im.convert(mode)
    with Image.open(Path(entry)) as im:
        return im.convert(mode)


def indexed_png(image, kmeans=DEFAULT_KMEANS):
    """Converts an image to a 256-color 8-bit indexed Pillow Image with k-means refinement."""
    livearea = _load_radical_livearea()
    return image.convert("RGB").quantize(
        livearea.PALETTE_COLORS,
        method=Image.Quantize.MEDIANCUT,
        dither=Image.Dither.NONE,
        kmeans=kmeans,
    )


def cover_crop(image, size, crop=None):
    """Optionally crops `image` to `(x0, y0, x1, y1)` then scales proportionally and centre-crops to `size`."""
    livearea = _load_radical_livearea()
    if crop is not None:
        x0, y0, x1, y1 = crop
        iw, ih = image.size
        if x1 > iw or y1 > ih or x0 < 0 or y0 < 0 or x1 <= x0 or y1 <= y0:
            raise ValueError(f"crop {crop!r} exceeds image bounds {iw}x{ih}")
        image = image.crop((x0, y0, x1, y1))
    return livearea.cover_crop(image, size)


def logo_gate(logo, size, scale, blur=GATE_SHADOW_BLUR):
    """Composes a transparent 8-bit indexed LiveArea start-gate image from a transparent RGBA logo."""
    livearea = _load_radical_livearea()
    rgba = logo.convert("RGBA")
    bbox = rgba.getbbox()
    if not bbox:
        raise ValueError("logo image is completely transparent")
    cropped = rgba.crop(bbox)

    pad = blur * 3
    max_w = max(1, round(size[0] * scale) - 2 * pad)
    max_h = max(1, round(size[1] * scale) - 2 * pad)
    ratio = min(max_w / cropped.width, max_h / cropped.height)
    nw = max(1, round(cropped.width * ratio))
    nh = max(1, round(cropped.height * ratio))
    resized = cropped.resize((nw, nh), Image.LANCZOS)

    mark = Image.new("RGBA", (nw + 2 * pad, nh + 2 * pad), (0, 0, 0, 0))
    if blur > 0:
        shadow = Image.new("RGBA", (nw, nh), (0, 0, 0, 255))
        shadow.putalpha(resized.getchannel("A"))
        mark.alpha_composite(shadow, (pad, pad))
        mark = mark.filter(ImageFilter.GaussianBlur(blur))
        mark.putalpha(mark.getchannel("A").point(lambda a: min(255, a * 3)))
    mark.alpha_composite(resized, (pad, pad))

    canvas = Image.new("RGBA", size, (0, 0, 0, 0))
    canvas.alpha_composite(mark, ((size[0] - mark.width) // 2, (size[1] - mark.height) // 2))
    return livearea.indexed_transparent_png(canvas)


class StoreImageError(RuntimeError):
    """A pinned Steam store image couldn't be had: Steam serves other bytes (`changed`: [(url, sha256)]), or no CDN
    served a valid image (`failed`: [(url, error)])."""

    def __init__(self, local_name, remote_name, app_id, pinned, changed, failed):
        self.local_name, self.remote_name, self.app_id, self.pinned = local_name, remote_name, app_id, pinned
        self.changed, self.failed = list(changed), list(failed)
        if self.changed:
            url, got = self.changed[0]
            why = (f"Steam's store image {remote_name} no longer matches its pin in recovered/livearea.json: {url} has "
                   f"sha256 {got}, pinned {pinned}")
        else:
            why = (f"failed to fetch pinned Steam store image {local_name} ({remote_name} for app {app_id}): "
                   + "; ".join(f"{url}: {err}" for url, err in self.failed))
        super().__init__(why)


def fetch_sources(config, cache_dir=DEFAULT_STORE_DIR, *, force=False, timeout=20, log=print, opener=None):
    """Downloads and SHA-256-verifies the pinned Steam store images into `cache_dir`.

    Returns `{local_name: Path}` for every source in `config["sources"]`. Raises StoreImageError when a source can't be
    had with its pinned bytes (Steam changed it, or no CDN served it).
    """
    cache = Path(cache_dir)
    cache.mkdir(parents=True, exist_ok=True)
    app_id = config["steam_app_id"]
    url_open = urllib.request.urlopen if opener is None else opener
    paths = {}

    for local_name, (remote_name, expected_sha) in config["sources"].items():
        dest = cache / local_name
        data = None
        if not force and dest.is_file():
            cached = dest.read_bytes()
            digest = hashlib.sha256(cached).hexdigest()
            if digest == expected_sha and _is_valid_image_bytes(cached):
                data = cached
            else:
                if log is not None:
                    log(f"livearea: cached {local_name} failed hash/image check ({digest[:12]}); re-downloading")
                dest.unlink(missing_ok=True)

        if data is None:
            changed = []
            failed = []
            for tmpl in STEAM_CDN_TEMPLATES:
                url = tmpl.format(app_id=app_id) + remote_name
                try:
                    req = urllib.request.Request(url, headers={"User-Agent": "radical-livearea/1"})
                    with url_open(req, timeout=timeout) as resp:
                        fetched = resp.read()
                except (urllib.error.URLError, http.client.HTTPException, OSError, TimeoutError) as exc:
                    failed.append((url, exc))
                    continue

                digest = hashlib.sha256(fetched).hexdigest()
                if digest != expected_sha:
                    changed.append((url, digest))
                    continue
                if not _is_valid_image_bytes(fetched):
                    failed.append((url, "the pinned bytes are not a valid image"))
                    continue

                tmp = cache / f".{local_name}.tmp-{secrets.token_hex(6)}"
                try:
                    tmp.write_bytes(fetched)
                    os.replace(tmp, dest)
                finally:
                    if tmp.exists():
                        tmp.unlink(missing_ok=True)
                data = fetched
                if log is not None:
                    log(f"livearea: downloaded {local_name} ({len(data) // 1024} KiB, sha256 {digest[:12]})")
                break

            if data is None:
                raise StoreImageError(local_name, remote_name, app_id, expected_sha, changed, failed)

        paths[local_name] = dest

    return paths


def make_livearea_files(source_images, config, *, log=print):
    """Composes and validates SUPERHOT's LiveArea files (`icon0.png`, `bg0.png`, `startup.png`, `pic0.png`,
    `template.xml`).

    `source_images` maps each source name from `config["sources"]` to a `Path`, `bytes`, or `PIL.Image`.
    Validates every output against Radical's `livearea.validate_livearea()` before returning `{filename: bytes}`.
    """
    livearea = _load_radical_livearea()
    kmeans = config.get("kmeans", DEFAULT_KMEANS)
    files = {}

    for img_name in REQUIRED_IMAGES:
        spec = config["images"][img_name]
        src_name = spec["source"]
        if src_name not in source_images:
            raise ValueError(f"missing source image {src_name!r} required for {img_name!r}")
        size = SIZES[img_name]
        if "logo" in spec:
            logo = _open_image(source_images[src_name], "RGBA")
            composed = logo_gate(logo, size, spec["logo"])
        else:
            img = _open_image(source_images[src_name], "RGB")
            composed = indexed_png(cover_crop(img, size, spec.get("crop")), kmeans=kmeans)
        files[img_name] = livearea.encode_png(composed)

    files["template.xml"] = livearea.TEMPLATE_XML.encode("utf-8")
    vpk_map = {livearea.FLAT_LIVEAREA_MAP[name]: data for name, data in files.items()}
    livearea.validate_livearea(vpk_map)

    if log is not None:
        summary = ", ".join(f"{k} ({len(files[k]) // 1024} KiB)" for k in REQUIRED_IMAGES)
        log(f"LiveArea art (Steam app {config['steam_app_id']}, kmeans={kmeans}): {summary}")
    return files


def _write_dir_atomically(out_dir, files):
    dst = Path(out_dir)
    if dst.exists():
        if not dst.is_dir():
            raise ValueError(f"LiveArea output path {dst} exists and is not a directory")
        allowed = set(files.keys())
        unexpected = sorted(p.name for p in dst.iterdir() if p.name not in allowed or not p.is_file())
        if unexpected:
            sample = ", ".join(unexpected[:5])
            raise ValueError(
                f"refusing to overwrite {dst}: contains unexpected entries ({sample}); "
                "pass an empty directory or an existing LiveArea output directory"
            )
    dst.parent.mkdir(parents=True, exist_ok=True)
    tmp = dst.parent / f".{dst.name}.tmp-{secrets.token_hex(6)}"
    backup = None
    try:
        tmp.mkdir(parents=False, exist_ok=False)
        for name, data in files.items():
            (tmp / name).write_bytes(data)
        if dst.exists():
            backup = dst.parent / f".{dst.name}.old-{secrets.token_hex(6)}"
            os.replace(dst, backup)
        os.replace(tmp, dst)
        tmp = None
    except BaseException:
        if backup is not None and backup.exists() and not dst.exists():
            try:
                os.replace(backup, dst)
            except OSError:
                pass
        if tmp is not None and tmp.exists():
            shutil.rmtree(tmp, ignore_errors=True)
        raise
    else:
        if backup is not None and backup.exists():
            shutil.rmtree(backup, ignore_errors=True)


def build_livearea(
    out_dir=DEFAULT_OUT_DIR,
    *,
    config_path=DEFAULT_CONFIG,
    store_dir=DEFAULT_STORE_DIR,
    force=False,
    timeout=20,
    log=print,
    opener=None,
):
    """Fetches pinned Steam store art, composes and validates LiveArea PNGs + template.xml, and writes `out_dir`."""
    config = load_config(config_path)
    sources = fetch_sources(config, store_dir, force=force, timeout=timeout, log=log, opener=opener)
    files = make_livearea_files(sources, config, log=log)
    if out_dir is not None:
        _write_dir_atomically(out_dir, files)
    return files


def main(argv=None):
    _set_idle_priority()
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--config", default=str(DEFAULT_CONFIG), help="path to livearea.json")
    ap.add_argument("--store-dir", default=str(DEFAULT_STORE_DIR), help="cache directory for Steam store art")
    ap.add_argument("--out", default=str(DEFAULT_OUT_DIR), help="output directory for flat LiveArea files")
    ap.add_argument("--force", action="store_true", help="re-download Steam store art even if already cached")
    ap.add_argument("--pack-vpk", metavar="VPK", help="also validate and inject the generated LiveArea into this VPK")
    ap.add_argument("--out-vpk", metavar="VPK", help="destination VPK for --pack-vpk (default: overwrite --pack-vpk)")
    ap.add_argument("--quiet", action="store_true", help="suppress progress output")
    a = ap.parse_args(argv)
    if a.out_vpk and not a.pack_vpk:
        ap.error("--out-vpk requires --pack-vpk")

    log = None if a.quiet else print
    try:
        build_livearea(
            out_dir=Path(a.out),
            config_path=Path(a.config),
            store_dir=Path(a.store_dir),
            force=a.force,
            log=log,
        )
        if a.pack_vpk:
            livearea = _load_radical_livearea()
            digests = livearea.pack_vpk_livearea(
                Path(a.pack_vpk),
                Path(a.out),
                out_vpk=Path(a.out_vpk) if a.out_vpk else None,
            )
            if log is not None:
                target = Path(a.out_vpk) if a.out_vpk else Path(a.pack_vpk)
                log(f"packed {len(digests)} LiveArea entries into {target}")
    except (ValueError, RuntimeError, OSError) as exc:
        sys.exit(f"livearea: {exc}")


if __name__ == "__main__":
    main()
