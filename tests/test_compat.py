"""Run the port's managed library tests against a local repair, before AOT."""

import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / "work"
IL = WORK / "recovered" / "il"


class CompatibilityTests(unittest.TestCase):
    @unittest.skipUnless(IL.is_dir(), "requires a repair build")
    def test_progress_discovery(self):
        log = (IL.parent / "repair-Assembly-CSharp.log").read_text(encoding="utf-8")
        self.assertIn("ProgressAot: registered 61 counters before Load", log)

    @unittest.skipUnless(os.name == "nt" and IL.is_dir(), "requires a Windows repair build")
    def test_managed_libraries(self):
        compiler = Path(os.environ["SystemRoot"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        with tempfile.TemporaryDirectory(dir=WORK) as path:
            refs = []
            for asm in ("KopiLua", "KopiLuaInterface", "KopiLuaDll", "Assembly-CSharp-firstpass",
                        "UnityEngine.CoreModule", "UnityEngine", "Assembly-CSharp", "LineBreaker"):
                dll = asm + ".dll"
                shutil.copyfile(IL / dll, Path(path) / dll)
                refs.append("-r:" + dll)
            subprocess.run([compiler, "-nologo", "-langversion:5", "-out:Compat.exe", *refs,
                            ROOT / "tests/Compat.cs"], cwd=path, check=True)
            subprocess.run([Path(path) / "Compat.exe"], cwd=path, timeout=30, check=True,
                           creationflags=subprocess.CREATE_NO_WINDOW)
