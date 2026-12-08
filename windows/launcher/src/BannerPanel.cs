using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace WorkBuddyLauncher
{
    /// Blue gradient header with title and subtitle, shared by the wizard and control windows.
    internal sealed class BannerPanel : Panel
    {
        private readonly Label _title = new Label();
        private readonly Label _subtitle = new Label();

        public BannerPanel(string title, string subtitle, int height)
        {
            Dock = DockStyle.Top;
            Height = height;

            // Before the panel is parented to a form, Font falls back to a default; take the
            // system message-box font so the banner text matches the page body
            FontFamily uiFamily = SystemFonts.MessageBoxFont.FontFamily;

            _title.BackColor = Color.Transparent;
            _title.ForeColor = Color.White;
            _title.Font = new Font(uiFamily, 12.5f, FontStyle.Bold);
            _title.SetBounds(24, (height - 44) / 2, Width, 26);
            _title.Text = title;
            Controls.Add(_title);

            _subtitle.BackColor = Color.Transparent;
            _subtitle.ForeColor = Color.FromArgb(222, 240, 253);
            _subtitle.Font = new Font(uiFamily, 9f);
            _subtitle.SetBounds(_title.Left, _title.Bottom + 2, Width, 18);
            _subtitle.Text = subtitle;
            Controls.Add(_subtitle);

            Resize += delegate
            {
                _title.Width = Width - _title.Left - 16;
                _subtitle.Width = _title.Width;
            };
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var brush = new LinearGradientBrush(ClientRectangle,
                Color.FromArgb(56, 114, 176), Color.FromArgb(118, 172, 222),
                LinearGradientMode.Horizontal))
            {
                e.Graphics.FillRectangle(brush, ClientRectangle);
            }
        }
    }
}
