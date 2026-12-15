//! End-to-end tests against bin\DummyTarget.exe, plus a CLI smoke test.
//! The DummyTarget tests return early when the exe has not been built.

use std::io::{BufRead, BufReader, Write};
use std::path::PathBuf;
use std::process::{Child, Command, Stdio};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

use gamemaster::process::ProcessMemory;
use gamemaster::scanner::{parse_value, ScanEngine, ScanFilter, ScanType};

fn dummy_path() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("..")
        .join("bin")
        .join("DummyTarget.exe")
}

struct Target {
    child: Child,
    lines: Arc<Mutex<Vec<String>>>,
    pid: u32,
}

impl Target {
    fn start() -> Option<Target> {
        let path = dummy_path();
        if !path.exists() {
            eprintln!(
                "skipping: {} not built (run build.bat first)",
                path.display()
            );
            return None;
        }
        let mut child = Command::new(&path)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn()
            .ok()?;
        let stdout = child.stdout.take()?;
        let lines = Arc::new(Mutex::new(Vec::new()));
        let reader_lines = lines.clone();
        thread::spawn(move || {
            for line in BufReader::new(stdout).lines().map_while(Result::ok) {
                reader_lines.lock().unwrap().push(line);
            }
        });

        let deadline = Instant::now() + Duration::from_secs(10);
        let mut pid = None;
        while Instant::now() < deadline {
            {
                let guard = lines.lock().unwrap();
                for line in guard.iter() {
                    if let Some(start) = line.find("(pid ") {
                        let rest = &line[start + 5..];
                        if let Some(end) = rest.find(')') {
                            if let Ok(value) = rest[..end].trim().parse::<u32>() {
                                pid = Some(value);
                                break;
                            }
                        }
                    }
                }
            }
            if pid.is_some() {
                break;
            }
            thread::sleep(Duration::from_millis(50));
        }
        let pid = pid.expect("DummyTarget did not print its pid");
        Some(Target { child, lines, pid })
    }

    fn send(&mut self, command: &str) {
        if let Some(stdin) = self.child.stdin.as_mut() {
            let _ = writeln!(stdin, "{command}");
            let _ = stdin.flush();
        }
    }

    fn wait_for(&self, needle: &str, timeout: Duration) -> bool {
        let deadline = Instant::now() + timeout;
        while Instant::now() < deadline {
            {
                let guard = self.lines.lock().unwrap();
                if guard.iter().any(|line| line.contains(needle)) {
                    return true;
                }
            }
            thread::sleep(Duration::from_millis(50));
        }
        false
    }
}

impl Drop for Target {
    fn drop(&mut self) {
        self.send("q");
        let deadline = Instant::now() + Duration::from_secs(2);
        while Instant::now() < deadline {
            if let Ok(Some(_)) = self.child.try_wait() {
                return;
            }
            thread::sleep(Duration::from_millis(50));
        }
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

#[test]
fn int32_scan_filter_write() {
    let Some(mut target) = Target::start() else {
        return;
    };
    let mut memory = ProcessMemory::new();
    memory.attach(target.pid).expect("attach");

    let results;
    {
        let engine = ScanEngine::new(&memory);
        results = engine
            .first_scan(ScanType::Int32, &["1000".to_string()], true, false, None)
            .expect("first scan");
    }
    assert!(results.count() > 0, "first scan should find 1000");

    target.send("+");
    target.send("+");
    target.send("+");
    assert!(
        target.wait_for("int = 1003", Duration::from_secs(10)),
        "target never reached 1003"
    );

    let narrowed = {
        let engine = ScanEngine::new(&memory);
        engine
            .next_scan(
                &results,
                ScanFilter::Exact,
                Some(&["1003".to_string()]),
                None,
            )
            .expect("next scan")
    };
    assert!(
        narrowed.count() >= 1,
        "exact filter should keep the address"
    );

    let poke = parse_value(ScanType::Int32, "99999").unwrap();
    for address in &narrowed.addresses {
        assert!(memory.write(*address, &poke), "write to 0x{address:X}");
    }
    target.send("p");
    assert!(
        target.wait_for("int = 99999", Duration::from_secs(10)),
        "target never reported the written value"
    );
    let current = memory.read(narrowed.addresses[0], 4).unwrap();
    assert_eq!(current, poke);
}

#[test]
fn float_scan_and_write() {
    let Some(mut target) = Target::start() else {
        return;
    };
    let mut memory = ProcessMemory::new();
    memory.attach(target.pid).expect("attach");

    let results = {
        let engine = ScanEngine::new(&memory);
        engine
            .first_scan(ScanType::Float, &["100.5".to_string()], true, false, None)
            .expect("float first scan")
    };
    assert!(results.count() > 0);

    target.send("]");
    assert!(
        target.wait_for("float = 102", Duration::from_secs(10)),
        "target never reached 102"
    );
    let narrowed = {
        let engine = ScanEngine::new(&memory);
        engine
            .next_scan(
                &results,
                ScanFilter::Exact,
                Some(&["102".to_string()]),
                None,
            )
            .expect("float next scan")
    };
    assert!(narrowed.count() >= 1);
    let value = parse_value(ScanType::Float, "1234.5").unwrap();
    assert!(memory.write(narrowed.addresses[0], &value));
    target.send("p");
    assert!(target.wait_for("float = 1234.5", Duration::from_secs(10)));
}

#[test]
fn relative_filter_on_live_process() {
    let Some(mut target) = Target::start() else {
        return;
    };
    let mut memory = ProcessMemory::new();
    memory.attach(target.pid).expect("attach");
    let results = {
        let engine = ScanEngine::new(&memory);
        engine
            .first_scan(ScanType::Int32, &["1000".to_string()], true, false, None)
            .expect("first scan")
    };
    assert!(results.count() > 0);

    target.send("+");
    assert!(target.wait_for("int = 1001", Duration::from_secs(10)));
    let increased = {
        let engine = ScanEngine::new(&memory);
        engine
            .next_scan(&results, ScanFilter::Increased, None, None)
            .expect("increased")
    };
    assert!(increased.count() >= 1);
    let unchanged = {
        let engine = ScanEngine::new(&memory);
        engine
            .next_scan(&increased, ScanFilter::Unchanged, None, None)
            .expect("unchanged")
    };
    assert!(unchanged.count() >= 1);
}

#[test]
fn cli_list_and_scan() {
    let exe = env!("CARGO_BIN_EXE_gamemaster");
    let list = Command::new(exe)
        .args(["list", "--limit", "2"])
        .output()
        .expect("run gamemaster list");
    assert!(list.status.success(), "list failed: {:?}", list.stderr);
    let text = String::from_utf8_lossy(&list.stdout);
    assert!(
        text.contains("process(es)"),
        "unexpected list output: {text}"
    );

    let Some(target) = Target::start() else {
        return;
    };
    let scan = Command::new(exe)
        .args([
            "scan",
            "--process",
            &target.pid.to_string(),
            "--value",
            "75,100,30,120,4200",
            "--limit",
            "3",
        ])
        .output()
        .expect("run gamemaster scan");
    assert!(scan.status.success(), "scan failed: {:?}", scan.stderr);
    let text = String::from_utf8_lossy(&scan.stdout);
    assert!(text.contains("Found: 1"), "unexpected scan output: {text}");
    assert!(
        text.contains("75, 100, 30, 120, 4200"),
        "missing record: {text}"
    );
}
