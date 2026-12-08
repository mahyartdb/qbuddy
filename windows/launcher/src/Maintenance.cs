using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WorkBuddyLauncher
{
    /// Cleanup and registration shared by install and uninstall: the old-program cleanup before an overwrite
    /// install and the service stop and leftover removal at uninstall both go through here, so the two stay consistent.
    internal static class Maintenance
    {
        /// Keep-data allow list (relative to the install root; both overwrite install and "keep data" uninstall skip these).
        public static readonly string[] KeepPaths = { ".env", "data", "upstream\\auths", "upstream\\config.json" };

        /// Closes the running control window (WorkBuddyManager.exe).
        public static void CloseRunningLauncher()
        {
            foreach (Process process in Process.GetProcessesByName("WorkBuddyManager"))
            {
                try
                {
                    process.CloseMainWindow();
                    if (!process.WaitForExit(3000)) { process.Kill(); process.WaitForExit(3000); }
                }
                catch { }
                finally { process.Dispose(); }
            }
        }

        /// Stops the background service configured in the install directory (service-tools stop, idempotent).
        public static void StopServices(string installDir)
        {
            string serviceTools = Path.Combine(Path.Combine(installDir, "windows"), "service-tools.ps1");
            if (File.Exists(serviceTools))
            {
                ScriptRunner.RunWait(serviceTools, new[] { "stop" });
            }
        }

        /// Removes the desktop / Start Menu shortcuts and the registry uninstall entry (**uninstall**).
        public static void RemoveShortcutsAndRegistry()
        {
            RemoveShortcuts();
            RemoveRegistryEntry();
        }

        /// Removes only the registry uninstall entry.
        ///
        /// **Used by overwrite install**: the shortcut files must stay, because rewriting a same-name .lnk makes Windows
        /// forget the desktop icon positions the user arranged (icons jump after every install).
        /// Repointing is left to PayloadInstaller.EnsureShortcut (rebuilds only when the target changed).
        public static void RemoveRegistryEntry()
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(LauncherPaths.UninstallRegKey, false); }
            catch { }
        }

        /// Removes the desktop / Start Menu shortcuts (uninstall).
        public static void RemoveShortcuts()
        {
            TryDeleteFile(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                LauncherPaths.AppName + ".lnk"));
            string menuDir = LauncherPaths.StartMenuFolder;
            TryDeleteFile(Path.Combine(menuDir, LauncherPaths.AppName + ".lnk"));
            TryDeleteFile(Path.Combine(menuDir, "Uninstall " + LauncherPaths.AppName + ".lnk"));
            try { Directory.Delete(menuDir, false); }
            catch { }
        }

        /// Deletion result: how many were deleted, how many failed and how many were **kept** (not this program\'s files).
        public sealed class DeletionReport
        {
            public int Deleted;
            public int Failed;
            public int KeptFiles;
            public readonly List<string> KeptSamples = new List<string>();
            public string Refused;
        }

        /// Deletes the **program files** in the install directory; keepData skips the allow-listed data, selfExclude is the running exe.
        ///
        /// Deletes only what belongs to this program: entries listed in the `InstallManifest` plus the top-level
        /// directories and files the program creates itself. **Everything else is left alone** and reported as such.
        /// This rule comes from issue #178: uninstall used to wipe the whole install directory, and a user who had
        /// installed into their own `D:\workspace` lost that directory and everything in it.
        ///
        /// Also: the directory must first be recognized as **this program\'s install root** (server\main.py or the manifest
        /// exists), otherwise refuse outright (`Refused` carries the reason), so a stray uninstall elsewhere touches nothing.
        public static DeletionReport DeleteProgramFiles(string installDir, bool keepData, string selfExclude,
            Action<int, int, string> progress)
        {
            var report = new DeletionReport();
            if (!InstallManifest.LooksLikeInstallRoot(installDir))
            {
                report.Refused = "This folder does not look like a " + LauncherPaths.AppName +
                    " install directory (server\\main.py and the install manifest are both missing); nothing was deleted.";
                return report;
            }
            deleted = 0;
            int total = CountFiles(installDir);
            var manifest = InstallManifest.Read(installDir);
            report.Failed = DeleteTree(installDir, string.Empty, keepData, selfExclude,
                manifest, report,
                delegate(int done)
                {
                    if (progress != null) { progress(done, total, string.Empty); }
                });
            report.Deleted = deleted;
            if (progress != null) { progress(total, total, string.Empty); }
            return report;
        }

        private static int deleted;

        private static int DeleteTree(string root, string relative, bool keepData, string selfExclude,
            HashSet<string> manifest, DeletionReport report, Action<int> onProgress)
        {
            int failures = 0;
            string absolute = relative.Length == 0 ? root : Path.Combine(root, relative);

            string[] files;
            try { files = Directory.GetFiles(absolute); }
            catch { return 0; }
            foreach (string file in files)
            {
                string rel = relative.Length == 0 ? Path.GetFileName(file) : relative + "\\" + Path.GetFileName(file);
                if (ShouldKeep(rel, keepData)) { continue; }
                if (!InstallManifest.IsOwned(rel, manifest))
                {
                    // Not this program\'s file: keep it and count it (shown on the uninstall summary page)
                    report.KeptFiles++;
                    if (report.KeptSamples.Count < 5) { report.KeptSamples.Add(rel); }
                    continue;
                }
                if (selfExclude != null &&
                    string.Equals(file, selfExclude, StringComparison.OrdinalIgnoreCase)) { continue; }
                if (!TryDeleteFile(file)) { failures++; }
                deleted++;
                if (deleted % 40 == 0 && onProgress != null) { onProgress(deleted); }
            }

            string[] dirs;
            try { dirs = Directory.GetDirectories(absolute); }
            catch { return failures; }
            foreach (string dir in dirs)
            {
                string rel = relative.Length == 0 ? Path.GetFileName(dir) : relative + "\\" + Path.GetFileName(dir);
                if (ShouldKeep(rel, keepData)) { continue; }
                failures += DeleteTree(root, rel, keepData, selfExclude, manifest, report, onProgress);
                // Delete a directory only when it is really empty; keep it if it holds someone else\'s files
                try
                {
                    if (Directory.GetFileSystemEntries(dir).Length == 0) { Directory.Delete(dir, false); }
                }
                catch { }
            }
            return failures;
        }

        public static bool ShouldKeep(string relative, bool keepData)
        {
            if (!keepData) { return false; }
            string path = relative.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
            foreach (string keep in KeepPaths)
            {
                if (path == keep || path.StartsWith(keep + "\\")) { return true; }
            }
            return false;
        }

        private static bool TryDeleteFile(string path)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try { File.Delete(path); return true; }
                catch { Thread.Sleep(150); }
            }
            return !File.Exists(path);
        }

        public static int CountFiles(string dir)
        {
            int count = 0;
            try
            {
                count += Directory.GetFiles(dir).Length;
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    count += CountFiles(sub);
                }
            }
            catch { }
            return count;
        }

        public static string ReadVersion(string installDir)
        {
            try
            {
                string file = Path.Combine(installDir, ".version");
                if (File.Exists(file)) { return File.ReadAllText(file, Encoding.UTF8).Trim(); }
            }
            catch { }
            return string.Empty;
        }

        /// Registers the uninstall entry shown under Settings -> Apps.
        public static void RegisterUninstallEntry(string target)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(LauncherPaths.UninstallRegKey))
            {
                if (key == null) { return; }
                key.SetValue("DisplayName", LauncherPaths.AppName);
                string version = ReadVersion(target);
                if (version.Length > 0) { key.SetValue("DisplayVersion", version); }
                key.SetValue("Publisher", LauncherPaths.AppName);
                key.SetValue("InstallLocation", target);
                key.SetValue("DisplayIcon", Path.Combine(target, LauncherPaths.AppExeName));
                key.SetValue("UninstallString", "\"" + Path.Combine(target, LauncherPaths.UninstallExeName) + "\"");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }
    }
}
