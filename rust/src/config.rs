//! Configuration: where the DeepSeek API key and model live.
//!
//! Search order (first hit wins):
//!   1. `--config PATH`
//!   2. `GAMEMASTER_CONFIG`
//!   3. `./config.json`
//!   4. `%APPDATA%\GameMaster\config.json`
//!
//! Environment variables override individual fields of the loaded file:
//! `DEEPSEEK_API_KEY`, `GAMEMASTER_MODEL`, `GAMEMASTER_BASE_URL`,
//! `GAMEMASTER_TIMEOUT`.

use std::path::{Path, PathBuf};

pub const DEFAULT_BASE_URL: &str = "https://api.deepseek.com";
pub const DEFAULT_MODEL: &str = "deepseek-chat";
pub const DEFAULT_TIMEOUT: f64 = 60.0;
pub const CONFIG_FILENAME: &str = "config.json";

#[derive(Clone, Debug)]
pub struct DeepSeekSettings {
    pub api_key: String,
    pub model: String,
    pub base_url: String,
    pub timeout: f64,
    pub temperature: f64,
}

impl Default for DeepSeekSettings {
    fn default() -> Self {
        DeepSeekSettings {
            api_key: String::new(),
            model: DEFAULT_MODEL.to_string(),
            base_url: DEFAULT_BASE_URL.to_string(),
            timeout: DEFAULT_TIMEOUT,
            temperature: 0.0,
        }
    }
}

impl DeepSeekSettings {
    pub fn configured(&self) -> bool {
        !self.api_key.trim().is_empty()
    }

    pub fn masked_key(&self) -> String {
        let key = self.api_key.trim();
        if key.is_empty() {
            return "(not set)".to_string();
        }
        let chars: Vec<char> = key.chars().collect();
        if chars.len() <= 8 {
            let mut out = chars[0].to_string();
            for _ in 1..chars.len() {
                out.push('*');
            }
            return out;
        }
        let first: String = chars[..6].iter().collect();
        let last: String = chars[chars.len() - 4..].iter().collect();
        format!("{first}...{last}")
    }
}

#[derive(Clone, Debug)]
pub struct Config {
    pub deepseek: DeepSeekSettings,
    pub source: Option<PathBuf>,
    pub searched: Vec<PathBuf>,
}

pub fn appdata_dir() -> PathBuf {
    if let Ok(root) = std::env::var("APPDATA") {
        if !root.is_empty() {
            return PathBuf::from(root).join("GameMaster");
        }
    }
    let home = std::env::var("USERPROFILE")
        .or_else(|_| std::env::var("HOME"))
        .unwrap_or_else(|_| ".".to_string());
    PathBuf::from(home).join(".gamemaster")
}

pub fn default_config_path() -> PathBuf {
    appdata_dir().join(CONFIG_FILENAME)
}

pub fn config_candidates() -> Vec<PathBuf> {
    let mut candidates = Vec::new();
    if let Ok(env_path) = std::env::var("GAMEMASTER_CONFIG") {
        if !env_path.is_empty() {
            candidates.push(PathBuf::from(env_path));
        }
    }
    if let Ok(cwd) = std::env::current_dir() {
        candidates.push(cwd.join(CONFIG_FILENAME));
    }
    candidates.push(default_config_path());
    candidates
}

fn number(value: Option<&serde_json::Value>, fallback: f64, name: &str) -> Result<f64, String> {
    match value {
        None | Some(serde_json::Value::Null) => Ok(fallback),
        Some(v) => v
            .as_f64()
            .ok_or_else(|| format!("{name} must be a number, got {v}")),
    }
}

pub fn load_config(explicit: Option<&Path>) -> Result<Config, String> {
    let mut searched = Vec::new();
    let path: Option<PathBuf> = if let Some(explicit) = explicit {
        searched.push(explicit.to_path_buf());
        if !explicit.exists() {
            return Err(format!("Config file not found: {}", explicit.display()));
        }
        Some(explicit.to_path_buf())
    } else {
        let mut found = None;
        for candidate in config_candidates() {
            searched.push(candidate.clone());
            if candidate.exists() {
                found = Some(candidate);
                break;
            }
        }
        found
    };

    let data: serde_json::Value = match &path {
        Some(p) => {
            let text = std::fs::read_to_string(p)
                .map_err(|e| format!("Cannot read {}: {e}", p.display()))?;
            let text = text.strip_prefix('\u{feff}').unwrap_or(&text);
            let value: serde_json::Value = serde_json::from_str(text)
                .map_err(|e| format!("{} is not valid JSON: {e}", p.display()))?;
            if !value.is_object() {
                return Err(format!("{} must contain a JSON object.", p.display()));
            }
            value
        }
        None => serde_json::Value::Object(serde_json::Map::new()),
    };

    let section = data.get("deepseek").unwrap_or(&data);
    if !section.is_object() {
        return Err("The 'deepseek' section must be a JSON object.".to_string());
    }

    let mut settings = DeepSeekSettings {
        api_key: section
            .get("api_key")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string(),
        model: section
            .get("model")
            .and_then(|v| v.as_str())
            .filter(|s| !s.is_empty())
            .unwrap_or(DEFAULT_MODEL)
            .to_string(),
        base_url: section
            .get("base_url")
            .and_then(|v| v.as_str())
            .filter(|s| !s.is_empty())
            .unwrap_or(DEFAULT_BASE_URL)
            .to_string(),
        timeout: number(
            section.get("timeout_seconds"),
            DEFAULT_TIMEOUT,
            "timeout_seconds",
        )?,
        temperature: number(section.get("temperature"), 0.0, "temperature")?,
    };

    if let Ok(v) = std::env::var("DEEPSEEK_API_KEY") {
        if !v.is_empty() {
            settings.api_key = v;
        }
    }
    if let Ok(v) = std::env::var("GAMEMASTER_MODEL") {
        if !v.is_empty() {
            settings.model = v;
        }
    }
    if let Ok(v) = std::env::var("GAMEMASTER_BASE_URL") {
        if !v.is_empty() {
            settings.base_url = v;
        }
    }
    if let Ok(v) = std::env::var("GAMEMASTER_TIMEOUT") {
        if !v.is_empty() {
            settings.timeout = v
                .parse::<f64>()
                .map_err(|_| format!("GAMEMASTER_TIMEOUT must be a number, got {v}"))?;
        }
    }

    Ok(Config {
        deepseek: settings,
        source: path,
        searched,
    })
}

pub fn example_config_text() -> String {
    serde_json::json!({
        "deepseek": {
            "api_key": "sk-your-key-here",
            "model": DEFAULT_MODEL,
            "base_url": DEFAULT_BASE_URL,
            "timeout_seconds": DEFAULT_TIMEOUT,
            "temperature": 0,
        }
    })
    .to_string()
        + "\n"
}

pub fn write_example_config(path: Option<&Path>, force: bool) -> Result<PathBuf, String> {
    let target = path
        .map(|p| p.to_path_buf())
        .unwrap_or_else(default_config_path);
    if target.exists() && !force {
        return Err(format!(
            "{} already exists (use --force to overwrite).",
            target.display()
        ));
    }
    if let Some(parent) = target.parent() {
        std::fs::create_dir_all(parent)
            .map_err(|e| format!("Cannot create {}: {e}", parent.display()))?;
    }
    std::fs::write(&target, pretty_json(&example_config_text())?)
        .map_err(|e| format!("Cannot write {}: {e}", target.display()))?;
    Ok(target)
}

fn pretty_json(text: &str) -> Result<String, String> {
    let value: serde_json::Value =
        serde_json::from_str(text).map_err(|e| format!("internal JSON error: {e}"))?;
    Ok(serde_json::to_string_pretty(&value).unwrap_or_else(|_| text.to_string()) + "\n")
}

pub fn require_api_key(config: &Config) -> Result<String, String> {
    let key = config.deepseek.api_key.trim();
    if !key.is_empty() {
        return Ok(key.to_string());
    }
    let searched = if config.searched.is_empty() {
        "(none)".to_string()
    } else {
        config
            .searched
            .iter()
            .map(|p| p.display().to_string())
            .collect::<Vec<_>>()
            .join(", ")
    };
    Err(format!(
        "No DeepSeek API key configured.\n\
         \x20 Run:  gamemaster config init\n\
         \x20 Then put your key in {}\n\
         \x20 Or set the DEEPSEEK_API_KEY environment variable.\n\
         \x20 Looked in: {}",
        default_config_path().display(),
        searched
    ))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "gamemaster-rs-test-{}-{}",
            name,
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn loads_key_and_model() {
        let dir = temp_dir("config");
        let path = dir.join("config.json");
        std::fs::write(
            &path,
            r#"{"deepseek":{"api_key":"sk-abc","model":"deepseek-reasoner","timeout_seconds":12,"temperature":0.2}}"#,
        )
        .unwrap();
        let config = load_config(Some(&path)).unwrap();
        assert_eq!(config.deepseek.api_key, "sk-abc");
        assert_eq!(config.deepseek.model, "deepseek-reasoner");
        assert_eq!(config.deepseek.timeout, 12.0);
        assert_eq!(config.deepseek.temperature, 0.2);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn invalid_and_missing_files_are_errors() {
        let dir = temp_dir("config-bad");
        let missing = dir.join("nope.json");
        assert!(load_config(Some(&missing)).is_err());
        let bad = dir.join("bad.json");
        std::fs::write(&bad, "{not json").unwrap();
        assert!(load_config(Some(&bad)).is_err());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn masked_key_hides_middle() {
        let settings = DeepSeekSettings {
            api_key: "sk-1234567890abcdef".to_string(),
            ..Default::default()
        };
        let masked = settings.masked_key();
        assert!(masked.starts_with("sk-123"));
        assert!(masked.ends_with("cdef"));
        assert!(!masked.contains("4567890"));
        assert_eq!(DeepSeekSettings::default().masked_key(), "(not set)");
    }

    #[test]
    fn missing_key_message_is_actionable() {
        let config = Config {
            deepseek: DeepSeekSettings::default(),
            source: None,
            searched: vec![PathBuf::from("config.json")],
        };
        let err = require_api_key(&config).unwrap_err();
        assert!(err.contains("config init"));
        assert!(err.contains("DEEPSEEK_API_KEY"));
    }

    #[test]
    fn example_config_roundtrips() {
        let dir = temp_dir("config-example");
        let target = dir.join("nested").join("config.json");
        write_example_config(Some(&target), false).unwrap();
        assert!(write_example_config(Some(&target), false).is_err());
        write_example_config(Some(&target), true).unwrap();
        let text = std::fs::read_to_string(&target).unwrap();
        let value: serde_json::Value = serde_json::from_str(&text).unwrap();
        assert_eq!(value["deepseek"]["model"], DEFAULT_MODEL);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
