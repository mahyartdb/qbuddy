using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace WorkBuddyLauncher
{
    /// Runs a PowerShell script (prepare.ps1 / service-tools.ps1) asynchronously; output lines and the exit code are reported through callbacks.
    internal sealed class ScriptRunner
    {
        private Process _process;

        public bool IsRunning
        {
            get
            {
                try { return _process != null && !_process.HasExited; }
                catch { return false; }
            }
        }

        public void Run(string scriptPath, string[] scriptArgs, Action<string> onLine, Action<int> onExit)
        {
            if (IsRunning) { return; }

            var process = new Process();
            process.StartInfo = BuildStartInfo(scriptPath, scriptArgs, true);
            process.EnableRaisingEvents = true;
            process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
            {
                if (e.Data != null && onLine != null) { onLine(e.Data); }
            };
            process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
            {
                if (e.Data != null && onLine != null) { onLine(e.Data); }
            };
            process.Exited += delegate
            {
                int code = -1;
                try { code = process.ExitCode; }
                catch { }
                if (onExit != null) { onExit(code); }
            };

            _process = process;
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        /// Runs a script and waits for it (short flows such as uninstall); returns the exit code.
        public static int RunWait(string scriptPath, string[] scriptArgs)
        {
            using (Process process = Process.Start(BuildStartInfo(scriptPath, scriptArgs, false)))
            {
                if (process == null) { return -1; }
                process.WaitForExit();
                return process.ExitCode;
            }
        }

        private static ProcessStartInfo BuildStartInfo(string scriptPath, string[] scriptArgs, bool redirect)
        {
            var args = new StringBuilder();
            args.Append("-NoProfile -ExecutionPolicy Bypass -File \"").Append(scriptPath).Append("\"");
            if (scriptArgs != null)
            {
                foreach (string arg in scriptArgs) { args.Append(" \"").Append(arg).Append("\""); }
            }

            var psi = new ProcessStartInfo();
            psi.FileName = "powershell.exe";
            psi.Arguments = args.ToString();
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            if (redirect)
            {
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                // Windows PowerShell 5.1 writes a pipe in the **console output code page**: GBK (the OEM code page)
                // on Chinese Windows by default, but UTF-8 once the system option "Beta: Use Unicode UTF-8 for worldwide
                // language support" is on (the situation in issue #306). So decode with the Console.OutputEncoding code page
                // rather than the OEM code page directly: the latter garbles Chinese on a UTF-8 system.
                psi.StandardOutputEncoding = ConsoleOutputEncoding();
                psi.StandardErrorEncoding = ConsoleOutputEncoding();
            }
            return psi;
        }

        /// The current console\'s output encoding.
        ///
        /// Uses `Console.OutputEncoding` (what PowerShell writes the pipe with), not
        /// `CultureInfo.CurrentCulture.TextInfo.OEMCodePage`:
        ///   · Chinese Windows defaults to OEM 936 (GBK), matching PowerShell;
        ///   · with "Unicode UTF-8 worldwide language support" on, the console switches to 65001 (UTF-8) and
        ///     ///     decoding as GBK produces garbage (issue #306).
        /// When it cannot be read (started without a console) it falls back to the OEM code page, the old behavior.
        private static Encoding ConsoleOutputEncoding()
        {
            try
            {
                return Console.OutputEncoding;
            }
            catch
            {
                return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            }
        }
    }

    /// Checks /api/healthz to tell whether the panel service is ready.
    internal static class HealthProbe
    {
        public static bool Check(string connectHost, int port, int timeoutMs)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(
                    "http://" + connectHost + ":" + port + "/api/healthz");
                request.Timeout = timeoutMs;
                request.Method = "GET";
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    return response.StatusCode == HttpStatusCode.OK;
                }
            }
            catch
            {
                return false;
            }
        }
    }

    /// Whether the target port is already in use (trial-binds with the listen-equivalent address).
    internal static class PortCheck
    {
        /// Takes the **listen address** (not the connect address): a wildcard must map to its matching Any,
        /// otherwise "service listens on 0.0.0.0 but we trial-bind 127.0.0.1" reports a busy port as free.
        public static bool InUse(string bindHost, int port)
        {
            try
            {
                IPAddress addr = EnvConfig.ToBindAddress(bindHost);
                var listener = new TcpListener(addr, port);
                listener.Start();
                listener.Stop();
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    /// Reads the admin account generated on first start.
    ///
    /// Reads data\\initial-admin-password.txt first (issue #179): the server writes the random password there in
    /// plaintext precisely so it can still be recovered once the log line has rotated away. The log is the
    /// secondary source: err.log is rotated and may have been cleared by hand.
    internal static class InitialCredentials
    {
        public static bool TryExtract(string errLogPath, out string username, out string password)
        {
            username = null;
            password = null;

            if (TryReadPasswordFile(errLogPath, out password))
            {
                username = "admin";
                return true;
            }
            return TryExtractFromLog(errLogPath, out username, out password);
        }

        /// The password file sits next to err.log (both under data\\). No file means the password was changed or
        /// WB_ADMIN_PASSWORD was used; returning false is right in both cases.
        private static bool TryReadPasswordFile(string errLogPath, out string password)
        {
            password = null;
            try
            {
                string dataDir = Path.GetDirectoryName(Path.GetFullPath(errLogPath));
                if (string.IsNullOrEmpty(dataDir)) { return false; }
                string path = Path.Combine(dataDir, "initial-admin-password.txt");
                if (!File.Exists(path)) { return false; }
                string raw;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    raw = reader.ReadToEnd();
                }
                string trimmed = (raw ?? string.Empty).Trim();
                if (trimmed.Length == 0) { return false; }
                password = trimmed;
                return true;
            }
            catch { }
            return false;
        }

        private static bool TryExtractFromLog(string errLogPath, out string username, out string password)
        {
            username = null;
            password = null;
            try
            {
                if (!File.Exists(errLogPath)) { return false; }
                // err.log is held open for writing by uvicorn; open with ReadWrite sharing or get an IOException
                string[] lines;
                using (var stream = new FileStream(errLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    var collected = new List<string>();
                    string line;
                    while ((line = reader.ReadLine()) != null) { collected.Add(line); }
                    lines = collected.ToArray();
                }
                // Search backwards from the end: the log may hold entries from several installs, so take the newest.
                // The Chinese literals below must match the server's log output (server/security.py prints it in
                // Chinese); do not translate them.
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    if (lines[i].IndexOf("已生成初始管理员账号", StringComparison.Ordinal) < 0) { continue; }
                    for (int j = i; j < Math.Min(i + 6, lines.Length); j++)
                    {
                        Match user = Regex.Match(lines[j], @"用户名:\s*(\S+)");
                        if (user.Success) { username = user.Groups[1].Value; }
                        Match pwd = Regex.Match(lines[j], @"密码\s*:\s*(\S+)");
                        if (pwd.Success) { password = pwd.Groups[1].Value; }
                    }
                    if (username != null && password != null) { return true; }
                }
            }
            catch { }
            return false;
        }
    }
}
