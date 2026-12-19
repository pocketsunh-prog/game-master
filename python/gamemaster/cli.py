"""Command line interface and interactive REPL."""

from __future__ import annotations

import argparse
import json
import shlex
import sys

from . import __version__
from .ai import AIError, DeepSeekClient
from .config import (
    Config,
    ConfigError,
    load_config,
    require_api_key,
    write_example_config,
)
from .planner import PlanError, Planner
from .process import ProcessError, list_processes
from .scanner import ScanFilter, ScanResults, ScanType, format_record
from .session import Session, resolve_process

ADDRESS_HELP = "0x7FF6A0B4  or a decimal address"


# ---------------------------------------------------------------------------
# Output helpers
# ---------------------------------------------------------------------------


def _print_results(results: ScanResults, limit: int = 20) -> None:
    count = results.count
    truncated = " [capped]" if results.truncated else ""
    print(f"Found: {count:,}{truncated}  (type {results.stype.value})")
    if count == 0:
        print("  no addresses matched - try another value or a relative filter")
        return
    width = len(str(min(count, limit)))
    print(f"  {'#':>{width}}  {'address':>18}  value")
    for index in range(min(count, limit)):
        address = results.addresses[index]
        value = format_record(
            results.stype, results.record_at(index), results.array_length
        )
        print(f"  {index + 1:>{width}}  0x{address:016X}  {value}")
    if count > limit:
        print(f"  ... {count - limit:,} more")


def _progress_printer():
    """Carriage-return progress on a real console; silent when redirected."""
    if not sys.stderr.isatty():
        def quiet(done: int, total: int) -> None:
            pass

        quiet.finish = lambda: None  # type: ignore[attr-defined]
        return quiet

    last = {"pct": -1}

    def report(done: int, total: int) -> None:
        pct = int(done * 100 / total) if total else 100
        if pct != last["pct"]:
            last["pct"] = pct
            sys.stderr.write(
                f"\r  scanning {pct:3d}%  "
                f"({done // (1024 * 1024):>5,} / {total // (1024 * 1024):>5,} MB)"
            )
            sys.stderr.flush()

    def finish() -> None:
        sys.stderr.write("\r" + " " * 52 + "\r")
        sys.stderr.flush()

    report.finish = finish  # type: ignore[attr-defined]
    return report


def _parse_address(text: str) -> int:
    try:
        return int(text, 0)
    except ValueError:
        raise ValueError(f"{text!r} is not a valid address ({ADDRESS_HELP})") from None


def _attach(process_query: str) -> Session:
    session = Session()
    info = resolve_process(process_query)
    session.attach(info.pid)
    print(f"Attached to {info.name} (pid {info.pid}), "
          f"{32 if session.memory.is_32bit else 64}-bit")
    if info.title:
        print(f"  window: {info.title}")
    if session.saved:
        print(f"  restored {len(session.saved)} saved address(es)")
    return session


# ---------------------------------------------------------------------------
# Commands
# ---------------------------------------------------------------------------


def cmd_list(args) -> int:
    processes = list_processes(include_services=args.all)
    if args.json:
        print(
            json.dumps(
                [
                    {
                        "pid": p.pid,
                        "name": p.name,
                        "title": p.title,
                        "working_set": p.working_set,
                        "session_id": p.session_id,
                    }
                    for p in processes
                ],
                indent=2,
            )
        )
        return 0
    shown = processes[: args.limit] if args.limit else processes
    for process in shown:
        print(f"{process.pid:>7}  {process.label()}")
    if args.limit and len(processes) > args.limit:
        print(f"... {len(processes) - args.limit} more (use --limit 0 to show all)")
    print(f"{len(processes)} process(es)")
    return 0


def cmd_scan(args) -> int:
    session = _attach(args.process)
    progress = _progress_printer()
    session.set_progress(progress)
    try:
        results = session.first_scan(
            args.value,
            args.type,
            aligned=not args.unaligned,
            include_mapped=args.mapped,
        )
    finally:
        progress.finish()
        session.set_progress(None)
    try:
        if args.json:
            print(
                json.dumps(
                    {
                        "type": results.stype.value,
                        "count": results.count,
                        "truncated": results.truncated,
                        "results": [
                            {"address": address, "value": value}
                            for address, value in session.top_results(args.limit)
                        ],
                    },
                    indent=2,
                )
            )
        else:
            _print_results(results, args.limit)
            if results.count > args.limit:
                print("\nNarrow it down in the REPL:  python -m gamemaster repl "
                      f"--process {session.memory.pid}")
    finally:
        session.close()
    return 0


def _make_planner(config: Config) -> Planner:
    key = require_api_key(config)
    settings = config.deepseek
    client = DeepSeekClient(
        api_key=key,
        model=settings.model,
        base_url=settings.base_url,
        timeout=settings.timeout,
        temperature=settings.temperature,
    )
    return Planner(client)


def cmd_ai_plan(args) -> int:
    config = load_config(args.config)
    planner = _make_planner(config)
    plan = planner.plan_scan(args.describe, args.process)
    print(plan.describe())
    return 0


def cmd_ai_scan(args) -> int:
    session = None
    try:
        if not args.plan_only:
            if not args.process:
                raise ValueError("--process is required unless you pass --plan-only")
            session = _attach(args.process)
        config = load_config(args.config)
        planner = _make_planner(config)
        process_name = session.memory.process_name if session else args.process
        plan = planner.plan_scan(args.describe, process_name)
        print("DeepSeek scan plan:")
        print(plan.describe())
        if args.plan_only:
            return 0

        progress = _progress_printer()
        session.set_progress(progress)
        executed = None
        try:
            for index, attempt in enumerate(plan.attempts, 1):
                print(f"\nAttempt {index}: {attempt.mode} {attempt.stype.value} "
                      f"[{', '.join(attempt.values)}]")
                results = session.first_scan(
                    ",".join(attempt.values),
                    attempt.stype,
                    aligned=not args.unaligned,
                    include_mapped=args.mapped,
                )
                executed = results
                if results.count:
                    break
                print("  no hits, trying the next attempt" if index < len(plan.attempts)
                      else "  no hits")
        finally:
            progress.finish()
            session.set_progress(None)

        if executed is not None:
            _print_results(executed, args.limit)
            if executed.count > 1:
                print("\nNext: narrow the list as the value changes in-game with")
                print(f"  python -m gamemaster repl --process {session.memory.pid}")
                print("  > next exact <new value>   |   > ai next <what changed>")
        return 0
    finally:
        if session is not None:
            session.close()


def cmd_config(args) -> int:
    if args.action == "init":
        target = write_example_config(args.path, force=args.force)
        print(f"Wrote {target}")
        print("Open it and replace sk-your-key-here with your DeepSeek API key.")
        return 0
    if args.action == "path":
        config = load_config(args.config)
        print(config.source or "(no config file found)")
        for candidate in config.searched:
            print(f"  searched: {candidate}")
        return 0

    config = load_config(args.config)
    settings = config.deepseek
    print(f"config file : {config.source or '(none found)'}")
    print(f"api key     : {settings.masked_key()}")
    print(f"model       : {settings.model}")
    print(f"base_url    : {settings.base_url}")
    print(f"timeout     : {settings.timeout:g}s")
    print(f"temperature : {settings.temperature:g}")
    vision = config.vision
    print(f"vision model: {vision.model or '(not set)'}")
    print(f"vision key  : {vision.masked_key()}")
    print(f"vision url  : {vision.base_url or '(inherits deepseek)'}")
    return 0


# ---------------------------------------------------------------------------
# REPL
# ---------------------------------------------------------------------------


HELP_TEXT = """\
Commands:
  attach <name|pid>            attach to a process (or `process`)
  type <int32|int64|float|...> change the value type for new scans
  scan <value[,value...]>      first scan; commas scan for a contiguous array
  next <exact|increased|decreased|changed|unchanged> [new value]
  list [n]                     show scan results (default 20)
  write <row> <value>          write a result, then bookmark it
  save <row> [label]           bookmark a result without writing
  saved                        show the saved-address table
  freeze <row> [on|off]        toggle freezing of a saved address
  ws <row> <value>             write a saved address
  del <row>                    remove a saved address
  clear                        remove every saved address
  nearby <row|0xADDR> [slots]  browse memory around an address
  hex <0xADDR> [rows]          raw byte dump
  ai plan <text>               ask DeepSeek how it would scan
  ai scan <text>               plan and run the first scan
  ai next <text>               ask DeepSeek which filter fits the change
  help                         this list
  quit                         leave
"""


def _prompt(question: str) -> str:
    try:
        return input(question)
    except EOFError:
        return "quit"


def repl(args) -> int:
    session = _attach(args.process)
    session.set_progress(None)

    planner = None
    try:
        config = load_config(args.config)
        planner = _make_planner(config)
    except (ConfigError, AIError) as exc:
        reason = str(exc).splitlines()[0]
        print(f"AI scan is off: {reason}")
        print("  Set it up with: python -m gamemaster config init")

    print("Type `help` for commands.")
    try:
        while True:
            line = _prompt("> ")
            line = line.strip()
            if not line:
                continue
            try:
                parts = shlex.split(line)
            except ValueError as exc:
                print(f"error: {exc}")
                continue
            command = parts[0].lower()
            rest = parts[1:]
            try:
                if command in ("quit", "exit", "q"):
                    break
                if command == "help":
                    print(HELP_TEXT)
                elif command in ("attach", "process"):
                    if not rest:
                        print(f"attached to {session.target_label()}")
                        continue
                    info = resolve_process(rest[0])
                    session.attach(info.pid)
                    print(f"Attached to {info.name} (pid {info.pid})")
                    if session.saved:
                        print(f"  restored {len(session.saved)} saved address(es)")
                elif command == "type":
                    session.stype = ScanType.parse(rest[0])
                    print(f"value type: {session.stype.value}")
                elif command == "scan":
                    text = " ".join(rest).replace(" ", "")
                    progress = _progress_printer()
                    session.set_progress(progress)
                    try:
                        results = session.first_scan(text)
                    finally:
                        progress.finish()
                        session.set_progress(None)
                    _print_results(results, 20)
                elif command == "next":
                    if not rest:
                        print("usage: next <filter> [value]")
                        continue
                    value = " ".join(rest[1:]).replace(" ", "") or None
                    results = session.next_scan(ScanFilter.parse(rest[0]), value)
                    _print_results(results, 20)
                elif command == "list":
                    limit = int(rest[0]) if rest else 20
                    if session.results is None:
                        print("no scan yet")
                    else:
                        _print_results(session.results, limit)
                elif command == "write":
                    if len(rest) < 2:
                        print("usage: write <row> <value>")
                        continue
                    entry = session.write_result(int(rest[0]) - 1, rest[1])
                    print(f"wrote 0x{entry.address:X} = {entry.text}; bookmarked")
                elif command == "save":
                    if not rest:
                        print("usage: save <row> [label]")
                        continue
                    entry = session.save_result(
                        int(rest[0]) - 1, " ".join(rest[1:])
                    )
                    print(f"bookmarked 0x{entry.address:X} = {entry.text}")
                elif command == "saved":
                    if not session.saved:
                        print("saved addresses: none")
                        continue
                    print("  #  F  address             type    value")
                    for index, entry in enumerate(session.saved, 1):
                        print(
                            f"  {index:<2} {'*' if entry.frozen else ' '}  "
                            f"0x{entry.address:016X}  {entry.stype:>6}  "
                            f"{entry.text}"
                            + (f"  {entry.label}" if entry.label else "")
                        )
                elif command == "freeze":
                    if not rest:
                        print("usage: freeze <row> [on|off]")
                        continue
                    want = None
                    if len(rest) > 1:
                        want = rest[1].lower() in ("on", "1", "true", "yes")
                    entry = session.toggle_freeze(int(rest[0]) - 1, want)
                    print(f"0x{entry.address:X} freeze: {'on' if entry.frozen else 'off'}")
                elif command == "ws":
                    if len(rest) < 2:
                        print("usage: ws <row> <value>")
                        continue
                    entry = session.write_saved(int(rest[0]) - 1, rest[1])
                    print(f"wrote 0x{entry.address:X} = {entry.text}")
                elif command == "del":
                    entry = session.remove_saved(int(rest[0]) - 1)
                    print(f"removed 0x{entry.address:X}")
                elif command == "clear":
                    session.clear_saved()
                    print("saved addresses cleared")
                elif command == "nearby":
                    if not rest:
                        print("usage: nearby <row|0xADDR> [slots]")
                        continue
                    slots = int(rest[1]) if len(rest) > 1 else 8
                    if rest[0].lower().startswith("0x"):
                        address = _parse_address(rest[0])
                    else:
                        if session.results is None:
                            print("no scan results; pass an address instead")
                            continue
                        address = session.results.addresses[int(rest[0]) - 1]
                    for row in session.nearby(address, slots=slots):
                        print(
                            f"  {row.offset:+6d}  0x{row.address:016X}  "
                            f"{row.value:>12}  {row.raw_hex}"
                        )
                elif command == "hex":
                    if not rest:
                        print("usage: hex <0xADDR> [rows]")
                        continue
                    address = _parse_address(rest[0])
                    rows = int(rest[1]) if len(rest) > 1 else 8
                    for line in session.hexdump(address, rows=rows):
                        print(line)
                elif command == "ai":
                    if planner is None:
                        print("AI scan needs a DeepSeek key: run "
                              "`python -m gamemaster config init`")
                        continue
                    if len(rest) < 2:
                        print("usage: ai <plan|scan|next> <description>")
                        continue
                    action = rest[0].lower()
                    description = " ".join(rest[1:])
                    if action == "plan":
                        plan = planner.plan_scan(description, session.memory.process_name)
                        print(plan.describe())
                    elif action == "scan":
                        plan = planner.plan_scan(description, session.memory.process_name)
                        print(plan.describe())
                        attempt = plan.attempts[0]
                        results = session.first_scan(
                            ",".join(attempt.values), attempt.stype
                        )
                        _print_results(results, 20)
                    elif action == "next":
                        if session.results is None:
                            print("run a first scan before `ai next`")
                            continue
                        decision = planner.plan_next(
                            description,
                            session.results.stype,
                            session.results.count,
                            session.results.array_length,
                        )
                        print(f"AI filter: {decision.describe()}")
                        value = ",".join(decision.values) if decision.values else None
                        results = session.next_scan(decision.filter, value)
                        _print_results(results, 20)
                    else:
                        print("usage: ai <plan|scan|next> <description>")
                else:
                    print(f"unknown command {command!r}; type `help`")
            except (ValueError, IndexError, ProcessError, PlanError, AIError) as exc:
                print(f"error: {exc}")
            except KeyboardInterrupt:
                print("\n(interrupted)")
    finally:
        session.close()
    return 0


# ---------------------------------------------------------------------------
# Entry point
# ---------------------------------------------------------------------------


def cmd_gui(args) -> int:
    from .gui import run_gui

    return run_gui(config_path=args.config)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="gamemaster",
        description="Cheat-Engine-style memory scanner for Windows, with "
        "DeepSeek-powered AI scan planning.",
    )
    parser.add_argument("--config", help="path to config.json")
    parser.add_argument("--version", action="version", version=__version__)
    sub = parser.add_subparsers(dest="command", required=True)

    p_list = sub.add_parser("list", help="list running processes")
    p_list.add_argument("--all", action="store_true",
                        help="include services and system processes")
    p_list.add_argument("--limit", type=int, default=40)
    p_list.add_argument("--json", action="store_true")
    p_list.set_defaults(func=cmd_list)

    p_scan = sub.add_parser("scan", help="attach, scan once and print hits")
    p_scan.add_argument("--process", required=True, help="pid or part of the name")
    p_scan.add_argument("--value", required=True, help="value or comma-separated array")
    p_scan.add_argument("--type", default=ScanType.INT32.value,
                        choices=[t.value for t in ScanType])
    p_scan.add_argument("--unaligned", action="store_true",
                        help="scan every byte offset (slower)")
    p_scan.add_argument("--mapped", action="store_true",
                        help="include file-backed regions")
    p_scan.add_argument("--limit", type=int, default=20)
    p_scan.add_argument("--json", action="store_true")
    p_scan.set_defaults(func=cmd_scan)

    p_ai = sub.add_parser("ai", help="DeepSeek-powered scanning")
    ai_sub = p_ai.add_subparsers(dest="ai_command", required=True)

    p_ai_plan = ai_sub.add_parser("plan", help="ask DeepSeek for a scan plan")
    p_ai_plan.add_argument("--describe", required=True,
                           help="what you see in-game, in words")
    p_ai_plan.add_argument("--process", help="process name, for context")
    p_ai_plan.set_defaults(func=cmd_ai_plan)

    p_ai_scan = ai_sub.add_parser("scan", help="plan and run a first scan")
    p_ai_scan.add_argument("--process", help="pid or part of the name "
                                             "(required unless --plan-only)")
    p_ai_scan.add_argument("--describe", required=True,
                           help="what you see in-game, in words")
    p_ai_scan.add_argument("--unaligned", action="store_true")
    p_ai_scan.add_argument("--mapped", action="store_true")
    p_ai_scan.add_argument("--limit", type=int, default=20)
    p_ai_scan.add_argument("--plan-only", action="store_true",
                           help="print the plan without attaching or scanning")
    p_ai_scan.set_defaults(func=cmd_ai_scan)

    p_repl = sub.add_parser("repl", help="interactive scanning session")
    p_repl.add_argument("--process", required=True, help="pid or part of the name")
    p_repl.set_defaults(func=repl)

    p_gui = sub.add_parser("gui", help="launch the tkinter window")
    p_gui.set_defaults(func=cmd_gui)

    p_config = sub.add_parser("config", help="inspect or create config.json")
    config_sub = p_config.add_subparsers(dest="action", required=True)
    for action, help_text in (
        ("show", "show the loaded configuration (key masked)"),
        ("path", "show the config path being used"),
        ("init", "write a template config.json"),
    ):
        item = config_sub.add_parser(action, help=help_text)
        item.add_argument("--path", help="target path for `init`")
        item.add_argument("--force", action="store_true",
                          help="overwrite an existing config")
        item.set_defaults(func=cmd_config, action=action)

    return parser


def main(argv: list[str] | None = None) -> int:
    # Window titles can contain characters the console code page lacks; never
    # let printing one crash a scan.
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(errors="replace")
        except (AttributeError, OSError):
            pass

    parser = build_parser()
    args = parser.parse_args(argv)
    try:
        return int(args.func(args) or 0)
    except (ConfigError, ProcessError, PlanError, AIError, ValueError) as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        print("\ninterrupted", file=sys.stderr)
        return 130
