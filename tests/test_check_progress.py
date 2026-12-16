"""Synthetic offline progress snapshots for the two-process check."""

import hashlib
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import check_progress as progress


class ProgressTest(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.first, self.resumed = Path(tmp.name) / "first", Path(tmp.name) / "resumed"
        self.calls = {"PlayerManager.OnApplicationQuit": (1, 0)}
        self.intro = self.enterContext(patch.object(progress.check_intro, "check", return_value=self.calls))
        self.menu = self.enterContext(patch.object(progress.check_menu_return, "check", return_value=self.calls))
        self.files = []
        for root, label, payloads in ((self.first, "FIRST_CLEAR", (b"launch", b"clear", b"quit")),
                                      (self.resumed, "MENU_RETURN", (b"quit", b"menu", b"continue"))):
            folder = root / "sandbox/SUPERHOT_Team/SUPERHOT"
            folder.mkdir(parents=True)
            digests = {}
            for name, data in zip(("super.hot", "super_2.hot", "super_3.hot"), payloads):
                path = folder / name
                path.write_bytes(data)
                self.files.append(path)
                digests[name] = hashlib.sha256(data).hexdigest()
            self.enterContext(patch.object(progress, label, digests))
        backup = self.resumed / "sandbox/SUPERHOT_Team/SUPERHOT_bak/super.hot"
        backup.parent.mkdir()
        backup.write_bytes(b"quit")
        self.files.append(backup)

    def test_requires_both_routes_and_preserves_snapshots(self):
        data = [p.read_bytes() for p in self.files]
        progress.check(self.first, self.resumed)
        self.intro.assert_called_once_with(self.first, require_clean=True, advance=True)
        self.menu.assert_called_once_with(self.resumed)
        self.assertEqual([p.read_bytes() for p in self.files], data)

    def test_each_snapshot_and_backup_must_match(self):
        for path in self.files:
            with self.subTest(path=path):
                data = path.read_bytes()
                path.write_bytes(data + b"x")
                with self.assertRaisesRegex(ValueError, "differs from the Unity save"):
                    progress.check(self.first, self.resumed)
                path.unlink()
                with self.assertRaises(FileNotFoundError):
                    progress.check(self.first, self.resumed)
                path.write_bytes(data)

    def test_requires_exactly_one_clean_quit_in_each_process(self):
        for report in (self.intro, self.menu):
            for calls in ({}, {"PlayerManager.OnApplicationQuit": (2, 0)}, {"PlayerManager.OnApplicationQuit": (1, 1)}):
                report.return_value = calls
                with self.assertRaisesRegex(ValueError, "OnApplicationQuit"):
                    progress.check(self.first, self.resumed)
            report.return_value = self.calls
