"""Saved-address persistence: round trip, isolation, corruption tolerance."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from gamemaster.saves import SaveStore, SavedEntry  # noqa: E402


class SaveTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.store = SaveStore(Path(self.temp.name))

    def test_round_trip(self):
        entries = [
            SavedEntry(0x1000, "int32", "4200", False, "gold"),
            SavedEntry(0x2000, "float", "100.5", True, ""),
        ]
        path = self.store.save("game.exe", entries)
        self.assertIsNotNone(path)
        loaded = self.store.load("game.exe")
        self.assertEqual(len(loaded), 2)
        self.assertEqual(loaded[0].address, 0x1000)
        self.assertEqual(loaded[0].text, "4200")
        self.assertEqual(loaded[0].label, "gold")
        self.assertTrue(loaded[1].frozen)
        self.assertEqual(loaded[1].scan_type.value, "float")

    def test_per_process_isolation(self):
        self.store.save("one.exe", [SavedEntry(1, "int32", "1")])
        self.store.save("two.exe", [SavedEntry(2, "int32", "2")])
        self.assertEqual(self.store.load("one.exe")[0].address, 1)
        self.assertEqual(self.store.load("two.exe")[0].address, 2)

    def test_missing_file_is_empty(self):
        self.assertEqual(self.store.load("nothing.exe"), [])

    def test_corrupt_file_is_empty(self):
        path = self.store.path_for("broken.exe")
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("{broken", encoding="utf-8")
        self.assertEqual(self.store.load("broken.exe"), [])

    def test_bad_entry_is_skipped(self):
        path = self.store.path_for("mixed.exe")
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(
            json.dumps(
                {
                    "format": "gamemaster-python-saves",
                    "version": 1,
                    "process": "mixed.exe",
                    "entries": [
                        {"address": 5, "type": "int32", "value": "7"},
                        {"address": 6, "type": "nonsense", "value": "1"},
                        {"address": 7, "type": "byte", "value": "999"},
                    ],
                }
            ),
            encoding="utf-8",
        )
        loaded = self.store.load("mixed.exe")
        self.assertEqual(len(loaded), 1)
        self.assertEqual(loaded[0].address, 5)

    def test_save_leaves_no_temp_files(self):
        self.store.save("clean.exe", [SavedEntry(9, "int32", "9")])
        leftovers = [p for p in Path(self.temp.name).iterdir() if p.suffix == ".tmp"]
        self.assertEqual(leftovers, [])

    def test_safe_name(self):
        path = self.store.path_for("My Game!!.exe")
        self.assertEqual(path.name, "My_Game.json")


if __name__ == "__main__":
    unittest.main()
