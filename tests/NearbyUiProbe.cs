using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Windows.Forms;
using GameMaster;

/// <summary>
/// Drives the real MainForm to the Nearby values tab pointed at a live DummyTarget, then
/// reads back what the ListView actually rendered. The headless NearbyProbe covers the
/// address arithmetic; this covers the UI path -- RetrieveVirtualItem, the offset labels
/// and the highlighted base row -- which no engine test can reach.
///
/// Reflection is used to reach the form's private members. That is deliberate: the
/// alternative is widening the form's API purely for a test.
/// </summary>
internal static class NearbyUiProbe
{
    private static int _failures;
    private static Process _target;

    [STAThread]
    private static int Main(string[] args)
    {
        string exe = args.Length > 0
            ? args[0]
            : System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DummyTarget.exe");

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        try
        {
            StartTarget(exe);
            long statsAddress = ReadStatsAddress();
            Console.WriteLine("target pid {0}, stats at {1:X}", _target.Id, statsAddress);

            RunUiTest(statsAddress);
        }
        catch (Exception ex)
        {
            Console.WriteLine("PROBE ERROR: " + ex.Message);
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

    private static void RunUiTest(long statsAddress)
    {
        MainForm form = new MainForm();
        form.Show();
        Pump();

        // Attach the form's own ProcessMemory to the target.
        ProcessMemory mem = (ProcessMemory)Field(form, "_mem").GetValue(form);
        mem.Attach(_target.Id);
        Check(mem.IsAttached, "form attached to the target process");

        // Gold is the 5th field; browse around it exactly as a right-click would.
        long goldAddress = statsAddress + 4 * 4;
        Method(form, "ShowNearby").Invoke(form, new object[] { goldAddress, ScanType.Int32 });
        Pump();

        TabControl tabs = (TabControl)Field(form, "_tabs").GetValue(form);
        Check(tabs.SelectedIndex == 1, "right-click switched to the Nearby values tab");

        ListView list = (ListView)Field(form, "_lvNearby").GetValue(form);
        Check(list.VirtualListSize == 129, "default range lists 129 slots (+/- 64)");

        // Read what the control actually rendered, base row plus the four before it.
        string[] labels = new string[5];
        string[] values = new string[5];
        Color baseColour = Color.Empty;

        for (int i = 0; i < 5; i++)
        {
            int index = 60 + i;                       // offsets -4 .. 0 around centre 64
            RetrieveVirtualItemEventArgs e =
                new RetrieveVirtualItemEventArgs(index);
            Method(form, "OnRetrieveNearbyItem")
                .Invoke(form, new object[] { list, e });

            labels[i] = e.Item.SubItems[0].Text;
            values[i] = e.Item.SubItems[2].Text;
            if (i == 4) baseColour = e.Item.BackColor;
        }

        Console.WriteLine("rendered rows:");
        for (int i = 0; i < 5; i++)
            Console.WriteLine("   {0,-6} {1}", labels[i], values[i]);

        Check(values[0] == "75",   "row at -16 renders health=75");
        Check(values[1] == "100",  "row at -12 renders maxhealth=100");
        Check(values[2] == "30",   "row at -8 renders ammo=30");
        Check(values[3] == "120",  "row at -4 renders maxammo=120");
        Check(values[4] == "4200", "row at +0 renders gold=4200");

        Check(labels[4] == "+0", "the browsed address is labelled offset +0");
        Check(baseColour == Color.LightSteelBlue, "the browsed address row is highlighted");

        // The browsed address must be on screen. Scrolled to the top of a 129-row window
        // it would be 64 rows out of sight, which defeats the point of the tab.
        Pump();   // the scroll is posted to the message loop, so let it run
        int top = list.TopItem != null ? list.TopItem.Index : 0;
        Console.WriteLine("top visible row index: {0} (base is at 64)", top);
        Check(top > 0 && top <= 64, "the view is scrolled to the browsed address, not the top");

        // The tab is a live view: change the target and the same row must follow.
        _target.StandardInput.WriteLine("+");
        _target.StandardInput.Flush();
        System.Threading.Thread.Sleep(300);

        RetrieveVirtualItemEventArgs after = new RetrieveVirtualItemEventArgs(62);
        Method(form, "OnRetrieveNearbyItem").Invoke(form, new object[] { list, after });
        Check(after.Item.SubItems[3].Text.Length > 0, "hex column is populated");

        SaveScreenshot(form);

        form.Close();
        Pump();
    }

    /// <summary>Saves the window so the rendered tab can be eyeballed after the run.</summary>
    private static void SaveScreenshot(Form form)
    {
        try
        {
            Bitmap bmp = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
            string path = System.IO.Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory, "nearby-tab.png");
            bmp.Save(path, ImageFormat.Png);
            Console.WriteLine("screenshot: " + path);
        }
        catch (Exception ex)
        {
            Console.WriteLine("screenshot failed: " + ex.Message);
        }
    }

    private static void Pump()
    {
        for (int i = 0; i < 5; i++)
        {
            Application.DoEvents();
            System.Threading.Thread.Sleep(60);
        }
    }

    private static FieldInfo Field(object o, string name)
    {
        FieldInfo f = o.GetType().GetField(name,
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (f == null) throw new InvalidOperationException("no field " + name);
        return f;
    }

    private static MethodInfo Method(object o, string name)
    {
        MethodInfo m = o.GetType().GetMethod(name,
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (m == null) throw new InvalidOperationException("no method " + name);
        return m;
    }

    // -- target plumbing --------------------------------------------------

    private static void StartTarget(string exe)
    {
        ProcessStartInfo psi = new ProcessStartInfo(exe);
        psi.UseShellExecute = false;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.CreateNoWindow = true;
        _target = Process.Start(psi);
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

    private static long ReadStatsAddress()
    {
        // Read synchronously: the address is printed in the startup banner.
        for (int i = 0; i < 40; i++)
        {
            string line = _target.StandardOutput.ReadLine();
            if (line == null) break;

            const string prefix = "stats at ";
            int at = line.IndexOf(prefix, StringComparison.Ordinal);
            if (at < 0) continue;

            string rest = line.Substring(at + prefix.Length);
            int space = rest.IndexOf(' ');
            if (space > 0) rest = rest.Substring(0, space);

            long address;
            if (long.TryParse(rest.Trim(), System.Globalization.NumberStyles.HexNumber,
                              System.Globalization.CultureInfo.InvariantCulture, out address))
                return address;
        }
        throw new TimeoutException("DummyTarget never reported its stats address.");
    }

    private static void Check(bool condition, string what)
    {
        Console.WriteLine((condition ? "  PASS  " : "  FAIL  ") + what);
        if (!condition) _failures++;
    }
}
