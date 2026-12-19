# Game Master

A Cheat-Engine-style memory scanner for Windows. Attach to a running game, search for a
value, keep filtering as the value changes in-game until one address survives, then click it
and overwrite the value — optionally freezing it so the game can't change it back.

Single WinForms app, no dependencies, no SDK required. One 56 KB exe.
There is also a [Python port with DeepSeek **AI scan**](python/README.md).

## Download

**[Download the latest release →](https://github.com/pocketsunh-prog/game-master/releases/latest)**

Grab `GameMaster-vX.Y.Z-win64.zip`, unzip anywhere, and double-click `GameMaster.exe`.
No installer and nothing else to install — the zip is just the app.

| File | What it is |
| --- | --- |
| `GameMaster.exe` | the scanner. Double-click it; say **Yes** to the UAC prompt. |
| `DummyTarget.exe` | optional practice target, so you can learn the loop without a game. |
| `README.md` | this file. |

**Requirements:** Windows 10 or 11, 64-bit. Administrator rights (the app asks for them) —
without them most game processes refuse to open.

**SmartScreen:** the exe is not code-signed, so the first launch may show *"Windows protected
your PC"*. Choose **More info → Run anyway**, or [build it yourself](#build-from-source) —
it is ~1,500 lines of readable C# and the build needs nothing but Windows.

> Only builds from a tagged commit are published. Every release is produced by
> [`.github\workflows\release.yml`](.github/workflows/release.yml) running the same
> `build.bat` described below, so the download can be rebuilt from source at any time.

## Build from source

```
build.bat
```

Produces `bin\GameMaster.exe` and `bin\DummyTarget.exe`. There is no project file — the batch
script calls `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` directly.

To make a distributable zip the way a release does:

```
package.bat v1.0.0
```

That builds both exes and writes `dist\GameMaster-v1.0.0-win64.zip` containing
`GameMaster.exe`, `DummyTarget.exe` and this README. Push a tag and the same thing is built
and attached to a GitHub release automatically:

```
git tag v1.0.0
git push origin v1.0.0
```

> The in-box compiler only supports **C# 5**: no string interpolation, no `?.`, no `nameof`,
> no `async`/`await`. Keep to that when editing `src\`.

## Python version (with AI scan)

[`python\`](python/README.md) is a full port of the scanner — same scan engine
design, same saved-address/freeze/nearby workflow — plus **AI scan**: describe what you
can see in-game and DeepSeek plans the scan (value type, array order, fallbacks) and runs
it. Afterwards `ai next "spent 50 gold, now 4150"` picks the right filter.

```
cd python
pip install -r requirements.txt
python -m gamemaster list
python -m gamemaster ai scan --process chrome --describe "gold 4200, ammo 30/120"
python -m gamemaster repl --process chrome
python -m gamemaster gui
```

Give it a key once:

```
python -m gamemaster config init     # writes %APPDATA%\GameMaster\config.json
python -m gamemaster config show     # key is masked
```

The key can also come from `DEEPSEEK_API_KEY`; `model` and `base_url` live in the same
config file. The Python build adds `byte`, `int16` and `double` types, stores saves under
`%APPDATA%\GameMaster\saves`, and ships a tkinter GUI with the AI box on top. Full
reference: [`python\README.md`](python/README.md).

## Rust version (with AI scan)

[`rust\`](rust/README.md) is a native single-binary build of the same scanner — Win32 memory
access, the same scan engine, DeepSeek AI scan planning, CLI, REPL and an egui window in one
`gamemaster.exe` (no runtime to install).

```
cd rust
cargo build --release
target\release\gamemaster.exe list
target\release\gamemaster.exe ai scan --process chrome --describe "gold 4200, ammo 30/120"
target\release\gamemaster.exe gui
```

It reads the same DeepSeek config (`%APPDATA%\GameMaster\config.json` or
`DEEPSEEK_API_KEY`) and the same saved-address files as the Python build. `cargo test` runs
52 checks, including an end-to-end run against `bin\DummyTarget.exe`. Full reference:
[`rust\README.md`](rust/README.md).

## MCP server: let an AI see the game, scan it and edit it

[`python\mcp_server.py`](python/README.md) is a stdio **Model Context Protocol** server that
gives an AI assistant the whole loop: `capture_screen` returns the game window as an image,
`analyze_screen` / `ocr_screen` read the visible stats with a vision model or Windows OCR,
`first_scan` / `next_scan` / `nearby` locate them in memory, and `write_value` /
`apply_edits` change them — for example set every ability of the player on screen to its
maximum. A `maximize-game-stats` prompt describes the safe workflow (confirm targets and the
game's maximum value, preview with `dry_run` first).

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

The server shares `%APPDATA%\GameMaster\config.json` with the Python build: `deepseek` for
`ai_plan` / `ai_scan` / `ai_next` and an optional `vision` section (any OpenAI-compatible
multimodal model) for `analyze_screen`; without a vision model `analyze_screen` falls back
to Windows OCR and still returns the image. It has 23 tools plus the prompt, and needs only
the Python build's `numpy` dependency. Full tool list, DSH bundle example and the
"update all abilities to max" walkthrough: [`python\README.md`](python/README.md).

![After maxing every ability with the MCP tools: the ability radar is full](python/mcp-after.png)

A real run with PCSX2WX and *J-League Pro Soccer Club o Tsukurou! 04*: `list_processes` →
`attach_process` → `capture_screen`; the assistant found the live player record (id 8700, 64 ability
entries at record+4, 6 bytes each: `current`, `current_max`, `max` as u16 exp) → `apply_edits` dry run
96/96 → apply 96/96, turning all 384 bytes into `0xFFFF` (level 100) → `hexdump` verified → `capture_screen`
showed the full radar above (before: [`python/mcp-before.png`](python/mcp-before.png)). The tool calls and
the full walkthrough are in [`python\README.md`](python/README.md).

## Use

Run `GameMaster.exe`. It requests administrator rights — without them most game
processes refuse to open.

1. **Attach** — pick the game in the process list, hit `Attach`. The list shows windowed
   applications first (largest first), so a running game is usually at or near the top.
   Service and system processes are hidden; tick `Show service and system processes` to
   include them.
2. **First Scan** — type the value you can see in-game (gold, HP, ammo), pick the type,
   hit `First Scan`. Expect thousands of hits; that's normal. To scan for several values at
   once, separate them with commas to scan for an array of values, e.g. `10, 20, 30` means scan for array[0]=10, array[1]=20, array[2]=30 — an address matches if it equals *any*
   of the values. The same syntax works with the `Exact value` filter in Next Scan.
3. **Play, then filter** — let the value change in-game, then hit `Next Scan`:
   - `Exact value` — you can read the new number on screen
   - `Increased` / `Decreased` — the number moved but you can't read it
   - `Changed` / `Unchanged` — you only know whether it moved
4. **Repeat step 3** until the list collapses to one or a few addresses. Three or four
   passes is typical.
5. **Click a result** — a dialog opens showing the address and its live value. Type the
   new value and hit OK. It's written immediately and the address moves down into
   **Saved addresses**.
6. **Right-click a result or saved address** — opens the **Nearby values** tab, a window
   of memory either side of that address. Related values are usually neighbours in a
   struct -- ammo next to max-ammo, HP next to max-HP -- so this is how you find the
   *rest* of a record once a scan has pinned down one field of it. Each row shows its
   offset, address, value and raw hex; the browsed address is highlighted. Click any row
   to write it. You can also type any hex address directly to browse around it.
   **Right-click a row in "Nearby values"** to open the **Nearby hex viewer**, a classic
   raw byte dump (address / hex / ASCII) centred on that address -- useful for inspecting
   the uninterpreted layout of a struct.
7. **Click a saved row** to change its value again. Tick its `Freeze` box to re-write that
   value ~10×/sec so the game can't reset it; untick to leave the address alone.

Saved addresses survive `New` — they stay valid until the game restarts. `New` only clears
the scan results. The value type is locked once a scan exists; use `New` to change it.

### Saving and loading addresses

The saved-address table is written to disk automatically every time it changes (adding,
editing, removing, clearing, toggling Freeze) and when the app closes. On attaching to a
process, any addresses saved for that process in a previous session are restored silently
and reported in the status bar. Each process gets its own file under a `saves` folder next
to the executable (`saves\<process>.xml`), so bookmarks for one game never collide with
another.

The `Save` and `Load` buttons in the saved-addresses panel give explicit control. `Load`
merges: it adds saved addresses that are not already in the table and leaves existing ones
untouched (the live value is newer). Loaded entries are never auto-frozen -- you arm Freeze
yourself. All file I/O is non-fatal: a read-only install location means the table works for
the session but simply does not persist.

### Scan options

| Option | Effect |
| --- | --- |
| `Fast scan (4-byte aligned)` | On by default. Real values are nearly always 4-byte aligned; unticking scans every byte offset — much slower, far more hits. Only untick if an aligned scan finds nothing. |
| `Include mapped memory` | Off by default. Adds file-backed regions. Rarely needed, and it slows the scan. |

Only committed, writable, non-guard regions are scanned — game values always live there,
and skipping the rest is what keeps a first scan fast.

## Types

`4 Bytes (Int32)`, `Float`, `8 Bytes (Int64)`.

Float comparisons use a **0.001 tolerance** rather than exact equality — a float that looks
like `100.5` on screen is rarely bit-identical to the `100.5` you type, and `==` would
silently discard the correct address.

## Verifying it works

`bin\DummyTarget.exe` is a practice target holding an `int` (starts at 1000) and a `float`
(starts at 100.5). Keys: `+`/`-` adjust the int, `]`/`[` adjust the float, `p` prints, `q`
quits. Run it, then practice the loop above against it.

There is also an automated end-to-end check that drives the real engine against the dummy
target with no GUI:

```
build.bat test
bin\Harness.exe
```

It runs first-scan → exact filter → increased filter → unchanged filter → write → freeze for
both `Int32` and `Float`, and asserts the target's own output reflects the writes — including
that an *unfrozen* entry is left alone. Last run: all checks passed, with the candidate list
narrowing to a single address after one filter.

`bin\PerfProbe.exe` times a first scan against the largest process it can open. Measured
**~3.2 GB/s** (424 MB scanned in 132 ms), so a 4 GB game scans in a second or two.

`bin\ProcessListProbe.exe` reports the service/app split behind the dropdown and asserts
the filter behaves — that services are hidden, windowed apps survive, and the default view
is meaningfully shorter than the full list. On this machine: 265 processes, 126 shown.

`bin\SaveDataProbe.exe` verifies the save/load round-trip: byte[]/hex encoding is
reversible, a saved table reads back with every field intact, saves are isolated per
process, loading merges without duplicating addresses already present, and corrupt or
missing files are handled gracefully. Last run: all checks passed.

`bin\NearbyProbe.exe` and `bin\NearbyUiProbe.exe` verify the Nearby values tab. The first
drives the engine the way the tab does and confirms that scanning for one field of a record
exposes its neighbours -- health, max-health, ammo, max-ammo all found by browsing around a
`gold` hit, then editing `ammo` (a field the scan never saw) takes effect in the target. The
second drives the real `MainForm` via reflection and reads back what the `ListView` actually
renders, including that the browsed address is highlighted and the view scrolls to it.

The Python port has its own suite (no extra tools beyond `numpy`):

```
cd python
python -m unittest discover -s tests -v
```

It covers scans and filters against an in-memory fake, planner validation and repair, the
DeepSeek HTTP client against a local mock, config precedence, the saved table, and an
end-to-end run against `bin\DummyTarget.exe`.

> Identifying services by session 0 alone is **not** sufficient — per-user service hosts
> (`svchost -k UnistackSvcGroup` and similar) run in the interactive session. The list asks
> the Service Control Manager for the real set of service pids and falls back to the
> session check only if that query fails. The probe covers this case specifically.

## Feature ideas

Not built yet. Roughly ordered by value for the effort, so a good starting point for
contributions:

### Small wins

- **Undo last scan** — keep the last few `ScanResults` and step back when a filter was a
  mistake. The engine already returns a fresh result set per pass, so this is cheap.
- **More value types** — `Byte`, `2 Bytes (Int16)`, `Double`, and fixed-length strings.
  The scanner already works on raw bytes; only parsing, formatting and `SizeOf` care.
- **Copy / export results** — copy the selected address, or export the visible list to CSV
  to work on it outside the tool.
- **Min / max / between filters** — "value between 10 and 50", "greater than 1000". These
  often halve the number of scan passes you need.
- **Hotkeys** — toggle a freeze, or re-write a value, without alt-tabbing out of the game.
- **Remember the last process** — preselect it on launch instead of hunting the dropdown.
- **Freeze interval + "Freeze all"** — the 100 ms tick is fixed today.
- **Sort and de-duplicate results** — sort by address, and collapse the several overlapping
  hits a non-aligned scan produces for one value.

### Medium

- **Module filter and module-relative addresses** — scan only a chosen module, and save
  `address - module base` so bookmarks survive a restart for values that live in code
  (ASLR moves the module, not the offset inside it).
- **Array-of-bytes (AOB) scan with wildcards** — e.g. `48 8B ?? ?? 89` to find a signature
  rather than a value. Useful when the number you want is not unique.
- **Scan for "unknown initial value"** — first scan with no value at all, then converge with
  `Increased` / `Decreased`. Standard Cheat Engine workflow; would need to keep a value
  snapshot per hit, which `ScanResults` already does.
- **Watch list** — pin addresses outside the scan table, show live delta and min/max with
  a small sparkline, so you can see which of several candidates actually moves.
- **Save / load scan results** — dump the current candidate set to disk so a long
  narrowing session survives closing the app.
- **Write arbitrary bytes** — a "write hex" box in the nearby/hex viewer, not just typed
  numbers.

### Larger

- **Pointer scan / pointer paths** — follow a pointer chain from a static module address to
  a dynamic one, so you find the same value after a restart without scanning again. The
  single biggest gap versus Cheat Engine; needs a reverse index of pointer values, so
  memory-hungry.
- **"Find what writes this address"** — requires hardware breakpoints through a debugger
  rather than `ReadProcessMemory`, and an assembly-level disassembly view.
- **Script table** — Lua or a tiny expression language to apply a set of patches at once.
- **Dark theme and DPI polish** — the UI is a fixed Segoe UI 9pt layout today.

Have an idea that belongs here? Open an issue.

## Layout

| Path | Contents |
| --- | --- |
| `src\Native.cs` | Win32 P/Invoke: `ReadProcessMemory`, `WriteProcessMemory`, `VirtualQueryEx`, SeDebugPrivilege, service enumeration |
| `src\ProcessMemory.cs` | Attach/detach, region enumeration, reads/writes, batched re-reads |
| `src\ScanEngine.cs` | Value parsing, first scan, next-scan filters |
| `src\MainForm.cs` | Main window: process bar, scan bar, results, saved-address table, the **Nearby values** memory-neighbourhood browser, and the **Nearby hex viewer** |
| `src\ValueDialog.cs` | The modal value editor opened by clicking a row |
| `src\SaveData.cs` | Save/load the saved-address table to per-process XML files; `SavedEntry`/`SaveFile` DTOs, byte[]/hex helpers, `SaveData.Save/Load` |
| `tools\DummyTarget.cs` | Practice target (now also holds a pinned `PlayerStats` record for the nearby probe) |
| `tests\` | Harness, perf probe, process-list probe, nearby probe, nearby UI probe |
| `python\` | Python port: scanner, CLI, REPL, tkinter GUI, DeepSeek AI scan, MCP server (screen capture + AI analysis + editing), its own tests |
| `rust\` | Rust port: scanner, CLI, REPL, egui GUI, DeepSeek AI scan, its own tests |
| `build.bat` | Build with the in-box compiler; `build.bat test` also builds the probes |
| `package.bat` | Build and zip the two exes plus this README into `dist\` |
| `.github\workflows\release.yml` | Build and publish that zip on a `v*` tag |

Two implementation details are load-bearing and easy to break:

- The results list is a **virtual-mode** `ListView`. A first scan can return hundreds of
  thousands of rows; populating them any other way freezes the UI. Display is capped at
  100,000 rows, but `Found:` always reports the true total.
- Next Scan re-reads survivors in **coalesced 64 KB blocks**, not one call per address.
  With millions of candidates that's the difference between 200 ms and half a minute.

## Limits

- **Needs admin.** Protected and higher-integrity processes can't be opened at all.
- **Anti-cheat will block it.** Games with kernel anti-cheat refuse `OpenProcess`. This tool
  is for offline/single-player processes and its own dummy target.
- **No pointer scanning.** Addresses found here are usually not stable across restarts —
  after relaunching the game you have to scan again.
- **No undo.** `New` clears the results; there is no way back to the previous list.
- Scans stop at 5,000,000 hits; the counter shows `[capped]` when that happens. Scanning for
  a value like `0` will hit this — search for something more distinctive.
