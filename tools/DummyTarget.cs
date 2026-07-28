using System;
using System.Threading;

/// <summary>
/// Verification target for Game Master. Holds one int and one float in static fields
/// (so they live in writable memory) and reports them so a scan can be checked
/// end-to-end without launching a real game.
/// </summary>
internal static class DummyTarget
{
    private static int   _intValue   = 1000;
    private static float _floatValue = 100.5f;
    private static volatile bool _running = true;

    private static void Main()
    {
        Console.WriteLine("DummyTarget - scan practice target  (pid {0})",
                          System.Diagnostics.Process.GetCurrentProcess().Id);
        Console.WriteLine("  +  int +1        -  int -1");
        Console.WriteLine("  ]  float +1.5    [  float -1.5");
        Console.WriteLine("  p  print now     q  quit");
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
                case '+': _intValue++; Print(); break;
                case '-': _intValue--; Print(); break;
                case ']': _floatValue += 1.5f; Print(); break;
                case '[': _floatValue -= 1.5f; Print(); break;
                case 'p': Print(); break;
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

    private static void Print()
    {
        Console.WriteLine("int = {0}    float = {1}", _intValue, _floatValue);
    }
}
