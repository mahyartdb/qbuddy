using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace WorkBuddyLauncher
{
    /// Install manifest: records every file the program laid down, and uninstall (and the cleanup before
    /// an overwrite install) deletes only those, plus the few directories the program creates itself.
    ///
    /// Why it must exist (issue #178, real data loss): uninstall used to **recursively delete everything in
    /// the install directory**. A user picked `D:\workspace` in the wizard, the program was installed right
    /// there, and uninstall wiped all of `D:\workspace` together with the user\'s own files.
    ///
    /// Hence three rules:
    ///   1. ///   1. anything that is neither in the manifest nor in the program\'s own directories/files is **never deleted**;
    ///   2. ///   2. before deleting, confirm the directory **really is this program\'s install root** (server\main.py or the
    ///      ///      manifest exists) and refuse otherwise, so clicking Uninstall elsewhere cannot touch any file;
    ///   3. ///   3. the install root itself is never deleted; an empty directory may remain for the user to remove.
    internal static class InstallManifest
    {
        /// Manifest file name (in the install root; plain text, one relative path per line, human-readable).
        public const string FileName = "WorkBuddyManager.install.txt";

        /// **Top-level directories** the program creates or owns (runtime output lands in these too).
        public static readonly string[] OwnDirs =
        {
            "server", "web", "deploy", "windows", "docs", "upstream", "data", "logs",
            "log", "tmp", ".runtime", ".tools", ".venv",
        };

        /// **Top-level files** the program owns (fallback outside the manifest: logs, markers, launcher, uninstaller).
        public static readonly string[] OwnFiles =
        {
            ".env", ".env.example", ".version", "WorkBuddyManager.exe", "Uninstall.exe",
            "CHANGELOG.md", "README.md", "README.zh.md", "LICENSE", "Dockerfile",
            "docker-compose.yml", FileName, "WorkBuddyManager.exe.old", "Uninstall.exe.old",
        };

        public static bool LooksLikeInstallRoot(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { return false; }
            return File.Exists(Path.Combine(dir, "server", "main.py"))
                || File.Exists(Path.Combine(dir, FileName));
        }

        public static void Write(string installDir, IEnumerable<string> relativePaths)
        {
            var lines = new List<string>();
            foreach (string raw in relativePaths)
            {
                string rel = (raw ?? string.Empty).Replace('/', '\\').Trim().TrimStart('\\');
                if (rel.Length > 0 && !lines.Contains(rel)) { lines.Add(rel); }
            }
            lines.Sort(StringComparer.OrdinalIgnoreCase);
            string text = string.Join("\r\n", lines.ToArray()) + "\r\n";
            File.WriteAllText(Path.Combine(installDir, FileName), text, new UTF8Encoding(false));
        }

        /// Reads the manifest (empty set when missing or corrupt; only OwnDirs/OwnFiles apply then).
        public static HashSet<string> Read(string installDir)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string path = Path.Combine(installDir, FileName);
                if (!File.Exists(path)) { return set; }
                foreach (string line in File.ReadAllLines(path))
                {
                    string rel = line.Replace('/', '\\').Trim().TrimStart('\\');
                    if (rel.Length > 0) { set.Add(rel); }
                }
            }
            catch { }
            return set;
        }

        /// Whether a relative path belongs to this program (i.e. may be deleted).
        public static bool IsOwned(string relative, HashSet<string> manifest)
        {
            string rel = (relative ?? string.Empty).Replace('/', '\\').TrimStart('\\');
            if (rel.Length == 0) { return false; }
            if (manifest != null && manifest.Contains(rel)) { return true; }

            string[] parts = rel.Split('\\');
            string top = parts[0];
            if (parts.Length == 1)
            {
                foreach (string name in OwnFiles)
                {
                    if (string.Equals(top, name, StringComparison.OrdinalIgnoreCase)) { return true; }
                }
                // Top-level logs such as manager.out.log / server.err.log
                if (top.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) { return true; }
                return false;
            }
            foreach (string name in OwnDirs)
            {
                if (string.Equals(top, name, StringComparison.OrdinalIgnoreCase)) { return true; }
            }
            return false;
        }
    }
}
