"""Optional OCR of screenshots through Windows' built-in OCR engine.

``ocr.ps1`` uses Windows.Media.Ocr from PowerShell (no extra software). It is
used by ``analyze_screen`` as a fallback when no vision model is configured,
and directly by the ``ocr_screen`` MCP tool.
"""

from __future__ import annotations

import json
import os
import shutil
import subprocess
import tempfile
from pathlib import Path


class OcrError(RuntimeError):
    pass


def _powershell() -> str | None:
    if os.name != "nt":
        return None
    return shutil.which("powershell.exe") or shutil.which("powershell") or shutil.which("pwsh")


def ocr_image(path: str | os.PathLike, timeout: float = 45.0) -> dict:
    """Recognizes text in an image; returns {engine, text, lines:[{text,x,y,width,height}]}."""
    target = Path(path).expanduser().resolve()
    if not target.exists():
        raise OcrError(f"Image not found: {target}")
    shell = _powershell()
    if shell is None:
        raise OcrError("Windows OCR needs powershell.exe (Windows only).")
    script = Path(__file__).with_name("ocr.ps1")
    if not script.exists():
        raise OcrError(f"OCR helper script is missing: {script}")
    # Write the result to a UTF-8 file: console code pages mangle the JSON
    # when output is redirected.
    handle, out_name = tempfile.mkstemp(prefix="gamemaster-ocr-", suffix=".json")
    os.close(handle)
    out_path = Path(out_name)
    try:
        try:
            completed = subprocess.run(
                [
                    shell,
                    "-NoProfile",
                    "-NonInteractive",
                    "-ExecutionPolicy",
                    "Bypass",
                    "-File",
                    str(script),
                    "-Path",
                    str(target),
                    "-OutFile",
                    str(out_path),
                ],
                capture_output=True,
                timeout=timeout,
                check=False,
            )
        except subprocess.TimeoutExpired as exc:
            raise OcrError(f"OCR timed out after {timeout:.0f}s") from exc
        except OSError as exc:
            raise OcrError(f"Could not start PowerShell OCR: {exc}") from exc

        stderr = completed.stderr.decode("utf-8", "replace").strip()
        try:
            stdout = out_path.read_text(encoding="utf-8").strip()
        except OSError as exc:
            raise OcrError(f"Could not read OCR result: {exc}") from exc
    finally:
        try:
            out_path.unlink()
        except OSError:
            pass
    if not stdout:
        raise OcrError(
            f"Windows OCR returned no output (exit {completed.returncode})"
            + (f": {stderr[:300]}" if stderr else "")
        )
    try:
        data = json.loads(stdout)
    except json.JSONDecodeError as exc:
        raise OcrError(
            f"Windows OCR returned unexpected output: {stdout[:300]} ({exc})"
        ) from exc
    if isinstance(data, dict) and data.get("error"):
        raise OcrError(f"Windows OCR failed: {data['error']}")
    if not isinstance(data, dict):
        raise OcrError("Windows OCR returned an unexpected value.")
    lines = data.get("lines") or []
    return {
        "engine": str(data.get("engine") or ""),
        "text": str(data.get("text") or ""),
        "lines": lines,
    }
