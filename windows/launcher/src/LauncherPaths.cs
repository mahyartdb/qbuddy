using System;
using System.IO;

namespace WorkBuddyLauncher
{
    /// Application-wide constants and fixed paths.
    internal static class LauncherPaths
    {
        public const string AppName = "WorkBuddy Manager";
        public const string AppExeName = "WorkBuddyManager.exe";
        public const string UninstallExeName = "Uninstall.exe";
        public const string UninstallRegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WorkBuddyManager";

        /// Embedded payload resource name (csc -resource:payload.zip,payload.zip).
        public const string PayloadResourceName = "payload.zip";

        /// Install marker: a payload member whose presence means the directory holds an installed project.
        private const string InstallMarker = @"server\main.py";

        public static bool LooksInstalled(string dir)
        {
            return !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, InstallMarker));
        }

        public static string DefaultInstallDir
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "WorkBuddyManager");
            }
        }

        /// Project script paths (start/prepare/service-tools etc. live under windows\).
        public static string ScriptPath(string root, string fileName)
        {
            return Path.Combine(Path.Combine(root, "windows"), fileName);
        }

        public static string EnvFilePath(string root)
        {
            return Path.Combine(root, ".env");
        }

        /// Launcher preferences directory (%APPDATA%\WorkBuddyManager).
        public static string AppDataDir
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WorkBuddyManager");
            }
        }

        public static string SettingsFile
        {
            get { return Path.Combine(AppDataDir, "launcher.conf"); }
        }

        public static string DesktopShortcutPath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk");
            }
        }

        /// Start Menu program group (%APPDATA%\Microsoft\Windows\Start Menu\Programs\WorkBuddy Manager).
        public static string StartMenuFolder
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName);
            }
        }
    }
}
