"""Run the Vita ASCII upload code against small CPU-backed textures."""

import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]


@unittest.skipUnless(os.name == "nt", "uses the Windows .NET Framework compiler")
class AsciiUploads(unittest.TestCase):
    def test_dirty_planes_and_baselines(self):
        source = (ROOT / "recovered/compat/VitaPostFX.cs").read_text(encoding="utf-8")
        start = source.index("struct UploadRows")
        end = source.index("public static bool SyncOrSkipSHGUIPrint(", start)
        compiler = Path(os.environ["SystemRoot"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as tmp:
            path = Path(tmp) / "Upload.cs"
            path.write_text(HARNESS.replace("/* upload */", source[start:end]), encoding="utf-8")
            subprocess.run([compiler, "-nologo", "-langversion:5", path], cwd=tmp, check=True)
            subprocess.run([path.with_suffix(".exe")], cwd=tmp, check=True, timeout=10,
                           creationflags=subprocess.CREATE_NO_WINDOW)


HARNESS = """
using System;
using Color = System.Int32;

class Texture2D {
    public int[] pixels = new int[24];
    public int writes, applies;
    public void SetPixels(int x, int y, int w, int h, Color[] src) {
        if (x != 0 || w != 4) throw new Exception("wrong pitch");
        Array.Copy(src, 0, pixels, y * w, w * h);
        writes += w * h;
    }
    public void Apply() { applies++; }
}

class AsciiText {
    public static Texture2D CharCoordsTexture = new Texture2D();
    public static Texture2D ForegroundColorTexture = new Texture2D();
    public static Texture2D BackgroundColorTexture = new Texture2D();
    public Framebuffer FrameBuffer = new Framebuffer();
    public class Framebuffer {
        public int Width = 4, Height = 6;
        public int[] CharCoords = new int[24], CharColor = new int[24], BGCharColor = new int[24];
        public bool dirty = true;
        public bool IsDirty() { return dirty; }
        public void ResetDirty() { dirty = false; }
    }
}

class Upload {
    static bool Enabled() { return true; }
    /* upload */

    static void Main() {
        var ascii = new AsciiText();
        var fb = ascii.FrameBuffer;
        var coords = AsciiText.CharCoordsTexture;
        var fg = AsciiText.ForegroundColorTexture;
        var bg = AsciiText.BackgroundColorTexture;
        s_PendingGrid = fb;
        if (TryDrawAsciiRows(ascii)) throw new Exception("missing first full upload");
        fb.CharCoords[8] = 7;
        fb.CharCoords[19] = 8;
        fb.CharColor[21] = 9;
        s_CoordsRows.Include(2);
        s_CoordsRows.Include(4);
        s_ForegroundRows.Include(5);
        s_PendingGrid = fb;
        if (!TryDrawAsciiRows(ascii) || fb.dirty || coords.writes != 12 || fg.writes != 4 ||
            coords.pixels[8] != 7 || coords.pixels[19] != 8 || fg.pixels[21] != 9 ||
            coords.applies != 1 || fg.applies != 1 || bg.applies != 0)
            throw new Exception("incorrect row range or unchanged plane uploaded");
        fb.dirty = true;
        if (TryDrawAsciiRows(ascii)) throw new Exception("reused stale update");
        s_PendingGrid = fb;
        s_CoordsRows = s_ForegroundRows = new UploadRows();
        s_BackgroundRows.Include(0);
        s_BackgroundRows.Include(4);
        fb.BGCharColor[0] = 10;
        fb.BGCharColor[19] = 11;
        if (!TryDrawAsciiRows(ascii) || bg.writes != 24 || bg.pixels[0] != 10 ||
            bg.pixels[19] != 11 || coords.applies != 1 || fg.applies != 1)
            throw new Exception("wide band or first row not uploaded");
        fb.dirty = true;
        s_PendingGrid = fb;
        AsciiText.BackgroundColorTexture = new Texture2D();
        if (TryDrawAsciiRows(ascii)) throw new Exception("missing replacement full upload");
    }
}
"""
