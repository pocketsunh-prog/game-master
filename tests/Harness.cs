using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using GameMaster;

/// <summary>
/// Headless end-to-end check of the scan engine. Launches DummyTarget as a child with
/// redirected stdio, then drives the real read -> filter -> write loop against it and
/// asserts the target's own output reflects the writes.
/// The GUI is a thin shell over exactly these calls.
/// </summary>
internal static class Harness
{
    private static Process _target;
    private static readonly List<string> _output = new List<string>();
    private static int _failures;

    private static readonly bool _trace =
        Environment.GetEnvironmentVariable("HARNESS_TRACE") == "1";
    private static readonly System.Diagnostics.Stopwatch _clock =
        System.Diagnostics.Stopwatch.StartNew();

    private static int Main(string[] args)
    {
        string exe = args.Length > 0
            ? args[0]
            : System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DummyTarget.exe");

        StartTarget(exe);
        try
        {
            int pid = WaitForPid();
            Console.WriteLine("target pid = " + pid);

            ProcessMemory mem = new ProcessMemory();
            mem.Attach(pid);
            Console.WriteLine("attached, {0}-bit", mem.Is32Bit ? 32 : 64);

            RunIntTest(mem);
            RunFloatTest(mem);

            mem.Dispose();
        }
        catch (Exception ex)
        {
            Console.WriteLine("HARNESS ERROR: " + ex);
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

    // -----------------------------------------------------------------
    // Int32: exact -> exact -> increased -> write -> freeze
    // -----------------------------------------------------------------

    private static void RunIntTest(ProcessMemory mem)
    {
        Console.WriteLine();
        Console.WriteLine("=== Int32 ===");

        ScanEngine engine = new ScanEngine(mem);

        ScanResults r = engine.FirstScan(ScanType.Int32, new byte[][] { BitConverter.GetBytes(1000) }, true, false);
        Console.WriteLine("first scan  value=1000        -> {0} hit(s)", r.Count);
        Check(r.Count > 0, "first scan found the value");

        // Change it in the target, then filter by the new exact value.
        Send("+"); Send("+"); Send("+");
        Check(WaitForLine("int = 1003"), "target applied the three increments");
        r = engine.NextScan(r, ScanType.Int32, ScanFilter.Exact, new byte[][] { BitConverter.GetBytes(1003) });
        Console.WriteLine("next scan   exact=1003        -> {0} hit(s)", r.Count);
        Check(r.Count > 0, "exact filter kept the real address");

        // Same loop again, this time with a relative filter and no typed value.
        Send("+");
        WaitForLine("int = 1004");
        r = engine.NextScan(r, ScanType.Int32, ScanFilter.Increased, null);
        Console.WriteLine("next scan   increased         -> {0} hit(s)", r.Count);
        Check(r.Count > 0, "increased filter kept the real address");

        // And a filter that must hold steady.
        r = engine.NextScan(r, ScanType.Int32, ScanFilter.Unchanged, null);
        Console.WriteLine("next scan   unchanged         -> {0} hit(s)", r.Count);
        Check(r.Count > 0, "unchanged filter kept the real address");
        Check(r.Count < 50, "candidate list narrowed to a small set");

        // Write to every survivor, then confirm the target reports the new value.
        byte[] poke = BitConverter.GetBytes(99999);
        for (int i = 0; i < r.Count; i++) mem.Write(r.Addresses[i], poke);

        Send("p");
        Check(WaitForLine("int = 99999"), "write landed: target reports int = 99999");

        // Freeze on: the target increments, the repeated poke must win.
        Send("+");
        for (int i = 0; i < 20; i++)
        {
            for (int k = 0; k < r.Count; k++) mem.Write(r.Addresses[k], poke);
            Thread.Sleep(25);
        }
        Send("p");
        Check(WaitForLine("int = 99999"), "freeze held the value against the target's increment");

        // Freeze off: the same entry must now be left alone, mirroring an unticked
        // row in the saved table. Nothing re-writes, so the increment sticks.
        Send("+");
        Thread.Sleep(300);
        Send("p");
        Check(WaitForLine("int = 100000"),
              "unfrozen entry is not re-written: target's increment sticks");
    }

    // -----------------------------------------------------------------
    // Float: epsilon comparison
    // -----------------------------------------------------------------

    private static void RunFloatTest(ProcessMemory mem)
    {
        Console.WriteLine();
        Console.WriteLine("=== Float ===");

        ScanEngine engine = new ScanEngine(mem);

        ScanResults r = engine.FirstScan(ScanType.Float, new byte[][] { BitConverter.GetBytes(100.5f) }, true, false);
        Console.WriteLine("first scan  value=100.5       -> {0} hit(s)", r.Count);
        Check(r.Count > 0, "float first scan found the value");

        Send("]");
        WaitForLine("float = 102");
        r = engine.NextScan(r, ScanType.Float, ScanFilter.Exact, new byte[][] { BitConverter.GetBytes(102f) });
        Console.WriteLine("next scan   exact=102         -> {0} hit(s)", r.Count);
        Check(r.Count > 0, "float exact filter kept the real address");

        Send("]");
        WaitForLine("float = 103.5");
        r = engine.NextScan(r, ScanType.Float, ScanFilter.Increased, null);
        Console.WriteLine("next scan   increased         -> {0} hit(s)", r.Count);
        Check(r.Count > 0, "float increased filter kept the real address");

        byte[] poke = BitConverter.GetBytes(1234.5f);
        for (int i = 0; i < r.Count; i++) mem.Write(r.Addresses[i], poke);

        Send("p");
        Check(WaitForLine("float = 1234.5"), "float write landed: target reports 1234.5");
    }

    // -----------------------------------------------------------------
    // Target process plumbing
    // -----------------------------------------------------------------

    private static void StartTarget(string exe)
    {
        ProcessStartInfo psi = new ProcessStartInfo(exe);
        psi.UseShellExecute = false;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.CreateNoWindow = true;
        // Stamp the target's lines with elapsed time so a slow CI log shows when a command
        // actually landed, not just when the harness sent it.
        psi.EnvironmentVariables["DUMMYTARGET_TRACE"] = "1";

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
        if (_trace) Console.WriteLine("[{0,7}ms] send {1}", _clock.ElapsedMilliseconds, command);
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

    /// <summary>
    /// Waits for the target to print a line containing the given text. Contains, not
    /// StartsWith: the target reports both values on one line. The whole captured output is
    /// searched, not just what arrived after the call: a fast target can print the answer
    /// before the wait starts, and every needle here names a value the run reaches once.
    /// </summary>
    private static bool WaitForLine(string needle)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(6);

        while (DateTime.UtcNow < deadline)
        {
            lock (_output)
            {
                for (int i = 0; i < _output.Count; i++)
                    if (_output[i].IndexOf(needle, StringComparison.Ordinal) >= 0)
                        return true;
            }
            Thread.Sleep(50);
        }

        // A timeout is almost always "the command never reached the target", so show what
        // the target did say; otherwise the CI log only proves the expectation failed.
        Console.WriteLine("  (timeout at {0}ms waiting for \"{1}\"; last target output:)",
                          _clock.ElapsedMilliseconds, needle);
        lock (_output)
        {
            int first = Math.Max(0, _output.Count - 8);
            for (int i = first; i < _output.Count; i++)
                Console.WriteLine("    | " + _output[i]);
            if (_output.Count == 0) Console.WriteLine("    | (no output captured)");
        }
        return false;
    }

    private static void Check(bool condition, string what)
    {
        Console.WriteLine((condition ? "  PASS  " : "  FAIL  ") + what);
        if (!condition) _failures++;
    }
}
