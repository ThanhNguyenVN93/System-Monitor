using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Windows.Forms;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace frm_sys_monitor
{
    public partial class Form1 : Form
    {
        // ── Win32 ─────────────────────────────────────────────────────────
        private const int WM_NCHITTEST      = 0x84;
        private const int HTCLIENT          = 1;
        private const int GWL_EXSTYLE       = -20;
        private const int WS_EX_LAYERED     = 0x80000;
        private const int WS_EX_TRANSPARENT = 0x20;

        [DllImport("user32.dll")]   private static extern int    GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")]   private static extern int    SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll")]   private static extern bool   DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")]   private static extern int    SetWindowCompositionAttribute(IntPtr hwnd, ref WINDOWCOMPOSITIONATTRIBDATA data);
        [DllImport("kernel32.dll")] private static extern ulong  GetTickCount64();
        [DllImport("user32.dll")]   private static extern bool   RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")]   private static extern bool   UnregisterHotKey(IntPtr hWnd, int id);

        private const int  WM_HOTKEY    = 0x0312;
        private const uint MOD_CONTROL  = 0x0002;
        private const uint MOD_SHIFT    = 0x0004;
        private const uint MOD_NOREPEAT = 0x4000;
        private const int  HotkeyId     = 1;
        private IntPtr     _hotkeyHwnd;

        [StructLayout(LayoutKind.Sequential)]
        private struct ACCENT_POLICY
        {
            public int AccentState;    // 4 = ACCENT_ENABLE_ACRYLICBLURBEHIND
            public int AccentFlags;
            public int GradientColor;  // ABGR packed int
            public int AnimationId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWCOMPOSITIONATTRIBDATA
        {
            public int    Attribute;   // 19 = WCA_ACCENT_POLICY
            public IntPtr Data;
            public int    SizeOfData;
        }

        // ── Fields ────────────────────────────────────────────────────────
        private Computer   _computer;
        private Timer      _systemTimer;
        private NotifyIcon _trayIcon;
        private ToolTip    _toolTip;
        private bool       _clickThrough;
        private bool       _hvciEnabled;
        private volatile bool _hardwareReady;
        private bool       _dragging;

        private Point      _dragOffset;
        private const int  SnapThreshold = 20;
        private int        _hwTick;
        private IntPtr     _trayIconHandle;


        private Guna.UI2.WinForms.Guna2HtmlLabel _lblSsdTemp;
        private Guna.UI2.WinForms.Guna2HtmlLabel _lblCompact;
        private ToolStripMenuItem _showHideItem;
        private ToolStripMenuItem _compactItem;
        private bool   _compactMode;
        private bool   _isCompactApplied;
        private Color  _dimColor = Color.FromArgb(120, 220, 255);

        private float  _cpuMaxClockMHz;
        private bool   _autoStart;
        private Point? _savedLocation;
        private bool   _autoStartConfigured;
        private bool   _folderWarned;          // "exe folder is user-writable" advisory shown once   // first-run registration done; respect the user's choice after that
        private int    _lastCpuLoad;
        private int    _lastGpuLoad;
        private bool   _intelPowerOk;
        private Color  _accentColor = Color.Cyan;
        private const int SensorFailThreshold = 10;   // hardware ticks (~1 s each) with no CPU temp/power
        private int    _sensorFailStreak;
        private bool   _sensorCheckDone;
        private bool   _cpuSensorsOk;
        private bool   _autoCheckUpdates = true;
        private ReleaseInfo _pendingUpdate;
        private Timer  _updateTimer;
        private string _autoInstalledVersion;  // last version installed automatically (loop guard)
        private string _lagDoctorPath;         // remembered path to the sibling LagDoctor.exe, once located
        private bool   _updateBusy;
        private bool   _balloonIsUpdate;
        private ToolStripMenuItem _updateItem;
        private bool   _suppressVbsPrompt;     // user chose "No" — don't nag on every launch
        private bool   _vbsDisableAttempted;    // we already disabled VBS once; if it's still on, it's Core isolation/policy
        private PerformanceCounter _cpuPerfCounter;
        private FpsReader _fpsReader;
        private Guna.UI2.WinForms.Guna2HtmlLabel _lblFps;
        private Guna.UI2.WinForms.Guna2HtmlLabel _lblNet;
        private bool _showNetSpeed = true;
        private bool _netSpeedBits;
        private long _prevNetRx, _prevNetTx;
        private DateTime _prevNetTime = DateTime.MinValue;
        private double _lastNetRxRate, _lastNetTxRate;
        private bool _hasNetRate;
        private string _netSpeedText = "";
        private bool _showSparklines = true;
        private readonly Queue<float> _cpuHistory = new Queue<float>(41);
        private readonly Queue<float> _gpuHistory = new Queue<float>(41);
        private readonly Queue<float> _netHistory = new Queue<float>(41);

        // Per-user data lives in %LocalAppData%\SystemMonitor, not next to the exe: the exe folder
        // may be synced (OneDrive Desktop) or shared, and should stay just the exe.
        private static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SystemMonitor");
        private static readonly string SettingsPath = Path.Combine(DataDir, "settings.cfg");
        private static readonly string ErrorLogPath = Path.Combine(DataDir, "hw_error.log");
        // Versions up to 1.2.0 wrote settings.cfg next to the exe; read once and moved.
        private static readonly string LegacySettingsPath =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.cfg");

        // Dynamic label added when HVCI hides lblPower
        private Guna.UI2.WinForms.Guna2HtmlLabel _lblGpuDetail;

        // ── Constructor ───────────────────────────────────────────────────
        public Form1()
        {
            InitializeComponent();
            this.DoubleBuffered = true;
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= WS_EX_LAYERED; return cp; }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RegisterToggleHotkey();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            UnregisterToggleHotkey();
            base.OnHandleDestroyed(e);
        }

        private void RegisterToggleHotkey()
        {
            if (_closing || _hotkeyHwnd != IntPtr.Zero || !IsHandleCreated) return;
            if (RegisterHotKey(this.Handle, HotkeyId, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, (uint)Keys.O))
                _hotkeyHwnd = this.Handle;
        }

        private void UnregisterToggleHotkey()
        {
            if (_hotkeyHwnd == IntPtr.Zero) return;
            UnregisterHotKey(_hotkeyHwnd, HotkeyId);
            _hotkeyHwnd = IntPtr.Zero;
        }

        // Called when the user launches the app again while it is already running (Program.cs
        // signals this instance instead of letting a second HUD start).
        internal void ShowHud()
        {
            if (_closing) return;
            this.Visible = true;
            if (_showHideItem != null) _showHideItem.Text = "Hide HUD";
            this.Activate();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_NCHITTEST) { m.Result = new IntPtr(HTCLIENT); return; }
            if (m.Msg == WM_HOTKEY && m.WParam == (IntPtr)HotkeyId && !_closing)
            {
                this.Visible = !this.Visible;
                if (_showHideItem != null) _showHideItem.Text = this.Visible ? "Hide HUD" : "Show HUD";
                return;
            }
            base.WndProc(ref m);
        }

        // ── Load ──────────────────────────────────────────────────────────
        private void Form1_Load(object sender, EventArgs e)
        {
            guna2ShadowForm1.SetShadowForm(this);
            Updater.CleanupOldBackup();

            lblMachineName.Text = $"◈  {Environment.MachineName}";

            LoadSettings();   // must be first — sets _accentColor before tray icon
            var wa = Screen.PrimaryScreen.WorkingArea;
            this.Location = new Point(wa.Right - (_compactMode ? 660 : this.Width) - 10, wa.Top + 10);
            RestoreSavedPosition();
            EnableAcrylic();
            InitTray();
            ApplyCompactMode();
            WarnIfFolderUnsafe();

            InitHardware();
            InitCpuPerfCounter();

            _fpsReader = new FpsReader();
            _lblFps = new Guna.UI2.WinForms.Guna2HtmlLabel
            {
                BackColor = Color.Transparent,
                Font      = lblUpTime.Font,
                ForeColor = _dimColor,
                Location  = new Point(lblCpuTag.Left, lblCpuTag.Bottom + 4),
                Text      = "FPS  --",
            };
            this.Controls.Add(_lblFps);
            if (_isCompactApplied) { _lblFps.Visible = false; _hiddenForCompact.Add(_lblFps); }

            _lblNet = new Guna.UI2.WinForms.Guna2HtmlLabel
            {
                BackColor = Color.Transparent,
                Font      = lblMachineName.Font,
                ForeColor = _dimColor,
                Location  = new Point(175, lblMachineName.Top),
                Text      = "NET  --",
                Visible   = _showNetSpeed && !_isCompactApplied,
            };
            this.Controls.Add(_lblNet);
            if (_isCompactApplied) { _lblNet.Visible = false; _hiddenForCompact.Add(_lblNet); }

            InitTooltips();        // sensor health check later overrides the CPU tooltip

            CenterLabel(lblCpuPct, pbCPU);
            CenterLabel(lblGpuPct, pbGPU);

            // 200ms for smooth uptime; hardware reads every 5th tick (1000ms)
            _systemTimer = new Timer { Interval = 200 };
            _systemTimer.Tick += SystemTimer_Tick;
            _systemTimer.Start();

            StartUpdateChecks();
        }

        private void Form1_KeyDown(object sender, KeyEventArgs e)
        {
            // Esc used to quit immediately, which was easy to hit by accident.
            if (e.KeyCode == Keys.Escape
                && MessageBox.Show("Exit System Monitor?", "System Monitor",
                       MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                Application.Exit();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && !_clickThrough)
            {
                _dragging   = true;
                _dragOffset = e.Location;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_dragging)
            {
                var loc = this.Location;
                loc.Offset(e.X - _dragOffset.X, e.Y - _dragOffset.Y);
                this.Location = loc;
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (_dragging && e.Button == MouseButtons.Left)
            {
                _dragging = false;
                SnapToEdge();
                SaveSettings();
            }
            base.OnMouseUp(e);
        }

        // Puts the HUD back where the user left it, unless that spot is no longer on any
        // monitor (display unplugged / resolution changed) — then the default corner stays.
        private void RestoreSavedPosition()
        {
            if (_savedLocation == null) return;
            var grip = _savedLocation.Value + new Size(20, 10);   // a bit inside the top-left corner
            foreach (var scr in Screen.AllScreens)
                if (scr.WorkingArea.Contains(grip))
                { this.Location = _savedLocation.Value; return; }
        }

        // The app runs elevated and auto-starts with highest privileges, so a user-writable exe
        // folder lets any non-admin process replace what gets run as admin. Say so once.
        private void WarnIfFolderUnsafe()
        {
            if (_folderWarned || !RuntimeDir.IsWritableByNonAdmins(AppDomain.CurrentDomain.BaseDirectory)) return;
            _folderWarned = true;
            SaveSettings();
            _balloonIsUpdate = false;
            _trayIcon.ShowBalloonTip(10000, "System Monitor location",
                "This folder can be modified without admin rights. For safety, move the app to " +
                @"C:\Program Files\System Monitor and turn ""Start with Windows"" off and on again.",
                ToolTipIcon.Warning);
        }

        private void SnapToEdge()
        {
            var wa = Screen.FromControl(this).WorkingArea;
            int x  = this.Left;
            int y  = this.Top;

            if      (Math.Abs(x - wa.Left)                  < SnapThreshold) x = wa.Left;
            else if (Math.Abs(x + this.Width  - wa.Right)   < SnapThreshold) x = wa.Right  - this.Width;

            if      (Math.Abs(y - wa.Top)                   < SnapThreshold) y = wa.Top;
            else if (Math.Abs(y + this.Height - wa.Bottom)  < SnapThreshold) y = wa.Bottom - this.Height;

            this.Location = new Point(x, y);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Stop producing work first, then let an in-flight sensor read finish before the
            // objects it uses (LHM Computer, perf counter) are torn down.
            _closing = true;
            UnregisterToggleHotkey();
            _systemTimer?.Stop();
            _updateTimer?.Stop();
            try { _fpsReader?.Dispose(); } catch { }
            var sw = Stopwatch.StartNew();
            while ((_hwReading || !_hardwareReady) && sw.ElapsedMilliseconds < 3000)
                System.Threading.Thread.Sleep(20);

            _toolTip?.Dispose();
            if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); }
            if (_trayIconHandle != IntPtr.Zero) DestroyIcon(_trayIconHandle);
            if (!_hwReading)
            {
                _cpuPerfCounter?.Dispose();
                if (_hardwareReady) _computer?.Close();
            }
            IntelPowerApi.Cleanup();   // only removes EnergyDriver if this app installed it
            base.OnFormClosing(e);
        }

        // BeginInvoke that is a no-op once the form is closing / disposed, so background
        // sensor and update tasks can't throw after the window is gone.
        private void PostToUi(Action action)
        {
            if (_closing || IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(action); }
            catch (InvalidOperationException) { }   // includes ObjectDisposedException
        }

        // ── CPU Sensor Access Check ───────────────────────────────────────
        // Only runs when CPU temp AND power could not be read for SensorFailThreshold
        // consecutive samples (see UpdateSensorHealth) or when the user asks from the tray.
        // Working sensors are never second-guessed, even if VBS is running.
        // Flow: not admin → explain and stop
        //       admin     → check VBS/HVCI → offer to disable if blocked
        private void CheckCpuSensorAccess(bool userInitiated = false)
        {
            if (_cpuSensorsOk)
            {
                if (userInitiated)
                    MessageBox.Show("CPU temperature / power sensors are working — nothing to change.",
                        "CPU Sensor Access", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            VbsManager.Detect();

            // Without admin rights the driver can't be used at all, so VBS is not the culprit
            // (or at least not the first thing to fix) — don't offer to weaken security for it.
            if (!IsAdministrator())
            {
                _toolTip?.SetToolTip(lblCpuTemp, "CPU sensors unavailable — run as Administrator.");
                if (userInitiated)
                    MessageBox.Show("CPU sensors can't be read because the app is not running as Administrator.",
                        "CPU Sensor Access", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // Elevated — check VBS/HVCI. Secure Boot alone doesn't block the signed PawnIO driver,
            // so it is only mentioned as context, never as something to turn off.
            if (!VbsManager.IsSensorBlocked)
            {
                _toolTip?.SetToolTip(lblCpuTemp, "CPU sensors unavailable — the sensor driver could not be used.");
                if (userInitiated)
                    MessageBox.Show("CPU sensors can't be read and VBS / HVCI are not running.\n" +
                        "The sensor driver may have failed to load (see Report Issue... for details)." +
                        (VbsManager.IsSecureBootOn ? "\n\nSecure Boot is on; that normally does not block this driver." : ""),
                        "CPU Sensor Access", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // VBS/HVCI is blocking sensor access: always show "--" with an explanation,
            // whether or not the user agrees to change anything.
            _hvciEnabled = true;
            AdjustLayoutForHvci();
            _toolTip?.SetToolTip(lblCpuTemp,
                "CPU sensors unavailable — VBS / Memory Integrity is running.\n" +
                "Tray menu → \"Check CPU Sensor Access...\" for options.");

            if (_suppressVbsPrompt && !userInitiated) return;

            // Already disabled once but VBS is back → registry/bcdedit isn't enough on this PC.
            if (_vbsDisableAttempted)
            {
                if (MessageBox.Show(
                        "VBS is still running after it was disabled.\n\n" +
                        "It is probably held by Windows Security or a policy. Turn off " +
                        "\"Memory integrity\" in Windows Security → Device security → Core isolation, " +
                        "then restart.\n\nOpen Core isolation settings now?",
                        "CPU Sensor Still Blocked", MessageBoxButtons.YesNo, MessageBoxIcon.Warning)
                    == DialogResult.Yes)
                {
                    try { Process.Start(new ProcessStartInfo("windowsdefender://coreisolation") { UseShellExecute = true }); }
                    catch { }
                }
                else { _suppressVbsPrompt = true; SaveSettings(); }
                return;
            }

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("The following Windows security features are blocking CPU temperature / power sensors:\n");
            if (VbsManager.IsVbsOn)  sb.AppendLine("  • VBS (Virtualization-Based Security): ON");
            if (VbsManager.IsHvciOn) sb.AppendLine("  • HVCI (Memory Integrity): ON");
            sb.AppendLine("\nYes — disable VBS / HVCI / Hyper-V (restart required).");
            sb.AppendLine("       This lowers Windows' protection and also stops WSL2, Docker Desktop,");
            sb.AppendLine("       Windows Sandbox and Hyper-V based emulators.");
            sb.AppendLine("No  — keep them on; CPU temp / power will show \"--\". Won't ask again.");
            sb.AppendLine("       (Tray menu → \"Check CPU Sensor Access...\" to revisit.)");

            if (MessageBox.Show(sb.ToString(), "CPU Sensor Blocked",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                _suppressVbsPrompt = true;
                SaveSettings();
                return;
            }

            _suppressVbsPrompt = false;
            if (VbsManager.DisableAll(out string err))
            {
                _vbsDisableAttempted = true;
                SaveSettings();
                MessageBox.Show(
                    "VBS / HVCI / Hyper-V have been disabled.\n\nPlease restart your computer and relaunch the app.",
                    "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                MessageBox.Show(
                    $"Could not fully disable:\n{err}\n\nTry running the app as Administrator.",
                    "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // ── Auto Update ───────────────────────────────────────────────────
        // With "Update automatically" on (default), the app checks shortly after start and then
        // every few hours; a newer release is downloaded, verified against its SHA-256 and
        // installed, and the app restarts by itself. With it off, nothing is checked unless the
        // user picks "Check for Updates...", and installing then asks first.
        private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(6);

        private void StartUpdateChecks()
        {
            // Give the network a moment after login before hitting GitHub.
            System.Threading.Tasks.Task.Delay(15000).ContinueWith(_ => PostToUi(() =>
            {
                if (_autoCheckUpdates) CheckForUpdate(false);
            }));

            _updateTimer = new Timer { Interval = (int)UpdateCheckInterval.TotalMilliseconds };
            _updateTimer.Tick += (s, e) => { if (_autoCheckUpdates) CheckForUpdate(false); };
            _updateTimer.Start();
        }

        private void CheckForUpdate(bool userInitiated)
        {
            if (_updateBusy) return;
            _updateBusy = true;
            System.Threading.Tasks.Task.Run(() =>
            {
                ReleaseInfo latest = null;
                string error = null;
                try { latest = Updater.CheckLatest(); }
                catch (Exception ex) { error = ex.Message; }

                PostToUi(new Action(() =>
                {
                    _updateBusy = false;
                    OnUpdateChecked(latest, error, userInitiated);
                }));
            });
        }

        private void OnUpdateChecked(ReleaseInfo latest, string error, bool userInitiated)
        {
            if (latest == null || !Updater.IsNewer(latest))
            {
                if (userInitiated)
                    MessageBox.Show(error != null
                            ? "Could not check for updates:\n" + error
                            : $"You're up to date (v{Updater.CurrentVersion.ToString(3)}).",
                        "Check for Updates", MessageBoxButtons.OK,
                        error != null ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                return;
            }

            _pendingUpdate = latest;
            _updateItem.Text = $"Update available: v{latest.Version.ToString(3)}";

            if (userInitiated) { PromptUpdate(); return; }

            // Install on our own, unless this exact version was already auto-installed and we are
            // still older (the published exe reports a wrong version): then only notify, or every
            // start would download it again.
            string ver = latest.Version.ToString(3);
            if (_autoCheckUpdates && _autoInstalledVersion != ver)
            {
                _autoInstalledVersion = ver;
                SaveSettings();
                InstallUpdate(latest, silent: true);
                return;
            }

            ShowUpdateBalloon($"Version {ver} is available. Click to install.", ToolTipIcon.Info);
        }

        private void ShowUpdateBalloon(string text, ToolTipIcon icon)
        {
            _balloonIsUpdate = true;
            _trayIcon.ShowBalloonTip(8000, "System Monitor update", text, icon);
        }

        private void PromptUpdate()
        {
            var up = _pendingUpdate;
            if (up == null || _updateBusy) return;

            if (MessageBox.Show(
                    $"Version {up.Version.ToString(3)} is available (you have {Updater.CurrentVersion.ToString(3)}).\n\n" +
                    "Download and install now? The app will restart.",
                    "System Monitor Update", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            InstallUpdate(up, silent: false);
        }

        // Downloads + verifies off the UI thread, then hands over to the swap script and exits.
        // silent: failures go to a tray balloon (click to retry) instead of a message box.
        private void InstallUpdate(ReleaseInfo up, bool silent)
        {
            if (_updateBusy) return;
            _updateBusy = true;
            string ver = up.Version.ToString(3);
            _updateItem.Text = $"Downloading v{ver}...";
            System.Threading.Tasks.Task.Run(() =>
            {
                string file = null, error = null;
                try { file = Updater.Download(up); }
                catch (Exception ex) { error = ex.Message; }

                PostToUi(new Action(() =>
                {
                    _updateBusy = false;
                    try
                    {
                        if (file == null) throw new InvalidOperationException(error);
                        if (silent)
                            _trayIcon.ShowBalloonTip(3000, "System Monitor update",
                                $"Installing version {ver}; the app restarts in a moment.", ToolTipIcon.Info);
                        Updater.ApplyAndRestart(file);
                        Application.Exit();
                    }
                    catch (Exception ex)
                    {
                        _updateItem.Text = $"Update available: v{ver}";
                        if (silent)
                        {
                            // Nothing was installed, so let the next periodic check try again.
                            _autoInstalledVersion = null;
                            SaveSettings();
                        }
                        if (silent)
                            ShowUpdateBalloon($"Automatic update to {ver} failed. Click to try again.", ToolTipIcon.Warning);
                        else if (MessageBox.Show(
                            "Update failed:\n" + ex.Message + "\n\nOpen the GitHub Releases page to download manually?",
                            "System Monitor Update", MessageBoxButtons.YesNo, MessageBoxIcon.Error) == DialogResult.Yes)
                        {
                            try
                            {
                                using (Process.Start(new ProcessStartInfo(RepoUrl + "/releases/latest") { UseShellExecute = true })) { }
                            }
                            catch { }
                        }
                    }
                }));
            });
        }

        // ── About ─────────────────────────────────────────────────────────
        private const string RepoUrl = "https://github.com/ThanhNguyenVN93/System-Monitor";

        private void ShowAbout()
        {
            string text =
                $"System Monitor v{Updater.CurrentVersion.ToString(3)}\n" +
                "Always-on-top HUD for CPU, GPU, RAM and VRAM stats.\n\n" +
                "Copyright © 2026 — MIT License\n" +
                RepoUrl + "\n\n" +
                "Uses LibreHardwareMonitor (MPL-2.0), the PawnIO driver and Guna UI2.\n" +
                "Settings: " + DataDir + "\n\n" +
                "Open the project page on GitHub?";
            if (MessageBox.Show(text, "About System Monitor", MessageBoxButtons.YesNo, MessageBoxIcon.Information)
                == DialogResult.Yes)
            {
                try { Process.Start(new ProcessStartInfo(RepoUrl) { UseShellExecute = true }); } catch { }
            }
        }

        // ── LagDoctor link ────────────────────────────────────────────────
        // Common install location (its own README recommends Program Files-style path).
        private static readonly string[] LagDoctorCandidates =
        {
            @"C:\Program Files\LagDoctor\LagDoctor.exe",
            @"C:\Program Files (x86)\LagDoctor\LagDoctor.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop", "LagDoctor.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LagDoctor.exe"),
        };

        private static string FindRunningExePath(string processName)
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName(processName))
                {
                    try
                    {
                        string path = proc.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
                    }
                    catch { } // e.g. Access Denied reading another user's process module
                    finally { proc.Dispose(); }
                }
            }
            catch { }
            return null;
        }

        // LagDoctor's repo ("Lag-Doctor") is Public with a published Release asset, so this
        // can be fetched with no login, the same way Updater.cs pulls our own updates.
        private const string LagDoctorDownloadUrl =
            "https://github.com/ThanhNguyenVN93/Lag-Doctor/releases/latest/download/LagDoctor.exe";

        private static readonly string LagDoctorDownloadDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SystemMonitor", "LagDoctor");

        private void LaunchOrLocateLagDoctor()
        {
            string exePath = _lagDoctorPath;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                // If LagDoctor is already running on this machine, its own process is the most
                // reliable signal — skips a pointless re-download on a machine that already has
                // it installed somewhere none of the fixed candidate paths below would guess.
                exePath = FindRunningExePath("LagDoctor");

                if (exePath == null)
                {
                    foreach (var candidate in LagDoctorCandidates)
                    {
                        if (File.Exists(candidate)) { exePath = candidate; break; }
                    }
                }
            }

            if (exePath == null)
                exePath = DownloadOrLocateLagDoctor();

            if (exePath == null) return;

            _lagDoctorPath = exePath;
            SaveSettings();

            try { Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true }); }
            catch (Exception ex)
            {
                MessageBox.Show("Could not launch LagDoctor:\n" + ex.Message, "System Monitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // Fetches LagDoctor silently from its public GitHub Release; falls back to a manual
        // file picker only if the download itself fails (e.g. offline).
        private string DownloadOrLocateLagDoctor()
        {
            using (var progress = new Form
            {
                FormBorderStyle = FormBorderStyle.FixedDialog,
                ControlBox = false,
                MinimizeBox = false,
                MaximizeBox = false,
                StartPosition = FormStartPosition.CenterScreen,
                ClientSize = new Size(320, 90),
                Text = "System Monitor",
                TopMost = true,
            })
            {
                var label = new Label
                {
                    Text = "Downloading LagDoctor…",
                    AutoSize = false,
                    TextAlign = ContentAlignment.MiddleCenter,
                    Dock = DockStyle.Top,
                    Height = 40
                };
                var bar = new ProgressBar
                {
                    Style = ProgressBarStyle.Marquee,
                    MarqueeAnimationSpeed = 30,
                    Dock = DockStyle.Bottom,
                    Height = 20
                };
                progress.Controls.Add(bar);
                progress.Controls.Add(label);
                progress.Show(this);
                progress.Refresh();

                try
                {
                    if (!ReleaseLogic.IsTrustedGitHubUrl(LagDoctorDownloadUrl))
                        throw new InvalidDataException("Download URL is not a trusted GitHub HTTPS address.");

                    Directory.CreateDirectory(LagDoctorDownloadDir);
                    string destPath = Path.Combine(LagDoctorDownloadDir, "LagDoctor.exe");
                    string tempPath = destPath + ".download";

                    using (var resp = OpenTrustedGetResponse(LagDoctorDownloadUrl))
                    using (var stream = resp.GetResponseStream())
                    using (var fs = File.Create(tempPath))
                        stream.CopyTo(fs);

                    if (File.Exists(destPath)) File.Delete(destPath);
                    File.Move(tempPath, destPath);
                    return destPath;
                }
                catch (Exception ex)
                {
                    progress.Hide();
                    var result = MessageBox.Show(this,
                        "Could not auto-download LagDoctor:\n" + ex.Message + "\n\nLocate the file manually instead?",
                        "System Monitor", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (result != DialogResult.Yes) return null;

                    using (var dlg = new OpenFileDialog
                    {
                        Title = "Locate LagDoctor.exe",
                        Filter = "LagDoctor (*.exe)|*.exe",
                        CheckFileExists = true
                    })
                    {
                        if (dlg.ShowDialog(this) != DialogResult.OK) return null;
                        return dlg.FileName;
                    }
                }
                finally
                {
                    progress.Close();
                }
            }
        }

        // Follows redirects manually so every hop is re-validated against trusted GitHub HTTPS hosts.
        private static HttpWebResponse OpenTrustedGetResponse(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            Uri current = new Uri(url, UriKind.Absolute);
            for (int redirects = 0; redirects < 6; redirects++)
            {
                if (!ReleaseLogic.IsTrustedGitHubUrl(current.AbsoluteUri))
                    throw new InvalidDataException("Download URL is not a trusted GitHub HTTPS address.");

                var req = (HttpWebRequest)WebRequest.Create(current);
                req.UserAgent = "SystemMonitor-LagDoctorLink";
                req.AllowAutoRedirect = false;

                HttpWebResponse resp = (HttpWebResponse)req.GetResponse();
                try
                {
                    int code = (int)resp.StatusCode;
                    if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                    {
                        string loc = resp.Headers[HttpResponseHeader.Location];
                        if (string.IsNullOrEmpty(loc) || !Uri.TryCreate(current, loc, out current))
                            throw new InvalidDataException("Download redirect target is invalid.");
                        resp.Close();
                        resp = null;
                        continue;
                    }
                    var result = resp;
                    resp = null;
                    return result;
                }
                finally { resp?.Close(); }
            }
            throw new InvalidDataException("Too many download redirects.");
        }

        // ── Issue Report ──────────────────────────────────────────────────
        private const string ReportUrl = "https://www.facebook.com/PycCodeTools";

        // Nothing is sent automatically: the text goes to the clipboard and the user
        // pastes it into a message themselves. Machine name / user name are left out.
        private void ReportIssue()
        {
            string text = BuildDiagnostics();
            if (MessageBox.Show(
                    "Diagnostic info will be copied to the clipboard and the support page will open.\n" +
                    "Paste it into a message there (nothing is sent automatically).\n\n" +
                    "--------------------\n" + text,
                    "Report Issue", MessageBoxButtons.OKCancel, MessageBoxIcon.Information)
                != DialogResult.OK)
                return;

            try { Clipboard.SetText(text); } catch { }
            try { Process.Start(new ProcessStartInfo(ReportUrl) { UseShellExecute = true }); } catch { }
        }

        private string BuildDiagnostics()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("System Monitor " + System.Reflection.Assembly.GetExecutingAssembly().GetName().Version);
            sb.AppendLine("OS: " + Environment.OSVersion + (Environment.Is64BitOperatingSystem ? " x64" : " x86"));
            try
            {
                using (var q = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor"))
                foreach (ManagementObject o in q.Get()) { sb.AppendLine("CPU: " + o["Name"]); break; }
            }
            catch { }

            VbsManager.Detect();
            sb.AppendLine("Admin: " + IsAdministrator());
            sb.AppendLine("SecureBoot: " + VbsManager.IsSecureBootOn + "  VBS: " + VbsManager.IsVbsOn + "  HVCI: " + VbsManager.IsHvciOn);
            sb.AppendLine("HardwareReady: " + _hardwareReady + "  CpuSensorsOk: " + _cpuSensorsOk + "  IntelPowerApi: " + _intelPowerOk);
            foreach (var name in new[] { "PawnIO", "EnergyDriver" })
            {
                string st;
                try { using (var sc = new ServiceController(name)) st = sc.Status.ToString(); }
                catch { st = "not installed"; }
                sb.AppendLine(name + ": " + st);
            }

            try
            {
                var log = ErrorLogPath;
                if (File.Exists(log))
                {
                    string err = File.ReadAllText(log);
                    sb.AppendLine("hw_error.log:");
                    sb.AppendLine(err.Length > 1500 ? err.Substring(0, 1500) + "..." : err);
                }
            }
            catch { }
            return sb.ToString();
        }

        private static bool IsAdministrator()
        {
            try
            {
                using (var id = System.Security.Principal.WindowsIdentity.GetCurrent())
                    return new System.Security.Principal.WindowsPrincipal(id)
                        .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        // Called once per hardware read. Triggers CheckCpuSensorAccess only after the
        // sensors have been dead for a while, so a slow driver start doesn't cause a false alarm.
        private void UpdateSensorHealth(bool ok)
        {
            _cpuSensorsOk = ok;
            if (ok)
            {
                _sensorFailStreak = 0;
                if (_vbsDisableAttempted) { _vbsDisableAttempted = false; SaveSettings(); }
                return;
            }
            if (_sensorCheckDone || ++_sensorFailStreak < SensorFailThreshold) return;
            _sensorCheckDone = true;
            CheckCpuSensorAccess();
        }

        // When VBS/HVCI is on: hide lblPower, move lblClock up, add GPU detail row
        private void AdjustLayoutForHvci()
        {
            if (_lblGpuDetail != null) return;   // already applied (re-check from tray menu)
            lblPower.Visible = false;
            lblClock.Top     = lblPower.Top;

            _lblGpuDetail = new Guna.UI2.WinForms.Guna2HtmlLabel
            {
                BackColor = Color.Transparent,
                Font      = lblClock.Font,
                ForeColor = lblClock.ForeColor,
                Location  = new Point(lblClock.Left, lblPower.Top + 18),
                Size      = new Size(170, 15),
                Text      = "HOT  --°C  |  GPU  --W",
            };
            this.Controls.Add(_lblGpuDetail);

            _lblSsdTemp = new Guna.UI2.WinForms.Guna2HtmlLabel
            {
                BackColor = Color.Transparent,
                Font      = lblClock.Font,
                ForeColor = Color.FromArgb(120, 220, 255),
                Location  = new Point(lblClock.Left, lblPower.Top + 36),
                Size      = new Size(170, 15),
                Text      = "SSD  --°C",
            };
            this.Controls.Add(_lblSsdTemp);

            if (_isCompactApplied)
            {
                _hiddenForCompact.Remove(lblPower);
                _lblGpuDetail.Visible = false;
                _lblSsdTemp.Visible   = false;
                _hiddenForCompact.Add(_lblGpuDetail);
                _hiddenForCompact.Add(_lblSsdTemp);
            }
        }

        // ── Acrylic Blur ──────────────────────────────────────────────────
        private void EnableAcrylic()
        {
            // Dark navy-purple tint with semi-transparency; ABGR packed int:
            // A=160 (62% opaque tint), B=28, G=0, R=12 → cyberpunk blue-purple
            int gradientColor = (160 << 24) | (28 << 16) | (0 << 8) | 12; // 0xA01C000C

            var accent = new ACCENT_POLICY
            {
                AccentState   = 4, // ACCENT_ENABLE_ACRYLICBLURBEHIND
                AccentFlags   = 2,
                GradientColor = gradientColor,
            };

            int    sz  = Marshal.SizeOf(accent);
            IntPtr ptr = Marshal.AllocHGlobal(sz);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new WINDOWCOMPOSITIONATTRIBDATA
                {
                    Attribute  = 19, // WCA_ACCENT_POLICY
                    Data       = ptr,
                    SizeOfData = sz,
                };
                SetWindowCompositionAttribute(this.Handle, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        // ── Click-Through ─────────────────────────────────────────────────
        private void SetClickThrough(bool enable)
        {
            _clickThrough = enable;
            int style = GetWindowLong(this.Handle, GWL_EXSTYLE);
            SetWindowLong(this.Handle, GWL_EXSTYLE,
                enable ? style | WS_EX_TRANSPARENT
                       : style & ~WS_EX_TRANSPARENT);
        }

        // ── Auto-Start (Scheduled Task — bypasses UAC on startup) ────────
        private const string TaskName = "FrmSysMonitor";

        private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

        // Returns schtasks' exit code, or -1 if it could not be started.
        private static int RunSchtasks(string args)
        {
            try
            {
                var psi = new ProcessStartInfo(
                    Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true,
                    UseShellExecute        = false,
                    CreateNoWindow         = true,
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return -1;
                    var stdoutTask = p.StandardOutput.ReadToEndAsync();   // drain both pipes so child can't block
                    p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return -1; }
                    stdoutTask.Wait(500);
                    return p.ExitCode;
                }
            }
            catch { return -1; }
        }

        private static bool IsAutoStartEnabled()
        {
            if (RunSchtasks($"/query /tn \"{TaskName}\" /fo LIST") == 0) return true;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKeyPath))
                    return k != null && k.GetValue(TaskName) != null;
            }
            catch { return false; }
        }

        private static void DeleteRunAutoStart()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                    k?.DeleteValue(TaskName, false);
            }
            catch { }
        }

        private static void SetAutoStart(bool enable)
        {
            if (enable)
            {
                int code = RunSchtasks(string.Format(
                    "/create /tn \"{0}\" /tr \"\\\"{1}\\\"\" /sc onlogon /rl highest /f",
                    TaskName, Application.ExecutablePath));
                if (code == 0)
                {
                    DeleteRunAutoStart();
                }
                else
                {
                    try
                    {
                        using (var k = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                            k?.SetValue(TaskName, "\"" + Application.ExecutablePath + "\"");
                    }
                    catch { }
                }
            }
            else
            {
                RunSchtasks($"/delete /tn \"{TaskName}\" /f");
                DeleteRunAutoStart();
            }
        }

        // ── Accent Color ──────────────────────────────────────────────────
        private void ApplyAccentColor(Color c)
        {
            _accentColor = c;

            // Darker gradient stop: desaturate toward navy
            Color dark = Color.FromArgb(
                Math.Max(0, c.R - 190),
                Math.Max(0, c.G - 190),
                Math.Min(255, c.B + 20));

            // Dimmed label variant (readable but softer than the ring)
            Color dim = Color.FromArgb(
                Math.Min(255, (int)(c.R * 0.55f + 68)),
                Math.Min(255, (int)(c.G * 0.55f + 68)),
                Math.Min(255, (int)(c.B * 0.55f + 68)));

            pbCPU.ProgressColor  = c;   pbCPU.ProgressColor2  = dark;
            pbGPU.ProgressColor  = c;   pbGPU.ProgressColor2  = dark;
            pbVram.ProgressColor = c;

            lblCpuPct.ForeColor = c;
            lblGpuPct.ForeColor = c;
            lblCpuTag.ForeColor = dim;
            lblGpuTag.ForeColor = dim;
            _dimColor = dim;
            lblCpuTemp.ForeColor = dim;
            lblRam.ForeColor     = dim;
            lblUpTime.ForeColor  = dim;
            lblPower.ForeColor   = dim;
            lblVramTag.ForeColor = dim;
            if (_lblFps != null) _lblFps.ForeColor = dim;
            if (_lblNet != null) _lblNet.ForeColor = dim;
            // lblGpuTemp and lblClock use dynamic colors — not overridden here
            if (_lblCompact != null)
            {
                if (_lastSnap != null) UpdateCompactLabel(_lastSnap, _lastCpuMHz);
                else _lblCompact.ForeColor = dim;
            }

            guna2Separator1.FillColor = Color.FromArgb(55, c);

            // Refresh tray icon if already created
            if (_trayIcon != null)
            {
                var oldIcon = _trayIcon.Icon;
                _trayIcon.Icon = CreateTrayIcon();
                oldIcon?.Dispose();
            }
        }

        private static void MigrateLegacySettings()
        {
            try
            {
                if (File.Exists(SettingsPath) || !File.Exists(LegacySettingsPath)) return;
                Directory.CreateDirectory(DataDir);
                File.Copy(LegacySettingsPath, SettingsPath);
                File.Delete(LegacySettingsPath);
            }
            catch { }
        }

        private void LoadSettings()
        {
            MigrateLegacySettings();
            if (!File.Exists(SettingsPath)) { ApplyAccentColor(_accentColor); return; }
            try
            {
                foreach (var line in File.ReadAllLines(SettingsPath))
                {
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    if (key == "AccentColor")
                        try { _accentColor = ColorTranslator.FromHtml("#" + val); } catch { }
                    else if (key == "AutoCheckUpdates")     _autoCheckUpdates    = val != "0";
                    else if (key == "SuppressVbsPrompt")    _suppressVbsPrompt   = val == "1";
                    else if (key == "VbsDisableAttempted")  _vbsDisableAttempted = val == "1";
                    else if (key == "AutoStartConfigured")  _autoStartConfigured = val == "1";
                    else if (key == "FolderWarned")         _folderWarned        = val == "1";
                    else if (key == "CompactMode")          _compactMode         = val == "1";
                    else if (key == "ShowNetSpeed")         _showNetSpeed        = val != "0";
                    else if (key == "ShowSparklines")       _showSparklines      = val != "0";
                    else if (key == "NetSpeedBits")         _netSpeedBits        = val == "1";
                    else if (key == "AutoInstalledVersion") _autoInstalledVersion = val;
                    else if (key == "LagDoctorPath")        _lagDoctorPath       = val;
                    else if (key == "Location")
                    {
                        var xy = val.Split(',');
                        if (xy.Length == 2 && int.TryParse(xy[0], out int x) && int.TryParse(xy[1], out int y))
                            _savedLocation = new Point(x, y);
                    }
                }
            }
            catch { }
            ApplyAccentColor(_accentColor);
        }

        private void SaveSettings()
        {
            try { Directory.CreateDirectory(DataDir);
                File.WriteAllText(SettingsPath,
                // Hex only: ToHtml() returns names like "Cyan"/"Red", which LoadSettings can't parse back.
                "AccentColor=" + $"{_accentColor.R:X2}{_accentColor.G:X2}{_accentColor.B:X2}" + "\r\n" +
                "AutoCheckUpdates=" + (_autoCheckUpdates ? "1" : "0") + "\r\n" +
                "SuppressVbsPrompt=" + (_suppressVbsPrompt ? "1" : "0") + "\r\n" +
                "VbsDisableAttempted=" + (_vbsDisableAttempted ? "1" : "0") + "\r\n" +
                "AutoStartConfigured=" + (_autoStartConfigured ? "1" : "0") + "\r\n" +
                "FolderWarned=" + (_folderWarned ? "1" : "0") + "\r\n" +
                "AutoInstalledVersion=" + (_autoInstalledVersion ?? "") + "\r\n" +
                "CompactMode=" + (_compactMode ? "1" : "0") + "\r\n" +
                "ShowNetSpeed=" + (_showNetSpeed ? "1" : "0") + "\r\n" +
                "ShowSparklines=" + (_showSparklines ? "1" : "0") + "\r\n" +
                "NetSpeedBits=" + (_netSpeedBits ? "1" : "0") + "\r\n" +
                "LagDoctorPath=" + (_lagDoctorPath ?? "") + "\r\n" +
                "Location=" + this.Left + "," + this.Top); }
            catch { }
        }

        // ── Tooltips ──────────────────────────────────────────────────────
        private void InitTooltips()
        {
            _toolTip = new ToolTip { AutoPopDelay = 5000, InitialDelay = 500, ReshowDelay = 300, ShowAlways = true };
            _toolTip.SetToolTip(pbCPU,         "CPU Load — Current processor utilization (%)");
            _toolTip.SetToolTip(lblCpuTag,      "CPU Load — Current processor utilization (%)");
            _toolTip.SetToolTip(pbGPU,          "GPU Load — Current graphics card utilization (%)");
            _toolTip.SetToolTip(lblGpuTag,      "GPU Load — Current graphics card utilization (%)");
            _toolTip.SetToolTip(lblCpuTemp,     "CPU Temperature — Processor die temperature (°C)");
            _toolTip.SetToolTip(lblGpuTemp,     "GPU Temperature — Graphics card temperature (°C)");
            _toolTip.SetToolTip(lblRam,         "RAM Usage — Memory in use / Total installed (GB)");
            _toolTip.SetToolTip(lblUpTime,      "System Uptime — Time elapsed since last boot");
            _toolTip.SetToolTip(lblPower,       "Power Draw — CPU | GPU power consumption (Watts)");
            _toolTip.SetToolTip(lblClock,       "CPU Clock — Highest active core frequency (GHz)");
            _toolTip.SetToolTip(lblVramTag,     "VRAM Usage — GPU memory in use / Total VRAM (GB)");
            _toolTip.SetToolTip(pbVram,         "VRAM Usage — GPU memory in use / Total VRAM (GB)");
            if (_lblFps != null)
                _toolTip.SetToolTip(_lblFps,    "Frame Rate — Foreground application FPS (requires Admin)");
            if (_lblNet != null)
                _toolTip.SetToolTip(_lblNet,    "Network Speed — Real-time download / upload rate");
            _toolTip.SetToolTip(lblMachineName, "Computer Name — This machine's network hostname");
        }

        // ── System Tray ───────────────────────────────────────────────────
        private void InitTray()
        {
            // Auto-start: register once on the very first run; afterwards the user's
            // choice (tray → "Start with Windows") is respected and never re-enabled.
            _autoStart = IsAutoStartEnabled();
            if (!_autoStart && !_autoStartConfigured) { SetAutoStart(true); _autoStart = IsAutoStartEnabled(); }
            if (!_autoStartConfigured) { _autoStartConfigured = true; SaveSettings(); }

            SetClickThrough(true);
            var clickThroughItem = new ToolStripMenuItem("Click-Through: ON");
            clickThroughItem.Click += (s, ev) =>
            {
                bool next = !_clickThrough;
                SetClickThrough(next);
                clickThroughItem.Text = next ? "Click-Through: ON" : "Click-Through: OFF";
            };

            var showHideItem = new ToolStripMenuItem(this.Visible ? "Hide HUD" : "Show HUD");
            _showHideItem = showHideItem;
            showHideItem.Click += (s, ev) =>
            {
                this.Visible = !this.Visible;
                showHideItem.Text = this.Visible ? "Hide HUD" : "Show HUD";
            };

            _compactItem = new ToolStripMenuItem("Compact Bar")
            {
                CheckOnClick = true,
                Checked      = _compactMode,
            };
            _compactItem.Click += (s, ev) =>
            {
                _compactMode = _compactItem.Checked;
                ApplyCompactMode();
                SaveSettings();
            };

            var autoStartItem = new ToolStripMenuItem("Start with Windows")
            {
                CheckOnClick = true,
                Checked      = _autoStart,
            };
            autoStartItem.Click += (s, ev) =>
            {
                SetAutoStart(autoStartItem.Checked);
                _autoStart = IsAutoStartEnabled();
                autoStartItem.Checked = _autoStart;
                _autoStartConfigured = true;
                SaveSettings();
            };

            var colorItem = new ToolStripMenuItem("Accent Color...");
            colorItem.Click += (s, ev) =>
            {
                using (var dlg = new ColorDialog { Color = _accentColor, FullOpen = true })
                    if (dlg.ShowDialog() == DialogResult.OK)
                    { ApplyAccentColor(dlg.Color); SaveSettings(); }
            };

            var sensorItem = new ToolStripMenuItem("Check CPU Sensor Access...");
            sensorItem.Click += (s, ev) => CheckCpuSensorAccess(userInitiated: true);

            _updateItem = new ToolStripMenuItem("Check for Updates...");
            _updateItem.Click += (s, ev) =>
            {
                if (_pendingUpdate != null) PromptUpdate();
                else CheckForUpdate(true);
            };

            var autoUpdateItem = new ToolStripMenuItem("Update automatically")
            {
                CheckOnClick = true,
                Checked      = _autoCheckUpdates,
            };
            autoUpdateItem.Click += (s, ev) =>
            {
                _autoCheckUpdates = autoUpdateItem.Checked;
                SaveSettings();
                if (_autoCheckUpdates) CheckForUpdate(false);   // act now, not in 6 hours
            };

            var reportItem = new ToolStripMenuItem("Report Issue...");
            reportItem.Click += (s, ev) => ReportIssue();

            var aboutItem = new ToolStripMenuItem("About System Monitor...");
            aboutItem.Click += (s, ev) => ShowAbout();

            var lagDoctorItem = new ToolStripMenuItem("Open LagDoctor...");
            lagDoctorItem.Click += (s, ev) => LaunchOrLocateLagDoctor();

            var monitorsMenu = new ToolStripMenuItem("Move to Monitor");

            var menu = new ContextMenuStrip();
            menu.Opening += (s, ev) =>
            {
                monitorsMenu.DropDownItems.Clear();
                var screens = Screen.AllScreens;
                // Only useful with 2+ displays; hidden instead of a greyed-out item that looks broken.
                monitorsMenu.Visible = screens.Length > 1;
                for (int i = 0; i < screens.Length; i++)
                {
                    var scr = screens[i];
                    var idx = i;
                    var mi = new ToolStripMenuItem(
                        $"Monitor {i + 1}{(scr.Primary ? " ★" : "")}  {scr.Bounds.Width}×{scr.Bounds.Height}");
                    mi.Click += (ss, eev) =>
                    {
                        var currentScreens = Screen.AllScreens;
                        if (idx >= currentScreens.Length) return;
                        var wa = currentScreens[idx].WorkingArea;
                        this.Location = new Point(wa.Right - this.Width - 10, wa.Top + 10);
                        SaveSettings();
                    };
                    monitorsMenu.DropDownItems.Add(mi);
                }
            };

            menu.Items.Add($"System Monitor v{Updater.CurrentVersion.ToString(3)}").Enabled = false;
            menu.Items.Add(new ToolStripSeparator());
            var netSpeedItem = new ToolStripMenuItem("Show Network Speed") { CheckOnClick = true, Checked = _showNetSpeed };
            netSpeedItem.Click += (s, ev) =>
            {
                _showNetSpeed = netSpeedItem.Checked;
                if (!_showNetSpeed)
                {
                    _prevNetTime = DateTime.MinValue;
                    _hasNetRate = false;
                    _netSpeedText = "";
                    _netHistory.Clear();
                }
                if (_lblNet != null)
                {
                    _lblNet.Visible = _showNetSpeed && !_isCompactApplied;
                    if (_lblNet.Visible) _lblNet.Text = string.IsNullOrEmpty(_netSpeedText) ? "NET  --" : _netSpeedText;
                }
                SaveSettings();
                UpdateCompactLabel(null, 0);
                if (!_isCompactApplied && _showSparklines) this.Invalidate();
            };
            var netUnitItem = new ToolStripMenuItem("Network Unit: Mbps") { CheckOnClick = true, Checked = _netSpeedBits };
            netUnitItem.Click += (s, ev) =>
            {
                _netSpeedBits = netUnitItem.Checked;
                if (_hasNetRate && _showNetSpeed)
                {
                    _netSpeedText = Logic.FormatNetSpeed(_lastNetRxRate, _lastNetTxRate, _netSpeedBits);
                    if (_lblNet != null && _lblNet.Visible) _lblNet.Text = _netSpeedText;
                }
                SaveSettings();
                UpdateCompactLabel(null, 0);
            };

            var sparkItem = new ToolStripMenuItem("Show Sparklines") { CheckOnClick = true, Checked = _showSparklines };
            sparkItem.Click += (s, ev) =>
            {
                _showSparklines = sparkItem.Checked;
                SaveSettings();
                ApplyCompactMode();
                this.Invalidate();
            };

            menu.Items.Add(clickThroughItem);
            menu.Items.Add(showHideItem);
            menu.Items.Add(_compactItem);
            menu.Items.Add(netSpeedItem);
            menu.Items.Add(netUnitItem);
            menu.Items.Add(sparkItem);
            menu.Items.Add(autoStartItem);
            menu.Items.Add(colorItem);
            menu.Items.Add(sensorItem);
            menu.Items.Add(reportItem);
            menu.Items.Add(_updateItem);
            menu.Items.Add(autoUpdateItem);
            menu.Items.Add(monitorsMenu);
            menu.Items.Add(lagDoctorItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(aboutItem);
            menu.Items.Add("Exit", null, (s, ev) => Application.Exit());

            _trayIcon = new NotifyIcon
            {
                Icon             = CreateTrayIcon(),
                Text             = "System Monitor",
                Visible          = true,
                ContextMenuStrip = menu,
            };

            _trayIcon.BalloonTipClicked += (s, ev) =>
            {
                if (_balloonIsUpdate && _pendingUpdate != null) PromptUpdate();
            };

            _trayIcon.MouseClick += (s, ev) =>
            {
                if (ev.Button != MouseButtons.Left) return;
                this.Visible = !this.Visible;
                showHideItem.Text = this.Visible ? "Hide HUD" : "Show HUD";
            };
        }

        private Icon CreateTrayIcon()
        {
            IntPtr prevHandle = _trayIconHandle;
            using (var bmp = new Bitmap(16, 16))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var b = new SolidBrush(_accentColor))             g.FillEllipse(b, 1, 1, 13, 13);
                using (var p = new Pen(Color.FromArgb(0, 0, 180), 1.5f)) g.DrawEllipse(p, 1, 1, 12, 12);
                _trayIconHandle = bmp.GetHicon();
                var icon = Icon.FromHandle(_trayIconHandle);
                if (prevHandle != IntPtr.Zero) DestroyIcon(prevHandle);
                return icon;
            }
        }

        // ── Hardware ──────────────────────────────────────────────────────
        private void InitHardware()
        {
            _computer = new Computer
            {
                IsCpuEnabled         = true,
                IsGpuEnabled         = true,
                IsMemoryEnabled      = true,
                IsMotherboardEnabled = true,
                IsStorageEnabled     = true,
            };

            // Driver install + DLL init are slow kernel ops — run off the UI thread.
            // _computer.Open() must follow PawnIo so LHM finds the MSR service.
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    PawnIoInstaller.EnsureInstalled();
                    _computer.Open();
                    _intelPowerOk = IntelPowerApi.TryInitialize();
                }
                catch (Exception ex)
                {
                    try { Directory.CreateDirectory(DataDir);
                          File.WriteAllText(ErrorLogPath, ex.ToString()); }
                    catch { }
                }
                finally { _hardwareReady = true; }
            });
        }

        private void InitCpuPerfCounter()
        {
            try
            {
                _cpuPerfCounter = new PerformanceCounter(
                    "Processor Information", "% Processor Performance", "_Total", true);
                using (var q = new ManagementObjectSearcher("SELECT MaxClockSpeed FROM Win32_Processor"))
                foreach (ManagementObject o in q.Get())
                {
                    _cpuMaxClockMHz = Convert.ToSingle(o["MaxClockSpeed"]);
                    break;
                }
            }
            catch { }
        }

        // ── Timer — 200 ms UI tick / 1000 ms hw tick ──────────────────────
        private volatile bool _hwReading;
        private volatile bool _closing;

        private void SystemTimer_Tick(object sender, EventArgs e)
        {
            // Uptime is always updated on UI thread — lightweight kernel call, no lag.
            var up = TimeSpan.FromMilliseconds(GetTickCount64());
            lblUpTime.Text = $"UP  {(int)up.TotalHours:D2}:{up.Minutes:D2}:{up.Seconds:D2}";
            if (_lblFps != null)
                _lblFps.Text = _fpsReader?.CurrentFps is int f ? $"FPS  {f}" : "FPS  --";
            if (_lblNet != null)
            {
                _lblNet.Visible = _showNetSpeed && !_isCompactApplied;
                if (_lblNet.Visible)
                    _lblNet.Text = string.IsNullOrEmpty(_netSpeedText) ? "NET  --" : _netSpeedText;
            }

            if (++_hwTick < 5) return;
            _hwTick = 0;

            if (!_hardwareReady || _hwReading) return;
            _hwReading = true;

            // All sensor I/O runs on a thread-pool thread; only label updates touch the UI.
            System.Threading.Tasks.Task.Run(() =>
            {
                try { ReadAllSensors(); }
                finally { _hwReading = false; }
            });
        }

        private void ReadAllSensors()
        {
            SensorSnapshot snap;
            try
            {
                snap = SensorReader.Read(_computer);
            }
            catch
            {
                PostToUi(() => UpdateSensorHealth(false));
                return;
            }

            // PerfCounter (APERF/MPERF-based effective clock) is primary;
            // LHM average is fallback for machines where PerfCounter fails.
            float cpuMHz = GetCpuClockPerf();
            if (cpuMHz <= 0) cpuMHz = snap.CpuClockAvgMHz;

            // Intel Energy API override (only if returns real data)
            if (_intelPowerOk
                && IntelPowerApi.GetPowerData(0, 0, out double pkgW, out _, out _)
                && pkgW > 0)
                snap.CpuWatts = (float)pkgW;

            // Marshal all UI updates back to the UI thread at once
            PostToUi(() => ApplySensorResults(snap, cpuMHz));
        }

        private static Color TempColor(TempLevel level, Color normal)
        {
            return level == TempLevel.Hot  ? Color.Red
                 : level == TempLevel.Warm ? Color.Orange
                                           : normal;
        }

        private readonly System.Collections.Generic.List<Control> _hiddenForCompact =
            new System.Collections.Generic.List<Control>();
        private SensorSnapshot _lastSnap;
        private float _lastCpuMHz;

        private void PositionCompactLabel()
        {
            if (_lblCompact == null) return;
            _lblCompact.Location = new Point(10, Math.Max(0, (this.ClientSize.Height - _lblCompact.Height) / 2));
        }

        private void ApplyCompactMode()
        {
            if (_compactMode)
            {
                if (_lblCompact == null)
                {
                    _lblCompact = new Guna.UI2.WinForms.Guna2HtmlLabel
                    {
                        BackColor = Color.Transparent,
                        ForeColor = _dimColor,
                        Font      = lblClock.Font,
                        AutoSize  = true,
                        Text      = "CPU  --°C  |  GPU  --°C  |  RAM  --  |  CLK  -- GHz",
                    };
                    this.Controls.Add(_lblCompact);
                }
                if (!_isCompactApplied)
                {
                    _hiddenForCompact.Clear();
                    foreach (Control c in this.Controls)
                        if (c != _lblCompact && c.Visible) { _hiddenForCompact.Add(c); c.Visible = false; }
                    _isCompactApplied = true;
                }

                this.MinimumSize = Size.Empty;
                this.MaximumSize = Size.Empty;
                this.MinimumSize = new Size(660, 32);
                this.MaximumSize = new Size(660, 32);
                this.ClientSize  = new Size(660, 32);
                _lblCompact.Visible = true;
                _lblCompact.BringToFront();
                UpdateCompactLabel(_lastSnap, _lastCpuMHz);
                PositionCompactLabel();
            }
            else
            {
                if (_lblCompact != null) _lblCompact.Visible = false;
                if (_isCompactApplied)
                {
                    foreach (var c in _hiddenForCompact) c.Visible = true;
                    _hiddenForCompact.Clear();
                    _isCompactApplied = false;
                }
                int h = _showSparklines ? 238 : 192;
                this.MinimumSize = Size.Empty;
                this.MaximumSize = Size.Empty;
                this.MinimumSize = new Size(420, h);
                this.MaximumSize = new Size(420, h);
                this.ClientSize  = new Size(420, h);
            }
            var wa = Screen.FromControl(this).WorkingArea;
            int x = Math.Max(wa.Left, Math.Min(this.Left, wa.Right  - this.Width));
            int y = Math.Max(wa.Top,  Math.Min(this.Top,  wa.Bottom - this.Height));
            if (x != this.Left || y != this.Top) this.Location = new Point(x, y);
            if (_compactItem != null && _compactItem.Checked != _compactMode) _compactItem.Checked = _compactMode;
        }

        private void UpdateNetSpeed()
        {
            if (!_showNetSpeed) { _netSpeedText = ""; return; }
            try
            {
                long rx = 0, tx = 0;
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                     || ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                    try
                    {
                        var stats = ni.GetIPv4Statistics();
                        rx += stats.BytesReceived;
                        tx += stats.BytesSent;
                    }
                    catch { }
                }
                var now = DateTime.UtcNow;
                double elapsed = (now - _prevNetTime).TotalSeconds;
                if (_prevNetTime != DateTime.MinValue && elapsed > 0.1 && rx >= _prevNetRx && tx >= _prevNetTx)
                {
                    double rxRate = (rx - _prevNetRx) / elapsed;
                    double txRate = (tx - _prevNetTx) / elapsed;
                    _lastNetRxRate = rxRate;
                    _lastNetTxRate = txRate;
                    _hasNetRate = true;
                    _netSpeedText = Logic.FormatNetSpeed(rxRate, txRate, _netSpeedBits);
                    PushSample(_netHistory, (float)(rxRate + txRate));
                }
                _prevNetRx = rx;
                _prevNetTx = tx;
                _prevNetTime = now;
            }
            catch { }
        }

        private void UpdateCompactLabel(SensorSnapshot s, float cpuMHz)
        {
            if (s != null) { _lastSnap = s; _lastCpuMHz = cpuMHz; }
            if (!_compactMode || _lblCompact == null) return;
            if (s == null) s = _lastSnap;
            if (s == null) return;
            if (cpuMHz <= 0) cpuMHz = _lastCpuMHz;

            bool hot = Logic.GetTempLevel(s.CpuTemp.HasValue ? (float?)s.CpuTemp.Value : null) == TempLevel.Hot
                    || Logic.GetTempLevel(s.GpuTemp > 0 ? s.GpuTemp : (float?)null) == TempLevel.Hot;
            string cpu = s.CpuTemp.HasValue ? $"{s.CpuTemp}°C" : "--°C";
            string gpu = s.GpuTemp > 0 ? $"{(int)s.GpuTemp}°C" : "--°C";
            string ram = (s.RamUsedGB > 0 || s.RamAvailableGB > 0)
                ? $"{s.RamUsedGB:F1}/{s.RamUsedGB + s.RamAvailableGB:F0} GB" : "--";
            string clk = cpuMHz > 0 ? $"{cpuMHz / 1000f:F2} GHz" : "-- GHz";

            string fpsPart = _fpsReader?.CurrentFps is int fps ? $"  |  {fps} FPS" : "";
            string netPart = (_showNetSpeed && !string.IsNullOrEmpty(_netSpeedText)) ? $"  |  {_netSpeedText}" : "";
            _lblCompact.Text      = $"CPU  {cpu}  |  GPU  {gpu}  |  RAM  {ram}  |  CLK  {clk}{fpsPart}{netPart}";
            _lblCompact.ForeColor = hot ? Color.Red : _dimColor;
            PositionCompactLabel();
        }

        private void ApplySensorResults(SensorSnapshot s, float cpuMHz)
        {
            if (s.CpuLoad.HasValue)
            {
                _lastCpuLoad   = s.CpuLoad.Value;
                pbCPU.Value    = _lastCpuLoad;
                lblCpuPct.Text = $"{_lastCpuLoad}%";
                CenterLabel(lblCpuPct, pbCPU);
                PushSample(_cpuHistory, _lastCpuLoad);
            }
            if (s.GpuLoad.HasValue)
            {
                _lastGpuLoad   = s.GpuLoad.Value;
                pbGPU.Value    = _lastGpuLoad;
                lblGpuPct.Text = $"{_lastGpuLoad}%";
                CenterLabel(lblGpuPct, pbGPU);
                PushSample(_gpuHistory, _lastGpuLoad);
            }
            UpdateNetSpeed();
            if (_lblNet != null)
            {
                _lblNet.Visible = _showNetSpeed && !_isCompactApplied;
                if (_lblNet.Visible)
                    _lblNet.Text = string.IsNullOrEmpty(_netSpeedText) ? "NET  --" : _netSpeedText;
            }
            if (!_isCompactApplied && _showSparklines) this.Invalidate();
            if (s.GpuTemp > 0)
            {
                lblGpuTemp.Text      = $"GPU  {(int)s.GpuTemp}°C";
                lblGpuTemp.ForeColor = TempColor(Logic.GetTempLevel(s.GpuTemp), Color.Cyan);
            }

            lblCpuTemp.Text = s.CpuTemp.HasValue ? $"CPU  {s.CpuTemp}°C" : "CPU  --°C";
            lblCpuTemp.ForeColor = TempColor(Logic.GetTempLevel(s.CpuTemp.HasValue ? (float?)s.CpuTemp.Value : null), _dimColor);
            UpdateCompactLabel(s, cpuMHz);
            UpdateSensorHealth(s.CpuTemp.HasValue || s.CpuWatts > 0);

            if (s.RamUsedGB > 0 || s.RamAvailableGB > 0)
                lblRam.Text = $"RAM  {s.RamUsedGB:F1} / {s.RamUsedGB + s.RamAvailableGB:F0} GB";

            if (cpuMHz > 0)
            {
                float ghz = cpuMHz / 1000f;
                lblClock.Text      = $"CLK  {ghz:F2} GHz";
                lblClock.ForeColor = ghz >= 5.0f ? Color.Orange : Color.FromArgb(120, 220, 255);
            }
            else
            {
                lblClock.Text      = "CLK  -- GHz";
                lblClock.ForeColor = Color.FromArgb(120, 220, 255);
            }

            if (_hvciEnabled)
            {
                if (_lblGpuDetail != null)
                    _lblGpuDetail.Text =
                        $"HOT  {(s.GpuHotspotTemp > 0 ? $"{(int)s.GpuHotspotTemp}°C" : "--°C")}" +
                        $"  |  GPU  {(s.GpuWatts > 0 ? $"{(int)s.GpuWatts}W" : "--W")}";
                if (_lblSsdTemp != null)
                    _lblSsdTemp.Text = s.SsdTemp > 0 ? $"SSD  {(int)s.SsdTemp}°C" : "SSD  --°C";
            }
            else
            {
                lblPower.Text = $"PWR  {Watts(s.CpuWatts)} | {Watts(s.GpuWatts)}";
            }

            if (s.VramTotalMB > 0)
            {
                lblVramTag.Text = $"VRAM {s.VramUsedMB / 1024f:F1}/{s.VramTotalMB / 1024f:F0} GB";
                pbVram.Value    = (int)Math.Max(0f, Math.Min(s.VramUsedMB / s.VramTotalMB * 100f, 100f));
            }

            UpdateTrayTooltip(s);
        }

        private static string Watts(float w) => w > 0 ? $"{w:F0}W" : "--W";

        private void UpdateTrayTooltip(SensorSnapshot s)
        {
            if (_trayIcon == null) return;

            string cpuTemp = s.CpuTemp.HasValue ? s.CpuTemp + "°C" : "--°C";
            string ram     = s.RamUsedGB > 0 ? $"{s.RamUsedGB:F1} / {s.RamUsedGB + s.RamAvailableGB:F0} GB" : "-- GB";

            // NotifyIcon.Text is capped at 127 chars by Windows
            string tip = $"CPU  {_lastCpuLoad}%  {cpuTemp}  {Watts(s.CpuWatts)}\nGPU  {_lastGpuLoad}%  {Watts(s.GpuWatts)}\nRAM  {ram}";
            if (tip.Length > 127) tip = tip.Substring(0, 127);
            _trayIcon.Text = tip;
        }

        private float GetCpuClockPerf()
        {
            try
            {
                if (_cpuPerfCounter == null || _cpuMaxClockMHz <= 0) return 0;
                return _cpuPerfCounter.NextValue() / 100f * _cpuMaxClockMHz;
            }
            catch { return 0; }
        }

        // ── Helpers ───────────────────────────────────────────────────────
        private static void CenterLabel(
            Guna.UI2.WinForms.Guna2HtmlLabel label,
            System.Windows.Forms.Control parent)
        {
            label.Width = parent.Width;
            label.Left  = 0;
            var sz     = TextRenderer.MeasureText(label.Text, label.Font);
            // Guna2HtmlLabel adds ~2px internal top-padding; subtract to compensate
            label.Top  = (parent.Height - sz.Height) / 2 - 2;
        }

        private static void PushSample(Queue<float> q, float val)
        {
            if (q.Count >= 40) q.Dequeue();
            q.Enqueue(val);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (_isCompactApplied || !_showSparklines) return;

            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int y = 190, h = 40, w = 124, gap = 12;
            DrawSparkline(e.Graphics, _cpuHistory, "CPU", 100f, new Rectangle(12, y, w, h), Color.FromArgb(0, 210, 255));
            DrawSparkline(e.Graphics, _gpuHistory, "GPU", 100f, new Rectangle(12 + w + gap, y, w, h), Color.FromArgb(120, 170, 255));
            float netMax = 1024f;
            foreach (float v in _netHistory) if (v > netMax) netMax = v;
            DrawSparkline(e.Graphics, _netHistory, "NET", netMax, new Rectangle(12 + (w + gap) * 2, y, w, h), Color.FromArgb(80, 235, 175));
        }

        private void DrawSparkline(Graphics g, Queue<float> data, string title, float maxVal, Rectangle rect, Color color)
        {
            using (var bg = new SolidBrush(Color.FromArgb(18, 22, 42)))
            using (var border = new Pen(Color.FromArgb(45, color.R, color.G, color.B), 1f))
            {
                g.FillRectangle(bg, rect);
                g.DrawRectangle(border, rect);
            }
            using (var font = new Font("Consolas", 7f))
            using (var tb = new SolidBrush(Color.FromArgb(180, color.R, color.G, color.B)))
                g.DrawString(title, font, tb, rect.X + 4, rect.Y + 2);

            if (data.Count < 2) return;
            var pts = new PointF[data.Count];
            int i = 0;
            float dx = (float)(rect.Width - 4) / (data.Count - 1);
            foreach (float v in data)
            {
                float norm = (float.IsNaN(v) || float.IsInfinity(v) || maxVal <= 0f)
                    ? 0f
                    : Math.Max(0f, Math.Min(1f, v / maxVal));
                pts[i] = new PointF(rect.X + 2 + i * dx, rect.Bottom - 3 - norm * (rect.Height - 16));
                i++;
            }

            var fillPts = new PointF[pts.Length + 2];
            Array.Copy(pts, fillPts, pts.Length);
            fillPts[pts.Length]     = new PointF(pts[pts.Length - 1].X, rect.Bottom - 2);
            fillPts[pts.Length + 1] = new PointF(pts[0].X, rect.Bottom - 2);
            using (var fill = new SolidBrush(Color.FromArgb(45, color.R, color.G, color.B)))
                g.FillPolygon(fill, fillPts);
            using (var pen = new Pen(color, 1.5f))
                g.DrawLines(pen, pts);
        }
    }
}
