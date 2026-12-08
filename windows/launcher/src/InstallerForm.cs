using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WorkBuddyLauncher
{
    /// Setup wizard: welcome, choose location, install progress, done.
    internal sealed class InstallerForm : WizardForm
    {
        private readonly Panel _pageWelcome;
        private readonly Panel _pageLocation;
        private readonly Panel _pageProgress;
        private readonly Panel _pageDone;

        private TextBox _txtDir;
        private CheckBox _chkDesktop;
        private CheckBox _chkStartMenu;
        private Label _lblSpace;
        private ProgressBar _progress;
        private Label _lblProgressTitle;
        private Label _lblStatus;
        private CheckBox _chkLaunch;
        private Label _lblDoneDetail;

        private int _pageIndex;
        private bool _installFailed;
        private bool _isOverwrite;
        private string _installTarget;

        public InstallerForm()
            : base("Install " + LauncherPaths.AppName, "WorkBuddy Manager Setup Wizard · all runtimes built in")
        {
            _pageWelcome = MakePage();
            _pageLocation = MakePage();
            _pageProgress = MakePage();
            _pageDone = MakePage();

            BuildWelcomePage();
            BuildLocationPage();
            BuildProgressPage();
            BuildDonePage();

            ShowPage(_pageWelcome);
            UpdateNav();
        }

        private void BuildWelcomePage()
        {
            MakePageTitle(_pageWelcome, "Welcome to the " + LauncherPaths.AppName + " Setup Wizard", 32);
            MakePageText(_pageWelcome,
                "This wizard guides you through installing " + LauncherPaths.AppName + ".\n\n" +
                "The setup package includes everything needed to run (Python\n" +
                "runtime, upstream gateway and web pages), so it starts right\nafter installation with no other dependencies to install.",
                84, 90);
            MakePageText(_pageWelcome,
                "Close any other running WorkBuddy programs before continuing.\nClick Next to continue.",
                184, 50).ForeColor = SystemColors.GrayText;
        }

        private void BuildLocationPage()
        {
            MakePageTitle(_pageLocation, "Choose Install Location", 28);
            MakePageText(_pageLocation,
                "Setup will install to the folder below. Click Browse to choose another.",
                66, 24);

            var dirLabel = new Label();
            dirLabel.Text = "Folder(&I):";
            dirLabel.SetBounds(28, 124, 76, 22);
            _pageLocation.Controls.Add(dirLabel);

            _txtDir = new TextBox();
            _txtDir.SetBounds(108, 120, 296, 24);
            _txtDir.Text = LauncherPaths.DefaultInstallDir;
            _pageLocation.Controls.Add(_txtDir);

            // Reuse the installed location (InstallLocation from the registry uninstall entry) so an overwrite install needs no typing
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(LauncherPaths.UninstallRegKey))
            {
                if (key != null)
                {
                    string installed = key.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrEmpty(installed) &&
                        Directory.Exists(installed) &&
                        LauncherPaths.LooksInstalled(installed))
                    {
                        _txtDir.Text = installed;
                    }
                }
            }

            var btnBrowse = new Button();
            btnBrowse.Text = "Browse…";
            btnBrowse.SetBounds(412, 119, 64, 26);
            btnBrowse.Click += OnBrowseClick;
            _pageLocation.Controls.Add(btnBrowse);

            _chkDesktop = new CheckBox();
            _chkDesktop.Text = "Add desktop shortcut";
            _chkDesktop.SetBounds(108, 158, 160, 22);
            _chkDesktop.Checked = true;
            _pageLocation.Controls.Add(_chkDesktop);

            _chkStartMenu = new CheckBox();
            _chkStartMenu.Text = "Add Start Menu shortcut";
            _chkStartMenu.SetBounds(276, 158, 190, 22);
            _chkStartMenu.Checked = true;
            _pageLocation.Controls.Add(_chkStartMenu);

            _lblSpace = MakePageText(_pageLocation, string.Empty, 198, 40);
            _lblSpace.ForeColor = SystemColors.GrayText;
        }

        private void BuildProgressPage()
        {
            _lblProgressTitle = MakePageTitle(_pageProgress, "Installing " + LauncherPaths.AppName, 28);
            MakePageText(_pageProgress, "Copying files, please wait…", 66, 24);

            _progress = new ProgressBar();
            _progress.SetBounds(28, 116, ContentWidth - 56, 22);
            _pageProgress.Controls.Add(_progress);

            _lblStatus = MakePageText(_pageProgress, string.Empty, 150, 60);
            _lblStatus.AutoEllipsis = true;
        }

        private void BuildDonePage()
        {
            MakePageTitle(_pageDone, LauncherPaths.AppName + " has been installed", 36);
            _lblDoneDetail = MakePageText(_pageDone, string.Empty, 84, 60);

            _chkLaunch = new CheckBox();
            _chkLaunch.Text = "Launch now: " + LauncherPaths.AppName;
            _chkLaunch.SetBounds(28, 158, 300, 24);
            _chkLaunch.Checked = true;
            _pageDone.Controls.Add(_chkLaunch);
        }

        private void UpdateNav()
        {
            // No navigation while installing. On failure stay on this page with the error: retry in place, or go back and change the folder.
            bool failedOnProgress = _pageIndex == 2 && _installFailed;
            BackButton.Visible = _pageIndex == 1 || failedOnProgress;
            BtnCancel.Visible = _pageIndex != 2 || failedOnProgress;
            NextButton.Visible = _pageIndex != 2 || failedOnProgress;
            BackButton.Text = failedOnProgress ? "Back(&B)" : "< Back(&B)";
            NextButton.Text = failedOnProgress ? "Retry(&R)" :
                (_pageIndex == 3 ? "Finish(&F)" : "Next(&N) >");
            if (_pageIndex == 1) { UpdateSpaceInfo(); }
        }

        protected override void OnBack()
        {
            if (_pageIndex == 2 && _installFailed)
            {
                _pageIndex = 1;
                ShowPage(_pageLocation);
                UpdateNav();
                return;
            }
            if (_pageIndex != 1) { return; }
            _pageIndex = 0;
            ShowPage(_pageWelcome);
            UpdateNav();
        }

        protected override void OnNext()
        {
            switch (_pageIndex)
            {
                case 0:
                    _pageIndex = 1;
                    ShowPage(_pageLocation);
                    UpdateNav();
                    break;
                case 1:
                    if (ValidateLocation()) { StartInstall(); }
                    break;
                case 2:
                    if (_installFailed) { StartInstall(); }
                    break;
                case 3:
                    FinishAndMaybeLaunch();
                    break;
            }
        }

        private void OnBrowseClick(object sender, EventArgs e)
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = "Choose the install folder";
                dialog.SelectedPath = _txtDir.Text.Trim();
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    _txtDir.Text = dialog.SelectedPath;
                }
            }
        }

        /// Resolves the folder the user picked into the **real install root** (see the note in ValidateLocation).
        public static string ResolveInstallTarget(string picked)
        {
            string clean = Path.GetFullPath(picked);
            if (LauncherPaths.LooksInstalled(clean)) { return clean; }
            string leaf = Path.GetFileName(clean.TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar));
            if (string.Equals(leaf, "WorkBuddyManager", StringComparison.OrdinalIgnoreCase))
            {
                return clean;
            }
            return Path.Combine(clean, "WorkBuddyManager");
        }

        private bool ValidateLocation()
        {
            _isOverwrite = false;
            string raw = _txtDir.Text.Trim();
            if (raw.Length == 0)
            {
                MessageBox.Show(this, "Choose an install folder first.", "Install", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            string target;
            try
            {
                target = Path.GetFullPath(raw);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "The folder path is invalid: " + ex.Message, "Install", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            if (File.Exists(target))
            {
                MessageBox.Show(this, "The target is an existing file. Choose a different folder.", "Install",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            // Folder meaning (issue #178): treat the folder the user picked as the **parent** and install into its
            // WorkBuddyManager subfolder. It is used directly only when the picked folder is already this program\'s install
            // folder (overwrite install) or is itself named WorkBuddyManager. The old code installed into the picked folder
            // literally, so someone picked their own D:\workspace and uninstall later deleted that whole folder. Now the
            // worst case is an unfamiliar subfolder; the user\'s folder is never mistaken for the program root.
            target = ResolveInstallTarget(target);

            if (LauncherPaths.LooksInstalled(target))
            {
                string oldVersion = Maintenance.ReadVersion(target);
                string versionText = oldVersion.Length > 0 ? " (version " + oldVersion + ")" : string.Empty;
                // If the service port configured in the target folder is listening, say that setup will stop it
                string runningNote = string.Empty;
                string oldHost;
                int oldPort;
                EnvConfig.ReadHostPort(LauncherPaths.EnvFilePath(target), out oldHost, out oldPort);
                if (HealthProbe.Check(EnvConfig.ToConnectHost(oldHost), oldPort, 800))
                {
                    runningNote = "\n\nThe service is running and will be stopped during setup.";
                }
                DialogResult overwrite = MessageBox.Show(this,
                    "An existing installation was found in this folder: " + LauncherPaths.AppName + versionText + "." + runningNote +
                    "\n\nContinuing removes the old program files, then installs the new version. Personal data (.env, accounts, data) is kept.\nContinue?",
                    "Overwrite Install", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (overwrite != DialogResult.Yes) { return false; }
                _isOverwrite = true;
            }

            if (!HasEnoughSpace(target))
            {
                DialogResult proceed = MessageBox.Show(this,
                    "Less than 300 MB is free on the target drive, so setup may fail. Continue anyway?",
                    "Install", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (proceed != DialogResult.Yes) { return false; }
            }

            _installTarget = target;
            return true;
        }

        private void StartInstall()
        {
            _installFailed = false;
            _progress.Value = 0;
            _lblProgressTitle.Text = "Installing " + LauncherPaths.AppName;
            _lblStatus.Text = "Copying files, please wait…";
            _pageIndex = 2;
            ShowPage(_pageProgress);
            UpdateNav();

            string target = _installTarget;
            Task.Factory.StartNew(delegate { DoInstall(target); })
                .ContinueWith(delegate(Task task)
                {
                    if (task.IsFaulted)
                    {
                        Exception error = task.Exception.GetBaseException();
                        _installFailed = true;
                        _lblProgressTitle.Text = "Installation Incomplete";
                        _lblStatus.Text = "Installation failed: " + error.Message +
                            "\nInstall folder kept: " + target + "\nClick Retry to try again, or Back to change the install location.";
                        UpdateNav();
                        MessageBox.Show(this,
                            "Installation failed. The install folder you chose was kept.\n\nReason: " + error.Message +
                            "\n\nRetry on this page, or click Back to change the install folder.",
                            "Installation Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }
                    _lblDoneDetail.Text = "Installed to:\n" + target;
                    _pageIndex = 3;
                    ShowPage(_pageDone);
                    UpdateNav();
                }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void DoInstall(string target)
        {
            Diag("install start target=" + target + " overwrite=" + _isOverwrite);

            if (_isOverwrite)
            {
                // Overwrite install: first remove the old program files in "keep data" mode (stop the running service, clear the
                // registry entry). The data allow list (.env, data, upstream auth and config) is left untouched.
                Report("Closing the running control window…");
                Maintenance.CloseRunningLauncher();

                Report("Stopping running services…");
                Maintenance.StopServices(target);

                Report("Removing old program files…");
                // Registry only; **shortcuts stay**. Rewriting a same-name lnk makes Windows forget the desktop icon position
                // the user arranged (the icon jumps after every install). Whether it still points the right way is left to
                // EnsureShortcut below, which rebuilds only when the target changed.
                Maintenance.RemoveRegistryEntry();
                Maintenance.DeleteProgramFiles(target, true, null,
                    delegate(int done, int total, string name)
                    {
                        BeginInvokeSafe(delegate
                        {
                            _progress.Maximum = Math.Max(total, 1);
                            _progress.Value = Math.Min(done, Math.Max(total, 1));
                            _lblStatus.Text = "Removing old program files (" + done + " of " + Math.Max(total, 1) + ")…";
                        });
                    });
                Diag("old program files removed");
            }

            Report("Extracting project files (takes about ten seconds)…");
            var extracted = new System.Collections.Generic.List<string>();
            PayloadInstaller.ExtractPayload(target, OnExtractProgress, extracted);
            Diag("extracted " + extracted.Count + " entries");

            Report("Writing the launcher and the uninstaller…");
            PayloadInstaller.CopySelf(target);
            Diag("launcher copied");
            extracted.Add(LauncherPaths.AppExeName);
            extracted.Add(LauncherPaths.UninstallExeName);

            Report("Writing the install manifest…");
            InstallManifest.Write(target, extracted);
            Diag("manifest written (uninstall deletes only listed files and the program\'s own directories)");

            if (_chkDesktop.Checked || _chkStartMenu.Checked)
            {
                Report("Creating shortcuts…");
                string appExe = Path.Combine(target, LauncherPaths.AppExeName);
                if (_chkDesktop.Checked)
                {
                    PayloadInstaller.EnsureShortcut(LauncherPaths.DesktopShortcutPath, appExe, target, LauncherPaths.AppName);
                }
                if (_chkStartMenu.Checked)
                {
                    string menuDir = LauncherPaths.StartMenuFolder;
                    Directory.CreateDirectory(menuDir);
                    PayloadInstaller.EnsureShortcut(Path.Combine(menuDir, LauncherPaths.AppName + ".lnk"),
                        appExe, target, LauncherPaths.AppName);
                    // The uninstall shortcut is always rebuilt: it must point to Uninstall.exe and nobody moves it, so there is
                    // no icon position to preserve.
                    PayloadInstaller.CreateShortcut(Path.Combine(menuDir, "Uninstall " + LauncherPaths.AppName + ".lnk"),
                        Path.Combine(target, LauncherPaths.UninstallExeName), target, "Uninstall " + LauncherPaths.AppName);
                }
                Diag("shortcuts created");
            }

            Report("Registering the uninstall entry…");
            Maintenance.RegisterUninstallEntry(target);
            Diag("registry written");
            Report("Installation complete.");
        }

        /// Diagnostic log for the setup process (%TEMP%\\wb-install-diag.log), for troubleshooting.
        private static readonly string DiagLogPath = Path.Combine(Path.GetTempPath(), "wb-install-diag.log");

        private static void Diag(string message)
        {
            try
            {
                File.AppendAllText(DiagLogPath,
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine);
            }
            catch { }
        }

        private void OnExtractProgress(int done, int total, string name)
        {
            BeginInvokeSafe(delegate
            {
                _progress.Maximum = total;
                _progress.Value = Math.Min(done, total);
                string shown = name.Length > 56 ? name.Substring(0, 56) + "…" : name;
                _lblStatus.Text = "Extracting (" + done + " of " + total + "): " + shown;
            });
        }

        private void FinishAndMaybeLaunch()
        {
            if (_chkLaunch.Checked)
            {
                try
                {
                    System.Diagnostics.Process.Start(Path.Combine(_installTarget, LauncherPaths.AppExeName));
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Could not start: " + ex.Message, LauncherPaths.AppName,
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            // Setting DialogResult does not close the window under Application.Run; Close() is required
            Close();
        }

        private void UpdateSpaceInfo()
        {
            string text = "Space required: about 400 MB";
            try
            {
                string rootPath = Path.GetPathRoot(Path.GetFullPath(_txtDir.Text.Trim()));
                if (!string.IsNullOrEmpty(rootPath))
                {
                    var drive = new DriveInfo(rootPath);
                    if (drive.IsReady)
                    {
                        long freeGB = drive.AvailableFreeSpace / (1024L * 1024 * 1024);
                        text += "      Free space on this drive: " + freeGB + " GB";
                    }
                }
            }
            catch { }
            _lblSpace.Text = text;
        }

        private static bool HasEnoughSpace(string target)
        {
            try
            {
                string rootPath = Path.GetPathRoot(Path.GetFullPath(target));
                if (string.IsNullOrEmpty(rootPath)) { return true; }
                var drive = new DriveInfo(rootPath);
                return !drive.IsReady || drive.AvailableFreeSpace >= 300L * 1024 * 1024;
            }
            catch
            {
                return true;
            }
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
