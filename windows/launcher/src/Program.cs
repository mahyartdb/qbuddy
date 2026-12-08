using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace WorkBuddyLauncher
{
    /// Shared entry point for installer, launcher and uninstaller.
    /// One exe fills each role by file name: a copy anywhere else runs as the installer,
    /// WorkBuddyManager.exe in the install directory runs as the control window, Uninstall.exe as the uninstaller.
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // Autostart passes --tray: stay in the tray without showing the main window (issue #269).
            // Must be parsed before MainForm is constructed: visibility is a constructor argument. Showing and
            // then hiding would flash the window at logon.
            bool silent = false;
            foreach (string arg in args)
            {
                if (String.Equals(arg, Autostart.SilentArgument, StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(arg, "--silent", StringComparison.OrdinalIgnoreCase))
                {
                    silent = true;
                }
            }

            // Uninstall mode: Uninstall.exe in the install directory (matched by file name)
            string exeName = Path.GetFileName(Application.ExecutablePath);
            if (exeName.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase))
            {
                Application.Run(new UninstallForm());
                return;
            }

            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);

            // Control mode: the exe sits in an installed project (single instance)
            if (LauncherPaths.LooksInstalled(exeDir))
            {
                bool createdNew = false;
                // A second instance no longer shows an "already running" dialog:
                //   · //   · launched again by hand, it brings the existing window to the front;
                //   · //   · launched silently at logon while an instance exists, it just exits.
                using (var wake = new EventWaitHandle(false, EventResetMode.AutoReset,
                           @"Local\WorkBuddyManagerLauncherWake"))
                using (new Mutex(true, @"Local\WorkBuddyManagerLauncher", out createdNew))
                {
                    if (!createdNew)
                    {
                        if (!silent) { wake.Set(); }
                        return;
                    }
                    Application.Run(new MainForm(exeDir, silent, wake));
                }
                return;
            }

            // Install mode: the setup package double-clicked from anywhere
            Application.Run(new InstallerForm());
        }
    }
}
