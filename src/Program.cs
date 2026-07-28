using System;
using System.Windows.Forms;

namespace GameMaster
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // Without SeDebugPrivilege many processes refuse OpenProcess outright.
            // Failure is not fatal -- same-integrity processes still open fine.
            Native.EnableDebugPrivilege();

            Application.Run(new MainForm());
        }
    }
}
