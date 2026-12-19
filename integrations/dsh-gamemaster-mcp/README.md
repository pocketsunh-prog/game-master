# Game Master MCP — DeepSeek Harness bundle

A configuration-only DSH bundle that connects the Game Master stdio MCP server
(`python/mcp_server.py`) as the server `gamemaster`, exposing its 23 tools to the
agent as `mcp__gamemaster__*`.

## Install

- In DSH: **Plugins** → **Add plugin** → select this directory, or run
  `plugin_manager install_bundle` with this absolute directory as the target.
- The bundle becomes active immediately (`application: applied`); no DSH restart
  is needed.
- The plugin's detail page shows `docs/DETAIL.md`; the Plugin Manager row shows
  the localized title/description from `locale/en.json` and `locale/zh.json`.

## Machine-specific paths

`cordis.patch.yml` points at this checkout and the local Python install:

- `D:/dev/game-master/python/mcp_server.py` (this repository)
- `C:/Python314/python.exe`
- `PYTHONPATH` for `numpy` under
  `C:/Users/Daniel/AppData/Roaming/Python/Python314/site-packages`
- `APPDATA` for `%APPDATA%\GameMaster\config.json`

Adjust these four values when installing the bundle on another machine.

## Related

- MCP server docs: `../../python/README.md`
- Tools: `list_processes`, `attach_process`, `first_scan`, `next_scan`,
  `get_results`, `nearby`, `hexdump`, `write_value`, `apply_edits`,
  `capture_screen`, `ocr_screen`, `analyze_screen`, `ai_plan`, `ai_scan`,
  `ai_next`, and more.
