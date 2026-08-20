# Game Master

A Cheat-Engine-style memory scanner for Windows. Attach to a running game, search for a
value, keep filtering as the value changes in-game until one address survives, then click it
and overwrite the value — optionally freezing it so the game can't change it back.

Single WinForms app, no dependencies, no SDK required. Builds with the C# compiler that
ships in the box with Windows.

## Build

```
build.bat
```

Produces `bin\GameMaster.exe` and `bin\DummyTarget.exe`. There is no project file — the batch
script calls `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` directly.

> The in-box compiler only supports **C# 5**: no string interpolation, no `?.`, no `nameof`,
> no `async`/`await`. Keep to that when editing `src\`.

## Use

Run `bin\GameMaster.exe`. It requests administrator rights — without them most game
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

> Identifying services by session 0 alone is **not** sufficient — per-user service hosts
> (`svchost -k UnistackSvcGroup` and similar) run in the interactive session. The list asks
> the Service Control Manager for the real set of service pids and falls back to the
> session check only if that query fails. The probe covers this case specifically.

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
- Scans stop at 5,000,000 hits; the counter shows `[capped]` when that happens. Scanning for
  a value like `0` will hit this — search for something more distinctive.
