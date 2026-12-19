# Game Master MCP

Connects the Game Master Python project (`D:\dev\game-master\python`) as a
stdio MCP server named `gamemaster`. The agent gets 23 tools:

- **Process**: `list_processes`, `session_status`, `attach_process`, `detach_process`, `set_type`
- **Scan**: `first_scan`, `next_scan`, `get_results`, `nearby`, `hexdump`
- **Edit**: `write_value`, `apply_edits` (batch, `dry_run`), `save_address`, `list_saved`, `write_saved`, `freeze_saved`, `remove_saved`
- **Screen / AI**: `capture_screen`, `ocr_screen`, `analyze_screen`, `ai_plan`, `ai_scan`, `ai_next`

`capture_screen` returns the attached game window (or the full screen, a region
or another process's window) as an MCP image content block. `analyze_screen`
uses the optional `[vision]` model from `%APPDATA%\GameMaster\config.json`, or
falls back to Windows OCR. `ai_*` tools use the existing DeepSeek config.

## Usage

1. Make sure the game/emulator is running (for example `PCSX2WX.exe`).
2. Ask the agent to look at the game and change a value, e.g.
   "Capture the game window, read this player's abilities and set them all to
   the maximum." The server also offers the `maximize-game-stats` prompt.
3. The agent captures the screen, analyses it, scans memory, confirms the
   addresses/values with you and writes them with `apply_edits` (preview with
   `dry_run` first).

## Requirements and limits

- Windows only; run DeepSeek Harness as administrator when the game runs
  elevated.
- Requires Python 3.10+ with `numpy` at
  `C:\Python314\python.exe` (the launch paths in `cordis.patch.yml` are fixed
  to this machine's `D:\dev\game-master` checkout and Python install).
- Writes modify the running game's memory. Only edit processes you own
  (single-player games/emulators). The agent should confirm before writing.
- Screenshots are returned to the model and saved under
  `%TEMP%\gamemaster-mcp\screens` unless a path is given.
- The server itself is in `D:\dev\game-master\python\mcp_server.py`; see
  `D:\dev\game-master\python\README.md` for the full tool reference.
