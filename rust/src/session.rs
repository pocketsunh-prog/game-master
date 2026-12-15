//! High-level session shared by the CLI, REPL and GUI.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, MutexGuard};
use std::thread::{self, JoinHandle};
use std::time::Duration;

use crate::process::{find_processes, ProcessInfo, ProcessMemory};
use crate::saves::{SaveStore, SavedEntry};
use crate::scanner::{
    format_record, format_value, parse_value, split_value_text, ScanEngine, ScanFilter,
    ScanResults, ScanType,
};

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
}

pub fn resolve_process(query: &str) -> Result<ProcessInfo, String> {
    let matches = find_processes(query, true)?;
    if matches.is_empty() {
        return Err(format!("No running process matches {query:?}."));
    }
    if matches.len() == 1 {
        return Ok(matches[0].clone());
    }
    let listing: Vec<String> = matches
        .iter()
        .take(20)
        .map(|m| format!("  {:>6}  {}", m.pid, m.label()))
        .collect();
    Err(format!(
        "{query:?} matches several processes; use a pid instead:\n{}",
        listing.join("\n")
    ))
}

#[derive(Clone, Debug)]
struct FrozenWrite {
    address: u64,
    bytes: Vec<u8>,
}

#[derive(Clone, Debug)]
pub struct NearbyRow {
    pub address: usize,
    pub offset: i64,
    pub value: String,
    pub raw_hex: String,
}

pub struct Session {
    pub memory: Arc<Mutex<ProcessMemory>>,
    pub results: Option<ScanResults>,
    pub stype: ScanType,
    pub saved: Vec<SavedEntry>,
    pub store: SaveStore,
    frozen_entries: Arc<Mutex<Vec<FrozenWrite>>>,
    freeze_stop: Arc<AtomicBool>,
    freezer: Option<JoinHandle<()>>,
}

impl Default for Session {
    fn default() -> Self {
        Self::open(None)
    }
}

impl Session {
    pub fn open(store: Option<SaveStore>) -> Self {
        let memory = Arc::new(Mutex::new(ProcessMemory::new()));
        let frozen_entries: Arc<Mutex<Vec<FrozenWrite>>> = Arc::new(Mutex::new(Vec::new()));
        let freeze_stop = Arc::new(AtomicBool::new(false));
        let freezer = {
            let memory = memory.clone();
            let entries = frozen_entries.clone();
            let stop = freeze_stop.clone();
            Some(thread::spawn(move || {
                while !stop.load(Ordering::Relaxed) {
                    thread::sleep(Duration::from_millis(100));
                    if stop.load(Ordering::Relaxed) {
                        break;
                    }
                    let list = lock(&entries).clone();
                    if list.is_empty() {
                        continue;
                    }
                    let guard = lock(&memory);
                    if !guard.is_attached() {
                        continue;
                    }
                    for item in &list {
                        guard.write(item.address as usize, &item.bytes);
                    }
                }
            }))
        };
        Session {
            memory,
            results: None,
            stype: ScanType::Int32,
            saved: Vec::new(),
            store: store.unwrap_or_default(),
            frozen_entries,
            freeze_stop,
            freezer,
        }
    }

    // -- lifecycle ---------------------------------------------------------

    pub fn attach(&mut self, pid: u32) -> Result<ProcessInfo, String> {
        {
            let mut memory = lock(&self.memory);
            memory.attach(pid)?;
            let mut info = ProcessInfo {
                pid,
                name: memory.process_name.clone(),
                title: String::new(),
                working_set: 0,
                session_id: -1,
            };
            if let Ok(processes) = find_processes(&pid.to_string(), true) {
                if let Some(found) = processes.into_iter().next() {
                    info.title = found.title;
                    info.working_set = found.working_set;
                    info.session_id = found.session_id;
                }
            }
            self.saved = self.store.load(&info.name);
            self.results = None;
            self.update_freeze_locked();
            Ok(info)
        }
    }

    pub fn attach_query(&mut self, query: &str) -> Result<ProcessInfo, String> {
        let target = resolve_process(query)?;
        self.attach(target.pid)
    }

    pub fn attached(&self) -> bool {
        lock(&self.memory).is_attached()
    }

    pub fn target_label(&self) -> String {
        let memory = lock(&self.memory);
        if !memory.is_attached() {
            return "not attached".to_string();
        }
        format!(
            "{} (pid {}), {}-bit",
            memory.process_name,
            memory.pid,
            if memory.is_32bit { 32 } else { 64 }
        )
    }

    pub fn close(&mut self) {
        self.freeze_stop.store(true, Ordering::Relaxed);
        if let Some(handle) = self.freezer.take() {
            let _ = handle.join();
        }
        self.save_table();
        lock(&self.memory).detach();
    }

    pub fn save_table(&self) {
        let memory = lock(&self.memory);
        if !memory.is_attached() {
            return;
        }
        let path = self.store.path_for(&memory.process_name);
        if self.saved.is_empty() && !path.exists() {
            return;
        }
        self.store.save(&memory.process_name, &self.saved);
    }

    fn update_freeze_locked(&self) {
        let mut list = Vec::new();
        for entry in &self.saved {
            if !entry.frozen {
                continue;
            }
            if let Ok(bytes) = entry.value_bytes() {
                list.push(FrozenWrite {
                    address: entry.address,
                    bytes,
                });
            }
        }
        *lock(&self.frozen_entries) = list;
    }

    pub fn update_freeze(&self) {
        self.update_freeze_locked();
    }

    // -- scanning ----------------------------------------------------------

    pub fn first_scan(
        &mut self,
        value_text: &str,
        stype: Option<ScanType>,
        aligned: bool,
        include_mapped: bool,
        progress: Option<&mut dyn FnMut(u64, u64)>,
    ) -> Result<ScanResults, String> {
        if !self.attached() {
            return Err("Not attached to a process.".to_string());
        }
        let chosen = stype.unwrap_or(self.stype);
        let values = split_value_text(value_text);
        if values.is_empty() {
            return Err("Enter a value to scan for.".to_string());
        }
        let memory = lock(&self.memory);
        let engine = ScanEngine::new(&*memory);
        let results = engine.first_scan(chosen, &values, aligned, include_mapped, progress)?;
        drop(memory);
        self.stype = chosen;
        self.results = Some(results.clone());
        Ok(results)
    }

    pub fn next_scan(
        &mut self,
        filter: ScanFilter,
        value_text: Option<&str>,
        progress: Option<&mut dyn FnMut(u64, u64)>,
    ) -> Result<ScanResults, String> {
        if !self.attached() {
            return Err("Not attached to a process.".to_string());
        }
        if self.results.is_none() {
            return Err("Run a first scan before filtering.".to_string());
        }
        let values = value_text.map(split_value_text);
        let memory = lock(&self.memory);
        let previous = self.results.as_ref().unwrap();
        let engine = ScanEngine::new(&*memory);
        let results = engine.next_scan(previous, filter, values.as_deref(), progress)?;
        drop(memory);
        self.results = Some(results.clone());
        Ok(results)
    }

    pub fn reset_scan(&mut self) {
        self.results = None;
    }

    pub fn result_count(&self) -> usize {
        self.results.as_ref().map(|r| r.count()).unwrap_or(0)
    }

    pub fn top_results(&self, limit: usize) -> Vec<(usize, String)> {
        match &self.results {
            None => Vec::new(),
            Some(results) => (0..results.count().min(limit))
                .map(|i| {
                    (
                        results.addresses[i],
                        format_record(results.stype, results.record_at(i), results.array_length),
                    )
                })
                .collect(),
        }
    }

    pub fn write_result(&mut self, index: usize, value_text: &str) -> Result<SavedEntry, String> {
        let (stype, address, data) = {
            if !self.attached() {
                return Err("Not attached to a process.".to_string());
            }
            let results = self
                .results
                .as_ref()
                .ok_or_else(|| "No scan results.".to_string())?;
            if index >= results.count() {
                return Err(format!(
                    "Row {} is outside the 1..{} range.",
                    index + 1,
                    results.count()
                ));
            }
            let stype = results.stype;
            let data = parse_value(stype, value_text)?;
            (stype, results.addresses[index], data)
        };
        {
            let memory = lock(&self.memory);
            if !memory.write(address, &data) {
                return Err(format!(
                    "Write failed at 0x{address:X}. The page may be protected or gone."
                ));
            }
        }
        let text = format_value(stype, &data, 0);
        let entry = self.upsert(address as u64, stype, text, "");
        self.save_table();
        self.update_freeze_locked();
        Ok(entry)
    }

    pub fn save_result(&mut self, index: usize, label: &str) -> Result<SavedEntry, String> {
        if !self.attached() {
            return Err("Not attached to a process.".to_string());
        }
        let (stype, address, text) = {
            let results = self
                .results
                .as_ref()
                .ok_or_else(|| "No scan results.".to_string())?;
            if index >= results.count() {
                return Err(format!(
                    "Row {} is outside the 1..{} range.",
                    index + 1,
                    results.count()
                ));
            }
            let record = results.record_at(index);
            let text = format_value(results.stype, record, 0);
            (results.stype, results.addresses[index], text)
        };
        let entry = self.upsert(address as u64, stype, text, label);
        self.save_table();
        self.update_freeze_locked();
        Ok(entry)
    }

    fn upsert(&mut self, address: u64, stype: ScanType, text: String, label: &str) -> SavedEntry {
        for entry in &mut self.saved {
            if entry.address == address {
                entry.stype = stype.name().to_string();
                entry.value = text;
                if !label.is_empty() {
                    entry.label = label.to_string();
                }
                return entry.clone();
            }
        }
        let entry = SavedEntry::new(address, stype, text, label.to_string());
        self.saved.push(entry.clone());
        entry
    }

    // -- saved table -------------------------------------------------------

    pub fn get_saved(&self, index: usize) -> Result<&SavedEntry, String> {
        self.saved.get(index).ok_or_else(|| {
            format!(
                "Saved row {} is outside 1..{}.",
                index + 1,
                self.saved.len()
            )
        })
    }

    pub fn write_saved(&mut self, index: usize, value_text: &str) -> Result<SavedEntry, String> {
        if !self.attached() {
            return Err("Not attached to a process.".to_string());
        }
        let (address, stype, data) = {
            let entry = self.get_saved(index)?.clone();
            let stype = entry.scan_type()?;
            let data = parse_value(stype, value_text)?;
            (entry.address, stype, data)
        };
        {
            let memory = lock(&self.memory);
            if !memory.write(address as usize, &data) {
                return Err(format!("Write failed at 0x{address:X}."));
            }
        }
        let text = format_value(stype, &data, 0);
        if let Some(entry) = self.saved.get_mut(index) {
            entry.value = text;
        }
        self.save_table();
        self.update_freeze_locked();
        Ok(self.saved[index].clone())
    }

    pub fn toggle_freeze(
        &mut self,
        index: usize,
        frozen: Option<bool>,
    ) -> Result<SavedEntry, String> {
        let len = self.saved.len();
        let entry = self
            .saved
            .get_mut(index)
            .ok_or_else(|| format!("Saved row {} is outside 1..{}.", index + 1, len))?;
        entry.frozen = match frozen {
            Some(value) => value,
            None => !entry.frozen,
        };
        let result = entry.clone();
        self.save_table();
        self.update_freeze_locked();
        Ok(result)
    }

    pub fn remove_saved(&mut self, index: usize) -> Result<SavedEntry, String> {
        if index >= self.saved.len() {
            return Err(format!(
                "Saved row {} is outside 1..{}.",
                index + 1,
                self.saved.len()
            ));
        }
        let entry = self.saved.remove(index);
        self.save_table();
        self.update_freeze_locked();
        Ok(entry)
    }

    pub fn clear_saved(&mut self) {
        self.saved.clear();
        self.save_table();
        self.update_freeze_locked();
    }

    pub fn live_value(&self, entry: &SavedEntry) -> String {
        let memory = lock(&self.memory);
        if !memory.is_attached() {
            return entry.value.clone();
        }
        match entry.scan_type() {
            Ok(stype) => match memory.read(entry.address as usize, stype.size()) {
                Some(data) if data.len() >= stype.size() => format_value(stype, &data, 0),
                _ => "(gone)".to_string(),
            },
            Err(_) => entry.value.clone(),
        }
    }

    // -- inspection --------------------------------------------------------

    pub fn nearby(
        &self,
        address: usize,
        stype: Option<ScanType>,
        slots: usize,
    ) -> Result<Vec<NearbyRow>, String> {
        if !self.attached() {
            return Err("Not attached to a process.".to_string());
        }
        let chosen = stype.unwrap_or(self.stype);
        let size = chosen.size();
        let slots = slots.min(4096);
        let start = address.saturating_sub(slots * size);
        let length = (2 * slots + 1) * size;
        let raw = lock(&self.memory).read(start, length).unwrap_or_default();
        let mut rows = Vec::new();
        let mut offset = 0usize;
        while offset + size <= raw.len() {
            let raw_bytes = &raw[offset..offset + size];
            let hex: Vec<String> = raw_bytes.iter().map(|b| format!("{b:02X}")).collect();
            rows.push(NearbyRow {
                address: start + offset,
                offset: offset as i64 - (slots * size) as i64,
                value: format_value(chosen, &raw, offset),
                raw_hex: hex.join(" "),
            });
            offset += size;
        }
        Ok(rows)
    }

    pub fn hexdump(
        &self,
        address: usize,
        rows: usize,
        row_size: usize,
    ) -> Result<Vec<String>, String> {
        if !self.attached() {
            return Err("Not attached to a process.".to_string());
        }
        let rows = rows.clamp(1, 4096);
        let row_size = row_size.clamp(1, 64);
        let raw = lock(&self.memory)
            .read(address, rows * row_size)
            .unwrap_or_default();
        let mut lines = Vec::new();
        let mut index = 0usize;
        while index < raw.len() {
            let chunk = &raw[index..(index + row_size).min(raw.len())];
            let hex: Vec<String> = chunk.iter().map(|b| format!("{b:02X}")).collect();
            let ascii: String = chunk
                .iter()
                .map(|&b| {
                    if (32..127).contains(&b) {
                        b as char
                    } else {
                        '.'
                    }
                })
                .collect();
            lines.push(format!(
                "0x{:016X}  {:width$}  |{}|",
                address + index,
                hex.join(" "),
                ascii,
                width = row_size * 3 - 1
            ));
            index += row_size;
        }
        Ok(lines)
    }

    pub fn memory_region_count(&self) -> Result<usize, String> {
        let memory = lock(&self.memory);
        Ok(memory.enumerate_regions(false)?.len())
    }
}

impl Drop for Session {
    fn drop(&mut self) {
        self.freeze_stop.store(true, Ordering::Relaxed);
        if let Some(handle) = self.freezer.take() {
            let _ = handle.join();
        }
        self.save_table();
    }
}
