"""The saved-address table, persisted per process as JSON.

Each process gets its own file under ``%APPDATA%\\GameMaster\\saves`` so the
bookmarks for one game never collide with another. Reads and writes are
non-fatal: a read-only location means the table works for this session but
simply does not persist.
"""

from __future__ import annotations

import json
import os
import re
import tempfile
from dataclasses import dataclass, field
from pathlib import Path

from .config import appdata_dir
from .scanner import ScanType, parse_value

FORMAT_NAME = "gamemaster-python-saves"
FORMAT_VERSION = 1


def default_saves_dir() -> Path:
    return appdata_dir() / "saves"


def safe_name(process_name: str) -> str:
    name = (process_name or "unknown").strip()
    if name.lower().endswith(".exe"):
        name = name[:-4]
    cleaned = re.sub(r"[^A-Za-z0-9._-]+", "_", name).strip("._-")
    return cleaned or "unknown"


@dataclass
class SavedEntry:
    address: int
    stype: str
    text: str
    frozen: bool = False
    label: str = ""

    @property
    def scan_type(self) -> ScanType:
        return ScanType.parse(self.stype)

    def to_dict(self) -> dict:
        data = {
            "address": int(self.address),
            "type": self.stype,
            "value": self.text,
            "frozen": bool(self.frozen),
        }
        if self.label:
            data["label"] = self.label
        return data

    @classmethod
    def from_dict(cls, data: dict) -> "SavedEntry":
        address = int(data["address"])
        stype = ScanType.parse(data["type"])
        text = str(data["value"])
        parse_value(stype, text)  # validate; raises ValueError
        return cls(
            address=address,
            stype=stype.value,
            text=text,
            frozen=bool(data.get("frozen", False)),
            label=str(data.get("label", "") or ""),
        )

    def display(self, live_value: str | None = None) -> str:
        value = live_value if live_value is not None else self.text
        marker = "*" if self.frozen else " "
        label = f"  {self.label}" if self.label else ""
        return f"{marker} 0x{self.address:X}  {self.stype:>6}  {value}{label}"


@dataclass
class SaveStore:
    directory: Path = field(default_factory=default_saves_dir)

    def path_for(self, process_name: str) -> Path:
        return self.directory / (safe_name(process_name) + ".json")

    def load(self, process_name: str) -> list[SavedEntry]:
        path = self.path_for(process_name)
        if not path.exists():
            return []
        try:
            data = json.loads(path.read_text(encoding="utf-8-sig"))
        except (OSError, json.JSONDecodeError):
            return []
        if not isinstance(data, dict):
            return []

        entries: list[SavedEntry] = []
        for raw in data.get("entries", []):
            if not isinstance(raw, dict):
                continue
            try:
                entries.append(SavedEntry.from_dict(raw))
            except (KeyError, TypeError, ValueError):
                # One bad row must not discard the rest of the table.
                continue
        return entries

    def save(self, process_name: str, entries: list[SavedEntry]) -> Path | None:
        """Writes atomically; returns the path, or None when it cannot persist."""
        path = self.path_for(process_name)
        payload = {
            "format": FORMAT_NAME,
            "version": FORMAT_VERSION,
            "process": process_name,
            "entries": [entry.to_dict() for entry in entries],
        }
        try:
            path.parent.mkdir(parents=True, exist_ok=True)
            fd, temporary = tempfile.mkstemp(
                prefix=".saves-", suffix=".tmp", dir=str(path.parent)
            )
            try:
                with os.fdopen(fd, "w", encoding="utf-8") as handle:
                    json.dump(payload, handle, indent=2)
                    handle.write("\n")
                os.replace(temporary, path)
            finally:
                if os.path.exists(temporary):
                    try:
                        os.unlink(temporary)
                    except OSError:
                        pass
        except OSError:
            return None
        return path
