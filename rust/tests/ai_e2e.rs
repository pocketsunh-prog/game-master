//! End-to-end AI flow: mock DeepSeek server -> planner -> real DummyTarget scan,
//! plus a scripted REPL run.

use std::io::{BufRead, BufReader, Read, Write};
use std::net::TcpListener;
use std::path::PathBuf;
use std::process::{Child, Command, Stdio};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

use gamemaster::ai::DeepSeekClient;
use gamemaster::planner::Planner;
use gamemaster::process::ProcessMemory;
use gamemaster::scanner::{ScanEngine, ScanFilter};
use serde_json::{json, Value};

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
            eprintln!("skipping: {} not built", path.display());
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
}

impl Drop for Target {
    fn drop(&mut self) {
        if let Some(stdin) = self.child.stdin.as_mut() {
            let _ = writeln!(stdin, "q");
        }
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

fn start_mock(responses: Vec<Value>) -> (String, thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let port = listener.local_addr().unwrap().port();
    let handle = thread::spawn(move || {
        for reply in responses {
            let (mut stream, _) = match listener.accept() {
                Ok(s) => s,
                Err(_) => break,
            };
            let mut data = Vec::new();
            let mut buf = [0u8; 4096];
            let mut body_len = 0usize;
            loop {
                let n = match stream.read(&mut buf) {
                    Ok(0) | Err(_) => break,
                    Ok(n) => n,
                };
                data.extend_from_slice(&buf[..n]);
                if let Some(pos) = data.windows(4).position(|w| w == b"\r\n\r\n") {
                    let headers = String::from_utf8_lossy(&data[..pos]).to_string();
                    body_len = headers
                        .lines()
                        .find(|l| l.to_lowercase().starts_with("content-length:"))
                        .and_then(|l| l.split(':').nth(1))
                        .and_then(|v| v.trim().parse().ok())
                        .unwrap_or(0);
                    while data.len() < pos + 4 + body_len {
                        let n = match stream.read(&mut buf) {
                            Ok(0) | Err(_) => break,
                            Ok(n) => n,
                        };
                        data.extend_from_slice(&buf[..n]);
                    }
                    break;
                }
            }
            let payload = json!({
                "choices": [{
                    "index": 0,
                    "message": {"role": "assistant", "content": reply.to_string()},
                    "finish_reason": "stop"
                }],
                "usage": {"total_tokens": 20}
            })
            .to_string();
            let response = format!(
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                payload.len(),
                payload
            );
            let _ = stream.write_all(response.as_bytes());
            let _ = stream.flush();
        }
    });
    (format!("http://127.0.0.1:{port}"), handle)
}

#[test]
fn ai_plan_and_next_against_mock_server() {
    let Some(target) = Target::start() else {
        return;
    };
    let plan_reply = json!({
        "summary": "One contiguous player record.",
        "assumptions": ["int32", "fields adjacent"],
        "attempts": [{
            "mode": "array",
            "type": "int32",
            "values": [75, 100, 30, 120, 4200],
            "why": "health/max, ammo/max, gold"
        }],
        "next_step_hint": "spend gold"
    });
    let next_reply = json!({"filter": "decreased", "values": null, "reason": "spent gold"});
    let (base_url, server) = start_mock(vec![plan_reply, next_reply]);

    let client = DeepSeekClient::new("sk-mock", "deepseek-chat", &base_url, 5.0, 0.0);
    let planner = Planner::new(&client);
    let plan = planner
        .plan_scan(
            "health 75/100, ammo 30/120, gold 4200",
            Some("DummyTarget.exe"),
        )
        .expect("plan");
    assert_eq!(plan.attempts.len(), 1);
    assert_eq!(
        plan.attempts[0].values,
        vec!["75", "100", "30", "120", "4200"]
    );

    let mut memory = ProcessMemory::new();
    memory.attach(target.pid).expect("attach");
    let results = {
        let engine = ScanEngine::new(&memory);
        engine
            .first_scan(
                plan.attempts[0].stype,
                &plan.attempts[0].values,
                true,
                false,
                None,
            )
            .expect("scan")
    };
    assert_eq!(results.count(), 1, "the player record should be unique");

    let decision = planner
        .plan_next(
            "spent 50 gold",
            results.stype,
            results.count(),
            results.array_length,
        )
        .expect("next");
    assert_eq!(decision.filter, ScanFilter::Decreased);
    assert!(decision.values.is_none());
    let _ = server.join();
}

#[test]
fn repl_runs_scripted_commands() {
    let Some(mut target) = Target::start() else {
        return;
    };
    let exe = env!("CARGO_BIN_EXE_gamemaster");
    let appdata =
        std::env::temp_dir().join(format!("gamemaster-rs-repl-appdata-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&appdata);
    let mut child = Command::new(exe)
        .args(["repl", "--process", &target.pid.to_string()])
        .env("APPDATA", &appdata)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .expect("spawn repl");
    {
        let stdin = child.stdin.as_mut().unwrap();
        writeln!(stdin, "scan 75,100,30,120,4200").unwrap();
        writeln!(stdin, "save 1 gold").unwrap();
        writeln!(stdin, "saved").unwrap();
        writeln!(stdin, "nearby 1 2").unwrap();
        writeln!(stdin, "quit").unwrap();
        stdin.flush().unwrap();
    }
    let output = child.wait_with_output().expect("repl output");
    let text = String::from_utf8_lossy(&output.stdout);
    assert!(
        output.status.success(),
        "repl failed: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert!(text.contains("Found: 1"), "unexpected output:\n{text}");
    assert!(
        text.contains("75, 100, 30, 120, 4200"),
        "unexpected output:\n{text}"
    );
    assert!(text.contains("bookmarked"), "unexpected output:\n{text}");
    assert!(text.contains("gold"), "unexpected output:\n{text}");
    assert!(
        appdata
            .join("GameMaster")
            .join("saves")
            .join("DummyTarget.json")
            .exists(),
        "saved table should have been persisted under the test APPDATA"
    );
    let _ = std::fs::remove_dir_all(&appdata);
    target.send_quit();
}

impl Target {
    fn send_quit(&mut self) {
        if let Some(stdin) = self.child.stdin.as_mut() {
            let _ = writeln!(stdin, "q");
        }
    }
}
