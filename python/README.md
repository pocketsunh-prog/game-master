# Game Master (Python)

A port of the C# memory scanner with one addition: **AI scan**. Describe what
you can see in the game in plain language, and DeepSeek proposes the scan — an
array of adjacent stats, the value type, the order to try them — and the app
runs it. The manual scan loop, saved addresses, freezing, nearby memory and hex
dump are all here too.

![Game Master (Python): attached to the practice target, one array hit and a saved address](screenshot.png)

## What it can do

- **Scan** for `byte`, `int16`, `int32`, `int64`, `float` and `double`, aligned
  or byte-by-byte, optionally including file-backed memory.
- **Array scans**: `10, 20, 30` finds a contiguous record, which is how you
  pin down a whole struct in one pass.
- **Filter**: exact, increased, decreased, changed, unchanged.
- **Write and freeze**: overwrite a hit, bookmark it, keep re-writing it ~10x/s.
- **Nearby values** and a **raw hex dump** around any address.
- **Saved addresses per process**, persisted as JSON under
  `%APPDATA%\GameMaster\saves`.
- **AI scan** (`ai scan`, `ai next`, the GUI's description box): DeepSeek turns
  a description into a read-only scan plan and, later, picks the right filter
  for how the number changed.
- **MCP server** (`mcp_server.py`): lets an AI assistant capture the screen,
  read the game with a vision model or Windows OCR, scan the process and edit
  values — e.g. set all of a player's abilities to max.
- Three front ends: **CLI**, **REPL**, **tkinter GUI**.

## Requirements

- Windows 10 or 11, 64-bit.
- Python 3.10+ with `numpy` (the only third-party package).
- Administrator rights for most games: start the terminal or Python **as
  administrator**. A normal process cannot open a game or a service process.

```
cd python
pip install -r requirements.txt
```

Or install it as a command: `pip install -e .` and then run `gamemaster ...`.

## Quick start

```
python -m gamemaster list                 # windowed apps first
python -m gamemaster scan --process chrome --value 4200
python -m gamemaster repl --process chrome
python -m gamemaster gui                   # the window
```

`gamemaster.bat` and `GameMaster-GUI.bat` wrap those two entry points, so you
can double-click the GUI one.

Practice without a game: start `..\bin\DummyTarget.exe` (built by `build.bat`)
and scan for `1000`, `100.5`, or the array `75,100,30,120,4200`.

## AI scan setup

1. Write a config template:

   ```
   python -m gamemaster config init
   ```

   That creates `%APPDATA%\GameMaster\config.json`:

   ```json
   {
     "deepseek": {
       "api_key": "sk-your-key-here",
       "model": "deepseek-chat",
       "base_url": "https://api.deepseek.com",
       "timeout_seconds": 60,
       "temperature": 0
     }
   }
   ```

2. Put your DeepSeek API key in `api_key`. `config.example.json` in this
   folder shows the same shape.
3. Check it: `python -m gamemaster config show` (the key is masked).

Config search order, first hit wins:

1. `--config PATH` (put it **before** the subcommand:
   `python -m gamemaster --config my.json ai scan ...`)
2. `GAMEMASTER_CONFIG` environment variable
3. `./config.json` in the current directory
4. `%APPDATA%\GameMaster\config.json`

`DEEPSEEK_API_KEY`, `GAMEMASTER_MODEL` and `GAMEMASTER_BASE_URL` override the
file, so CI or a one-off run can avoid writing the key to disk:

```
set DEEPSEEK_API_KEY=sk-...
python -m gamemaster ai scan --process chrome --describe "gold 4200, ammo 30/120"
```

### Using AI scan

```
python -m gamemaster ai plan --describe "gold 4200, ammo 30 out of 120, health 75/100"
python -m gamemaster ai scan --process chrome --describe "gold 4200, ammo 30/120"
python -m gamemaster ai scan --process chrome --describe "..." --plan-only
```

`ai plan` prints what the model would do; `ai scan` also attaches and runs the
first attempt, falling back to the next attempt when it finds nothing:

```
DeepSeek scan plan:
One contiguous player record.
  1. array int32 [75, 100, 30, 120, 4200] - health/max, ammo/max, gold
  assumption: int32
  assumption: fields are adjacent in memory
  next: spend gold in game

Attempt 1: array int32 [75, 100, 30, 120, 4200]
Found: 1  (type int32)
  1  0x0000038C3458  75, 100, 30, 120, 4200
```

After the values change in-game, ask for the next filter:

```
> ai next spent 50 gold, now 4150
AI filter: exact = 4150 (the player gives the new number)
```

Or from the GUI: type the description in the **AI scan** box and press
**AI scan**, then **AI Next** as the value moves.

**Safety.** The model only ever returns value types, numbers and filter names.
Its answer is validated against the type's range, and nothing it says is used
as an address or a write. A bad plan wastes a scan; it cannot corrupt the game.
The API key is read only from your config/env and is never printed.

## MCP server (AI agent: capture screen -> analyze -> edit)

`python\mcp_server.py` is a stdio **Model Context Protocol** server that exposes
Game Master to an AI assistant (Claude Desktop, Claude Code, Cursor, DeepSeek
Harness, any MCP client). The assistant can look at the game screen, read the
numbers and stats with a vision model or Windows OCR, find them in memory and
edit them — for example "set all of this player's abilities to max".

It needs no extra packages: the same `numpy` plus the standard library as the
scanner.

### Connect

Add the server to your MCP client. For JSON-configured clients (Claude Desktop,
Claude Code `.mcp.json`, Cursor):

```json
{
  "mcpServers": {
    "gamemaster": {
      "command": "python",
      "args": ["D:\\dev\\game-master\\python\\mcp_server.py"]
    }
  }
}
```

[`mcp.example.json`](mcp.example.json) is the same file. `gamemaster-mcp.bat` is
a convenience launcher for clients that prefer a command over args.

For **DeepSeek Harness (DSH)**, a configuration-only bundle inserts the built-in
MCP client (`@deepseek-ai/dsh-mcp-client`):

```yaml
- insert:
    - id: gamemaster-mcp
      name: '@deepseek-ai/dsh-mcp-client'
      config:
        serverName: gamemaster
        transport: stdio
        command: python
        args:
          - D:\dev\game-master\python\mcp_server.py
        cwd: D:\dev\game-master\python
        failOnStartupError: true
```

Run the MCP client (or at least the Python process) **as administrator** when
the game runs elevated; otherwise `OpenProcess` fails as with every Game Master
front end.

### Tools

| Group | Tools |
| --- | --- |
| Process / session | `list_processes`, `session_status`, `attach_process`, `detach_process`, `set_type` |
| Scan | `first_scan`, `next_scan`, `get_results`, `nearby`, `hexdump` |
| Edit | `write_value`, `apply_edits` (batch, `dry_run`), `save_address`, `list_saved`, `write_saved`, `freeze_saved`, `remove_saved` |
| Screen / AI | `capture_screen`, `ocr_screen`, `analyze_screen`, `ai_plan`, `ai_scan`, `ai_next` |

- `capture_screen` returns the PNG both as an **MCP image content block** (so a
  multimodal client model can look at it directly) and as a saved file. By
  default (`window: "auto"`) it captures the attached process's main window
  client area; `window: "screen"` captures the whole virtual desktop, or pass a
  pid/name/title or `region: [x, y, w, h]`.
- `ocr_screen` reads on-screen text with Windows' built-in OCR (through
  PowerShell; no extra software). Useful for UI labels even when the model
  cannot see images.
- `analyze_screen` asks a vision model about the screenshot and returns its
  analysis plus the image. If no vision model is configured, it falls back to
  OCR. The `[vision]` model is any OpenAI-compatible multimodal endpoint:

  ```json
  "vision": {
    "api_key": "",
    "model": "",
    "base_url": "",
    "timeout_seconds": 60
  }
  ```

  Leave `api_key` / `base_url` empty to inherit `deepseek.api_key` /
  `deepseek.base_url`; set `model` to a vision-capable model (for example
  `gpt-4o-mini` with `base_url` `https://api.openai.com/v1` and its own key).
  Environment overrides: `GAMEMASTER_VISION_MODEL`, `GAMEMASTER_VISION_API_KEY`,
  `GAMEMASTER_VISION_BASE_URL`, `GAMEMASTER_VISION_TIMEOUT`.
- `ai_plan`, `ai_scan`, `ai_next` are the DeepSeek scan planner as MCP tools;
  they use the same `deepseek` config as the CLI.

### Example: "update all ability to max" (a real session)

Prompt (with the player screen open in PCSX2WX):

> Update all of this player's abilities to max.

| Before | After |
| --- | --- |
| ![范加克's ability radar before: partly filled](mcp-before.png) | ![After the edit: the ability hexagon is completely filled](mcp-after.png) |

The assistant did this with the MCP tools:

1. `list_processes` → `3052  PCSX2WX.exe  …`; `attach_process {"process": "3052"}`.
2. `capture_screen {}` → the 1004×579 window above: 范加克, GK, 10, 28岁,
   190cm, 左脚, 巴西, 7700万, and the ABILITY radar.
3. Located the live player record. The game is *J-League Pro Soccer Club o
   Tsukurou! 04*: the my-team table starts at EE guest `0x7051E0` (0x240-byte
   records), so player #19 (id 8700) is guest `0x707CA0` → host `0x20707CA0`,
   with the EE RAM host base `0x20000000` seen in this run. At record+4 are 64
   ability entries of 6 bytes: `u16 current`, `u16 current_max`, `u16 max`
   (ability exp — the game turns the exp into the level shown on the radar).
   The six radar values computed from `current` matched the screenshot
   (levels 19 / 51 / 47 / 42 / 49 / 39).
4. Preview, then write — `apply_edits` with 96 edits, all like this one:

   ```json
   {"address": "0x0000000020707CA4", "type": "int32", "value": -1}
   ```

   The addresses run from `0x20707CA4` to `0x20707E20` in steps of 4. A
   `dry_run: true` call returned `applied: 96, failed: 0`; the same call with
   `dry_run: false` did the write. `-1` as int32 is `0xFFFFFFFF`, so each write
   fills two `u16` fields; the 64 × 3 × 2 = 384 bytes became all `0xFFFF` =
   65535 = level 100 (current, current_max and max — no growth cap left).
5. `hexdump {"address": "0x20707CA4", "rows": 24}` → every byte `FF`.
6. `capture_screen {}` again → the full hexagon above, ODC bars full and the
   description “可以说到达神的领域了。现在正是成长的巅峰期。”

The host addresses above are from that one run (and depend on the emulator's
allocation). For another game or player, find the values with `first_scan` /
`next_scan` / `nearby` — or let the client follow the `maximize-game-stats`
prompt (offered by the server as an MCP prompt). Every write goes through the
typed, range-checked `write_value` / `apply_edits`; the server never picks
addresses itself. The prompt asks the client to confirm before writing.

### Server details

- Protocol: MCP stdio, newline-delimited JSON-RPC 2.0; supported protocol
  versions 2024-11-05 through 2025-11-25 (`2025-06-18` default). Capabilities:
  `tools` and `prompts`.
- Tools are annotated (`readOnlyHint` for inspection, `destructiveHint` for
  writes) so clients can prompt for confirmation.
- Screenshots are saved under `%TEMP%\gamemaster-mcp\screens` unless `path` is
  given. The server only captures when asked; `analyze_screen` also returns the
  image to the client by default (`include_image: false` to omit it).
- `GAMEMASTER_DATA_DIR` overrides the data directory (`%APPDATA%\GameMaster`)
  for config, saves and screenshot defaults — handy for portable or sandboxed
  runs.
- Unknown tool or execution errors are returned as MCP tool results with
  `isError: true`; the stdio loop keeps running.

## REPL commands

| Command | Meaning |
| --- | --- |
| `attach <name\|pid>` | switch target |
| `type <int32\|int64\|float\|double\|int16\|byte>` | value type for the next scans |
| `scan <v[,v2,...]>` | first scan (commas = contiguous array) |
| `next <filter> [value]` | narrow the current results |
| `list [n]` | show results (`n` default 20) |
| `write <row> <value>` | write a result and bookmark it |
| `save <row> [label]` | bookmark without writing |
| `saved` | show the saved table (`*` = frozen) |
| `freeze <row> [on\|off]` | toggle a saved address |
| `ws <row> <value>` | write a saved address |
| `del <row>`, `clear` | remove saved rows |
| `nearby <row\|0xADDR> [slots]` | memory around an address |
| `hex <0xADDR> [rows]` | raw byte dump |
| `ai plan\|scan\|next <text>` | DeepSeek-assisted scan |
| `help`, `quit` | |

## CLI reference

| Command | Purpose |
| --- | --- |
| `list [--all] [--limit N] [--json]` | running processes |
| `scan --process P --value V [--type T] [--unaligned] [--mapped] [--limit N] [--json]` | one-shot scan |
| `ai plan --describe TEXT [--process P]` | print a plan |
| `ai scan --process P --describe TEXT [--plan-only] [--limit N]` | plan and scan |
| `repl --process P` | interactive session |
| `gui` | tkinter window |
| `config show\|path\|init [--path P] [--force]` | configuration |
| `--config PATH`, `--version` | global options |

Exit codes: `0` success, `1` a handled error (bad key, process not found,
invalid value), `130` interrupted.

## Differences from the C# build

- Extra value types: `byte`, `int16`, `double` (the C# app has int32/int64/float).
- Saved addresses live in `%APPDATA%\GameMaster\saves` as JSON instead of XML
  next to the exe, so a read-only install still persists.
- The Python build is not code-signed and has no admin manifest: launch it from
  an elevated terminal (or "Run as administrator") when scanning a game.
- AI scan exists only in the Python build.
- An array row is one address with several typed values. Writing or bookmarking
  it touches the first element; an exact `ai next` needs every element, while
  relative filters compare the first.

## Tests

```
cd python
python -m unittest discover -s tests -v
```

- `test_scanner.py` - scans and filters against an in-memory fake.
- `test_planner.py` - plan validation, repair and filter decisions, with a fake
  model.
- `test_ai.py` - the HTTP client against a local mock server (401, retries,
  fenced JSON).
- `test_config.py` / `test_saves.py` - config precedence and the saved table.
- `test_e2e.py` - attaches to `bin\DummyTarget.exe`, scans, filters, writes and
  checks the target's own output (skipped when the exe is not built).
- `test_screenshot.py` - PNG encoding and a real region capture (skipped
  without a desktop).
- `test_mcp_server.py` - MCP handshake, 23 tools, prompts, a stdio workflow that
  scans/edits `DummyTarget.exe` through the server (including bulk edits that
  reach the target), `capture_screen`, OCR, and `ai_plan`/`analyze_screen`
  against a mock AI server plus the OCR fallback.

Run everything with `cd python && python -m unittest discover -s tests`.

## Troubleshooting

- **OpenProcess failed / access denied**: run the terminal as administrator; a
  higher-integrity game cannot be opened from a lower-integrity process.
- **401 from DeepSeek**: the key is wrong or revoked. `config show` masks it, so
  re-copy it and use `config init --force` or `DEEPSEEK_API_KEY`.
- **402**: the DeepSeek account has no balance.
- **AI scan is off**: no config file found where the app looked; `config path`
  lists the search path.
- **Slow scans**: use the aligned fast scan (default); unaligned scans every byte
  offset and is ~4x slower for 4-byte types. Include mapped memory only when
  needed.
