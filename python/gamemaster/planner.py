"""Turns a player's description of what they see into a memory-scan plan.

The model is only ever asked for *read* plans: value types, value lists and
filter choices. It never sees or returns addresses, and nothing it says is
written to the target process, so a bad answer can waste a scan but cannot
corrupt a game.
"""

from __future__ import annotations

import json
from dataclasses import dataclass, field

from .ai import AIError, DeepSeekClient
from .scanner import ScanFilter, ScanType, parse_value

MAX_ATTEMPTS = 3
MAX_VALUES = 32


class PlanError(ValueError):
    pass


@dataclass
class ScanAttempt:
    mode: str
    stype: ScanType
    values: list[str]
    why: str = ""

    def describe(self) -> str:
        mode = "array" if self.mode == "array" else "single"
        values = ", ".join(self.values)
        text = f"{mode} {self.stype.value} [{values}]"
        if self.why:
            text += f" - {self.why}"
        return text


@dataclass
class ScanPlan:
    summary: str
    attempts: list[ScanAttempt]
    assumptions: list[str] = field(default_factory=list)
    next_step_hint: str = ""
    raw: dict = field(default_factory=dict)

    def describe(self) -> str:
        lines = [self.summary or "Scan plan"]
        for index, attempt in enumerate(self.attempts, 1):
            lines.append(f"  {index}. {attempt.describe()}")
        for assumption in self.assumptions:
            lines.append(f"  assumption: {assumption}")
        if self.next_step_hint:
            lines.append(f"  next: {self.next_step_hint}")
        return "\n".join(lines)


@dataclass
class FilterDecision:
    filter: ScanFilter
    values: list[str] | None
    reason: str = ""

    def describe(self) -> str:
        if self.filter is ScanFilter.EXACT:
            text = f"exact = {', '.join(self.values or [])}"
        else:
            text = self.filter.value
        return text + (f" ({self.reason})" if self.reason else "")


SYSTEM_PROMPT = """\
You plan scans for a Windows memory scanner (like Cheat Engine). The scanner
reads a running game's writable memory and finds addresses that hold values the
player can see. Supported value types: byte, int16, int32, int64, float, double.

Turn the player's description into at most three scan attempts, best first.

Rules:
- If several described values look like one record (health and max health, ammo
  and max ammo, gold plus nearby stats), prefer ONE contiguous "array" attempt
  listing them in the order the player described them, because games store such
  fields next to each other.
- Otherwise propose "single" attempts, one per described value.
- int32 suits most counters. Use float only when the player sees a decimal.
  Use int64 for very large numbers, and byte/int16 only for small bounded
  values (level, lives) when the description implies them.
- Never invent numbers the player did not give, and never propose addresses,
  pointers, writes or code changes.
- Keep assumptions short and factual: say which type or order you guessed.

Return only JSON with this shape:
{
  "summary": "one sentence",
  "assumptions": ["short note", "..."],
  "attempts": [
    {"mode": "array" or "single",
     "type": "byte"|"int16"|"int32"|"int64"|"float"|"double",
     "values": [number, ...],
     "why": "short reason"}
  ],
  "next_step_hint": "what to do after the first scan"
}
"""

NEXT_SYSTEM_PROMPT = """\
You choose the next filtering pass for a Windows memory scan.

The player has a list of candidate addresses that all held the values from the
first scan. They now describe how the game's display changed. Pick exactly one
filter:
- "exact": the player gives the new number, read on screen.
- "increased" / "decreased": the number moved up or down but is unreadable.
- "changed" / "unchanged": only whether it moved is known.

For "exact" you must return every value of the tracked record in "values"
(one number for a single value, all elements for an array scan).
For the relative filters "values" must be null or absent.

Return only JSON:
{"filter": "exact"|"increased"|"decreased"|"changed"|"unchanged",
 "values": [number, ...] or null,
 "reason": "one short sentence"}
"""


def _coerce_number(stype: ScanType, raw) -> str:
    if isinstance(raw, bool):
        raise PlanError("values must be numbers, not booleans")
    if isinstance(raw, (int, float)):
        if stype.is_float:
            text = repr(float(raw))
        else:
            number = float(raw)
            if not number.is_integer():
                raise PlanError(f"{raw!r} is not an integer for {stype.value}")
            text = str(int(number))
    elif isinstance(raw, str):
        text = raw.strip().replace(",", "").replace("_", "")
        if not text:
            raise PlanError("empty value")
    else:
        raise PlanError(f"unsupported value {raw!r}")
    try:
        parse_value(stype, text)
    except ValueError as exc:
        raise PlanError(str(exc)) from None
    return text


def _as_text(value, name: str) -> str:
    if value is None:
        return ""
    if not isinstance(value, str):
        raise PlanError(f'"{name}" must be a string')
    return value.strip()


def _as_text_list(value, name: str) -> list[str]:
    if value is None:
        return []
    if not isinstance(value, list):
        raise PlanError(f'"{name}" must be a list of strings')
    return [str(item).strip() for item in value if str(item).strip()]


class Planner:
    def __init__(self, client: DeepSeekClient) -> None:
        self.client = client

    # -- scan plan ---------------------------------------------------------

    def plan_scan(self, description: str, process_name: str | None = None) -> ScanPlan:
        description = (description or "").strip()
        if not description:
            raise PlanError(
                "Describe what you see in the game, e.g. "
                "\"gold 4200, ammo 30 out of 120, health 75/100\"."
            )

        user = f"Process: {process_name or 'unknown process'}\n"
        user += f"Player description:\n{description}"

        data = self.client.chat_json(SYSTEM_PROMPT, user, max_tokens=900)
        try:
            return self._parse_plan(data)
        except PlanError as exc:
            repaired = self._repair(user, data, str(exc))
            return self._parse_plan(repaired)

    def _parse_plan(self, data: dict) -> ScanPlan:
        summary = _as_text(data.get("summary"), "summary")
        assumptions = _as_text_list(data.get("assumptions"), "assumptions")
        hint = _as_text(data.get("next_step_hint"), "next_step_hint")
        raw_attempts = data.get("attempts")
        if not isinstance(raw_attempts, list) or not raw_attempts:
            raise PlanError(
                "the plan contains no attempts - describe the numbers you can see"
            )
        if len(raw_attempts) > MAX_ATTEMPTS:
            raise PlanError(f"more than {MAX_ATTEMPTS} attempts")

        attempts: list[ScanAttempt] = []
        for index, item in enumerate(raw_attempts, 1):
            if not isinstance(item, dict):
                raise PlanError(f"attempt {index} is not an object")
            raw_type = item.get("type")
            try:
                stype = ScanType.parse(str(raw_type))
            except ValueError as exc:
                raise PlanError(f"attempt {index}: {exc}") from None

            raw_values = item.get("values")
            if not isinstance(raw_values, list) or not raw_values:
                raise PlanError(f"attempt {index} has no values")
            if len(raw_values) > MAX_VALUES:
                raise PlanError(
                    f"attempt {index} lists {len(raw_values)} values; "
                    f"the limit is {MAX_VALUES}"
                )
            values = [_coerce_number(stype, value) for value in raw_values]

            mode = str(item.get("mode") or "").strip().lower()
            if not mode:
                mode = "array" if len(values) > 1 else "single"
            if mode not in ("array", "single"):
                raise PlanError(f'attempt {index}: mode must be "array" or "single"')
            if mode == "array" and len(values) < 2:
                raise PlanError(f"attempt {index}: an array needs at least two values")
            if mode == "single" and len(values) != 1:
                raise PlanError(f"attempt {index}: a single scan takes exactly one value")

            why = _as_text(item.get("why"), "why")
            attempts.append(ScanAttempt(mode, stype, values, why))

        return ScanPlan(
            summary=summary,
            attempts=attempts,
            assumptions=assumptions,
            next_step_hint=hint,
            raw=data,
        )

    # -- next filter -------------------------------------------------------

    def plan_next(
        self,
        description: str,
        stype: ScanType,
        hit_count: int,
        array_length: int = 1,
    ) -> FilterDecision:
        description = (description or "").strip()
        if not description:
            raise PlanError(
                "Describe how the value changed, e.g. \"spent 50 gold, now 4150\" "
                "or \"took damage\"."
            )

        user = (
            f"Tracked type: {stype.value}\n"
            f"Values per record: {array_length}\n"
            f"Candidate addresses left: {hit_count}\n"
            f"Player description of the change:\n{description}"
        )
        data = self.client.chat_json(NEXT_SYSTEM_PROMPT, user, max_tokens=400)
        try:
            return self._parse_decision(data, stype, array_length)
        except PlanError as exc:
            repaired = self._repair(user, data, str(exc), system=NEXT_SYSTEM_PROMPT)
            return self._parse_decision(repaired, stype, array_length)

    def _parse_decision(
        self, data: dict, stype: ScanType, array_length: int
    ) -> FilterDecision:
        raw_filter = data.get("filter")
        try:
            chosen = ScanFilter.parse(str(raw_filter))
        except ValueError as exc:
            raise PlanError(f"invalid filter: {exc}") from None
        reason = _as_text(data.get("reason"), "reason")

        if chosen is ScanFilter.EXACT:
            raw_values = data.get("values")
            if raw_values is None and data.get("value") is not None:
                raw_values = [data.get("value")]
            if not isinstance(raw_values, list) or not raw_values:
                raise PlanError("an exact filter needs the new value(s)")
            values = [_coerce_number(stype, value) for value in raw_values]
            if len(values) != array_length:
                raise PlanError(
                    f"this scan tracks {array_length} value(s) per record, "
                    f"but {len(values)} were returned"
                )
            return FilterDecision(chosen, values, reason)

        if data.get("values") not in (None, []):
            raise PlanError("relative filters must not return values")
        return FilterDecision(chosen, None, reason)

    # -- repair ------------------------------------------------------------

    def _repair(
        self, user: str, previous: dict, error: str, system: str = SYSTEM_PROMPT
    ) -> dict:
        repair = (
            user
            + "\n\nYour previous answer was invalid: "
            + error
            + "\nPrevious JSON:\n"
            + json.dumps(previous, ensure_ascii=False)[:2000]
            + "\nReturn corrected JSON only, following the schema exactly."
        )
        try:
            return self.client.chat_json(system, repair, max_tokens=900)
        except AIError:
            raise
        except PlanError:
            raise
