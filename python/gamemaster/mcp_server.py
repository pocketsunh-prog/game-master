"""Model Context Protocol (MCP) server for Game Master.

Exposes the memory scanner, screen capture, screenshot analysis and the
DeepSeek scan planner as MCP tools over stdio (newline-delimited JSON-RPC 2.0):
an AI client can look at the game, scan its memory and modify values --
for example, set a player's abilities to their maximum.

Run it with ``python -m gamemaster.mcp_server`` or ``python python/mcp_server.py``.
"""

from __future__ import annotations

import argparse
import base64
import contextlib
import json
import sys
import traceback
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable

from . import __version__
from .ai import AIError, DeepSeekClient
from .config import ConfigError, load_config, require_api_key
from .ocr import OcrError, ocr_image
from .planner import PlanError, Planner
from .process import ProcessError, find_processes, list_processes
from .scanner import (
    ScanFilter,
    ScanResults,
    ScanType,
    format_record,
    format_value,
    parse_value,
)
from .screenshot import Capture, ScreenCaptureError, capture
from .session import Session, resolve_process
from .vision import VisionClient

SERVER_NAME = "gamemaster"
DEFAULT_PROTOCOL_VERSION = "2025-06-18"
SUPPORTED_PROTOCOL_VERSIONS = {
    "2024-11-05",
    "2025-03-26",
    "2025-06-18",
    "2025-11-25",
}

SERVER_INSTRUCTIONS = """\
Game Master reads and edits the memory of a running Windows process (game or
emulator) and can capture the screen. Typical flow: list_processes ->
attach_process -> capture_screen (see the game) / analyze_screen (AI or OCR
reading) -> first_scan -> next_scan -> nearby -> write_value or apply_edits.
The DeepSeek planner is available as ai_plan / ai_scan / ai_next.

Writes (write_value, apply_edits, write_saved, freeze_saved) change the running
game. Confirm with the user before making destructive edits; use apply_edits
with dry_run=true first when changing more than one address.
"""

DEFAULT_VISION_QUESTION = (
    "Analyze this game screenshot: what is shown, which numeric values and "
    "stats can you read, and which values could be scanned and modified "
    "with a memory scanner? List concrete numbers and suggested scan types."
)

MAX_SCREENSHOT_BYTES = 32 * 1024 * 1024


class ToolError(RuntimeError):
    pass


@dataclass
class ToolResponse:
    text: str
    structured: dict | None = None
    images: list[bytes] = field(default_factory=list)
    is_error: bool = False

    def to_mcp(self) -> dict:
        content: list[dict] = [{"type": "text", "text": self.text}]
        for image in self.images:
            content.append(
                {
                    "type": "image",
                    "data": base64.b64encode(image).decode("ascii"),
                    "mimeType": "image/png",
                }
            )
        result: dict = {"content": content, "isError": self.is_error}
        if self.structured is not None:
            result["structuredContent"] = self.structured
        return result


def _value_text(value: Any, name: str = "value") -> str:
    if isinstance(value, bool) or value is None:
        raise ToolError(f"{name} must be a number or a string")
    if isinstance(value, (int, float)):
        return repr(value) if isinstance(value, float) else str(value)
    if isinstance(value, str):
        text = value.strip()
        if not text:
            raise ToolError(f"{name} must not be empty")
        return text
    raise ToolError(f"{name} must be a number or a string")


def _as_int(value: Any, name: str, default: int | None = None) -> int:
    if value is None:
        if default is None:
            raise ToolError(f"{name} is required")
        return default
    if isinstance(value, bool):
        raise ToolError(f"{name} must be an integer")
    try:
        return int(value)
    except (TypeError, ValueError):
        raise ToolError(f"{name} must be an integer") from None


def _parse_address(value: Any) -> int:
    if isinstance(value, int) and not isinstance(value, bool):
        address = value
    else:
        text = str(value).strip()
        try:
            address = int(text, 0)
        except ValueError:
            raise ToolError(
                f"{value!r} is not a valid address (use 0x... or decimal)"
            ) from None
    if address <= 0:
        raise ToolError("address must be positive")
    return address


def _limit(args: dict, default: int = 20, maximum: int = 1000) -> int:
    limit = _as_int(args.get("limit"), "limit", default)
    if limit < 1 or limit > maximum:
        raise ToolError(f"limit must be between 1 and {maximum}")
    return limit


def _rows(results: ScanResults, limit: int, offset: int = 0) -> list[dict]:
    rows: list[dict] = []
    start = max(0, offset)
    end = min(results.count, start + limit)
    for index in range(start, end):
        rows.append(
            {
                "row": index + 1,
                "address": f"0x{results.addresses[index]:016X}",
                "address_int": results.addresses[index],
                "value": format_record(
                    results.stype, results.record_at(index), results.array_length
                ),
            }
        )
    return rows


def _results_text(results: ScanResults, limit: int, header: str = "") -> str:
    lines: list[str] = []
    if header:
        lines.append(header)
    capped = " [capped]" if results.truncated else ""
    lines.append(f"Found: {results.count}{capped} (type {results.stype.value})")
    if results.count == 0:
        lines.append(
            "No addresses matched - try another value, an array, or a relative filter."
        )
        return "\n".join(lines)
    lines.append("  row   address             value")
    width = len(str(results.count))
    for row in _rows(results, limit):
        lines.append(
            f"  {row['row']:>{width}}   0x{int(row['address'], 16):016X}  {row['value']}"
        )
    if results.count > limit:
        lines.append(
            f"  ... {results.count - limit} more (use get_results with offset/limit)"
        )
    return "\n".join(lines)


def _results_structured(results: ScanResults, limit: int) -> dict:
    return {
        "type": results.stype.value,
        "array_length": results.array_length,
        "count": results.count,
        "truncated": results.truncated,
        "rows": _rows(results, limit),
    }


def _plan_structured(plan) -> dict:
    return {
        "summary": plan.summary,
        "assumptions": list(plan.assumptions),
        "attempts": [
            {
                "mode": attempt.mode,
                "type": attempt.stype.value,
                "values": list(attempt.values),
                "why": attempt.why,
            }
            for attempt in plan.attempts
        ],
        "next_step_hint": plan.next_step_hint,
    }


PROMPTS = [
    {
        "name": "maximize-game-stats",
        "title": "Maximize game stats from a screenshot",
        "description": (
            "Guided workflow: capture the game screen, read the visible stats, "
            "find them in memory and raise them (for example all player "
            "abilities to max) after confirming the target with the user."
        ),
        "arguments": [
            {
                "name": "goal",
                "description": "What to maximize, e.g. 'all player abilities to 99'",
                "required": False,
            }
        ],
    }
]

PROMPT_TEMPLATE = """\
You are driving the Game Master MCP server to inspect and modify a running game
from its screen.

Goal: {goal}

Workflow:
1. Call session_status. If nothing is attached, call list_processes to find the
   game or emulator process (for example by its window title) and call
   attach_process with that pid.
2. Call capture_screen (window="auto" captures the attached process's window).
   Look at the returned image yourself. If you need a second reading, call
   analyze_screen; ocr_screen returns the on-screen text and positions.
3. From the screenshot, list the stats and the numbers you can actually read.
   Never invent numbers. ai_plan can turn a natural-language description into
   scan values and types.
4. Use first_scan with the most distinctive number (or an array of adjacent
   stats from one screen), then change something in the game and use next_scan
   or ai_next. Use nearby to inspect related fields around a hit: an ability
   block often looks like several small byte values (0-99) in a row.
5. Confirm with the user which addresses/fields to edit and what the maximum is
   for this game (often 99 for byte abilities, 99999 for counters). Do not
   write anything until the target fields and values are confirmed.
6. Use write_value for a single address, or apply_edits (try dry_run=true
   first) for several. freeze_saved keeps a value from being reset.
7. Call capture_screen again to verify the change on screen and report exactly
   which addresses and old -> new values were changed.

Safety: writes change the running game. Only edit processes the user owns
(single-player games and emulators). Prefer dry_run on bulk edits.
"""


class GameMasterMcpServer:
    def __init__(self, config_path: str | None = None) -> None:
        self.config_path = config_path
        self.session = Session()
        self.tool_specs: list[dict] = []
        self.handlers: dict[str, Callable[[dict], ToolResponse]] = {}
        self._build_tools()

    # ------------------------------------------------------------------
    # Tool registry
    # ------------------------------------------------------------------

    def _read_only(self, title: str) -> dict:
        return {
            "title": title,
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": True,
            "openWorldHint": False,
        }

    def _writes(self, title: str) -> dict:
        return {
            "title": title,
            "readOnlyHint": False,
            "destructiveHint": True,
            "idempotentHint": False,
            "openWorldHint": False,
        }

    def _add_tool(
        self,
        name: str,
        title: str,
        description: str,
        properties: dict,
        required: list[str],
        handler: Callable[[dict], ToolResponse],
        annotations: dict,
    ) -> None:
        self.tool_specs.append(
            {
                "name": name,
                "title": title,
                "description": description,
                "inputSchema": {
                    "type": "object",
                    "properties": properties,
                    "required": required,
                    "additionalProperties": False,
                },
                "annotations": annotations,
            }
        )
        self.handlers[name] = handler

    def _build_tools(self) -> None:
        string = {"type": "string"}
        integer = {"type": "integer"}
        boolean = {"type": "boolean"}
        number_or_string = {"type": ["number", "string"]}
        scan_type_enum = {
            "type": "string",
            "enum": [t.value for t in ScanType],
            "description": "Memory value type.",
        }
        filter_enum = {
            "type": "string",
            "enum": [f.value for f in ScanFilter],
            "description": "Next-scan comparison.",
        }

        # -- process / session -----------------------------------------
        self._add_tool(
            "list_processes",
            "List processes",
            "List running Windows processes (windowed applications first, "
            "largest first). Use query to filter by pid, name or window title.",
            {
                "include_services": {
                    **boolean,
                    "description": "Include session-0 service/system processes (default false).",
                },
                "query": {**string, "description": "Optional pid, exe name or title substring."},
                "limit": {**integer, "description": "Maximum processes to return (default 40)."},
            },
            [],
            self._tool_list_processes,
            self._read_only("List processes"),
        )
        self._add_tool(
            "session_status",
            "Session status",
            "Show whether a process is attached, its name/pid, the current scan "
            "type, the number of scan results and saved addresses.",
            {},
            [],
            self._tool_session_status,
            self._read_only("Session status"),
        )
        self._add_tool(
            "attach_process",
            "Attach to a process",
            "Attach to a game/emulator process by pid, executable name or window "
            "title substring. Restores previously saved addresses for that process.",
            {
                "process": {**string, "description": "Pid, exe name or window title substring."},
                "type": {
                    **scan_type_enum,
                    "description": "Optional default value type for scans.",
                },
            },
            ["process"],
            self._tool_attach_process,
            self._writes("Attach to process"),
        )
        self._add_tool(
            "detach_process",
            "Detach",
            "Save and detach from the current process.",
            {},
            [],
            self._tool_detach_process,
            self._writes("Detach from process"),
        )
        self._add_tool(
            "set_type",
            "Set value type",
            "Set the default value type used by scans (byte, int16, int32, "
            "int64, float, double).",
            {"type": {**scan_type_enum, "description": "New default type."}},
            ["type"],
            self._tool_set_type,
            self._read_only("Set value type"),
        )

        # -- scanning ---------------------------------------------------
        self._add_tool(
            "first_scan",
            "First scan",
            "Search the attached process's writable memory for a value. Pass "
            "several comma-separated values (e.g. '75,100,30,120,4200') to scan "
            "for a contiguous array. Results replace the previous list and rows "
            "are 1-based for write_value/nearby/save_address.",
            {
                "value": {
                    **number_or_string,
                    "description": "Value to find, or comma-separated array values.",
                },
                "type": {**scan_type_enum, "description": "Value type (default: current type)."},
                "aligned": {
                    **boolean,
                    "description": "Fast 4-byte aligned scan (default true). False scans every byte.",
                },
                "include_mapped": {
                    **boolean,
                    "description": "Also scan file-backed mapped memory (default false).",
                },
                "limit": {**integer, "description": "Rows to return (default 20)."},
            },
            ["value"],
            self._tool_first_scan,
            self._writes("First scan"),
        )
        self._add_tool(
            "next_scan",
            "Next scan",
            "Filter the current results. exact needs the new value (all elements "
            "for an array scan); increased/decreased/changed/unchanged compare "
            "with the previous scan.",
            {
                "filter": filter_enum,
                "value": {
                    **number_or_string,
                    "description": "New value(s) for filter=exact; omit for relative filters.",
                },
                "limit": {**integer, "description": "Rows to return (default 20)."},
            },
            ["filter"],
            self._tool_next_scan,
            self._writes("Next scan"),
        )
        self._add_tool(
            "get_results",
            "Get scan results",
            "List current scan results, optionally re-reading each address's "
            "live value from the process.",
            {
                "offset": {**integer, "description": "0-based offset into results (default 0)."},
                "limit": {**integer, "description": "Rows to return (default 50)."},
                "live": {
                    **boolean,
                    "description": "Read current memory for each row (default true).",
                },
            },
            [],
            self._tool_get_results,
            self._read_only("Get scan results"),
        )

        # -- writing ----------------------------------------------------
        self._add_tool(
            "write_value",
            "Write a value",
            "Write a value to a scan result row (1-based) or to an explicit "
            "address with a type. The address is bookmarked afterwards.",
            {
                "row": {
                    **integer,
                    "description": "1-based row from the current scan results.",
                },
                "address": {
                    **number_or_string,
                    "description": "Explicit address ('0x...' or decimal) instead of row.",
                },
                "type": {
                    **scan_type_enum,
                    "description": "Type for an explicit address (default: result/session type).",
                },
                "value": {**number_or_string, "description": "New value to write."},
                "label": {**string, "description": "Optional label for the bookmark."},
            },
            ["value"],
            self._tool_write_value,
            self._writes("Write memory value"),
        )
        self._add_tool(
            "apply_edits",
            "Apply several edits",
            "Write a list of edits in one call, e.g. set all ability addresses "
            "to 99. Each edit: {row, value} or {address, type, value} (optional "
            "label). Use dry_run=true to preview old values without writing. "
            "Confirm with the user before applying.",
            {
                "edits": {
                    "type": "array",
                    "description": "Edits to apply.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "row": {**integer, "description": "1-based result row."},
                            "address": {
                                **number_or_string,
                                "description": "Explicit address.",
                            },
                            "type": scan_type_enum,
                            "value": number_or_string,
                            "label": string,
                        },
                        "required": ["value"],
                    },
                },
                "dry_run": {
                    **boolean,
                    "description": "Only report target addresses and current values (default false).",
                },
            },
            ["edits"],
            self._tool_apply_edits,
            self._writes("Apply edits"),
        )
        self._add_tool(
            "save_address",
            "Bookmark a scan result",
            "Save a scan result row (1-based) to the per-process saved-address "
            "table without writing to the process.",
            {
                "row": {"type": "integer", "description": "1-based scan result row."},
                "label": {**string, "description": "Optional label."},
            },
            ["row"],
            self._tool_save_address,
            self._read_only("Bookmark a scan result"),
        )
        self._add_tool(
            "list_saved",
            "List saved addresses",
            "List the saved-address table for the attached process, with live values.",
            {"live": {**boolean, "description": "Read live values (default true)."}},
            [],
            self._tool_list_saved,
            self._read_only("List saved addresses"),
        )
        self._add_tool(
            "write_saved",
            "Write a saved address",
            "Write a new value to a saved address row (1-based).",
            {
                "row": {"type": "integer", "description": "1-based saved address row."},
                "value": {**number_or_string, "description": "New value."},
            },
            ["row", "value"],
            self._tool_write_saved,
            self._writes("Write saved address"),
        )
        self._add_tool(
            "freeze_saved",
            "Freeze / unfreeze a saved address",
            "Freeze a saved address so it is rewritten about 10 times per second, "
            "or unfreeze it.",
            {
                "row": {"type": "integer", "description": "1-based saved address row."},
                "frozen": {**boolean, "description": "true to freeze (default), false to unfreeze."},
            },
            ["row"],
            self._tool_freeze_saved,
            self._writes("Freeze saved address"),
        )
        self._add_tool(
            "remove_saved",
            "Remove a saved address",
            "Remove a saved address row (1-based) from the table.",
            {"row": {"type": "integer", "description": "1-based saved address row."}},
            ["row"],
            self._tool_remove_saved,
            self._writes("Remove saved address"),
        )

        # -- inspection --------------------------------------------------
        self._add_tool(
            "nearby",
            "Browse memory around an address",
            "Show a window of values around a scan result row (1-based) or an "
            "explicit address: offset, address, decoded value and raw hex. "
            "Useful for finding related fields (e.g. an ability block) near a hit.",
            {
                "row": {"type": "integer", "description": "1-based scan result row."},
                "address": {**number_or_string, "description": "Explicit address."},
                "type": {**scan_type_enum, "description": "Value type to decode (default: session type)."},
                "slots": {
                    **integer,
                    "description": "Number of slots before and after the address (default 8).",
                },
            },
            [],
            self._tool_nearby,
            self._read_only("Browse nearby memory"),
        )
        self._add_tool(
            "hexdump",
            "Hex dump",
            "Raw byte dump from an address (16 bytes per row by default).",
            {
                "address": {**number_or_string, "description": "Start address ('0x...' or decimal)."},
                "rows": {**integer, "description": "Rows to dump (default 8)."},
                "row_size": {**integer, "description": "Bytes per row (default 16)."},
            },
            ["address"],
            self._tool_hexdump,
            self._read_only("Hex dump"),
        )

        # -- screen / AI -----------------------------------------------------
        window_prop = {
            **string,
            "description": (
                "'auto' (attached process window, else full screen), 'screen' (full "
                "virtual screen), 'attached', 'foreground', or a pid/name/title to "
                "capture that process's largest visible window."
            ),
        }
        region_prop = {
            "description": "Optional screen rectangle [x, y, width, height] or "
            "{x, y, width, height}.",
            "type": ["array", "object"],
        }
        self._add_tool(
            "capture_screen",
            "Capture the screen",
            "Capture the screen, the attached game window (default) or a named "
            "process window to PNG and return it as an image so the AI can see "
            "the game. Optionally run Windows OCR on it.",
            {
                "window": window_prop,
                "region": region_prop,
                "path": {**string, "description": "Optional PNG output path."},
                "include_image": {
                    **boolean,
                    "description": "Return the PNG as MCP image content (default true).",
                },
                "ocr": {
                    **boolean,
                    "description": "Also recognise on-screen text (default false).",
                },
            },
            [],
            self._tool_capture_screen,
            self._read_only("Capture screen"),
        )
        self._add_tool(
            "ocr_screen",
            "OCR the screen",
            "Capture a screenshot (unless image_path is given) and read its text "
            "with Windows' built-in OCR, with line positions.",
            {
                "image_path": {**string, "description": "Existing PNG to OCR instead of capturing."},
                "window": window_prop,
                "region": region_prop,
                "path": {**string, "description": "Optional PNG output path when capturing."},
            },
            [],
            self._tool_ocr_screen,
            self._read_only("OCR the screen"),
        )
        self._add_tool(
            "analyze_screen",
            "Analyze the screen with AI",
            "Capture the game screen and have a vision model analyse what is "
            "shown: visible stats/numbers that a memory scanner could find, their "
            "likely types and next scan steps. Uses the [vision] model from "
            "config.json; falls back to Windows OCR when no vision model is "
            "configured. The screenshot is also returned as an image.",
            {
                "question": {
                    **string,
                    "description": "What to ask about the screenshot.",
                },
                "image_path": {
                    **string,
                    "description": "Analyze this PNG instead of capturing.",
                },
                "window": window_prop,
                "region": region_prop,
                "path": {**string, "description": "Optional PNG output path when capturing."},
                "include_image": {
                    **boolean,
                    "description": "Return the screenshot as MCP image content (default true).",
                },
            },
            [],
            self._tool_analyze_screen,
            self._read_only("Analyze the screen"),
        )
        self._add_tool(
            "ai_plan",
            "Ask DeepSeek for a scan plan",
            "Turn a plain-language description of what is visible in the game "
            "into scan attempts (value type, single/array, value order). Read-only "
            "planning: nothing is scanned or written.",
            {
                "describe": {
                    **string,
                    "description": "What you see, e.g. 'gold 4200, ammo 30/120'.",
                },
                "process": {
                    **string,
                    "description": "Optional process name for context.",
                },
            },
            ["describe"],
            self._tool_ai_plan,
            self._read_only("Ask for a scan plan"),
        )
        self._add_tool(
            "ai_scan",
            "AI planned first scan",
            "Ask DeepSeek for a scan plan and run its attempts in order until "
            "one finds addresses (optionally attaching to process first). Results "
            "become the current scan results.",
            {
                "describe": {**string, "description": "What you see in the game."},
                "process": {
                    **string,
                    "description": "Attach to this process first (optional if already attached).",
                },
                "aligned": {**boolean, "description": "Fast aligned scan (default true)."},
                "include_mapped": {**boolean, "description": "Include mapped memory (default false)."},
                "limit": {**integer, "description": "Rows to return (default 20)."},
            },
            ["describe"],
            self._tool_ai_scan,
            self._writes("AI planned first scan"),
        )
        self._add_tool(
            "ai_next",
            "AI next filter",
            "Describe how the displayed value changed; DeepSeek picks the filter "
            "(exact/increased/decreased/changed/unchanged) and the current results "
            "are narrowed accordingly.",
            {
                "describe": {
                    **string,
                    "description": "How the value changed, e.g. 'spent 50 gold, now 4150'.",
                },
                "limit": {**integer, "description": "Rows to return (default 20)."},
            },
            ["describe"],
            self._tool_ai_next,
            self._writes("AI planned next scan"),
        )

    # ------------------------------------------------------------------
    # Tool implementations
    # ------------------------------------------------------------------

    def _tool_list_processes(self, args: dict) -> ToolResponse:
        include = bool(args.get("include_services", False))
        query = str(args.get("query") or "").strip()
        limit = _limit(args, 40, 1000)
        processes = (
            find_processes(query, include_services=include)
            if query
            else list_processes(include_services=include)
        )
        items = [
            {
                "pid": p.pid,
                "name": p.name,
                "title": p.title,
                "memory_mb": round(p.working_set / (1024 * 1024), 1),
                "session_id": p.session_id,
                "has_window": p.has_window,
            }
            for p in processes[:limit]
        ]
        lines = [
            f"{p['pid']:>7}  {p['name']}  - {p['title']}  [{p['memory_mb']:g} MB]"
            for p in items
        ]
        if len(processes) > limit:
            lines.append(f"... {len(processes) - limit} more")
        lines.append(f"{len(processes)} process(es)")
        return ToolResponse(
            "\n".join(lines),
            {"processes": items, "count": len(processes)},
        )

    def _tool_session_status(self, args: dict) -> ToolResponse:
        attached = self.session.attached()
        results = self.session.results
        payload = {
            "attached": attached,
            "target": self.session.target_label() if attached else None,
            "pid": self.session.memory.pid if attached else None,
            "process_name": self.session.memory.process_name if attached else None,
            "type": self.session.stype.value,
            "results": results.count if results else 0,
            "results_truncated": bool(results.truncated) if results else False,
            "saved": len(self.session.saved),
            "screenshot_dir": str(_screenshot_dir_hint()),
        }
        text = (
            f"Attached: {payload['target']}\n"
            f"Default type: {payload['type']}; scan results: {payload['results']}; "
            f"saved addresses: {payload['saved']}"
            if attached
            else "Not attached. Use list_processes then attach_process."
        )
        return ToolResponse(text, payload)

    def _tool_attach_process(self, args: dict) -> ToolResponse:
        process = str(args.get("process") or "").strip()
        if not process:
            raise ToolError("process is required (pid, exe name or window title)")
        info = resolve_process(process)
        self.session.attach(info.pid)
        if args.get("type"):
            self.session.stype = ScanType.parse(str(args["type"]))
        bits = 32 if self.session.memory.is_32bit else 64
        payload = {
            "pid": info.pid,
            "name": info.name,
            "title": info.title,
            "bitness": bits,
            "type": self.session.stype.value,
            "restored_saved": len(self.session.saved),
        }
        text = f"Attached to {info.name} (pid {info.pid}), {bits}-bit."
        if info.title:
            text += f"\nWindow: {info.title}"
        if self.session.saved:
            text += f"\nRestored {len(self.session.saved)} saved address(es)."
        return ToolResponse(text, payload)

    def _tool_detach_process(self, args: dict) -> ToolResponse:
        was = self.session.target_label()
        self.session.detach()
        return ToolResponse(f"Detached from {was}.", {"attached": False})

    def _tool_set_type(self, args: dict) -> ToolResponse:
        stype = ScanType.parse(str(args.get("type") or ""))
        self.session.stype = stype
        return ToolResponse(f"Default value type is now {stype.value}.", {"type": stype.value})

    def _require_attached(self) -> None:
        if not self.session.attached():
            raise ToolError("No process attached. Use list_processes then attach_process.")

    def _tool_first_scan(self, args: dict) -> ToolResponse:
        self._require_attached()
        value = _value_text(args.get("value"))
        stype = ScanType.parse(args["type"]) if args.get("type") else self.session.stype
        aligned = bool(args.get("aligned", True))
        include_mapped = bool(args.get("include_mapped", False))
        limit = _limit(args, 20)
        results = self.session.first_scan(
            value, stype, aligned=aligned, include_mapped=include_mapped
        )
        return ToolResponse(
            _results_text(results, limit),
            _results_structured(results, limit),
        )

    def _tool_next_scan(self, args: dict) -> ToolResponse:
        self._require_attached()
        flt = ScanFilter.parse(str(args.get("filter") or ""))
        value = _value_text(args["value"]) if args.get("value") not in (None, "") else None
        if flt is ScanFilter.Exact and not value:
            raise ToolError("filter=exact needs the new value in 'value'.")
        limit = _limit(args, 20)
        results = self.session.next_scan(flt, value)
        return ToolResponse(
            _results_text(results, limit, header=f"Filter: {flt.value}"),
            _results_structured(results, limit),
        )

    def _tool_get_results(self, args: dict) -> ToolResponse:
        results = self.session.results
        if results is None:
            raise ToolError("No scan results yet. Run first_scan.")
        offset = max(0, _as_int(args.get("offset"), "offset", 0))
        limit = _limit(args, 50, 5000)
        live = bool(args.get("live", True))
        rows = _rows(results, limit, offset)
        if live and self.session.attached():
            for row in rows:
                index = row["row"] - 1
                address = results.addresses[index]
                size = results.record_size
                raw = self.session.memory.read(address, size)
                if raw is not None and len(raw) >= size:
                    row["current_value"] = format_record(
                        results.stype, raw, results.array_length
                    )
                else:
                    row["current_value"] = None
        structured = {
            "type": results.stype.value,
            "count": results.count,
            "truncated": results.truncated,
            "offset": offset,
            "rows": rows,
        }
        return ToolResponse(
            _results_text(results, limit) if offset == 0 else json.dumps(structured, indent=2),
            structured,
        )

    def _read_value_text(self, address: int, stype: ScanType) -> str | None:
        if not self.session.attached():
            return None
        raw = self.session.memory.read(address, stype.size)
        if raw is None or len(raw) < stype.size:
            return None
        return format_value(stype, raw)

    def _tool_write_value(self, args: dict) -> ToolResponse:
        self._require_attached()
        value_text = _value_text(args.get("value"))
        label = str(args.get("label") or "")
        if args.get("row") is not None:
            index = _as_int(args.get("row"), "row") - 1
            results = self.session.results
            if results is None:
                raise ToolError("No scan results; pass row only after first_scan/next_scan.")
            if not 0 <= index < results.count:
                raise ToolError(f"row {index + 1} is outside 1..{results.count}")
            address = results.addresses[index]
            stype = results.stype
            old_text = self._read_value_text(address, stype)
            entry = self.session.write_result(index, value_text)
            return self._write_response(entry, old_text, {"row": index + 1, "label": label})
        if args.get("address") is not None:
            address = _parse_address(args["address"])
            type_text = args.get("type")
            if not type_text:
                type_text = (
                    self.session.results.stype.value
                    if self.session.results is not None
                    else self.session.stype.value
                )
            stype = ScanType.parse(str(type_text))
            entry, old_text = self.session.write_address(
                address, stype, value_text, label=label
            )
            return self._write_response(entry, old_text, {"label": label})
        raise ToolError("Pass row (1-based scan result) or address to write_value.")

    @staticmethod
    def _write_response(entry, old_text: str | None, extra: dict) -> ToolResponse:
        payload = {
            "address": f"0x{entry.address:016X}",
            "address_int": entry.address,
            "type": entry.stype,
            "old": old_text,
            "new": entry.text,
            "bookmarked": True,
            **extra,
        }
        text = (
            f"Wrote 0x{entry.address:X} ({entry.stype}): "
            f"{old_text if old_text is not None else '?'} -> {entry.text}. "
            "Address is bookmarked; use freeze_saved to keep it rewritten."
        )
        return ToolResponse(text, payload)

    def _tool_apply_edits(self, args: dict) -> ToolResponse:
        self._require_attached()
        edits = args.get("edits")
        if not isinstance(edits, list) or not edits:
            raise ToolError("edits must be a non-empty array")
        dry_run = bool(args.get("dry_run", False))
        summary: list[dict] = []
        failures = 0
        for position, edit in enumerate(edits):
            item: dict = {"edit": position, "ok": False}
            if not isinstance(edit, dict):
                item["error"] = "edit must be an object"
                failures += 1
                summary.append(item)
                continue
            try:
                value_text = _value_text(edit.get("value"))
                label = str(edit.get("label") or "")
                if edit.get("row") is not None:
                    index = _as_int(edit.get("row"), "row") - 1
                    results = self.session.results
                    if results is None:
                        raise ToolError("No scan results; row edits need a scan first.")
                    if not 0 <= index < results.count:
                        raise ToolError(f"row {index + 1} is outside 1..{results.count}")
                    address = results.addresses[index]
                    stype = results.stype
                    old_text = self._read_value_text(address, stype)
                    data = parse_value(stype, value_text)
                    new_text = format_value(stype, data)
                    item.update(
                        {
                            "row": index + 1,
                            "address": f"0x{address:016X}",
                            "address_int": address,
                            "type": stype.value,
                            "old": old_text,
                            "new": new_text,
                        }
                    )
                    if not dry_run:
                        entry = self.session.write_result(index, value_text)
                        item["new"] = entry.text
                    item["ok"] = True
                elif edit.get("address") is not None:
                    address = _parse_address(edit.get("address"))
                    type_text = edit.get("type")
                    if not type_text:
                        type_text = (
                            self.session.results.stype.value
                            if self.session.results is not None
                            else self.session.stype.value
                        )
                    stype = ScanType.parse(str(type_text))
                    old_text = self._read_value_text(address, stype)
                    data = parse_value(stype, value_text)
                    new_text = format_value(stype, data)
                    item.update(
                        {
                            "address": f"0x{address:016X}",
                            "address_int": address,
                            "type": stype.value,
                            "old": old_text,
                            "new": new_text,
                        }
                    )
                    if not dry_run:
                        entry, _ = self.session.write_address(
                            address, stype, value_text, label=label
                        )
                        item["new"] = entry.text
                    item["ok"] = True
                else:
                    raise ToolError("edit needs row or address")
            except Exception as exc:  # report per-edit failure, keep going
                item["ok"] = False
                item["error"] = str(exc)
                failures += 1
            summary.append(item)

        succeeded = len(summary) - failures
        action = "Would write" if dry_run else "Wrote"
        lines = [
            f"{action} {succeeded}/{len(summary)} edit(s)"
            + (" (dry run, nothing changed)" if dry_run else "")
        ]
        for item in summary:
            if item.get("ok"):
                lines.append(
                    f"  [{item['edit']}] 0x{int(item['address'], 16):X} ({item['type']}): "
                    f"{item['old']} -> {item['new']}"
                )
            else:
                lines.append(f"  [{item['edit']}] FAILED: {item.get('error')}")
        payload = {
            "dry_run": dry_run,
            "applied": succeeded,
            "failed": failures,
            "edits": summary,
        }
        return ToolResponse(
            "\n".join(lines), payload, is_error=(failures > 0 and succeeded == 0)
        )

    def _tool_save_address(self, args: dict) -> ToolResponse:
        self._require_attached()
        index = _as_int(args.get("row"), "row") - 1
        label = str(args.get("label") or "")
        entry = self.session.save_result(index, label)
        payload = {
            "saved_row": len(self.session.saved),
            "address": f"0x{entry.address:016X}",
            "type": entry.stype,
            "value": entry.text,
            "label": entry.label,
        }
        return ToolResponse(
            f"Bookmarked 0x{entry.address:X} = {entry.text} as saved row {len(self.session.saved)}.",
            payload,
        )

    def _tool_list_saved(self, args: dict) -> ToolResponse:
        self._require_attached()
        live = bool(args.get("live", True))
        rows = []
        for index, entry in enumerate(self.session.saved):
            rows.append(
                {
                    "row": index + 1,
                    "address": f"0x{entry.address:016X}",
                    "type": entry.stype,
                    "value": entry.text,
                    "current_value": self.session.live_value(entry) if live else None,
                    "frozen": entry.frozen,
                    "label": entry.label,
                }
            )
        if not rows:
            return ToolResponse("No saved addresses for this process.", {"rows": []})
        lines = [
            f"{r['row']:>2} {'*' if r['frozen'] else ' '} 0x{r['address'][2:]:>16} "
            f"{r['type']:>6} {r['value']}  {r['label']}"
            for r in rows
        ]
        return ToolResponse("\n".join(lines), {"rows": rows})

    def _tool_write_saved(self, args: dict) -> ToolResponse:
        self._require_attached()
        index = _as_int(args.get("row"), "row") - 1
        value = _value_text(args.get("value"))
        entry = self.session.write_saved(index, value)
        return ToolResponse(
            f"Wrote 0x{entry.address:X} = {entry.text}.",
            {
                "address": f"0x{entry.address:016X}",
                "type": entry.stype,
                "new": entry.text,
                "frozen": entry.frozen,
            },
        )

    def _tool_freeze_saved(self, args: dict) -> ToolResponse:
        self._require_attached()
        index = _as_int(args.get("row"), "row") - 1
        frozen = bool(args.get("frozen", True))
        entry = self.session.toggle_freeze(index, frozen)
        return ToolResponse(
            f"0x{entry.address:X} freeze: {'on' if entry.frozen else 'off'}.",
            {
                "address": f"0x{entry.address:016X}",
                "frozen": entry.frozen,
                "value": entry.text,
            },
        )

    def _tool_remove_saved(self, args: dict) -> ToolResponse:
        self._require_attached()
        index = _as_int(args.get("row"), "row") - 1
        entry = self.session.remove_saved(index)
        return ToolResponse(f"Removed 0x{entry.address:X} from saved addresses.")

    def _tool_nearby(self, args: dict) -> ToolResponse:
        self._require_attached()
        address = None
        stype = None
        if args.get("address") not in (None, ""):
            address = _parse_address(args["address"])
        elif args.get("row") is not None:
            index = _as_int(args.get("row"), "row") - 1
            results = self.session.results
            if results is None:
                raise ToolError("No scan results; pass an address instead of row.")
            if not 0 <= index < results.count:
                raise ToolError(f"row {index + 1} is outside 1..{results.count}")
            address = results.addresses[index]
            stype = results.stype
        else:
            raise ToolError("Pass row (1-based result) or address.")
        if args.get("type"):
            stype = ScanType.parse(str(args["type"]))
        elif stype is None:
            stype = self.session.stype
        slots = _as_int(args.get("slots"), "slots", 8)
        if slots < 0 or slots > 4096:
            raise ToolError("slots must be between 0 and 4096")
        rows = self.session.nearby(address, stype, slots)
        payload = [
            {
                "offset": row.offset,
                "address": f"0x{row.address:016X}",
                "value": row.value,
                "hex": row.raw_hex,
            }
            for row in rows
        ]
        lines = [
            f"{row.offset:+6d}  0x{row.address:016X}  {row.value:>12}  {row.raw_hex}"
            for row in rows
        ]
        return ToolResponse(
            "\n".join(lines),
            {"address": f"0x{address:016X}", "type": stype.value, "rows": payload},
        )

    def _tool_hexdump(self, args: dict) -> ToolResponse:
        self._require_attached()
        address = _parse_address(args.get("address"))
        rows = _as_int(args.get("rows"), "rows", 8)
        row_size = _as_int(args.get("row_size"), "row_size", 16)
        lines = self.session.hexdump(address, rows=rows, row_size=row_size)
        return ToolResponse("\n".join(lines), {"address": f"0x{address:016X}", "lines": lines})

    # -- capture / AI -----------------------------------------------------

    def _capture_from_args(self, args: dict, default_window: str = "auto") -> Capture:
        window = str(args.get("window") or default_window).strip().lower()
        region = args.get("region")
        pid = None
        foreground = False
        if region is None:
            if window in ("screen", "full", ""):
                pass
            elif window in ("auto", "attached"):
                if self.session.attached():
                    pid = self.session.memory.pid
                elif window == "attached":
                    raise ToolError(
                        "No process attached for window='attached'. Attach first or "
                        "use window='screen'."
                    )
            elif window == "foreground":
                foreground = True
            else:
                info = resolve_process(window)
                pid = info.pid
        return capture(
            region=region,
            pid=pid,
            foreground=foreground,
            path=args.get("path") or None,
        )

    def _tool_capture_screen(self, args: dict) -> ToolResponse:
        shot = self._capture_from_args(args)
        include_image = bool(args.get("include_image", True))
        payload = shot.summary()
        text = (
            f"Captured {shot.width}x{shot.height} PNG at {shot.path} "
            f"(screen rect x={shot.x}, y={shot.y})."
        )
        if args.get("ocr"):
            try:
                ocr = ocr_image(shot.path)
                payload["ocr"] = ocr
                text += "\n\nOCR text:\n" + (ocr["text"] or "(no text recognized)")
            except OcrError as exc:
                payload["ocr_error"] = str(exc)
                text += f"\nOCR failed: {exc}"
        images = [shot.png] if include_image else []
        return ToolResponse(text, payload, images=images)

    def _tool_ocr_screen(self, args: dict) -> ToolResponse:
        image_path = args.get("image_path")
        shot = None
        if image_path:
            path = Path(str(image_path)).expanduser()
        else:
            shot = self._capture_from_args(args)
            path = shot.path
        ocr = ocr_image(path)
        payload = {
            "image_path": str(path),
            "engine": ocr["engine"],
            "text": ocr["text"],
            "lines": ocr["lines"],
        }
        if shot is not None:
            payload.update(shot.summary())
        text = ocr["text"] or "(no text recognized)"
        return ToolResponse(text, payload, images=[shot.png] if shot is not None else [])

    def _tool_analyze_screen(self, args: dict) -> ToolResponse:
        question = str(args.get("question") or DEFAULT_VISION_QUESTION)
        image_path = args.get("image_path")
        shot: Capture | None = None
        if image_path:
            path = Path(str(image_path)).expanduser()
            try:
                png = path.read_bytes()
            except OSError as exc:
                raise ToolError(f"Cannot read image {path}: {exc}") from exc
            if len(png) > MAX_SCREENSHOT_BYTES:
                raise ToolError("image_path is too large")
        else:
            shot = self._capture_from_args(args)
            png = shot.png
            path = shot.path

        include_image = bool(args.get("include_image", True))
        images = [png] if include_image else []
        try:
            config = load_config(self.config_path)
        except ConfigError as exc:
            raise ToolError(f"Cannot load config: {exc}") from exc

        analysis: str | None = None
        mode = "vision"
        vision_error: str | None = None
        try:
            client = VisionClient.from_config(config)
            try:
                analysis = client.analyze(png, question)
            except (AIError, OSError) as exc:
                vision_error = str(exc)
        except AIError as exc:
            vision_error = str(exc)

        payload: dict[str, Any] = {
            "image_path": str(path),
            "question": question,
            "mode": mode,
        }
        if shot is not None:
            payload.update(shot.summary())

        if analysis is None:
            # Fall back to Windows OCR so the AI still gets something useful.
            mode = "ocr"
            payload["mode"] = mode
            payload["vision_error"] = vision_error
            try:
                ocr = ocr_image(path)
            except OcrError as exc:
                detail = f"Vision model unavailable: {vision_error}\n" if vision_error else ""
                raise ToolError(
                    detail
                    + f"Windows OCR also failed: {exc}. The screenshot is attached "
                    "if include_image is true; analyse it directly or configure a "
                    "[vision] model in config.json."
                ) from exc
            payload["ocr"] = ocr
            text = (
                (f"[vision model unavailable: {vision_error}]\n" if vision_error else "")
                + "OCR reading of the screenshot (positions in pixels):\n"
                + (ocr["text"] or "(no text recognized)")
            )
            return ToolResponse(text, payload, images=images)

        payload["model"] = config.vision.model
        payload["analysis"] = analysis
        return ToolResponse(analysis, payload, images=images)

    def _planner_client(self) -> DeepSeekClient:
        try:
            config = load_config(self.config_path)
            key = require_api_key(config)
        except ConfigError as exc:
            raise ToolError(str(exc)) from exc
        settings = config.deepseek
        return DeepSeekClient(
            api_key=key,
            model=settings.model,
            base_url=settings.base_url,
            timeout=settings.timeout,
            temperature=settings.temperature,
        )

    def _tool_ai_plan(self, args: dict) -> ToolResponse:
        description = str(args.get("describe") or "").strip()
        if not description:
            raise ToolError("describe is required")
        process_name = args.get("process")
        if not process_name and self.session.attached():
            process_name = self.session.memory.process_name
        client = self._planner_client()
        planner = Planner(client)
        plan = planner.plan_scan(description, process_name)
        return ToolResponse(plan.describe(), _plan_structured(plan))

    def _tool_ai_scan(self, args: dict) -> ToolResponse:
        description = str(args.get("describe") or "").strip()
        if not description:
            raise ToolError("describe is required")
        if args.get("process"):
            info = resolve_process(str(args["process"]))
            self.session.attach(info.pid)
        self._require_attached()
        aligned = bool(args.get("aligned", True))
        include_mapped = bool(args.get("include_mapped", False))
        limit = _limit(args, 20)
        client = self._planner_client()
        planner = Planner(client)
        plan = planner.plan_scan(description, self.session.memory.process_name)
        lines = ["DeepSeek scan plan:", plan.describe(), ""]
        executed: ScanResults | None = None
        used = 0
        for index, attempt in enumerate(plan.attempts, 1):
            lines.append(
                f"Attempt {index}: {attempt.mode} {attempt.stype.value} "
                f"[{', '.join(attempt.values)}]"
            )
            results = self.session.first_scan(
                ",".join(attempt.values),
                attempt.stype,
                aligned=aligned,
                include_mapped=include_mapped,
            )
            executed = results
            used = index
            if results.count:
                break
            lines.append("  no hits, trying the next attempt")
        lines.append("")
        if executed is not None:
            lines.append(_results_text(executed, limit))
        payload = {
            "plan": _plan_structured(plan),
            "attempt_index": used,
            "attempts_total": len(plan.attempts),
        }
        if executed is not None:
            payload.update(_results_structured(executed, limit))
        return ToolResponse("\n".join(lines), payload)

    def _tool_ai_next(self, args: dict) -> ToolResponse:
        self._require_attached()
        description = str(args.get("describe") or "").strip()
        if not description:
            raise ToolError("describe is required")
        results = self.session.results
        if results is None:
            raise ToolError("Run first_scan (or ai_scan) before ai_next.")
        limit = _limit(args, 20)
        client = self._planner_client()
        planner = Planner(client)
        decision = planner.plan_next(
            description, results.stype, results.count, results.array_length
        )
        value = ",".join(decision.values) if decision.values else None
        narrowed = self.session.next_scan(decision.filter, value)
        payload = {
            "filter": decision.filter.value,
            "values": decision.values,
            "reason": decision.reason,
            **_results_structured(narrowed, limit),
        }
        text = (
            f"AI filter: {decision.describe()}\n\n"
            + _results_text(narrowed, limit)
        )
        return ToolResponse(text, payload)

    # ------------------------------------------------------------------
    # JSON-RPC / MCP dispatch
    # ------------------------------------------------------------------

    def handle_message(self, message: Any) -> dict | None:
        if not isinstance(message, dict):
            return self._error(None, -32600, "Invalid Request")
        msg_id = message.get("id")
        method = message.get("method")
        is_notification = "id" not in message
        params = message.get("params")
        if not isinstance(params, dict):
            params = {}

        try:
            if method == "initialize":
                requested = params.get("protocolVersion")
                protocol = (
                    requested
                    if isinstance(requested, str)
                    and requested in SUPPORTED_PROTOCOL_VERSIONS
                    else DEFAULT_PROTOCOL_VERSION
                )
                result: dict = {
                    "protocolVersion": protocol,
                    "capabilities": {
                        "tools": {"listChanged": False},
                        "prompts": {"listChanged": False},
                    },
                    "serverInfo": {
                        "name": SERVER_NAME,
                        "title": "Game Master",
                        "version": __version__,
                    },
                    "instructions": SERVER_INSTRUCTIONS,
                }
                return None if is_notification else self._result(msg_id, result)
            if isinstance(method, str) and method.startswith("notifications/"):
                return None
            if method == "ping":
                return None if is_notification else self._result(msg_id, {})
            if method == "tools/list":
                result = {"tools": self.tool_specs}
                return None if is_notification else self._result(msg_id, result)
            if method == "tools/call":
                result = self._call_tool(params)
                return None if is_notification else self._result(msg_id, result)
            if method == "prompts/list":
                return None if is_notification else self._result(msg_id, {"prompts": PROMPTS})
            if method == "prompts/get":
                result = self._get_prompt(params)
                return None if is_notification else self._result(msg_id, result)
            if is_notification:
                return None
            return self._error(msg_id, -32601, f"Method not found: {method}")
        except Exception as exc:  # never crash the stdio loop
            if is_notification:
                return None
            return self._error(msg_id, -32603, f"Internal error: {exc}")

    @staticmethod
    def _result(msg_id: Any, result: dict) -> dict:
        return {"jsonrpc": "2.0", "id": msg_id, "result": result}

    @staticmethod
    def _error(msg_id: Any, code: int, message: str) -> dict:
        return {
            "jsonrpc": "2.0",
            "id": msg_id,
            "error": {"code": code, "message": message},
        }

    def _call_tool(self, params: dict) -> dict:
        name = params.get("name")
        arguments = params.get("arguments")
        if not isinstance(arguments, dict):
            arguments = {}
        if not isinstance(name, str) or name not in self.handlers:
            return ToolResponse(
                f"Unknown tool: {name!r}. Use tools/list.", is_error=True
            ).to_mcp()
        try:
            stderr = sys.stderr or sys.__stderr__
            with contextlib.redirect_stdout(stderr):
                response = self.handlers[name](arguments)
        except (
            ToolError,
            ProcessError,
            PlanError,
            AIError,
            ConfigError,
            ScreenCaptureError,
            OcrError,
            ValueError,
            IndexError,
            OSError,
        ) as exc:
            return ToolResponse(str(exc) or exc.__class__.__name__, is_error=True).to_mcp()
        except Exception as exc:  # unexpected bugs should still be reported cleanly
            traceback.print_exc(file=sys.stderr)
            return ToolResponse(
                f"Unexpected error in {name}: {exc}", is_error=True
            ).to_mcp()
        return response.to_mcp()

    def _get_prompt(self, params: dict) -> dict:
        name = params.get("name")
        if name != "maximize-game-stats":
            raise ValueError(f"Unknown prompt: {name!r}")
        arguments = params.get("arguments")
        if not isinstance(arguments, dict):
            arguments = {}
        goal = str(arguments.get("goal") or "all player abilities to the maximum")
        text = PROMPT_TEMPLATE.format(goal=goal)
        return {
            "description": PROMPTS[0]["description"],
            "messages": [
                {"role": "user", "content": {"type": "text", "text": text}}
            ],
        }

    def close(self) -> None:
        try:
            self.session.close()
        except Exception:
            pass


def _screenshot_dir_hint() -> Path:
    from .screenshot import default_screenshot_dir

    return default_screenshot_dir()


def serve_stdio(server: GameMasterMcpServer, stdin=None, stdout=None) -> int:
    """Reads newline-delimited JSON-RPC from stdin and writes responses to stdout."""
    input_stream = stdin if stdin is not None else sys.stdin
    output_stream = stdout if stdout is not None else sys.stdout
    for raw_line in input_stream:
        line = raw_line.strip()
        if not line:
            continue
        try:
            message = json.loads(line)
        except json.JSONDecodeError as exc:
            response: Any = {
                "jsonrpc": "2.0",
                "id": None,
                "error": {"code": -32700, "message": f"Parse error: {exc}"},
            }
        else:
            if isinstance(message, list):
                responses = [
                    item
                    for item in (server.handle_message(part) for part in message)
                    if item is not None
                ]
                response = responses if responses else None
            else:
                response = server.handle_message(message)
        if response is None:
            continue
        output_stream.write(
            json.dumps(response, ensure_ascii=True, separators=(",", ":")) + "\n"
        )
        output_stream.flush()
    return 0


def main(argv: list[str] | None = None) -> int:
    # MCP stdio is UTF-8 regardless of the Windows console code page.
    for stream in (sys.stdin, sys.stdout):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except (AttributeError, OSError, ValueError):
            pass
    parser = argparse.ArgumentParser(
        prog="gamemaster-mcp",
        description=(
            "MCP stdio server for Game Master: screen capture, screenshot "
            "analysis, memory scanning and editing, and DeepSeek AI scan planning."
        ),
    )
    parser.add_argument("--config", help="path to config.json")
    args = parser.parse_args(argv)
    server = GameMasterMcpServer(config_path=args.config)
    print(
        f"gamemaster-mcp {__version__} ready (stdio, {len(server.tool_specs)} tools)",
        file=sys.stderr,
        flush=True,
    )
    try:
        return serve_stdio(server)
    finally:
        server.close()
