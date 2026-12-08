using System;
using System.Drawing;
using System.Windows.Forms;

namespace WorkBuddyLauncher
{
    /// Shown on close (X): minimize to tray / exit / cancel, with a "remember" checkbox.
    internal sealed class CloseDialog : Form
    {
        private readonly CheckBox _chkRemember;

        /// Remember-choice checkbox state (Yes=minimize, No=exit, Cancel=cancel).
        public bool RememberChoice
        {
            get { return _chkRemember.Checked; }
        }

        public CloseDialog()
        {
            Text = "Close " + LauncherPaths.AppName;
            Icon = AppIcon.Value;
            Font = SystemFonts.MessageBoxFont;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(400, 156);

            var label = new Label();
            label.Text = "What should happen when you close this window?";
            label.SetBounds(16, 16, 370, 22);
            Controls.Add(label);

            var btnMinimize = new Button();
            btnMinimize.Text = "Minimize to Tray";
            btnMinimize.SetBounds(16, 50, 150, 30);
            btnMinimize.DialogResult = DialogResult.Yes;
            Controls.Add(btnMinimize);

            var btnExit = new Button();
            btnExit.Text = "Exit Launcher";
            btnExit.SetBounds(174, 50, 110, 30);
            btnExit.DialogResult = DialogResult.No;
            Controls.Add(btnExit);

            var btnCancel = new Button();
            btnCancel.Text = "Cancel";
            btnCancel.SetBounds(292, 50, 90, 30);
            btnCancel.DialogResult = DialogResult.Cancel;
            Controls.Add(btnCancel);

            _chkRemember = new CheckBox();
            _chkRemember.Text = "Remember my choice; do not ask again";
            _chkRemember.SetBounds(16, 96, 370, 22);
            Controls.Add(_chkRemember);

            var hint = new Label();
            hint.Text = "Project services keep running in the background.";
            hint.ForeColor = SystemColors.GrayText;
            hint.SetBounds(16, 122, 370, 20);
            Controls.Add(hint);

            AcceptButton = btnMinimize;
            CancelButton = btnCancel;
        }
    }
}
