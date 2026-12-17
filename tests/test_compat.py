"""Check the repaired libraries under .NET Framework and in the packaged Windows build."""

import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / "work"
IL = WORK / "recovered" / "il"

sys.path.insert(0, str(ROOT))
import port


class CompatibilityTests(unittest.TestCase):
    @unittest.skipUnless(os.name == "nt" and (port.PACKAGE / "GameAssembly.dll").is_file(),
                         "requires a packaged Windows build")
    def test_native_libraries(self):
        locator = port.locate()
        engine = locator.radical(needs=port.API, exe=False)
        game = port.installed_game(locator)
        dll = port.verified_assembly(engine, game.resolve())
        runtime = engine / "runtime"
        with tempfile.TemporaryDirectory(dir=WORK) as path:
            probe = Path(path) / "LibraryProbe.exe"
            subprocess.run(["g++", "-std=c++17", "-O1", "-static", "-municode", f"-I{runtime}",
                            ROOT / "tests/LibraryProbe.cpp", runtime / "scripting/il2cpp_api.cpp",
                            runtime / "core/log.cpp", runtime / "core/native_thread.cpp", "-o", probe],
                           cwd=path, check=True, timeout=180, creationflags=subprocess.CREATE_NO_WINDOW)
            result = subprocess.run([probe, dll], cwd=path, timeout=45, capture_output=True, text=True,
                                    creationflags=subprocess.CREATE_NO_WINDOW)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn("PASS Lua core assembly lookup", result.stdout)
            self.assertIn("PASS managed method invocation and disposal", result.stdout)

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
                        "UnityEngine.CoreModule", "UnityEngine", "Assembly-CSharp", "LineBreaker",
                        "SHCompat"):
                dll = asm + ".dll"
                if not (IL / dll).is_file():
                    continue
                shutil.copyfile(IL / dll, Path(path) / dll)
                refs.append("-r:" + dll)
            subprocess.run([compiler, "-nologo", "-langversion:5", "-out:Compat.exe", *refs,
                            ROOT / "tests/Compat.cs"], cwd=path, check=True)
            subprocess.run([Path(path) / "Compat.exe"], cwd=path, timeout=30, check=True,
                           creationflags=subprocess.CREATE_NO_WINDOW)
