"""Offline tests for the inventory appended to Panel release notes."""
from pathlib import Path
import runpy
import subprocess
import sys
import unittest


SCRIPT = Path(__file__).with_name("panel-dependencies.py")
pins = runpy.run_path(str(SCRIPT))


class PanelInventoryTest(unittest.TestCase):
    def setUp(self):
        self.version = pins["match"](pins["SERVER"] / "src/App.php", r"public const VERSION = '([0-9.]+)'")

    def test_release_prints_only_the_verified_inventory(self):
        mail, _, chart, php, _ = pins["pins"]()
        line = subprocess.check_output(
            [sys.executable, SCRIPT, "--release-line", self.version], encoding="utf-8"
        )
        self.assertEqual(line, f"CUSTOS Panel {self.version} — PHPMailer {mail}, Chart.js {chart}, PHP {php} (Windows).\n")
        self.assertLessEqual(len(line.rstrip()), 140)

    def test_mismatched_release_and_invalid_versions_are_rejected(self):
        with self.assertRaises(ValueError):
            pins["release_line"](self.version + ".1", "7.5.2", "4.6.4", "8.5.14")
        for invalid in ("", "7.5", "7.5.2-rc", "7.5.2\n", "1234567.0.0"):
            with self.subTest(version=invalid), self.assertRaises(ValueError):
                pins["release_line"](self.version, invalid, "4.6.4", "8.5.14")


if __name__ == "__main__":
    unittest.main()
