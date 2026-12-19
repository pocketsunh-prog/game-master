"""Screen capture for the MCP tools, using Win32 GDI directly.

No Pillow needed: BitBlt copies the screen into a DIB and the pixels are
encoded as PNG with zlib. Works on Windows 10/11 from a normal process (the
process must be elevated only when targeting elevated windows).
"""

from __future__ import annotations

import base64
import ctypes
import os
import struct
import tempfile
import time
import zlib
from ctypes import wintypes
from dataclasses import dataclass
from pathlib import Path

if os.name != "nt":
    raise ImportError("Game Master screen capture only runs on Windows.")

try:
    import numpy as np
except ImportError:  # pragma: no cover - numpy is a package dependency
    np = None  # type: ignore[assignment]


class ScreenCaptureError(RuntimeError):
    pass


@dataclass
class Capture:
    path: Path
    x: int
    y: int
    width: int
    height: int
    png: bytes

    @property
    def base64(self) -> str:
        return base64.b64encode(self.png).decode("ascii")

    def summary(self) -> dict:
        return {
            "path": str(self.path),
            "x": self.x,
            "y": self.y,
            "width": self.width,
            "height": self.height,
            "bytes": len(self.png),
        }


class _BITMAPINFOHEADER(ctypes.Structure):
    _fields_ = [
        ("biSize", wintypes.DWORD),
        ("biWidth", wintypes.LONG),
        ("biHeight", wintypes.LONG),
        ("biPlanes", wintypes.WORD),
        ("biBitCount", wintypes.WORD),
        ("biCompression", wintypes.DWORD),
        ("biSizeImage", wintypes.DWORD),
        ("biXPelsPerMeter", wintypes.LONG),
        ("biYPelsPerMeter", wintypes.LONG),
        ("biClrUsed", wintypes.DWORD),
        ("biClrImportant", wintypes.DWORD),
    ]


_WNDENUMPROC = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

user32 = ctypes.WinDLL("user32", use_last_error=True)
gdi32 = ctypes.WinDLL("gdi32", use_last_error=True)

user32.GetDC.argtypes = [wintypes.HWND]
user32.GetDC.restype = wintypes.HDC
user32.ReleaseDC.argtypes = [wintypes.HWND, wintypes.HDC]
user32.ReleaseDC.restype = ctypes.c_int
user32.GetSystemMetrics.argtypes = [ctypes.c_int]
user32.GetSystemMetrics.restype = ctypes.c_int
user32.EnumWindows.argtypes = [_WNDENUMPROC, wintypes.LPARAM]
user32.EnumWindows.restype = wintypes.BOOL
user32.IsWindowVisible.argtypes = [wintypes.HWND]
user32.IsWindowVisible.restype = wintypes.BOOL
user32.GetWindowTextLengthW.argtypes = [wintypes.HWND]
user32.GetWindowTextLengthW.restype = ctypes.c_int
user32.GetWindowTextW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
user32.GetWindowTextW.restype = ctypes.c_int
user32.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.DWORD)]
user32.GetWindowThreadProcessId.restype = wintypes.DWORD
user32.GetClientRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
user32.GetClientRect.restype = wintypes.BOOL
user32.ClientToScreen.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.POINT)]
user32.ClientToScreen.restype = wintypes.BOOL
user32.GetForegroundWindow.restype = wintypes.HWND

gdi32.CreateCompatibleDC.argtypes = [wintypes.HDC]
gdi32.CreateCompatibleDC.restype = wintypes.HDC
gdi32.CreateCompatibleBitmap.argtypes = [wintypes.HDC, ctypes.c_int, ctypes.c_int]
gdi32.CreateCompatibleBitmap.restype = wintypes.HBITMAP
gdi32.SelectObject.argtypes = [wintypes.HDC, wintypes.HGDIOBJ]
gdi32.SelectObject.restype = wintypes.HGDIOBJ
gdi32.BitBlt.argtypes = [
    wintypes.HDC,
    ctypes.c_int,
    ctypes.c_int,
    ctypes.c_int,
    ctypes.c_int,
    wintypes.HDC,
    ctypes.c_int,
    ctypes.c_int,
    wintypes.DWORD,
]
gdi32.BitBlt.restype = wintypes.BOOL
gdi32.GetDIBits.argtypes = [
    wintypes.HDC,
    wintypes.HBITMAP,
    wintypes.UINT,
    wintypes.UINT,
    wintypes.LPVOID,
    ctypes.POINTER(_BITMAPINFOHEADER),
    wintypes.UINT,
]
gdi32.GetDIBits.restype = ctypes.c_int
gdi32.DeleteObject.argtypes = [wintypes.HGDIOBJ]
gdi32.DeleteObject.restype = wintypes.BOOL
gdi32.DeleteDC.argtypes = [wintypes.HDC]
gdi32.DeleteDC.restype = wintypes.BOOL

_SRCCOPY = 0x00CC0020
_CAPTUREBLT = 0x40000000
_DIB_RGB_COLORS = 0
_SM_XVIRTUALSCREEN = 76
_SM_YVIRTUALSCREEN = 77
_SM_CXVIRTUALSCREEN = 78
_SM_CYVIRTUALSCREEN = 79

_dpi_done = False


def _enable_dpi_awareness() -> None:
    """Capture physical pixels on scaled displays."""
    global _dpi_done
    if _dpi_done:
        return
    _dpi_done = True
    try:
        # PROCESS_PER_MONITOR_DPI_AWARE = 2
        ctypes.windll.shcore.SetProcessDpiAwareness(2)
    except Exception:
        try:
            user32.SetProcessDPIAware()
        except Exception:
            pass


def encode_png(width: int, height: int, bgra: bytes) -> bytes:
    """Encodes top-down BGRA pixels as an 8-bit RGB PNG."""
    expected = width * height * 4
    if len(bgra) < expected:
        raise ScreenCaptureError("pixel buffer is smaller than the image")
    if np is not None:
        arr = np.frombuffer(bgra, dtype=np.uint8, count=expected).reshape(height, width, 4)
        rgb = arr[:, :, [2, 1, 0]]
        rows = np.zeros((height, 1 + width * 3), dtype=np.uint8)
        rows[:, 1:] = rgb.reshape(height, width * 3)
        raw = rows.tobytes()
    else:  # pragma: no cover - fallback when numpy is absent
        chunks = bytearray()
        for y in range(height):
            row = bgra[y * width * 4 : (y + 1) * width * 4]
            out = bytearray(1 + width * 3)
            out[0] = 0
            for x in range(width):
                b, g, r = row[x * 4], row[x * 4 + 1], row[x * 4 + 2]
                out[1 + x * 3 : 4 + x * 3] = bytes((r, g, b))
            chunks.extend(out)
        raw = bytes(chunks)

    def chunk(tag: bytes, data: bytes) -> bytes:
        crc = zlib.crc32(tag + data) & 0xFFFFFFFF
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)

    ihdr = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", ihdr)
        + chunk(b"IDAT", zlib.compress(raw, 6))
        + chunk(b"IEND", b"")
    )


def _client_rect(hwnd) -> tuple[int, int, int, int] | None:
    rect = wintypes.RECT()
    if not user32.GetClientRect(hwnd, ctypes.byref(rect)):
        return None
    width = rect.right - rect.left
    height = rect.bottom - rect.top
    if width <= 0 or height <= 0:
        return None
    point = wintypes.POINT(0, 0)
    if not user32.ClientToScreen(hwnd, ctypes.byref(point)):
        return None
    return point.x, point.y, width, height


def window_pids() -> dict[int, list[tuple[int, str]]]:
    """pid -> [(hwnd, title)] for visible, titled top-level windows."""
    result: dict[int, list[tuple[int, str]]] = {}

    def callback(hwnd, _lparam):
        if not user32.IsWindowVisible(hwnd):
            return True
        length = user32.GetWindowTextLengthW(hwnd)
        if length <= 0:
            return True
        buffer = ctypes.create_unicode_buffer(length + 1)
        user32.GetWindowTextW(hwnd, buffer, length + 1)
        pid = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        if pid.value:
            result.setdefault(int(pid.value), []).append((int(hwnd), buffer.value.strip()))
        return True

    user32.EnumWindows(_WNDENUMPROC(callback), 0)
    return result


def window_rect_for_pid(pid: int) -> tuple[int, int, int, int]:
    """Client-area rect of the largest visible window owned by pid."""
    candidates = window_pids().get(pid, [])
    best: tuple[int, tuple[int, int, int, int]] | None = None
    for hwnd, _title in candidates:
        rect = _client_rect(hwnd)
        if rect is None:
            continue
        area = rect[2] * rect[3]
        if best is None or area > best[0]:
            best = (area, rect)
    if best is None:
        raise ScreenCaptureError(
            f"No visible window found for pid {pid}. "
            "The game may be minimized or drawing through a full-screen overlay."
        )
    return best[1]


def foreground_rect() -> tuple[int, int, int, int]:
    hwnd = user32.GetForegroundWindow()
    if not hwnd:
        raise ScreenCaptureError("There is no foreground window to capture.")
    rect = _client_rect(hwnd)
    if rect is None:
        raise ScreenCaptureError("The foreground window has no client area.")
    return rect


def virtual_screen_rect() -> tuple[int, int, int, int]:
    x = user32.GetSystemMetrics(_SM_XVIRTUALSCREEN)
    y = user32.GetSystemMetrics(_SM_YVIRTUALSCREEN)
    width = user32.GetSystemMetrics(_SM_CXVIRTUALSCREEN)
    height = user32.GetSystemMetrics(_SM_CYVIRTUALSCREEN)
    if width <= 0 or height <= 0:
        width = user32.GetSystemMetrics(0)  # SM_CXSCREEN
        height = user32.GetSystemMetrics(1)  # SM_CYSCREEN
        x, y = 0, 0
    if width <= 0 or height <= 0:
        raise ScreenCaptureError("Could not determine the screen size.")
    return x, y, width, height


def default_screenshot_dir() -> Path:
    return Path(tempfile.gettempdir()) / "gamemaster-mcp" / "screens"


def parse_region(region) -> tuple[int, int, int, int]:
    """Accepts [x, y, w, h] or {"x":..,"y":..,"width":..,"height":..}."""
    if isinstance(region, dict):
        try:
            x = int(region.get("x", 0))
            y = int(region.get("y", 0))
            width = int(region.get("width", region.get("w", 0)))
            height = int(region.get("height", region.get("h", 0)))
        except (TypeError, ValueError):
            raise ScreenCaptureError("region contains a non-integer value") from None
    elif isinstance(region, (list, tuple)) and len(region) == 4:
        try:
            x, y, width, height = (int(v) for v in region)
        except (TypeError, ValueError):
            raise ScreenCaptureError("region contains a non-integer value") from None
    else:
        raise ScreenCaptureError(
            "region must be [x, y, width, height] or "
            '{"x":..,"y":..,"width":..,"height":..}'
        )
    if width <= 0 or height <= 0:
        raise ScreenCaptureError("region width and height must be positive")
    if width > 20000 or height > 20000:
        raise ScreenCaptureError("region is too large")
    return x, y, width, height


def _grab(x: int, y: int, width: int, height: int) -> bytes:
    """Returns top-down BGRA bytes for the given screen rectangle."""
    screen_dc = user32.GetDC(0)
    if not screen_dc:
        raise ScreenCaptureError("GetDC failed")
    mem_dc = None
    bitmap = None
    old = None
    try:
        mem_dc = gdi32.CreateCompatibleDC(screen_dc)
        if not mem_dc:
            raise ScreenCaptureError("CreateCompatibleDC failed")
        bitmap = gdi32.CreateCompatibleBitmap(screen_dc, width, height)
        if not bitmap:
            raise ScreenCaptureError("CreateCompatibleBitmap failed")
        old = gdi32.SelectObject(mem_dc, bitmap)
        if not gdi32.BitBlt(
            mem_dc, 0, 0, width, height, screen_dc, x, y, _SRCCOPY | _CAPTUREBLT
        ):
            raise ScreenCaptureError("BitBlt failed while copying the screen")
        gdi32.SelectObject(mem_dc, old)
        old = None

        header = _BITMAPINFOHEADER()
        header.biSize = ctypes.sizeof(_BITMAPINFOHEADER)
        header.biWidth = width
        header.biHeight = -height  # negative: top-down rows
        header.biPlanes = 1
        header.biBitCount = 32
        header.biCompression = 0  # BI_RGB
        buffer = ctypes.create_string_buffer(width * height * 4)
        lines = gdi32.GetDIBits(
            mem_dc, bitmap, 0, height, ctypes.cast(buffer, wintypes.LPVOID),
            ctypes.byref(header), _DIB_RGB_COLORS,
        )
        if lines != height:
            raise ScreenCaptureError("GetDIBits returned an unexpected row count")
        return buffer.raw[: width * height * 4]
    finally:
        if old:
            gdi32.SelectObject(mem_dc, old)
        if bitmap:
            gdi32.DeleteObject(bitmap)
        if mem_dc:
            gdi32.DeleteDC(mem_dc)
        user32.ReleaseDC(0, screen_dc)


def capture(
    region=None,
    pid: int | None = None,
    foreground: bool = False,
    path: str | os.PathLike | None = None,
) -> Capture:
    """Captures the screen (or a window client area / region) to a PNG file."""
    _enable_dpi_awareness()
    if region is not None:
        x, y, width, height = parse_region(region)
    elif foreground:
        x, y, width, height = foreground_rect()
    elif pid is not None:
        x, y, width, height = window_rect_for_pid(pid)
    else:
        x, y, width, height = virtual_screen_rect()

    bgra = _grab(x, y, width, height)
    png = encode_png(width, height, bgra)

    if path:
        target = Path(path).expanduser()
    else:
        directory = default_screenshot_dir()
        stamp = time.strftime("%Y%m%d-%H%M%S")
        millis = int((time.time() % 1) * 1000)
        target = directory / f"screen-{stamp}-{millis:03d}.png"
    target.parent.mkdir(parents=True, exist_ok=True)
    try:
        target.write_bytes(png)
    except OSError as exc:
        raise ScreenCaptureError(f"Cannot write {target}: {exc}") from exc
    return Capture(
        path=target.resolve(),
        x=x,
        y=y,
        width=width,
        height=height,
        png=png,
    )
