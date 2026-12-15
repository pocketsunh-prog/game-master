# Game Master (Rust)

A native, single-binary version of the memory scanner: Windows process memory
access through the Win32 API, the same scan engine design as the C# and Python
builds, **DeepSeek AI scan** planning, a scriptable CLI, a REPL and an egui
window — all in one `gamemaster.exe`.

![Game Master (Rust): attached to the practice target, an array scan found one record](screenshot.png)

## What it can do

- **Scan** for `byte`, `int16`, `int32`, `int64`, `float` and `double`, aligned
  or every byte offset, optionally including file-backed memory.
- **Array scans**: `10, 20, 30` finds a contiguous record, pinning down a whole
  struct in one pass.
- **Filters**: exact, increased, decreased, changed, unchanged.
- **Write and freeze**: overwrite a hit, bookmark it, keep re-writing it ~10x/s.
- **Nearby values** and a **raw hex dump** around any address.
- **Saved addresses per process**, persisted as JSON under
  `%APPDATA%\GameMaster\saves` (the same files the Python build uses).
- **AI scan**: describe what you see in-game; DeepSeek returns a read-only scan
  plan (value type, array order, fallbacks) and the app runs it. `ai next`
  picks the filter from how the number changed.
- **Three front ends**: CLI, REPL, GUI (`gamemaster gui`).

## Requirements

- Windows 10 or 11, 64-bit.
- A Rust toolchain (stable, MSVC target). Install with
  [rustup](https://rustup.rs/) or `winget install Rustlang.Rustup`; the Visual
  Studio Build Tools linker is needed (the C++ workload or VS with the VC tools).
- Administrator rights for most games: run the terminal (or the exe) as
  administrator. A normal process cannot open a game or a service process.

## Build

```
cd rust
cargo build --release
```

The binary is `rust\target\release\gamemaster.exe` (about 5.6 MB, GUI included).
The GUI is the default `gui` feature. For a CLI-only build that skips the egui
dependencies:

```
cargo build --release --no-default-features
```

## Quick start

```
gamemaster list                          # windowed apps first
gamemaster scan --process chrome --value 4200
gamemaster repl --process chrome
gamemaster gui                           # the window
gamemaster gui --process chrome          # attach on launch
```

Practice without a game: start `..\bin\DummyTarget.exe` (built by the C#
`build.bat`), then scan for `1000`, `100.5`, or the array `75,100,30,120,4200`.

## AI scan setup

1. Create a template config:

   ```
   gamemaster config init
   ```

   That writes `%APPDATA%\GameMaster\config.json`:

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

2. Put your DeepSeek API key in `api_key`. `config.example.json` shows the same
   shape.
3. Check it: `gamemaster config show` (the key is masked).

Config search order, first hit wins:

1. `--config PATH` (put it **before** the command:
   `gamemaster --config my.json ai scan ...`)
2. `GAMEMASTER_CONFIG` environment variable
3. `./config.json` in the current directory
4. `%APPDATA%\GameMaster\config.json`

`DEEPSEEK_API_KEY`, `GAMEMASTER_MODEL` and `GAMEMASTER_BASE_URL` override the
file:

```
set DEEPSEEK_API_KEY=sk-...
gamemaster ai scan --process chrome --describe "gold 4200, ammo 30/120"
```

The Rust build reads the same config file as the Python build, so one key in
`%APPDATA%\GameMaster\config.json` works for both.

### Using AI scan

```
gamemaster ai plan --describe "gold 4200, ammo 30 out of 120, health 75/100"
gamemaster ai scan --process chrome --describe "gold 4200, ammo 30/120"
gamemaster ai scan --process chrome --describe "..." --plan-only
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

After the values change in-game, ask for the next filter inside the REPL:

```
> ai next spent 50 gold, now 4150
AI filter: exact = 4150 (the player gives the new number)
```

Or from the GUI: type the description in the **AI scan** box and press
**AI Scan**, then **AI Next** as the value moves.

**Safety.** The model only ever returns value types, numbers and filter names.
Its answer is validated against the type's range, and nothing it says is used
as an address or a write. A bad plan wastes a scan; it cannot corrupt the game.
The API key is read only from your config/env and is never printed.

## REPL commands

| Command | Meaning |
| --- | --- |
| `attach <name\|pid>` | switch target |
| `type <int32\|int64\|float\|double\|int16\|byte>` | value type for new scans |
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
| `ai scan --process P --describe TEXT [--plan-only] [--limit N] [--unaligned] [--mapped]` | plan and scan |
| `repl --process P` | interactive session |
| `gui [--process P]` | egui window (feature `gui`, on by default) |
| `config show\|path\|init [--path P] [--force]` | configuration |
| `--config PATH`, `--version`, `--help` | global options |

Exit codes: `0` success, `1` a handled error (bad key, process not found,
invalid value).

## Tests

```
cd rust
cargo test
```

52 checks:

- `scanner` unit tests against an in-memory fake (all types, arrays, unaligned,
  caps, every filter).
- `ai` client tests against a local mock HTTP server (401, retries, fenced JSON,
  JSON-mode fallback); `planner` validation/repair tests with a fake model;
  `config` and `saves` persistence tests.
- `tests/e2e.rs` — attaches to `bin\DummyTarget.exe`, scans, filters, writes and
  checks the target's own output, plus a CLI smoke test. Returns early when the
  practice target has not been built.
- `tests/ai_e2e.rs` — a mock DeepSeek server drives an `ai scan` that finds the
  player record, `ai next` returns the filter, and a scripted REPL session saves
  a bookmark under a temporary `APPDATA`.

## Differences from the C# and Python builds

- Single native binary: no runtime, no Python/numpy, no .NET needed.
- The GUI is egui/OpenGL (the C# GUI is WinForms, the Python one is tkinter).
- The GUI's process list and title bars use the same Win32 queries; AI scan
  exists here and in the Python build, not in the C# build.
- An array row is one address with several typed values. Writing or bookmarking
  it touches the first element; an exact `ai next` needs every element, while
  relative filters compare the first.

## Troubleshooting

- **OpenProcess failed / access denied**: run the terminal as administrator; a
  higher-integrity game cannot be opened from a lower-integrity process.
- **401 from DeepSeek**: the key is wrong or revoked. `config show` masks it, so
  re-copy it and use `config init --force` or `DEEPSEEK_API_KEY`.
- **402**: the DeepSeek account has no balance.
- **AI scan is off**: no config file found where the app looked; `config path`
  lists the search path.
- **`gui` says the build has no GUI**: you built with `--no-default-features`;
  rebuild with default features (needs network on the first build to fetch
  `eframe`).
- **GUI does not open / black window**: egui uses OpenGL; update your graphics
  driver or use the CLI/REPL.
