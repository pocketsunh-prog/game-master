//! The saved-address table, persisted per process as JSON under
//! `%APPDATA%\GameMaster\saves`.

use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};

use serde::{Deserialize, Serialize};

use crate::config::appdata_dir;
use crate::scanner::{format_value, parse_value, ScanType};

pub const FORMAT_NAME: &str = "gamemaster-python-saves";
pub const FORMAT_VERSION: u64 = 1;

static TEMP_COUNTER: AtomicU64 = AtomicU64::new(1);

pub fn default_saves_dir() -> PathBuf {
    appdata_dir().join("saves")
}

pub fn safe_name(process_name: &str) -> String {
    let mut name = process_name.trim().to_string();
    if name.to_lowercase().ends_with(".exe") {
        name.truncate(name.len() - 4);
    }
    let cleaned: String = name
        .chars()
        .map(|c| {
            if c.is_ascii_alphanumeric() || c == '.' || c == '_' || c == '-' {
                c
            } else {
                '_'
            }
        })
        .collect();
    let trimmed = cleaned.trim_matches(|c| c == '.' || c == '_' || c == '-');
    if trimmed.is_empty() {
        "unknown".to_string()
    } else {
        trimmed.to_string()
    }
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
pub struct SavedEntry {
    pub address: u64,
    #[serde(rename = "type")]
    pub stype: String,
    pub value: String,
    #[serde(default)]
    pub frozen: bool,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub label: String,
}

impl SavedEntry {
    pub fn new(address: u64, stype: ScanType, value: String, label: String) -> Self {
        SavedEntry {
            address,
            stype: stype.name().to_string(),
            value,
            frozen: false,
            label,
        }
    }

    pub fn scan_type(&self) -> Result<ScanType, String> {
        ScanType::parse(&self.stype)
    }

    pub fn value_bytes(&self) -> Result<Vec<u8>, String> {
        parse_value(self.scan_type()?, &self.value)
    }

    pub fn set_value(&mut self, stype: ScanType, data: &[u8]) {
        self.stype = stype.name().to_string();
        self.value = format_value(stype, data, 0);
    }

    pub fn display(&self, live: Option<&str>) -> String {
        let value = live.unwrap_or(&self.value);
        format!(
            "{} 0x{:016X}  {:>6}  {}{}",
            if self.frozen { "*" } else { " " },
            self.address,
            self.stype,
            value,
            if self.label.is_empty() {
                String::new()
            } else {
                format!("  {}", self.label)
            }
        )
    }
}

#[derive(Clone, Debug)]
pub struct SaveStore {
    pub directory: PathBuf,
}

impl Default for SaveStore {
    fn default() -> Self {
        SaveStore {
            directory: default_saves_dir(),
        }
    }
}

impl SaveStore {
    pub fn new(directory: PathBuf) -> Self {
        SaveStore { directory }
    }

    pub fn path_for(&self, process_name: &str) -> PathBuf {
        self.directory
            .join(format!("{}.json", safe_name(process_name)))
    }

    pub fn load(&self, process_name: &str) -> Vec<SavedEntry> {
        let path = self.path_for(process_name);
        if !path.exists() {
            return Vec::new();
        }
        let text = match std::fs::read_to_string(&path) {
            Ok(t) => t,
            Err(_) => return Vec::new(),
        };
        let text = text.strip_prefix('\u{feff}').unwrap_or(&text).to_string();
        let data: serde_json::Value = match serde_json::from_str(&text) {
            Ok(v) => v,
            Err(_) => return Vec::new(),
        };
        let entries = match data.get("entries").and_then(|v| v.as_array()) {
            Some(e) => e,
            None => return Vec::new(),
        };
        let mut out = Vec::new();
        for raw in entries {
            let entry: SavedEntry = match serde_json::from_value(raw.clone()) {
                Ok(e) => e,
                Err(_) => continue,
            };
            // Validate type and value; one bad row must not discard the rest.
            match entry.scan_type() {
                Ok(stype) => {
                    if parse_value(stype, &entry.value).is_ok() {
                        out.push(entry);
                    }
                }
                Err(_) => continue,
            }
        }
        out
    }

    /// Writes atomically. Returns the path, or None when it cannot persist.
    pub fn save(&self, process_name: &str, entries: &[SavedEntry]) -> Option<PathBuf> {
        let path = self.path_for(process_name);
        let payload = serde_json::json!({
            "format": FORMAT_NAME,
            "version": FORMAT_VERSION,
            "process": process_name,
            "entries": entries,
        });
        let text = serde_json::to_string_pretty(&payload).ok()? + "\n";
        std::fs::create_dir_all(&path.parent()?).ok()?;
        let counter = TEMP_COUNTER.fetch_add(1, Ordering::Relaxed);
        let temp = path.with_file_name(format!(".saves-{}-{}.tmp", std::process::id(), counter));
        if std::fs::write(&temp, text).is_err() {
            let _ = std::fs::remove_file(&temp);
            return None;
        }
        if std::fs::rename(&temp, &path).is_err() {
            let _ = std::fs::remove_file(&temp);
            return None;
        }
        Some(path)
    }
}

pub fn _unused(_: &Path) {}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_store(name: &str) -> (PathBuf, SaveStore) {
        let dir = std::env::temp_dir().join(format!(
            "gamemaster-rs-saves-{}-{}",
            name,
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        (dir.clone(), SaveStore::new(dir))
    }

    #[test]
    fn round_trip() {
        let (dir, store) = temp_store("roundtrip");
        let entries = vec![
            SavedEntry {
                address: 0x1000,
                stype: "int32".to_string(),
                value: "4200".to_string(),
                frozen: false,
                label: "gold".to_string(),
            },
            SavedEntry {
                address: 0x2000,
                stype: "float".to_string(),
                value: "100.5".to_string(),
                frozen: true,
                label: String::new(),
            },
        ];
        assert!(store.save("game.exe", &entries).is_some());
        let loaded = store.load("game.exe");
        assert_eq!(loaded, entries);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn isolates_processes() {
        let (dir, store) = temp_store("isolate");
        store.save(
            "one.exe",
            &[SavedEntry::new(
                1,
                ScanType::Int32,
                "1".into(),
                String::new(),
            )],
        );
        store.save(
            "two.exe",
            &[SavedEntry::new(
                2,
                ScanType::Int32,
                "2".into(),
                String::new(),
            )],
        );
        assert_eq!(store.load("one.exe")[0].address, 1);
        assert_eq!(store.load("two.exe")[0].address, 2);
        assert!(store.load("missing.exe").is_empty());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn corrupt_file_is_empty() {
        let (dir, store) = temp_store("corrupt");
        std::fs::write(store.path_for("broken.exe"), "{broken").unwrap();
        assert!(store.load("broken.exe").is_empty());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn skips_bad_entries() {
        let (dir, store) = temp_store("bad-entries");
        let path = store.path_for("mixed.exe");
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(
            &path,
            r#"{"entries":[
              {"address":5,"type":"int32","value":"7"},
              {"address":6,"type":"nonsense","value":"1"},
              {"address":7,"type":"byte","value":"999"}
            ]}"#,
        )
        .unwrap();
        let loaded = store.load("mixed.exe");
        assert_eq!(loaded.len(), 1);
        assert_eq!(loaded[0].address, 5);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn safe_names() {
        assert_eq!(safe_name("My Game!!.exe"), "My_Game");
        assert_eq!(safe_name("chrome.exe"), "chrome");
        assert_eq!(safe_name(""), "unknown");
    }
}
