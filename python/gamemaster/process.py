"""Process enumeration and reads/writes of another process's memory."""

from __future__ import annotations

import ctypes
import os
from ctypes import wintypes
from dataclasses import dataclass

from . import win32


class ProcessError(RuntimeError):
    pass


@dataclass(frozen=True)
class MemRegion:
    base: int
    size: int
    protect: int
    type: int

    @property
    def end(self) -> int:
        return self.base + self.size


@dataclass(frozen=True)
class ProcessInfo:
    pid: int
    name: str
    exe_path: str
    title: str
    working_set: int
    session_id: int

    @property
    def has_window(self) -> bool:
        return bool(self.title)

    @property
    def is_service_like(self) -> bool:
        """Session-0 processes with no window: services and system processes."""
        return self.session_id == 0 and not self.has_window

    def label(self) -> str:
        name = self.name or self.exe_path or f"pid {self.pid}"
        parts = [f"{name} (pid {self.pid})"]
        if self.title:
            parts.append(f"- {self.title}")
        if self.working_set:
            parts.append(f"[{self.working_set // (1024 * 1024):,} MB]")
        if self.is_service_like:
            parts.append("{service}")
        return "  ".join(parts)


def list_processes(include_services: bool = False) -> list[ProcessInfo]:
    """Running processes, windowed applications first, largest first."""
    titles = win32.window_titles()
    result: list[ProcessInfo] = []
    for pid in win32.enum_pids():
        if pid == 0:
            continue
        exe_path = win32.process_image_name(pid)
        name = os.path.basename(exe_path) if exe_path else ""
        if not name and pid == 4:
            name = "System"
        info = ProcessInfo(
            pid=pid,
            name=name,
            exe_path=exe_path,
            title=titles.get(pid, ""),
            working_set=win32.working_set_size(pid),
            session_id=win32.process_session_id(pid),
        )
        if info.is_service_like and not include_services:
            continue
        result.append(info)
    result.sort(key=lambda p: (not p.has_window, -p.working_set, p.name.lower()))
    return result


def find_processes(query: str, include_services: bool = True) -> list[ProcessInfo]:
    """Match a pid, an executable name or a substring of either."""
    query = query.strip()
    if not query:
        return []
    processes = list_processes(include_services=include_services)
    if query.isdigit():
        pid = int(query)
        return [p for p in processes if p.pid == pid]
    needle = query.lower()
    exact = [
        p
        for p in processes
        if p.name.lower() == needle or os.path.basename(p.exe_path).lower() == needle
    ]
    if exact:
        return exact
    if needle.endswith(".exe"):
        needle = needle[:-4]
    return [
        p
        for p in processes
        if needle in p.name.lower() or needle in p.title.lower()
    ]


class ProcessMemory:
    """Owns the handle to the target process and all reads and writes."""

    def __init__(self) -> None:
        self._handle: int | None = None
        self.pid = 0
        self.process_name = ""
        self.is_32bit = False

    # -- lifecycle ---------------------------------------------------------

    @property
    def is_attached(self) -> bool:
        return bool(self._handle)

    def attach(self, pid: int) -> None:
        self.detach()
        win32.enable_debug_privilege()

        access = (
            win32.PROCESS_QUERY_INFORMATION
            | win32.PROCESS_VM_OPERATION
            | win32.PROCESS_VM_READ
            | win32.PROCESS_VM_WRITE
        )
        handle = win32.kernel32.OpenProcess(access, False, pid)
        if not handle:
            raise ProcessError(
                win32.last_error_message(
                    f"OpenProcess failed for pid {pid}. Run as administrator; "
                    "protected or higher-integrity processes cannot be opened"
                )
            )
        self._handle = handle
        self.pid = pid
        self.is_32bit = win32.is_wow64_process(handle)

        path = win32.process_image_name(pid)
        self.process_name = os.path.basename(path) if path else f"pid-{pid}"

    def detach(self) -> None:
        if self._handle:
            win32.kernel32.CloseHandle(self._handle)
        self._handle = None
        self.pid = 0
        self.process_name = ""
        self.is_32bit = False

    def close(self) -> None:
        self.detach()

    def __enter__(self) -> "ProcessMemory":
        return self

    def __exit__(self, *exc) -> None:
        self.close()

    def is_alive(self) -> bool:
        return self.detach_if_dead() is None and self.is_attached

    def detach_if_dead(self) -> int | None:
        """Returns the exit code when the target has gone, otherwise None."""
        if not self._handle:
            return None
        code = wintypes.DWORD()
        ok = win32.kernel32.GetExitCodeProcess(self._handle, ctypes.byref(code))
        if ok and code.value != 259:  # STILL_ACTIVE
            self.detach()
            return int(code.value)
        return None

    # -- regions -----------------------------------------------------------

    def enumerate_regions(self, include_mapped: bool = False) -> list[MemRegion]:
        if not self._handle:
            raise ProcessError("Not attached to a process.")

        low, high = win32.system_address_range()
        if self.is_32bit:
            high = min(high, 0xFFFFFFFF)

        regions: list[MemRegion] = []
        address = low
        mbi = win32.MEMORY_BASIC_INFORMATION()
        mbi_size = ctypes.sizeof(mbi)

        while address < high:
            written = win32.kernel32.VirtualQueryEx(
                self._handle, address, ctypes.byref(mbi), mbi_size
            )
            if not written:
                break
            size = int(mbi.RegionSize)
            if size <= 0:
                break

            protect = int(mbi.Protect)
            writable = (protect & 0xFF) in win32.WRITABLE_PROTECTIONS
            usable = (
                mbi.State == win32.MEM_COMMIT
                and not (protect & win32.PAGE_GUARD)
                and (protect & 0xFF) != win32.PAGE_NOACCESS
                and writable
                and (include_mapped or mbi.Type != win32.MEM_MAPPED)
            )
            if usable:
                regions.append(
                    MemRegion(
                        base=int(mbi.BaseAddress),
                        size=size,
                        protect=protect,
                        type=int(mbi.Type),
                    )
                )

            next_address = int(mbi.BaseAddress) + size
            if next_address <= address:
                break
            address = next_address

        return regions

    # -- I/O ---------------------------------------------------------------

    def read(self, address: int, size: int) -> bytes | None:
        """Reads up to size bytes; None when the whole read fails."""
        if not self._handle or size <= 0:
            return None
        buffer = ctypes.create_string_buffer(size)
        got = win32.SIZE_T(0)
        if not win32.kernel32.ReadProcessMemory(
            self._handle, address, buffer, size, ctypes.byref(got)
        ):
            return None
        return buffer.raw[: got.value]

    def write(self, address: int, data: bytes) -> bool:
        if not self._handle or not data:
            return False
        buffer = (ctypes.c_char * len(data)).from_buffer_copy(data)
        written = win32.SIZE_T(0)
        if win32.kernel32.WriteProcessMemory(
            self._handle, address, buffer, len(data), ctypes.byref(written)
        ) and written.value == len(data):
            return True

        # Some pages are writable only after protection is lifted; restore it after.
        old = wintypes.DWORD()
        if not win32.kernel32.VirtualProtectEx(
            self._handle,
            address,
            len(data),
            win32.PAGE_EXECUTE_READWRITE,
            ctypes.byref(old),
        ):
            return False
        try:
            written = win32.SIZE_T(0)
            return bool(
                win32.kernel32.WriteProcessMemory(
                    self._handle, address, buffer, len(data), ctypes.byref(written)
                )
                and written.value == len(data)
            )
        finally:
            ignored = wintypes.DWORD()
            win32.kernel32.VirtualProtectEx(
                self._handle, address, len(data), old.value, ctypes.byref(ignored)
            )
