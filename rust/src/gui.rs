//! egui front end (optional feature `gui`).

use std::path::PathBuf;
use std::sync::mpsc::{self, Receiver, TryRecvError};
use std::sync::{Arc, Mutex, MutexGuard};
use std::thread;
use std::time::Instant;

use eframe::egui;

use crate::ai::DeepSeekClient;
use crate::config::load_config;
use crate::planner::{FilterDecision, Planner, ScanPlan};
use crate::process::{list_processes, ProcessInfo};
use crate::scanner::{format_record, ScanFilter, ScanResults, ScanType};
use crate::session::{NearbyRow, Session};

const SCAN_TYPES: [ScanType; 6] = [
    ScanType::Byte,
    ScanType::Int16,
    ScanType::Int32,
    ScanType::Int64,
    ScanType::Float,
    ScanType::Double,
];
const SCAN_FILTERS: [ScanFilter; 5] = [
    ScanFilter::Exact,
    ScanFilter::Increased,
    ScanFilter::Decreased,
    ScanFilter::Changed,
    ScanFilter::Unchanged,
];
const MAX_ROWS_SHOWN: usize = 1000;

enum WorkerMsg {
    Scan(Result<ScanResults, String>, f64),
    AiScan(Result<(ScanPlan, ScanResults, usize), String>),
    AiNext(Result<(FilterDecision, ScanResults), String>),
}

struct ResultRow {
    address: usize,
    value: String,
}

struct SavedRow {
    address: u64,
    stype: String,
    value: String,
    frozen: bool,
    label: String,
}

#[derive(Clone, Copy)]
enum WriteTarget {
    Result(usize),
    Saved(usize),
}

struct WriteDialog {
    target: WriteTarget,
    text: String,
}

struct NearbyWindow {
    address: usize,
    rows: Vec<NearbyRow>,
}

struct HexWindow {
    address: usize,
    text: String,
}

pub struct GuiApp {
    session: Arc<Mutex<Session>>,
    config_path: Option<PathBuf>,
    processes: Vec<ProcessInfo>,
    process_labels: Vec<String>,
    selected_process: usize,
    status: String,
    attached_label: String,
    attached: bool,
    ai_text: String,
    plan_text: String,
    value_text: String,
    stype_index: usize,
    filter_index: usize,
    aligned: bool,
    mapped: bool,
    found_text: String,
    scanning: bool,
    rx: Option<Receiver<WorkerMsg>>,
    results: Vec<ResultRow>,
    total_hits: usize,
    truncated: bool,
    selected_result: Option<usize>,
    saved: Vec<SavedRow>,
    selected_saved: Option<usize>,
    write_dialog: Option<WriteDialog>,
    error: Option<String>,
    nearby: Option<NearbyWindow>,
    hex: Option<HexWindow>,
}

fn lock_session(session: &Arc<Mutex<Session>>) -> MutexGuard<'_, Session> {
    session
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
}

fn setup_context(ctx: &egui::Context) {
    // Prefer a font with CJK glyphs for process window titles when present.
    let mut fonts = egui::FontDefinitions::default();
    for path in [
        "C:\\Windows\\Fonts\\msyh.ttc",
        "C:\\Windows\\Fonts\\simsun.ttc",
        "C:\\Windows\\Fonts\\segoeui.ttf",
    ] {
        if let Ok(bytes) = std::fs::read(path) {
            fonts.font_data.insert(
                "system_font".to_string(),
                Arc::new(egui::FontData::from_owned(bytes)),
            );
            for family in [egui::FontFamily::Proportional, egui::FontFamily::Monospace] {
                fonts
                    .families
                    .entry(family)
                    .or_default()
                    .push("system_font".to_string());
            }
            break;
        }
    }
    ctx.set_fonts(fonts);
}

pub fn run(config_path: Option<PathBuf>, auto_process: Option<String>) -> Result<i32, String> {
    let options = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default()
            .with_inner_size([1060.0, 860.0])
            .with_min_inner_size([860.0, 620.0]),
        ..Default::default()
    };
    let config_for_app = config_path.clone();
    let result = eframe::run_native(
        "Game Master - Rust memory scanner with AI scan",
        options,
        Box::new(move |cc| {
            setup_context(&cc.egui_ctx);
            cc.egui_ctx.set_visuals(egui::Visuals::light());
            Ok(Box::new(GuiApp::new(config_for_app, auto_process)))
        }),
    );
    result.map(|_| 0).map_err(|e| format!("GUI error: {e}"))
}

impl GuiApp {
    fn new(config_path: Option<PathBuf>, auto_process: Option<String>) -> Self {
        let session = Arc::new(Mutex::new(Session::open(None)));
        let (processes, process_labels, status) = match list_processes(false) {
            Ok(list) => {
                let labels: Vec<String> = list.iter().map(|p| p.label()).collect();
                let text = format!("{} processes. Pick one and Attach.", list.len());
                (list, labels, text)
            }
            Err(e) => (
                Vec::new(),
                Vec::new(),
                format!("Could not list processes: {e}"),
            ),
        };
        let mut app = GuiApp {
            session,
            config_path,
            processes,
            process_labels,
            selected_process: 0,
            status,
            attached_label: "Not attached.".to_string(),
            attached: false,
            ai_text: String::new(),
            plan_text: "AI plans and reasoning appear here. Configure DeepSeek with\n  gamemaster config init".to_string(),
            value_text: String::new(),
            stype_index: 2,
            filter_index: 0,
            aligned: true,
            mapped: false,
            found_text: "Found: 0".to_string(),
            scanning: false,
            rx: None,
            results: Vec::new(),
            total_hits: 0,
            truncated: false,
            selected_result: None,
            saved: Vec::new(),
            selected_saved: None,
            write_dialog: None,
            error: None,
            nearby: None,
            hex: None,
        };
        if let Some(query) = auto_process {
            match crate::session::resolve_process(&query) {
                Ok(info) => match app.processes.iter().position(|p| p.pid == info.pid) {
                    Some(index) => {
                        app.selected_process = index;
                        app.attach();
                    }
                    None => {
                        app.error = Some(format!(
                            "{} is not in the windowed process list; Refresh and pick it.",
                            info.name
                        ));
                    }
                },
                Err(e) => app.error = Some(e),
            }
        }
        app
    }

    fn refresh_processes(&mut self) {
        match list_processes(false) {
            Ok(list) => {
                self.process_labels = list.iter().map(|p| p.label()).collect();
                self.status = format!("{} processes. Pick one and Attach.", list.len());
                self.processes = list;
                if self.selected_process >= self.processes.len() {
                    self.selected_process = 0;
                }
            }
            Err(e) => self.status = format!("Could not list processes: {e}"),
        }
    }

    fn attach(&mut self) {
        if self.selected_process >= self.processes.len() {
            return;
        }
        let info = self.processes[self.selected_process].clone();
        let result = {
            let mut session = lock_session(&self.session);
            session.attach(info.pid)
        };
        match result {
            Ok(attached) => {
                let bits = {
                    let session = lock_session(&self.session);
                    let memory = session
                        .memory
                        .lock()
                        .unwrap_or_else(|poisoned| poisoned.into_inner());
                    if memory.is_32bit {
                        32
                    } else {
                        64
                    }
                };
                self.attached = true;
                self.attached_label = format!(
                    "Attached to {} (pid {}), {}-bit.",
                    attached.name, attached.pid, bits
                );
                self.status = self.attached_label.clone();
                self.results.clear();
                self.total_hits = 0;
                self.found_text = "Found: 0".to_string();
                self.selected_result = None;
                self.refresh_saved();
            }
            Err(e) => self.error = Some(e),
        }
    }

    fn refresh_saved(&mut self) {
        if self.scanning {
            return;
        }
        let session = lock_session(&self.session);
        self.saved = session
            .saved
            .iter()
            .map(|entry| SavedRow {
                address: entry.address,
                stype: entry.stype.clone(),
                value: session.live_value(entry),
                frozen: entry.frozen,
                label: entry.label.clone(),
            })
            .collect();
        if self
            .selected_saved
            .map(|i| i >= self.saved.len())
            .unwrap_or(false)
        {
            self.selected_saved = None;
        }
    }

    fn apply_results(&mut self, results: &ScanResults) {
        self.total_hits = results.count();
        self.truncated = results.truncated;
        self.results = (0..results.count().min(MAX_ROWS_SHOWN))
            .map(|i| ResultRow {
                address: results.addresses[i],
                value: format_record(results.stype, results.record_at(i), results.array_length),
            })
            .collect();
        self.selected_result = None;
        let capped = if results.truncated { " [capped]" } else { "" };
        self.found_text = format!("Found: {}{capped}", results.count());
    }

    fn planner_error(&mut self) -> Option<DeepSeekClient> {
        let config = match load_config(self.config_path.as_deref()) {
            Ok(c) => c,
            Err(e) => {
                self.error = Some(e);
                return None;
            }
        };
        match DeepSeekClient::from_settings(&config.deepseek) {
            Ok(client) => Some(client),
            Err(e) => {
                self.error = Some(e);
                None
            }
        }
    }

    fn process_name(&self) -> String {
        let session = lock_session(&self.session);
        let memory = session
            .memory
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        memory.process_name.clone()
    }

    fn start_first_scan(&mut self) {
        if self.scanning || !self.attached {
            return;
        }
        let value = self.value_text.trim().to_string();
        if value.is_empty() {
            self.error = Some("Enter the value you can see in-game.".to_string());
            return;
        }
        let stype = SCAN_TYPES[self.stype_index];
        let aligned = self.aligned;
        let mapped = self.mapped;
        let session = self.session.clone();
        let (tx, rx) = mpsc::channel();
        self.rx = Some(rx);
        self.scanning = true;
        self.found_text = "First scan: working...".to_string();
        self.status = "First scan running...".to_string();
        thread::spawn(move || {
            let started = Instant::now();
            let result = {
                let mut guard = lock_session(&session);
                guard.first_scan(&value, Some(stype), aligned, mapped, None)
            };
            let _ = tx.send(WorkerMsg::Scan(result, started.elapsed().as_secs_f64()));
        });
    }

    fn start_next_scan(&mut self) {
        if self.scanning || !self.attached || self.total_hits == 0 {
            return;
        }
        let filter = SCAN_FILTERS[self.filter_index];
        let value = self.value_text.trim().to_string();
        if filter == ScanFilter::Exact && value.is_empty() {
            self.error = Some("Exact filtering needs the new value.".to_string());
            return;
        }
        let value_opt = if value.is_empty() { None } else { Some(value) };
        let session = self.session.clone();
        let (tx, rx) = mpsc::channel();
        self.rx = Some(rx);
        self.scanning = true;
        self.found_text = format!("Next scan ({}): working...", filter.name());
        self.status = "Next scan running...".to_string();
        thread::spawn(move || {
            let started = Instant::now();
            let result = {
                let mut guard = lock_session(&session);
                guard.next_scan(filter, value_opt.as_deref(), None)
            };
            let _ = tx.send(WorkerMsg::Scan(result, started.elapsed().as_secs_f64()));
        });
    }

    fn start_ai_scan(&mut self) {
        if self.scanning || !self.attached {
            return;
        }
        let description = self.ai_text.trim().to_string();
        if description.is_empty() {
            self.error = Some("Describe the values you can see in the game first.".to_string());
            return;
        }
        let Some(client) = self.planner_error() else {
            return;
        };
        let process_name = self.process_name();
        let session = self.session.clone();
        let (tx, rx) = mpsc::channel();
        self.rx = Some(rx);
        self.scanning = true;
        self.plan_text = "Asking DeepSeek for a scan plan...".to_string();
        self.status = "AI scan running...".to_string();
        thread::spawn(move || {
            let planner = Planner::new(&client);
            let plan = match planner.plan_scan(&description, Some(&process_name)) {
                Ok(p) => p,
                Err(e) => {
                    let _ = tx.send(WorkerMsg::AiScan(Err(e.to_string())));
                    return;
                }
            };
            let mut guard = lock_session(&session);
            let mut last: Option<ScanResults> = None;
            let mut used = 0usize;
            for (index, attempt) in plan.attempts.iter().enumerate() {
                let result = guard.first_scan(
                    &attempt.values.join(","),
                    Some(attempt.stype),
                    true,
                    false,
                    None,
                );
                match result {
                    Ok(results) => {
                        let empty = results.count() == 0;
                        last = Some(results);
                        used = index + 1;
                        if !empty {
                            break;
                        }
                    }
                    Err(e) => {
                        let _ = tx.send(WorkerMsg::AiScan(Err(e)));
                        return;
                    }
                }
            }
            match last {
                Some(results) => {
                    let _ = tx.send(WorkerMsg::AiScan(Ok((plan, results, used))));
                }
                None => {
                    let _ = tx.send(WorkerMsg::AiScan(Err(
                        "The AI plan had no attempts.".to_string()
                    )));
                }
            }
        });
    }

    fn start_ai_next(&mut self) {
        if self.scanning || self.total_hits == 0 {
            return;
        }
        let description = self.ai_text.trim().to_string();
        if description.is_empty() {
            self.error = Some("Describe how the value changed first.".to_string());
            return;
        }
        let Some(client) = self.planner_error() else {
            return;
        };
        let session = self.session.clone();
        let (tx, rx) = mpsc::channel();
        self.rx = Some(rx);
        self.scanning = true;
        self.status = "AI next running...".to_string();
        thread::spawn(move || {
            let (stype, count, array_length) = {
                let guard = lock_session(&session);
                match guard.results.as_ref() {
                    Some(r) => (r.stype, r.count(), r.array_length),
                    None => {
                        let _ = tx.send(WorkerMsg::AiNext(Err("Run a scan first.".to_string())));
                        return;
                    }
                }
            };
            let planner = Planner::new(&client);
            let decision = match planner.plan_next(&description, stype, count, array_length) {
                Ok(d) => d,
                Err(e) => {
                    let _ = tx.send(WorkerMsg::AiNext(Err(e.to_string())));
                    return;
                }
            };
            let value = decision.values.as_ref().map(|v| v.join(","));
            let result = {
                let mut guard = lock_session(&session);
                guard.next_scan(decision.filter, value.as_deref(), None)
            };
            match result {
                Ok(results) => {
                    let _ = tx.send(WorkerMsg::AiNext(Ok((decision, results))));
                }
                Err(e) => {
                    let _ = tx.send(WorkerMsg::AiNext(Err(e)));
                }
            }
        });
    }

    fn poll_worker(&mut self) {
        let message = match &self.rx {
            None => return,
            Some(rx) => rx.try_recv(),
        };
        match message {
            Err(TryRecvError::Empty) => {}
            Err(TryRecvError::Disconnected) => {
                self.rx = None;
                self.scanning = false;
            }
            Ok(WorkerMsg::Scan(result, elapsed)) => {
                self.rx = None;
                self.scanning = false;
                match result {
                    Ok(results) => {
                        self.apply_results(&results);
                        self.status = format!(
                            "Scan finished in {:.2}s: {} candidate(s).",
                            elapsed,
                            results.count()
                        );
                    }
                    Err(e) => {
                        self.found_text = "Found: 0".to_string();
                        self.status = format!("Scan failed: {e}");
                        self.error = Some(e);
                    }
                }
            }
            Ok(WorkerMsg::AiScan(result)) => {
                self.rx = None;
                self.scanning = false;
                match result {
                    Ok((plan, results, used)) => {
                        self.plan_text = plan.describe();
                        self.apply_results(&results);
                        if let Some(attempt) = plan.attempts.get(used.saturating_sub(1)) {
                            self.status = format!(
                                "AI scan ran attempt {} of {}: {}",
                                used,
                                plan.attempts.len(),
                                attempt.describe()
                            );
                        } else {
                            self.status = "AI scan finished.".to_string();
                        }
                    }
                    Err(e) => {
                        self.plan_text = format!("AI scan failed: {e}");
                        self.status = format!("AI scan failed: {e}");
                        self.error = Some(e);
                    }
                }
            }
            Ok(WorkerMsg::AiNext(result)) => {
                self.rx = None;
                self.scanning = false;
                match result {
                    Ok((decision, results)) => {
                        self.plan_text = format!("AI filter: {}", decision.describe());
                        self.apply_results(&results);
                        self.status = format!("AI filter: {}", decision.describe());
                    }
                    Err(e) => {
                        self.status = format!("AI next failed: {e}");
                        self.error = Some(e);
                    }
                }
            }
        }
    }

    // -- actions on results / saved ---------------------------------------

    fn open_write_dialog(&mut self, target: WriteTarget) {
        let text = match &target {
            WriteTarget::Result(index) => self
                .results
                .get(*index)
                .map(|r| r.value.clone())
                .unwrap_or_default(),
            WriteTarget::Saved(index) => self
                .saved
                .get(*index)
                .map(|r| r.value.clone())
                .unwrap_or_default(),
        };
        self.write_dialog = Some(WriteDialog { target, text });
    }

    fn apply_write(&mut self, target: WriteTarget, text: &str) {
        if self.scanning {
            return;
        }
        let result = {
            let mut session = lock_session(&self.session);
            match target {
                WriteTarget::Result(index) => session
                    .write_result(index, text)
                    .map(|e| format!("Wrote 0x{:X} = {} (bookmarked).", e.address, e.value)),
                WriteTarget::Saved(index) => session
                    .write_saved(index, text)
                    .map(|e| format!("Wrote 0x{:X} = {}.", e.address, e.value)),
            }
        };
        match result {
            Ok(message) => {
                self.status = message;
                self.refresh_saved();
                // Refresh the written result row value.
                if let WriteTarget::Result(index) = target {
                    if let Some(result) = lock_session(&self.session).results.as_ref() {
                        if let Some(row) = self.results.get_mut(index) {
                            row.value = format_record(
                                result.stype,
                                result.record_at(index),
                                result.array_length,
                            );
                        }
                    }
                }
            }
            Err(e) => self.error = Some(e),
        }
    }

    fn save_selected_result(&mut self) {
        if self.scanning {
            return;
        }
        let Some(index) = self.selected_result else {
            return;
        };
        let result = {
            let mut session = lock_session(&self.session);
            session.save_result(index, "")
        };
        match result {
            Ok(entry) => {
                self.status = format!("Bookmarked 0x{:X} = {}.", entry.address, entry.value);
                self.refresh_saved();
            }
            Err(e) => self.error = Some(e),
        }
    }

    fn open_nearby_for_selected(&mut self) {
        if self.scanning {
            return;
        }
        let address = if let Some(index) = self.selected_result {
            self.results.get(index).map(|r| r.address)
        } else {
            None
        }
        .or_else(|| {
            self.selected_saved
                .and_then(|index| self.saved.get(index).map(|r| r.address as usize))
        });
        let Some(address) = address else {
            self.error = Some("Select a result or a saved address first.".to_string());
            return;
        };
        let rows = {
            let session = lock_session(&self.session);
            session.nearby(address, None, 8)
        };
        match rows {
            Ok(rows) => self.nearby = Some(NearbyWindow { address, rows }),
            Err(e) => self.error = Some(e),
        }
    }

    fn open_hex_for_selected(&mut self) {
        if self.scanning {
            return;
        }
        let address = if let Some(index) = self.selected_result {
            self.results.get(index).map(|r| r.address)
        } else {
            None
        }
        .or_else(|| {
            self.selected_saved
                .and_then(|index| self.saved.get(index).map(|r| r.address as usize))
        });
        let Some(address) = address else {
            self.error = Some("Select a result or a saved address first.".to_string());
            return;
        };
        let lines = {
            let session = lock_session(&self.session);
            session.hexdump(address, 8, 16)
        };
        match lines {
            Ok(lines) => {
                self.hex = Some(HexWindow {
                    address,
                    text: lines.join("\n"),
                });
            }
            Err(e) => self.error = Some(e),
        }
    }

    // -- UI ----------------------------------------------------------------

    fn draw(&mut self, ui: &mut egui::Ui) {
        egui::ScrollArea::vertical()
            .auto_shrink([false, false])
            .show(ui, |ui| {
                self.draw_target(ui);
                ui.add_space(6.0);
                ui.separator();
                self.draw_ai(ui);
                ui.add_space(6.0);
                ui.separator();
                self.draw_scan(ui);
                ui.add_space(6.0);
                ui.separator();
                self.draw_results(ui);
                ui.add_space(6.0);
                ui.separator();
                self.draw_saved(ui);
            });
    }

    fn draw_target(&mut self, ui: &mut egui::Ui) {
        ui.heading("Target process");
        ui.horizontal(|ui| {
            let selected_text = self
                .process_labels
                .get(self.selected_process)
                .cloned()
                .unwrap_or_else(|| "(no processes)".to_string());
            egui::ComboBox::from_id_salt("process_combo")
                .width(760.0)
                .selected_text(selected_text)
                .show_ui(ui, |ui| {
                    for (index, label) in self.process_labels.iter().enumerate() {
                        ui.selectable_value(&mut self.selected_process, index, label);
                    }
                });
            if ui
                .add_enabled(!self.scanning, egui::Button::new("Refresh"))
                .clicked()
            {
                self.refresh_processes();
            }
            if ui
                .add_enabled(
                    !self.scanning && !self.processes.is_empty(),
                    egui::Button::new("Attach"),
                )
                .clicked()
            {
                self.attach();
            }
        });
        ui.label(egui::RichText::new(&self.attached_label).weak());
    }

    fn draw_ai(&mut self, ui: &mut egui::Ui) {
        ui.heading("AI scan (DeepSeek)");
        ui.label(
            "Describe what you see in the game, e.g. \"gold 4200, ammo 30 out of 120, health 75/100\"",
        );
        ui.add(
            egui::TextEdit::multiline(&mut self.ai_text)
                .desired_rows(3)
                .desired_width(f32::INFINITY)
                .hint_text("gold 4200, ammo 30/120, health 75/100"),
        );
        ui.horizontal(|ui| {
            if ui
                .add_enabled(
                    !self.scanning && self.attached,
                    egui::Button::new("AI Scan"),
                )
                .clicked()
            {
                self.start_ai_scan();
            }
            if ui
                .add_enabled(
                    !self.scanning && self.total_hits > 0,
                    egui::Button::new("AI Next"),
                )
                .clicked()
            {
                self.start_ai_next();
            }
        });
        egui::ScrollArea::vertical()
            .id_salt("plan_scroll")
            .max_height(96.0)
            .auto_shrink([false, false])
            .show(ui, |ui| {
                ui.monospace(&self.plan_text);
            });
    }

    fn draw_scan(&mut self, ui: &mut egui::Ui) {
        ui.heading("Scan");
        ui.horizontal_wrapped(|ui| {
            ui.label("Value:");
            ui.add(
                egui::TextEdit::singleline(&mut self.value_text)
                    .desired_width(210.0)
                    .hint_text("1000 or 10,20,30"),
            );
            ui.label("Type:");
            egui::ComboBox::from_id_salt("type_combo")
                .width(90.0)
                .selected_text(SCAN_TYPES[self.stype_index].name())
                .show_ui(ui, |ui| {
                    for (index, stype) in SCAN_TYPES.iter().enumerate() {
                        ui.selectable_value(&mut self.stype_index, index, stype.name());
                    }
                });
            ui.label("Filter:");
            egui::ComboBox::from_id_salt("filter_combo")
                .width(110.0)
                .selected_text(SCAN_FILTERS[self.filter_index].name())
                .show_ui(ui, |ui| {
                    for (index, filter) in SCAN_FILTERS.iter().enumerate() {
                        ui.selectable_value(&mut self.filter_index, index, filter.name());
                    }
                });
            if ui
                .add_enabled(
                    !self.scanning && self.attached,
                    egui::Button::new("First Scan"),
                )
                .clicked()
            {
                self.start_first_scan();
            }
            if ui
                .add_enabled(
                    !self.scanning && self.total_hits > 0,
                    egui::Button::new("Next Scan"),
                )
                .clicked()
            {
                self.start_next_scan();
            }
            if ui
                .add_enabled(
                    self.total_hits > 0 && !self.scanning,
                    egui::Button::new("New"),
                )
                .clicked()
            {
                lock_session(&self.session).reset_scan();
                self.results.clear();
                self.total_hits = 0;
                self.found_text = "Found: 0".to_string();
                self.selected_result = None;
                self.status = "Scan results cleared. Saved addresses are untouched.".to_string();
            }
        });
        ui.horizontal(|ui| {
            ui.checkbox(&mut self.aligned, "Fast scan (4-byte aligned)");
            ui.checkbox(&mut self.mapped, "Include mapped memory");
            ui.label(&self.found_text);
        });
    }

    fn draw_results(&mut self, ui: &mut egui::Ui) {
        ui.heading("Scan results");
        if self.results.is_empty() {
            ui.label(egui::RichText::new("No results yet.").weak());
            return;
        }
        ui.horizontal(|ui| {
            if ui
                .add_enabled(
                    self.selected_result.is_some() && !self.scanning,
                    egui::Button::new("Write"),
                )
                .clicked()
            {
                if let Some(index) = self.selected_result {
                    self.open_write_dialog(WriteTarget::Result(index));
                }
            }
            if ui
                .add_enabled(
                    self.selected_result.is_some() && !self.scanning,
                    egui::Button::new("Save bookmark"),
                )
                .clicked()
            {
                self.save_selected_result();
            }
            if ui
                .add_enabled(!self.scanning, egui::Button::new("Nearby"))
                .clicked()
            {
                self.open_nearby_for_selected();
            }
            if ui
                .add_enabled(!self.scanning, egui::Button::new("Hex"))
                .clicked()
            {
                self.open_hex_for_selected();
            }
        });
        egui::ScrollArea::vertical()
            .id_salt("results_scroll")
            .max_height(230.0)
            .auto_shrink([false, false])
            .show(ui, |ui| {
                egui::Grid::new("results_grid")
                    .num_columns(3)
                    .striped(true)
                    .spacing([12.0, 2.0])
                    .show(ui, |ui| {
                        ui.strong("#");
                        ui.strong("Address");
                        ui.strong("Value");
                        ui.end_row();
                        let mut clicked: Option<usize> = None;
                        for (index, row) in self.results.iter().enumerate() {
                            if ui
                                .selectable_label(
                                    self.selected_result == Some(index),
                                    format!("{}", index + 1),
                                )
                                .clicked()
                            {
                                clicked = Some(index);
                            }
                            ui.monospace(format!("0x{:016X}", row.address));
                            ui.monospace(&row.value);
                            ui.end_row();
                        }
                        if let Some(index) = clicked {
                            self.selected_result = Some(index);
                        }
                        if self.total_hits > self.results.len() {
                            ui.label(format!(
                                "... {} more not shown",
                                self.total_hits - self.results.len()
                            ));
                            ui.end_row();
                        }
                    });
            });
    }

    fn draw_saved(&mut self, ui: &mut egui::Ui) {
        ui.heading("Saved addresses");
        if self.saved.is_empty() {
            ui.label(egui::RichText::new("No saved addresses for this process yet.").weak());
            return;
        }
        let mut freeze_toggle: Option<(usize, bool)> = None;
        let mut select: Option<usize> = None;
        egui::ScrollArea::vertical()
            .id_salt("saved_scroll")
            .max_height(170.0)
            .auto_shrink([false, false])
            .show(ui, |ui| {
                egui::Grid::new("saved_grid")
                    .num_columns(5)
                    .striped(true)
                    .spacing([12.0, 2.0])
                    .show(ui, |ui| {
                        ui.strong("Freeze");
                        ui.strong("Address");
                        ui.strong("Type");
                        ui.strong("Value");
                        ui.strong("Label");
                        ui.end_row();
                        for (index, row) in self.saved.iter().enumerate() {
                            let mut frozen = row.frozen;
                            if ui
                                .add_enabled(!self.scanning, egui::Checkbox::new(&mut frozen, ""))
                                .changed()
                            {
                                freeze_toggle = Some((index, frozen));
                            }
                            if ui
                                .selectable_label(
                                    self.selected_saved == Some(index),
                                    format!("0x{:016X}", row.address),
                                )
                                .clicked()
                            {
                                select = Some(index);
                            }
                            ui.monospace(&row.stype);
                            ui.monospace(&row.value);
                            ui.label(&row.label);
                            ui.end_row();
                        }
                    });
            });
        if let Some(index) = select {
            self.selected_saved = Some(index);
        }
        if let Some((index, frozen)) = freeze_toggle {
            let result = {
                let mut session = lock_session(&self.session);
                session.toggle_freeze(index, Some(frozen))
            };
            match result {
                Ok(entry) => {
                    if let Some(row) = self.saved.get_mut(index) {
                        row.frozen = entry.frozen;
                    }
                    self.status = format!(
                        "0x{:X} freeze: {}",
                        entry.address,
                        if entry.frozen { "on" } else { "off" }
                    );
                }
                Err(e) => self.error = Some(e),
            }
        }
        ui.horizontal(|ui| {
            if ui
                .add_enabled(
                    self.selected_saved.is_some() && !self.scanning,
                    egui::Button::new("Write"),
                )
                .clicked()
            {
                if let Some(index) = self.selected_saved {
                    self.open_write_dialog(WriteTarget::Saved(index));
                }
            }
            if ui
                .add_enabled(
                    self.selected_saved.is_some() && !self.scanning,
                    egui::Button::new("Remove"),
                )
                .clicked()
            {
                if let Some(index) = self.selected_saved {
                    let result = {
                        let mut session = lock_session(&self.session);
                        session.remove_saved(index)
                    };
                    match result {
                        Ok(entry) => {
                            self.status = format!("Removed 0x{:X}.", entry.address);
                            self.selected_saved = None;
                            self.refresh_saved();
                        }
                        Err(e) => self.error = Some(e),
                    }
                }
            }
            if ui
                .add_enabled(!self.scanning, egui::Button::new("Clear all"))
                .clicked()
            {
                lock_session(&self.session).clear_saved();
                self.selected_saved = None;
                self.refresh_saved();
                self.status = "Saved addresses cleared.".to_string();
            }
            if ui
                .add_enabled(!self.scanning, egui::Button::new("Nearby"))
                .clicked()
            {
                self.open_nearby_for_selected();
            }
            if ui
                .add_enabled(!self.scanning, egui::Button::new("Hex"))
                .clicked()
            {
                self.open_hex_for_selected();
            }
        });
    }

    fn draw_windows(&mut self, ctx: &egui::Context) {
        if let Some(mut dialog) = self.write_dialog.take() {
            let mut open = true;
            let mut confirmed = false;
            let mut cancelled = false;
            egui::Window::new("Write value")
                .collapsible(false)
                .resizable(false)
                .show(ctx, |ui| {
                    ui.label("New value:");
                    let response =
                        ui.add(egui::TextEdit::singleline(&mut dialog.text).desired_width(220.0));
                    response.request_focus();
                    ui.horizontal(|ui| {
                        if ui.button("OK").clicked() {
                            confirmed = true;
                            open = false;
                        }
                        if ui.button("Cancel").clicked() {
                            cancelled = true;
                            open = false;
                        }
                    });
                });
            if confirmed {
                self.apply_write(dialog.target, &dialog.text);
            }
            if open && !cancelled && !confirmed {
                self.write_dialog = Some(dialog);
            }
        }

        if let Some(window) = self.nearby.take() {
            let mut open = true;
            egui::Window::new(format!("Nearby values around 0x{:X}", window.address))
                .open(&mut open)
                .default_width(560.0)
                .show(ctx, |ui| {
                    egui::ScrollArea::vertical()
                        .max_height(400.0)
                        .show(ui, |ui| {
                            egui::Grid::new("nearby_grid")
                                .num_columns(4)
                                .striped(true)
                                .spacing([12.0, 2.0])
                                .show(ui, |ui| {
                                    ui.strong("Offset");
                                    ui.strong("Address");
                                    ui.strong("Value");
                                    ui.strong("Hex");
                                    ui.end_row();
                                    for row in &window.rows {
                                        ui.monospace(format!("{:+}", row.offset));
                                        ui.monospace(format!("0x{:016X}", row.address));
                                        ui.monospace(&row.value);
                                        ui.monospace(&row.raw_hex);
                                        ui.end_row();
                                    }
                                });
                        });
                });
            if open {
                self.nearby = Some(window);
            }
        }

        if let Some(window) = self.hex.take() {
            let mut open = true;
            egui::Window::new(format!("Hex dump at 0x{:X}", window.address))
                .open(&mut open)
                .default_width(620.0)
                .show(ctx, |ui| {
                    egui::ScrollArea::vertical()
                        .max_height(400.0)
                        .show(ui, |ui| {
                            ui.monospace(&window.text);
                        });
                });
            if open {
                self.hex = Some(window);
            }
        }

        if let Some(message) = self.error.take() {
            let mut open = true;
            egui::Window::new("Notice")
                .collapsible(false)
                .resizable(false)
                .show(ctx, |ui| {
                    ui.label(&message);
                    if ui.button("OK").clicked() {
                        open = false;
                    }
                });
            if open {
                self.error = Some(message);
            }
        }
    }
}

impl eframe::App for GuiApp {
    fn update(&mut self, ctx: &egui::Context, _frame: &mut eframe::Frame) {
        self.poll_worker();
        egui::TopBottomPanel::bottom("status_bar").show(ctx, |ui| {
            ui.horizontal(|ui| {
                ui.label(&self.status);
                if self.scanning {
                    ui.spinner();
                }
            });
        });
        egui::CentralPanel::default().show(ctx, |ui| {
            self.draw(ui);
        });
        self.draw_windows(ctx);
    }
}
