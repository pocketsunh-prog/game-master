"""Planner tests: validation, repair and prompt content, with a fake client."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from gamemaster.planner import Planner, PlanError  # noqa: E402
from gamemaster.scanner import ScanFilter, ScanType  # noqa: E402


class FakeClient:
    def __init__(self, replies) -> None:
        self.replies = list(replies)
        self.calls = []

    def chat_json(self, system, user, max_tokens=900, temperature=None):
        self.calls.append({"system": system, "user": user})
        if not self.replies:
            raise AssertionError("FakeClient ran out of replies")
        reply = self.replies.pop(0)
        if isinstance(reply, Exception):
            raise reply
        return reply


def good_plan():
    return {
        "summary": "Scan the player record as one array.",
        "assumptions": ["int32 fields", "description order is memory order"],
        "attempts": [
            {
                "mode": "array",
                "type": "int32",
                "values": [75, 100, 30, 120, 4200],
                "why": "health/max, ammo/max, gold sit together",
            }
        ],
        "next_step_hint": "spend gold, then filter",
    }


class PlanTests(unittest.TestCase):
    def test_parses_plan(self):
        client = FakeClient([good_plan()])
        plan = Planner(client).plan_scan(
            "health 75/100, ammo 30/120, gold 4200", "game.exe"
        )
        self.assertEqual(len(plan.attempts), 1)
        attempt = plan.attempts[0]
        self.assertEqual(attempt.mode, "array")
        self.assertEqual(attempt.stype, ScanType.INT32)
        self.assertEqual(attempt.values, ["75", "100", "30", "120", "4200"])
        self.assertIn("game.exe", client.calls[0]["user"])
        self.assertIn("gold 4200", client.calls[0]["user"])

    def test_repairs_invalid_type(self):
        bad = good_plan()
        bad["attempts"][0]["type"] = "quadruple"
        client = FakeClient([bad, good_plan()])
        plan = Planner(client).plan_scan("gold 4200")
        self.assertEqual(len(client.calls), 2)
        self.assertIn("invalid", client.calls[1]["user"].lower())
        self.assertEqual(plan.attempts[0].stype, ScanType.INT32)

    def test_repair_failure_raises(self):
        bad = good_plan()
        bad["attempts"][0]["values"] = []
        client = FakeClient([bad, bad])
        with self.assertRaises(PlanError):
            Planner(client).plan_scan("gold 4200")

    def test_rejects_array_of_one(self):
        bad = good_plan()
        bad["attempts"][0]["mode"] = "array"
        bad["attempts"][0]["values"] = [4200]
        client = FakeClient([bad, bad])
        with self.assertRaises(PlanError):
            Planner(client).plan_scan("gold 4200")

    def test_empty_description_does_not_call_model(self):
        client = FakeClient([])
        with self.assertRaises(PlanError):
            Planner(client).plan_scan("   ")
        self.assertEqual(client.calls, [])

    def test_float_values_are_kept(self):
        reply = good_plan()
        reply["attempts"] = [
            {"mode": "single", "type": "float", "values": [100.5], "why": "decimal"}
        ]
        plan = Planner(FakeClient([reply])).plan_scan("stamina 100.5")
        self.assertEqual(plan.attempts[0].stype, ScanType.FLOAT)
        self.assertEqual(plan.attempts[0].values, ["100.5"])

    def test_out_of_range_value_is_repaired(self):
        bad = good_plan()
        bad["attempts"][0]["type"] = "byte"
        bad["attempts"][0]["values"] = [4200]
        client = FakeClient([bad, good_plan()])
        plan = Planner(client).plan_scan("gold 4200")
        self.assertEqual(plan.attempts[0].stype, ScanType.INT32)

    def test_rejects_too_many_attempts(self):
        reply = good_plan()
        reply["attempts"] = [
            {"mode": "single", "type": "int32", "values": [1], "why": ""},
            {"mode": "single", "type": "int32", "values": [2], "why": ""},
            {"mode": "single", "type": "int32", "values": [3], "why": ""},
            {"mode": "single", "type": "int32", "values": [4], "why": ""},
        ]
        with self.assertRaises(PlanError):
            Planner(FakeClient([reply, reply])).plan_scan("gold 4200")


class NextFilterTests(unittest.TestCase):
    def decision(self, reply, hit_count=12, array_length=1):
        return Planner(FakeClient([reply])).plan_next(
            "spent 50 gold, now 4150",
            ScanType.INT32,
            hit_count,
            array_length,
        )

    def test_exact_single(self):
        decision = self.decision(
            {"filter": "exact", "values": [4150], "reason": "player read it"}
        )
        self.assertEqual(decision.filter, ScanFilter.EXACT)
        self.assertEqual(decision.values, ["4150"])

    def test_exact_accepts_singular_value(self):
        decision = self.decision({"filter": "exact", "value": 4150})
        self.assertEqual(decision.values, ["4150"])

    def test_exact_array_needs_all_values(self):
        with self.assertRaises(PlanError):
            Planner(
                FakeClient(
                    [
                        {"filter": "exact", "values": [4150]},
                        {"filter": "exact", "values": [4150]},
                    ]
                )
            ).plan_next("spent 50", ScanType.INT32, 5, array_length=2)

    def test_relative_filter(self):
        decision = self.decision(
            {"filter": "decreased", "values": None, "reason": "lost health"}
        )
        self.assertEqual(decision.filter, ScanFilter.DECREASED)
        self.assertIsNone(decision.values)

    def test_relative_filter_rejects_values(self):
        with self.assertRaises(PlanError):
            Planner(
                FakeClient(
                    [
                        {"filter": "changed", "values": [1]},
                        {"filter": "changed", "values": [1]},
                    ]
                )
            ).plan_next("took damage", ScanType.INT32, 5)

    def test_unknown_filter(self):
        with self.assertRaises(PlanError):
            Planner(
                FakeClient([{"filter": "sideways"}, {"filter": "sideways"}])
            ).plan_next("took damage", ScanType.INT32, 5)


if __name__ == "__main__":
    unittest.main()
