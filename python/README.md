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
