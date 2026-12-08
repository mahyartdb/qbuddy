using System;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WorkBuddyLauncher
{
    /// Autostart: writes the current user's Run key (HKCU, no admin rights needed).
    ///
    /// Why HKCU rather than a scheduled task or a service:
    ///   · the launcher only has to come up in the tray after logon, with no need for SYSTEM rights;
    ///   · a scheduled task shows up in Task Scheduler and is left behind if uninstall forgets it;
    ///   · the launcher is a per-user program with a per-user lifetime.
    ///
    /// The value looks like: `"C:\...\WorkBuddyManager.exe" --tray`. Program recognizes the silent
    /// argument and keeps the main window hidden (see MainForm.SetVisibleCore), leaving only the tray icon.
    internal static class Autostart
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "WorkBuddyManager";

        /// Silent start argument: no main window, tray icon only.
        public const string SilentArgument = "--tray";

        /// Value written to the registry: quoted executable path + silent argument.
        public static string CommandLine()
        {
            return "\"" + Application.ExecutablePath + "\" " + SilentArgument;
        }

        /// Whether this particular installation has autostart enabled.
        ///
        /// **The path must be checked**: both the preferences file and the registry value are per user, so
        /// a second installation on the same machine (e.g. a test build) must not show as enabled.
        public static bool IsEnabled()
        {
            string value = ReadValue();
            return !String.IsNullOrEmpty(value) &&
                value.IndexOf(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static void Enable()
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (key == null)
                {
                    throw new InvalidOperationException(
                        "Cannot write the current user's startup entry (HKCU\\" + RunKey + "）。");
                }
                key.SetValue(ValueName, CommandLine(), RegistryValueKind.String);
            }
        }

        public static void Disable()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (key != null) { key.DeleteValue(ValueName, false); }
                }
            }
            catch
            {
                // A failed delete must not block uninstall: once the files are gone the user can still turn it off
                // by hand under Settings -> Apps -> Startup (Windows 11 lists Run entries there).
            }
        }

        /// Uninstall cleanup: deletes the value only if it **points into this install directory**, because
        /// the same user may have another installation whose startup entry must stay.
        public static void DisableIfOwned(string installDir)
        {
            if (String.IsNullOrEmpty(installDir)) { return; }
            try
            {
                string dir = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string value = ReadValue();
                if (String.IsNullOrEmpty(value)) { return; }
                if (value.IndexOf(dir, StringComparison.OrdinalIgnoreCase) < 0) { return; }
                Disable();
            }
            catch { }
        }

        private static string ReadValue()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, false))
                {
                    return key == null ? null : key.GetValue(ValueName) as string;
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
