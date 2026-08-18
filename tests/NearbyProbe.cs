using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using GameMaster;

/// <summary>
/// Verifies the Nearby values tab: scan for one field of a record, then confirm the
/// neighbouring slots expose the rest of it and can be written by clicking a row.
/// Mirrors what the tab does -- same window arithmetic, same read and write calls.
/// </summary>
internal static class NearbyProbe
{
    private static Process _target;
    private static readonly List<string> _output = new List<string>();
    private static int _failures;

    private static int Main(string[] args)
    {
        string exe = args.Length > 0
            ? args[0]
            : System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DummyTarget.exe");

        StartTarget(exe);
        try
        {
            int pid = WaitForPid();
            ProcessMemory mem = new ProcessMemory();
            mem.Attach(pid);
            Console.WriteLine("target pid = {0}", pid);

            RunNearbyTest(mem);
            mem.Dispose();
        }
        catch (Exception ex)
        {
            Console.WriteLine("PROBE ERROR: " + ex);
            _failures++;
        }
        finally
        {
            StopTarget();
        }

        Console.WriteLine();
        Console.WriteLine(_failures == 0 ? "ALL CHECKS PASSED" : _failures + " CHECK(S) FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void RunNearbyTest(ProcessMemory mem)
    {
        const int Radius = 64;
        const ScanType Type = ScanType.Int32;
        int size = ScanEngine.SizeOf(Type);

        // Find the record the way a user would: scan for a value they can see.
        // Gold is distinctive enough to narrow quickly.
        ScanEngine engine = new ScanEngine(mem);
        ScanResults r = engine.FirstScan(Type, new byte[][] { BitConverter.GetBytes(4200) }, true, false);
        Console.WriteLine("scan for gold=4200 -> {0} hit(s)", r.Count);
        Check(r.Count > 0, "scan found the gold field");
        if (r.Count == 0) return;

        // The tab's window arithmetic: centre the base address, radius slots each side.
        long expected = ReadStatsAddress();
        long baseAddress = -1;
        for (int i = 0; i < r.Count; i++)
            if (r.Addresses[i] == expected + 4 * size) { baseAddress = r.Addresses[i]; break; }

        Check(baseAddress >= 0, "one hit is the gold field of the pinned record");
        if (baseAddress < 0) return;

        long start = baseAddress - (long)Radius * size;
        int count = Radius * 2 + 1;
        Console.WriteLine("neighbourhood: {0} slots around {1:X}", count, baseAddress);

        // Walk the window and read every slot, exactly as RetrieveVirtualItem does.
        byte[] buf = new byte[8];
        Dictionary<long, int> values = new Dictionary<long, int>();
        int readable = 0;
        for (int i = 0; i < count; i++)
        {
            long address = start + (long)i * size;
            if (mem.TryReadValue(address, buf, size))
            {
                values[address - baseAddress] = BitConverter.ToInt32(buf, 0);
                readable++;
            }
        }
        Console.WriteLine("readable slots: {0}/{1}", readable, count);
        Check(readable > count / 2, "most of the neighbourhood is readable");

        // The payoff: the sibling fields sit at known negative offsets from gold.
        Check(Has(values, -4 * size, 75),   "health=75 found 4 slots before gold");
        Check(Has(values, -3 * size, 100),  "maxhealth=100 found 3 slots before gold");
        Check(Has(values, -2 * size, 30),   "ammo=30 found 2 slots before gold");
        Check(Has(values, -1 * size, 120),  "maxammo=120 found 1 slot before gold");
        Check(Has(values, 0, 4200),         "gold=4200 sits at offset 0");

        // Clicking a nearby row writes that slot. Set ammo to maxammo via its offset.
        long ammoAddress = baseAddress - 2 * size;
        Check(mem.Write(ammoAddress, BitConverter.GetBytes(999)),
              "write to a neighbouring slot succeeds");

        // A field the scan never saw is now changed -- that is the point of the tab.
        Send("s");
        Check(WaitForLine("ammo=999"), "target reports ammo=999 after editing a nearby slot");

        // And the record's other fields are untouched by that write.
        Check(WaitForLine("health=75"), "neighbouring write did not disturb health");
    }

    private static bool Has(Dictionary<long, int> values, long offset, int expected)
    {
        int actual;
        if (!values.TryGetValue(offset, out actual)) return false;
        return actual == expected;
    }

    /// <summary>Reads the record address the target prints at startup.</summary>
    private static long ReadStatsAddress()
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            lock (_output)
            {
                for (int i = 0; i < _output.Count; i++)
                {
                    const string prefix = "stats at ";
                    int at = _output[i].IndexOf(prefix, StringComparison.Ordinal);
                    if (at < 0) continue;

                    string rest = _output[i].Substring(at + prefix.Length);
                    int space = rest.IndexOf(' ');
                    if (space > 0) rest = rest.Substring(0, space);

                    long address;
                    if (long.TryParse(rest.Trim(), NumberStyles.HexNumber,
                                      CultureInfo.InvariantCulture, out address))
                        return address;
                }
            }
            Thread.Sleep(50);
        }
        throw new TimeoutException("DummyTarget never reported its stats address.");
    }

    // -- target plumbing (same shape as Harness) --------------------------

    private static void StartTarget(string exe)
    {
        ProcessStartInfo psi = new ProcessStartInfo(exe);
        psi.UseShellExecute = false;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.CreateNoWindow = true;

        _target = Process.Start(psi);
        _target.OutputDataReceived += delegate (object s, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            lock (_output) _output.Add(e.Data);
        };
        _target.BeginOutputReadLine();
    }

    private static void StopTarget()
    {
        if (_target == null) return;
        try
        {
            if (!_target.HasExited)
            {
                _target.StandardInput.WriteLine("q");
                if (!_target.WaitForExit(2000)) _target.Kill();
            }
        }
        catch
        {
            try { _target.Kill(); } catch { }
        }
    }

    private static void Send(string command)
    {
        _target.StandardInput.WriteLine(command);
        _target.StandardInput.Flush();
        Thread.Sleep(120);
    }

    private static int WaitForPid()
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            lock (_output)
            {
                for (int i = 0; i < _output.Count; i++)
                {
                    int open = _output[i].IndexOf("(pid ", StringComparison.Ordinal);
                    if (open < 0) continue;
                    int close = _output[i].IndexOf(')', open);
                    if (close < 0) continue;
                    string digits = _output[i].Substring(open + 5, close - open - 5).Trim();
                    int pid;
                    if (int.TryParse(digits, NumberStyles.Integer,
                                     CultureInfo.InvariantCulture, out pid))
                        return pid;
                }
            }
            Thread.Sleep(50);
        }
        throw new TimeoutException("DummyTarget never reported its pid.");
    }

    private static bool WaitForLine(string needle)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            lock (_output)
            {
                for (int i = _output.Count - 1; i >= 0 && i >= _output.Count - 12; i--)
                    if (_output[i].IndexOf(needle, StringComparison.Ordinal) >= 0)
                        return true;
            }
            Thread.Sleep(50);
        }
        return false;
    }

    private static void Check(bool condition, string what)
    {
        Console.WriteLine((condition ? "  PASS  " : "  FAIL  ") + what);
        if (!condition) _failures++;
    }
}
