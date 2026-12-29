# Adapted from xob0t/mrb-radical/tools/textures/texture_codecs.py and
# xob0t/rubinite-radical/tools/textures/texture_codecs.py (MIT, (c) 2026 xob0t).
"""Register Radical's texture_fallback as etcpak and texture2ddecoder in Pyodide.

The shared module implements etcpak's scalar BC1/BC3 encoders (ProcessDxtc.cpp,
etcpak 0.9.15, BSD-3-Clause, (c) Bartosz Taudul) and Unity Crunch decoding
adapted from Radical's runtime/render/crunch.cpp (MIT).
"""

import sys
import types

import texture_fallback
from texture_fallback import CrunchError, unpack_unity_crunch

# The browser worker supplies a zero-copy block encoder (web/dxt.js). The CLI,
# tests and standalone Pyodide callers still use the pure-NumPy implementation.
superhot_dxt = None
if sys.platform == "emscripten":
    try:
        import superhot_dxt
    except ImportError:
        pass


def compress_bc1(data, width, height):
    return texture_fallback.compress_bc1(data, width, height, dxt=superhot_dxt)


def compress_bc3(data, width, height):
    return texture_fallback.compress_bc3(data, width, height, dxt=superhot_dxt)


def install():
    """Registers pure-Python stand-ins for `etcpak`, `texture2ddecoder`, `astc_encoder`, and `fmod_toolkit`."""
    put = []
    for name, attrs in (
        ("etcpak", {"compress_bc1": compress_bc1, "compress_bc3": compress_bc3}),
        ("texture2ddecoder", {"unpack_unity_crunch": unpack_unity_crunch}),
        ("astc_encoder", {}),
        ("fmod_toolkit", {}),
    ):
        if name in sys.modules and sys.modules[name] is not None:
            continue
        mod = types.ModuleType(name)
        mod.__dict__.update(attrs)
        mod.__doc__ = f"tools/texture_codecs.py stand-in for {name}"
        sys.modules[name] = mod
        put.append(name)
    return put


__all__ = ["compress_bc1", "compress_bc3", "unpack_unity_crunch", "install", "CrunchError"]
