"""End-to-end: the Python engine against bin\\DummyTarget.exe, no GUI.

Skipped when the practice target has not been built (run build.bat first).
"""

from __future__ import annotations

import re
import subprocess
import sys
import threading
import time
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "python"))

from gamemaster.process import ProcessMemory  # noqa: E402
from gamemaster.scanner import ScanEngine, ScanType, parse_value  # noqa: E402

DUMMY_TARGET = REPO_ROOT / "bin" / "DummyTarget.exe"


@unittest.skipUnless(
    sys.platform == "win32" and DUMMY_TARGET.exists(),
    "needs Windows and bin\\DummyTarget.exe",
)
class DummyTargetE2E(unittest.TestCase):
    def setUp(self):
        self.proc = subprocess.Popen(
            [str(DUMMY_TARGET)],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            bufsize=1,
        )
        self.lines: list[str] = []
        self.lock = threading.Lock()
        self.reader = threading.Thread(target=self._read_output, daemon=True)
        self.reader.start()
        self.pid = self._wait_for_pid()
        self.memory = ProcessMemory()
        self.memory.attach(self.pid)
        self.engine = ScanEngine(self.memory)

    def tearDown(self):
        try:
            self.memory.close()
        finally:
            if self.proc.poll() is None:
                try:
                    self.proc.stdin.write("q\n")
                    self.proc.stdin.flush()
                    self.proc.wait(timeout=2)
                except (OSError, subprocess.TimeoutExpired):
                    self.proc.kill()
                    self.proc.wait(timeout=2)
            for stream in (self.proc.stdin, self.proc.stdout):
                try:
                    if stream is not None:
                        stream.close()
                except OSError:
                    pass

    # -- helpers -----------------------------------------------------------

    def _read_output(self):
        assert self.proc.stdout is not None
        for line in self.proc.stdout:
            with self.lock:
                self.lines.append(line.rstrip("\r\n"))

    def _wait_for_pid(self) -> int:
        deadline = time.time() + 10
        while time.time() < deadline:
            with self.lock:
                for line in self.lines:
                    match = re.search(r"\(pid (\d+)\)", line)
                    if match:
                        return int(match.group(1))
            time.sleep(0.05)
        raise AssertionError("DummyTarget did not print its pid")

    def send(self, command: str) -> None:
        assert self.proc.stdin is not None
        self.proc.stdin.write(command + "\n")
        self.proc.stdin.flush()

    def wait_for(self, needle: str, timeout: float = 10.0) -> bool:
        deadline = time.time() + timeout
        while time.time() < deadline:
            with self.lock:
                if any(needle in line for line in self.lines):
                    return True
            time.sleep(0.05)
        return False

    # -- tests -------------------------------------------------------------

    def test_int32_scan_filter_write(self):
        results = self.engine.first_scan(ScanType.INT32, ["1000"])
        self.assertGreater(results.count, 0)

        self.send("+")
        self.send("+")
        self.send("+")
        self.assertTrue(self.wait_for("int = 1003"), "target never reached 1003")
        narrowed = self.engine.next_scan(results, "exact", ["1003"])
        self.assertGreaterEqual(narrowed.count, 1)

        target = parse_value(ScanType.INT32, "99999")
        for address in narrowed.addresses:
            self.memory.write(address, target)
        self.send("p")
        self.assertTrue(
            self.wait_for("int = 99999"), "target never reported the written value"
        )
        current = self.memory.read(narrowed.addresses[0], 4)
        self.assertEqual(current, target)

    def test_float_scan_and_write(self):
        results = self.engine.first_scan(ScanType.FLOAT, ["100.5"])
        self.assertGreater(results.count, 0)

        self.send("]")
        self.assertTrue(self.wait_for("float = 102"), "target never reached 102")
        narrowed = self.engine.next_scan(results, "exact", ["102"])
        self.assertGreaterEqual(narrowed.count, 1)

        self.memory.write(
            narrowed.addresses[0], parse_value(ScanType.FLOAT, "1234.5")
        )
        self.send("p")
        self.assertTrue(self.wait_for("float = 1234.5"))

    def test_relative_filter_on_live_process(self):
        results = self.engine.first_scan(ScanType.INT32, ["1000"])
        self.assertGreater(results.count, 0)

        self.send("+")
        self.assertTrue(self.wait_for("int = 1001"), "target never reached 1001")
        increased = self.engine.next_scan(results, "increased")
        self.assertGreaterEqual(increased.count, 1)

        unchanged = self.engine.next_scan(increased, "unchanged")
        self.assertGreaterEqual(unchanged.count, 1)


if __name__ == "__main__":
    unittest.main()
