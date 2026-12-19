"""High-level session shared by the CLI, the REPL and the tkinter GUI."""

from __future__ import annotations

import threading
from dataclasses import dataclass

from .process import (
    ProcessError,
    ProcessInfo,
    ProcessMemory,
    find_processes,
)
from .saves import SaveStore, SavedEntry
from .scanner import (
    ScanEngine,
    ScanFilter,
    ScanResults,
    ScanType,
    format_record,
    format_value,
    parse_value,
    split_value_text,
)


def resolve_process(query: str) -> ProcessInfo:
    matches = find_processes(query, include_services=True)
    if not matches:
        raise ProcessError(f"No running process matches {query!r}.")
    if len(matches) == 1:
        return matches[0]
    if len(matches) > 20:
        matches = matches[:20]
    listing = "\n".join(f"  {m.pid:>6}  {m.label()}" for m in matches)
    raise ProcessError(
        f"{query!r} matches several processes; use a pid instead:\n{listing}"
    )


@dataclass
class NearbyRow:
    address: int
    offset: int
    value: str
    raw_hex: str


class Freezer:
    """Re-writes frozen saved addresses ~10 times per second."""

    def __init__(self, memory: ProcessMemory, entries_provider) -> None:
        self.memory = memory
        self.entries_provider = entries_provider
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None
        self.last_error: str | None = None

    def start(self) -> None:
        if self._thread and self._thread.is_alive():
            return
        self._stop.clear()
        self._thread = threading.Thread(target=self._run, name="freezer", daemon=True)
        self._thread.start()

    def stop(self) -> None:
        self._stop.set()
        if self._thread:
            self._thread.join(timeout=1.0)
        self._thread = None

    def _run(self) -> None:
        while not self._stop.wait(0.1):
            if not self.memory.is_attached:
                continue
            for entry in list(self.entries_provider()):
                if not entry.frozen:
                    continue
                try:
                    data = parse_value(entry.scan_type, entry.text)
                except ValueError:
                    continue
                if not self.memory.write(entry.address, data):
                    self.last_error = f"Freeze write failed at 0x{entry.address:X}"


class Session:
    def __init__(self, store: SaveStore | None = None) -> None:
        self.memory = ProcessMemory()
        self.engine = ScanEngine(self.memory)
        self.store = store or SaveStore()
        self.results: ScanResults | None = None
        self.stype: ScanType = ScanType.INT32
        self.saved: list[SavedEntry] = []
        self.freezer = Freezer(self.memory, lambda: self.saved)
        self.freezer.start()
        self.last_attach_error: str | None = None

    # -- lifecycle ---------------------------------------------------------

    def attach(self, pid: int) -> ProcessInfo:
        self.memory.attach(pid)
        self.results = None
        info = ProcessInfo(
            pid=pid,
            name=self.memory.process_name,
            exe_path="",
            title="",
            working_set=0,
            session_id=-1,
        )
        self.saved = self.store.load(self.memory.process_name)
        return info

    def attach_query(self, query: str) -> ProcessInfo:
        info = resolve_process(query)
        self.attach(info.pid)
        return info

    def attached(self) -> bool:
        return self.memory.is_attached

    def target_label(self) -> str:
        if not self.attached():
            return "not attached"
        bits = 32 if self.memory.is_32bit else 64
        return f"{self.memory.process_name} (pid {self.memory.pid}), {bits}-bit"

    def close(self) -> None:
        self.freezer.stop()
        self.save_table()
        self.memory.close()

    def save_table(self) -> None:
        if not self.attached():
            return
        # Do not create an empty file just because a process was attached; only
        # persist once there is a table, or when clearing an existing one.
        path = self.store.path_for(self.memory.process_name)
        if not self.saved and not path.exists():
            return
        self.store.save(self.memory.process_name, self.saved)

    # -- scanning ----------------------------------------------------------

    def set_progress(self, callback) -> None:
        self.engine.progress = callback

    def cancel_scan(self) -> None:
        self.engine.cancel = True

    def first_scan(
        self,
        value_text: str,
        stype: ScanType | str | None = None,
        aligned: bool = True,
        include_mapped: bool = False,
    ) -> ScanResults:
        self._require_attached()
        chosen = ScanType.parse(stype) if stype is not None else self.stype
        values = split_value_text(value_text)
        if not values:
            raise ValueError("Enter a value to scan for.")
        results = self.engine.first_scan(chosen, values, aligned, include_mapped)
        self.stype = chosen
        self.results = results
        return results

    def next_scan(
        self,
        filter: ScanFilter | str,
        value_text: str | None = None,
    ) -> ScanResults:
        self._require_attached()
        if self.results is None:
            raise ValueError("Run a first scan before filtering.")
        values = split_value_text(value_text) if value_text else None
        results = self.engine.next_scan(self.results, filter, values)
        self.results = results
        return results

    def reset_scan(self) -> None:
        self.results = None

    # -- results -----------------------------------------------------------

    def result_count(self) -> int:
        return self.results.count if self.results else 0

    def top_results(self, limit: int = 20) -> list[tuple[int, str]]:
        if self.results is None:
            return []
        rows = []
        for index, address in enumerate(self.results.addresses[:limit]):
            rows.append(
                (
                    address,
                    format_record(
                        self.results.stype,
                        self.results.record_at(index),
                        self.results.array_length,
                    ),
                )
            )
        return rows

    def write_result(self, index: int, value_text: str) -> SavedEntry:
        self._require_attached()
        if self.results is None:
            raise ValueError("No scan results.")
        if not 0 <= index < self.results.count:
            raise IndexError(f"Row {index + 1} is outside the 1..{self.results.count} range.")
        stype = self.results.stype
        address = self.results.addresses[index]
        data = parse_value(stype, value_text)
        if not self.memory.write(address, data):
            raise ProcessError(
                f"Write failed at 0x{address:X}. The page may be protected or gone."
            )
        entry = self._upsert(address, stype, format_value(stype, data))
        self.save_table()
        return entry

    def save_result(self, index: int, label: str = "") -> SavedEntry:
        self._require_attached()
        if self.results is None:
            raise ValueError("No scan results.")
        if not 0 <= index < self.results.count:
            raise IndexError(f"Row {index + 1} is outside the 1..{self.results.count} range.")
        record = self.results.record_at(index)
        stype = self.results.stype
        text = format_value(stype, record, 0)  # first element of an array record
        entry = self._upsert(self.results.addresses[index], stype, text, label=label)
        self.save_table()
        return entry

    def write_address(
        self, address: int, stype: "ScanType | str", value_text: str, label: str = ""
    ) -> tuple[SavedEntry, str | None]:
        """Write an arbitrary address, bookmark it and return (entry, old value)."""
        self._require_attached()
        chosen = ScanType.parse(stype)
        data = parse_value(chosen, value_text)
        old = self.memory.read(address, chosen.size)
        old_text = (
            format_value(chosen, old)
            if old is not None and len(old) >= chosen.size
            else None
        )
        if not self.memory.write(address, data):
            raise ProcessError(
                f"Write failed at 0x{address:X}. The page may be protected or gone."
            )
        entry = self._upsert(address, chosen, format_value(chosen, data), label=label)
        self.save_table()
        return entry, old_text

    def detach(self) -> None:
        if self.memory.is_attached:
            self.save_table()
            self.memory.detach()
        self.results = None
        self.saved = []

    def _upsert(
        self, address: int, stype: ScanType, text: str, label: str = ""
    ) -> SavedEntry:
        for entry in self.saved:
            if entry.address == address:
                entry.stype = stype.value
                entry.text = text
                if label:
                    entry.label = label
                return entry
        entry = SavedEntry(address=address, stype=stype.value, text=text, label=label)
        self.saved.append(entry)
        return entry

    # -- saved table -------------------------------------------------------

    def saved_count(self) -> int:
        return len(self.saved)

    def get_saved(self, index: int) -> SavedEntry:
        if not 0 <= index < len(self.saved):
            raise IndexError(f"Saved row {index + 1} is outside 1..{len(self.saved)}.")
        return self.saved[index]

    def write_saved(self, index: int, value_text: str) -> SavedEntry:
        self._require_attached()
        entry = self.get_saved(index)
        data = parse_value(entry.scan_type, value_text)
        if not self.memory.write(entry.address, data):
            raise ProcessError(f"Write failed at 0x{entry.address:X}.")
        entry.text = format_value(entry.scan_type, data)
        self.save_table()
        return entry

    def toggle_freeze(self, index: int, frozen: bool | None = None) -> SavedEntry:
        entry = self.get_saved(index)
        entry.frozen = (not entry.frozen) if frozen is None else bool(frozen)
        self.save_table()
        return entry

    def remove_saved(self, index: int) -> SavedEntry:
        entry = self.get_saved(index)
        del self.saved[index]
        self.save_table()
        return entry

    def clear_saved(self) -> None:
        self.saved.clear()
        self.save_table()

    def live_value(self, entry: SavedEntry) -> str:
        if not self.memory.is_attached:
            return entry.text
        data = self.memory.read(entry.address, entry.scan_type.size)
        if data is None or len(data) < entry.scan_type.size:
            return "(gone)"
        return format_value(entry.scan_type, data)

    # -- inspection --------------------------------------------------------

    def nearby(
        self, address: int, stype: ScanType | str | None = None, slots: int = 8
    ) -> list[NearbyRow]:
        self._require_attached()
        chosen = ScanType.parse(stype) if stype is not None else self.stype
        size = chosen.size
        slots = max(0, min(int(slots), 4096))
        start = address - slots * size
        length = (2 * slots + 1) * size
        raw = self.memory.read(start, length) or b""
        rows: list[NearbyRow] = []
        for index in range(len(raw) // size):
            offset = index * size
            raw_bytes = raw[offset : offset + size]
            rows.append(
                NearbyRow(
                    address=start + offset,
                    offset=offset - slots * size,
                    value=format_value(chosen, raw, offset),
                    raw_hex=raw_bytes.hex(" ").upper(),
                )
            )
        return rows

    def hexdump(self, address: int, rows: int = 8, row_size: int = 16) -> list[str]:
        self._require_attached()
        rows = max(1, min(int(rows), 4096))
        row_size = max(1, min(int(row_size), 64))
        data = self.memory.read(address, rows * row_size) or b""
        lines: list[str] = []
        for index in range(0, len(data), row_size):
            chunk = data[index : index + row_size]
            hex_part = " ".join(f"{byte:02X}" for byte in chunk).ljust(row_size * 3 - 1)
            ascii_part = "".join(
                chr(byte) if 32 <= byte < 127 else "." for byte in chunk
            )
            lines.append(f"0x{address + index:016X}  {hex_part}  |{ascii_part}|")
        return lines

    # -- helpers -----------------------------------------------------------

    def _require_attached(self) -> None:
        if not self.memory.is_attached:
            raise ProcessError("Not attached to a process. Use `attach <name|pid>` first.")
