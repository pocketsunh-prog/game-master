using System;
using System.Collections.Generic;
using System.Globalization;

namespace GameMaster
{
    internal enum ScanType
    {
        Int32,
        Int64,
        Float
    }

    internal enum ScanFilter
    {
        Exact,
        Increased,
        Decreased,
        Changed,
        Unchanged
    }

    /// <summary>
    /// Surviving addresses plus the value each held at the end of the last scan.
    /// Parallel arrays rather than a list of structs: a first scan can legitimately
    /// return millions of hits and this keeps the allocation flat.
    /// </summary>
    internal sealed class ScanResults
    {
        public long[] Addresses;
        public byte[] Values;     // flat, stride = ValueSize
        public int    Count;
        public int    ValueSize;
        public int    ArrayLength; // 1 for a single-value scan, >1 for an array scan

        public ScanResults(int valueSize, int arrayLength, int capacity)
        {
            if (capacity < 1024) capacity = 1024;
            ValueSize = valueSize;
            ArrayLength = arrayLength;
            Addresses = new long[capacity];
            Values = new byte[(long)capacity * valueSize > int.MaxValue
                                  ? int.MaxValue
                                  : capacity * valueSize];
            Count = 0;
        }

        public void Add(long address, byte[] src, int srcOffset)
        {
            if (Count == Addresses.Length) Grow();
            Addresses[Count] = address;
            Buffer.BlockCopy(src, srcOffset, Values, Count * ValueSize, ValueSize);
            Count++;
        }

        private void Grow()
        {
            int next = Addresses.Length * 2;
            if (next < 0 || (long)next * ValueSize > int.MaxValue)
                throw new OutOfMemoryException("Too many results to hold in memory.");

            long[] a = new long[next];
            Array.Copy(Addresses, a, Count);
            Addresses = a;

            byte[] v = new byte[next * ValueSize];
            Buffer.BlockCopy(Values, 0, v, 0, Count * ValueSize);
            Values = v;
        }
    }

    /// <summary>
    /// Value parsing/formatting plus the first-scan and next-scan passes.
    /// Every long-running method polls <see cref="Cancel"/> so the UI can stop a scan.
    /// </summary>
    internal sealed class ScanEngine
    {
        /// <summary>Float comparisons use a tolerance; exact equality silently kills valid hits.</summary>
        public const float FloatEpsilon = 0.001f;

        /// <summary>Safety valve so scanning a value like 0 cannot exhaust memory.</summary>
        public const int MaxResults = 5000000;

        private const int SpanSize  = 1024 * 1024;   // bytes of candidate starts per read
        private const int SmallSpan = 64 * 1024;     // retry granularity when a big read fails

        private readonly ProcessMemory _mem;

        public volatile bool Cancel;
        public bool Truncated { get; private set; }

        /// <summary>(bytesScanned, bytesTotal)</summary>
        public Action<long, long> Progress;

        public ScanEngine(ProcessMemory mem)
        {
            _mem = mem;
        }

        // -----------------------------------------------------------------
        // Value helpers
        // -----------------------------------------------------------------

        public static int SizeOf(ScanType type)
        {
            switch (type)
            {
                case ScanType.Int32: return 4;
                case ScanType.Float: return 4;
                case ScanType.Int64: return 8;
                default: throw new ArgumentOutOfRangeException("type");
            }
        }

        public static bool TryParse(ScanType type, string text, out byte[] bytes)
        {
            bytes = null;
            if (text == null) return false;
            text = text.Trim();
            if (text.Length == 0) return false;

            try
            {
                switch (type)
                {
                    case ScanType.Int32:
                    {
                        int v;
                        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                            return false;
                        bytes = BitConverter.GetBytes(v);
                        return true;
                    }
                    case ScanType.Int64:
                    {
                        long v;
                        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
                            return false;
                        bytes = BitConverter.GetBytes(v);
                        return true;
                    }
                    case ScanType.Float:
                    {
                        float v;
                        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                            return false;
                        bytes = BitConverter.GetBytes(v);
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }
            return false;
        }

        /// <summary>
        /// Parses a comma-separated list of values, e.g. <c>"10,20,30"</c>. Each piece is
        /// trimmed and parsed individually; the whole call fails if any piece is invalid.
        /// A single value with no comma parses to a one-element array, so callers can
        /// uniformly accept multi-value input.
        /// </summary>
        public static bool TryParseMulti(ScanType type, string text, out byte[][] values)
        {
            values = null;
            if (text == null) return false;
            text = text.Trim();
            if (text.Length == 0) return false;

            string[] parts = text.Split(',');
            values = new byte[parts.Length][];
            for (int i = 0; i < parts.Length; i++)
            {
                byte[] b;
                if (!TryParse(type, parts[i], out b))
                    return false;
                values[i] = b;
            }
            return true;
        }

        public static string Format(ScanType type, byte[] buffer, int offset)
        {
            switch (type)
            {
                case ScanType.Int32:
                    return BitConverter.ToInt32(buffer, offset).ToString(CultureInfo.InvariantCulture);
                case ScanType.Int64:
                    return BitConverter.ToInt64(buffer, offset).ToString(CultureInfo.InvariantCulture);
                case ScanType.Float:
                    return BitConverter.ToSingle(buffer, offset).ToString("0.####", CultureInfo.InvariantCulture);
                default:
                    return "?";
            }
        }

        // -----------------------------------------------------------------
        // First scan -- exact value across every committed writable region
        // -----------------------------------------------------------------

        public unsafe ScanResults FirstScan(ScanType type, byte[][] targets, bool aligned,
                                            bool includeMapped)
        {
            Truncated = false;

            int valueSize = SizeOf(type);
            int stride = aligned ? 4 : 1;

            List<MemRegion> regions = _mem.EnumerateRegions(includeMapped);

            long totalBytes = 0;
            for (int i = 0; i < regions.Count; i++) totalBytes += regions[i].Size;

            ScanResults results = new ScanResults(valueSize * targets.Length, targets.Length, 1024);
            byte[] buffer = new byte[SpanSize + 8];

            // Decode every target up front so the per-candidate inner loop just compares
            // against these scalars. Parallel arrays, one per type; only the array for the
            // active type is populated.
            int[] targetsI32 = null; long[] targetsI64 = null; float[] targetsF32 = null;
            if (type == ScanType.Int32)
            {
                targetsI32 = new int[targets.Length];
                for (int i = 0; i < targets.Length; i++) targetsI32[i] = BitConverter.ToInt32(targets[i], 0);
            }
            else if (type == ScanType.Int64)
            {
                targetsI64 = new long[targets.Length];
                for (int i = 0; i < targets.Length; i++) targetsI64[i] = BitConverter.ToInt64(targets[i], 0);
            }
            else
            {
                targetsF32 = new float[targets.Length];
                for (int i = 0; i < targets.Length; i++) targetsF32[i] = BitConverter.ToSingle(targets[i], 0);
            }

            long scanned = 0;
            ReportProgress(0, totalBytes);

            for (int ri = 0; ri < regions.Count && !Cancel && !Truncated; ri++)
            {
                MemRegion region = regions[ri];

                long pos = region.Base;
                while (pos < region.End && !Cancel && !Truncated)
                {
                    int span = (int)Math.Min((long)SpanSize, region.End - pos);

                    if (!ScanSpan(pos, span, region.End, buffer, type, valueSize, stride,
                                  targetsI32, targetsI64, targetsF32, results))
                    {
                        // A single unreadable page fails the whole read; retry finer so we
                        // do not throw away a megabyte of otherwise good memory.
                        long sub = pos;
                        long spanEnd = pos + span;
                        while (sub < spanEnd && !Cancel && !Truncated)
                        {
                            int subSpan = (int)Math.Min((long)SmallSpan, spanEnd - sub);
                            ScanSpan(sub, subSpan, region.End, buffer, type, valueSize, stride,
                                     targetsI32, targetsI64, targetsF32, results);
                            sub += subSpan;
                        }
                    }

                    pos += span;
                    scanned += span;
                    ReportProgress(scanned, totalBytes);
                }
            }

            ReportProgress(totalBytes, totalBytes);
            return results;
        }

        /// <summary>
        /// Scans candidate positions in [start, start+span). Reads arrayBytes-1 extra bytes so a
        /// value straddling the span boundary is still found, without rescanning it next span.
        /// Returns false if the region could not be read at all.
        /// For an array scan (targets.Length > 1) an address matches only if it begins a
        /// contiguous run equal to the whole target array, e.g. "10,20,30" matches a
        /// location holding [10][20][30] in sequence.
        /// </summary>
        private unsafe bool ScanSpan(long start, int span, long regionEnd, byte[] buffer,
                                     ScanType type, int valueSize, int stride,
                                     int[] targetsI32, long[] targetsI64, float[] targetsF32,
                                     ScanResults results)
        {
            int n = targetsI32 != null ? targetsI32.Length
                : targetsI64 != null ? targetsI64.Length
                : targetsF32.Length;
            int arrayBytes = valueSize * n;   // bytes for the whole array
            int want = (int)Math.Min((long)span + arrayBytes - valueSize, regionEnd - start);
            if (want < arrayBytes) return true;   // nothing addressable here

            int got = _mem.Read(start, buffer, want);
            if (got < arrayBytes) return false;

            int limit = Math.Min(got - arrayBytes, span - 1);
            if (limit < 0) return true;

            fixed (byte* pb = buffer)
            {
                switch (type)
                {
                    case ScanType.Int32:
                        for (int off = 0; off <= limit; off += stride)
                        {
                            if (MatchArrayI32(pb + off, n, targetsI32))
                            {
                                if (!AddHit(results, start + off, buffer, off)) return true;
                            }
                        }
                        break;

                    case ScanType.Int64:
                        for (int off = 0; off <= limit; off += stride)
                        {
                            if (MatchArrayI64(pb + off, n, targetsI64))
                            {
                                if (!AddHit(results, start + off, buffer, off)) return true;
                            }
                        }
                        break;

                    case ScanType.Float:
                        for (int off = 0; off <= limit; off += stride)
                        {
                            if (MatchArrayF32(pb + off, n, targetsF32))
                            {
                                if (!AddHit(results, start + off, buffer, off)) return true;
                            }
                        }
                        break;
                }
            }
            return true;
        }

        /// <summary>Returns true if the n consecutive Int32 values at p equal the targets.</summary>
        private static unsafe bool MatchArrayI32(byte* p, int n, int[] targets)
        {
            int* ip = (int*)p;
            for (int i = 0; i < n; i++)
            {
                if (ip[i] != targets[i]) return false;
            }
            return true;
        }

        /// <summary>Returns true if the n consecutive Int64 values at p equal the targets.</summary>
        private static unsafe bool MatchArrayI64(byte* p, int n, long[] targets)
        {
            for (int i = 0; i < n; i++)
            {
                if (*(long*)(p + i * 8) != targets[i]) return false;
            }
            return true;
        }

        /// <summary>Returns true if the n consecutive Float values at p equal the targets (within tolerance).</summary>
        private static unsafe bool MatchArrayF32(byte* p, int n, float[] targets)
        {
            float* fp = (float*)p;
            for (int i = 0; i < n; i++)
            {
                float d = fp[i] - targets[i];
                if (d < 0) d = -d;
                if (d >= FloatEpsilon) return false;
            }
            return true;
        }

        /// <summary>Returns false once the result cap is hit, which ends the scan.</summary>
        private bool AddHit(ScanResults results, long address, byte[] buffer, int offset)
        {
            if (results.Count >= MaxResults)
            {
                Truncated = true;
                return false;
            }
            results.Add(address, buffer, offset);
            return true;
        }

        // -----------------------------------------------------------------
        // Next scan -- filter the survivors against their previous values
        // -----------------------------------------------------------------

        /// <summary>
        /// Re-reads every surviving address and keeps the ones matching <paramref name="filter"/>.
        /// The freshly read value becomes the new "previous" value, which is what makes the
        /// scan -> play -> scan-again loop converge.
        /// </summary>
        public ScanResults NextScan(ScanResults prev, ScanType type, ScanFilter filter, byte[][] targets)
        {
            Truncated = false;

            int valueSize = prev.ValueSize;
            int count = prev.Count;

            byte[] current = new byte[(long)count * valueSize > 0 ? count * valueSize : 1];
            bool[] ok = new bool[count > 0 ? count : 1];

            ReportProgress(0, count);
            if (count > 0)
                _mem.ReadValues(prev.Addresses, count, valueSize, current, ok);
            ReportProgress(count / 2, count);

            // Only the Exact filter compares against typed targets; the relative filters
            // (increased/decreased/changed/unchanged) compare against the previous value.
            int[] targetsI32 = null; long[] targetsI64 = null; float[] targetsF32 = null;
            if (filter == ScanFilter.Exact)
            {
                if (type == ScanType.Int32)
                {
                    targetsI32 = new int[targets.Length];
                    for (int i = 0; i < targets.Length; i++) targetsI32[i] = BitConverter.ToInt32(targets[i], 0);
                }
                else if (type == ScanType.Int64)
                {
                    targetsI64 = new long[targets.Length];
                    for (int i = 0; i < targets.Length; i++) targetsI64[i] = BitConverter.ToInt64(targets[i], 0);
                }
                else
                {
                    targetsF32 = new float[targets.Length];
                    for (int i = 0; i < targets.Length; i++) targetsF32[i] = BitConverter.ToSingle(targets[i], 0);
                }
            }

            ScanResults next = new ScanResults(valueSize, prev.ArrayLength, Math.Min(count + 16, 1 << 20));

            for (int i = 0; i < count; i++)
            {
                if (Cancel) break;
                if (!ok[i]) continue;   // address no longer mapped -- drop it

                int off = i * valueSize;
                if (Matches(type, filter, current, off, prev.Values, off,
                            targetsI32, targetsI64, targetsF32))
                {
                    next.Add(prev.Addresses[i], current, off);
                }

                if ((i & 0xFFFF) == 0) ReportProgress(count / 2 + i / 2, count);
            }

            ReportProgress(count, count);
            return next;
        }

        private static bool Matches(ScanType type, ScanFilter filter,
                                    byte[] cur, int curOff, byte[] old, int oldOff,
                                    int[] targetsI32, long[] targetsI64, float[] targetsF32)
        {
            switch (type)
            {
                case ScanType.Int32:
                {
                    int c = BitConverter.ToInt32(cur, curOff);
                    int o = BitConverter.ToInt32(old, oldOff);
                    switch (filter)
                    {
                        case ScanFilter.Exact:
                            return MatchArrayExactI32(cur, curOff, targetsI32);
                        case ScanFilter.Increased: return c > o;
                        case ScanFilter.Decreased: return c < o;
                        case ScanFilter.Changed:   return c != o;
                        case ScanFilter.Unchanged: return c == o;
                    }
                    break;
                }
                case ScanType.Int64:
                {
                    long c = BitConverter.ToInt64(cur, curOff);
                    long o = BitConverter.ToInt64(old, oldOff);
                    switch (filter)
                    {
                        case ScanFilter.Exact:
                            return MatchArrayExactI64(cur, curOff, targetsI64);
                        case ScanFilter.Increased: return c > o;
                        case ScanFilter.Decreased: return c < o;
                        case ScanFilter.Changed:   return c != o;
                        case ScanFilter.Unchanged: return c == o;
                    }
                    break;
                }
                case ScanType.Float:
                {
                    float c = BitConverter.ToSingle(cur, curOff);
                    float o = BitConverter.ToSingle(old, oldOff);

                    // NaN never compares usefully; treat it as gone.
                    if (float.IsNaN(c)) return false;

                    float d = c - o;
                    switch (filter)
                    {
                        case ScanFilter.Exact:
                            return MatchArrayExactF32(cur, curOff, targetsF32);
                        case ScanFilter.Increased: return d >  FloatEpsilon;
                        case ScanFilter.Decreased: return d < -FloatEpsilon;
                        case ScanFilter.Changed:   return d > FloatEpsilon || d < -FloatEpsilon;
                        case ScanFilter.Unchanged: return d <= FloatEpsilon && d >= -FloatEpsilon;
                    }
                    break;
                }
            }
            return false;
        }

        /// <summary>For an array scan the Exact filter must match every element, not just one.</summary>
        private static bool MatchArrayExactI32(byte[] cur, int curOff, int[] targets)
        {
            for (int i = 0; i < targets.Length; i++)
            {
                if (BitConverter.ToInt32(cur, curOff + i * 4) != targets[i]) return false;
            }
            return true;
        }

        private static bool MatchArrayExactI64(byte[] cur, int curOff, long[] targets)
        {
            for (int i = 0; i < targets.Length; i++)
            {
                if (BitConverter.ToInt64(cur, curOff + i * 8) != targets[i]) return false;
            }
            return true;
        }

        private static bool MatchArrayExactF32(byte[] cur, int curOff, float[] targets)
        {
            for (int i = 0; i < targets.Length; i++)
            {
                float e = BitConverter.ToSingle(cur, curOff + i * 4) - targets[i];
                if (e < 0) e = -e;
                if (e >= FloatEpsilon) return false;
            }
            return true;
        }

        private void ReportProgress(long done, long total)
        {
            Action<long, long> p = Progress;
            if (p != null) p(done, total);
        }
    }
}
