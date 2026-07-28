using System;
using System.Collections.Generic;
using System.Diagnostics;
using GameMaster;

/// <summary>
/// Checks the service/app split used by the process dropdown: how many processes each
/// mode shows, that known services are hidden, and that windowed apps survive the filter.
/// </summary>
internal static class ProcessListProbe
{
    private static int _failures;

    private static int Main()
    {
        Process[] all = Process.GetProcesses();
        int self = Process.GetCurrentProcess().Id;

        HashSet<int> servicePids = Native.GetServiceProcessIds();
        Console.WriteLine("SCM reports {0} service process id(s)", servicePids.Count);

        List<string> apps = new List<string>();
        List<string> services = new List<string>();
        List<string> windowed = new List<string>();

        for (int i = 0; i < all.Length; i++)
        {
            Process p = all[i];
            try
            {
                if (p.Id == self || p.Id == 0 || p.Id == 4) continue;

                // Same rule the dropdown uses: SCM membership OR session 0.
                bool isService = servicePids.Contains(p.Id) || Native.IsServiceSession(p.Id);
                if (isService) services.Add(p.ProcessName);
                else apps.Add(p.ProcessName);

                if (!isService)
                {
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero)
                            windowed.Add(p.ProcessName + " - " + p.MainWindowTitle);
                    }
                    catch { }
                }
            }
            catch { }
        }

        Console.WriteLine("total processes : {0}", all.Length);
        Console.WriteLine("shown by default: {0}  (apps, session != 0)", apps.Count);
        Console.WriteLine("hidden          : {0}  (services, session 0)", services.Count);
        Console.WriteLine("of those, windowed and sorted to the top: {0}", windowed.Count);

        Console.WriteLine();
        Console.WriteLine("-- windowed apps (what you would see first) --");
        for (int i = 0; i < windowed.Count && i < 12; i++)
            Console.WriteLine("   " + windowed[i]);

        Console.WriteLine();
        Check(services.Count > 0, "some processes are classified as services");
        Check(apps.Count > 0, "some processes are classified as apps");
        Check(services.Count < all.Length, "the filter does not hide everything");
        Check(windowed.Count > 0, "at least one windowed app survives the filter");
        Check(apps.Count < all.Length,
              "default view is smaller than the full list (" + apps.Count + " < " + all.Length + ")");

        // svchost is the canonical service host; it must never show by default.
        // Per-user svchost instances live in the interactive session, so this only
        // passes because the SCM lookup catches what the session check misses.
        Check(!apps.Contains("svchost"), "every svchost is hidden, including per-user ones");
        Check(services.Contains("svchost"), "svchost is classified as a service");

        // Explorer owns the desktop and is always an interactive-session app.
        bool explorerPresent = apps.Contains("explorer") || services.Contains("explorer");
        if (explorerPresent)
            Check(apps.Contains("explorer"), "explorer is classified as an app, not a service");

        Console.WriteLine();
        Console.WriteLine(_failures == 0 ? "ALL CHECKS PASSED" : _failures + " CHECK(S) FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(bool condition, string what)
    {
        Console.WriteLine((condition ? "  PASS  " : "  FAIL  ") + what);
        if (!condition) _failures++;
    }
}
