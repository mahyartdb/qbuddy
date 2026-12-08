using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace WorkBuddyLauncher
{
    /// Reads, writes and validates the admin listen address in .env (WB_MANAGER_HOST / WB_MANAGER_PORT).
    internal static class EnvConfig
    {
        public const string DefaultHost = "127.0.0.1";
        public const int DefaultPort = 7864;

        private static readonly Regex HostLine = new Regex(@"^\s*WB_MANAGER_HOST\s*=\s*(\S+)");
        private static readonly Regex PortLine = new Regex(@"^\s*WB_MANAGER_PORT\s*=\s*(\S+)");

        public static void ReadHostPort(string envPath, out string host, out int port)
        {
            host = DefaultHost;
            port = DefaultPort;
            if (!File.Exists(envPath)) { return; }
            foreach (string line in File.ReadAllLines(envPath, Encoding.UTF8))
            {
                Match m = HostLine.Match(line);
                if (m.Success)
                {
                    host = m.Groups[1].Value;
                    continue;
                }
                m = PortLine.Match(line);
                if (m.Success)
                {
                    int parsed;
                    if (int.TryParse(m.Groups[1].Value, out parsed)) { port = parsed; }
                }
            }
        }

        public static bool TryValidateHost(string host, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(host))
            {
                error = "IP address cannot be empty.";
                return false;
            }
            host = host.Trim();
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) { return true; }
            IPAddress parsed;
            if (!IPAddress.TryParse(host, out parsed))
            {
                error = "Invalid IP address (example: 127.0.0.1, 0.0.0.0 or ::).";
                return false;
            }
            return true;
        }

        public static bool TryValidatePort(string text, out int port, out string error)
        {
            error = null;
            if (!int.TryParse((text ?? string.Empty).Trim(), out port) || port < 1 || port > 65535)
            {
                error = "Port must be an integer between 1 and 65535.";
                return false;
            }
            return true;
        }

        /// Write back to .env: replace existing entries in place, append missing ones, leave the rest untouched.
        public static void WriteHostPort(string envPath, string host, int port)
        {
            var lines = new List<string>();
            if (File.Exists(envPath)) { lines.AddRange(File.ReadAllLines(envPath, Encoding.UTF8)); }

            bool hostSet = false;
            bool portSet = false;
            for (int i = 0; i < lines.Count; i++)
            {
                if (HostLine.IsMatch(lines[i]))
                {
                    lines[i] = "WB_MANAGER_HOST=" + host;
                    hostSet = true;
                }
                else if (PortLine.IsMatch(lines[i]))
                {
                    lines[i] = "WB_MANAGER_PORT=" + port;
                    portSet = true;
                }
            }
            if (!hostSet) { lines.Add("WB_MANAGER_HOST=" + host); }
            if (!portSet) { lines.Add("WB_MANAGER_PORT=" + port); }

            File.WriteAllLines(envPath, lines.ToArray(), new UTF8Encoding(false));
        }

        /// Host used for probing and for opening the browser: normalizes the listen address to one this machine can connect to.
        ///
        /// Wildcard addresses are not connectable: `0.0.0.0` and `::` only mean "bind everything", so
        /// splicing them into a URL gives `http://:::7864`, which does not open. Both map to 127.0.0.1: `::` is
        /// bound dual-stack by server/serve.py (it turns off the Windows v6only default), so IPv4 loopback
        /// always connects.
        ///
        /// Rules:
        ///   · `0.0.0.0` / `*`      → 127.0.0.1
        ///   · `::` / `::0`         → 127.0.0.1 (dual-stack listen, IPv4 reachable)
        ///   · `localhost` / empty  → 127.0.0.1
        ///   · any other IPv6       → wrapped in brackets (required by URLs and HttpWebRequest)
        ///   · any other IPv4       → unchanged
        /// <summary>
        /// True when the listen address is a wildcard that binds every interface.
        ///
        /// Used to annotate the local address in the UI with "listening on all interfaces": otherwise a user who
        /// sees `http://127.0.0.1:7864/` assumes 0.0.0.0 did not take effect (issue #368).
        /// </summary>
        public static bool IsWildcard(string host)
        {
            string bare = StripBrackets((host ?? string.Empty).Trim());
            return bare == "0.0.0.0" || bare == "*" || bare == "::" || bare == "::0";
        }

        public static string ToConnectHost(string host)
        {
            host = (host ?? string.Empty).Trim();
            if (host.Length == 0) { return DefaultHost; }
            string bare = StripBrackets(host);

            if (bare == "0.0.0.0" || bare == "*") { return "127.0.0.1"; }
            if (bare == "::" || bare == "::0") { return "127.0.0.1"; }
            if (string.Equals(bare, "localhost", StringComparison.OrdinalIgnoreCase)) { return "127.0.0.1"; }

            IPAddress parsed;
            if (IPAddress.TryParse(bare, out parsed) && parsed.AddressFamily == AddressFamily.InterNetworkV6)
            {
                // Keep existing brackets instead of wrapping twice
                return host[0] == '[' ? host : "[" + bare + "]";
            }
            return bare;
        }

        /// Strips URL-style brackets as in `[::1]` so the host can be handed to IPAddress.
        public static string StripBrackets(string host)
        {
            host = (host ?? string.Empty).Trim();
            if (host.Length >= 2 && host[0] == '[' && host[host.Length - 1] == ']')
            {
                return host.Substring(1, host.Length - 2);
            }
            return host;
        }

        /// Listen address → IP to trial-bind for the port-in-use check.
        /// A wildcard must map to its matching Any: otherwise "service listens on 0.0.0.0, but we trial-bind
        /// 127.0.0.1" wrongly reports the port as free.
        public static IPAddress ToBindAddress(string host)
        {
            string bare = StripBrackets(host);
            if (bare.Length == 0) { return IPAddress.Loopback; }
            if (bare == "0.0.0.0" || bare == "*") { return IPAddress.Any; }
            if (bare == "::" || bare == "::0") { return IPAddress.IPv6Any; }
            if (string.Equals(bare, "localhost", StringComparison.OrdinalIgnoreCase)) { return IPAddress.Loopback; }
            IPAddress parsed;
            if (IPAddress.TryParse(bare, out parsed)) { return parsed; }
            return IPAddress.Loopback;
        }
    }
}
