//! Process enumeration and reads/writes of another process's memory.

use std::ptr;

use crate::win32::{self, HANDLE};

#[derive(Clone, Copy, Debug)]
pub struct MemRegion {
    pub base: usize,
    pub size: usize,
    pub protect: u32,
    pub type_: u32,
}

impl MemRegion {
    pub fn end(&self) -> usize {
        self.base.saturating_add(self.size)
    }
}

/// Abstraction so unit tests can scan an in-memory fake.
pub trait Memory {
    fn enumerate_regions(&self, include_mapped: bool) -> Result<Vec<MemRegion>, String>;
    fn read(&self, address: usize, size: usize) -> Option<Vec<u8>>;
}

#[derive(Clone, Debug)]
pub struct ProcessInfo {
    pub pid: u32,
    pub name: String,
    pub title: String,
    pub working_set: usize,
    pub session_id: i32,
}

impl ProcessInfo {
    pub fn has_window(&self) -> bool {
        !self.title.is_empty()
    }

    /// Session-0 processes with no window are services and system processes.
    pub fn is_service_like(&self) -> bool {
        self.session_id == 0 && !self.has_window()
    }

    pub fn label(&self) -> String {
        let mut parts = vec![format!("{} (pid {})", self.name, self.pid)];
        if !self.title.is_empty() {
            parts.push(format!("- {}", self.title));
        }
        if self.working_set > 0 {
            parts.push(format!("[{} MB]", self.working_set / (1024 * 1024)));
        }
        if self.is_service_like() {
            parts.push("{service}".to_string());
        }
        parts.join("  ")
    }
}

pub fn list_processes(include_services: bool) -> Result<Vec<ProcessInfo>, String> {
    let titles = win32::window_titles();
    let snapshot = win32::snapshot_pids()?;
    let mut result = Vec::new();
    for (pid, exe) in snapshot {
        if pid == 0 {
            continue;
        }
        let mut name = exe;
        if name.is_empty() && pid == 4 {
            name = "System".to_string();
        }
        let title = titles.get(&pid).cloned().unwrap_or_default();
        let session_id = win32::process_session_id(pid);
        if session_id == 0 && title.is_empty() && !include_services {
            continue;
        }
        let working_set = win32::working_set_size(pid);
        result.push(ProcessInfo {
            pid,
            name,
            title,
            working_set,
            session_id,
        });
    }
    result.sort_by(|a, b| {
        (
            !a.has_window(),
            std::cmp::Reverse(a.working_set),
            a.name.to_lowercase(),
        )
            .cmp(&(
                !b.has_window(),
                std::cmp::Reverse(b.working_set),
                b.name.to_lowercase(),
            ))
    });
    Ok(result)
}

pub fn find_processes(query: &str, include_services: bool) -> Result<Vec<ProcessInfo>, String> {
    let query = query.trim();
    if query.is_empty() {
        return Ok(Vec::new());
    }
    let processes = list_processes(include_services)?;
    if let Ok(pid) = query.parse::<u32>() {
        return Ok(processes.into_iter().filter(|p| p.pid == pid).collect());
    }
    let needle = query.to_lowercase();
    let exact: Vec<ProcessInfo> = processes
        .iter()
        .filter(|p| p.name.to_lowercase() == needle)
        .cloned()
        .collect();
    if !exact.is_empty() {
        return Ok(exact);
    }
    let needle = needle.strip_suffix(".exe").unwrap_or(&needle).to_string();
    Ok(processes
        .into_iter()
        .filter(|p| {
            p.name.to_lowercase().contains(&needle) || p.title.to_lowercase().contains(&needle)
        })
        .collect())
}

pub struct ProcessMemory {
    handle: HANDLE,
    pub pid: u32,
    pub process_name: String,
    pub is_32bit: bool,
}

// Handles are safe to use for reads/writes from several threads; attach and
// detach are the caller's responsibility (Session guards the handle).
unsafe impl Send for ProcessMemory {}

impl ProcessMemory {
    pub fn new() -> Self {
        ProcessMemory {
            handle: ptr::null_mut(),
            pid: 0,
            process_name: String::new(),
            is_32bit: false,
        }
    }

    pub fn is_attached(&self) -> bool {
        !self.handle.is_null()
    }

    pub fn attach(&mut self, pid: u32) -> Result<(), String> {
        self.detach();
        win32::enable_debug_privilege();

        let access = win32::PROCESS_QUERY_INFORMATION
            | win32::PROCESS_VM_OPERATION
            | win32::PROCESS_VM_READ
            | win32::PROCESS_VM_WRITE;
        let handle = unsafe { win32::OpenProcess(access, 0, pid) };
        if handle.is_null() {
            return Err(format!(
                "{}. Run as administrator; protected or higher-integrity processes cannot be opened.",
                win32::last_error(&format!("OpenProcess failed for pid {pid}"))
            ));
        }
        self.handle = handle;
        self.pid = pid;
        self.is_32bit = win32::is_wow64_process(handle);
        let path = win32::process_image_name(pid);
        let base = path.rsplit(['\\', '/']).next().unwrap_or("").to_string();
        self.process_name = if base.is_empty() {
            format!("pid-{pid}")
        } else {
            base
        };
        Ok(())
    }

    pub fn detach(&mut self) {
        if !self.handle.is_null() {
            unsafe {
                win32::CloseHandle(self.handle);
            }
        }
        self.handle = ptr::null_mut();
        self.pid = 0;
        self.process_name.clear();
        self.is_32bit = false;
    }

    pub fn read(&self, address: usize, size: usize) -> Option<Vec<u8>> {
        if self.handle.is_null() || size == 0 {
            return None;
        }
        let mut buffer = vec![0u8; size];
        let mut got: usize = 0;
        let ok = unsafe {
            win32::ReadProcessMemory(
                self.handle,
                address as win32::LPCVOID,
                buffer.as_mut_ptr() as win32::LPVOID,
                size,
                &mut got,
            )
        };
        if ok == 0 {
            return None;
        }
        buffer.truncate(got);
        Some(buffer)
    }

    pub fn write(&self, address: usize, data: &[u8]) -> bool {
        if self.handle.is_null() || data.is_empty() {
            return false;
        }
        let mut written: usize = 0;
        let ok = unsafe {
            win32::WriteProcessMemory(
                self.handle,
                address as win32::LPVOID,
                data.as_ptr() as win32::LPCVOID,
                data.len(),
                &mut written,
            )
        };
        if ok != 0 && written == data.len() {
            return true;
        }

        let mut old_protect: u32 = 0;
        let protected = unsafe {
            win32::VirtualProtectEx(
                self.handle,
                address as win32::LPVOID,
                data.len(),
                win32::PAGE_EXECUTE_READWRITE,
                &mut old_protect,
            )
        };
        if protected == 0 {
            return false;
        }
        written = 0;
        let ok2 = unsafe {
            win32::WriteProcessMemory(
                self.handle,
                address as win32::LPVOID,
                data.as_ptr() as win32::LPCVOID,
                data.len(),
                &mut written,
            )
        };
        let mut ignored: u32 = 0;
        unsafe {
            win32::VirtualProtectEx(
                self.handle,
                address as win32::LPVOID,
                data.len(),
                old_protect,
                &mut ignored,
            );
        }
        ok2 != 0 && written == data.len()
    }

    pub fn enumerate_regions(&self, include_mapped: bool) -> Result<Vec<MemRegion>, String> {
        if self.handle.is_null() {
            return Err("Not attached to a process.".to_string());
        }
        let (low, mut high) = win32::system_address_range();
        if self.is_32bit {
            high = high.min(0xFFFF_FFFF);
        }
        let mut regions = Vec::new();
        let mut address = low;
        let mbi_size = std::mem::size_of::<win32::MEMORY_BASIC_INFORMATION>();
        while address < high {
            let mut mbi: win32::MEMORY_BASIC_INFORMATION = unsafe { std::mem::zeroed() };
            let written = unsafe {
                win32::VirtualQueryEx(self.handle, address as win32::LPCVOID, &mut mbi, mbi_size)
            };
            if written == 0 {
                break;
            }
            let size = mbi.RegionSize;
            if size == 0 {
                break;
            }
            let protect = mbi.Protect;
            let writable = win32::is_writable(protect);
            let usable = mbi.State == win32::MEM_COMMIT
                && (protect & win32::PAGE_GUARD) == 0
                && (protect & 0xFF) != win32::PAGE_NOACCESS
                && writable
                && (include_mapped || mbi.Type != win32::MEM_MAPPED);
            if usable {
                regions.push(MemRegion {
                    base: mbi.BaseAddress as usize,
                    size,
                    protect,
                    type_: mbi.Type,
                });
            }
            let next = (mbi.BaseAddress as usize).saturating_add(size);
            if next <= address {
                break;
            }
            address = next;
        }
        Ok(regions)
    }

    pub fn is_alive(&self) -> bool {
        if self.handle.is_null() {
            return false;
        }
        let mut code: u32 = 0;
        let ok = unsafe { win32::GetExitCodeProcess(self.handle, &mut code) };
        ok == 0 || code == win32::STILL_ACTIVE
    }
}

impl Default for ProcessMemory {
    fn default() -> Self {
        Self::new()
    }
}

impl Drop for ProcessMemory {
    fn drop(&mut self) {
        self.detach();
    }
}

impl Memory for ProcessMemory {
    fn enumerate_regions(&self, include_mapped: bool) -> Result<Vec<MemRegion>, String> {
        ProcessMemory::enumerate_regions(self, include_mapped)
    }

    fn read(&self, address: usize, size: usize) -> Option<Vec<u8>> {
        ProcessMemory::read(self, address, size)
    }
}
