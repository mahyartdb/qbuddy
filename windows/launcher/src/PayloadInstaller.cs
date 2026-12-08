using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows.Forms;

namespace WorkBuddyLauncher
{
    /// Extracts and installs the embedded project package (payload.zip).
    internal static class PayloadInstaller
    {
        /// Extracts the embedded payload into the target directory (overwrites files of the same name).
        /// progress receives (entries done, total entries, relative path of the current entry); may be null.
        /// collect: optional; receives the relative paths extracted, which the installer writes into the install manifest.
        public static void ExtractPayload(string targetDir, Action<int, int, string> progress)
        {
            ExtractPayload(targetDir, progress, null);
        }

        public static void ExtractPayload(string targetDir, Action<int, int, string> progress,
            System.Collections.Generic.List<string> collect)
        {
            Diag("ExtractPayload start");
            using (Stream stream = Assembly.GetExecutingAssembly()
                       .GetManifestResourceStream(LauncherPaths.PayloadResourceName))
            {
                if (stream == null)
                {
                    throw new InvalidOperationException("The setup package has no embedded project files (payload.zip); rebuild it with the build script.");
                }
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    int total = archive.Entries.Count;
                    Diag("entry count=" + total);
                    int done = 0;
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        // PowerShell 5.1 ZipFile writes entry names with \ separators (.NET Framework behavior) and
                        // directory entries end in \: normalize to / before testing, or "xx\" is extracted as a file name and hangs
                        string fullName = entry.FullName.Replace('\\', '/');
                        string relative = fullName.Replace('/', Path.DirectorySeparatorChar);
                        string destination = Path.Combine(targetDir, relative);
                        if (fullName.EndsWith("/", StringComparison.Ordinal))
                        {
                            Directory.CreateDirectory(destination);
                        }
                        else
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(destination));
                            entry.ExtractToFile(destination, true);
                            if (collect != null) { collect.Add(relative); }
                        }
                        done++;
                        // A callback per entry floods the UI: report every 25th entry and always the last one
                        if (progress != null && (done % 25 == 0 || done == total))
                        {
                            progress(done, total, relative);
                        }
                    }
                    Diag("loop finished done=" + done);
                }
                Diag("zip disposed");
            }
            Diag("ExtractPayload return");
        }

        /// Diagnostic log for the setup process (%TEMP%\wb-install-diag.log), for troubleshooting.
        internal static void Diag(string message)
        {
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "wb-install-diag.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine);
            }
            catch { }
        }

        /// Copies this exe into the install directory as both the launcher and the uninstaller.
        public static void CopySelf(string installDir)
        {
            string self = Application.ExecutablePath;
            File.Copy(self, Path.Combine(installDir, LauncherPaths.AppExeName), true);
            File.Copy(self, Path.Combine(installDir, LauncherPaths.UninstallExeName), true);
        }

        /// Creates a shortcut through the WScript.Shell COM object.
        public static void CreateShortcut(string lnkPath, string targetPath, string workingDir, string description)
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
            {
                throw new InvalidOperationException("WScript.Shell is missing on this system; cannot create shortcuts.");
            }
            dynamic shell = Activator.CreateInstance(shellType);
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            shortcut.TargetPath = targetPath;
            shortcut.WorkingDirectory = workingDir;
            shortcut.IconLocation = targetPath + ",0";
            shortcut.Description = description;
            shortcut.Save();
        }

        /// Target path an existing shortcut points to; null when the file is missing or cannot be read.
        public static string ReadShortcutTarget(string lnkPath)
        {
            if (!File.Exists(lnkPath)) { return null; }
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) { return null; }
                dynamic shell = Activator.CreateInstance(shellType);
                dynamic shortcut = shell.CreateShortcut(lnkPath);
                string target = shortcut.TargetPath as string;
                return string.IsNullOrEmpty(target) ? null : target;
            }
            catch { return null; }
        }

        /// Whether two paths denote the same file (normalized, case-insensitive).
        private static bool SamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) { return false; }
            try
            {
                return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }

        /// Whether the directory already holds a shortcut, under **any name**, that points to targetExe.
        ///
        /// The user may have renamed the desktop shortcut; it is then not found by its fixed path, and recreating it
        /// would leave two icons. So search by target before creating.
        public static bool ShortcutExistsFor(string directory, string targetExe)
        {
            try
            {
                foreach (string lnk in Directory.GetFiles(directory, "*.lnk"))
                {
                    if (SamePath(ReadShortcutTarget(lnk), targetExe)) { return true; }
                }
            }
            catch { }
            return false;
        }

        /// Makes sure the shortcut exists and points the right way; writes nothing if it already does.
        ///
        /// Why not recreate it blindly: rewriting a same-name .lnk during an overwrite install makes Windows forget the
        /// desktop icon position the user arranged (icon coordinates are tied to the lnk file), so icons jump after install.
        public static void EnsureShortcut(string lnkPath, string targetPath, string workingDir, string description)
        {
            string current = ReadShortcutTarget(lnkPath);
            if (SamePath(current, targetPath)) { return; }
            if (current == null)
            {
                // No lnk under the expected name, but another shortcut in the same directory points there (renamed by the user)
                string dir = Path.GetDirectoryName(lnkPath);
                if (!string.IsNullOrEmpty(dir) && ShortcutExistsFor(dir, targetPath)) { return; }
            }
            CreateShortcut(lnkPath, targetPath, workingDir, description);
        }
    }
}
