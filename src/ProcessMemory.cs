using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;

namespace GameMaster
{
    /// <summary>A committed, readable/writable span of the target's address space.</summary>
    internal struct MemRegion
    {
        public long Base;
        public long Size;
        public uint Protect;
        public uint Type;

        public long End { get { return Base + Size; } }
    }

    /// <summary>
    /// Owns the handle to the target process and all reads/writes against it.
    /// Not thread-safe for Attach/Dispose, but Read/Write are safe to call from
    /// the scan worker while the UI thread reads values (kernel serialises them).
    /// </summary>
    internal sealed class ProcessMemory : IDisposable
    {
        private IntPtr _handle = IntPtr.Zero;

        public int    Pid         { get; private set; }
        public string ProcessName { get; private set; }
        public bool   Is32Bit     { get; private set; }

        public bool IsAttached
        {
            get { return _handle != IntPtr.Zero; }
        }

        public void Attach(int pid)
        {
            Detach();

            Process p = Process.GetProcessById(pid);   // throws if it is gone

            uint access = Native.PROCESS_QUERY_INFORMATION | Native.PROCESS_VM_OPERATION |
                          Native.PROCESS_VM_READ | Native.PROCESS_VM_WRITE;

            IntPtr h = Native.OpenProcess(access, false, pid);
            if (h == IntPtr.Zero)
                throw new Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error(),
                    "OpenProcess failed for pid " + pid +
                    ". Run Game Master as administrator, and note that protected " +
                    "or higher-integrity processes cannot be opened.");

            _handle = h;
            Pid = pid;
            ProcessName = p.ProcessName;

            bool wow64;
            Is32Bit = Native.IsWow64Process(h, out wow64) && wow64;
        }

        public void Detach()
        {
            if (_handle != IntPtr.Zero)
            {
                Native.CloseHandle(_handle);
                _handle = IntPtr.Zero;
            }
            Pid = 0;
            ProcessName = null;
        }

        /// <summary>True if the process we attached to is still running.</summary>
        public bool IsAlive()
        {
            if (!IsAttached) return false;
            try
            {
                Process p = Process.GetProcessById(Pid);
                return !p.HasExited;
            }
            catch
            {
                return false;
            }
        }

        // -----------------------------------------------------------------
        // Regions
        // -----------------------------------------------------------------

        private static bool IsWritable(uint protect)
        {
            uint p = protect & 0xFF;   // strip PAGE_GUARD / PAGE_NOCACHE flags
            return p == Native.PAGE_READWRITE || p == Native.PAGE_WRITECOPY ||
                   p == Native.PAGE_EXECUTE_READWRITE || p == Native.PAGE_EXECUTE_WRITECOPY;
        }

        /// <summary>
        /// Committed, writable, non-guard regions. Game values live in writable memory,
        /// so filtering here is what keeps a first scan to seconds instead of minutes.
        /// </summary>
        public List<MemRegion> EnumerateRegions(bool includeMapped)
        {
            if (!IsAttached) throw new InvalidOperationException("Not attached to a process.");

            Native.SYSTEM_INFO si;
            Native.GetNativeSystemInfo(out si);

            long address = (long)si.MinimumApplicationAddress;
            long max     = (long)si.MaximumApplicationAddress;

            // A 32-bit target only ever uses the low 4 GB of the address space.
            if (Is32Bit && max > 0xFFFFFFFFL) max = 0xFFFFFFFFL;

            List<MemRegion> regions = new List<MemRegion>();
            int mbiSize = System.Runtime.InteropServices.Marshal.SizeOf(
                              typeof(Native.MEMORY_BASIC_INFORMATION));

            while (address < max)
            {
                Native.MEMORY_BASIC_INFORMATION mbi;
                IntPtr written = Native.VirtualQueryEx(_handle, new IntPtr(address),
                                                       out mbi, new IntPtr(mbiSize));
                if (written == IntPtr.Zero)
                    break;   // typically means we walked off the end of the usable space

                long regionSize = (long)mbi.RegionSize;
                if (regionSize <= 0) break;

                bool usable = mbi.State == Native.MEM_COMMIT &&
                              (mbi.Protect & Native.PAGE_GUARD) == 0 &&
                              (mbi.Protect & 0xFF) != Native.PAGE_NOACCESS &&
                              IsWritable(mbi.Protect) &&
                              (includeMapped || mbi.Type != Native.MEM_MAPPED);

                if (usable)
                {
                    MemRegion r = new MemRegion();
                    r.Base = (long)mbi.BaseAddress;
                    r.Size = regionSize;
                    r.Protect = mbi.Protect;
                    r.Type = mbi.Type;
                    regions.Add(r);
                }

                long next = (long)mbi.BaseAddress + regionSize;
                if (next <= address) break;   // guard against a pathological non-advancing query
                address = next;
            }

            return regions;
        }

        // -----------------------------------------------------------------
        // Read / write
        // -----------------------------------------------------------------

        /// <summary>Reads up to <paramref name="length"/> bytes; returns bytes actually read (0 on failure).</summary>
        public int Read(long address, byte[] buffer, int length)
        {
            if (!IsAttached) return 0;
            IntPtr read;
            if (!Native.ReadProcessMemory(_handle, new IntPtr(address), buffer,
                                          new IntPtr(length), out read))
                return 0;
            return (int)read;
        }

        public bool TryReadValue(long address, byte[] buffer, int size)
        {
            return Read(address, buffer, size) == size;
        }

        /// <summary>
        /// Writes data, temporarily lifting page protection if the direct write is refused.
        /// </summary>
        public bool Write(long address, byte[] data)
        {
            if (!IsAttached) return false;

            IntPtr written;
            if (Native.WriteProcessMemory(_handle, new IntPtr(address), data,
                                          new IntPtr(data.Length), out written) &&
                (int)written == data.Length)
                return true;

            uint old;
            if (!Native.VirtualProtectEx(_handle, new IntPtr(address), new IntPtr(data.Length),
                                         Native.PAGE_EXECUTE_READWRITE, out old))
                return false;

            bool ok = Native.WriteProcessMemory(_handle, new IntPtr(address), data,
                                                new IntPtr(data.Length), out written) &&
                      (int)written == data.Length;

            uint ignored;
            Native.VirtualProtectEx(_handle, new IntPtr(address), new IntPtr(data.Length),
                                    old, out ignored);
            return ok;
        }

        // -----------------------------------------------------------------
        // Batched re-read, used by Next Scan
        // -----------------------------------------------------------------

        /// <summary>
        /// Re-reads <paramref name="count"/> values at the given sorted addresses into
        /// <paramref name="dest"/> (stride = valueSize), coalescing nearby addresses into
        /// single block reads. Sets <paramref name="ok"/>[i] false where the read failed --
        /// those addresses have typically been unmapped since the last scan.
        /// </summary>
        public void ReadValues(long[] addresses, int count, int valueSize, byte[] dest, bool[] ok)
        {
            const int BlockSize = 64 * 1024;
            byte[] block = new byte[BlockSize];

            int i = 0;
            while (i < count)
            {
                long blockStart = addresses[i];

                // Grow the block to cover as many consecutive addresses as fit.
                int j = i;
                while (j < count && addresses[j] + valueSize - blockStart <= BlockSize)
                    j++;

                int span = (int)(addresses[j - 1] + valueSize - blockStart);
                int got = Read(blockStart, block, span);

                if (got == span)
                {
                    for (int k = i; k < j; k++)
                    {
                        int off = (int)(addresses[k] - blockStart);
                        Buffer.BlockCopy(block, off, dest, k * valueSize, valueSize);
                        ok[k] = true;
                    }
                }
                else
                {
                    // Partial or failed block: fall back to per-address reads so one
                    // freed page in the middle does not discard the whole block.
                    for (int k = i; k < j; k++)
                    {
                        if (Read(addresses[k], block, valueSize) == valueSize)
                        {
                            Buffer.BlockCopy(block, 0, dest, k * valueSize, valueSize);
                            ok[k] = true;
                        }
                        else
                        {
                            ok[k] = false;
                        }
                    }
                }

                i = j;
            }
        }

        public void Dispose()
        {
            Detach();
        }
    }
}
