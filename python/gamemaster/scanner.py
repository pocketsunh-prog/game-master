"""Value parsing plus the first-scan and next-scan passes.

The scanner walks committed, writable, non-guard regions and compares typed
values with numpy, so a first scan over a few hundred MB stays interactive.
Every long-running method polls ``ScanEngine.cancel`` and reports progress.
"""

from __future__ import annotations

import array
import enum
import time
from dataclasses import dataclass
from typing import Callable, Iterable, Sequence

import numpy as np

MAX_RESULTS = 5_000_000
CHUNK_SIZE = 8 * 1024 * 1024
FINE_CHUNK = 64 * 1024

ProgressCallback = Callable[[int, int], None]


class ScanType(str, enum.Enum):
    BYTE = "byte"
    INT16 = "int16"
    INT32 = "int32"
    INT64 = "int64"
    FLOAT = "float"
    DOUBLE = "double"

    @property
    def size(self) -> int:
        return _TYPE_INFO[self].size

    @property
    def dtype(self) -> str:
        return _TYPE_INFO[self].dtype

    @property
    def label(self) -> str:
        return _TYPE_INFO[self].label

    @property
    def is_float(self) -> bool:
        return self in (ScanType.FLOAT, ScanType.DOUBLE)

    @property
    def epsilon(self) -> float:
        return 0.001 if self is ScanType.FLOAT else 1e-9

    @classmethod
    def parse(cls, value: "str | ScanType") -> "ScanType":
        if isinstance(value, ScanType):
            return value
        token = str(value).strip().lower()
        if token in _TYPE_ALIASES:
            return _TYPE_ALIASES[token]
        raise ValueError(
            f"Unknown value type {value!r}. Use one of: "
            + ", ".join(t.value for t in ScanType)
        )


@dataclass(frozen=True)
class _TypeInfo:
    size: int
    dtype: str
    label: str
    minimum: int | None = None
    maximum: int | None = None


_TYPE_INFO = {
    ScanType.BYTE: _TypeInfo(1, "<u1", "Byte (0-255)", 0, 255),
    ScanType.INT16: _TypeInfo(2, "<i2", "2 Bytes (Int16)", -(2**15), 2**15 - 1),
    ScanType.INT32: _TypeInfo(4, "<i4", "4 Bytes (Int32)", -(2**31), 2**31 - 1),
    ScanType.INT64: _TypeInfo(8, "<i8", "8 Bytes (Int64)", -(2**63), 2**63 - 1),
    ScanType.FLOAT: _TypeInfo(4, "<f4", "Float"),
    ScanType.DOUBLE: _TypeInfo(8, "<f8", "Double"),
}

_TYPE_ALIASES = {
    "byte": ScanType.BYTE,
    "b": ScanType.BYTE,
    "uint8": ScanType.BYTE,
    "int8": ScanType.BYTE,
    "1": ScanType.BYTE,
    "1 byte": ScanType.BYTE,
    "int16": ScanType.INT16,
    "i16": ScanType.INT16,
    "short": ScanType.INT16,
    "2": ScanType.INT16,
    "2 bytes": ScanType.INT16,
    "int32": ScanType.INT32,
    "i32": ScanType.INT32,
    "int": ScanType.INT32,
    "4": ScanType.INT32,
    "4 bytes": ScanType.INT32,
    "int64": ScanType.INT64,
    "i64": ScanType.INT64,
    "long": ScanType.INT64,
    "8": ScanType.INT64,
    "8 bytes": ScanType.INT64,
    "float": ScanType.FLOAT,
    "f32": ScanType.FLOAT,
    "single": ScanType.FLOAT,
    "double": ScanType.DOUBLE,
    "f64": ScanType.DOUBLE,
}


class ScanFilter(str, enum.Enum):
    EXACT = "exact"
    INCREASED = "increased"
    DECREASED = "decreased"
    CHANGED = "changed"
    UNCHANGED = "unchanged"

    @classmethod
    def parse(cls, value: "str | ScanFilter") -> "ScanFilter":
        if isinstance(value, ScanFilter):
            return value
        try:
            return cls(str(value).strip().lower())
        except ValueError:
            raise ValueError(
                f"Unknown filter {value!r}. Use one of: "
                + ", ".join(f.value for f in ScanFilter)
            ) from None


# ---------------------------------------------------------------------------
# Value helpers
# ---------------------------------------------------------------------------


def parse_value(stype: ScanType, text: "str | int | float") -> bytes:
    """Typed little-endian bytes for one value, range-checked."""
    info = _TYPE_INFO[stype]
    if isinstance(text, bytes):
        raise TypeError("parse_value expects text or a number")
    try:
        if stype.is_float:
            number = float(text)
            return np.array([number], dtype=info.dtype).tobytes()
        if isinstance(text, str) and text.strip().lower().startswith("0x"):
            number = int(text, 16)
        else:
            number = int(str(text), 0)
    except (TypeError, ValueError):
        raise ValueError(f"{text!r} is not a valid {stype.value}") from None
    if info.minimum is not None and not (info.minimum <= number <= info.maximum):
        raise ValueError(
            f"{text!r} is out of range for {stype.value} "
            f"({info.minimum}..{info.maximum})"
        )
    return np.array([number], dtype=info.dtype).tobytes()


def parse_values(stype: ScanType, text: str) -> list[str]:
    """Splits comma-separated input; an empty piece is an error."""
    parts = [p.strip() for p in str(text).split(",")]
    if not parts or any(not p for p in parts):
        raise ValueError("Enter one value, or several separated by commas.")
    for part in parts:
        parse_value(stype, part)
    return parts


def split_value_text(text: str) -> list[str]:
    return [p.strip() for p in str(text).split(",") if p.strip()]


def format_value(stype: ScanType, data: bytes, offset: int = 0) -> str:
    if stype.is_float:
        number = float(np.frombuffer(data, dtype=stype.dtype, count=1, offset=offset)[0])
        digits = 4 if stype is ScanType.FLOAT else 6
        text = f"{number:.{digits}f}".rstrip("0").rstrip(".")
        return text if text and text != "-0" else "0"
    number = int(np.frombuffer(data, dtype=stype.dtype, count=1, offset=offset)[0])
    return str(number)


def format_record(stype: ScanType, record: bytes, array_length: int) -> str:
    values = [
        format_value(stype, record, i * stype.size) for i in range(array_length)
    ]
    return ", ".join(values)


# ---------------------------------------------------------------------------
# Results
# ---------------------------------------------------------------------------


class ScanResults:
    """Surviving addresses plus the value each held at the end of the scan.

    Parallel arrays keep millions of hits cheap: addresses in an ``array('q')``
    (8 bytes each) and values in a flat bytearray.
    """

    def __init__(self, stype: ScanType, array_length: int = 1) -> None:
        self.stype = stype
        self.array_length = array_length
        self.addresses = array.array("q")
        self.values = bytearray()
        self.truncated = False

    @property
    def count(self) -> int:
        return len(self.addresses)

    @property
    def record_size(self) -> int:
        return self.stype.size * self.array_length

    def add_batch(self, addresses: np.ndarray, records: bytes) -> None:
        count = int(addresses.size)
        if count == 0:
            return
        self.addresses.frombytes(
            addresses.astype("<i8", copy=False).tobytes()
        )
        self.values.extend(records)

    def address_list(self) -> np.ndarray:
        return np.frombuffer(self.addresses, dtype=np.int64)

    def record_at(self, index: int) -> bytes:
        start = index * self.record_size
        return bytes(self.values[start : start + self.record_size])

    def __repr__(self) -> str:
        return (
            f"ScanResults({self.stype.value}, hits={self.count}, "
            f"array={self.array_length})"
        )


# ---------------------------------------------------------------------------
# Engine
# ---------------------------------------------------------------------------


class ScanEngine:
    """First scan and next-scan passes over any object exposing regions/read."""

    def __init__(
        self,
        memory,
        progress: ProgressCallback | None = None,
        max_results: int = MAX_RESULTS,
        chunk_size: int = CHUNK_SIZE,
    ) -> None:
        self.memory = memory
        self.progress = progress
        self.max_results = max_results
        self.chunk_size = chunk_size
        self.cancel = False
        self.truncated = False
        self.last_bytes_scanned = 0
        self.last_duration = 0.0

    # -- helpers -----------------------------------------------------------

    def _report(self, done: int, total: int) -> None:
        if self.progress is not None:
            self.progress(done, total)

    def _target_scalars(self, stype: ScanType, targets: Sequence[bytes]):
        dtype = np.dtype(stype.dtype)
        return [np.frombuffer(t, dtype=dtype, count=1)[0] for t in targets]

    def _compare(self, values: np.ndarray, target, stype: ScanType) -> np.ndarray:
        if stype.is_float:
            # Infinities (common in float memory) make inf - target a NaN and
            # numpy warns; they simply do not match.
            with np.errstate(invalid="ignore"):
                return np.abs(values - target) < stype.epsilon
        return values == target

    # -- first scan --------------------------------------------------------

    def first_scan(
        self,
        stype: ScanType,
        values: Sequence[str | int | float],
        aligned: bool = True,
        include_mapped: bool = False,
    ) -> ScanResults:
        stype = ScanType.parse(stype)
        targets = [parse_value(stype, v) for v in values]
        if not targets:
            raise ValueError("At least one value is required.")
        if len(targets) > 64:
            raise ValueError("Array scans are limited to 64 values.")

        self.cancel = False
        self.truncated = False
        started = time.perf_counter()
        size = stype.size
        array_length = len(targets)
        record = size * array_length
        target_scalars = self._target_scalars(stype, targets)

        regions = self.memory.enumerate_regions(include_mapped)
        total = sum(r.size for r in regions)
        results = ScanResults(stype, array_length)
        scanned = 0
        self._report(0, total)

        for region in regions:
            if self.cancel or results.truncated:
                break
            position = region.base
            while position < region.end and not self.cancel and not results.truncated:
                span = min(self.chunk_size, region.end - position)
                want = min(span + record - size, region.end - position)
                raw = self.memory.read(position, want)
                if raw is None or len(raw) < record:
                    self._scan_fine(
                        position, min(want, region.end - position), region.end,
                        stype, target_scalars, array_length, aligned, results,
                    )
                else:
                    self._scan_buffer(
                        position, raw, span, stype, target_scalars,
                        array_length, aligned, results,
                    )
                position += span
                scanned += span
                self._report(scanned, total)

        self._report(total, total)
        self.last_bytes_scanned = scanned
        self.last_duration = time.perf_counter() - started
        self.truncated = results.truncated
        return results

    def _scan_fine(
        self,
        position: int,
        length: int,
        region_end: int,
        stype: ScanType,
        target_scalars,
        array_length: int,
        aligned: bool,
        results: ScanResults,
    ) -> None:
        """Retry in small pieces so one unreadable page does not lose a chunk."""
        record = stype.size * array_length
        offset = 0
        while offset < length and not self.cancel and not results.truncated:
            piece = min(FINE_CHUNK, length - offset)
            start = position + offset
            want = min(piece + record - stype.size, region_end - start)
            raw = self.memory.read(start, want)
            if raw is not None and len(raw) >= record:
                self._scan_buffer(
                    start, raw, piece, stype, target_scalars,
                    array_length, aligned, results,
                )
            offset += piece

    def _scan_buffer(
        self,
        base: int,
        raw: bytes,
        span: int,
        stype: ScanType,
        target_scalars,
        array_length: int,
        aligned: bool,
        results: ScanResults,
    ) -> None:
        size = stype.size
        record = size * array_length
        dtype = np.dtype(stype.dtype)
        phases: Iterable[int] = (0,) if aligned else range(size)
        raw_u8 = np.frombuffer(raw, dtype=np.uint8)

        for phase in phases:
            available = (len(raw) - phase) // size
            if available < array_length:
                continue
            segment = raw[phase : phase + available * size]
            arr = np.frombuffer(segment, dtype=dtype)
            windows = available - array_length + 1
            mask = np.ones(windows, dtype=bool)
            for i in range(array_length):
                mask &= self._compare(
                    arr[i : i + windows], target_scalars[i], stype
                )
            indices = np.flatnonzero(mask)
            if indices.size == 0:
                continue

            starts = phase + indices * size
            keep = (starts < span) & (starts + record <= len(raw))
            if not keep.all():
                starts = starts[keep]
                if starts.size == 0:
                    continue

            addresses = base + starts.astype(np.int64)
            records = self._gather(raw_u8, starts, record)
            self._append(results, addresses, records)

    @staticmethod
    def _gather(raw_u8: np.ndarray, starts: np.ndarray, record: int) -> bytes:
        """Bytes of the record that begins at each start offset."""
        if starts.size == 0:
            return b""
        if starts.size == 1:
            offset = int(starts[0])
            return raw_u8[offset : offset + record].tobytes()

        # Gather in batches: a single fancy-index array for millions of hits
        # would be hundreds of MB.
        pieces: list[bytes] = []
        batch = 100_000
        columns = np.arange(record, dtype=np.int64)
        for begin in range(0, starts.size, batch):
            offsets = starts[begin : begin + batch].astype(np.int64)
            index = offsets[:, None] + columns
            pieces.append(raw_u8[index].tobytes())
        return b"".join(pieces)

    def _append(
        self, results: ScanResults, addresses: np.ndarray, records: bytes
    ) -> None:
        room = self.max_results - results.count
        if room <= 0:
            results.truncated = True
            return
        if addresses.size > room:
            addresses = addresses[:room]
            records = records[: room * results.record_size]
            results.truncated = True
        results.add_batch(addresses, records)

    # -- next scan ---------------------------------------------------------

    def next_scan(
        self,
        previous: ScanResults,
        filter: ScanFilter | str,
        values: Sequence[str | int | float] | None = None,
    ) -> ScanResults:
        filter = ScanFilter.parse(filter)
        stype = previous.stype
        count = previous.count
        record = previous.record_size

        if filter is ScanFilter.EXACT:
            if not values:
                raise ValueError("Exact filtering needs the new value.")
            targets = [parse_value(stype, v) for v in values]
            if len(targets) != previous.array_length:
                raise ValueError(
                    f"This scan tracks {previous.array_length} value(s); "
                    f"pass {previous.array_length} target(s)."
                )
            target_scalars = self._target_scalars(stype, targets)
        else:
            target_scalars = []

        current = bytearray(count * record)
        ok = np.zeros(count, dtype=bool)
        if count:
            self._read_records(previous, current, ok)
            self._report(count // 2, count)

        results = ScanResults(stype, previous.array_length)
        if count == 0:
            return results

        current_u8 = np.frombuffer(current, dtype=np.uint8).reshape(count, record)
        old_u8 = np.frombuffer(previous.values, dtype=np.uint8).reshape(count, record)
        dtype = np.dtype(stype.dtype)
        current_typed = current_u8.view(dtype)  # (count, array_length)
        old_typed = old_u8.view(dtype)

        new_first = current_typed[:, 0]
        old_first = old_typed[:, 0]

        if filter is ScanFilter.EXACT:
            mask = np.ones(count, dtype=bool)
            for i in range(previous.array_length):
                mask &= self._compare(current_typed[:, i], target_scalars[i], stype)
        else:
            mask = self._relative_mask(new_first, old_first, stype, filter)

        if stype.is_float:
            mask &= ~np.isnan(new_first.astype(np.float64))
        mask &= ok

        self._report(count, count)
        indices = np.flatnonzero(mask)
        if indices.size:
            addresses = previous.address_list()[indices]
            records = self._gather(
                np.frombuffer(current, dtype=np.uint8),
                indices.astype(np.int64) * record,
                record,
            )
            self._append(results, addresses, records)
        return results

    @staticmethod
    def _relative_mask(
        new_values: np.ndarray,
        old_values: np.ndarray,
        stype: ScanType,
        filter: ScanFilter,
    ) -> np.ndarray:
        """Increased/decreased/changed/unchanged against the previous value.

        Integers compare exactly (casting int64 to float would lose precision
        above 2**53); floats compare with the same epsilon as an exact scan.
        """
        if stype.is_float:
            with np.errstate(invalid="ignore"):
                delta = new_values.astype(np.float64) - old_values.astype(np.float64)
            eps = stype.epsilon
            if filter is ScanFilter.INCREASED:
                return delta > eps
            if filter is ScanFilter.DECREASED:
                return delta < -eps
            if filter is ScanFilter.CHANGED:
                return np.abs(delta) > eps
            return np.abs(delta) <= eps

        if filter is ScanFilter.INCREASED:
            return new_values > old_values
        if filter is ScanFilter.DECREASED:
            return new_values < old_values
        if filter is ScanFilter.CHANGED:
            return new_values != old_values
        return new_values == old_values

    def _read_records(
        self, previous: ScanResults, current: bytearray, ok: np.ndarray
    ) -> None:
        """Re-read survivors in coalesced blocks instead of one call per hit."""
        count = previous.count
        record = previous.record_size
        addresses = previous.address_list()
        block_size = 64 * 1024
        columns = np.arange(record, dtype=np.int64)

        i = 0
        while i < count:
            start = int(addresses[i])
            j = i + 1
            while j < count and int(addresses[j]) + record - start <= block_size:
                j += 1
            span = int(addresses[j - 1]) + record - start
            buffer = self.memory.read(start, span)
            if buffer is not None and len(buffer) == span:
                offsets = addresses[i:j] - start
                index = offsets[:, None] + columns
                gathered = np.frombuffer(buffer, dtype=np.uint8)[index]
                current[i * record : j * record] = gathered.tobytes()
                ok[i:j] = True
            else:
                # Partial block: fall back to per-address reads so a freed page
                # in the middle does not discard the whole block.
                for k in range(i, j):
                    data = self.memory.read(int(addresses[k]), record)
                    if data is not None and len(data) == record:
                        current[k * record : (k + 1) * record] = data
                        ok[k] = True
            i = j


# ---------------------------------------------------------------------------
# Convenience
# ---------------------------------------------------------------------------


def summarize(results: ScanResults, limit: int = 10) -> list[tuple[int, str]]:
    """(address, formatted value) rows for display."""
    rows: list[tuple[int, str]] = []
    for index in range(min(results.count, limit)):
        rows.append(
            (
                results.addresses[index],
                format_record(
                    results.stype,
                    results.record_at(index),
                    results.array_length,
                ),
            )
        )
    return rows
