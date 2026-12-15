//! Value parsing, formatting, and the first/next scan passes.

use std::fmt;
use std::sync::atomic::{AtomicBool, Ordering};

use crate::process::Memory;

pub const DEFAULT_MAX_RESULTS: usize = 5_000_000;
pub const CHUNK_SIZE: usize = 8 * 1024 * 1024;
pub const FINE_CHUNK: usize = 64 * 1024;

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum ScanType {
    Byte,
    Int16,
    Int32,
    Int64,
    Float,
    Double,
}

impl ScanType {
    pub fn parse(text: &str) -> Result<ScanType, String> {
        let key = text.trim().to_ascii_lowercase();
        let found = match key.as_str() {
            "byte" | "b" | "uint8" | "int8" | "1" | "1 byte" => ScanType::Byte,
            "int16" | "i16" | "short" | "2" | "2 bytes" => ScanType::Int16,
            "int32" | "i32" | "int" | "4" | "4 bytes" => ScanType::Int32,
            "int64" | "i64" | "long" | "8" | "8 bytes" => ScanType::Int64,
            "float" | "f32" | "single" => ScanType::Float,
            "double" | "f64" => ScanType::Double,
            _ => return Err(format!(
                "Unknown value type {text:?}. Use one of: byte, int16, int32, int64, float, double"
            )),
        };
        Ok(found)
    }

    pub fn name(self) -> &'static str {
        match self {
            ScanType::Byte => "byte",
            ScanType::Int16 => "int16",
            ScanType::Int32 => "int32",
            ScanType::Int64 => "int64",
            ScanType::Float => "float",
            ScanType::Double => "double",
        }
    }

    pub fn size(self) -> usize {
        match self {
            ScanType::Byte => 1,
            ScanType::Int16 => 2,
            ScanType::Int32 | ScanType::Float => 4,
            ScanType::Int64 | ScanType::Double => 8,
        }
    }

    pub fn is_float(self) -> bool {
        matches!(self, ScanType::Float | ScanType::Double)
    }

    pub fn epsilon(self) -> f64 {
        match self {
            ScanType::Float => 0.001,
            ScanType::Double => 1e-9,
            _ => 0.0,
        }
    }
}

impl fmt::Display for ScanType {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.name())
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum ScanFilter {
    Exact,
    Increased,
    Decreased,
    Changed,
    Unchanged,
}

impl ScanFilter {
    pub fn parse(text: &str) -> Result<ScanFilter, String> {
        match text.trim().to_ascii_lowercase().as_str() {
            "exact" => Ok(ScanFilter::Exact),
            "increased" => Ok(ScanFilter::Increased),
            "decreased" => Ok(ScanFilter::Decreased),
            "changed" => Ok(ScanFilter::Changed),
            "unchanged" => Ok(ScanFilter::Unchanged),
            other => Err(format!(
                "Unknown filter {other:?}. Use one of: exact, increased, decreased, changed, unchanged"
            )),
        }
    }

    pub fn name(self) -> &'static str {
        match self {
            ScanFilter::Exact => "exact",
            ScanFilter::Increased => "increased",
            ScanFilter::Decreased => "decreased",
            ScanFilter::Changed => "changed",
            ScanFilter::Unchanged => "unchanged",
        }
    }
}

impl fmt::Display for ScanFilter {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.name())
    }
}

// ---------------------------------------------------------------------------
// Value parsing and formatting
// ---------------------------------------------------------------------------

fn parse_int_i128(text: &str) -> Result<i128, String> {
    let t = text.trim();
    if t.is_empty() {
        return Err("empty value".to_string());
    }
    let (negative, rest) = if let Some(r) = t.strip_prefix('-') {
        (true, r)
    } else if let Some(r) = t.strip_prefix('+') {
        (false, r)
    } else {
        (false, t)
    };
    let value = if let Some(hex) = rest.strip_prefix("0x").or_else(|| rest.strip_prefix("0X")) {
        if hex.is_empty() {
            return Err(format!("{text:?} is not a valid number"));
        }
        i128::from_str_radix(hex, 16).map_err(|_| format!("{text:?} is not a valid number"))?
    } else {
        rest.parse::<i128>()
            .map_err(|_| format!("{text:?} is not a valid number"))?
    };
    Ok(if negative { -value } else { value })
}

/// Typed little-endian bytes for one value, range-checked.
pub fn parse_value(stype: ScanType, text: &str) -> Result<Vec<u8>, String> {
    match stype {
        ScanType::Float => {
            let v: f32 = text
                .trim()
                .parse()
                .map_err(|_| format!("{text:?} is not a valid float"))?;
            Ok(v.to_le_bytes().to_vec())
        }
        ScanType::Double => {
            let v: f64 = text
                .trim()
                .parse()
                .map_err(|_| format!("{text:?} is not a valid double"))?;
            Ok(v.to_le_bytes().to_vec())
        }
        ScanType::Byte => {
            let v = parse_int_i128(text)?;
            if !(0..=255).contains(&v) {
                return Err(format!("{text:?} is out of range for byte (0..255)"));
            }
            Ok(vec![v as u8])
        }
        ScanType::Int16 => {
            let v = parse_int_i128(text)?;
            if !(i16::MIN as i128..=i16::MAX as i128).contains(&v) {
                return Err(format!(
                    "{text:?} is out of range for int16 ({}..{})",
                    i16::MIN,
                    i16::MAX
                ));
            }
            Ok((v as i16).to_le_bytes().to_vec())
        }
        ScanType::Int32 => {
            let v = parse_int_i128(text)?;
            if !(i32::MIN as i128..=i32::MAX as i128).contains(&v) {
                return Err(format!(
                    "{text:?} is out of range for int32 ({}..{})",
                    i32::MIN,
                    i32::MAX
                ));
            }
            Ok((v as i32).to_le_bytes().to_vec())
        }
        ScanType::Int64 => {
            let v = parse_int_i128(text)?;
            if !(i64::MIN as i128..=i64::MAX as i128).contains(&v) {
                return Err(format!(
                    "{text:?} is out of range for int64 ({}..{})",
                    i64::MIN,
                    i64::MAX
                ));
            }
            Ok((v as i64).to_le_bytes().to_vec())
        }
    }
}

pub fn parse_values(stype: ScanType, text: &str) -> Result<Vec<String>, String> {
    let parts: Vec<String> = text.split(',').map(|p| p.trim().to_string()).collect();
    if parts.is_empty() || parts.iter().any(|p| p.is_empty()) {
        return Err("Enter one value, or several separated by commas.".to_string());
    }
    for part in &parts {
        parse_value(stype, part)?;
    }
    Ok(parts)
}

pub fn split_value_text(text: &str) -> Vec<String> {
    text.split(',')
        .map(|p| p.trim().to_string())
        .filter(|p| !p.is_empty())
        .collect()
}

fn format_float(value: f64, digits: usize) -> String {
    let mut text = format!("{value:.digits$}");
    while text.contains('.') && text.ends_with('0') {
        text.pop();
    }
    if text.ends_with('.') {
        text.pop();
    }
    if text.is_empty() || text == "-0" {
        "0".to_string()
    } else {
        text
    }
}

pub fn format_value(stype: ScanType, data: &[u8], offset: usize) -> String {
    if offset + stype.size() > data.len() {
        return "?".to_string();
    }
    let b = &data[offset..offset + stype.size()];
    match stype {
        ScanType::Byte => b[0].to_string(),
        ScanType::Int16 => i16::from_le_bytes([b[0], b[1]]).to_string(),
        ScanType::Int32 => i32::from_le_bytes([b[0], b[1], b[2], b[3]]).to_string(),
        ScanType::Int64 => {
            let mut a = [0u8; 8];
            a.copy_from_slice(&b[..8]);
            i64::from_le_bytes(a).to_string()
        }
        ScanType::Float => {
            let v = f32::from_le_bytes([b[0], b[1], b[2], b[3]]) as f64;
            format_float(v, 4)
        }
        ScanType::Double => {
            let mut a = [0u8; 8];
            a.copy_from_slice(&b[..8]);
            format_float(f64::from_le_bytes(a), 6)
        }
    }
}

pub fn format_record(stype: ScanType, record: &[u8], array_length: usize) -> String {
    let parts: Vec<String> = (0..array_length)
        .map(|i| format_value(stype, record, i * stype.size()))
        .collect();
    parts.join(", ")
}

// ---------------------------------------------------------------------------
// Results
// ---------------------------------------------------------------------------

#[derive(Clone, Debug)]
pub struct ScanResults {
    pub stype: ScanType,
    pub array_length: usize,
    pub addresses: Vec<usize>,
    pub values: Vec<u8>,
    pub truncated: bool,
}

impl ScanResults {
    pub fn new(stype: ScanType, array_length: usize) -> Self {
        ScanResults {
            stype,
            array_length,
            addresses: Vec::new(),
            values: Vec::new(),
            truncated: false,
        }
    }

    pub fn count(&self) -> usize {
        self.addresses.len()
    }

    pub fn record_size(&self) -> usize {
        self.stype.size() * self.array_length
    }

    pub fn record_at(&self, index: usize) -> &[u8] {
        let start = index * self.record_size();
        &self.values[start..start + self.record_size()]
    }
}

// ---------------------------------------------------------------------------
// Typed comparison
// ---------------------------------------------------------------------------

trait Scalar: Copy {
    fn from_bytes(bytes: &[u8]) -> Self;
    fn exact(self, target: Self) -> bool;
    fn increased(self, old: Self) -> bool;
    fn decreased(self, old: Self) -> bool;
    fn changed(self, old: Self) -> bool;
    fn unchanged(self, old: Self) -> bool;
}

macro_rules! impl_int_scalar {
    ($t:ty, $n:expr) => {
        impl Scalar for $t {
            fn from_bytes(bytes: &[u8]) -> Self {
                let mut a = [0u8; $n];
                a.copy_from_slice(&bytes[..$n]);
                <$t>::from_le_bytes(a)
            }
            fn exact(self, target: Self) -> bool {
                self == target
            }
            fn increased(self, old: Self) -> bool {
                self > old
            }
            fn decreased(self, old: Self) -> bool {
                self < old
            }
            fn changed(self, old: Self) -> bool {
                self != old
            }
            fn unchanged(self, old: Self) -> bool {
                self == old
            }
        }
    };
}

impl_int_scalar!(u8, 1);
impl_int_scalar!(i16, 2);
impl_int_scalar!(i32, 4);
impl_int_scalar!(i64, 8);

impl Scalar for f32 {
    fn from_bytes(bytes: &[u8]) -> Self {
        f32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]])
    }
    fn exact(self, target: Self) -> bool {
        (self - target).abs() < 0.001f32
    }
    fn increased(self, old: Self) -> bool {
        self - old > 0.001f32
    }
    fn decreased(self, old: Self) -> bool {
        self - old < -0.001f32
    }
    fn changed(self, old: Self) -> bool {
        (self - old).abs() > 0.001f32
    }
    fn unchanged(self, old: Self) -> bool {
        (self - old).abs() <= 0.001f32
    }
}

impl Scalar for f64 {
    fn from_bytes(bytes: &[u8]) -> Self {
        let mut a = [0u8; 8];
        a.copy_from_slice(&bytes[..8]);
        f64::from_le_bytes(a)
    }
    fn exact(self, target: Self) -> bool {
        (self - target).abs() < 1e-9f64
    }
    fn increased(self, old: Self) -> bool {
        self - old > 1e-9f64
    }
    fn decreased(self, old: Self) -> bool {
        self - old < -1e-9f64
    }
    fn changed(self, old: Self) -> bool {
        (self - old).abs() > 1e-9f64
    }
    fn unchanged(self, old: Self) -> bool {
        (self - old).abs() <= 1e-9f64
    }
}

#[inline]
unsafe fn read_scalar<T: Copy>(ptr: *const u8) -> T {
    std::ptr::read_unaligned(ptr as *const T)
}

fn decode_targets<T: Scalar>(targets: &[Vec<u8>]) -> Vec<T> {
    targets.iter().map(|b| T::from_bytes(b)).collect()
}

// ---------------------------------------------------------------------------
// Engine
// ---------------------------------------------------------------------------

pub struct ScanEngine<'a> {
    pub memory: &'a dyn Memory,
    pub max_results: usize,
    pub chunk_size: usize,
    pub cancel: AtomicBool,
    pub bytes_scanned: std::sync::atomic::AtomicU64,
}

impl<'a> ScanEngine<'a> {
    pub fn new(memory: &'a dyn Memory) -> Self {
        ScanEngine {
            memory,
            max_results: DEFAULT_MAX_RESULTS,
            chunk_size: CHUNK_SIZE,
            cancel: AtomicBool::new(false),
            bytes_scanned: std::sync::atomic::AtomicU64::new(0),
        }
    }

    pub fn with_max_results(mut self, max: usize) -> Self {
        self.max_results = max;
        self
    }

    pub fn with_chunk_size(mut self, size: usize) -> Self {
        self.chunk_size = size.max(64);
        self
    }

    pub fn is_cancelled(&self) -> bool {
        self.cancel.load(Ordering::Relaxed)
    }

    pub fn cancel(&self) {
        self.cancel.store(true, Ordering::Relaxed);
    }

    /// First scan: exact value(s) across committed writable regions.
    pub fn first_scan(
        &self,
        stype: ScanType,
        values: &[String],
        aligned: bool,
        include_mapped: bool,
        mut progress: Option<&mut dyn FnMut(u64, u64)>,
    ) -> Result<ScanResults, String> {
        if values.is_empty() {
            return Err("At least one value is required.".to_string());
        }
        if values.len() > 64 {
            return Err("Array scans are limited to 64 values.".to_string());
        }
        let targets: Vec<Vec<u8>> = values
            .iter()
            .map(|v| parse_value(stype, v))
            .collect::<Result<_, _>>()?;

        self.cancel.store(false, Ordering::Relaxed);
        let size = stype.size();
        let array_length = targets.len();
        let record = size * array_length;

        let regions = self.memory.enumerate_regions(include_mapped)?;
        let total: u64 = regions.iter().map(|r| r.size as u64).sum();
        let mut results = ScanResults::new(stype, array_length);
        let mut scanned: u64 = 0;

        if let Some(cb) = progress.as_deref_mut() {
            cb(0, total);
        }

        let mut region_iter_progress = |done: u64| {
            if let Some(cb) = progress.as_deref_mut() {
                cb(done, total);
            }
        };

        for region in &regions {
            if self.is_cancelled() || results.truncated {
                break;
            }
            let mut position = region.base;
            while position < region.end() && !self.is_cancelled() && !results.truncated {
                let span = self.chunk_size.min(region.end() - position);
                let want = (span + record - size).min(region.end() - position);
                match self.memory.read(position, want) {
                    Some(raw) if raw.len() >= record => {
                        self.scan_buffer(
                            stype,
                            position,
                            &raw,
                            span,
                            &targets,
                            aligned,
                            &mut results,
                        );
                    }
                    _ => {
                        self.scan_fine(
                            stype,
                            position,
                            want.min(region.end() - position),
                            region.end(),
                            &targets,
                            aligned,
                            &mut results,
                        );
                    }
                }
                position += span;
                scanned += span as u64;
                region_iter_progress(scanned);
            }
        }
        if let Some(cb) = progress.as_deref_mut() {
            cb(total, total);
        }
        self.bytes_scanned.store(scanned, Ordering::Relaxed);
        Ok(results)
    }

    fn scan_fine(
        &self,
        stype: ScanType,
        position: usize,
        length: usize,
        region_end: usize,
        targets: &[Vec<u8>],
        aligned: bool,
        results: &mut ScanResults,
    ) {
        let record = stype.size() * targets.len();
        let mut offset = 0usize;
        while offset < length && !self.is_cancelled() && !results.truncated {
            let piece = FINE_CHUNK.min(length - offset);
            let start = position + offset;
            let want = (piece + record - stype.size()).min(region_end - start);
            if let Some(raw) = self.memory.read(start, want) {
                if raw.len() >= record {
                    self.scan_buffer(stype, start, &raw, piece, targets, aligned, results);
                }
            }
            offset += piece;
        }
    }

    fn scan_buffer(
        &self,
        stype: ScanType,
        base: usize,
        raw: &[u8],
        span: usize,
        targets: &[Vec<u8>],
        aligned: bool,
        results: &mut ScanResults,
    ) {
        match stype {
            ScanType::Byte => scan_typed::<u8>(
                raw,
                base,
                span,
                &decode_targets::<u8>(targets),
                aligned,
                results,
                self.max_results,
            ),
            ScanType::Int16 => scan_typed::<i16>(
                raw,
                base,
                span,
                &decode_targets::<i16>(targets),
                aligned,
                results,
                self.max_results,
            ),
            ScanType::Int32 => scan_typed::<i32>(
                raw,
                base,
                span,
                &decode_targets::<i32>(targets),
                aligned,
                results,
                self.max_results,
            ),
            ScanType::Int64 => scan_typed::<i64>(
                raw,
                base,
                span,
                &decode_targets::<i64>(targets),
                aligned,
                results,
                self.max_results,
            ),
            ScanType::Float => scan_typed::<f32>(
                raw,
                base,
                span,
                &decode_targets::<f32>(targets),
                aligned,
                results,
                self.max_results,
            ),
            ScanType::Double => scan_typed::<f64>(
                raw,
                base,
                span,
                &decode_targets::<f64>(targets),
                aligned,
                results,
                self.max_results,
            ),
        }
    }

    /// Re-reads survivors and keeps the ones matching `filter`.
    pub fn next_scan(
        &self,
        previous: &ScanResults,
        filter: ScanFilter,
        values: Option<&[String]>,
        mut progress: Option<&mut dyn FnMut(u64, u64)>,
    ) -> Result<ScanResults, String> {
        let stype = previous.stype;
        let count = previous.count();
        let record = previous.record_size();
        let array_length = previous.array_length;

        let targets: Option<Vec<Vec<u8>>> = if filter == ScanFilter::Exact {
            let values =
                values.ok_or_else(|| "Exact filtering needs the new value.".to_string())?;
            let parsed: Vec<Vec<u8>> = values
                .iter()
                .map(|v| parse_value(stype, v))
                .collect::<Result<_, _>>()?;
            if parsed.len() != array_length {
                return Err(format!(
                    "This scan tracks {} value(s); pass {} target(s).",
                    array_length, array_length
                ));
            }
            Some(parsed)
        } else {
            None
        };

        let mut current = vec![0u8; count * record];
        let mut ok = vec![false; count];

        if let Some(cb) = progress.as_deref_mut() {
            cb(0, count as u64);
        }
        if count > 0 {
            self.read_records(previous, &mut current, &mut ok);
            if let Some(cb) = progress.as_deref_mut() {
                cb((count / 2) as u64, count as u64);
            }
        }

        let mut next = ScanResults::new(stype, array_length);
        for i in 0..count {
            if self.is_cancelled() {
                break;
            }
            if !ok[i] {
                continue;
            }
            let cur = &current[i * record..(i + 1) * record];
            let old = &previous.values[i * record..(i + 1) * record];
            let keep = match stype {
                ScanType::Byte => {
                    keep_row::<u8>(filter, cur, old, array_length, targets.as_deref())
                }
                ScanType::Int16 => {
                    keep_row::<i16>(filter, cur, old, array_length, targets.as_deref())
                }
                ScanType::Int32 => {
                    keep_row::<i32>(filter, cur, old, array_length, targets.as_deref())
                }
                ScanType::Int64 => {
                    keep_row::<i64>(filter, cur, old, array_length, targets.as_deref())
                }
                ScanType::Float => {
                    keep_row::<f32>(filter, cur, old, array_length, targets.as_deref())
                }
                ScanType::Double => {
                    keep_row::<f64>(filter, cur, old, array_length, targets.as_deref())
                }
            };
            if keep {
                if next.count() >= self.max_results {
                    next.truncated = true;
                    break;
                }
                next.addresses.push(previous.addresses[i]);
                next.values.extend_from_slice(cur);
            }
            if i % 0xFFFF == 0 {
                if let Some(cb) = progress.as_deref_mut() {
                    cb((count / 2 + i / 2) as u64, count as u64);
                }
            }
        }
        if let Some(cb) = progress.as_deref_mut() {
            cb(count as u64, count as u64);
        }
        Ok(next)
    }

    fn read_records(&self, previous: &ScanResults, current: &mut [u8], ok: &mut [bool]) {
        let count = previous.count();
        let record = previous.record_size();
        let addresses = &previous.addresses;
        const BLOCK: usize = 64 * 1024;
        let mut i = 0usize;
        while i < count {
            let start = addresses[i];
            let mut j = i + 1;
            while j < count && addresses[j] + record - start <= BLOCK {
                j += 1;
            }
            let span = addresses[j - 1] + record - start;
            let full = self.memory.read(start, span);
            let complete = matches!(&full, Some(buf) if buf.len() == span);
            if complete {
                let buf = full.unwrap();
                for k in i..j {
                    let off = addresses[k] - start;
                    current[k * record..(k + 1) * record].copy_from_slice(&buf[off..off + record]);
                    ok[k] = true;
                }
            } else {
                for k in i..j {
                    if let Some(data) = self.memory.read(addresses[k], record) {
                        if data.len() == record {
                            current[k * record..(k + 1) * record].copy_from_slice(&data);
                            ok[k] = true;
                        }
                    }
                }
            }
            i = j;
        }
    }
}

fn scan_typed<T: Scalar>(
    raw: &[u8],
    base: usize,
    span: usize,
    targets: &[T],
    aligned: bool,
    results: &mut ScanResults,
    max_results: usize,
) {
    let size = std::mem::size_of::<T>();
    let n = targets.len();
    let record = size * n;
    let len = raw.len();
    if len < record {
        return;
    }

    let phases: Vec<usize> = if aligned {
        vec![0]
    } else {
        (0..size).collect()
    };

    for phase in phases {
        if phase >= len {
            continue;
        }
        let mut off = phase;
        if n == 1 {
            let target = targets[0];
            while off < span && off + record <= len {
                let value = unsafe { read_scalar::<T>(raw.as_ptr().add(off)) };
                if value.exact(target) {
                    if results.count() >= max_results {
                        results.truncated = true;
                        return;
                    }
                    results.addresses.push(base + off);
                    results.values.extend_from_slice(&raw[off..off + record]);
                }
                off += size;
            }
        } else {
            while off < span && off + record <= len {
                let mut matched = true;
                for i in 0..n {
                    let value = unsafe { read_scalar::<T>(raw.as_ptr().add(off + i * size)) };
                    if !value.exact(targets[i]) {
                        matched = false;
                        break;
                    }
                }
                if matched {
                    if results.count() >= max_results {
                        results.truncated = true;
                        return;
                    }
                    results.addresses.push(base + off);
                    results.values.extend_from_slice(&raw[off..off + record]);
                }
                off += size;
            }
        }
    }
}

fn keep_row<T: Scalar>(
    filter: ScanFilter,
    current: &[u8],
    old: &[u8],
    array_length: usize,
    targets: Option<&[Vec<u8>]>,
) -> bool {
    let size = std::mem::size_of::<T>();
    if filter == ScanFilter::Exact {
        let targets = match targets {
            Some(t) => t,
            None => return false,
        };
        for i in 0..array_length {
            let cur = T::from_bytes(&current[i * size..(i + 1) * size]);
            let target = T::from_bytes(&targets[i]);
            if !cur.exact(target) {
                return false;
            }
        }
        return true;
    }
    let cur = T::from_bytes(&current[..size]);
    let old = T::from_bytes(&old[..size]);
    match filter {
        ScanFilter::Exact => unreachable!(),
        ScanFilter::Increased => cur.increased(old),
        ScanFilter::Decreased => cur.decreased(old),
        ScanFilter::Changed => cur.changed(old),
        ScanFilter::Unchanged => cur.unchanged(old),
    }
}

pub fn summarize(results: &ScanResults, limit: usize) -> Vec<(usize, String)> {
    (0..results.count().min(limit))
        .map(|i| {
            (
                results.addresses[i],
                format_record(results.stype, results.record_at(i), results.array_length),
            )
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::process::MemRegion;

    struct FakeMemory {
        data: Vec<u8>,
        base: usize,
    }

    impl FakeMemory {
        fn new(size: usize, base: usize) -> Self {
            FakeMemory {
                data: vec![0u8; size],
                base,
            }
        }

        fn put(&mut self, offset: usize, stype: ScanType, value: &str) -> usize {
            let bytes = parse_value(stype, value).unwrap();
            self.data[offset..offset + bytes.len()].copy_from_slice(&bytes);
            self.base + offset
        }
    }

    impl Memory for FakeMemory {
        fn enumerate_regions(&self, _include_mapped: bool) -> Result<Vec<MemRegion>, String> {
            Ok(vec![MemRegion {
                base: self.base,
                size: self.data.len(),
                protect: 0x04,
                type_: 0x20000,
            }])
        }

        fn read(&self, address: usize, size: usize) -> Option<Vec<u8>> {
            if address < self.base {
                return None;
            }
            let offset = address - self.base;
            if offset >= self.data.len() {
                return None;
            }
            let end = (offset + size).min(self.data.len());
            Some(self.data[offset..end].to_vec())
        }
    }

    #[test]
    fn finds_int32() {
        let mut memory = FakeMemory::new(1024, 0x1000_0000);
        let address = memory.put(64, ScanType::Int32, "4200");
        let engine = ScanEngine::new(&memory);
        let results = engine
            .first_scan(ScanType::Int32, &["4200".to_string()], true, false, None)
            .unwrap();
        assert_eq!(results.addresses, vec![address]);
        assert_eq!(
            format_record(results.stype, results.record_at(0), 1),
            "4200"
        );
    }

    #[test]
    fn scans_each_type() {
        let cases = [
            (ScanType::Byte, "200"),
            (ScanType::Int16, "-1234"),
            (ScanType::Int32, "123456789"),
            (ScanType::Int64, "5000000000"),
            (ScanType::Float, "100.5"),
            (ScanType::Double, "3.25"),
        ];
        for (index, (stype, value)) in cases.iter().enumerate() {
            let mut memory = FakeMemory::new(1024, 0x1000_0000);
            let address = memory.put(32 + index * 16, *stype, value);
            let engine = ScanEngine::new(&memory);
            let results = engine
                .first_scan(*stype, &[value.to_string()], true, false, None)
                .unwrap();
            assert_eq!(results.addresses, vec![address], "type {}", stype);
        }
    }

    #[test]
    fn array_scan_matches_contiguous_only() {
        let mut memory = FakeMemory::new(1024, 0x1000_0000);
        let address = memory.put(100, ScanType::Int32, "10");
        memory.put(104, ScanType::Int32, "20");
        memory.put(108, ScanType::Int32, "30");
        let engine = ScanEngine::new(&memory);
        let values = ["10".to_string(), "20".to_string(), "30".to_string()];
        let results = engine
            .first_scan(ScanType::Int32, &values, true, false, None)
            .unwrap();
        assert_eq!(results.addresses, vec![address]);
        assert_eq!(
            format_record(results.stype, results.record_at(0), 3),
            "10, 20, 30"
        );
    }

    #[test]
    fn array_scan_skips_gaps() {
        let mut memory = FakeMemory::new(1024, 0x1000_0000);
        memory.put(100, ScanType::Int32, "10");
        memory.put(108, ScanType::Int32, "20");
        memory.put(116, ScanType::Int32, "30");
        let engine = ScanEngine::new(&memory);
        let values = ["10".to_string(), "20".to_string(), "30".to_string()];
        let results = engine
            .first_scan(ScanType::Int32, &values, true, false, None)
            .unwrap();
        assert_eq!(results.count(), 0);
    }

    #[test]
    fn unaligned_scan_finds_misaligned_value() {
        let mut memory = FakeMemory::new(1024, 0x1000_0000);
        let address = memory.put(65, ScanType::Int32, "777");
        let engine = ScanEngine::new(&memory);
        let values = ["777".to_string()];
        let aligned = engine
            .first_scan(ScanType::Int32, &values, true, false, None)
            .unwrap();
        assert_eq!(aligned.count(), 0);
        let unaligned = engine
            .first_scan(ScanType::Int32, &values, false, false, None)
            .unwrap();
        assert_eq!(unaligned.addresses, vec![address]);
    }

    #[test]
    fn float_tolerance_matches() {
        let mut memory = FakeMemory::new(512, 0x1000_0000);
        memory.put(48, ScanType::Float, "100.5");
        let engine = ScanEngine::new(&memory);
        let results = engine
            .first_scan(
                ScanType::Float,
                &["100.5004".to_string()],
                true,
                false,
                None,
            )
            .unwrap();
        assert_eq!(results.count(), 1);
    }

    #[test]
    fn max_results_caps_scan() {
        let mut memory = FakeMemory::new(1024, 0x1000_0000);
        for i in 0..5 {
            memory.put(i * 32, ScanType::Int32, "7");
        }
        let engine = ScanEngine::new(&memory).with_max_results(2);
        let results = engine
            .first_scan(ScanType::Int32, &["7".to_string()], true, false, None)
            .unwrap();
        assert_eq!(results.count(), 2);
        assert!(results.truncated);
    }

    #[test]
    fn next_scan_filters() {
        let mut memory = FakeMemory::new(1024, 0x1000_0000);
        memory.put(64, ScanType::Int32, "1000");
        let first = {
            let engine = ScanEngine::new(&memory);
            engine
                .first_scan(ScanType::Int32, &["1000".to_string()], true, false, None)
                .unwrap()
        };
        assert_eq!(first.count(), 1);
        memory.put(64, ScanType::Int32, "1005");
        let engine = ScanEngine::new(&memory);

        let exact = engine
            .next_scan(&first, ScanFilter::Exact, Some(&["1005".to_string()]), None)
            .unwrap();
        assert_eq!(exact.count(), 1);
        let wrong = engine
            .next_scan(&first, ScanFilter::Exact, Some(&["1004".to_string()]), None)
            .unwrap();
        assert_eq!(wrong.count(), 0);
        assert_eq!(
            engine
                .next_scan(&first, ScanFilter::Increased, None, None)
                .unwrap()
                .count(),
            1
        );
        assert_eq!(
            engine
                .next_scan(&first, ScanFilter::Decreased, None, None)
                .unwrap()
                .count(),
            0
        );
        assert_eq!(
            engine
                .next_scan(&first, ScanFilter::Changed, None, None)
                .unwrap()
                .count(),
            1
        );
        assert_eq!(
            engine
                .next_scan(&first, ScanFilter::Unchanged, None, None)
                .unwrap()
                .count(),
            0
        );
    }

    #[test]
    fn array_exact_requires_every_element() {
        let mut memory = FakeMemory::new(1024, 0x1000_0000);
        memory.put(100, ScanType::Int32, "10");
        memory.put(104, ScanType::Int32, "20");
        memory.put(108, ScanType::Int32, "30");
        let first = {
            let engine = ScanEngine::new(&memory);
            engine
                .first_scan(
                    ScanType::Int32,
                    &["10".to_string(), "20".to_string(), "30".to_string()],
                    true,
                    false,
                    None,
                )
                .unwrap()
        };
        memory.put(100, ScanType::Int32, "11");
        memory.put(104, ScanType::Int32, "21");
        memory.put(108, ScanType::Int32, "31");
        let engine = ScanEngine::new(&memory);
        let good = engine
            .next_scan(
                &first,
                ScanFilter::Exact,
                Some(&["11".to_string(), "21".to_string(), "31".to_string()]),
                None,
            )
            .unwrap();
        assert_eq!(good.count(), 1);
        let bad = engine
            .next_scan(
                &first,
                ScanFilter::Exact,
                Some(&["11".to_string(), "21".to_string(), "32".to_string()]),
                None,
            )
            .unwrap();
        assert_eq!(bad.count(), 0);
    }

    #[test]
    fn next_scan_wrong_target_count() {
        let mut memory = FakeMemory::new(1024, 0x1000_0000);
        memory.put(100, ScanType::Int32, "10");
        memory.put(104, ScanType::Int32, "20");
        let engine = ScanEngine::new(&memory);
        let first = engine
            .first_scan(
                ScanType::Int32,
                &["10".to_string(), "20".to_string()],
                true,
                false,
                None,
            )
            .unwrap();
        assert!(engine
            .next_scan(&first, ScanFilter::Exact, Some(&["10".to_string()]), None)
            .is_err());
    }

    #[test]
    fn parses_and_formats_values() {
        let cases = [
            (ScanType::Byte, "255"),
            (ScanType::Int16, "-12"),
            (ScanType::Int32, "0x1F"),
            (ScanType::Int64, "9000000000"),
            (ScanType::Float, "12.5"),
            (ScanType::Double, "0.125"),
        ];
        for (stype, text) in cases {
            let raw = parse_value(stype, text).unwrap();
            assert_eq!(raw.len(), stype.size());
            let formatted = format_value(stype, &raw, 0);
            assert_eq!(parse_value(stype, &formatted).unwrap(), raw, "{}", stype);
        }
        assert!(parse_value(ScanType::Byte, "256").is_err());
        assert!(parse_value(ScanType::Int16, "40000").is_err());
        assert!(parse_value(ScanType::Int32, "1.5").is_err());
        assert!(ScanType::parse("quadruple").is_err());
    }
}
