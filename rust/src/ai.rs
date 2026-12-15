//! Minimal DeepSeek chat client (OpenAI-compatible `/chat/completions`).

use std::fmt;
use std::time::Duration;

use serde_json::{json, Value};

use crate::config::{require_api_key, Config, DeepSeekSettings};

pub const RETRYABLE_STATUS: [u16; 5] = [429, 500, 502, 503, 504];

#[derive(Debug, Clone)]
pub struct AiError {
    pub message: String,
    pub retryable: bool,
    pub status: Option<u16>,
}

impl AiError {
    pub fn new(message: impl Into<String>) -> Self {
        AiError {
            message: message.into(),
            retryable: false,
            status: None,
        }
    }

    pub fn with_status(message: impl Into<String>, retryable: bool, status: u16) -> Self {
        AiError {
            message: message.into(),
            retryable,
            status: Some(status),
        }
    }
}

impl fmt::Display for AiError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.message)
    }
}

impl std::error::Error for AiError {}

pub trait ChatClient {
    fn chat_json(&self, system: &str, user: &str, max_tokens: u32) -> Result<Value, AiError>;
}

#[derive(Clone, Debug)]
pub struct DeepSeekClient {
    pub api_key: String,
    pub model: String,
    pub base_url: String,
    pub timeout: f64,
    pub temperature: f64,
    pub max_retries: u32,
    pub retry_backoff: f64,
}

impl DeepSeekClient {
    pub fn new(
        api_key: impl Into<String>,
        model: impl Into<String>,
        base_url: impl Into<String>,
        timeout: f64,
        temperature: f64,
    ) -> Self {
        DeepSeekClient {
            api_key: api_key.into().trim().to_string(),
            model: model.into(),
            base_url: base_url.into().trim_end_matches('/').to_string(),
            timeout,
            temperature,
            max_retries: 2,
            retry_backoff: 1.5,
        }
    }

    pub fn from_settings(settings: &DeepSeekSettings) -> Result<Self, String> {
        let config = Config {
            deepseek: settings.clone(),
            source: None,
            searched: Vec::new(),
        };
        let key = require_api_key(&config)?;
        Ok(DeepSeekClient::new(
            key,
            settings.model.clone(),
            settings.base_url.clone(),
            settings.timeout,
            settings.temperature,
        ))
    }

    pub fn endpoint(&self) -> String {
        format!("{}/chat/completions", self.base_url)
    }

    fn post(
        &self,
        agent: &ureq::Agent,
        headers: &[(&str, String)],
        body: &[u8],
    ) -> Result<String, AiError> {
        let mut request = agent.post(&self.endpoint());
        for (name, value) in headers {
            request = request.set(name, value);
        }
        match request.send_bytes(body) {
            Ok(response) => response
                .into_string()
                .map_err(|e| AiError::new(format!("Could not read DeepSeek answer: {e}"))),
            Err(ureq::Error::Status(code, response)) => {
                let detail_raw = response.into_string().unwrap_or_default();
                let detail = extract_error_detail(&detail_raw);
                let message = match code {
                    401 => "DeepSeek rejected the API key (401). Check deepseek.api_key in your config file.".to_string(),
                    402 => "DeepSeek reports insufficient balance (402).".to_string(),
                    429 => "DeepSeek rate limit reached (429). Try again shortly.".to_string(),
                    _ if RETRYABLE_STATUS.contains(&code) => {
                        format!("DeepSeek server error ({code}).")
                    }
                    _ => format!("DeepSeek request failed ({code})."),
                };
                let message = if detail.is_empty() {
                    message
                } else {
                    format!("{message}\n  {detail}")
                };
                Err(AiError::with_status(
                    message,
                    RETRYABLE_STATUS.contains(&code),
                    code,
                ))
            }
            Err(ureq::Error::Transport(transport)) => Err(AiError::new(format!(
                "Could not reach DeepSeek at {}: {transport}. Check your network or proxy settings.",
                self.endpoint()
            ))),
        }
    }
}

impl ChatClient for DeepSeekClient {
    fn chat_json(&self, system: &str, user: &str, max_tokens: u32) -> Result<Value, AiError> {
        if self.api_key.is_empty() {
            return Err(AiError::new(
                "No DeepSeek API key. Run `gamemaster config init` and put the key in config.json, or set DEEPSEEK_API_KEY.",
            ));
        }

        let mut payload = json!({
            "model": self.model,
            "messages": [
                {"role": "system", "content": system},
                {"role": "user", "content": user},
            ],
            "temperature": self.temperature,
            "max_tokens": max_tokens,
            "stream": false,
            "response_format": {"type": "json_object"},
        });
        let auth = format!("Bearer {}", self.api_key);
        let headers = vec![
            ("Content-Type", "application/json".to_string()),
            ("Accept", "application/json".to_string()),
            ("Authorization", auth),
        ];
        let timeout = self.timeout.max(1.0);
        let agent = ureq::AgentBuilder::new()
            .timeout(Duration::from_secs_f64(timeout))
            .build();

        let mut attempts: u32 = 0;
        loop {
            let body = serde_json::to_vec(&payload)
                .map_err(|e| AiError::new(format!("Could not encode request: {e}")))?;
            match self.post(&agent, &headers, &body) {
                Ok(text) => {
                    let data: Value = serde_json::from_str(&text).map_err(|e| {
                        AiError::new(format!("DeepSeek returned invalid JSON: {e}"))
                    })?;
                    return extract_reply(&data);
                }
                Err(err) => {
                    // Some models reject response_format; prompts already ask
                    // for JSON, so drop it and try once more.
                    if err.status == Some(400)
                        && err.message.to_lowercase().contains("response_format")
                        && payload.get("response_format").is_some()
                    {
                        if let Some(object) = payload.as_object_mut() {
                            object.remove("response_format");
                        }
                        continue;
                    }
                    if !err.retryable || attempts >= self.max_retries {
                        return Err(err);
                    }
                    attempts += 1;
                    std::thread::sleep(Duration::from_secs_f64(
                        self.retry_backoff * attempts as f64,
                    ));
                }
            }
        }
    }
}

fn extract_error_detail(raw: &str) -> String {
    if let Ok(value) = serde_json::from_str::<Value>(raw) {
        if let Some(error) = value.get("error") {
            if let Some(message) = error.get("message").and_then(|m| m.as_str()) {
                return message.trim().to_string();
            }
            if let Some(message) = error.as_str() {
                return message.trim().to_string();
            }
        }
    }
    raw.trim().chars().take(300).collect()
}

fn extract_reply(data: &Value) -> Result<Value, AiError> {
    let choices = data
        .get("choices")
        .and_then(|c| c.as_array())
        .ok_or_else(|| AiError::new("DeepSeek returned no choices."))?;
    let first = choices
        .first()
        .ok_or_else(|| AiError::new("DeepSeek returned no choices."))?;
    let content = first
        .get("message")
        .and_then(|m| m.get("content"))
        .and_then(|c| c.as_str())
        .unwrap_or("");
    if content.trim().is_empty() {
        return Err(AiError::new("DeepSeek returned an empty answer."));
    }
    parse_json_content(content)
}

/// Parses a model answer that should be JSON, tolerating code fences.
pub fn parse_json_content(content: &str) -> Result<Value, AiError> {
    let mut text = content.trim().to_string();
    if text.starts_with("```") {
        let mut lines: Vec<&str> = text.lines().collect();
        if !lines.is_empty() {
            lines.remove(0);
        }
        if lines
            .last()
            .map(|l| l.trim().starts_with("```"))
            .unwrap_or(false)
        {
            lines.pop();
        }
        text = lines.join("\n").trim().to_string();
    }

    match serde_json::from_str::<Value>(&text) {
        Ok(value) => {
            if value.is_object() {
                Ok(value)
            } else {
                Err(AiError::new(
                    "DeepSeek returned JSON that is not an object.",
                ))
            }
        }
        Err(first_error) => {
            let start = text.find('{');
            let end = text.rfind('}');
            if let (Some(start), Some(end)) = (start, end) {
                if end > start {
                    if let Ok(value) = serde_json::from_str::<Value>(&text[start..=end]) {
                        if value.is_object() {
                            return Ok(value);
                        }
                    }
                }
            }
            let preview: String = text.chars().take(400).collect();
            Err(AiError::new(format!(
                "DeepSeek did not return valid JSON ({first_error}). Raw answer: {preview}"
            )))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{Read, Write};
    use std::net::TcpListener;
    use std::sync::{Arc, Mutex};
    use std::thread;

    struct MockServer {
        base_url: String,
        requests: Arc<Mutex<Vec<String>>>,
        handle: Option<thread::JoinHandle<()>>,
    }

    impl MockServer {
        fn start(responses: Vec<(u16, String)>) -> MockServer {
            let listener = TcpListener::bind("127.0.0.1:0").unwrap();
            let port = listener.local_addr().unwrap().port();
            let requests = Arc::new(Mutex::new(Vec::new()));
            let recorded = requests.clone();
            let handle = thread::spawn(move || {
                for (status, body) in responses {
                    let (mut stream, _) = match listener.accept() {
                        Ok(s) => s,
                        Err(_) => break,
                    };
                    let mut data = Vec::new();
                    let mut buf = [0u8; 4096];
                    loop {
                        let n = match stream.read(&mut buf) {
                            Ok(0) | Err(_) => break,
                            Ok(n) => n,
                        };
                        data.extend_from_slice(&buf[..n]);
                        if let Some(pos) = find_header_end(&data) {
                            let headers = String::from_utf8_lossy(&data[..pos]).to_string();
                            let length = content_length(&headers);
                            while data.len() < pos + 4 + length {
                                let n = match stream.read(&mut buf) {
                                    Ok(0) | Err(_) => break,
                                    Ok(n) => n,
                                };
                                data.extend_from_slice(&buf[..n]);
                            }
                            break;
                        }
                    }
                    let text = String::from_utf8_lossy(&data).to_string();
                    recorded.lock().unwrap().push(text);
                    let payload = if status == 200 {
                        json!({
                            "choices": [{
                                "index": 0,
                                "message": {"role": "assistant", "content": body},
                                "finish_reason": "stop"
                            }],
                            "usage": {"total_tokens": 15}
                        })
                        .to_string()
                    } else {
                        body
                    };
                    let response = format!(
                        "HTTP/1.1 {status} OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{payload}",
                        payload.len()
                    );
                    let _ = stream.write_all(response.as_bytes());
                    let _ = stream.flush();
                }
            });
            MockServer {
                base_url: format!("http://127.0.0.1:{port}"),
                requests,
                handle: Some(handle),
            }
        }

        fn request_bodies(&self) -> Vec<String> {
            self.requests.lock().unwrap().clone()
        }
    }

    impl Drop for MockServer {
        fn drop(&mut self) {
            // A test may deliberately make fewer requests than there are
            // scripted responses (e.g. 401 is never retried). The server thread
            // is blocked on accept() in that case; detach it instead of joining
            // so the test does not hang. The process exits when the test run ends.
            let _ = self.handle.take();
        }
    }

    fn find_header_end(data: &[u8]) -> Option<usize> {
        data.windows(4).position(|w| w == b"\r\n\r\n")
    }

    fn content_length(headers: &str) -> usize {
        headers
            .lines()
            .find(|l| l.to_lowercase().starts_with("content-length:"))
            .and_then(|l| l.split(':').nth(1))
            .and_then(|v| v.trim().parse().ok())
            .unwrap_or(0)
    }

    fn client(base_url: &str) -> DeepSeekClient {
        let mut c = DeepSeekClient::new("sk-test", "deepseek-chat", base_url, 5.0, 0.0);
        c.max_retries = 0;
        c.retry_backoff = 0.01;
        c
    }

    #[test]
    fn successful_request() {
        let server =
            MockServer::start(vec![(200, r#"{"summary":"ok","attempts":[]}"#.to_string())]);
        let reply = client(&server.base_url)
            .chat_json("system prompt", "user prompt", 900)
            .unwrap();
        assert_eq!(reply["summary"], "ok");
        let requests = server.request_bodies();
        assert_eq!(requests.len(), 1);
        assert!(requests[0].contains("POST /chat/completions"));
        assert!(requests[0].contains("Bearer sk-test"));
        assert!(requests[0].contains("\"response_format\""));
        assert!(requests[0].contains("deepseek-chat"));
    }

    #[test]
    fn unauthorized_is_not_retried() {
        let server = MockServer::start(vec![
            (
                401,
                r#"{"error":{"message":"invalid api key"}}"#.to_string(),
            ),
            (200, r#"{"ok":true}"#.to_string()),
        ]);
        let mut c = client(&server.base_url);
        c.max_retries = 2;
        let err = c.chat_json("s", "u", 100).unwrap_err();
        assert!(err.message.contains("401"));
        assert!(err.message.contains("API key"));
        assert_eq!(server.request_bodies().len(), 1);
    }

    #[test]
    fn server_error_is_retried() {
        let server = MockServer::start(vec![
            (500, r#"{"error":{"message":"oops"}}"#.to_string()),
            (200, r#"{"summary":"second try"}"#.to_string()),
        ]);
        let mut c = client(&server.base_url);
        c.max_retries = 1;
        let reply = c.chat_json("s", "u", 100).unwrap();
        assert_eq!(reply["summary"], "second try");
        assert_eq!(server.request_bodies().len(), 2);
    }

    #[test]
    fn json_mode_fallback_when_rejected() {
        let server = MockServer::start(vec![
            (
                400,
                r#"{"error":{"message":"response_format is not supported by this model"}}"#
                    .to_string(),
            ),
            (200, r#"{"summary":"fallback"}"#.to_string()),
        ]);
        let reply = client(&server.base_url).chat_json("s", "u", 100).unwrap();
        assert_eq!(reply["summary"], "fallback");
        let requests = server.request_bodies();
        assert_eq!(requests.len(), 2);
        assert!(requests[0].contains("response_format"));
        assert!(!requests[1].contains("response_format"));
    }

    #[test]
    fn fenced_json_is_accepted() {
        let server = MockServer::start(vec![(
            200,
            "```json\n{\"summary\":\"fenced\"}\n```".to_string(),
        )]);
        let reply = client(&server.base_url).chat_json("s", "u", 100).unwrap();
        assert_eq!(reply["summary"], "fenced");
    }

    #[test]
    fn malformed_json_is_rejected() {
        let server = MockServer::start(vec![(200, "not json".to_string())]);
        assert!(client(&server.base_url).chat_json("s", "u", 100).is_err());
    }

    #[test]
    fn missing_key_is_rejected_without_network() {
        let c = DeepSeekClient::new("", "deepseek-chat", "http://127.0.0.1:1", 1.0, 0.0);
        let err = c.chat_json("s", "u", 10).unwrap_err();
        assert!(err.message.contains("API key"));
    }

    #[test]
    fn parses_embedded_object() {
        let parsed = parse_json_content("prefix {\"a\": 1} suffix").unwrap();
        assert_eq!(parsed["a"], 1);
    }
}
