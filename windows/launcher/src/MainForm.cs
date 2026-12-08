using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Threading.Tasks;

namespace WorkBuddyLauncher
{
    /// Control window: start/stop/restart the project, status, listen settings, panel shortcut, tray and close behavior.
    internal sealed class MainForm : Form
    {
        private enum ProjectState { Stopped, Starting, Running, Stopping, Restarting, Error }

        /// What a script run waits for afterwards: the project to become healthy (healthz) or the port to be released.
        private enum WaitKind { None, Healthy, Stopped }

        private readonly string _root;
        private readonly AppSettings _settings;
        private readonly ScriptRunner _runner = new ScriptRunner();
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer();
        private readonly NotifyIcon _tray = new NotifyIcon();

        private Label _lblDot;
        private Label _lblState;
        private Label _lblAddress;
        private Button _btnStart;
        private Button _btnRestart;
        private Button _btnStop;
        private Button _btnOpen;
        private TextBox _txtHost;
        private TextBox _txtPort;
        private Button _btnSave;
        private CheckBox _chkAutostart;
        private CheckBox _chkAutostartProject;
        private Button _btnUpdate;
        private TextBox _log;

        private ProjectState _state = ProjectState.Stopped;
        private WaitKind _wait = WaitKind.None;
        private DateTime _waitSince;
        private bool _probing;
        private bool _reallyExit;
        private bool _openBrowserOnHealthy;
        private bool _credentialLookupRunning;
        private bool _autostartLoading;
        private bool _startHidden;
        private bool _autoStartOnBoot;
        private bool _updating;
        private readonly EventWaitHandle _wake;
        private string _currentHost = EnvConfig.DefaultHost;
        private int _currentPort = EnvConfig.DefaultPort;

        public MainForm(string root) : this(root, false, null)
        {
        }

        /// <param name="startHidden">Autostart: first frame stays hidden, tray icon only (issue #269).</param>
        /// <param name="wake">Named event a second instance sets to bring this window to the front (may be null).</param>
        public MainForm(string root, bool startHidden, EventWaitHandle wake)
        {
            _root = root;
            _settings = new AppSettings(LauncherPaths.SettingsFile);
            _startHidden = startHidden;
            _wake = wake;

            Text = LauncherPaths.AppName;
            Icon = AppIcon.Value;
            Font = SystemFonts.MessageBoxFont;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(480, 512);

            BuildUi();
            // Added after the banner so docking fills the content panel first
            var banner = new BannerPanel(LauncherPaths.AppName, "Project Service Console", 60);
            Controls.Add(banner);
            try
            {
                SetupTray();
            }
            catch (Exception ex)
            {
                // If the tray icon cannot be registered, **fall back to showing the window**: otherwise a silent
                // autostart leaves neither a window nor an icon, and only Task Manager can end the process (issue #269).
                _startHidden = false;
                AppendLog("[WARN] Tray icon failed to initialize; showing the main window instead: " + ex.Message);
            }

            if (_wake != null)
            {
                ThreadPool.RegisterWaitForSingleObject(_wake, delegate
                {
                    BeginInvokeSafe(RestoreFromTray);
                }, null, Timeout.Infinite, false);
            }

            _timer.Interval = 2000;
            _timer.Tick += OnTick;
            _timer.Start();

            LoadConfig();
            SetState(ProjectState.Stopped, null);
            AppendLog("[INFO] Control window ready; install directory: " + _root);
            if (_startHidden)
            {
                AppendLog("[INFO] Started silently at sign-in; sitting in the tray (double-click the tray icon to open the window).");
                ShowTrayBalloonOnce();
                // Whether to start the project too when autostarted (issue #388 / #449). quiet=true suppresses the error box
                // and the browser; the actual start is the HandleCreated registration at the end of this constructor.
                _autoStartOnBoot = string.Equals(
                    _settings.Get("autostart_project", "0"), "1", StringComparison.Ordinal);
            }

            Shown += delegate
            {
                ProbeAsync();
            };

            // Starting the project at autostart **must not hang on Shown or Load** (issue #449).
            //
            // Silent mode blocks the first show in SetVisibleCore. Measured with a minimal WinForms repro: with the show
            // blocked, **`Load` and `Shown` never fire**, because both are driven from inside `SetVisibleCore(true)`.
            // So the original code (on Shown) and the first fix (moved to Load) both end up with
            // "tray icon present, project not started"; only a manual double-click on the tray icon (RestoreFromTray,
            // which really shows the window once) fires them after the fact.
            //
            // The right hook is `HandleCreated`: it fires after `CreateHandle()`, which the silent path also reaches, and by
            // then the handle exists so `BeginInvoke` can queue safely (a direct BeginInvoke from the constructor fails
            // silently because there is no handle yet).
            if (_autoStartOnBoot)
            {
                _autoStartOnBoot = false;
                HandleCreated += delegate
                {
                    BeginInvokeSafe(delegate
                    {
                        AppendLog("[RUN] Autostart: starting the project per the saved preference.");
                        StartProject(true);
                    });
                };
            }
        }

        /// Silent autostart: Application.Run asks to show the window; block that first request so only the handle is
        /// created (the tray icon and BeginInvoke both need it) and the window never appears. Do not "Show then Hide":
        protected override void SetVisibleCore(bool value)
        {
            if (_startHidden)
            {
                _startHidden = false;
                base.SetVisibleCore(false);
                if (!IsHandleCreated) { CreateHandle(); }
                return;
            }
            base.SetVisibleCore(value);
        }

        private Panel _content;

        private void BuildUi()
        {
            _content = new Panel();
            _content.Dock = DockStyle.Fill;
            _content.BackColor = Color.White;
            Controls.Add(_content);

            _lblDot = new Label();
            _lblDot.Text = "●";
            _lblDot.Font = new Font(Font.FontFamily, 15f, FontStyle.Regular);
            _lblDot.SetBounds(24, 16, 30, 30);
            _content.Controls.Add(_lblDot);

            _lblState = new Label();
            _lblState.Font = new Font(Font.FontFamily, 13f, FontStyle.Bold);
            _lblState.SetBounds(58, 14, 180, 28);
            _lblState.TextAlign = ContentAlignment.MiddleLeft;
            _content.Controls.Add(_lblState);

            _lblAddress = new Label();
            _lblAddress.ForeColor = SystemColors.GrayText;
            _lblAddress.SetBounds(58, 44, 396, 18);
            _content.Controls.Add(_lblAddress);

            _btnStart = MakeActionButton("Start Project", 24, OnStartClick);
            _btnRestart = MakeActionButton("Restart Project", 136, OnRestartClick);
            _btnStop = MakeActionButton("Stop Project", 248, OnStopClick);
            _btnOpen = MakeActionButton("Open Panel", 360, OnOpenClick);

            var configBox = new GroupBox();
            configBox.Text = "Listen Settings (save, then restart the project to apply)";
            configBox.SetBounds(24, 126, 432, 72);
            _content.Controls.Add(configBox);

            var hostLabel = new Label();
            hostLabel.Text = "IP";
            hostLabel.SetBounds(14, 32, 48, 20);
            configBox.Controls.Add(hostLabel);

            _txtHost = new TextBox();
            _txtHost.SetBounds(66, 30, 140, 24);
            configBox.Controls.Add(_txtHost);

            var portLabel = new Label();
            portLabel.Text = "Port";
            portLabel.SetBounds(218, 32, 36, 20);
            configBox.Controls.Add(portLabel);

            _txtPort = new TextBox();
            _txtPort.SetBounds(258, 30, 62, 24);
            configBox.Controls.Add(_txtPort);

            _btnSave = new Button();
            _btnSave.Text = "Save";
            _btnSave.SetBounds(330, 29, 86, 26);
            _btnSave.Click += OnSaveClick;
            configBox.Controls.Add(_btnSave);

            // Autostart (issue #269): HKCU Run works for the current user, no admin rights needed.
            // Off by default; once checked, the next logon starts the launcher silently in the tray.
            _chkAutostart = new CheckBox();
            _chkAutostart.Text = "Start at sign-in (silent, in the tray)";
            _chkAutostart.SetBounds(24, 204, 300, 22);
            _chkAutostart.CheckedChanged += OnAutostartChanged;
            _content.Controls.Add(_chkAutostart);

            // issue #388: on its own autostart only leaves a tray icon and the user still has to click Start Project,
            // which defeats the purpose. Only selectable once the autostart box is checked.
            _chkAutostartProject = new CheckBox();
            _chkAutostartProject.Text = "Also start the project at sign-in (without opening the panel)";
            _chkAutostartProject.SetBounds(40, 228, 380, 22);
            _chkAutostartProject.CheckedChanged += OnAutostartProjectChanged;
            _content.Controls.Add(_chkAutostartProject);

            // Update check (issue #288): find the latest release, download the setup package, verify its sha256, start the wizard.
            _btnUpdate = new Button();
            _btnUpdate.Text = "Check for Updates";
            _btnUpdate.SetBounds(330, 202, 126, 26);
            _btnUpdate.Click += OnCheckUpdate;
            _content.Controls.Add(_btnUpdate);

            var logLabel = new Label();
            logLabel.Text = "Output Log";
            logLabel.SetBounds(24, 260, 432, 20);
            _content.Controls.Add(logLabel);

            _log = new TextBox();
            _log.Multiline = true;
            _log.ReadOnly = true;
            _log.ScrollBars = ScrollBars.Vertical;
            _log.BackColor = SystemColors.Window;
            _log.SetBounds(24, 282, 432, 154);
            _content.Controls.Add(_log);
        }

        /// Toggle autostart by writing or deleting the HKCU Run value. If the write fails the box reverts, so the UI
        /// never shows "enabled" while the registry holds nothing.
        private void OnAutostartChanged(object sender, EventArgs e)
        {
            _chkAutostartProject.Enabled = _chkAutostart.Checked;
            if (_autostartLoading) { return; }
            try
            {
                if (_chkAutostart.Checked)
                {
                    Autostart.Enable();
                    AppendLog("[CFG] Autostart enabled: " + Autostart.CommandLine());
                }
                else
                {
                    Autostart.Disable();
                    AppendLog("[CFG] Autostart disabled.");
                }
            }
            catch (Exception ex)
            {
                _autostartLoading = true;
                _chkAutostart.Checked = !_chkAutostart.Checked;
                _autostartLoading = false;
                MessageBox.Show(this, "Could not change autostart: " + ex.Message, "Autostart",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// Persists "also start the project at sign-in". The box only applies when autostart is on; it writes no
        /// registry value itself, and at run time the constructor's _autoStartOnBoot decides.
        private void OnAutostartProjectChanged(object sender, EventArgs e)
        {
            _settings.Set("autostart_project", _chkAutostartProject.Checked ? "1" : "0");
            try { _settings.Save(); }
            catch (Exception ex) { AppendLog("[WARN] Could not save the startup preference: " + ex.Message); }
        }

        private Button MakeActionButton(string text, int x, EventHandler onClick)
        {
            var button = new Button();
            button.Text = text;
            button.SetBounds(x, 80, 104, 32);
            button.Click += onClick;
            _content.Controls.Add(button);
            return button;
        }

        private void SetupTray()
        {
            _tray.Icon = AppIcon.Value;
            _tray.Text = LauncherPaths.AppName;
            _tray.Visible = true;
            _tray.DoubleClick += delegate { RestoreFromTray(); };

            var menu = new ContextMenuStrip();
            menu.Items.Add("Show Window", null, delegate { RestoreFromTray(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Show Initial Admin Password", null, OnShowInitialCredentials);
            menu.Items.Add("Check for Updates…", null, OnCheckUpdate);
            menu.Items.Add("Reset Close Prompt", null, OnResetCloseBehavior);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit Launcher", null, OnTrayExit);
            _tray.ContextMenuStrip = menu;
        }

        private string InitialCredentialsShownKey
        {
            get
            {
                // The preferences file is shared per user, but "shown once" must be tracked per install directory,
                // otherwise a second test installation suppresses the first password prompt of the real one.
                string path = Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant();
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(path));
                    return "initial_pwd_shown_" + BitConverter.ToString(hash, 0, 8).Replace("-", "");
                }
            }
        }

        /// Shows the initial admin account once after the first successful start (the server generates it randomly
        /// and only prints it to the stderr log). That log can land a few hundred ms after healthz, so retry in the
        /// background for a few seconds; the marker written on success stops a repeat prompt for this install directory.
        private void MaybeShowInitialCredentials()
        {
            if (_settings.Get(InitialCredentialsShownKey, null) != null || _credentialLookupRunning) { return; }
            _credentialLookupRunning = true;
            string errLog = Path.Combine(Path.Combine(_root, "data"), "manager.err.log");
            Task.Factory.StartNew(delegate
            {
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    string user;
                    string password;
                    if (InitialCredentials.TryExtract(errLog, out user, out password)) { return true; }
                    Thread.Sleep(500);
                }
                return false;
            }).ContinueWith(delegate(Task<bool> task)
            {
                _credentialLookupRunning = false;
                if (IsDisposed || task.IsFaulted || !task.Result) { return; }
                ShowInitialCredentials(true);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void OnShowInitialCredentials(object sender, EventArgs e)
        {
            ShowInitialCredentials(markShown: false);
        }

        private void ShowInitialCredentials(bool markShown)
        {
            string errLog = Path.Combine(Path.Combine(_root, "data"), "manager.err.log");
            string user;
            string pwd;
            if (!InitialCredentials.TryExtract(errLog, out user, out pwd))
            {
                if (!markShown)
                {
                    string message;
                    if (HasConfiguredAdminPassword())
                    {
                        message = ".env sets WB_ADMIN_PASSWORD, so the server did not generate or log a random initial password. Sign in with that configured value.";
                    }
                    else if (File.Exists(Path.Combine(Path.Combine(_root, "data"), "users.json")))
                    {
                        message = "This install directory already has an admin account, but there is no initial password file and no initial password in the log.\n" +
                            "This usually means you already changed the password (the initial password file is deleted when you do); sign in with your changed password.\n" +
                            "If this was an overwrite install and you never changed it, the password is stored only as a hash and cannot be recovered from users.json. " +
                            "Reset it through a trusted local reset procedure.";
                    }
                    else
                    {
                        message = "No initial account record was found in the log. Start the project and wait until the service is ready; if .env presets WB_ADMIN_PASSWORD, sign in with that configured value.";
                    }
                    MessageBox.Show(this, message, "Initial Admin Account", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return;
            }
            if (markShown)
            {
                _settings.Set(InitialCredentialsShownKey, "1");
                _settings.Save();
            }
            try { Clipboard.SetText(pwd); } catch { }
            MessageBox.Show(this,
                "Initial admin account for the panel (the password has been copied to the clipboard):\n\nUsername: admin\nPassword: " + pwd +
                "\n\nChange the password right after signing in, under Settings -> Users.\n" +
                "(If you already changed the password, this is the initial one and no longer valid. You can view it again from the tray menu at any time.)",
                "Initial Admin Account", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private bool HasConfiguredAdminPassword()
        {
            try
            {
                string envPath = LauncherPaths.EnvFilePath(_root);
                if (!File.Exists(envPath)) { return false; }
                foreach (string line in File.ReadAllLines(envPath, Encoding.UTF8))
                {
                    int separator = line.IndexOf('=');
                    if (separator <= 0 || line.Substring(0, separator).Trim() != "WB_ADMIN_PASSWORD") { continue; }
                    string value = line.Substring(separator + 1).Trim().Trim('"').Trim();
                    return value.Length > 0 && value != "''" && !value.StartsWith("#", StringComparison.Ordinal);
                }
            }
            catch { }
            return false;
        }

        private void LoadConfig()
        {
            EnvConfig.ReadHostPort(LauncherPaths.EnvFilePath(_root), out _currentHost, out _currentPort);
            _txtHost.Text = _currentHost;
            _txtPort.Text = _currentPort.ToString();
            UpdateAddressLabel();

            // Setting the initial state must not write the registry: _autostartLoading mutes CheckedChanged.
            _autostartLoading = true;
            _chkAutostart.Checked = Autostart.IsEnabled();
            _autostartLoading = false;
            _chkAutostartProject.Checked =
                string.Equals(_settings.Get("autostart_project", "0"), "1", StringComparison.Ordinal);
            _chkAutostartProject.Enabled = _chkAutostart.Checked;
        }

        private string AddressUrl()
        {
            return "http://" + EnvConfig.ToConnectHost(_currentHost) + ":" + _currentPort + "/";
        }

        private void UpdateAddressLabel()
        {
            string hint = EnvConfig.IsWildcard(_currentHost) ? " (listening on all interfaces)" : "";
            _lblAddress.Text = "Panel address: " + AddressUrl() + hint;
        }

        private void SetState(ProjectState state, string note)
        {
            _state = state;
            string text;
            Color color;
            switch (state)
            {
                case ProjectState.Starting: text = "Starting…"; color = Color.DarkOrange; break;
                case ProjectState.Running: text = "Running"; color = Color.ForestGreen; break;
                case ProjectState.Stopping: text = "Stopping…"; color = Color.DarkOrange; break;
                case ProjectState.Restarting: text = "Restarting…"; color = Color.DarkOrange; break;
                case ProjectState.Error: text = "Error"; color = Color.Firebrick; break;
                default: text = "Not running"; color = Color.Gray; break;
            }
            if (note != null) { text = note; }
            _lblState.Text = text;
            _lblState.ForeColor = color;
            _lblDot.ForeColor = color;
            UpdateButtons();
        }

        private void UpdateButtons()
        {
            bool busy = _runner.IsRunning || _wait != WaitKind.None;
            bool running = _state == ProjectState.Running;
            _btnStart.Enabled = !busy && !running;
            _btnRestart.Enabled = !busy && running;
            _btnStop.Enabled = !busy && running;
            _btnOpen.Enabled = running;
            _btnSave.Enabled = !busy;
            _txtHost.Enabled = !busy;
            _txtPort.Enabled = !busy;
        }

        // ── Action buttons ──────────────────────────────────────────────────

        private void OnStartClick(object sender, EventArgs e)
        {
            StartProject(false);
        }

        /// <summary>
        /// Starts the project. quiet=true is for autostart: errors only go to the log, no dialog and no browser,
        /// because nobody is watching a modal box at logon to click OK.
        /// </summary>
        private void StartProject(bool quiet)
        {
            string host = _txtHost.Text.Trim();
            int port;
            string error;
            if (!EnvConfig.TryValidateHost(host, out error) ||
                !EnvConfig.TryValidatePort(_txtPort.Text, out port, out error))
            {
                if (quiet) { AppendLog("[ERROR] Autostart settings are invalid: " + error); }
                else { MessageBox.Show(this, error, "Invalid Settings", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                return;
            }
            try
            {
                // Persist the settings on screen first so the service starts on the address the user entered
                EnvConfig.WriteHostPort(LauncherPaths.EnvFilePath(_root), host, port);
            }
            catch (Exception ex)
            {
                if (quiet) { AppendLog("[ERROR] Autostart could not write the settings: " + ex.Message); }
                else { MessageBox.Show(this, "Could not write the settings: " + ex.Message, "Start Project", MessageBoxButtons.OK, MessageBoxIcon.Error); }
                return;
            }
            _currentHost = host;
            _currentPort = port;
            UpdateAddressLabel();

            // Fail fast when another program already owns the port (common: a second instance holding the default port)
            // instead of sitting in "Starting…" until the health check times out. Probe with the connect address but test
            // ownership with the **listen address** (`::` and `0.0.0.0` each map to their own Any; otherwise a wildcard
            // listener is misreported as a free port).
            if (!HealthProbe.Check(EnvConfig.ToConnectHost(host), port, 1000) &&
                PortCheck.InUse(host, port))
            {
                MessageBox.Show(this,
                    "Port " + port + " is already used by another program, so the project cannot start on it.\n" +
                    "Choose another port (or stop the program using it) and try again.",
                    "Start Project", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                SetState(ProjectState.Stopped, null);
                return;
            }

            SetState(ProjectState.Starting, null);
            AppendLog("[RUN] Preparing the runtime environment…");
            _runner.Run(LauncherPaths.ScriptPath(_root, "prepare.ps1"), null, AppendLogSafe,
                delegate(int prepareCode)
                {
                    BeginInvokeSafe(delegate
                    {
                        if (prepareCode != 0)
                        {
                            SetState(ProjectState.Error, "Env setup failed");
                            AppendLog("[ERROR] Env setup failed (exit code " + prepareCode + "); see the output above.");
                            return;
                        }
                        AppendLog("[RUN] Starting the service…");
                        _runner.Run(LauncherPaths.ScriptPath(_root, "service-tools.ps1"), new[] { "start" },
                            AppendLogSafe, delegate(int startCode)
                            {
                                BeginInvokeSafe(delegate
                                {
                                    if (startCode != 0)
                                    {
                                        SetState(ProjectState.Error, "Start failed (exit code " + startCode + ")");
                                        return;
                                    }
                                    _wait = WaitKind.Healthy;
                                    _waitSince = DateTime.Now;
                                    _openBrowserOnHealthy = !quiet;
                                    AppendLog("[RUN] Service process is up; waiting for the health check…");
                                    UpdateButtons();
                                });
                            });
                    });
                });
            UpdateButtons();
        }

        private void OnRestartClick(object sender, EventArgs e)
        {
            SetState(ProjectState.Restarting, null);
            AppendLog("[RUN] Restarting the service…");
            _runner.Run(LauncherPaths.ScriptPath(_root, "service-tools.ps1"), new[] { "restart" },
                AppendLogSafe, delegate(int code)
                {
                    BeginInvokeSafe(delegate
                    {
                        if (code != 0)
                        {
                            SetState(ProjectState.Error, "Restart failed (exit code " + code + ")");
                            return;
                        }
                        _wait = WaitKind.Healthy;
                        _waitSince = DateTime.Now;
                        _openBrowserOnHealthy = false;
                        AppendLog("[RUN] Waiting for the service to come back…");
                        UpdateButtons();
                    });
                });
            UpdateButtons();
        }

        private void OnStopClick(object sender, EventArgs e)
        {
            SetState(ProjectState.Stopping, null);
            AppendLog("[RUN] Stopping the service…");
            _runner.Run(LauncherPaths.ScriptPath(_root, "service-tools.ps1"), new[] { "stop" },
                AppendLogSafe, delegate(int code)
                {
                    BeginInvokeSafe(delegate
                    {
                        _wait = WaitKind.Stopped;
                        _waitSince = DateTime.Now;
                        AppendLog("[RUN] Stop command finished; waiting for the port to be released…");
                        UpdateButtons();
                    });
                });
            UpdateButtons();
        }

        private void OnOpenClick(object sender, EventArgs e)
        {
            OpenPanel();
        }

        private void OpenPanel()
        {
            string url = AddressUrl();
            // ShellExecute can block for seconds during DDE or a cold browser start; keep it off the UI thread
            Task.Factory.StartNew(delegate
            {
                try
                {
                    Process.Start(url);
                    AppendLogSafe("[WEB] Panel opened: " + url);
                }
                catch (Exception ex)
                {
                    AppendLogSafe("[ERROR] Could not open the browser: " + ex.Message);
                }
            });
        }

        private void OnSaveClick(object sender, EventArgs e)
        {
            string host = _txtHost.Text.Trim();
            int port;
            string error;
            if (!EnvConfig.TryValidateHost(host, out error) ||
                !EnvConfig.TryValidatePort(_txtPort.Text, out port, out error))
            {
                MessageBox.Show(this, error, "Invalid Settings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try
            {
                EnvConfig.WriteHostPort(LauncherPaths.EnvFilePath(_root), host, port);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not save: " + ex.Message, "Save Settings",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            _currentHost = host;
            _currentPort = port;
            UpdateAddressLabel();
            AppendLog("[CFG] Listen settings saved: " + AddressUrl());
            string tip = _state == ProjectState.Running ? "Saved. Restart the project to apply." : "Saved.";
            MessageBox.Show(this, tip, "Save Settings", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ── Status polling ──────────────────────────────────────────────────

        private void OnTick(object sender, EventArgs e)
        {
            if (_probing || _runner.IsRunning) { return; }
            ProbeAsync();
        }

        private void ProbeAsync()
        {
            _probing = true;
            string host = EnvConfig.ToConnectHost(_currentHost);
            int port = _currentPort;
            Task.Factory.StartNew(delegate { return HealthProbe.Check(host, port, 1500); })
                .ContinueWith(delegate(Task<bool> task)
                {
                    _probing = false;
                    if (IsDisposed) { return; }
                    OnProbeResult(!task.IsFaulted && task.Result);
                }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void OnProbeResult(bool healthy)
        {
            if (_runner.IsRunning) { return; }

            if (_wait == WaitKind.Healthy)
            {
                if (healthy)
                {
                    _wait = WaitKind.None;
                    SetState(ProjectState.Running, null);
                    AppendLog("[OK] Service is ready: " + AddressUrl() + (EnvConfig.IsWildcard(_currentHost) ? " (listening on all interfaces; reachable from the LAN)" : ""));
                    if (_openBrowserOnHealthy)
                    {
                        _openBrowserOnHealthy = false;
                        OpenPanel();
                    }
                    // Whether the project was just started or was already running when the window opened, try the initial password once
                    MaybeShowInitialCredentials();
                    return;
                }
                double seconds = (DateTime.Now - _waitSince).TotalSeconds;
                if (seconds > 600)
                {
                    _wait = WaitKind.None;
                    _openBrowserOnHealthy = false;
                    SetState(ProjectState.Error, "Startup timed out");
                    AppendLog("[ERROR] Health check did not pass within 10 minutes; see the output log above.");
                    return;
                }
                _lblState.Text = "Starting… (" + (int)seconds + " s elapsed)";
                return;
            }

            if (_wait == WaitKind.Stopped)
            {
                if (!healthy)
                {
                    _wait = WaitKind.None;
                    SetState(ProjectState.Stopped, null);
                    AppendLog("[OK] Service stopped.");
                    return;
                }
                double seconds = (DateTime.Now - _waitSince).TotalSeconds;
                if (seconds > 20)
                {
                    _wait = WaitKind.None;
                    SetState(ProjectState.Running, null);
                    AppendLog("[WARN] Service is still running; see the output log above.");
                    return;
                }
                _lblState.Text = "Stopping… (" + (int)seconds + " s elapsed)";
                return;
            }

            SetState(healthy ? ProjectState.Running : ProjectState.Stopped, null);
            if (healthy) { MaybeShowInitialCredentials(); }
        }

        // ── Tray and close behavior ─────────────────────────────────────────

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            PayloadInstaller.Diag("OnFormClosing reason=" + e.CloseReason + " reallyExit=" + _reallyExit);
            if (!_reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                string action = _settings.Get("close_action", null);
                PayloadInstaller.Diag("close_action=" + (action ?? "<null>"));
                if (action == null)
                {
                    using (var dialog = new CloseDialog())
                    {
                        DialogResult result = dialog.ShowDialog(this);
                        PayloadInstaller.Diag("CloseDialog result=" + result);
                        if (result == DialogResult.Cancel)
                        {
                            e.Cancel = true;
                            return;
                        }
                        action = result == DialogResult.Yes ? "minimize" : "exit";
                        if (dialog.RememberChoice)
                        {
                            _settings.Set("close_action", action);
                            _settings.Save();
                        }
                    }
                }
                if (action == "minimize")
                {
                    e.Cancel = true;
                    HideToTray();
                    return;
                }
                _reallyExit = true; // Exiting the launcher: project services keep running in the background
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Stop();
            _tray.Visible = false;
            _tray.Dispose();
            base.OnFormClosed(e);
        }

        private void HideToTray()
        {
            Hide();
            ShowTrayBalloonOnce();
        }

        /// The tray balloon is shown only once (the user knows about the icon after that).
        /// Silent autostart reuses the same marker: the first boot shows one tip, later boots stay quiet.
        private void ShowTrayBalloonOnce()
        {
            if (_settings.Get("tray_balloon_shown", null) != null) { return; }
            try
            {
                _tray.ShowBalloonTip(3000, LauncherPaths.AppName,
                    "Minimized to the tray; double-click the icon to restore the window.", ToolTipIcon.Info);
                _settings.Set("tray_balloon_shown", "1");
                _settings.Save();
            }
            catch
            {
                // At logon explorer may not be ready for the balloon yet: skip the marker so the next minimize to tray
                // can show the tip again.
            }
        }

        private void RestoreFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        private void OnResetCloseBehavior(object sender, EventArgs e)
        {
            _settings.Remove("close_action");
            _settings.Save();
            MessageBox.Show(this, "Prompt restored: closing the window will ask again next time.", LauncherPaths.AppName,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OnTrayExit(object sender, EventArgs e)
        {
            _reallyExit = true;
            Close();
        }

        // ── Update check (issue #288) ────────────────────────────────────────
        //
        // Three steps only: find the latest release, download the setup package and the .sha256 next to it, verify, then
        // start the setup wizard. **No silent overwrite**: the installer has no silent switch, and a half-failed install
        // must show the user its reason in the wizard. Accounts, .env and data are kept by the installer's overwrite
        // path (see the keep list in InstallerForm.DoInstall).

        private const string LatestReleaseApi =
            "https://api.github.com/repos/ithtelab/workbuddy-manager/releases/latest";
        private const string SetupAssetName = "WorkBuddyManagerSetup.exe";

        private sealed class UpdateInfo
        {
            public string Version;
            public string SetupUrl;
            public string ShaUrl;
        }

        private void OnCheckUpdate(object sender, EventArgs e)
        {
            if (_updating) { return; }
            _updating = true;
            _btnUpdate.Enabled = false;
            AppendLog("[UPDATE] Checking for the latest version…");
            Task.Factory.StartNew(delegate { RunUpdateCheck(); });
        }

        private void RunUpdateCheck()
        {
            try
            {
                // GitHub requires TLS 1.2+; .NET 4.x still defaults to TLS 1.0 on some machines (early Windows 10). The numeric
                // value 3072 is used instead of the enum name so the code compiles against .NET 4.0 references (runtime 4.8 supports it).
                try
                {
                    ServicePointManager.SecurityProtocol |=
                        (SecurityProtocolType)3072;
                }
                catch { }

                string json = HttpGet(LatestReleaseApi, 20);
                UpdateInfo info = ParseLatestRelease(json);
                if (info == null)
                {
                    throw new InvalidDataException("The release information has no setup package or SHA-256 digest");
                }
                Version latest = ParseVersion(info.Version);
                Version current = CurrentVersion();
                if (latest == null)
                {
                    throw new InvalidDataException("Could not parse the latest version number: " + info.Version);
                }
                if (current != null && latest <= current)
                {
                    AppendLog("[UPDATE] Already up to date, v" + current + ".");
                    ShowInfoOnUi("Already up to date (v" + current + ").");
                    return;
                }

                string message = "Version v" + latest
                    + (current != null ? " is available (current version: v" + current + ")" : "")
                    + ".\n\nDownload and install it?\n\n"
                    + "The installer overwrites the current program files; .env, accounts and the data directory are kept.\n"
                    + "After the download, the setup package is verified against the SHA-256 on the release page before the setup wizard starts.";
                if (!ConfirmOnUi(message)) { return; }

                string dir = Path.Combine(Path.GetTempPath(),
                    "WorkBuddyManager-update-" + DateTime.Now.ToString("yyyyMMddHHmmss"));
                Directory.CreateDirectory(dir);
                string setupPath = Path.Combine(dir, SetupAssetName);
                string shaPath = setupPath + ".sha256";

                AppendLog("[UPDATE] Downloading " + SetupAssetName + "…");
                DownloadFile(info.SetupUrl, setupPath, "setup package");
                DownloadFile(info.ShaUrl, shaPath, "digest");
                string expected = ReadExpectedSha(shaPath);
                if (!VerifySha256(setupPath, expected))
                {
                    throw new InvalidDataException(
                        "Setup package SHA-256 does not match the release page; aborted (the setup program was not run)");
                }

                AppendLog("[UPDATE] Check passed; starting the setup wizard…");
                Process.Start(new ProcessStartInfo
                {
                    FileName = setupPath,
                    WorkingDirectory = dir,
                    UseShellExecute = true,
                });
                // The installer's overwrite flow closes the old control window; exit here first so the exe is not locked.
                BeginInvokeSafe(delegate
                {
                    _reallyExit = true;
                    Close();
                });
            }
            catch (Exception ex)
            {
                AppendLog("[ERROR] Update check failed: " + ex.Message);
                ShowInfoOnUi("Update check failed: " + ex.Message
                    + "\n\nDownload the latest release page's setup package and install it over this copy.");
            }
            finally
            {
                BeginInvokeSafe(delegate
                {
                    _updating = false;
                    _btnUpdate.Enabled = true;
                });
            }
        }

        private static UpdateInfo ParseLatestRelease(string json)
        {
            string version = MatchGroup(json, "\"tag_name\"\\s*:\\s*\"v?([^\"]+)\"");
            string setup = AssetUrl(json, SetupAssetName);
            string sha = AssetUrl(json, SetupAssetName + ".sha256");
            if (string.IsNullOrEmpty(version) || string.IsNullOrEmpty(setup)
                || string.IsNullOrEmpty(sha))
            {
                return null;
            }
            if (!IsHttps(setup) || !IsHttps(sha))
            {
                return null;   // Release assets must be HTTPS; no downgrade
            }
            return new UpdateInfo { Version = version.Trim(), SetupUrl = setup, ShaUrl = sha };
        }

        private static string AssetUrl(string json, string assetName)
        {
            string pattern = "\"name\"\\s*:\\s*\"" + Regex.Escape(assetName)
                + "\"[\\s\\S]{0,2500}?\"browser_download_url\"\\s*:\\s*\"([^\"]+)\"";
            return MatchGroup(json, pattern);
        }

        private static string MatchGroup(string text, string pattern)
        {
            Match m = Regex.Match(text, pattern);
            return m.Success ? m.Groups[1].Value : "";
        }

        private static bool IsHttps(string url)
        {
            Uri uri;
            return Uri.TryCreate(url, UriKind.Absolute, out uri)
                && uri.Scheme == Uri.UriSchemeHttps;
        }

        private static Version CurrentVersion()
        {
            Version v = ParseVersion(Application.ProductVersion);
            if (v != null) { return v; }
            try
            {
                return ParseVersion(FileVersionInfo.GetVersionInfo(
                    Application.ExecutablePath).FileVersion);
            }
            catch
            {
                return null;
            }
        }

        private static Version ParseVersion(string raw)
        {
            string text = (raw ?? "").Trim().TrimStart('v', 'V');
            int cut = text.IndexOfAny(new[] { '-', '+', ' ' });
            if (cut >= 0) { text = text.Substring(0, cut); }
            Version parsed;
            return Version.TryParse(text, out parsed) ? parsed : null;
        }

        private static string ReadExpectedSha(string path)
        {
            string text = File.ReadAllText(path, Encoding.UTF8).Trim();
            int cut = text.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
            if (cut > 0) { text = text.Substring(0, cut); }
            text = text.ToLowerInvariant();
            if (!Regex.IsMatch(text, "^[0-9a-f]{64}$"))
            {
                throw new InvalidDataException("The SHA-256 digest on the release page is malformed");
            }
            return text;
        }

        private static bool VerifySha256(string path, string expected)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = File.OpenRead(path))
            {
                string actual = BitConverter.ToString(sha.ComputeHash(fs))
                    .Replace("-", "").ToLowerInvariant();
                return String.Equals(actual, expected, StringComparison.Ordinal);
            }
        }

        private static string HttpGet(string url, int timeoutSeconds)
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "WorkBuddyManager-Launcher";
            request.Accept = "application/vnd.github+json";
            request.Timeout = timeoutSeconds * 1000;
            request.ReadWriteTimeout = timeoutSeconds * 1000;
            ApplyUpdateProxy(request);
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (StreamReader reader = new StreamReader(
                       response.GetResponseStream(), Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        private void DownloadFile(string url, string path, string label)
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "WorkBuddyManager-Launcher";
            request.Timeout = 30000;
            request.ReadWriteTimeout = 30000;
            ApplyUpdateProxy(request);
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (Stream input = response.GetResponseStream())
            using (FileStream output = File.Create(path))
            {
                byte[] buffer = new byte[81920];
                long total = response.ContentLength;
                long read = 0;
                int lastBucket = -1;
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    output.Write(buffer, 0, n);
                    read += n;
                    if (total > 0)
                    {
                        int bucket = (int)(read * 10 / total);
                        if (bucket != lastBucket)
                        {
                            lastBucket = bucket;
                            AppendLogSafe("[UPDATE] " + label + " downloaded " + (bucket * 10) + "%");
                        }
                    }
                }
            }
        }

        private static void ApplyUpdateProxy(HttpWebRequest request)
        {
            // Same convention as the server-side updater: WB_UPDATE_PROXY can be set where GitHub is hard to reach.
            string proxy = Environment.GetEnvironmentVariable("WB_UPDATE_PROXY");
            if (!String.IsNullOrEmpty(proxy))
            {
                request.Proxy = new WebProxy(proxy);
            }
        }

        private bool ConfirmOnUi(string message)
        {
            bool confirmed = false;
            if (!IsHandleCreated || IsDisposed) { return false; }
            try
            {
                Invoke(new Action(delegate
                {
                    confirmed = MessageBox.Show(this, message, "Check for Updates",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
                }));
            }
            catch
            {
                return false;
            }
            return confirmed;
        }

        private void ShowInfoOnUi(string message)
        {
            BeginInvokeSafe(delegate
            {
                MessageBox.Show(this, message, "Check for Updates",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            });
        }

        // ── Logging and thread helpers ───────────────────────────────────────

        private void AppendLog(string line)
        {
            if (_log.IsDisposed) { return; }
            _log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + line + Environment.NewLine);
            if (_log.Lines.Length > 520)
            {
                string[] lines = _log.Lines;
                string[] keep = new string[400];
                Array.Copy(lines, lines.Length - 400, keep, 0, 400);
                _log.Lines = keep;
            }
            _log.SelectionStart = _log.TextLength;
            _log.ScrollToCaret();
        }

        private void AppendLogSafe(string line)
        {
            BeginInvokeSafe(delegate { AppendLog(line); });
        }

        private void BeginInvokeSafe(Action action)
        {
            if (!IsHandleCreated || IsDisposed) { return; }
            try { BeginInvoke(action); }
            catch { }
        }
    }
}
