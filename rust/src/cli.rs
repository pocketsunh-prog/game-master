//! Command line interface, interactive REPL and command handlers.

use std::collections::{HashMap, HashSet};
use std::io::{self, BufRead, IsTerminal, Write};
use std::path::{Path, PathBuf};

use serde_json::{json, Value};

use crate::ai::DeepSeekClient;
use crate::config::{load_config, require_api_key, write_example_config};
use crate::planner::{Planner, ScanPlan};
use crate::process::list_processes;
use crate::scanner::{format_record, ScanFilter, ScanResults, ScanType};
use crate::session::Session;

const USAGE: &str = "\
Usage: gamemaster [--config PATH] <command> [options]

Cheat-Engine-style memory scanner for Windows, with DeepSeek-powered AI scan planning.

Commands:
  list     [--all] [--limit N] [--json]         running processes
  scan     --process P --value V [--type T] [--unaligned] [--mapped] [--limit N] [--json]
                                                attach, scan once and print hits
  ai plan  --describe TEXT [--process P]        ask DeepSeek for a scan plan
  ai scan  --process P --describe TEXT [--plan-only] [--limit N] [--unaligned] [--mapped]
                                                plan and run a first scan
  repl     --process P                          interactive scanning session
  gui      [--process P]                        launch the egui window
  config   show | path | init [--path P] [--force]
  help                                          this text

Global options:
  --config PATH   path to config.json (must come before the command)
  --version       print the version
";

const HELP_TEXT: &str = "\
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
";

struct Options {
    values: HashMap<String, String>,
    flags: HashSet<String>,
    positional: Vec<String>,
}

fn parse_options(
    args: &[String],
    value_opts: &[&str],
    bool_opts: &[&str],
) -> Result<Options, String> {
    let mut options = Options {
        values: HashMap::new(),
        flags: HashSet::new(),
        positional: Vec::new(),
    };
    let mut i = 0usize;
    while i < args.len() {
        let arg = &args[i];
        if let Some(body) = arg.strip_prefix("--") {
            let (name, inline) = match body.split_once('=') {
                Some((n, v)) => (n, Some(v.to_string())),
                None => (body, None),
            };
            if value_opts.contains(&name) {
                let value = match inline {
                    Some(v) => v,
                    None => {
                        i += 1;
                        if i >= args.len() {
                            return Err(format!("--{name} needs a value"));
                        }
                        args[i].clone()
                    }
                };
                options.values.insert(name.to_string(), value);
            } else if bool_opts.contains(&name) {
                match inline.as_deref() {
                    None | Some("true") => {
                        options.flags.insert(name.to_string());
                    }
                    Some("false") => {}
                    Some(other) => {
                        return Err(format!("--{name} expects true or false, got {other}"))
                    }
                }
            } else {
                return Err(format!("Unknown option --{name}"));
            }
        } else {
            options.positional.push(arg.clone());
        }
        i += 1;
    }
    Ok(options)
}

fn require<'a>(opts: &'a Options, name: &str) -> Result<&'a str, String> {
    opts.values
        .get(name)
        .map(|s| s.as_str())
        .ok_or_else(|| format!("--{name} is required"))
}

fn parse_limit(opts: &Options, default: usize) -> Result<usize, String> {
    match opts.values.get("limit") {
        None => Ok(default),
        Some(text) => text
            .parse::<usize>()
            .map_err(|_| format!("--limit must be a number, got {text:?}")),
    }
}

struct Progress {
    tty: bool,
    last: i32,
}

impl Progress {
    fn new() -> Self {
        Progress {
            tty: io::stderr().is_terminal(),
            last: -1,
        }
    }

    fn report(&mut self, done: u64, total: u64) {
        if !self.tty {
            return;
        }
        let pct = if total > 0 {
            (done * 100 / total) as i32
        } else {
            100
        };
        if pct != self.last {
            self.last = pct;
            eprint!(
                "\r  scanning {:3}%  ({:>5} / {:>5} MB)",
                pct,
                done / (1024 * 1024),
                total / (1024 * 1024)
            );
            let _ = io::stderr().flush();
        }
    }

    fn finish(&mut self) {
        if self.tty {
            eprint!("\r{}\r", " ".repeat(52));
            let _ = io::stderr().flush();
        }
    }
}

fn print_results(results: &ScanResults, limit: usize) {
    let count = results.count();
    let capped = if results.truncated { " [capped]" } else { "" };
    println!("Found: {count}{capped}  (type {})", results.stype.name());
    if count == 0 {
        println!("  no addresses matched - try another value or a relative filter");
        return;
    }
    let shown = count.min(limit);
    let width = shown.to_string().len().max(1);
    println!("  {:>width$}  {:>18}  value", "#", "address", width = width);
    for index in 0..shown {
        let address = results.addresses[index];
        let value = format_record(
            results.stype,
            results.record_at(index),
            results.array_length,
        );
        println!(
            "  {:>width$}  0x{:016X}  {}",
            index + 1,
            address,
            value,
            width = width
        );
    }
    if count > limit {
        println!("  ... {} more", count - limit);
    }
}

// ---------------------------------------------------------------------------
// Command handlers
// ---------------------------------------------------------------------------

fn cmd_list(args: &[String]) -> Result<i32, String> {
    let opts = parse_options(args, &["limit"], &["all", "json"])?;
    let limit = parse_limit(&opts, 40)?;
    let processes = list_processes(opts.flags.contains("all"))?;
    if opts.flags.contains("json") {
        let array: Vec<Value> = processes
            .iter()
            .map(|p| {
                json!({
                    "pid": p.pid,
                    "name": p.name,
                    "title": p.title,
                    "working_set": p.working_set,
                    "session_id": p.session_id,
                })
            })
            .collect();
        println!(
            "{}",
            serde_json::to_string_pretty(&array).unwrap_or_else(|_| "[]".to_string())
        );
        return Ok(0);
    }
    let shown = if limit == 0 {
        processes.len()
    } else {
        limit.min(processes.len())
    };
    for process in &processes[..shown] {
        println!("{:>7}  {}", process.pid, process.label());
    }
    if limit > 0 && processes.len() > limit {
        println!(
            "... {} more (use --limit 0 to show all)",
            processes.len() - limit
        );
    }
    println!("{} process(es)", processes.len());
    Ok(0)
}

fn cmd_scan(args: &[String]) -> Result<i32, String> {
    let opts = parse_options(
        args,
        &["process", "value", "type", "limit"],
        &["unaligned", "mapped", "json"],
    )?;
    let process = require(&opts, "process")?.to_string();
    let value = require(&opts, "value")?.to_string();
    let stype = match opts.values.get("type") {
        Some(t) => ScanType::parse(t)?,
        None => ScanType::Int32,
    };
    let limit = parse_limit(&opts, 20)?;

    let mut session = Session::open(None);
    let info = session.attach_query(&process)?;
    let bits = if session
        .memory
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .is_32bit
    {
        32
    } else {
        64
    };
    println!("Attached to {} (pid {}), {}-bit", info.name, info.pid, bits);
    if !info.title.is_empty() {
        println!("  window: {}", info.title);
    }
    if !session.saved.is_empty() {
        println!("  restored {} saved address(es)", session.saved.len());
    }

    let mut progress = Progress::new();
    let result = session.first_scan(
        &value,
        Some(stype),
        !opts.flags.contains("unaligned"),
        opts.flags.contains("mapped"),
        Some(&mut |done, total| progress.report(done, total)),
    );
    progress.finish();
    let results = match result {
        Ok(r) => r,
        Err(e) => {
            session.close();
            return Err(e);
        }
    };

    if opts.flags.contains("json") {
        let rows: Vec<Value> = (0..results.count().min(limit))
            .map(|i| {
                json!({
                    "address": results.addresses[i],
                    "value": format_record(results.stype, results.record_at(i), results.array_length),
                })
            })
            .collect();
        println!(
            "{}",
            serde_json::to_string_pretty(&json!({
                "type": results.stype.name(),
                "count": results.count(),
                "truncated": results.truncated,
                "results": rows,
            }))
            .unwrap_or_else(|_| "{}".to_string())
        );
    } else {
        print_results(&results, limit);
        if results.count() > limit {
            println!(
                "\nNarrow it down in the REPL:  gamemaster repl --process {}",
                info.pid
            );
        }
    }
    session.close();
    Ok(0)
}

fn make_planner_inputs(
    config_path: Option<&Path>,
) -> Result<(crate::config::Config, DeepSeekClient), String> {
    let config = load_config(config_path)?;
    let key = require_api_key(&config)?;
    let settings = &config.deepseek;
    let client = DeepSeekClient::new(
        key,
        settings.model.clone(),
        settings.base_url.clone(),
        settings.timeout,
        settings.temperature,
    );
    Ok((config, client))
}

fn cmd_ai_plan(args: &[String], config_path: Option<&Path>) -> Result<i32, String> {
    let opts = parse_options(args, &["describe", "process"], &[])?;
    let describe = require(&opts, "describe")?.to_string();
    let process = opts.values.get("process").cloned();
    let (_config, client) = make_planner_inputs(config_path)?;
    let planner = Planner::new(&client);
    let plan = planner
        .plan_scan(&describe, process.as_deref())
        .map_err(|e| e.to_string())?;
    println!("{}", plan.describe());
    Ok(0)
}

fn cmd_ai_scan(args: &[String], config_path: Option<&Path>) -> Result<i32, String> {
    let opts = parse_options(
        args,
        &["process", "describe", "limit"],
        &["plan-only", "unaligned", "mapped"],
    )?;
    let describe = require(&opts, "describe")?.to_string();
    let plan_only = opts.flags.contains("plan-only");
    let limit = parse_limit(&opts, 20)?;
    let process = opts.values.get("process").cloned();

    if !plan_only && process.is_none() {
        return Err("--process is required unless you pass --plan-only".to_string());
    }

    let mut session = if plan_only {
        None
    } else {
        Some(Session::open(None))
    };
    let process_name = if let Some(s) = session.as_mut() {
        let info = s.attach_query(process.as_deref().unwrap_or(""))?;
        let bits = if s.memory.lock().unwrap_or_else(|e| e.into_inner()).is_32bit {
            32
        } else {
            64
        };
        println!("Attached to {} (pid {}), {}-bit", info.name, info.pid, bits);
        Some(info.name)
    } else {
        process.clone()
    };

    let (_config, client) = match make_planner_inputs(config_path) {
        Ok(v) => v,
        Err(e) => {
            if let Some(s) = session.as_mut() {
                s.close();
            }
            return Err(e);
        }
    };
    let planner = Planner::new(&client);
    let plan: ScanPlan = match planner.plan_scan(&describe, process_name.as_deref()) {
        Ok(p) => p,
        Err(e) => {
            if let Some(s) = session.as_mut() {
                s.close();
            }
            return Err(e.to_string());
        }
    };
    println!("DeepSeek scan plan:");
    println!("{}", plan.describe());
    if plan_only {
        return Ok(0);
    }
    let session = session.as_mut().unwrap();

    let mut progress = Progress::new();
    let mut executed: Option<ScanResults> = None;
    for (index, attempt) in plan.attempts.iter().enumerate() {
        println!(
            "\nAttempt {}: {} {} [{}]",
            index + 1,
            attempt.mode,
            attempt.stype.name(),
            attempt.values.join(", ")
        );
        let result = session.first_scan(
            &attempt.values.join(","),
            Some(attempt.stype),
            !opts.flags.contains("unaligned"),
            opts.flags.contains("mapped"),
            Some(&mut |done, total| progress.report(done, total)),
        );
        match result {
            Ok(results) => {
                let empty = results.count() == 0;
                executed = Some(results);
                if !empty {
                    break;
                }
                if index + 1 < plan.attempts.len() {
                    println!("  no hits, trying the next attempt");
                } else {
                    println!("  no hits");
                }
            }
            Err(e) => {
                progress.finish();
                session.close();
                return Err(e);
            }
        }
    }
    progress.finish();
    if let Some(results) = &executed {
        print_results(results, limit);
        if results.count() > 1 {
            println!("\nNext: narrow the list as the value changes in-game with");
            println!(
                "  gamemaster repl --process {}",
                session.memory.lock().unwrap().pid
            );
            println!("  > next exact <new value>   |   > ai next <what changed>");
        }
    }
    session.close();
    Ok(0)
}

fn cmd_config(args: &[String], config_path: Option<&Path>) -> Result<i32, String> {
    let opts = parse_options(args, &["path"], &["force"])?;
    let action = opts
        .positional
        .first()
        .map(|s| s.as_str())
        .ok_or_else(|| "usage: config show | path | init".to_string())?;
    match action {
        "init" => {
            let target = write_example_config(
                opts.values.get("path").map(Path::new),
                opts.flags.contains("force"),
            )?;
            println!("Wrote {}", target.display());
            println!("Open it and replace sk-your-key-here with your DeepSeek API key.");
            Ok(0)
        }
        "path" => {
            let config = load_config(config_path)?;
            match &config.source {
                Some(p) => println!("{}", p.display()),
                None => println!("(no config file found)"),
            }
            for candidate in &config.searched {
                println!("  searched: {}", candidate.display());
            }
            Ok(0)
        }
        "show" => {
            let config = load_config(config_path)?;
            let s = &config.deepseek;
            println!(
                "config file : {}",
                config
                    .source
                    .as_ref()
                    .map(|p| p.display().to_string())
                    .unwrap_or_else(|| "(none found)".to_string())
            );
            println!("api key     : {}", s.masked_key());
            println!("model       : {}", s.model);
            println!("base_url    : {}", s.base_url);
            println!("timeout     : {}s", s.timeout);
            println!("temperature : {}", s.temperature);
            Ok(0)
        }
        other => Err(format!(
            "Unknown config action {other:?}; use show, path or init"
        )),
    }
}

// ---------------------------------------------------------------------------
// REPL
// ---------------------------------------------------------------------------

fn split_command_line(line: &str) -> Result<Vec<String>, String> {
    let mut out = Vec::new();
    let mut current = String::new();
    let mut in_quotes = false;
    for c in line.chars() {
        match c {
            '"' => in_quotes = !in_quotes,
            c if c.is_whitespace() && !in_quotes => {
                if !current.is_empty() {
                    out.push(std::mem::take(&mut current));
                }
            }
            other => current.push(other),
        }
    }
    if in_quotes {
        return Err("unterminated quote".to_string());
    }
    if !current.is_empty() {
        out.push(current);
    }
    Ok(out)
}

fn parse_row(text: &str) -> Result<usize, String> {
    let row: usize = text
        .parse()
        .map_err(|_| format!("{text:?} is not a row number"))?;
    if row == 0 {
        return Err("Rows start at 1.".to_string());
    }
    Ok(row - 1)
}

fn parse_address(text: &str) -> Result<usize, String> {
    let t = text.trim();
    if let Some(hex) = t.strip_prefix("0x").or_else(|| t.strip_prefix("0X")) {
        usize::from_str_radix(hex, 16).map_err(|_| format!("{text:?} is not a valid address"))
    } else {
        t.parse::<usize>()
            .or_else(|_| usize::from_str_radix(t.trim_start_matches("0o"), 8))
            .map_err(|_| format!("{text:?} is not a valid address"))
    }
}

fn cmd_repl(args: &[String], config_path: Option<&Path>) -> Result<i32, String> {
    let opts = parse_options(args, &["process"], &[])?;
    let process = require(&opts, "process")?.to_string();

    let mut session = Session::open(None);
    let info = session.attach_query(&process)?;
    let bits = if session
        .memory
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .is_32bit
    {
        32
    } else {
        64
    };
    println!("Attached to {} (pid {}), {}-bit", info.name, info.pid, bits);
    if !info.title.is_empty() {
        println!("  window: {}", info.title);
    }
    if !session.saved.is_empty() {
        println!("  restored {} saved address(es)", session.saved.len());
    }

    let mut client: Option<DeepSeekClient> = None;
    match load_config(config_path) {
        Ok(config) => match DeepSeekClient::from_settings(&config.deepseek) {
            Ok(c) => client = Some(c),
            Err(e) => {
                println!(
                    "AI scan is off: {}",
                    e.lines().next().unwrap_or("not configured")
                );
                println!("  Set it up with: gamemaster config init");
            }
        },
        Err(e) => {
            println!(
                "AI scan is off: {}",
                e.lines().next().unwrap_or("config error")
            );
            println!("  Set it up with: gamemaster config init");
        }
    }

    println!("Type `help` for commands.");
    let stdin = io::stdin();
    let mut reader = stdin.lock();
    let mut line = String::new();
    loop {
        print!("> ");
        let _ = io::stdout().flush();
        line.clear();
        match reader.read_line(&mut line) {
            Ok(0) => break,
            Ok(_) => {}
            Err(e) => {
                println!("error: {e}");
                break;
            }
        }
        let trimmed = line.trim();
        if trimmed.is_empty() {
            continue;
        }
        let parts = match split_command_line(trimmed) {
            Ok(p) => p,
            Err(e) => {
                println!("error: {e}");
                continue;
            }
        };
        let command = parts[0].to_lowercase();
        let rest = &parts[1..];
        let outcome = handle_repl_command(&mut session, client.as_ref(), &command, rest);
        match outcome {
            Ok(ControlFlow::Continue) => {}
            Ok(ControlFlow::Quit) => break,
            Err(e) => println!("error: {e}"),
        }
    }
    session.close();
    Ok(0)
}

enum ControlFlow {
    Continue,
    Quit,
}

fn handle_repl_command(
    session: &mut Session,
    client: Option<&DeepSeekClient>,
    command: &str,
    rest: &[String],
) -> Result<ControlFlow, String> {
    match command {
        "quit" | "exit" | "q" => return Ok(ControlFlow::Quit),
        "help" => println!("{HELP_TEXT}"),
        "attach" | "process" => {
            if rest.is_empty() {
                println!("attached to {}", session.target_label());
            } else {
                let info = session.attach_query(&rest[0])?;
                let bits = if session
                    .memory
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .is_32bit
                {
                    32
                } else {
                    64
                };
                println!("Attached to {} (pid {}), {}-bit", info.name, info.pid, bits);
                if !session.saved.is_empty() {
                    println!("  restored {} saved address(es)", session.saved.len());
                }
            }
        }
        "type" => {
            if rest.is_empty() {
                println!("value type: {}", session.stype.name());
            } else {
                session.stype = ScanType::parse(&rest[0])?;
                println!("value type: {}", session.stype.name());
            }
        }
        "scan" => {
            let text = rest.join("");
            let mut progress = Progress::new();
            let result = session.first_scan(
                &text,
                None,
                true,
                false,
                Some(&mut |done, total| progress.report(done, total)),
            );
            progress.finish();
            let results = result?;
            print_results(&results, 20);
        }
        "next" => {
            if rest.is_empty() {
                println!("usage: next <filter> [value]");
            } else {
                let filter = ScanFilter::parse(&rest[0])?;
                let value = rest[1..].join("");
                let value_opt = if value.is_empty() {
                    None
                } else {
                    Some(value.as_str())
                };
                let results = session.next_scan(filter, value_opt, None)?;
                print_results(&results, 20);
            }
        }
        "list" => {
            if session.results.is_none() {
                println!("no scan yet");
            } else {
                let limit = if rest.is_empty() {
                    20
                } else {
                    rest[0]
                        .parse::<usize>()
                        .map_err(|_| "usage: list [n]".to_string())?
                };
                let results = session.results.as_ref().unwrap();
                print_results(results, limit);
            }
        }
        "write" => {
            if rest.len() < 2 {
                println!("usage: write <row> <value>");
            } else {
                let entry = session.write_result(parse_row(&rest[0])?, &rest[1])?;
                println!("wrote 0x{:X} = {}; bookmarked", entry.address, entry.value);
            }
        }
        "save" => {
            if rest.is_empty() {
                println!("usage: save <row> [label]");
            } else {
                let label = rest[1..].join(" ");
                let entry = session.save_result(parse_row(&rest[0])?, &label)?;
                println!("bookmarked 0x{:X} = {}", entry.address, entry.value);
            }
        }
        "saved" => {
            if session.saved.is_empty() {
                println!("saved addresses: none");
            } else {
                println!("  #  F  address             type    value");
                for (index, entry) in session.saved.iter().enumerate() {
                    println!(
                        "  {:<2} {}  {:>6}  {}{}",
                        index + 1,
                        if entry.frozen { "*" } else { " " },
                        entry.stype,
                        session.live_value(entry),
                        if entry.label.is_empty() {
                            String::new()
                        } else {
                            format!("  {}", entry.label)
                        }
                    );
                }
            }
        }
        "freeze" => {
            if rest.is_empty() {
                println!("usage: freeze <row> [on|off]");
            } else {
                let want = if rest.len() > 1 {
                    Some(matches!(
                        rest[1].to_lowercase().as_str(),
                        "on" | "1" | "true" | "yes"
                    ))
                } else {
                    None
                };
                let entry = session.toggle_freeze(parse_row(&rest[0])?, want)?;
                println!(
                    "0x{:X} freeze: {}",
                    entry.address,
                    if entry.frozen { "on" } else { "off" }
                );
            }
        }
        "ws" => {
            if rest.len() < 2 {
                println!("usage: ws <row> <value>");
            } else {
                let entry = session.write_saved(parse_row(&rest[0])?, &rest[1])?;
                println!("wrote 0x{:X} = {}", entry.address, entry.value);
            }
        }
        "del" => {
            let entry = session.remove_saved(parse_row(&rest[0])?)?;
            println!("removed 0x{:X}", entry.address);
        }
        "clear" => {
            session.clear_saved();
            println!("saved addresses cleared");
        }
        "nearby" => {
            if rest.is_empty() {
                println!("usage: nearby <row|0xADDR> [slots]");
            } else {
                let slots = if rest.len() > 1 {
                    rest[1]
                        .parse::<usize>()
                        .map_err(|_| "slots must be a number".to_string())?
                } else {
                    8
                };
                let address = if rest[0].trim_start().starts_with("0x")
                    || rest[0].trim_start().starts_with("0X")
                {
                    parse_address(&rest[0])?
                } else {
                    let results = session
                        .results
                        .as_ref()
                        .ok_or_else(|| "no scan results; pass an address instead".to_string())?;
                    let row = parse_row(&rest[0])?;
                    *results
                        .addresses
                        .get(row)
                        .ok_or_else(|| format!("Row {} is outside the results.", row + 1))?
                };
                for row in session.nearby(address, None, slots)? {
                    println!(
                        "  {:+6}  0x{:016X}  {:>12}  {}",
                        row.offset, row.address, row.value, row.raw_hex
                    );
                }
            }
        }
        "hex" => {
            if rest.is_empty() {
                println!("usage: hex <0xADDR> [rows]");
            } else {
                let address = parse_address(&rest[0])?;
                let rows = if rest.len() > 1 {
                    rest[1]
                        .parse::<usize>()
                        .map_err(|_| "rows must be a number".to_string())?
                } else {
                    8
                };
                for line in session.hexdump(address, rows, 16)? {
                    println!("{line}");
                }
            }
        }
        "ai" => {
            let Some(client) = client else {
                println!("AI scan needs a DeepSeek key: run `gamemaster config init`");
                return Ok(ControlFlow::Continue);
            };
            if rest.len() < 2 {
                println!("usage: ai <plan|scan|next> <description>");
                return Ok(ControlFlow::Continue);
            }
            let action = rest[0].to_lowercase();
            let description = rest[1..].join(" ");
            let planner = Planner::new(client);
            match action.as_str() {
                "plan" => {
                    let process_name = session
                        .memory
                        .lock()
                        .unwrap_or_else(|e| e.into_inner())
                        .process_name
                        .clone();
                    let plan = planner
                        .plan_scan(&description, Some(&process_name))
                        .map_err(|e| e.to_string())?;
                    println!("{}", plan.describe());
                }
                "scan" => {
                    let process_name = session
                        .memory
                        .lock()
                        .unwrap_or_else(|e| e.into_inner())
                        .process_name
                        .clone();
                    let plan = planner
                        .plan_scan(&description, Some(&process_name))
                        .map_err(|e| e.to_string())?;
                    println!("{}", plan.describe());
                    let attempt = &plan.attempts[0];
                    let mut progress = Progress::new();
                    let results = session.first_scan(
                        &attempt.values.join(","),
                        Some(attempt.stype),
                        true,
                        false,
                        Some(&mut |done, total| progress.report(done, total)),
                    );
                    progress.finish();
                    print_results(&results?, 20);
                }
                "next" => {
                    let (stype, count, array_length) = match &session.results {
                        Some(r) => (r.stype, r.count(), r.array_length),
                        None => {
                            println!("run a first scan before `ai next`");
                            return Ok(ControlFlow::Continue);
                        }
                    };
                    let decision = planner
                        .plan_next(&description, stype, count, array_length)
                        .map_err(|e| e.to_string())?;
                    println!("AI filter: {}", decision.describe());
                    let value = decision.values.as_ref().map(|v| v.join(","));
                    let results = session.next_scan(decision.filter, value.as_deref(), None)?;
                    print_results(&results, 20);
                }
                _ => println!("usage: ai <plan|scan|next> <description>"),
            }
        }
        other => println!("unknown command {other:?}; type `help`"),
    }
    Ok(ControlFlow::Continue)
}

fn cmd_gui(args: &[String], config_path: Option<&Path>) -> Result<i32, String> {
    let opts = parse_options(args, &["process"], &[])?;
    let process = opts.values.get("process").cloned();
    #[cfg(feature = "gui")]
    {
        crate::gui::run(config_path.map(|p| p.to_path_buf()), process)
    }
    #[cfg(not(feature = "gui"))]
    {
        let _ = (config_path, process);
        Err("This build has no GUI. Rebuild with: cargo build --release --features gui".to_string())
    }
}

// ---------------------------------------------------------------------------
// Entry points
// ---------------------------------------------------------------------------

pub fn run_with_args(args: &[String]) -> Result<i32, String> {
    let mut config_path: Option<PathBuf> = None;
    let mut index = 0usize;
    while index < args.len() {
        match args[index].as_str() {
            "--config" => {
                index += 1;
                if index >= args.len() {
                    return Err("--config needs a path".to_string());
                }
                config_path = Some(PathBuf::from(&args[index]));
                index += 1;
            }
            "--version" | "-V" => {
                println!("gamemaster {} (Rust)", env!("CARGO_PKG_VERSION"));
                return Ok(0);
            }
            "--help" | "-h" => {
                print!("{USAGE}");
                return Ok(0);
            }
            other if other.starts_with("--") => {
                return Err(format!("Unknown global option {other}"));
            }
            _ => break,
        }
    }
    if index >= args.len() {
        print!("{USAGE}");
        return Ok(0);
    }
    let command = args[index].as_str();
    let rest = &args[index + 1..];
    if rest.iter().any(|a| a == "--help" || a == "-h") {
        print!("{USAGE}");
        return Ok(0);
    }

    match command {
        "list" => cmd_list(rest),
        "scan" => cmd_scan(rest),
        "ai" => {
            if rest.is_empty() {
                return Err("usage: ai <plan|scan> ...".to_string());
            }
            match rest[0].as_str() {
                "plan" => cmd_ai_plan(&rest[1..], config_path.as_deref()),
                "scan" => cmd_ai_scan(&rest[1..], config_path.as_deref()),
                other => Err(format!("Unknown ai action {other:?}; use plan or scan")),
            }
        }
        "repl" => cmd_repl(rest, config_path.as_deref()),
        "gui" => cmd_gui(rest, config_path.as_deref()),
        "config" => cmd_config(rest, config_path.as_deref()),
        "help" => {
            print!("{USAGE}");
            Ok(0)
        }
        other => Err(format!("Unknown command {other:?}. Run `gamemaster help`.")),
    }
}

pub fn run() -> i32 {
    // Window titles are UTF-8 on stdout; switch the console to UTF-8 so they
    // do not come out garbled under a legacy code page. Best effort.
    unsafe {
        crate::win32::SetConsoleOutputCP(65001);
        crate::win32::SetConsoleCP(65001);
    }
    let args: Vec<String> = std::env::args().skip(1).collect();
    match run_with_args(&args) {
        Ok(code) => code,
        Err(message) => {
            eprintln!("error: {message}");
            1
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn command_line_splits_quotes() {
        let parts = split_command_line("scan \"hello world\" 3").unwrap();
        assert_eq!(parts, vec!["scan", "hello world", "3"]);
        assert!(split_command_line("\"unterminated").is_err());
    }

    #[test]
    fn parses_rows_and_addresses() {
        assert_eq!(parse_row("1").unwrap(), 0);
        assert!(parse_row("0").is_err());
        assert_eq!(parse_address("0x10").unwrap(), 16);
        assert_eq!(parse_address("16").unwrap(), 16);
        assert!(parse_address("zzz").is_err());
    }

    #[test]
    fn option_parser_handles_flags_and_values() {
        let args: Vec<String> = ["--process", "42", "--value=100", "--mapped"]
            .iter()
            .map(|s| s.to_string())
            .collect();
        let opts = parse_options(&args, &["process", "value"], &["mapped"]).unwrap();
        assert_eq!(opts.values.get("process").unwrap(), "42");
        assert_eq!(opts.values.get("value").unwrap(), "100");
        assert!(opts.flags.contains("mapped"));
        assert!(parse_options(&["--what".to_string()], &[], &[]).is_err());
    }
}
