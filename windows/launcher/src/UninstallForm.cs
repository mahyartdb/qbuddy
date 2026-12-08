using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WorkBuddyLauncher
{
    /// Uninstall wizard: confirm, removal progress, done. Cleanup stops the service, removes shortcuts and registry entries, and deletes this exe after the window closes.
    internal sealed class UninstallForm : WizardForm
    {
        private readonly string _installDir;
        private readonly Panel _pageConfirm;
        private readonly Panel _pageProgress;
        private readonly Panel _pageDone;

        private Label _lblDir;
        private CheckBox _chkKeepData;
        private ProgressBar _progress;
        private Label _lblStatus;
        private Label _lblDone;

        private int _pageIndex;
        private int _totalFiles;
        private int _failedFiles;
        private int _keptFiles;
        private string[] _keptSamples = new string[0];
        private bool _keepData;

        public UninstallForm()
            : base("Uninstall " + LauncherPaths.AppName, "WorkBuddy Manager Uninstall Wizard")
        {
            _installDir = Path.GetDirectoryName(Application.ExecutablePath);

            _pageConfirm = MakePage();
            _pageProgress = MakePage();
            _pageDone = MakePage();

            BuildConfirmPage();
            BuildProgressPage();
            BuildDonePage();

            ShowPage(_pageConfirm);
            UpdateNav();
        }

        private void BuildConfirmPage()
        {
            MakePageTitle(_pageConfirm, "Uninstall " + LauncherPaths.AppName, 32);
            MakePageText(_pageConfirm, "Program files will be removed from this folder:", 78, 22);

            _lblDir = new Label();
            _lblDir.Text = _installDir;
            _lblDir.ForeColor = SystemColors.GrayText;
            _lblDir.AutoEllipsis = true;
            _lblDir.SetBounds(28, 102, ContentWidth - 56, 22);
            _pageConfirm.Controls.Add(_lblDir);

            _chkKeepData = new CheckBox();
            _chkKeepData.Text = "Keep data (accounts, settings, logs)";
            _chkKeepData.SetBounds(28, 148, 320, 24);
            _pageConfirm.Controls.Add(_chkKeepData);

            MakePageText(_pageConfirm,
                "Clear the box to delete all files and data as well; this cannot be undone.",
                182, 22).ForeColor = SystemColors.GrayText;
        }

        private void BuildProgressPage()
        {
            MakePageTitle(_pageProgress, "Uninstalling " + LauncherPaths.AppName, 28);
            MakePageText(_pageProgress, "Removing files, please wait…", 66, 24);

            _progress = new ProgressBar();
            _progress.SetBounds(28, 116, ContentWidth - 56, 22);
            _pageProgress.Controls.Add(_progress);

            _lblStatus = MakePageText(_pageProgress, string.Empty, 150, 60);
            _lblStatus.AutoEllipsis = true;
        }

        private void BuildDonePage()
        {
            MakePageTitle(_pageDone, "Uninstall Complete", 36);
            _lblDone = MakePageText(_pageDone, string.Empty, 84, 120);
        }

        private void UpdateNav()
        {
            BackButton.Visible = false;
            NextButton.Visible = _pageIndex != 1;
            BtnCancel.Visible = _pageIndex != 1;
            NextButton.Text = _pageIndex == 0 ? "Uninstall(&U)" : "Finish(&F)";
            if (_pageIndex == 1)
            {
                NextButton.Visible = false; // No input while cleaning up
            }
        }

        protected override void OnBack()
        {
        }

        protected override void OnNext()
        {
            PayloadInstaller.Diag("Uninstall OnNext pageIndex=" + _pageIndex);
            if (_pageIndex == 0)
            {
                StartUninstall();
                return;
            }
            if (_pageIndex == 2)
            {
                ScheduleSelfRemovalAndExit();
            }
        }

        private void StartUninstall()
        {
            PayloadInstaller.Diag("StartUninstall looksInstalled=" + LauncherPaths.LooksInstalled(_installDir));
            if (!LauncherPaths.LooksInstalled(_installDir))
            {
                MessageBox.Show(this,
                    "WorkBuddy Manager was not found in this install directory.\nRun Uninstall WorkBuddy Manager from the Start Menu or the install directory.",
                    "Uninstall", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string message = "Uninstall " + LauncherPaths.AppName + "?";
            message += _chkKeepData.Checked
                ? "\n\nData files (accounts, settings, logs) will be kept in the install directory."
                : "\n\nAll files and data will be deleted. This cannot be undone.";
            if (MessageBox.Show(this, message, "Uninstall", MessageBoxButtons.YesNo, MessageBoxIcon.Warning)
                != DialogResult.Yes)
            {
                PayloadInstaller.Diag("user declined the confirmation");
                return;
            }
            PayloadInstaller.Diag("confirmed keepData=" + _chkKeepData.Checked);

            _keepData = _chkKeepData.Checked;
            _pageIndex = 1;
            ShowPage(_pageProgress);
            UpdateNav();

            Task.Factory.StartNew(delegate { DoUninstall(); })
                .ContinueWith(delegate(Task task)
                {
                    if (task.IsFaulted)
                    {
                        MessageBox.Show(this, "Uninstall did not finish: " + task.Exception.GetBaseException().Message,
                            "Uninstall", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        _lblStatus.Text = "Uninstall did not finish. Close this window and try again.";
                        _pageIndex = 2;
                        ShowPage(_pageDone);
                        _lblDone.Text = "Uninstall did not finish: " + task.Exception.GetBaseException().Message;
                        UpdateNav();
                        return;
                    }
                    _pageIndex = 2;
                    ShowPage(_pageDone);
                    UpdateNav();
                    ShowDoneSummary();
                }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void ShowDoneSummary()
        {
            string done = LauncherPaths.AppName + " has been uninstalled.";
            if (_keepData) { done += "\n\nKept data files are in:\n" + _installDir; }
            if (_failedFiles > 0)
            {
                done += "\n\n" + _failedFiles + " file(s) could not be deleted (possibly in use). Restart, then delete this folder manually.";
            }
            if (_keptFiles > 0)
            {
                done += "\n\nThe folder also holds " + _keptFiles + " file(s) that belong to **other programs**; they were left untouched:";
                foreach (string sample in _keptSamples) { done += "\n  · " + sample; }
                if (_keptFiles > _keptSamples.Length) { done += "\n  · …and more"; }
            }
            _lblDone.Text = done;
        }

        /// Runs the cleanup on a background thread (except self-removal, which must run last, after the window closes).
        private void DoUninstall()
        {
            Report("Closing the launcher window…");
            Maintenance.CloseRunningLauncher();

            Report("Stopping running services…");
            Maintenance.StopServices(_installDir);

            Report("Removing shortcuts and registry entries…");
            Maintenance.RemoveShortcutsAndRegistry();
            // Autostart lives in HKCU Run, outside the install manifest, so uninstall clears it separately. Only the
            // value pointing into this install directory is removed, so another installation of the same user keeps its entry.
            Autostart.DisableIfOwned(_installDir);

            _totalFiles = Maintenance.CountFiles(_installDir);
            _progress.Maximum = Math.Max(_totalFiles, 1);
            Report("Deleting project files (" + _totalFiles + " in total)…");
            Maintenance.DeletionReport report = Maintenance.DeleteProgramFiles(_installDir, _keepData,
                Application.ExecutablePath,
                delegate(int done, int total, string name)
                {
                    _progress.Maximum = Math.Max(total, 1);
                    _progress.Value = Math.Min(done, Math.Max(total, 1));
                    _lblStatus.Text = "Deleting project files (" + done + " of " + Math.Max(total, 1) + ")…";
                });
            if (report.Refused != null)
            {
                // Not this program\'s install directory: nothing was deleted, so say exactly that (the issue #178 guard)
                throw new InvalidOperationException(report.Refused);
            }
            _failedFiles = report.Failed;
            _keptFiles = report.KeptFiles;
            _keptSamples = report.KeptSamples.ToArray();
        }

        /// Self-removal: renames this exe (a running exe cannot be deleted) and has cmd delete it once the process exits.
        private void ScheduleSelfRemovalAndExit()
        {
            string self = Application.ExecutablePath;
            string renamed = self;
            try
            {
                string oldPath = self + ".old";
                File.Move(self, oldPath);
                renamed = oldPath;
            }
            catch { }

            try
            {
                // Retry in a loop until this process has really exited before deleting (ping is only a pause, about 2 minutes at most).
                // A single del misses when the process takes more than 1 second to exit and leaves the .old file behind.
                // rmdir fails on its own when the directory is not empty, so keep-data mode never removes it by mistake.
                string arguments = "/c for /l %i in (1,1,60) do @(del /f /q \"" + renamed + "\" 2>nul& if not exist \"" + renamed + "\" (rmdir \"" + _installDir + "\" 2>nul& exit)& ping -n 2 127.0.0.1 >nul)";
                var psi = new ProcessStartInfo("cmd.exe", arguments);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                Process.Start(psi);
            }
            catch { }

            Application.Exit();
        }

        private void Report(string status)
        {
            BeginInvokeSafe(delegate { _lblStatus.Text = status; });
        }

        private void BeginInvokeSafe(Action action)
        {
            if (!IsHandleCreated || IsDisposed) { return; }
            try { BeginInvoke(action); }
            catch { }
        }
    }
}
