using System;
using System.Runtime.InteropServices;
using System.Threading;

/// <summary>
/// A player record laid out in memory the way a game would: related fields adjacent, so
/// finding one by scanning puts the others within a few slots. Sequential layout with
/// Pack=4 keeps the offsets predictable for the nearby-values probe.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct PlayerStats
{
    public int Health;      // +0
    public int MaxHealth;   // +1 slot
    public int Ammo;        // +2 slots
    public int MaxAmmo;     // +3 slots
    public int Gold;        // +4 slots
}

/// <summary>
/// Verification target for Game Master. Holds an int, a float and a player record in
/// static storage (so they live in writable memory) and reports them so a scan can be
/// checked end-to-end without launching a real game.
/// </summary>
internal static class DummyTarget
{
    private static int   _intValue   = 1000;
    private static float _floatValue = 100.5f;
    private static volatile bool _running = true;

    // Set by the harness: prefixes each report with milliseconds since start, so a log
    // shows when a command was actually applied rather than only when it was sent.
    private static readonly bool _trace =
        Environment.GetEnvironmentVariable("DUMMYTARGET_TRACE") == "1";
    private static readonly System.Diagnostics.Stopwatch _clock =
        System.Diagnostics.Stopwatch.StartNew();

    // Pinned so the neighbourhood stays put while the scanner walks it -- a moving GC
    // heap would invalidate an address between the scan and the read.
    private static readonly PlayerStats[] _statsHolder = new PlayerStats[1];
    private static GCHandle _statsPin;

    /// <summary>Address of the record, printed so a probe can go straight to it.</summary>
    private static IntPtr StatsAddress
    {
        get { return _statsPin.AddrOfPinnedObject(); }
    }

    private static void Main()
    {
        _statsHolder[0].Health    = 75;
        _statsHolder[0].MaxHealth = 100;
        _statsHolder[0].Ammo      = 30;
        _statsHolder[0].MaxAmmo   = 120;
        _statsHolder[0].Gold      = 4200;
        _statsPin = GCHandle.Alloc(_statsHolder, GCHandleType.Pinned);

        Console.WriteLine("DummyTarget - scan practice target  (pid {0})",
                          System.Diagnostics.Process.GetCurrentProcess().Id);
        Console.WriteLine("  +  int +1        -  int -1");
        Console.WriteLine("  ]  float +1.5    [  float -1.5");
        Console.WriteLine("  p  print now     q  quit");
        Console.WriteLine("stats at {0:X}  (health maxhealth ammo maxammo gold)",
                          StatsAddress.ToInt64());
        Console.WriteLine();

        Thread printer = new Thread(PrintLoop);
        printer.IsBackground = true;
        printer.Start();

        // When stdin is redirected (test harness) accept the same commands one per line,
        // so the scan/filter/write loop can be driven without a keyboard.
        bool redirected = Console.IsInputRedirected;

        while (_running)
        {
            char c;
            if (redirected)
            {
                string line = Console.ReadLine();
                if (line == null) break;
                line = line.Trim();
                if (line.Length == 0) continue;
                c = line[0];
            }
            else
            {
                c = Console.ReadKey(true).KeyChar;
            }

            switch (c)
            {
                case '+': _intValue++; if (_trace) TraceCommand(c); Print(); break;
                case '-': _intValue--; if (_trace) TraceCommand(c); Print(); break;
                case ']': _floatValue += 1.5f; if (_trace) TraceCommand(c); Print(); break;
                case '[': _floatValue -= 1.5f; if (_trace) TraceCommand(c); Print(); break;
                case 'p': Print(); break;
                case 's': PrintStats(); break;
                case 'q': _running = false; break;
            }
        }
    }

    /// <summary>Reprints periodically so a frozen value is visible without pressing a key.</summary>
    private static void PrintLoop()
    {
        while (_running)
        {
            Thread.Sleep(1000);
            Print();
        }
    }

    private static void PrintStats()
    {
        Console.WriteLine("stats: health={0} maxhealth={1} ammo={2} maxammo={3} gold={4}",
                          _statsHolder[0].Health, _statsHolder[0].MaxHealth,
                          _statsHolder[0].Ammo, _statsHolder[0].MaxAmmo,
                          _statsHolder[0].Gold);
    }

    private static void Print()
    {
        string line = string.Format("int = {0}    float = {1}", _intValue, _floatValue);
        if (_trace) line = string.Format("[{0,7}ms] ", _clock.ElapsedMilliseconds) + line;
        Console.WriteLine(line);
    }

    private static void TraceCommand(char c)
    {
        Console.WriteLine("[{0,7}ms] applied '{1}'    (int now {2})",
                          _clock.ElapsedMilliseconds, c, _intValue);
    }
}
