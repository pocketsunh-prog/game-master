using System;
using System.Diagnostics;
using GameMaster;

/// <summary>
/// Times a first scan against the largest process we can actually open, to confirm
/// scanning a real game-sized address space takes seconds rather than minutes.
/// </summary>
internal static class PerfProbe
{
    private static int Main()
    {
        Process[] all = Process.GetProcesses();
        Array.Sort(all, delegate (Process a, Process b)
        {
            long wa = Safe(a), wb = Safe(b);
            return wb.CompareTo(wa);
        });

        for (int i = 0; i < all.Length; i++)
        {
            ProcessMemory mem = new ProcessMemory();
            try
            {
                mem.Attach(all[i].Id);
            }
            catch
            {
                continue;   // protected or higher-integrity -- try the next one
            }

            try
            {
                Stopwatch sw = Stopwatch.StartNew();
                var regions = mem.EnumerateRegions(false);
                long bytes = 0;
                for (int r = 0; r < regions.Count; r++) bytes += regions[r].Size;
                long enumMs = sw.ElapsedMilliseconds;

                if (bytes < 64L * 1024 * 1024) { mem.Dispose(); continue; }

                Console.WriteLine("target      : {0} (pid {1}), {2}",
                                  mem.ProcessName, mem.Pid, mem.Is32Bit ? "32-bit" : "64-bit");
                Console.WriteLine("regions     : {0:N0} spanning {1:N1} MB  (enumerated in {2} ms)",
                                  regions.Count, bytes / 1048576.0, enumMs);

                ScanEngine engine = new ScanEngine(mem);

                sw.Restart();
                ScanResults r1 = engine.FirstScan(ScanType.Int32,
                                                  new byte[][] { BitConverter.GetBytes(1337) }, true, false);
                long firstMs = sw.ElapsedMilliseconds;
                Console.WriteLine("first scan  : {0:N0} hit(s) in {1:N0} ms  ({2:N0} MB/s)",
                                  r1.Count, firstMs,
                                  firstMs > 0 ? (bytes / 1048576.0) / (firstMs / 1000.0) : 0);

                sw.Restart();
                ScanResults r2 = engine.NextScan(r1, ScanType.Int32, ScanFilter.Unchanged, null);
                Console.WriteLine("next scan   : {0:N0} survivor(s) in {1:N0} ms",
                                  r2.Count, sw.ElapsedMilliseconds);

                mem.Dispose();
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("scan failed on " + mem.ProcessName + ": " + ex.Message);
                mem.Dispose();
            }
        }

        Console.WriteLine("no suitable process found");
        return 1;
    }

    private static long Safe(Process p)
    {
        try { return p.WorkingSet64; } catch { return 0; }
    }
}
