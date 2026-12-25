# Adapted from xob0t/rubinite-radical/tools/rubinite_trophies.py (MIT, (c) 2026 xob0t).
"""Clean-room MIT PS Vita trophy pack generator and verifier for SUPERHOT (SPHT00001_00).

Fetches SUPERHOT's public Steam achievement metadata and icons into `work/trophies/cache/`
(never committed), pairs them with the immutable ID/grade/hidden pins in `trophies.lock`, and
packs a deterministic TRP v2 archive (`work/trophies/TROPHY.TRP`) via Radical's
`tools/web-builder/trp.py` and Pillow.

CLI subcommands:
    python -I tools/superhot_trophies.py fetch  [--out DIR] [--force]
    python -I tools/superhot_trophies.py build  [--out DIR] [--lock PATH] [--icon0 PATH]
                                                [--store-dir DIR] [--offline] [--force]
    python -I tools/superhot_trophies.py verify [TROPHY.TRP] [--no-pubcmd]
    python -I tools/superhot_trophies.py dump   TROPHY.TRP [--extract DIR]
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
import subprocess
import sys
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter, ImageFont

HERE = Path(__file__).resolve().parent
REPO = HERE.parent

NP_COMM_ID = "SPHT00001_00"
STEAM_APP_ID = 322500
POLICY = "large"
VERSION = "01.00"
TITLE = "SUPERHOT"
DETAIL = "Trophies for SUPERHOT."
PLATINUM_NAME = "SUPERHOT Platinum"
PLATINUM_DETAIL = "Unlock every trophy in SUPERHOT."

DEFAULT_LOCK = REPO / "trophies.lock"
DEFAULT_OUT_DIR = REPO / "work" / "trophies"
DEFAULT_CACHE_DIR = DEFAULT_OUT_DIR / "cache"
DEFAULT_STORE_DIR = REPO / "work" / "livearea-store"
DEFAULT_LIVEAREA_CFG = REPO / "recovered" / "livearea.json"

META_FORMAT = 1

STEAM_PERCENT_URL = (
    "https://api.steampowered.com/ISteamUserStats/GetGlobalAchievementPercentagesForApp/v2/?gameid={app_id}"
)
STEAM_ACHIEVEMENTS_URL = "https://steamcommunity.com/stats/{app_id}/achievements?l=english"
STEAM_ICON_TEMPLATES = (
    "https://cdn.fastly.steamstatic.com/steamcommunity/public/images/apps/{app_id}/{icon}",
    "https://cdn.akamai.steamstatic.com/steamcommunity/public/images/apps/{app_id}/{icon}",
)

ICON0_SIZE = (320, 176)
TROPHY_ICON_SIZE = (240, 240)

TROPHY_POINTS = {"P": 0, "G": 90, "S": 30, "B": 15}
POLICY_BUDGETS = {
    "large": (950, 1050),
    "small": (285, 315),
}

# Frame palettes for procedural icons: (outer concrete, metallic trim, inner accent, recessed white/stone mat).
FRAME_COLORS = {
    "P": ((26, 28, 32, 255), (232, 238, 246, 255), (176, 198, 224, 255), (242, 244, 246, 255)),
    "G": ((28, 24, 18, 255), (224, 182, 66, 255), (156, 120, 34, 255), (242, 240, 236, 255)),
    "S": ((24, 26, 30, 255), (186, 196, 210, 255), (122, 134, 148, 255), (240, 242, 246, 255)),
    "B": ((28, 20, 18, 255), (192, 124, 74, 255), (128, 78, 44, 255), (242, 238, 236, 255)),
}

_SSR_SCRIPT_RE = re.compile(
    r"""<script[^>]*id=["']valve-ssr-data["'][^>]*>(.*?)</script>""",
    re.DOTALL | re.IGNORECASE,
)
_CTRL_RE = re.compile(r"[\x00-\x08\x0b\x0c\x0e-\x1f]+")
_WS_RE = re.compile(r"[ \t\r\n]+")
_SAFE_KEY_RE = re.compile(r"^[A-Za-z0-9_.-]+$")


def _set_idle_priority():
    """Lowers process priority on Windows so trophy generation stays unobtrusive."""
    if os.name == "nt":
        try:
            k32 = ctypes.windll.kernel32
            k32.GetCurrentProcess.restype = ctypes.c_void_p
            k32.SetPriorityClass.argtypes = (ctypes.c_void_p, ctypes.c_uint32)
            k32.SetPriorityClass(k32.GetCurrentProcess(), 0x00000040)  # IDLE_PRIORITY_CLASS
        except OSError:
            pass


def _load_radical_trp():
    """Imports Radical's `tools/web-builder/trp.py`, locating Radical via port.py if needed."""
    try:
        import trp as trp_mod
        return trp_mod
    except ImportError:
        repo_str = str(REPO)
        if repo_str not in sys.path:
            sys.path.insert(0, repo_str)
        import port  # noqa: E402
        radical_root = port.locate().radical(needs=("web_builder",), exe=False)
        wb_dir = str(Path(radical_root) / "tools" / "web-builder")
        if wb_dir not in sys.path:
            sys.path.insert(0, wb_dir)
        import trp as trp_mod  # noqa: E402
        return trp_mod


def _write_bytes_atomically(path: Path, data: bytes):
    dst = Path(path)
    dst.parent.mkdir(parents=True, exist_ok=True)
    tmp = dst.parent / f".{dst.name}.tmp-{secrets.token_hex(6)}"
    try:
        tmp.write_bytes(data)
        os.replace(tmp, dst)
        tmp = None
    finally:
        if tmp is not None and tmp.exists():
            try:
                tmp.unlink()
            except OSError:
                pass


def _is_valid_image_bytes(data: bytes) -> bool:
    try:
        with Image.open(io.BytesIO(data)) as im:
            im.load()
        return True
    except (OSError, ValueError):
        return False


def _encode_rgba_png(image: Image.Image) -> bytes:
    buf = io.BytesIO()
    image.convert("RGBA").save(buf, format="PNG", compress_level=9)
    return buf.getvalue()


def _cover_crop(image: Image.Image, size: tuple[int, int]) -> Image.Image:
    tw, th = size
    iw, ih = image.size
    if iw <= 0 or ih <= 0:
        raise ValueError(f"invalid image size {image.size}")
    scale = max(tw / iw, th / ih)
    nw = max(tw, round(iw * scale))
    nh = max(th, round(ih * scale))
    resized = image.resize((nw, nh), Image.LANCZOS)
    x0 = (nw - tw) // 2
    y0 = (nh - th) // 2
    return resized.crop((x0, y0, x0 + tw, y0 + th))


def _sanitize_text(value: str | None, *, max_bytes: int, fallback: str = "", allow_empty: bool = False) -> str:
    s = "" if value is None else str(value)
    s = _CTRL_RE.sub(" ", s)
    s = _WS_RE.sub(" ", s).strip()
    if not s and not allow_empty:
        s = fallback
    encoded = s.encode("utf-8")
    if len(encoded) > max_bytes:
        ellipsis = "..."
        budget = max(0, max_bytes - len(ellipsis))
        cut = encoded[:budget].decode("utf-8", errors="ignore").rstrip()
        s = (cut + ellipsis) if cut else encoded[:max_bytes].decode("utf-8", errors="ignore")
    return s


def load_lock_specs(path=DEFAULT_LOCK) -> list[dict]:
    """Parses `trophies.lock` (`<id>\\t<steam_api_name>[\\t<G|S|B>\\t<yes|no>]`) and verifies contiguous IDs 1..N."""
    lock_path = Path(path)
    rows: list[dict] = []
    seen_ids: set[int] = set()
    seen_keys: set[str] = set()
    for lineno, raw in enumerate(lock_path.read_text(encoding="utf-8").splitlines(), 1):
        line = raw.strip()
        if not line or line.startswith("#"):
            continue
        parts = line.split("\t")
        if len(parts) not in (2, 4):
            raise ValueError(
                f"{lock_path}:{lineno}: expected '<id>\\t<steam_api_name>' or "
                f"'<id>\\t<steam_api_name>\\t<G|S|B>\\t<yes|no>', got {raw!r}"
            )
        raw_id, api_name = parts[0].strip(), parts[1].strip()
        try:
            tid = int(raw_id)
        except ValueError:
            raise ValueError(f"{lock_path}:{lineno}: invalid integer id {raw_id!r}") from None
        if tid <= 0:
            raise ValueError(f"{lock_path}:{lineno}: trophy id must be >= 1 (0 is Platinum), got {tid}")
        if not _SAFE_KEY_RE.fullmatch(api_name):
            raise ValueError(f"{lock_path}:{lineno}: invalid Steam API name {api_name!r}")
        if tid in seen_ids:
            raise ValueError(f"{lock_path}:{lineno}: duplicate trophy id {tid}")
        if api_name in seen_keys:
            raise ValueError(f"{lock_path}:{lineno}: duplicate Steam API name {api_name!r}")

        pinned_grade = None
        pinned_hidden = None
        if len(parts) == 4:
            g = parts[2].strip()
            h = parts[3].strip().lower()
            if g not in ("G", "S", "B"):
                raise ValueError(f"{lock_path}:{lineno}: invalid grade {g!r} (expected G, S, or B)")
            if h not in ("yes", "no"):
                raise ValueError(f"{lock_path}:{lineno}: invalid hidden flag {h!r} (expected yes or no)")
            pinned_grade = g
            pinned_hidden = h == "yes"

        seen_ids.add(tid)
        seen_keys.add(api_name)
        rows.append({"id": tid, "api_name": api_name, "ttype": pinned_grade, "hidden": pinned_hidden})

    if not rows:
        raise ValueError(f"{lock_path}: contains no trophy entries")
    rows.sort(key=lambda r: r["id"])
    expected_ids = list(range(1, len(rows) + 1))
    actual_ids = [r["id"] for r in rows]
    if actual_ids != expected_ids:
        raise ValueError(f"{lock_path}: trophy IDs must be contiguous 1..{len(rows)}, got {actual_ids}")
    return rows


def load_lock(path=DEFAULT_LOCK) -> list[tuple[int, str]]:
    """Parses `trophies.lock` and returns contiguous `[(id, steam_api_name), ...]` for IDs 1..N."""
    return [(r["id"], r["api_name"]) for r in load_lock_specs(path)]


def fit_grades(items: list[dict], *, policy: str = POLICY) -> dict[int, str]:
    """Deterministically assigns 'G', 'S', 'B' grades from Steam global unlock percentages within Sony's budget.

    `items` is a sequence of dicts with integer `id` (>= 1) and optional float `percent` (0..100 or None).
    Rarest achievements get Gold, next rarest Silver, most common Bronze; ties break deterministically by ID.
    """
    if policy not in POLICY_BUDGETS:
        raise ValueError(f"unsupported trophy policy {policy!r} (expected one of {sorted(POLICY_BUDGETS)})")
    if not items:
        raise ValueError("fit_grades requires at least one non-platinum trophy")

    lo, hi = POLICY_BUDGETS[policy]
    n = len(items)
    if n * TROPHY_POINTS["B"] > hi or n * TROPHY_POINTS["G"] < lo:
        raise ValueError(
            f"cannot satisfy {policy!r} budget [{lo}, {hi}] with {n} trophies "
            f"(min {n * TROPHY_POINTS['B']}, max {n * TROPHY_POINTS['G']})"
        )

    def _sort_key(entry: dict):
        pct = entry.get("percent")
        if pct is None:
            return (1, 50.0, int(entry["id"]))
        return (0, float(pct), int(entry["id"]))

    ordered = sorted(items, key=_sort_key)
    ids = [int(e["id"]) for e in ordered]
    if len(set(ids)) != n:
        raise ValueError("fit_grades received duplicate trophy IDs")

    if policy == "large":
        n_gold = min(n, max(1, round(n * 0.105)))
        n_silver = min(n - n_gold, max(0, round(n * 0.28)))
    else:
        n_gold = 0
        n_silver = min(n, max(0, round(n * 0.20)))

    grades = {}
    for idx, tid in enumerate(ids):
        if idx < n_gold:
            grades[tid] = "G"
        elif idx < n_gold + n_silver:
            grades[tid] = "S"
        else:
            grades[tid] = "B"

    def _total() -> int:
        return sum(TROPHY_POINTS[g] for g in grades.values())

    while _total() < lo:
        deficit = lo - _total()
        rarest_silver = next((tid for tid in ids if grades[tid] == "S"), None)
        rarest_bronze = next((tid for tid in ids if grades[tid] == "B"), None)
        if deficit >= 60 and rarest_silver is not None and _total() + 60 <= hi:
            grades[rarest_silver] = "G"
        elif rarest_bronze is not None:
            grades[rarest_bronze] = "S"
        elif rarest_silver is not None:
            grades[rarest_silver] = "G"
        else:
            break

    while _total() > hi:
        excess = _total() - hi
        common_gold = next((tid for tid in reversed(ids) if grades[tid] == "G"), None)
        common_silver = next((tid for tid in reversed(ids) if grades[tid] == "S"), None)
        if excess >= 45 and common_gold is not None and _total() - 60 >= lo:
            grades[common_gold] = "S"
        elif common_silver is not None:
            grades[common_silver] = "B"
        elif common_gold is not None:
            grades[common_gold] = "S"
        else:
            break

    total = _total()
    if not (lo <= total <= hi):
        raise ValueError(f"fit_grades ended at {total} pts, outside {policy!r} budget [{lo}, {hi}]")
    return grades


def parse_steam_ssr_html(html: str) -> dict[str, dict]:
    """Extracts achievement metadata from Steam Community's `<script id="valve-ssr-data">` JSON."""
    m = _SSR_SCRIPT_RE.search(html)
    if not m:
        raise RuntimeError("Steam achievements page did not contain <script id='valve-ssr-data'>")
    try:
        doc = json.loads(m.group(1))
        query_raw = doc["renderContext"]["queryData"]
        query_data = json.loads(query_raw) if isinstance(query_raw, str) else query_raw
    except (KeyError, TypeError, ValueError) as exc:
        raise RuntimeError(f"could not parse Steam valve-ssr-data JSON: {exc}") from None

    queries = query_data.get("queries") if isinstance(query_data, dict) else None
    if not isinstance(queries, list):
        raise RuntimeError("Steam valve-ssr-data missing queries list")

    schema = None
    global_pcts = None
    for q in queries:
        key = q.get("queryKey") if isinstance(q, dict) else None
        if not isinstance(key, list) or not key or key[0] != "achievements":
            continue
        state_data = (q.get("state") or {}).get("data")
        if not isinstance(state_data, dict):
            continue
        if "schema_v2" in key:
            schema = state_data
        elif "globalpercentages" in key:
            global_pcts = state_data

    if schema is None:
        raise RuntimeError("Steam valve-ssr-data missing achievements schema_v2 payload")

    pct_by_internal: dict[str, float] = {}
    if isinstance(global_pcts, dict):
        raw_pcts = global_pcts.get("percentages")
        if isinstance(raw_pcts, dict):
            for k, v in raw_pcts.items():
                try:
                    pct_by_internal[str(k)] = round(float(v), 2)
                except (TypeError, ValueError):
                    pass

    out: dict[str, dict] = {}
    for group in schema.get("groups") or ():
        for entry in group.get("achievements") or ():
            if not isinstance(entry, dict):
                continue
            api_name = entry.get("api_name")
            if not isinstance(api_name, str) or not api_name:
                continue
            internal_key = str(entry.get("internal_key", ""))
            out[api_name] = {
                "api_name": api_name,
                "name": _sanitize_text(entry.get("name"), max_bytes=127, fallback=api_name),
                "detail": _sanitize_text(entry.get("description"), max_bytes=1023, allow_empty=True),
                "hidden": bool(entry.get("hidden", False)),
                "percent": pct_by_internal.get(internal_key),
                "icon_achieved": str(entry.get("icon_achieved") or "").strip(),
                "icon_unachieved": str(entry.get("icon_unachieved") or "").strip(),
            }
    if not out:
        raise RuntimeError("Steam schema_v2 contained zero achievements")
    return out


def fetch_steam_percentages(app_id: int = STEAM_APP_ID, *, timeout: int = 20, opener=None) -> dict[str, float]:
    """Fetches public keyless global achievement unlock percentages from Steam Web API."""
    url_open = urllib.request.urlopen if opener is None else opener
    url = STEAM_PERCENT_URL.format(app_id=app_id)
    req = urllib.request.Request(url, headers={"User-Agent": "radical-trophies/1"})
    with url_open(req, timeout=timeout) as resp:
        doc = json.loads(resp.read().decode("utf-8"))
    items = (doc.get("achievementpercentages") or {}).get("achievements") or ()
    out: dict[str, float] = {}
    for item in items:
        name = item.get("name")
        if isinstance(name, str) and name:
            try:
                out[name] = round(float(item["percent"]), 2)
            except (KeyError, TypeError, ValueError):
                pass
    return out


def fetch_steam_cache(
    cache_dir=DEFAULT_CACHE_DIR,
    *,
    app_id: int = STEAM_APP_ID,
    force: bool = False,
    timeout: int = 20,
    log=print,
    opener=None,
) -> dict:
    """Fetches Steam achievement metadata, percentages, and icons into `cache_dir`."""
    cache = Path(cache_dir)
    icons_dir = cache / "icons"
    cache.mkdir(parents=True, exist_ok=True)
    icons_dir.mkdir(parents=True, exist_ok=True)

    meta_path = cache / "steam_achievements.json"
    url_open = urllib.request.urlopen if opener is None else opener

    page_url = STEAM_ACHIEVEMENTS_URL.format(app_id=app_id)
    req = urllib.request.Request(page_url, headers={"User-Agent": "Mozilla/5.0"})
    with url_open(req, timeout=timeout) as resp:
        html = resp.read().decode("utf-8", errors="replace")
    achievements = parse_steam_ssr_html(html)

    try:
        api_pcts = fetch_steam_percentages(app_id=app_id, timeout=timeout, opener=url_open)
    except (urllib.error.URLError, http.client.HTTPException, OSError, TimeoutError, ValueError) as exc:
        api_pcts = {}
        if log is not None:
            log(f"trophies: warning: global percentages API failed ({exc}); using SSR percentages")
    for api_name, pct in api_pcts.items():
        if api_name in achievements:
            achievements[api_name]["percent"] = pct

    downloaded = 0
    reused = 0
    for api_name, info in sorted(achievements.items()):
        icon_remote = info.get("icon_achieved") or ""
        if not icon_remote:
            info["icon_file"] = ""
            continue
        ext = Path(icon_remote).suffix.lower() or ".jpg"
        if ext not in (".jpg", ".jpeg", ".png", ".webp"):
            ext = ".jpg"
        local_name = f"{api_name}{ext}"
        dest = icons_dir / local_name
        if not force and dest.is_file() and _is_valid_image_bytes(dest.read_bytes()):
            info["icon_file"] = local_name
            reused += 1
            continue

        last_err = None
        blob = None
        for tmpl in STEAM_ICON_TEMPLATES:
            icon_url = tmpl.format(app_id=app_id, icon=icon_remote)
            try:
                ireq = urllib.request.Request(icon_url, headers={"User-Agent": "radical-trophies/1"})
                with url_open(ireq, timeout=timeout) as resp:
                    candidate = resp.read()
                if not _is_valid_image_bytes(candidate):
                    last_err = f"{icon_url}: invalid image bytes"
                    continue
                blob = candidate
                break
            except (urllib.error.URLError, http.client.HTTPException, OSError, TimeoutError) as exc:
                last_err = f"{icon_url}: {exc}"
        if blob is None:
            raise RuntimeError(f"failed to fetch icon for {api_name} ({icon_remote}): {last_err}")
        _write_bytes_atomically(dest, blob)
        info["icon_file"] = local_name
        downloaded += 1

    payload = {
        "format": META_FORMAT,
        "steam_app_id": app_id,
        "achievements": achievements,
    }
    _write_bytes_atomically(
        meta_path,
        (json.dumps(payload, indent=2, ensure_ascii=False, sort_keys=True) + "\n").encode("utf-8"),
    )
    if log is not None:
        log(
            f"trophies: fetched {len(achievements)} achievements for Steam app {app_id} "
            f"(icons: {downloaded} downloaded, {reused} cached) -> {cache}"
        )
    return payload


def load_steam_cache(cache_dir=DEFAULT_CACHE_DIR) -> dict | None:
    meta_path = Path(cache_dir) / "steam_achievements.json"
    if not meta_path.is_file():
        return None
    doc = json.loads(meta_path.read_text(encoding="utf-8"))
    if not isinstance(doc, dict) or not isinstance(doc.get("achievements"), dict):
        raise ValueError(f"{meta_path}: invalid steam_achievements.json")
    return doc


def _draw_crystal_emblem(
    draw: ImageDraw.ImageDraw,
    cx: int,
    cy: int,
    rx: int,
    ry: int,
    *,
    fill,
    shadow,
    highlight,
    outline,
):
    """Draws a crisp SUPERHOT-style faceted crimson crystal prism centered at (cx, cy)."""
    top = (cx, cy - ry)
    right = (cx + rx, cy)
    bottom = (cx, cy + ry)
    left = (cx - rx, cy)
    mid = (cx, cy - ry // 8)
    draw.polygon([top, right, bottom, left], fill=fill, outline=outline)
    draw.polygon([top, right, mid], fill=highlight)
    draw.polygon([left, bottom, mid], fill=shadow)
    draw.line([top, bottom], fill=outline, width=2)
    draw.line([left, mid, right], fill=outline, width=2)
    draw.polygon([top, right, bottom, left], outline=outline)


def _draw_centered_text(draw: ImageDraw.ImageDraw, center_x: int, center_y: int, text: str, fill):
    font = ImageFont.load_default()
    bbox = draw.textbbox((0, 0), text, font=font)
    tw = bbox[2] - bbox[0]
    th = bbox[3] - bbox[1]
    draw.text((center_x - tw // 2, center_y - th // 2), text, fill=fill, font=font)


def render_platinum_icon() -> bytes:
    """Draws deterministic Platinum trophy icon `TROP000.PNG` (240x240 RGBA PNG) with Pillow."""
    w, h = TROPHY_ICON_SIZE
    outer, trim, inner, mat = FRAME_COLORS["P"]
    canvas = Image.new("RGBA", (w, h), outer)
    draw = ImageDraw.Draw(canvas)

    draw.rectangle((3, 3, w - 4, h - 4), outline=trim, width=3)
    draw.rectangle((8, 8, w - 9, h - 9), outline=inner, width=2)
    draw.rectangle((11, 11, w - 12, h - 12), fill=mat)

    # Crisp diagonal concrete facets on the stark white background.
    draw.polygon([(11, 11), (112, 11), (11, 112)], fill=(228, 232, 238, 255))
    draw.polygon([(w - 12, h - 12), (w - 112, h - 12), (w - 12, h - 112)], fill=(224, 228, 234, 255))

    cx, cy = w // 2, h // 2 - 4
    # Platinum outer ring around the crimson crystal.
    draw.ellipse((cx - 78, cy - 78, cx + 78, cy + 78), outline=(42, 46, 54, 255), width=4)
    draw.ellipse((cx - 72, cy - 72, cx + 72, cy + 72), outline=inner, width=2)

    _draw_crystal_emblem(
        draw,
        cx,
        cy,
        rx=46,
        ry=60,
        fill=(214, 24, 34, 255),
        shadow=(154, 14, 22, 255),
        highlight=(248, 86, 94, 255),
        outline=(28, 28, 32, 255),
    )

    # Geometric corner brackets.
    for sx, sy, dx, dy in (
        (24, 24, 14, 14),
        (w - 25, 24, -14, 14),
        (24, h - 25, 14, -14),
        (w - 25, h - 25, -14, -14),
    ):
        draw.line((sx, sy, sx + dx, sy), fill=(214, 24, 34, 255), width=3)
        draw.line((sx, sy, sx, sy + dy), fill=(214, 24, 34, 255), width=3)

    return _encode_rgba_png(canvas)


def render_placeholder_icon(tid: int, grade: str, label: str = "") -> bytes:
    """Draws a deterministic 240x240 RGBA placeholder trophy icon for offline builds without cached Steam icons."""
    if tid == 0 or grade == "P":
        return render_platinum_icon()
    w, h = TROPHY_ICON_SIZE
    outer, trim, inner, mat = FRAME_COLORS.get(grade, FRAME_COLORS["B"])
    canvas = Image.new("RGBA", (w, h), outer)
    draw = ImageDraw.Draw(canvas)

    draw.rectangle((3, 3, w - 4, h - 4), outline=trim, width=3)
    draw.rectangle((8, 8, w - 9, h - 9), outline=inner, width=2)
    draw.rectangle((11, 11, w - 12, h - 12), fill=mat)

    cx, cy = w // 2, h // 2 - 14
    _draw_crystal_emblem(
        draw,
        cx,
        cy,
        rx=38,
        ry=48,
        fill=(210, 26, 36, 255),
        shadow=(148, 16, 24, 255),
        highlight=(244, 88, 96, 255),
        outline=(32, 32, 36, 255),
    )
    tag = label.strip() if label else f"#{tid:02d} [{grade}]"
    _draw_centered_text(draw, w // 2, h - 34, tag[:24], (34, 36, 42, 255))
    return _encode_rgba_png(canvas)


def render_trophy_icon(raw_icon_bytes: bytes | None, tid: int, grade: str) -> bytes:
    """Resizes a cached Steam achievement icon to 240x240 RGBA PNG (Lanczos), or draws an offline placeholder."""
    if not raw_icon_bytes:
        return render_placeholder_icon(tid, grade)
    with Image.open(io.BytesIO(raw_icon_bytes)) as im:
        rgba = im.convert("RGBA")
        if rgba.size != TROPHY_ICON_SIZE:
            rgba = _cover_crop(rgba, TROPHY_ICON_SIZE)
        return _encode_rgba_png(rgba)


def _open_image_any(entry, mode: str) -> Image.Image:
    if isinstance(entry, Image.Image):
        return entry.convert(mode)
    if isinstance(entry, (bytes, bytearray, memoryview)):
        with Image.open(io.BytesIO(bytes(entry))) as im:
            return im.convert(mode)
    with Image.open(Path(entry)) as im:
        return im.convert(mode)


def render_icon0(store_sources: dict | None = None, icon0_path: Path | None = None) -> bytes:
    """Composes trophy-set `ICON0.PNG` (320x176 RGBA PNG) from `--icon0`, pinned store art, or offline fallback."""
    w, h = ICON0_SIZE
    if icon0_path is not None:
        img = _open_image_any(icon0_path, "RGBA")
        return _encode_rgba_png(_cover_crop(img, ICON0_SIZE))

    sources = store_sources or {}
    if "capsule.jpg" in sources and sources["capsule.jpg"] is not None:
        img = _open_image_any(sources["capsule.jpg"], "RGBA")
        return _encode_rgba_png(_cover_crop(img, ICON0_SIZE))

    if "hero.jpg" in sources and sources["hero.jpg"] is not None:
        hero = _open_image_any(sources["hero.jpg"], "RGBA")
        canvas = _cover_crop(hero, ICON0_SIZE)
        fade_h = 84
        fade = Image.new("RGBA", (w, fade_h), (16, 16, 18, 255))
        fade.putalpha(Image.linear_gradient("L").resize((w, fade_h)).point(lambda v: int(v * 0.72)))
        canvas.alpha_composite(fade, (0, h - fade_h))
        if "logo_2x.png" in sources and sources["logo_2x.png"] is not None:
            logo = _open_image_any(sources["logo_2x.png"], "RGBA")
            bbox = logo.getbbox()
            if bbox:
                cropped = logo.crop(bbox)
                max_w, max_h = int(w * 0.80), int(h * 0.56)
                ratio = min(max_w / cropped.width, max_h / cropped.height)
                nw = max(1, round(cropped.width * ratio))
                nh = max(1, round(cropped.height * ratio))
                resized = cropped.resize((nw, nh), Image.LANCZOS)
                pad = 6
                mark = Image.new("RGBA", (nw + 2 * pad, nh + 2 * pad), (0, 0, 0, 0))
                shadow = Image.new("RGBA", (nw, nh), (0, 0, 0, 255))
                shadow.putalpha(resized.getchannel("A"))
                mark.alpha_composite(shadow, (pad, pad))
                mark = mark.filter(ImageFilter.GaussianBlur(2))
                mark.putalpha(mark.getchannel("A").point(lambda a: min(255, a * 3)))
                mark.alpha_composite(resized, (pad, pad))
                canvas.alpha_composite(mark, ((w - mark.width) // 2, (h - mark.height) // 2))
        return _encode_rgba_png(canvas)

    # Deterministic offline procedural SUPERHOT white/concrete + crimson banner.
    canvas = Image.new("RGBA", ICON0_SIZE, (242, 244, 246, 255))
    draw = ImageDraw.Draw(canvas)
    for y in range(h):
        shade = 246 - int(22 * (y / max(1, h - 1)))
        draw.line((0, y, w - 1, y), fill=(shade, shade + 1, min(255, shade + 4), 255))
    draw.polygon([(0, 0), (146, 0), (104, h - 1), (0, h - 1)], fill=(226, 230, 236, 255))
    draw.rectangle((3, 3, w - 4, h - 4), outline=(214, 24, 34, 255), width=3)
    _draw_crystal_emblem(
        draw,
        88,
        h // 2,
        rx=34,
        ry=44,
        fill=(214, 24, 34, 255),
        shadow=(154, 14, 22, 255),
        highlight=(248, 86, 94, 255),
        outline=(28, 28, 32, 255),
    )
    _draw_centered_text(draw, 214, h // 2 - 8, TITLE.upper(), (24, 26, 30, 255))
    _draw_centered_text(draw, 214, h // 2 + 12, "TROPHIES", (214, 24, 34, 255))
    return _encode_rgba_png(canvas)


def _default_detail(name: str, detail: str) -> str:
    """Sony's psp2pubcmd rejects blank <detail> elements; fall back to the trophy's title when Steam leaves it blank."""
    d = _sanitize_text(detail, max_bytes=1023, allow_empty=True)
    if d:
        return d
    n = _sanitize_text(name, max_bytes=1020, fallback="Unlock this trophy.")
    return n if n.endswith((".", "!", "?")) else (n + ".")


def build_meta_dict(
    lock_entries: list[tuple[int, str]] | list[dict],
    steam_cache: dict | None = None,
    *,
    comm_id: str = NP_COMM_ID,
    policy: str = POLICY,
    version: str = VERSION,
) -> dict:
    """Combines `trophies.lock` with optional Steam cache into normalized trophy metadata.

    When `lock_entries` include pinned `ttype` / `hidden` values (from `load_lock_specs`), those
    pinned values take precedence so cached online builds and offline fallback builds always
    produce byte-identical `TROPCONF.SFM`. Unpinned 2-column locks fall back to `fit_grades()`.
    """
    ach_map = (steam_cache or {}).get("achievements") or {}
    prelim = []
    pinned_grades: dict[int, str] = {}
    for entry in lock_entries:
        if isinstance(entry, dict):
            tid = int(entry["id"])
            api_name = str(entry["api_name"])
            pin_grade = entry.get("ttype")
            pin_hidden = entry.get("hidden")
        else:
            tid, api_name = entry
            pin_grade = None
            pin_hidden = None

        info = ach_map.get(api_name)
        if isinstance(info, dict):
            name = _sanitize_text(info.get("name"), max_bytes=127, fallback=api_name)
            detail = _default_detail(name, info.get("detail") or "")
            hidden = bool(pin_hidden) if pin_hidden is not None else bool(info.get("hidden", False))
            pct = info.get("percent")
            pct_val = round(float(pct), 2) if pct is not None else None
            icon_file = str(info.get("icon_file") or "")
        else:
            name = _sanitize_text(api_name.replace("_", " "), max_bytes=127, fallback=api_name)
            detail = _default_detail(name, "")
            hidden = bool(pin_hidden) if pin_hidden is not None else False
            pct_val = None
            icon_file = ""

        if pin_grade is not None:
            pinned_grades[tid] = str(pin_grade)
        prelim.append({
            "id": tid,
            "api_name": api_name,
            "name": name,
            "detail": detail,
            "hidden": hidden,
            "percent": pct_val,
            "icon": icon_file,
        })

    if len(pinned_grades) == len(prelim):
        grades = pinned_grades
    else:
        grades = fit_grades(prelim, policy=policy)
        grades.update(pinned_grades)
    for item in prelim:
        item["ttype"] = grades[item["id"]]

    return {
        "format": META_FORMAT,
        "np_comm_id": comm_id,
        "steam_app_id": STEAM_APP_ID,
        "policy": policy,
        "version": version,
        "title": TITLE,
        "detail": DETAIL,
        "platinum": {
            "id": 0,
            "ttype": "P",
            "hidden": False,
            "name": PLATINUM_NAME,
            "detail": PLATINUM_DETAIL,
        },
        "trophies": prelim,
    }


def build_trp_from_meta(
    meta: dict,
    icons_by_key: dict[str, bytes] | None = None,
    *,
    store_sources: dict | None = None,
    icon0_path: Path | None = None,
    log=print,
) -> tuple[bytes, list[dict]]:
    """Core builder: produces verified `TROPHY.TRP` bytes and full trophy row list from `meta`."""
    trp = _load_radical_trp()
    comm_id = meta.get("np_comm_id", NP_COMM_ID)
    policy = meta.get("policy", POLICY)
    version = meta.get("version", VERSION)
    title = meta.get("title", TITLE)
    detail = meta.get("detail", DETAIL)
    plat = meta.get("platinum") or {
        "id": 0,
        "ttype": "P",
        "hidden": False,
        "name": PLATINUM_NAME,
        "detail": PLATINUM_DETAIL,
    }
    regular = list(meta.get("trophies") or ())
    if not regular:
        raise ValueError("trophy metadata contains no regular trophies")

    icons = icons_by_key or {}
    trophy_entries = [
        {
            "id": 0,
            "ttype": "P",
            "hidden": False,
            "name": plat["name"],
            "detail": plat["detail"],
        }
    ]
    trophy_pngs = {0: render_platinum_icon()}
    rows = [
        {
            "id": 0,
            "api_name": "PLATINUM",
            "ttype": "P",
            "hidden": False,
            "percent": None,
            "name": plat["name"],
            "detail": plat["detail"],
        }
    ]

    for item in sorted(regular, key=lambda x: int(x["id"])):
        tid = int(item["id"])
        api_name = str(item["api_name"])
        ttype = str(item["ttype"])
        hidden = bool(item.get("hidden", False))
        name = _sanitize_text(item.get("name"), max_bytes=127, fallback=api_name)
        tdetail = _default_detail(name, item.get("detail") or "")
        trophy_entries.append({
            "id": tid,
            "ttype": ttype,
            "hidden": hidden,
            "name": name,
            "detail": tdetail,
        })
        icon_file = str(item.get("icon") or "")
        raw_icon = icons.get(icon_file) if icon_file else None
        if raw_icon is None:
            raw_icon = icons.get(api_name)
        trophy_pngs[tid] = render_trophy_icon(raw_icon, tid, ttype)
        rows.append({
            "id": tid,
            "api_name": api_name,
            "ttype": ttype,
            "hidden": hidden,
            "percent": item.get("percent"),
            "name": name,
            "detail": tdetail,
        })

    icon0_png = render_icon0(store_sources=store_sources, icon0_path=icon0_path)
    trp_bytes = trp.build_trp_pack(
        comm_id,
        title,
        detail,
        trophy_entries,
        icon0_png,
        trophy_pngs,
        policy=policy,
        trophies_version=version,
        check_budget=True,
    )
    trp.verify_trp_comm_id(trp_bytes, comm_id)

    if log is not None:
        pts = sum(TROPHY_POINTS[r["ttype"]] for r in rows)
        counts = {g: sum(1 for r in rows if r["ttype"] == g) for g in ("P", "G", "S", "B")}
        log(
            f"Trophy pack: {comm_id} ({len(rows)} trophies: "
            f"{counts['P']}P/{counts['G']}G/{counts['S']}S/{counts['B']}B = {pts} pts, "
            f"{len(trp_bytes) // 1024} KiB TROPHY.TRP)"
        )
    return trp_bytes, rows


def _load_cached_icons(cache_dir: Path, meta: dict) -> dict[str, bytes]:
    icons_dir = Path(cache_dir) / "icons"
    out: dict[str, bytes] = {}
    if not icons_dir.is_dir():
        return out
    for item in meta.get("trophies") or ():
        icon_file = item.get("icon") or ""
        if icon_file:
            p = icons_dir / icon_file
            if p.is_file():
                data = p.read_bytes()
                if _is_valid_image_bytes(data):
                    out[icon_file] = data
                    continue
        for ext in (".jpg", ".jpeg", ".png", ".webp"):
            p = icons_dir / f"{item['api_name']}{ext}"
            if p.is_file():
                data = p.read_bytes()
                if _is_valid_image_bytes(data):
                    out[item["api_name"]] = data
                    break
    return out


def _load_livearea_pins(config_path: Path | None = None) -> dict[str, str]:
    """Reads `{local_name: expected_sha256}` from `recovered/livearea.json` when available."""
    cfg_path = DEFAULT_LIVEAREA_CFG if config_path is None else Path(config_path)
    if not cfg_path.is_file():
        return {}
    try:
        doc = json.loads(cfg_path.read_text(encoding="utf-8"))
        sources = doc.get("sources") or {}
        return {
            name: str(pair[1]).lower()
            for name, pair in sources.items()
            if isinstance(pair, list) and len(pair) == 2 and isinstance(pair[1], str)
        }
    except (OSError, ValueError, TypeError):
        return {}


def _load_store_sources_local(
    store_dir: Path,
    *,
    offline: bool,
    log=print,
    livearea_cfg: Path | None = None,
) -> dict[str, bytes]:
    cfg_path = DEFAULT_LIVEAREA_CFG if livearea_cfg is None else Path(livearea_cfg)
    sources: dict[str, bytes] = {}
    pins = _load_livearea_pins(cfg_path)
    sdir = Path(store_dir)
    if sdir.is_dir():
        for fname in ("capsule.jpg", "hero.jpg", "logo_2x.png"):
            p = sdir / fname
            if not p.is_file():
                continue
            data = p.read_bytes()
            expected_sha = pins.get(fname)
            if expected_sha is not None and hashlib.sha256(data).hexdigest() != expected_sha:
                if log is not None:
                    log(f"trophies: ignoring {p} (SHA-256 mismatch against {cfg_path.name})")
                continue
            if _is_valid_image_bytes(data):
                sources[fname] = data
    if "capsule.jpg" in sources or offline:
        return sources
    try:
        tools_dir = str(HERE)
        if tools_dir not in sys.path:
            sys.path.insert(0, tools_dir)
        import superhot_livearea  # noqa: E402
        if cfg_path.is_file():
            cfg = superhot_livearea.load_config(cfg_path)
            paths = superhot_livearea.fetch_sources(cfg, sdir, force=False, log=log)
            for fname in ("capsule.jpg", "hero.jpg", "logo_2x.png"):
                if fname in paths and Path(paths[fname]).is_file():
                    data = Path(paths[fname]).read_bytes()
                    expected_sha = pins.get(fname)
                    if expected_sha is None or hashlib.sha256(data).hexdigest() == expected_sha:
                        sources[fname] = data
    except Exception as exc:  # noqa: BLE001
        if log is not None:
            log(f"trophies: store art unavailable ({exc}); using procedural ICON0.PNG fallback")
    return sources


def format_trophies_tsv(rows: list[dict]) -> str:
    lines = ["id\tapi_name\tttype\thidden\tpercent\tname\tdetail"]
    for r in rows:
        pct = "" if r.get("percent") is None else f"{float(r['percent']):.2f}"
        hidden = "yes" if r.get("hidden") else "no"
        name = str(r.get("name") or "").replace("\t", " ")
        detail = str(r.get("detail") or "").replace("\t", " ")
        lines.append(f"{int(r['id']):03d}\t{r['api_name']}\t{r['ttype']}\t{hidden}\t{pct}\t{name}\t{detail}")
    return "\n".join(lines) + "\n"


def build_trophies(
    out_dir=DEFAULT_OUT_DIR,
    *,
    lock_path=DEFAULT_LOCK,
    cache_dir=None,
    icon0_path=None,
    store_dir=DEFAULT_STORE_DIR,
    offline: bool = False,
    force: bool = False,
    log=print,
    opener=None,
) -> Path:
    """Builds `out_dir/TROPHY.TRP` and `out_dir/trophies.tsv` and returns the path to `TROPHY.TRP`."""
    out = Path(out_dir)
    cache = Path(cache_dir) if cache_dir is not None else (out / "cache")
    lock_entries = load_lock_specs(lock_path)

    steam_cache = None if force else load_steam_cache(cache)
    if steam_cache is None and not offline:
        try:
            steam_cache = fetch_steam_cache(cache, force=force, log=log, opener=opener)
        except Exception as exc:  # noqa: BLE001
            if log is not None:
                log(f"trophies: Steam fetch failed ({exc}); falling back to offline placeholders")
            steam_cache = load_steam_cache(cache)

    meta = build_meta_dict(lock_entries, steam_cache)
    icons = _load_cached_icons(cache, meta)
    store_sources = (
        None
        if icon0_path is not None
        else _load_store_sources_local(Path(store_dir), offline=offline, log=log)
    )

    trp_bytes, rows = build_trp_from_meta(
        meta,
        icons,
        store_sources=store_sources,
        icon0_path=Path(icon0_path) if icon0_path is not None else None,
        log=log,
    )

    trp_path = out / "TROPHY.TRP"
    tsv_path = out / "trophies.tsv"
    _write_bytes_atomically(trp_path, trp_bytes)
    _write_bytes_atomically(tsv_path, format_trophies_tsv(rows).encode("utf-8"))
    return trp_path


def export_meta(
    out_path,
    *,
    icons_zip=None,
    lock_path=DEFAULT_LOCK,
    cache_dir=None,
    store_dir=DEFAULT_STORE_DIR,
    offline: bool = False,
    force: bool = False,
    log=print,
    opener=None,
) -> Path:
    """Exports same-origin `trophies.json` and optional deterministic `trophy_icons.zip` for the web builder."""
    cache = Path(cache_dir) if cache_dir is not None else DEFAULT_CACHE_DIR
    lock_entries = load_lock_specs(lock_path)

    steam_cache = None if force else load_steam_cache(cache)
    if steam_cache is None and not offline:
        try:
            steam_cache = fetch_steam_cache(cache, force=force, log=log, opener=opener)
        except Exception as exc:  # noqa: BLE001
            if log is not None:
                log(f"trophies: Steam fetch failed ({exc}); falling back to offline placeholders")
            steam_cache = load_steam_cache(cache)

    meta = build_meta_dict(lock_entries, steam_cache)
    icons = _load_cached_icons(cache, meta)
    store_sources = _load_store_sources_local(Path(store_dir), offline=offline, log=log)
    icon0_png = render_icon0(store_sources=store_sources)

    trophy_pngs: dict[int, bytes] = {0: render_platinum_icon()}
    for item in meta["trophies"]:
        tid = int(item["id"])
        icon_file = str(item.get("icon") or "")
        raw_icon = icons.get(icon_file) if icon_file else None
        if raw_icon is None:
            raw_icon = icons.get(item["api_name"])
        trophy_pngs[tid] = render_trophy_icon(raw_icon, tid, item["ttype"])
        item["icon"] = f"TROP{tid:03d}.PNG"

    meta["icon0"] = "ICON0.PNG"
    out_file = Path(out_path)
    _write_bytes_atomically(
        out_file,
        (json.dumps(meta, indent=2, ensure_ascii=False) + "\n").encode("utf-8"),
    )

    if icons_zip is not None:
        zip_path = Path(icons_zip)
        zip_path.parent.mkdir(parents=True, exist_ok=True)
        tmp = zip_path.parent / f".{zip_path.name}.tmp-{secrets.token_hex(6)}"
        try:
            with zipfile.ZipFile(tmp, "w", compression=zipfile.ZIP_STORED) as zf:
                entries = [("ICON0.PNG", icon0_png)] + [
                    (f"TROP{tid:03d}.PNG", raw) for tid, raw in sorted(trophy_pngs.items())
                ]
                for name, raw in entries:
                    zi = zipfile.ZipInfo(filename=name, date_time=(2026, 1, 1, 0, 0, 0))
                    zi.compress_type = zipfile.ZIP_STORED
                    zf.writestr(zi, raw)
            os.replace(tmp, zip_path)
            tmp = None
        finally:
            if tmp is not None and tmp.exists():
                try:
                    tmp.unlink()
                except OSError:
                    pass
        if log is not None:
            log(f"trophies: exported {out_file} and {zip_path}")
    elif log is not None:
        log(f"trophies: exported {out_file}")
    return out_file


def build_trp_from_web_base(base_dir, *, log=print) -> bytes:
    """Pyodide-safe browser builder entry point: packs `TROPHY.TRP` from staged `base/trophies.json` +
    `base/trophy_icons.zip` (falling back to `base/store/` for `ICON0.PNG` and generated icons if absent)."""
    trp = _load_radical_trp()
    base = Path(base_dir)
    meta_path = base / "trophies.json"
    if not meta_path.is_file():
        raise FileNotFoundError(f"missing {meta_path}")
    meta = json.loads(meta_path.read_text(encoding="utf-8"))
    if meta.get("np_comm_id") != NP_COMM_ID:
        raise ValueError(f"trophies.json np_comm_id {meta.get('np_comm_id')!r} != {NP_COMM_ID!r}")
    regular = meta.get("trophies")
    if not isinstance(regular, list) or not regular:
        raise ValueError("trophies.json contains no trophies")

    icons: dict[str, bytes] = {}
    icons_zip = base / "trophy_icons.zip"
    if icons_zip.is_file():
        with zipfile.ZipFile(icons_zip, "r") as zf:
            for info in zf.infolist():
                if info.is_dir():
                    continue
                icons[Path(info.filename).name] = zf.read(info)

    icon0_name = meta.get("icon0") or "ICON0.PNG"
    icon0_png = icons.get(icon0_name)
    if icon0_png is None:
        store_sources = {}
        store_dir = base / "store"
        if store_dir.is_dir():
            for fname in ("capsule.jpg", "hero.jpg", "logo_2x.png"):
                p = store_dir / fname
                if p.is_file():
                    store_sources[fname] = p.read_bytes()
        icon0_png = render_icon0(store_sources=store_sources)

    plat = meta.get("platinum") or {
        "id": 0,
        "ttype": "P",
        "hidden": False,
        "name": PLATINUM_NAME,
        "detail": PLATINUM_DETAIL,
    }
    trp_trophies = [
        {
            "id": 0,
            "ttype": "P",
            "hidden": False,
            "name": str(plat["name"]),
            "detail": str(plat["detail"]),
        }
    ]
    trophy_pngs: dict[int, bytes] = {0: icons.get("TROP000.PNG") or render_platinum_icon()}
    for item in sorted(regular, key=lambda x: int(x["id"])):
        tid = int(item["id"])
        ttype = str(item["ttype"])
        name = _sanitize_text(item.get("name"), max_bytes=127, fallback=str(item.get("api_name", tid)))
        detail = _default_detail(name, item.get("detail") or "")
        trp_trophies.append({
            "id": tid,
            "ttype": ttype,
            "hidden": bool(item.get("hidden", False)),
            "name": name,
            "detail": detail,
        })
        icon_name = item.get("icon") or f"TROP{tid:03d}.PNG"
        png = icons.get(icon_name)
        if png is None:
            png = render_trophy_icon(None, tid, ttype)
        trophy_pngs[tid] = png

    trp_bytes = trp.build_trp_pack(
        NP_COMM_ID,
        str(meta.get("title") or TITLE),
        str(meta.get("detail") or DETAIL),
        trp_trophies,
        icon0_png,
        trophy_pngs,
        policy=str(meta.get("policy") or POLICY),
        trophies_version=str(meta.get("version") or VERSION),
        check_budget=True,
    )
    trp.verify_trp_comm_id(trp_bytes, NP_COMM_ID)
    if log is not None:
        log(f"Trophy pack: {NP_COMM_ID} ({len(trp_trophies)} trophies, {len(trp_bytes) // 1024} KiB TROPHY.TRP)")
    return trp_bytes


def find_psp2pubcmd() -> Path | None:
    """Locates Sony's optional `psp2pubcmd.exe` validator if installed locally."""
    for name in ("psp2pubcmd.exe", "psp2pubcmd"):
        found = shutil.which(name)
        if found:
            return Path(found)
    if os.name == "nt":
        for base in (os.environ.get("ProgramFiles(x86)"), os.environ.get("ProgramFiles")):
            if not base:
                continue
            cand = Path(base) / "SCE" / "PSP2" / "Tools" / "Publishing Tools" / "bin" / "psp2pubcmd.exe"
            if cand.is_file():
                return cand
    return None


def verify_trp_file(
    trp_path,
    *,
    comm_id: str = NP_COMM_ID,
    use_pubcmd: bool = True,
    log=print,
) -> dict:
    """Verifies a `TROPHY.TRP` file structurally, validates SFM/PNG entries, and runs `psp2pubcmd` when available."""
    trp = _load_radical_trp()
    p = Path(trp_path)
    if not p.is_file():
        raise FileNotFoundError(f"TROPHY.TRP not found: {p}")
    raw = p.read_bytes()
    entries = trp.verify_trp_comm_id(raw, comm_id)

    for req_name in ("TROPCONF.SFM", "TROP.SFM", "ICON0.PNG"):
        if req_name not in entries:
            raise trp.TrpError(f"{p}: missing required entry {req_name}")

    for sfm_name in ("TROPCONF.SFM", "TROP.SFM"):
        sfm_raw = entries[sfm_name]
        if not sfm_raw.startswith(b"<!--Sce-Np-Trophy-Signature:"):
            raise trp.TrpError(f"{p}: {sfm_name} must start with Sce-Np-Trophy-Signature comment")
        if b"<?xml" in sfm_raw[:128]:
            raise trp.TrpError(f"{p}: {sfm_name} must not contain <?xml?> declaration")

    conf_root = ET.fromstring(entries["TROPCONF.SFM"])
    trop_root = ET.fromstring(entries["TROP.SFM"])
    for sfm_name, root in (("TROPCONF.SFM", conf_root), ("TROP.SFM", trop_root)):
        if root.tag != "trophyconf":
            raise trp.TrpError(f"{p}: {sfm_name} root tag is {root.tag!r}, expected 'trophyconf'")
        if root.attrib.get("version") != "1.1":
            raise trp.TrpError(f"{p}: {sfm_name} version is {root.attrib.get('version')!r}, expected '1.1'")
        if root.attrib.get("platform") != "psp2":
            raise trp.TrpError(f"{p}: {sfm_name} platform is {root.attrib.get('platform')!r}, expected 'psp2'")
        cid = (root.findtext("npcommid") or "").strip()
        if cid != comm_id:
            raise trp.TrpError(f"{p}: {sfm_name} <npcommid> is {cid!r}, expected {comm_id!r}")
    if conf_root.attrib.get("policy") != trop_root.attrib.get("policy"):
        raise trp.TrpError(f"{p}: policy mismatch between TROPCONF.SFM and TROP.SFM")
    if (conf_root.findtext("trophyset-version") or "").strip() != (trop_root.findtext("trophyset-version") or "").strip():
        raise trp.TrpError(f"{p}: <trophyset-version> mismatch between TROPCONF.SFM and TROP.SFM")
    if (conf_root.findtext("parental-level") or "").strip() != (trop_root.findtext("parental-level") or "").strip():
        raise trp.TrpError(f"{p}: <parental-level> mismatch between TROPCONF.SFM and TROP.SFM")

    conf_trophies = conf_root.findall("trophy")
    trop_trophies = trop_root.findall("trophy")
    if len(conf_trophies) != len(trop_trophies) or not conf_trophies:
        raise trp.TrpError(
            f"{p}: TROPCONF.SFM has {len(conf_trophies)} trophies, TROP.SFM has {len(trop_trophies)}"
        )

    policy = conf_root.attrib.get("policy", "")
    if policy not in POLICY_BUDGETS:
        raise trp.TrpError(f"{p}: invalid policy {policy!r}")
    has_platinum = conf_trophies[0].attrib.get("ttype") == "P"
    total_points = 0
    for idx, (celem, telem) in enumerate(zip(conf_trophies, trop_trophies)):
        want_id = f"{idx:03d}"
        if celem.attrib.get("id") != want_id or telem.attrib.get("id") != want_id:
            raise trp.TrpError(
                f"{p}: trophy #{idx} id mismatch (TROPCONF={celem.attrib.get('id')!r}, TROP={telem.attrib.get('id')!r})"
            )
        for attr in ("ttype", "hidden", "pid"):
            if celem.attrib.get(attr) != telem.attrib.get(attr):
                raise trp.TrpError(
                    f"{p}: trophy {want_id} attribute {attr!r} differs between TROPCONF.SFM and TROP.SFM"
                )
        ttype = celem.attrib.get("ttype", "")
        hidden = celem.attrib.get("hidden", "")
        pid = celem.attrib.get("pid", "")
        if hidden not in ("yes", "no"):
            raise trp.TrpError(f"{p}: trophy {want_id} invalid hidden={hidden!r} (expected 'yes' or 'no')")
        if idx > 0 and ttype == "P":
            raise trp.TrpError(f"{p}: trophy {want_id} must not be Platinum (only trophy 000 may have ttype='P')")
        if ttype not in TROPHY_POINTS:
            raise trp.TrpError(f"{p}: trophy {want_id} invalid ttype {ttype!r}")
        want_pid = "-1" if (idx == 0 and has_platinum) or not has_platinum else "000"
        if pid != want_pid:
            raise trp.TrpError(f"{p}: trophy {want_id} pid={pid!r}, expected {want_pid!r}")
        total_points += TROPHY_POINTS[ttype]
        png_name = f"TROP{idx:03d}.PNG"
        if png_name not in entries:
            raise trp.TrpError(f"{p}: missing {png_name}")
        trp._validate_png_bytes(entries[png_name], TROPHY_ICON_SIZE, png_name)

    trp._validate_png_bytes(entries["ICON0.PNG"], ICON0_SIZE, "ICON0.PNG")
    lo, hi = POLICY_BUDGETS[policy]
    if not (lo <= total_points <= hi):
        raise trp.TrpError(f"{p}: point total {total_points} outside {policy!r} budget [{lo}, {hi}]")

    pubcmd_status = "skipped"
    pubcmd_output = ""
    pubcmd_unexpected: list[str] = []
    if use_pubcmd:
        pubcmd = find_psp2pubcmd()
        if pubcmd is None:
            pubcmd_status = "not-installed"
        else:
            res = subprocess.run(
                [str(pubcmd), "file_verify", "--iformat", "psp2_trp", str(p)],
                capture_output=True,
                text=True,
                timeout=30,
            )
            combined = "\n".join(s for s in (res.stdout, res.stderr) if s).strip()
            pubcmd_output = combined
            seen_unsigned = False
            for raw_line in combined.splitlines():
                line = raw_line.strip()
                if not line:
                    continue
                level = ""
                msg = line
                if line.startswith("[") and "]" in line:
                    level = line[1 : line.index("]")].strip().lower()
                    msg = line.split("]", 1)[1].strip()
                if level in ("info", "debug"):
                    continue
                if msg.endswith("TROPCONF.SFM: Not signed.") and level in ("", "error"):
                    seen_unsigned = True
                    continue
                pubcmd_unexpected.append(line)
            if pubcmd_unexpected:
                pubcmd_status = "failed"
                raise RuntimeError(
                    f"psp2pubcmd reported unexpected diagnostics on {p}:\n  " + "\n  ".join(pubcmd_unexpected)
                )
            if res.returncode not in (0, 1):
                pubcmd_status = "failed"
                raise RuntimeError(f"psp2pubcmd exited abnormally (code {res.returncode}):\n{combined}")
            if res.returncode == 1 and not seen_unsigned:
                pubcmd_status = "failed"
                raise RuntimeError(f"psp2pubcmd exited with code {res.returncode} without unsigned notice:\n{combined}")
            pubcmd_status = "ok"

    info = {
        "path": str(p),
        "comm_id": comm_id,
        "bytes": len(raw),
        "sha256": hashlib.sha256(raw).hexdigest(),
        "entries": len(entries),
        "trophies": len(conf_trophies),
        "points": total_points,
        "policy": policy,
        "pubcmd": pubcmd_status,
        "pubcmd_output": pubcmd_output,
    }
    if log is not None:
        log(
            f"verified {p}: {comm_id}, {info['trophies']} trophies ({total_points} pts, {policy}), "
            f"{info['entries']} entries, {info['bytes'] // 1024} KiB, psp2pubcmd={pubcmd_status}"
        )
    return info


def dump_trp_file(trp_path, *, extract_dir=None, log=print) -> dict[str, bytes]:
    """Inspects a `TROPHY.TRP` archive and optionally extracts its entries."""
    trp = _load_radical_trp()
    p = Path(trp_path)
    raw = p.read_bytes()
    entries = trp.unpack_trp(raw)

    if log is not None:
        log(f"TROPHY.TRP: {p} ({len(raw)} bytes, {len(entries)} entries, sha256={hashlib.sha256(raw).hexdigest()[:16]}...)")
        for name, data in entries.items():
            log(f"  {name:16s} {len(data):8d} bytes  sha256={hashlib.sha256(data).hexdigest()[:12]}")
        if "TROP.SFM" in entries:
            root = ET.fromstring(entries["TROP.SFM"])
            comm = (root.findtext("npcommid") or "").strip()
            title = (root.findtext("title-name") or "").strip()
            trophies = root.findall("trophy")
            pts = sum(TROPHY_POINTS.get(t.attrib.get("ttype", ""), 0) for t in trophies)
            log(f"  set: comm_id={comm} title={title!r} trophies={len(trophies)} points={pts}")

    if extract_dir is not None:
        dst = Path(extract_dir)
        dst.mkdir(parents=True, exist_ok=True)
        for name, data in entries.items():
            _write_bytes_atomically(dst / name, data)
        if log is not None:
            log(f"extracted {len(entries)} entries -> {dst}")

    return entries


def main(argv=None):
    _set_idle_priority()
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    sub = ap.add_subparsers(dest="cmd", required=True)

    p_fetch = sub.add_parser("fetch", help="fetch Steam achievement metadata, percentages, and icons into cache")
    p_fetch.add_argument("--out", default=str(DEFAULT_CACHE_DIR), help="cache directory (default work/trophies/cache)")
    p_fetch.add_argument("--force", action="store_true", help="re-download cached icons")

    p_build = sub.add_parser("build", help="build TROPHY.TRP and trophies.tsv")
    p_build.add_argument("--out", default=str(DEFAULT_OUT_DIR), help="output directory (default work/trophies)")
    p_build.add_argument("--lock", default=str(DEFAULT_LOCK), help="path to trophies.lock")
    p_build.add_argument("--icon0", help="optional custom ICON0.PNG source image")
    p_build.add_argument("--store-dir", default=str(DEFAULT_STORE_DIR), help="pinned Steam store art cache directory")
    p_build.add_argument("--offline", action="store_true", help="never access network; fall back to placeholders")
    p_build.add_argument("--force", action="store_true", help="refresh Steam cache before building")

    p_meta = sub.add_parser("meta", help="export trophies.json and optional same-origin trophy_icons.zip")
    p_meta.add_argument("--out", required=True, help="output path for trophies.json")
    p_meta.add_argument("--icons-zip", default=None, help="optional output path for trophy_icons.zip")
    p_meta.add_argument("--lock", default=str(DEFAULT_LOCK), help="path to trophies.lock")
    p_meta.add_argument("--cache-dir", default=None, help="Steam cache directory (default work/trophies/cache)")
    p_meta.add_argument("--store-dir", default=str(DEFAULT_STORE_DIR), help="pinned Steam store art cache directory")
    p_meta.add_argument("--offline", action="store_true", help="never access network; use cache or placeholders")
    p_meta.add_argument("--force", action="store_true", help="refresh Steam cache before exporting")

    p_verify = sub.add_parser("verify", help="verify TROPHY.TRP integrity and optionally run psp2pubcmd")
    p_verify.add_argument("trp", nargs="?", default=str(DEFAULT_OUT_DIR / "TROPHY.TRP"), help="path to TROPHY.TRP")
    p_verify.add_argument("--no-pubcmd", action="store_true", help="skip psp2pubcmd.exe validation")

    p_dump = sub.add_parser("dump", help="inspect or extract a TROPHY.TRP archive")
    p_dump.add_argument("trp", help="path to TROPHY.TRP")
    p_dump.add_argument("--extract", metavar="DIR", help="extract all entries to DIR")

    a = ap.parse_args(argv)
    try:
        if a.cmd == "fetch":
            fetch_steam_cache(cache_dir=Path(a.out), force=a.force)
        elif a.cmd == "build":
            build_trophies(
                out_dir=Path(a.out),
                lock_path=Path(a.lock),
                icon0_path=Path(a.icon0) if a.icon0 else None,
                store_dir=Path(a.store_dir),
                offline=a.offline,
                force=a.force,
            )
        elif a.cmd == "meta":
            export_meta(
                out_path=Path(a.out),
                icons_zip=Path(a.icons_zip) if a.icons_zip else None,
                lock_path=Path(a.lock),
                cache_dir=Path(a.cache_dir) if a.cache_dir else None,
                store_dir=Path(a.store_dir),
                offline=a.offline,
                force=a.force,
            )
        elif a.cmd == "verify":
            verify_trp_file(Path(a.trp), use_pubcmd=not a.no_pubcmd)
        elif a.cmd == "dump":
            dump_trp_file(Path(a.trp), extract_dir=Path(a.extract) if a.extract else None)
    except Exception as exc:  # noqa: BLE001
        sys.exit(f"trophies: {exc}")


if __name__ == "__main__":
    main()
