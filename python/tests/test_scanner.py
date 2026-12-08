"""Scanner tests against an in-memory fake, so they run without a game."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from gamemaster.process import MemRegion  # noqa: E402
from gamemaster.scanner import (  # noqa: E402
    ScanEngine,
    ScanType,
    format_record,
    format_value,
    parse_value,
    split_value_text,
)


class FakeMemory:
    """One writable region backed by a bytearray."""

    def __init__(self, size: int = 1024, base: int = 0x10000000) -> None:
        self.data = bytearray(size)
        self.base = base

    def enumerate_regions(self, include_mapped: bool = False):
        return [MemRegion(self.base, len(self.data), 0x04, 0x20000)]

    def read(self, address: int, size: int) -> bytes | None:
        offset = address - self.base
        if offset < 0 or offset >= len(self.data):
            return None
        return bytes(self.data[offset : offset + size])

    def write(self, address: int, data: bytes) -> bool:
        offset = address - self.base
        if offset < 0 or offset + len(data) > len(self.data):
            return False
        self.data[offset : offset + len(data)] = data
        return True

    def put(self, offset: int, stype: ScanType, value) -> int:
        data = parse_value(stype, value)
        self.data[offset : offset + len(data)] = data
        return self.base + offset


class ScanTests(unittest.TestCase):
    def test_int32_first_scan(self):
        memory = FakeMemory()
        address = memory.put(64, ScanType.INT32, 4200)
        engine = ScanEngine(memory)
        results = engine.first_scan(ScanType.INT32, ["4200"])
        self.assertEqual(list(results.addresses), [address])
        self.assertEqual(format_record(results.stype, results.record_at(0), 1), "4200")

    def test_value_not_present(self):
        engine = ScanEngine(FakeMemory())
        results = engine.first_scan(ScanType.INT32, ["123456"])
        self.assertEqual(results.count, 0)

    def test_array_matches_contiguous_values(self):
        memory = FakeMemory()
        address = memory.put(100, ScanType.INT32, 10)
        memory.put(104, ScanType.INT32, 20)
        memory.put(108, ScanType.INT32, 30)
        engine = ScanEngine(memory)
        results = engine.first_scan(ScanType.INT32, ["10", "20", "30"])
        self.assertEqual(list(results.addresses), [address])
        self.assertEqual(
            format_record(results.stype, results.record_at(0), 3), "10, 20, 30"
        )

    def test_array_does_not_match_with_gaps(self):
        memory = FakeMemory()
        memory.put(100, ScanType.INT32, 10)
        memory.put(108, ScanType.INT32, 20)
        memory.put(116, ScanType.INT32, 30)
        engine = ScanEngine(memory)
        results = engine.first_scan(ScanType.INT32, ["10", "20", "30"])
        self.assertEqual(results.count, 0)

    def test_unaligned_scan(self):
        memory = FakeMemory()
        address = memory.put(65, ScanType.INT32, 777)
        aligned = ScanEngine(memory).first_scan(ScanType.INT32, ["777"])
        self.assertEqual(aligned.count, 0)
        unaligned = ScanEngine(memory).first_scan(
            ScanType.INT32, ["777"], aligned=False
        )
        self.assertEqual(list(unaligned.addresses), [address])

    def test_each_type(self):
        cases = [
            (ScanType.BYTE, 200),
            (ScanType.INT16, -1234),
            (ScanType.INT32, 123456789),
            (ScanType.INT64, 5_000_000_000),
            (ScanType.FLOAT, 100.5),
            (ScanType.DOUBLE, 3.25),
        ]
        for offset, (stype, value) in enumerate(cases):
            with self.subTest(stype=stype):
                memory = FakeMemory()
                address = memory.put(32 + offset * 16, stype, value)
                engine = ScanEngine(memory)
                results = engine.first_scan(stype, [str(value)])
                self.assertEqual(list(results.addresses), [address])
                self.assertEqual(
                    format_record(stype, results.record_at(0), 1),
                    format_value(stype, parse_value(stype, value)),
                )

    def test_float_tolerance(self):
        memory = FakeMemory()
        memory.put(48, ScanType.FLOAT, 100.5)
        engine = ScanEngine(memory)
        results = engine.first_scan(ScanType.FLOAT, ["100.5004"])
        self.assertEqual(results.count, 1)

    def test_max_results_caps_scan(self):
        memory = FakeMemory()
        for index in range(5):
            memory.put(index * 32, ScanType.INT32, 7)
        engine = ScanEngine(memory, max_results=2)
        results = engine.first_scan(ScanType.INT32, ["7"])
        self.assertEqual(results.count, 2)
        self.assertTrue(results.truncated)

    def test_next_exact(self):
        memory = FakeMemory()
        address = memory.put(64, ScanType.INT32, 1000)
        engine = ScanEngine(memory)
        first = engine.first_scan(ScanType.INT32, ["1000"])
        self.assertEqual(first.count, 1)

        memory.put(64, ScanType.INT32, 1003)
        exact = engine.next_scan(first, "exact", ["1003"])
        self.assertEqual(list(exact.addresses), [address])

        missing = engine.next_scan(first, "exact", ["1004"])
        self.assertEqual(missing.count, 0)

    def test_next_relative_filters(self):
        memory = FakeMemory()
        memory.put(64, ScanType.INT32, 1000)
        engine = ScanEngine(memory)
        first = engine.first_scan(ScanType.INT32, ["1000"])

        memory.put(64, ScanType.INT32, 1005)
        self.assertEqual(engine.next_scan(first, "increased").count, 1)
        self.assertEqual(engine.next_scan(first, "decreased").count, 0)
        self.assertEqual(engine.next_scan(first, "changed").count, 1)
        self.assertEqual(engine.next_scan(first, "unchanged").count, 0)

        same = engine.next_scan(first, "unchanged")
        # first.values still holds 1000; memory is 1005 -> unchanged finds nothing
        self.assertEqual(same.count, 0)
        unchanged = engine.next_scan(
            engine.next_scan(first, "exact", ["1005"]), "unchanged"
        )
        self.assertEqual(unchanged.count, 1)

    def test_next_float_tolerance(self):
        memory = FakeMemory()
        memory.put(64, ScanType.FLOAT, 100.5)
        engine = ScanEngine(memory)
        first = engine.first_scan(ScanType.FLOAT, ["100.5"])
        memory.put(64, ScanType.FLOAT, 100.5002)
        # Within epsilon: still "unchanged".
        self.assertEqual(engine.next_scan(first, "unchanged").count, 1)
        self.assertEqual(engine.next_scan(first, "changed").count, 0)
        memory.put(64, ScanType.FLOAT, 100.6)
        self.assertEqual(engine.next_scan(first, "changed").count, 1)

    def test_next_array_exact_needs_every_element(self):
        memory = FakeMemory()
        memory.put(100, ScanType.INT32, 10)
        memory.put(104, ScanType.INT32, 20)
        memory.put(108, ScanType.INT32, 30)
        engine = ScanEngine(memory)
        first = engine.first_scan(ScanType.INT32, ["10", "20", "30"])

        memory.put(100, ScanType.INT32, 11)
        memory.put(104, ScanType.INT32, 21)
        memory.put(108, ScanType.INT32, 31)
        self.assertEqual(
            engine.next_scan(first, "exact", ["11", "21", "31"]).count, 1
        )
        self.assertEqual(
            engine.next_scan(first, "exact", ["11", "21", "32"]).count, 0
        )

    def test_next_scan_wrong_target_count(self):
        memory = FakeMemory()
        memory.put(100, ScanType.INT32, 10)
        memory.put(104, ScanType.INT32, 20)
        engine = ScanEngine(memory)
        first = engine.first_scan(ScanType.INT32, ["10", "20"])
        with self.assertRaises(ValueError):
            engine.next_scan(first, "exact", ["10"])

    def test_cancel_scan(self):
        memory = FakeMemory(size=1024 * 1024)
        engine = ScanEngine(memory)
        engine.progress = lambda done, total: setattr(engine, "cancel", True)
        results = engine.first_scan(ScanType.INT32, ["0"])
        self.assertEqual(results.count, 0)


class ValueTests(unittest.TestCase):
    def test_parse_and_format_roundtrip(self):
        for stype, value in [
            (ScanType.BYTE, "255"),
            (ScanType.INT16, "-12"),
            (ScanType.INT32, "0x1F"),
            (ScanType.INT64, "9000000000"),
            (ScanType.FLOAT, "12.5"),
            (ScanType.DOUBLE, "0.125"),
        ]:
            with self.subTest(stype=stype):
                raw = parse_value(stype, value)
                self.assertEqual(len(raw), stype.size)
                formatted = format_value(stype, raw)
                self.assertEqual(parse_value(stype, formatted), raw)

    def test_out_of_range(self):
        with self.assertRaises(ValueError):
            parse_value(ScanType.BYTE, "256")
        with self.assertRaises(ValueError):
            parse_value(ScanType.INT16, "40000")
        with self.assertRaises(ValueError):
            parse_value(ScanType.INT32, "1.5")

    def test_split_value_text(self):
        self.assertEqual(split_value_text("10, 20,30"), ["10", "20", "30"])
        self.assertEqual(split_value_text(" 42 "), ["42"])
        self.assertEqual(split_value_text(""), [])

    def test_unknown_type(self):
        with self.assertRaises(ValueError):
            ScanType.parse("quadruple")


if __name__ == "__main__":
    unittest.main()
