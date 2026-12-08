using System;
using System.Drawing;
using System.Windows.Forms;

namespace WorkBuddyLauncher
{
    /// Window and tray icon, extracted from the exe itself (web icon embedded at build time).
    internal static class AppIcon
    {
        private static Icon _icon;

        public static Icon Value
        {
            get
            {
                if (_icon == null)
                {
                    try { _icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
                    catch { }
                    if (_icon == null) { _icon = SystemIcons.Application; }
                }
                return _icon;
            }
        }
    }
}
