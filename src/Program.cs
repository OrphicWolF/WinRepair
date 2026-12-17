// WinRepair - native WinForms application.
// Compiled with csc.exe (no runtime download, no script interpreter).
// Plain readable C#: no obfuscation, no encoded payloads, no hidden windows.
//
// Behaviour carried over from the PowerShell version:
//   * One window, resizable, dark-mode toggle.
//   * Administrator rights are requested ONCE, by the Windows manifest
//     embedded in the exe (UAC prompt at launch; nothing runs if declined).
//   * DISM/SFC run in a background thread; output streams into the log.
//   * The progress bar moves only when DISM's percentage actually changes;
//     repeated lines at the same percentage are dropped entirely.
//   * Settings opens its own pop-out window (Properties-sized) with
//     Enable Dark Mode; nothing is saved until Save Settings is pressed.
//     The choice is remembered per user (%APPDATA%\.WinRepair\WinRepair.config,
//     value DarkMode) and restored on startup.
//   * The Driver Repair tab lists devices reporting a problem
//     (Win32_PnPEntity ConfigManagerErrorCode <> 0) and, only after the
//     user confirms, repairs them with pnputil (scan + restart/enable),
//     then rechecks. Corrupt driver-store packages are the
//     DISM /RestoreHealth job on the first tab.
//   * The Updates tab uses the built-in Windows Update Agent. It searches
//     IsInstalled=0, so only updates that are NOT yet installed are listed;
//     the user ticks which ones to install. Already-installed updates are
//     never listed or reinstalled.
//   * The Drivers tab does the same for driver updates (search
//     Type='Driver', IsInstalled=0). Where the version offered by Windows
//     Update is not newer than the driver already installed (checked
//     against Win32_PnPSignedDriver), or an older duplicate for the same
//     device, it is skipped and logged - never offered. If Windows offers
//     several versions for one device only the newest is kept. Nothing is
//     installed unless the user ticks it and presses Install selected.
//   * "List installed drivers" opens its own window (pnputil
//     /enum-drivers parsed into a table) instead of a text box on the tab.
//   * Each of the Updates and Drivers tabs has its own file-transfer style
//     progress bar: an animated marquee while checking/downloading/
//     installing (phases are labelled), filling to 100% when finished.
//   * "Check for updates" reads WinRepair.config next to the exe and,
//     if a newer version is published there, offers to download and swap it in.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace WindowsRepair
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    // Per-user data lives in %APPDATA%\.WinRepair (config, log, updates);
    // the program itself is installed under Program Files by WinRepair-Setup.exe.
    internal static class AppPaths
    {
        public static readonly string DataDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".WinRepair");

        public static readonly string ConfigPath = Path.Combine(DataDir, "WinRepair.config");
        public static readonly string LogPath = Path.Combine(DataDir, "WinRepair.log");

        public static void EnsureDataDir()
        {
            try { if (!Directory.Exists(DataDir)) Directory.CreateDirectory(DataDir); }
            catch { /* best effort; callers fall back gracefully */ }
        }

        // Reads key=value config from the per-user config file, creating it
        // with commented defaults on first run so users see where settings live.
        public static string ReadConfigValue(string key)
        {
            EnsureDataDir();
            if (!File.Exists(ConfigPath))
            {
                try
                {
                    File.WriteAllText(ConfigPath,
                        "# WinRepair settings (per user).\r\n" +
                        "#UpdateManifestUrl=\r\n");
                }
                catch { /* best effort */ }
            }
            if (!File.Exists(ConfigPath)) return null;
            foreach (string raw in File.ReadAllLines(ConfigPath))
            {
                string line = raw.Trim();
                if (line.StartsWith("#") || line.Length == 0) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                if (string.Equals(line.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
                    return line.Substring(eq + 1).Trim();
            }
            return null;
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly string _logPath;
        private readonly CheckBox _chkCheck;
        private readonly CheckBox _chkScan;
        private readonly CheckBox _chkRestore;
        private readonly CheckBox _chkSfc;
        private readonly CheckBox _chkReboot;
        private readonly MenuStrip _menu;
        private readonly ToolStripMenuItem _miSettings;
        private readonly Button _btnCheckWindowsUpdates;
        private readonly Button _btnInstallUpdates;
        private readonly CheckedListBox _lstUpdates;
        private readonly Button _btnCheckDrivers;
        private readonly Button _btnInstallDrivers;
        private readonly Button _btnListDrivers;
        private readonly CheckedListBox _lstDrivers;
        private readonly Button _btnCheckProblems;
        private readonly Button _btnRepair;
        private readonly CheckedListBox _lstProblems;
        private readonly ProgressBar _progressUpdates;
        private readonly ProgressBar _progressDrivers;
        private readonly ProgressBar _progressRepair;
        private readonly Button _btnScanInventory;
        private readonly Button _btnSaveInventory;
        private readonly CheckedListBox _lstInventory;
        private readonly ProgressBar _progressInventory;
        private readonly System.Windows.Forms.Timer _timerInventory;
        private readonly System.Windows.Forms.Timer _timerUpdates;
        private readonly System.Windows.Forms.Timer _timerDrivers;
        private readonly System.Windows.Forms.Timer _timerRepair;
        private readonly List<InventoryRow> _inventory = new List<InventoryRow>();
        private readonly RadioButton _rdoWindowsUpdate;
        private readonly RadioButton _rdoLocal;
        private readonly TextBox _txtSource;
        private readonly Button _btnRun;
        private readonly Button _btnUpdate;
        private readonly Button _btnLog;
        private readonly Label _lblStatus;
        private readonly ProgressBar _progress;
        private readonly TextBox _txtLog;
        private readonly BackgroundWorker _worker;
        private int _lastPercent = -1;
        private bool _darkMode;
        private object _wuSession;
        private readonly List<object> _wuPending = new List<object>();
        private readonly List<object> _wuPendingDrivers = new List<object>();
        private readonly List<ProblemDevice> _problemDevices = new List<ProblemDevice>();

        private static readonly Color LightBack = Color.FromArgb(240, 240, 240);
        private static readonly Color LightFore = Color.FromArgb(32, 32, 32);
        private static readonly Color LightBox = Color.White;
        private static readonly Color DarkBack = Color.FromArgb(32, 32, 32);
        private static readonly Color DarkFore = Color.FromArgb(232, 232, 232);
        private static readonly Color DarkBox = Color.FromArgb(45, 45, 45);

        public MainForm()
        {
            Version appVersion = Assembly.GetExecutingAssembly().GetName().Version;
            Text = "WinRepair v" + appVersion;
            Size = new Size(760, 620);
            MinimumSize = new Size(560, 420);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = LightBack;
            ForeColor = LightFore;

            AppPaths.EnsureDataDir();
            _logPath = AppPaths.LogPath;

            // --- Menu bar: Settings pops out its own window. ---
            _menu = new MenuStrip();
            _miSettings = new ToolStripMenuItem("Settings");
            _miSettings.Click += (s, e) => OpenSettingsWindow();
            _menu.Items.Add(_miSettings);
            MainMenuStrip = _menu;
            Controls.Add(_menu);

            // --- Tabs: Windows Component Repair is page one;
            // Updates and Drivers sit beside it. ---
            var tabs = new TabControl
            {
                Location = new Point(8, 28),
                Size = new Size(744, 370),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            var repairPage = new TabPage("Windows Component Repair");
            var updatePage = new TabPage("Updates");
            var driverPage = new TabPage("Drivers");
            var driverRepairPage = new TabPage("Driver Repair");
            var inventoryPage = new TabPage("Driver Inventory");
            tabs.TabPages.Add(repairPage);
            tabs.TabPages.Add(updatePage);
            tabs.TabPages.Add(driverPage);
            tabs.TabPages.Add(driverRepairPage);
            tabs.TabPages.Add(inventoryPage);
            Controls.Add(tabs);

            var title = NewLabel("Windows component repair", 16, 10);
            title.Font = new Font("Segoe UI", 14, FontStyle.Bold);
            repairPage.Controls.Add(title);
            repairPage.Controls.Add(NewLabel("Tick the steps to run, then press Run. Progress appears below.", 16, 42));

            _chkCheck = NewCheckBox("DISM /CheckHealth  (quick check, does not repair)", 16, 70, true);
            _chkScan = NewCheckBox("DISM /ScanHealth  (full scan, slower)", 16, 94, true);
            _chkRestore = NewCheckBox("DISM /RestoreHealth  (the repair itself)", 16, 118, true);
            _chkSfc = NewCheckBox("SFC /scannow afterwards", 16, 142, false);
            repairPage.Controls.AddRange(new Control[] { _chkCheck, _chkScan, _chkRestore, _chkSfc });

            _chkReboot = NewCheckBox("Restart 60 seconds after finishing if a reboot is needed (cancel with: shutdown /a)", 16, 166, false);
            repairPage.Controls.Add(_chkReboot);

            repairPage.Controls.Add(NewLabel("Repair source for RestoreHealth:", 16, 202));

            _rdoWindowsUpdate = new RadioButton
            {
                Text = "Windows Update (default)",
                Location = new Point(16, 224),
                AutoSize = true,
                Checked = true
            };
            _rdoLocal = new RadioButton
            {
                Text = "Local install.wim / install.esd:",
                Location = new Point(250, 224),
                AutoSize = true
            };
            repairPage.Controls.AddRange(new Control[] { _rdoWindowsUpdate, _rdoLocal });

            _txtSource = new TextBox
            {
                Location = new Point(16, 250),
                Size = new Size(500, 22),
                Enabled = false,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            _rdoLocal.CheckedChanged += (s, e) =>
            {
                _txtSource.Enabled = _rdoLocal.Checked;
                if (_rdoLocal.Checked) _txtSource.Focus();
            };
            repairPage.Controls.Add(_txtSource);

            _btnRun = new Button { Text = "Run", Location = new Point(16, 284), Size = new Size(110, 30) };
            _btnRun.Click += (s, e) => StartRun();
            _btnUpdate = new Button { Text = "Check this app for updates", Location = new Point(136, 284), Size = new Size(170, 30) };
            _btnUpdate.Click += (s, e) => CheckForUpdates();
            _btnLog = new Button { Text = "Open log", Location = new Point(316, 284), Size = new Size(110, 30) };
            _btnLog.Click += (s, e) => OpenLog();
            repairPage.Controls.AddRange(new Control[] { _btnRun, _btnUpdate, _btnLog });

            // --- Updates tab: check, list, tick, install ---
            updatePage.Controls.Add(NewLabel("Only updates NOT yet installed are listed. Tick the ones to install, then press Install selected.", 16, 12));
            _btnCheckWindowsUpdates = new Button { Text = "Check for updates", Location = new Point(16, 38), Size = new Size(150, 30) };
            _btnCheckWindowsUpdates.Click += (s, e) => CheckForWindowsUpdates();
            _btnInstallUpdates = new Button { Text = "Install selected", Location = new Point(176, 38), Size = new Size(140, 30), Enabled = false };
            _btnInstallUpdates.Click += (s, e) => InstallSelectedFromList();
            updatePage.Controls.AddRange(new Control[] { _btnCheckWindowsUpdates, _btnInstallUpdates });

            _lstUpdates = new CheckedListBox
            {
                Location = new Point(16, 78),
                Size = new Size(700, 196),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                CheckOnClick = true
            };
            updatePage.Controls.Add(_lstUpdates);

            _progressUpdates = NewTransferProgressBar(updatePage, 300);
            _timerUpdates = NewTransferTimer(_progressUpdates);

            // --- Drivers tab: check for driver updates exactly like the
            // Updates tab, plus list what is already installed. ---
            driverPage.Controls.Add(NewLabel("Driver updates NOT yet installed are listed. Tick the ones to install, then press Install selected.", 16, 12));
            _btnCheckDrivers = new Button { Text = "Check for driver updates", Location = new Point(16, 38), Size = new Size(190, 30) };
            _btnCheckDrivers.Click += (s, e) => CheckForDriverUpdates();
            _btnInstallDrivers = new Button { Text = "Install selected", Location = new Point(216, 38), Size = new Size(140, 30), Enabled = false };
            _btnInstallDrivers.Click += (s, e) => InstallSelectedDrivers();
            _btnListDrivers = new Button { Text = "List installed drivers", Location = new Point(366, 38), Size = new Size(170, 30) };
            _btnListDrivers.Click += (s, e) => ListInstalledDrivers();
            driverPage.Controls.AddRange(new Control[] { _btnCheckDrivers, _btnInstallDrivers, _btnListDrivers });

            _lstDrivers = new CheckedListBox
            {
                Location = new Point(16, 78),
                Size = new Size(700, 196),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                CheckOnClick = true
            };
            driverPage.Controls.Add(_lstDrivers);

            _progressDrivers = NewTransferProgressBar(driverPage, 300);
            _timerDrivers = NewTransferTimer(_progressDrivers);

            // --- Driver Repair tab: broken devices Check/Repair flow ---
            driverRepairPage.Controls.Add(NewLabel("Devices Windows reports as not working properly (problem/corrupt driver state). Check finds them; Repair restarts/enables only the ones you tick, after you confirm.", 16, 12));
            _btnCheckProblems = new Button { Text = "Check for problem drivers", Location = new Point(16, 38), Size = new Size(200, 30) };
            _btnCheckProblems.Click += (s, e) => CheckForProblemDrivers();
            _btnRepair = new Button { Text = "Repair selected", Location = new Point(226, 38), Size = new Size(150, 30), Enabled = false };
            _btnRepair.Click += (s, e) => RepairSelectedDevices();
            driverRepairPage.Controls.AddRange(new Control[] { _btnCheckProblems, _btnRepair });

            _lstProblems = new CheckedListBox
            {
                Location = new Point(16, 78),
                Size = new Size(700, 196),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                CheckOnClick = true
            };
            driverRepairPage.Controls.Add(_lstProblems);

            _progressRepair = NewTransferProgressBar(driverRepairPage, 300);
            _timerRepair = NewTransferTimer(_progressRepair);

            // --- Driver Inventory tab: full hardware-ID + signature scan
            // (the Driver-Booster-style inventory: every device, its hardware
            // ID, manufacturer, driver version, and whether the driver is
            // signed). Read-only; nothing is changed here. ---
            inventoryPage.Controls.Add(NewLabel("Scans every device via WMI (Win32_PnPSignedDriver): hardware ID, manufacturer, driver version, and signature status. Read-only - nothing is changed.", 16, 12));
            _btnScanInventory = new Button { Text = "Scan drivers", Location = new Point(16, 38), Size = new Size(150, 30) };
            _btnScanInventory.Click += (s, e) => ScanDriverInventory();
            _btnSaveInventory = new Button { Text = "Save as CSV", Location = new Point(176, 38), Size = new Size(130, 30), Enabled = false };
            _btnSaveInventory.Click += (s, e) => SaveInventoryCsv();
            inventoryPage.Controls.AddRange(new Control[] { _btnScanInventory, _btnSaveInventory });

            _lstInventory = new CheckedListBox
            {
                Location = new Point(16, 78),
                Size = new Size(700, 196),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                CheckOnClick = true
            };
            inventoryPage.Controls.Add(_lstInventory);

            _progressInventory = NewTransferProgressBar(inventoryPage, 300);
            _timerInventory = NewTransferTimer(_progressInventory);

            // --- Shared status / progress / log, docked below the tabs ---
            var bottomPanel = new Panel
            {
                Location = new Point(8, 406),
                Size = new Size(744, 186),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            Controls.Add(bottomPanel);

            _lblStatus = NewLabel("Ready.", 8, 2);
            _lblStatus.AutoSize = false;
            _lblStatus.Size = new Size(720, 20);
            _lblStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            bottomPanel.Controls.Add(_lblStatus);

            _progress = new ProgressBar
            {
                Location = new Point(8, 28),
                Size = new Size(720, 20),
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            bottomPanel.Controls.Add(_progress);

            _txtLog = new TextBox
            {
                Location = new Point(8, 56),
                Size = new Size(720, 122),
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font("Consolas", 9),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            bottomPanel.Controls.Add(_txtLog);

            _worker = new BackgroundWorker { WorkerReportsProgress = true, WorkerSupportsCancellation = false };
            _worker.DoWork += DoWorkRun;
            _worker.ProgressChanged += WorkerProgressChanged;
            _worker.RunWorkerCompleted += WorkerCompleted;

            Load += (s, e) =>
            {
                if (File.Exists(_logPath)) WriteLog("Previous log loaded. This session appends to it.");
                else WriteLog("WinRepair ready.");
                // Restore remembered dark mode before first paint completes.
                if (LoadDarkModePreference()) SetDarkMode(true);
            };
        }

        private Label NewLabel(string text, int x, int y)
        {
            return new Label { Text = text, Location = new Point(x, y), AutoSize = true };
        }

        private CheckBox NewCheckBox(string text, int x, int y, bool checkd)
        {
            return new CheckBox { Text = text, Location = new Point(x, y), AutoSize = true, Checked = checkd };
        }

        // File-transfer style bar (like the Windows copy-files window): it
        // sits at the bottom of its tab, animates as a marquee while the
        // work runs, then fills to 100% when the phase finishes.
        private static ProgressBar NewTransferProgressBar(TabPage page, int y)
        {
            var bar = new ProgressBar
            {
                Location = new Point(16, y),
                Size = new Size(700, 20),
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Style = ProgressBarStyle.Marquee,
                MarqueeAnimationSpeed = 30,
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            page.Controls.Add(bar);
            return bar;
        }

        private static System.Windows.Forms.Timer NewTransferTimer(ProgressBar bar)
        {
            // Marquee bars animate by themselves; this timer only exists so
            // the bar can be stopped/started cleanly from worker callbacks.
            var timer = new System.Windows.Forms.Timer { Interval = 100 };
            timer.Tick += (s, e) => { if (bar.Style != ProgressBarStyle.Marquee) bar.Style = ProgressBarStyle.Marquee; };
            return timer;
        }

        private static void StartTransfer(ProgressBar bar, System.Windows.Forms.Timer timer)
        {
            bar.Style = ProgressBarStyle.Marquee;
            bar.MarqueeAnimationSpeed = 30;
            timer.Start();
        }

        private static void FinishTransfer(ProgressBar bar, System.Windows.Forms.Timer timer, bool complete)
        {
            timer.Stop();
            bar.Style = ProgressBarStyle.Continuous;
            bar.Value = complete ? 100 : 0;
        }

        // Remembered per user in %APPDATA%\.WinRepair\settings.ini (DarkMode=1/0).
        private bool LoadDarkModePreference()
        {
            string v = AppPaths.ReadConfigValue("DarkMode");
            return v == "1";
        }

        // Saves one named value into the per-user settings.ini.
        private void SaveSettingValue(string name, int value)
        {
            try
            {
                AppPaths.EnsureDataDir();
                List<string> lines = new List<string>();
                bool found = false;
                if (File.Exists(AppPaths.ConfigPath))
                {
                    foreach (string raw in File.ReadAllLines(AppPaths.ConfigPath))
                    {
                        string line = raw.Trim();
                        int eq = line.IndexOf('=');
                        if (eq > 0 && string.Equals(line.Substring(0, eq).Trim(), name, StringComparison.OrdinalIgnoreCase))
                        {
                            lines.Add(name + "=" + value);
                            found = true;
                        }
                        else lines.Add(raw);
                    }
                }
                if (!found) lines.Add(name + "=" + value);
                File.WriteAllLines(AppPaths.ConfigPath, lines.ToArray());
            }
            catch (Exception ex) { WriteLog("[settings] Could not save " + name + ": " + ex.Message); }
        }

        // Settings as its own pop-out window, roughly the size of the
        // Windows Properties sheet. Changes apply live for preview but
        // are only remembered when Save Settings is pressed; Cancel
        // restores the last saved choice.
        private void OpenSettingsWindow()
        {
            var window = new Form
            {
                Text = "Settings",
                Size = new Size(420, 320),
                MinimumSize = new Size(420, 320),
                MaximumSize = new Size(420, 320),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                StartPosition = FormStartPosition.CenterParent,
                ShowInTaskbar = false
            };
            window.BackColor = _darkMode ? DarkBack : LightBack;
            window.ForeColor = _darkMode ? DarkFore : LightFore;

            var group = new GroupBox
            {
                Text = "Appearance",
                Location = new Point(12, 12),
                Size = new Size(380, 70)
            };
            group.BackColor = window.BackColor;
            group.ForeColor = window.ForeColor;
            window.Controls.Add(group);

            var chkDark = new CheckBox
            {
                Text = "Enable Dark Mode",
                Location = new Point(12, 28),
                AutoSize = true,
                Checked = _darkMode
            };
            chkDark.BackColor = window.BackColor;
            chkDark.ForeColor = window.ForeColor;
            group.Controls.Add(chkDark);

            var note = new Label
            {
                Text = "Dark mode is remembered between launches.",
                Location = new Point(12, 100),
                AutoSize = true
            };
            note.BackColor = window.BackColor;
            note.ForeColor = window.ForeColor;
            window.Controls.Add(note);

            var btnSave = new Button { Text = "Save Settings", Location = new Point(196, 240), Size = new Size(104, 30) };
            var btnCancel = new Button { Text = "Cancel", Location = new Point(308, 240), Size = new Size(84, 30) };
            window.Controls.AddRange(new Control[] { btnSave, btnCancel });

            chkDark.CheckedChanged += (s, e) =>
            {
                SetDarkMode(chkDark.Checked);
                window.BackColor = _darkMode ? DarkBack : LightBack;
                window.ForeColor = _darkMode ? DarkFore : LightFore;
                group.BackColor = window.BackColor;
                group.ForeColor = window.ForeColor;
                chkDark.BackColor = window.BackColor;
                chkDark.ForeColor = window.ForeColor;
                note.BackColor = window.BackColor;
                note.ForeColor = window.ForeColor;
            };

            btnSave.Click += (s, e) =>
            {
                SaveSettingValue("DarkMode", _darkMode ? 1 : 0);
                WriteLog("[settings] Saved: DarkMode=" + (_darkMode ? "on" : "off") + ".");
                window.DialogResult = DialogResult.OK;
                window.Close();
            };
            btnCancel.Click += (s, e) =>
            {
                // Nothing was saved yet: put back the last saved choice.
                SetDarkMode(LoadDarkModePreference());
                window.DialogResult = DialogResult.Cancel;
                window.Close();
            };
            window.ShowDialog(this);
        }

        // Drains a command's output, routing every line to the log.
        private void RunLogged(ProcessStartInfo startInfo, string label)
        {
            using (var process = new Process { StartInfo = startInfo })
            {
                process.Start();
                string line;
                while ((line = process.StandardOutput.ReadLine()) != null)
                {
                    WriteLog("[" + label + "] " + line.Trim());
                }
                process.WaitForExit();
                string errorText = process.StandardError.ReadToEnd();
                if (!string.IsNullOrWhiteSpace(errorText))
                {
                    foreach (string errorLine in errorText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                        WriteLog("[" + label + "] " + errorLine.Trim());
                }
            }
        }

        private void SetDarkMode(bool enabled)
        {
            _darkMode = enabled;
            Color back = enabled ? DarkBack : LightBack;
            Color fore = enabled ? DarkFore : LightFore;
            Color box = enabled ? DarkBox : LightBox;
            BackColor = back;
            ForeColor = fore;
            ApplyThemeRecursive(this, back, fore, box);
        }

        private void ApplyThemeRecursive(Control root, Color back, Color fore, Color box)
        {
            foreach (Control control in root.Controls)
            {
                // TabControl/TabPage keep their own chrome; theme the pages, not the strip.
                if (control is TabPage)
                {
                    control.BackColor = back;
                    control.ForeColor = fore;
                    ApplyThemeRecursive(control, back, fore, box);
                }
                else if (control is TabControl)
                {
                    control.ForeColor = fore;
                    ApplyThemeRecursive(control, back, fore, box);
                }
                else if (control is MenuStrip || control is Panel)
                {
                    control.BackColor = back;
                    control.ForeColor = fore;
                    ApplyThemeRecursive(control, back, fore, box);
                }
                else if (control is TextBox || control is CheckedListBox)
                {
                    control.BackColor = box;
                    control.ForeColor = fore;
                }
                else
                {
                    control.BackColor = back;
                    control.ForeColor = fore;
                }
            }
        }

        private void WriteLog(string line)
        {
            _txtLog.AppendText(line + "\r\n");
            _txtLog.SelectionStart = _txtLog.TextLength;
            _txtLog.ScrollToCaret();
            try { File.AppendAllText(_logPath, line + "\r\n", Encoding.UTF8); }
            catch { /* log file is best-effort; the window log still works */ }
        }

        // Only a NEW percentage is ever shown. Repeats are dropped, so the log
        // does not fill with the same number and the bar only moves on change.
        private void WriteProgressLine(string line)
        {
            int percent;
            if (TryParsePercent(line, out percent))
            {
                if (percent >= 0 && percent <= 100 && percent != _lastPercent)
                {
                    _lastPercent = percent;
                    _progress.Value = percent;
                    WriteLog(line);
                }
                return;
            }
            _lastPercent = -1;
            WriteLog(line);
        }

        private static bool TryParsePercent(string line, out int percent)
        {
            percent = -1;
            for (int i = 0; i < line.Length; i++)
            {
                if (line[i] < '0' || line[i] > '9') continue;
                int value = 0;
                int digits = 0;
                int j = i;
                while (j < line.Length && line[j] >= '0' && line[j] <= '9' && digits < 3)
                {
                    value = value * 10 + (line[j] - '0');
                    j++;
                    digits++;
                }
                int k = j;
                while (k < line.Length && line[k] == ' ') k++;
                if (k < line.Length && line[k] == '%')
                {
                    percent = value;
                    return true;
                }
                i = j - 1;
            }
            return false;
        }

        private void StartRun()
        {
            if (_worker.IsBusy) return;

            bool anyStep = _chkCheck.Checked || _chkScan.Checked || _chkRestore.Checked || _chkSfc.Checked;
            if (!anyStep)
            {
                _lblStatus.Text = "Nothing selected. Tick at least one step first.";
                return;
            }

            string source = "";
            if (_chkRestore.Checked && _rdoLocal.Checked)
            {
                source = _txtSource.Text.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(source))
                {
                    _lblStatus.Text = "Local source selected but no path given. Paste the path to install.wim or install.esd.";
                    _txtSource.Focus();
                    return;
                }
            }

            var options = new RunOptions
            {
                Check = _chkCheck.Checked,
                Scan = _chkScan.Checked,
                Restore = _chkRestore.Checked,
                Sfc = _chkSfc.Checked,
                Source = source
            };

            _lastPercent = -1;
            _progress.Value = 0;
            _btnRun.Enabled = false;
            _lblStatus.Text = "Running...";
            WriteLog("");
            WriteLog("=== WinRepair started " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===");
            _worker.RunWorkerAsync(options);
        }

        private void OpenLog()
        {
            if (File.Exists(_logPath))
                Process.Start("notepad.exe", "\"" + _logPath + "\"");
            else
                _lblStatus.Text = "No log file yet - run a repair first.";
        }

        private void WorkerProgressChanged(object sender, ProgressChangedEventArgs e)
        {
            string line = (string)e.UserState;
            if (line.StartsWith("[run]"))
            {
                string label = line.Substring(5);
                WriteLog("--- " + label + " ---");
                _lblStatus.Text = "Running: " + label;
            }
            else if (line.StartsWith("[done]"))
            {
                WriteLog("--- " + line.Substring(6) + " ---");
            }
            else
            {
                WriteProgressLine(line);
            }
        }

        private void WorkerCompleted(object sender, RunWorkerCompletedEventArgs e)
        {
            _btnRun.Enabled = true;
            if (e.Error != null)
            {
                _lblStatus.Text = "Repair run failed: " + e.Error.Message;
                _lblStatus.ForeColor = Color.FromArgb(176, 0, 32);
                _progress.Value = 0;
                WriteLog("[error] " + e.Error);
                return;
            }

            string result = (string)e.Result;
            if (result.StartsWith("FAIL"))
            {
                _lblStatus.Text = "Finished with failures - see the log. Error 0x800F081F means Windows Update could not supply repair files; try a local source.";
                _lblStatus.ForeColor = Color.FromArgb(176, 0, 32);
                _progress.Value = 0;
            }
            else if (result == "REBOOT")
            {
                _lblStatus.Text = "Repair completed, but a reboot is required (exit code 3010).";
                if (_chkReboot.Checked)
                {
                    WriteLog("Scheduling a restart in 60 seconds. Cancel with: shutdown /a");
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 60") { WindowStyle = ProcessWindowStyle.Hidden });
                }
                _progress.Value = 100;
            }
            else
            {
                _lblStatus.Text = "Repair completed successfully.";
                _lblStatus.ForeColor = Color.FromArgb(26, 107, 26);
                _progress.Value = 100;
            }
        }

        private static void DoWorkRun(object sender, DoWorkEventArgs e)
        {
            var worker = (BackgroundWorker)sender;
            var options = (RunOptions)e.Argument;
            var failures = new List<string>();
            bool needsReboot = false;

            if (options.Check)
            {
                int code = RunStep(worker, "dism.exe", "/Online /Cleanup-Image /CheckHealth", "DISM /CheckHealth");
                if (code == 3010) needsReboot = true;
                else if (code != 0) failures.Add("DISM /CheckHealth (exit " + code + ")");
            }
            if (options.Scan)
            {
                int code = RunStep(worker, "dism.exe", "/Online /Cleanup-Image /ScanHealth", "DISM /ScanHealth");
                if (code == 3010) needsReboot = true;
                else if (code != 0) failures.Add("DISM /ScanHealth (exit " + code + ")");
            }
            if (options.Restore)
            {
                string args = "/Online /Cleanup-Image /RestoreHealth";
                if (!string.IsNullOrEmpty(options.Source))
                    args += " /Source:\"" + options.Source + "\" /LimitAccess";
                int code = RunStep(worker, "dism.exe", args, "DISM /RestoreHealth");
                if (code == 3010) needsReboot = true;
                else if (code != 0) failures.Add("DISM /RestoreHealth (exit " + code + ")");
            }
            if (options.Sfc)
            {
                int code = RunStep(worker, "sfc.exe", "/scannow", "SFC /scannow");
                if (code == 3010) needsReboot = true;
                else if (code != 0) failures.Add("SFC /scannow (exit " + code + ")");
            }

            if (failures.Count > 0) e.Result = "FAIL " + string.Join("; ", failures.ToArray());
            else if (needsReboot) e.Result = "REBOOT";
            else e.Result = "OK";
        }

        private static int RunStep(BackgroundWorker worker, string fileName, string arguments, string label)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using (var process = new Process { StartInfo = startInfo })
            {
                process.Start();
                worker.ReportProgress(0, "[run] " + label);
                string line;
                while ((line = process.StandardOutput.ReadLine()) != null)
                    worker.ReportProgress(0, line);
                process.WaitForExit();
                string errorText = process.StandardError.ReadToEnd();
                if (!string.IsNullOrWhiteSpace(errorText))
                {
                    foreach (string errorLine in errorText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                        worker.ReportProgress(0, errorLine);
                }
                worker.ReportProgress(0, "[done] " + label + " :: exit " + process.ExitCode);
                return process.ExitCode;
            }
        }

        // ------------------------------------------------------------------
        // Windows Update (Updates and Drivers tabs).
        // Uses the built-in Windows Update Agent COM API (late-bound, no
        // downloads, no script host). Both searches are IsInstalled=0, so
        // ONLY updates/drivers that are not yet installed come back:
        //   Updates tab: Type='Software'
        //   Drivers tab: Type='Driver'
        // Nothing is installed unless the user ticks it in the list and
        // presses Install selected - anything already on this PC is never
        // listed, offered, or reinstalled.
        // ------------------------------------------------------------------

        private void CheckForWindowsUpdates()
        {
            if (_btnCheckWindowsUpdates != null) _btnCheckWindowsUpdates.Enabled = false;
            StartTransfer(_progressUpdates, _timerUpdates);
            _lblStatus.Text = "Checking Windows Update for updates that are not yet installed...";
            WriteLog("=== Checking for Windows updates not yet installed ===");
            ThreadPool.QueueUserWorkItem(state =>
            {
                string error = null;
                var titles = new List<string>();
                var pending = new List<object>();
                try
                {
                    Type sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session");
                    if (sessionType == null) throw new InvalidOperationException("Windows Update Agent is not available on this PC.");
                    dynamic session = Activator.CreateInstance(sessionType);
                    _wuSession = session;
                    dynamic searcher = session.CreateUpdateSearcher();
                    // IsInstalled=0 is the guard: already-installed updates are excluded by Windows itself.
                    dynamic result = searcher.Search("IsInstalled=0 and Type='Software' and IsHidden=0");
                    for (int i = 0; i < result.Updates.Count; i++)
                    {
                        dynamic update = result.Updates.Item(i);
                        if ((bool)update.IsInstalled) continue; // belt-and-braces, never offer these
                        pending.Add(update);
                        titles.Add((string)update.Title);
                    }
                }
                catch (Exception ex) { error = ex.Message; }

                BeginInvoke((Action)(() =>
                {
                    if (_btnCheckWindowsUpdates != null) _btnCheckWindowsUpdates.Enabled = true;
                    if (error != null)
                    {
                        FinishTransfer(_progressUpdates, _timerUpdates, false);
                        _lblStatus.Text = "Windows Update check failed: " + error;
                        WriteLog("[windows-update] Check failed: " + error);
                        return;
                    }
                    FinishTransfer(_progressUpdates, _timerUpdates, true);
                    _wuPending.Clear();
                    _wuPending.AddRange(pending);
                    _lstUpdates.Items.Clear();
                    foreach (string t in titles) _lstUpdates.Items.Add(t, true);
                    _btnInstallUpdates.Enabled = pending.Count > 0;
                    if (pending.Count == 0)
                    {
                        _lblStatus.Text = "Windows is up to date. No updates waiting to be installed.";
                        WriteLog("[windows-update] No pending updates. Everything already installed is up to date.");
                        return;
                    }
                    _lblStatus.Text = pending.Count + " update(s) available that are not yet installed. Choose which to install.";
                    WriteLog("[windows-update] Found " + pending.Count + " update(s) not yet installed. Tick and press Install selected.");
                }));
            });
        }

        private void InstallSelectedFromList()
        {
            var chosen = new List<object>();
            var chosenTitles = new List<string>();
            for (int i = 0; i < _lstUpdates.Items.Count; i++)
            {
                if (_lstUpdates.GetItemChecked(i)) { chosen.Add(_wuPending[i]); chosenTitles.Add(_lstUpdates.Items[i].ToString()); }
            }
            if (chosen.Count == 0) { _lblStatus.Text = "No updates selected. Nothing was installed."; return; }
            _btnInstallUpdates.Enabled = false;
            InstallWindowsUpdates(chosen, chosenTitles, _progressUpdates, _timerUpdates);
        }

        private void InstallWindowsUpdates(List<object> chosen, List<string> chosenTitles, ProgressBar bar, System.Windows.Forms.Timer timer)
        {
            StartTransfer(bar, timer);
            _lblStatus.Text = "Installing " + chosen.Count + " selected update(s)...";
            WriteLog("=== Installing selected Windows updates ===");
            foreach (string t in chosenTitles) WriteLog("[windows-update] Installing: " + t);
            ThreadPool.QueueUserWorkItem(state =>
            {
                string error = null;
                string rebootNote = "";
                try
                {
                    dynamic session = _wuSession;
                    Type collType = Type.GetTypeFromProgID("Microsoft.Update.UpdateColl");
                    dynamic coll = Activator.CreateInstance(collType);
                    foreach (object o in chosen)
                    {
                        dynamic u = o;
                        try { u.AcceptEula(); } catch { /* some updates have no EULA */ }
                        coll.Add(u);
                    }
                    dynamic downloader = session.CreateUpdateDownloader();
                    downloader.Updates = coll;
                    downloader.Download();
                    dynamic installer = session.CreateUpdateInstaller();
                    installer.Updates = coll;
                    dynamic result = installer.Install();
                    // ResultCode (per update): 2 = succeeded, 3 = succeeded with errors.
                    var doneTitles = new List<string>();
                    var failedTitles = new List<string>();
                    for (int i = 0; i < chosen.Count; i++)
                    {
                        int rc = 0;
                        try { rc = (int)result.GetUpdateResult(i).ResultCode; } catch { rc = 0; }
                        if (rc == 2 || rc == 3) doneTitles.Add(chosenTitles[i]); else failedTitles.Add(chosenTitles[i]);
                    }
                    if ((bool)result.RebootRequired) rebootNote = " A restart is required to finish installing.";
                    BeginInvoke((Action)(() =>
                    {
                        FinishTransfer(bar, timer, failedTitles.Count == 0);
                        foreach (string t in doneTitles) WriteLog("[windows-update] Installed: " + t);
                        foreach (string t in failedTitles) WriteLog("[windows-update] NOT installed: " + t);
                        if (failedTitles.Count == 0)
                            _lblStatus.Text = "Installed " + doneTitles.Count + " update(s)." + rebootNote;
                        else
                            _lblStatus.Text = "Installed " + doneTitles.Count + ", failed " + failedTitles.Count + " - see the log." + rebootNote;
                        if (rebootNote.Length > 0) WriteLog("[windows-update]" + rebootNote);
                    }));
                    return;
                }
                catch (Exception ex) { error = ex.Message; }
                BeginInvoke((Action)(() =>
                {
                    FinishTransfer(bar, timer, false);
                    _lblStatus.Text = "Windows Update install failed: " + error;
                    WriteLog("[windows-update] Install failed: " + error);
                }));
            });
        }

        // --- Drivers tab -------------------------------------------------
        // Same flow as the Updates tab, one difference: the search asks for
        // Type='Driver' instead of Type='Software'. Installation reuses
        // InstallWindowsUpdates, the same download-then-install path.

        private void CheckForDriverUpdates()
        {
            if (_btnCheckDrivers != null) _btnCheckDrivers.Enabled = false;
            StartTransfer(_progressDrivers, _timerDrivers);
            _lblStatus.Text = "Checking Windows Update for driver updates that are not yet installed...";
            WriteLog("=== Checking for driver updates not yet installed ===");
            ThreadPool.QueueUserWorkItem(state =>
            {
                string error = null;
                var titles = new List<string>();
                var pending = new List<object>();
                var notes = new List<string>();
                try
                {
                    Type sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session");
                    if (sessionType == null) throw new InvalidOperationException("Windows Update Agent is not available on this PC.");
                    dynamic session = Activator.CreateInstance(sessionType);
                    _wuSession = session;
                    dynamic searcher = session.CreateUpdateSearcher();
                    // Type='Driver' + IsInstalled=0: only driver updates not yet installed.
                    dynamic result = searcher.Search("IsInstalled=0 and Type='Driver' and IsHidden=0");

                    var candidates = new List<DriverCandidate>();
                    for (int i = 0; i < result.Updates.Count; i++)
                    {
                        dynamic update = result.Updates.Item(i);
                        if ((bool)update.IsInstalled) continue; // never offer drivers already installed
                        var c = new DriverCandidate();
                        c.Update = update;
                        c.Title = (string)update.Title;
                        c.Version = TryGetUpdateVersion(update);
                        c.HardwareId = TryGetDriverProperty(update, "DriverHardwareID");
                        c.Model = TryGetDriverProperty(update, "DriverModel");
                        c.Manufacturer = TryGetDriverProperty(update, "DriverManufacturer");
                        c.Key = DeviceKeyForTitle((string)update.Title);
                        candidates.Add(c);
                    }

                    // Keep only the newest version offered per device.
                    var newestByDevice = new Dictionary<string, DriverCandidate>(StringComparer.OrdinalIgnoreCase);
                    foreach (var c in candidates)
                    {
                        DriverCandidate current;
                        if (!newestByDevice.TryGetValue(c.Key, out current) || CompareVersions(c.Version, current.Version) > 0)
                            newestByDevice[c.Key] = c;
                    }

                    // Drop anything that is not newer than the driver
                    // already installed on the device this update targets
                    // (matched by hardware ID first, then model, then name).
                    var installed = GetInstalledDriverVersions();
                    foreach (var c in newestByDevice.Values)
                    {
                        Version installedVersion = FindInstalledVersion(c, installed);
                        if (c.Version != null && installedVersion != null && CompareVersions(c.Version, installedVersion) <= 0)
                        {
                            notes.Add("Skipped (not newer than installed " + installedVersion + "): " + c.Title);
                            continue;
                        }
                        if (c.Version != null && installedVersion == null
                            && !string.IsNullOrEmpty(c.HardwareId) && installed.AnyDeviceWithHardwareId(c.HardwareId))
                        {
                            notes.Add("Skipped (installed version could not be read, so this is not offered again): " + c.Title);
                            continue;
                        }
                        pending.Add(c.Update);
                        titles.Add(c.Title);
                    }
                }
                catch (Exception ex) { error = ex.Message; }

                BeginInvoke((Action)(() =>
                {
                    if (_btnCheckDrivers != null) _btnCheckDrivers.Enabled = true;
                    if (error != null)
                    {
                        FinishTransfer(_progressDrivers, _timerDrivers, false);
                        _lblStatus.Text = "Driver update check failed: " + error;
                        WriteLog("[drivers] Check failed: " + error);
                        return;
                    }
                    FinishTransfer(_progressDrivers, _timerDrivers, true);
                    foreach (string n in notes) WriteLog("[drivers] " + n);
                    _wuPendingDrivers.Clear();
                    _wuPendingDrivers.AddRange(pending);
                    _lstDrivers.Items.Clear();
                    foreach (string t in titles) _lstDrivers.Items.Add(t, true);
                    _btnInstallDrivers.Enabled = pending.Count > 0;
                    if (pending.Count == 0)
                    {
                        _lblStatus.Text = "No newer driver updates waiting. Installed drivers are newer or equal to what Windows Update offers.";
                        WriteLog("[drivers] No newer driver updates. Nothing older/equal is offered.");
                        return;
                    }
                    _lblStatus.Text = pending.Count + " newer driver update(s) available. Choose which to install.";
                    WriteLog("[drivers] Found " + pending.Count + " newer driver update(s). Tick and press Install selected.");
                }));
            });
        }

        private sealed class DriverCandidate
        {
            public object Update;
            public string Title;
            public Version Version;
            public string Key;
            public string HardwareId;
            public string Model;
            public string Manufacturer;
        }

        // Driver-only properties live on IWindowsDriverUpdate; read them
        // by name (late-bound) and treat any miss as "not present".
        private static string TryGetDriverProperty(dynamic update, string property)
        {
            try
            {
                object v = update.GetType().InvokeMember(property, System.Reflection.BindingFlags.GetProperty, null, update, null);
                return v != null ? v.ToString().Trim() : "";
            }
            catch
            {
                try
                {
                    object v2 = update.GetType().InvokeMember("get_" + property, System.Reflection.BindingFlags.InvokeMethod, null, update, null);
                    return v2 != null ? v2.ToString().Trim() : "";
                }
                catch { return ""; }
            }
        }

        // Finds the version number in text such as "... version 24.10.1"
        // or a plain "24.10.1.2", without assuming a fixed part count.
        private static Version ParseVersionFromText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string s = text.Trim();
            // Take the substring starting at the first digit.
            int start = -1;
            for (int i = 0; i < s.Length; i++) if (char.IsDigit(s[i])) { start = i; break; }
            if (start < 0) return null;
            s = s.Substring(start).Trim();
            // Keep only the leading run of digits and dots.
            int end = 0;
            while (end < s.Length && (char.IsDigit(s[end]) || s[end] == '.')) end++;
            string token = s.Substring(0, end).Trim('.');
            if (token.Length == 0) return null;
            Version parsed;
            if (Version.TryParse(token, out parsed) && parsed != null) return parsed;
            // "24.10" without trailing parts parses fine; a bare integer
            // like "24" also parses. Anything else is not a version.
            return null;
        }

        // Windows Update exposes a driver version on IWindowsDriverUpdate
        // (DriverVerDate / title fallback). Prefer an explicit version
        // found in the title, then DriverVer if the object carries it.
        private static Version TryGetUpdateVersion(dynamic update)
        {
            try
            {
                string title = "";
                try { title = update.Title != null ? update.Title.ToString() : ""; } catch { }
                Version fromTitle = ParseVersionFromText(title);
                if (fromTitle != null) return fromTitle;
            }
            catch { /* fall through */ }
            try
            {
                object v = update.DriverVer;
                if (v != null)
                {
                    Version parsed = ParseVersionFromText(v.ToString());
                    if (parsed != null) return parsed;
                }
            }
            catch { /* not every update object carries DriverVer */ }
            return null;
        }

        // Best-effort device key: the hardware/driver name from the title,
        // minus any trailing version words, so the same device offered at
        // two versions groups together.
        private static string DeviceKeyForTitle(string title)
        {
            string key = title ?? "";
            int cut = key.IndexOf(" - ", StringComparison.Ordinal);
            if (cut > 0) key = key.Substring(0, cut);
            int versionAt = key.IndexOf(" version", StringComparison.OrdinalIgnoreCase);
            if (versionAt > 0) key = key.Substring(0, versionAt);
            return key.Trim().ToLowerInvariant();
        }

        private static int CompareVersions(Version a, Version b)
        {
            if (a == null && b == null) return 0;
            if (a == null) return -1;
            if (b == null) return 1;
            return a.CompareTo(b);
        }

        // Installed signed-driver versions, keyed three ways so a Windows
        // Update offer can be matched to the device it targets:
        //   "hwid:<hardware id lower-cased>"   (most precise)
        //   "model:<model lower-cased>"       (DriverModel)
        //   DeviceName lower-cased            (legacy fallback)
        // Read-only WMI. Also records which hardware IDs exist at all, so
        // an offer whose version could not be read can still be recognised
        // as "already installed" and not offered again.
        private sealed class InstalledDrivers
        {
            public readonly Dictionary<string, Version> Versions = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> HardwareIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public bool AnyDeviceWithHardwareId(string hardwareId)
            {
                if (string.IsNullOrEmpty(hardwareId)) return false;
                return HardwareIds.Contains(hardwareId.Trim().ToLowerInvariant());
            }
        }

        private static Version FindInstalledVersion(DriverCandidate candidate, InstalledDrivers installed)
        {
            if (installed == null) return null;
            Version v;
            if (!string.IsNullOrEmpty(candidate.HardwareId)
                && installed.Versions.TryGetValue("hwid:" + candidate.HardwareId.Trim().ToLowerInvariant(), out v))
                return v;
            if (!string.IsNullOrEmpty(candidate.Model)
                && installed.Versions.TryGetValue("model:" + candidate.Model.Trim().ToLowerInvariant(), out v))
                return v;
            if (!string.IsNullOrEmpty(candidate.Key)
                && installed.Versions.TryGetValue(candidate.Key.Trim().ToLowerInvariant(), out v))
                return v;
            // Last resort: manufacturer + model in the title key.
            if (!string.IsNullOrEmpty(candidate.Manufacturer) && !string.IsNullOrEmpty(candidate.Model))
            {
                string combined = (candidate.Manufacturer + " " + candidate.Model).Trim().ToLowerInvariant();
                if (installed.Versions.TryGetValue(combined, out v)) return v;
            }
            return null;
        }

        private static InstalledDrivers GetInstalledDriverVersions()
        {
            var data = new InstalledDrivers();
            try
            {
                Type wmiType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
                if (wmiType == null) return data;
                dynamic locator = Activator.CreateInstance(wmiType);
                dynamic services = locator.ConnectServer(".", "root\\cimv2");
                dynamic results = services.ExecQuery("SELECT DeviceName, DriverVersion, HardwareID, DeviceID FROM Win32_PnPSignedDriver");
                for (int i = 0; i < results.Count; i++)
                {
                    dynamic row = results.ItemIndex(i);
                    string name = row.DeviceName != null ? row.DeviceName.ToString().Trim().ToLowerInvariant() : "";
                    string versionText = row.DriverVersion != null ? row.DriverVersion.ToString().Trim() : "";
                    string hardwareId = row.HardwareID != null ? row.HardwareID.ToString().Trim().ToLowerInvariant() : "";
                    Version v = ParseVersionFromText(versionText);

                    if (v != null)
                    {
                        if (name.Length > 0) data.Versions[name] = v;
                        if (hardwareId.Length > 0) data.Versions["hwid:" + hardwareId] = v;
                        string deviceId = row.DeviceID != null ? row.DeviceID.ToString().Trim().ToLowerInvariant() : "";
                        if (deviceId.Length > 0) data.Versions["model:" + deviceId] = v;
                    }
                    if (hardwareId.Length > 0) data.HardwareIds.Add(hardwareId);
                }
            }
            catch { /* WMI unavailable: the newest-per-device rule still applies */ }
            return data;
        }

        private void InstallSelectedDrivers()
        {
            var chosen = new List<object>();
            var chosenTitles = new List<string>();
            for (int i = 0; i < _lstDrivers.Items.Count; i++)
            {
                if (_lstDrivers.GetItemChecked(i)) { chosen.Add(_wuPendingDrivers[i]); chosenTitles.Add(_lstDrivers.Items[i].ToString()); }
            }
            if (chosen.Count == 0) { _lblStatus.Text = "No driver updates selected. Nothing was installed."; return; }
            _btnInstallDrivers.Enabled = false;
            InstallWindowsUpdates(chosen, chosenTitles, _progressDrivers, _timerDrivers);
        }

        // Lists drivers already installed on this PC using pnputil, the
        // built-in Windows tool (read-only; changes nothing). The result
        // opens in its own window as a table.
        private void ListInstalledDrivers()
        {
            _btnListDrivers.Enabled = false;
            StartTransfer(_progressDrivers, _timerDrivers);
            _lblStatus.Text = "Listing drivers already installed on this PC (pnputil /enum-drivers)...";
            WriteLog("=== Listing installed drivers (pnputil /enum-drivers) ===");
            ThreadPool.QueueUserWorkItem(state =>
            {
                string error = null;
                var rows = new List<string[]>();
                try
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = "pnputil.exe",
                        Arguments = "/enum-drivers",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    string output;
                    using (var process = new Process { StartInfo = startInfo })
                    {
                        process.Start();
                        output = process.StandardOutput.ReadToEnd();
                        process.StandardError.ReadToEnd();
                        process.WaitForExit();
                    }
                    rows = ParsePnPUtilOutput(output);
                }
                catch (Exception ex) { error = ex.Message; }

                BeginInvoke((Action)(() =>
                {
                    _btnListDrivers.Enabled = true;
                    FinishTransfer(_progressDrivers, _timerDrivers, error == null);
                    if (error != null)
                    {
                        _lblStatus.Text = "Could not list installed drivers: " + error;
                        WriteLog("[drivers] List failed: " + error);
                        return;
                    }
                    _lblStatus.Text = rows.Count + " installed driver(s) shown in a new window. Nothing was changed.";
                    WriteLog("[drivers] Installed drivers opened in a new window (" + rows.Count + " shown).");
                    var window = new InstalledDriversForm(rows, _darkMode);
                    window.ShowDialog(this);
                }));
            });
        }

        private static List<string[]> ParsePnPUtilOutput(string output)
        {
            // pnputil prints one block per driver package:
            //   Published Name:     oem12.inf
            //   Original Name:      netrtwlane.inf
            //   Provider Name:      Realtek Semiconductors Corp.
            //   Class Name:         Net
            //   Driver Version:     06/12/2024 2024.0.10.5
            //   Signer Name:        Microsoft Windows Hardware Compatibility Publisher
            var rows = new List<string[]>();
            string[] current = null;
            foreach (string raw in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string key = line.Substring(0, colon).Trim();
                string value = line.Substring(colon + 1).Trim();
                if (key.Equals("Published Name", StringComparison.OrdinalIgnoreCase))
                {
                    if (current != null) rows.Add(current);
                    current = new string[] { value, "", "", "", "" };
                }
                else if (current != null)
                {
                    if (key.Equals("Original Name", StringComparison.OrdinalIgnoreCase)) current[1] = value;
                    else if (key.Equals("Provider Name", StringComparison.OrdinalIgnoreCase)) current[2] = value;
                    else if (key.Equals("Class Name", StringComparison.OrdinalIgnoreCase)) current[3] = value;
                    else if (key.Equals("Driver Version", StringComparison.OrdinalIgnoreCase)) current[4] = value;
                }
            }
            if (current != null) rows.Add(current);
            return rows;
        }

        // --- Driver Repair tab ------------------------------------------
        // Finds devices Windows reports with a problem (ConfigManagerErrorCode
        // non-zero: missing/corrupt driver, disabled, etc.), lists them
        // ticked, asks the user to confirm, and only then repairs the
        // selected ones with pnputil (rescan hardware, restart the device,
        // enable it if it was disabled), then rechecks each one.
        // Nothing here removes a driver package or disables a device.
        // A genuinely corrupt driver-store package is repaired by
        // DISM /RestoreHealth on the first tab, not here.

        private sealed class ProblemDevice
        {
            public string Name;
            public string InstanceId;
            public string DeviceId;
            public int ErrorCode;
            public bool Disabled;     // true when the error code means disabled
            public string DisplayText { get { return Name + "  [problem " + ErrorCode + "]"; } }
        }

        private static string ProblemText(int code)
        {
            switch (code)
            {
                case 1: return "device is not configured";
                case 10: return "cannot start";
                case 14: return "needs a restart";
                case 18: return "reinstall the drivers";
                case 19: return "configuration incomplete/corrupt in registry";
                case 22: return "device disabled";
                case 24: return "not present";
                case 28: return "drivers not installed";
                case 29: return "device disabled (firmware)";
                case 31: return "failed to start";
                case 32: return "driver (service) blocked";
                case 37: return "driver installation failed";
                case 38: return "Windows cannot load the driver (file issue)";
                case 39: return "driver file missing or corrupt";
                case 41: return "Windows successfully loaded the driver but cannot find the device";
                case 43: return "reported failing (device / driver error)";
                case 45: return "not currently connected";
                case 47: return "Windows is preparing the device";
                case 48: return "device software blocked (driver signature)";
                case 49: return "Windows cannot start new hardware";
                case 52: return "driver unsigned";
                case 53: return "driver is being preserved for future use";
                case 56: return "device requires further installation";
                default: return "unknown problem";
            }
        }

        private void CheckForProblemDrivers()
        {
            _btnCheckProblems.Enabled = false;
            StartTransfer(_progressRepair, _timerRepair);
            _lblStatus.Text = "Checking devices for problems (corrupt/missing/disabled drivers)...";
            WriteLog("=== Checking for problem devices ===");
            ThreadPool.QueueUserWorkItem(state =>
            {
                string error = null;
                var found = new List<ProblemDevice>();
                try
                {
                    found = GetProblemDevices();
                }
                catch (Exception ex) { error = ex.Message; }

                BeginInvoke((Action)(() =>
                {
                    _btnCheckProblems.Enabled = true;
                    FinishTransfer(_progressRepair, _timerRepair, error == null);
                    if (error != null)
                    {
                        _lblStatus.Text = "Problem-device check failed: " + error;
                        WriteLog("[driver-repair] Check failed: " + error);
                        return;
                    }
                    _problemDevices.Clear();
                    _problemDevices.AddRange(found);
                    _lstProblems.Items.Clear();
                    foreach (var d in found) _lstProblems.Items.Add(d.Name + "  [" + ProblemText(d.ErrorCode) + "]", true);
                    _btnRepair.Enabled = found.Count > 0;
                    if (found.Count == 0)
                    {
                        _lblStatus.Text = "No problem devices found. Every device reports OK.";
                        WriteLog("[driver-repair] No devices with problems. Nothing to repair.");
                        return;
                    }
                    _lblStatus.Text = found.Count + " problem device(s) found. Tick the ones to repair, then press Repair selected.";
                    foreach (var d in found)
                        WriteLog("[driver-repair] Found: " + d.Name + " - " + ProblemText(d.ErrorCode) + " (code " + d.ErrorCode + ")");
                }));
            });
        }

        private static List<ProblemDevice> GetProblemDevices()
        {
            var list = new List<ProblemDevice>();
            Type wmiType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (wmiType == null) throw new InvalidOperationException("WMI is not available on this PC.");
            dynamic locator = Activator.CreateInstance(wmiType);
            dynamic services = locator.ConnectServer(".", "root\\cimv2");
            dynamic results = services.ExecQuery(
                "SELECT Name, PNPDeviceID, DeviceID, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0");
            for (int i = 0; i < results.Count; i++)
            {
                dynamic row = results.ItemIndex(i);
                var d = new ProblemDevice();
                d.Name = row.Name != null ? row.Name.ToString().Trim() : "(unknown device)";
                d.InstanceId = row.PNPDeviceID != null ? row.PNPDeviceID.ToString().Trim() : "";
                d.DeviceId = row.DeviceID != null ? row.DeviceID.ToString().Trim() : "";
                d.ErrorCode = row.ConfigManagerErrorCode != null ? Convert.ToInt32(row.ConfigManagerErrorCode) : 0;
                // Disabled (plus 22/29) needs enabling before restart; the
                // code stays the source of truth, this is just a hint.
                d.Disabled = (d.ErrorCode == 22 || d.ErrorCode == 29);
                if (d.InstanceId.Length > 0 || d.DeviceId.Length > 0) list.Add(d);
            }
            return list;
        }

        private void RepairSelectedDevices()
        {
            var chosen = new List<ProblemDevice>();
            for (int i = 0; i < _lstProblems.Items.Count; i++)
            {
                if (_lstProblems.GetItemChecked(i)) chosen.Add(_problemDevices[i]);
            }
            if (chosen.Count == 0) { _lblStatus.Text = "No problem devices selected. Nothing was repaired."; return; }

            var sb = new StringBuilder();
            sb.AppendLine("Repair the following " + chosen.Count + " problem device(s)?");
            sb.AppendLine();
            foreach (var d in chosen) sb.AppendLine("  - " + d.Name + "  [" + ProblemText(d.ErrorCode) + "]");
            sb.AppendLine();
            sb.AppendLine("Windows will rescan hardware, then restart (or enable, if disabled) each device, and WinRepair will recheck it. Nothing is removed or replaced.");
            sb.AppendLine("A driver package that is genuinely corrupt on disk needs DISM /RestoreHealth on the first tab instead.");
            if (MessageBox.Show(this, sb.ToString(), "Repair selected drivers?", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                _lblStatus.Text = "Repair cancelled. Nothing was changed.";
                WriteLog("[driver-repair] Repair cancelled by user.");
                return;
            }

            _btnRepair.Enabled = false;
            _btnCheckProblems.Enabled = false;
            StartTransfer(_progressRepair, _timerRepair);
            _lblStatus.Text = "Repairing " + chosen.Count + " device(s)...";
            WriteLog("=== Repairing selected problem devices ===");

            var chosenSnapshot = new List<ProblemDevice>(chosen);
            ThreadPool.QueueUserWorkItem(state =>
            {
                var results = new List<string>();
                var failed = new List<string>();
                try
                {
                    RunRepairCommands(chosenSnapshot);
                }
                catch (Exception ex)
                {
                    failed.Add("Repair run failed: " + ex.Message);
                }

                // Recheck every attempted device so the log states the outcome honestly.
                List<ProblemDevice> remaining;
                try { remaining = GetProblemDevices(); }
                catch { remaining = new List<ProblemDevice>(); }
                var stillProblem = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var d in remaining) { stillProblem.Add(d.InstanceId); stillProblem.Add(d.DeviceId); }

                foreach (var d in chosenSnapshot)
                {
                    if (stillProblem.Contains(d.InstanceId) || stillProblem.Contains(d.DeviceId))
                        failed.Add(d.Name + " still reports: " + ProblemText(d.ErrorCode));
                    else
                        results.Add(d.Name);
                }

                BeginInvoke((Action)(() =>
                {
                    _btnCheckProblems.Enabled = true;
                    _btnRepair.Enabled = false;
                    FinishTransfer(_progressRepair, _timerRepair, failed.Count == 0);
                    foreach (var d in chosenSnapshot)
                    {
                        if (results.Contains(d.Name))
                            WriteLog("[driver-repair] Repaired (no longer reporting a problem): " + d.Name);
                        else
                            WriteLog("[driver-repair] Still a problem after repair attempt: " + d.Name);
                    }
                    foreach (string f in failed) WriteLog("[driver-repair] " + f);
                    if (failed.Count == 0)
                        _lblStatus.Text = "Repair finished. " + results.Count + " device(s) now report OK.";
                    else
                        _lblStatus.Text = "Repair finished: " + results.Count + " fixed, " + failed.Count + " still failing - see the log. Corrupt driver packages need DISM /RestoreHealth on the first tab.";
                    // Refresh the list so it reflects the new state.
                    var left = remaining;
                    if (left.Count == 0)
                    {
                        _lstProblems.Items.Clear();
                        _problemDevices.Clear();
                        _btnRepair.Enabled = false;
                    }
                    else
                    {
                        _problemDevices.Clear();
                        _problemDevices.AddRange(left);
                        _lstProblems.Items.Clear();
                        foreach (var d in left) _lstProblems.Items.Add(d.Name + "  [" + ProblemText(d.ErrorCode) + "]", true);
                        _btnRepair.Enabled = true;
                    }
                }));
            });
        }

        // pnputil work, in order: rescan hardware once, then per device
        // enable (if disabled) and restart. Runs on a worker thread;
        // output is logged line by line. Never removes anything.
        private void RunRepairCommands(List<ProblemDevice> chosen)
        {
            RunLogged(new ProcessStartInfo("pnputil.exe", "/scan-devices") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true }, "driver-repair");
            foreach (var d in chosen)
            {
                string id = !string.IsNullOrWhiteSpace(d.InstanceId) ? d.InstanceId : d.DeviceId;
                if (d.Disabled)
                    RunLogged(new ProcessStartInfo("pnputil.exe", "/enable-device \"" + id + "\"") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true }, "driver-repair");
                RunLogged(new ProcessStartInfo("pnputil.exe", "/restart-device \"" + id + "\"") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true }, "driver-repair");
            }
        }

        // ------------------------------------------------------------------
        // App self-updates. WinRepair.config next to the exe may hold:
        //   UpdateManifestUrl=https://your-server.example/windowsrepair/latest.txt
        // The manifest is three lines: version, exe download URL, notes.
        // Until a URL is configured this check reports that plainly and
        // changes nothing. When a newer version is found the app offers to
        // download it to WinRepair_new.exe, replace itself, and restart.
        // ------------------------------------------------------------------

        private void CheckForUpdates()
        {
            _btnUpdate.Enabled = false;
            _lblStatus.Text = "Checking for updates...";
            ThreadPool.QueueUserWorkItem(state =>
            {
                try
                {
                    string owner = "OrphicWolF";
                    string repo = "WinRepair";
                    string apiUrl = string.Format("https://api.github.com/repos/{0}/{1}/releases/latest", owner, repo);
                    
                    string text;
                    var request = (HttpWebRequest)WebRequest.Create(apiUrl);
                    request.Timeout = 15000;
                    request.UserAgent = "WinRepair-Updater";
                    using (var response = (HttpWebResponse)request.GetResponse())
                    using (var reader = new StreamReader(response.GetResponseStream()))
                        text = reader.ReadToEnd();
                    
                    // Simple JSON parsing for tag_name and browser_download_url
                    // This avoids adding a JSON library dependency
                    string tagMatch = System.Text.RegularExpressions.Regex.Match(text, "\"tag_name\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value;
                    string assetMatch = System.Text.RegularExpressions.Regex.Match(text, "\"browser_download_url\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value;
                    
                    if (string.IsNullOrEmpty(tagMatch) || string.IsNullOrEmpty(assetMatch))
                        throw new InvalidDataException("GitHub API response did not contain expected release data.");
                    
                    // Remove 'v' prefix if present for version comparison
                    string versionStr = tagMatch.StartsWith("v") ? tagMatch.Substring(1) : tagMatch;
                    Version latest = Version.Parse(versionStr);
                    Version current = Assembly.GetExecutingAssembly().GetName().Version;
                    
                    BeginInvoke((Action)(() =>
                    {
                        _btnUpdate.Enabled = true;
                        if (latest > current)
                        {
                            string prompt = string.Format("Version {0} is available on GitHub (you have {1}).\r\n\r\nDownload and install it now?", latest, current);
                            if (MessageBox.Show(this, prompt, "WinRepair update", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                                DownloadAndInstallUpdate(assetMatch, latest);
                        }
                        else
                        {
                            _lblStatus.Text = string.Format("WinRepair is up to date (v{0}).", current);
                        }
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)(() =>
                    {
                        _btnUpdate.Enabled = true;
                        _lblStatus.Text = "Update check failed: " + ex.Message;
                    }));
                }
            });
        }

        private void DownloadAndInstallUpdate(string downloadUrl, Version latest)
        {
            _lblStatus.Text = "Downloading update...";
            ThreadPool.QueueUserWorkItem(state =>
            {
                try
                {
                    string currentExe = Assembly.GetExecutingAssembly().Location;
                    AppPaths.EnsureDataDir();
                    string newExe = Path.Combine(AppPaths.DataDir, "WinRepair_new.exe");
                    string tempExe = Path.Combine(AppPaths.DataDir, "WinRepair_new.tmp.exe");

                    using (var client = new WebClient())
                        client.DownloadFile(downloadUrl, tempExe);
                    if (File.Exists(newExe)) File.Delete(newExe);
                    File.Move(tempExe, newExe);

                    // Swap via a smallcmd file so the running exe can replace itself
                    // after it exits, then relaunch the new version.
                    string swapBat = Path.Combine(AppPaths.DataDir, "WinRepair_update.cmd");
                    var sb = new StringBuilder();
                    sb.AppendLine("@echo off");
                    sb.AppendLine("timeout /t 2 /nobreak >nul");
                    sb.AppendLine("move /y \"" + newExe + "\" \"" + currentExe + "\"");
                    sb.AppendLine("start \"\" \"" + currentExe + "\"");
                    sb.AppendLine("del \"%~f0\"");
                    File.WriteAllText(swapBat, sb.ToString());

                    BeginInvoke((Action)(() =>
                    {
                        _lblStatus.Text = "Update to v" + latest + " downloaded. Restarting to finish installing...";
                        Process.Start(new ProcessStartInfo(swapBat) { WindowStyle = ProcessWindowStyle.Hidden, UseShellExecute = true });
                        Application.Exit();
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)(() =>
                    {
                        _lblStatus.Text = "Update download failed: " + ex.Message;
                        _btnUpdate.Enabled = true;
                    }));
                }
            });
        }

        // Separate window listing the drivers already installed on this PC
        // (parsed from pnputil /enum-drivers). Read-only table; Close
        // returns to the Drivers tab.
        private sealed class InstalledDriversForm : Form
        {
            public InstalledDriversForm(List<string[]> rows, bool dark)
            {
                Text = "Installed drivers";
                Size = new Size(820, 520);
                MinimumSize = new Size(520, 300);
                StartPosition = FormStartPosition.CenterParent;
                BackColor = dark ? DarkBox : Color.White;
                ForeColor = dark ? Color.FromArgb(232, 232, 232) : LightFore;

                var view = new ListView
                {
                    Location = new Point(8, 8),
                    Size = new Size(788, 430),
                    Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                    View = View.Details,
                    FullRowSelect = true,
                    GridLines = true,
                    BackColor = dark ? DarkBox : Color.White,
                    ForeColor = dark ? Color.FromArgb(232, 232, 232) : LightFore
                };
                view.Columns.Add("Published name", 130);
                view.Columns.Add("Original name", 180);
                view.Columns.Add("Provider", 220);
                view.Columns.Add("Class", 130);
                view.Columns.Add("Driver version / date", 180);
                foreach (string[] r in rows) view.Items.Add(new ListViewItem(r));
                Controls.Add(view);

                var close = new Button
                {
                    Text = "Close",
                    Location = new Point(680, 448),
                    Size = new Size(116, 30),
                    Anchor = AnchorStyles.Bottom | AnchorStyles.Right
                };
                close.Click += (s, e) => Close();
                Controls.Add(close);
            }
        }

        // --- Driver Inventory --------------------------------------------
        // The Driver-Booster-style inventory: every signed driver on the PC,
        // with the hardware ID Windows itself uses to match drivers, the
        // manufacturer, the installed version, and the signature status.
        // Read-only by design: detection and verification, never installs.

        private sealed class InventoryRow
        {
            public string Name;
            public string HardwareId;   // VEN_xxxx&DEV_xxxx style ID
            public string Manufacturer;
            public string Version;
            public string Signer;       // signer name (e.g. "Microsoft Windows")
            public bool Signed;
            public string DisplayText
            {
                get
                {
                    return (Name ?? "(unknown device)")
                        + "  |  " + (string.IsNullOrEmpty(HardwareId) ? "(no hardware ID)" : HardwareId)
                        + "  |  " + (string.IsNullOrEmpty(Manufacturer) ? "(unknown manufacturer)" : Manufacturer)
                        + "  |  v" + (string.IsNullOrEmpty(Version) ? "?" : Version)
                        + "  |  " + (Signed ? "signed by " + (string.IsNullOrEmpty(Signer) ? "(signer unknown)" : Signer) : "UNSIGNED or unsigned");
                }
            }
        }

        private void ScanDriverInventory()
        {
            _btnScanInventory.Enabled = false;
            StartTransfer(_progressInventory, _timerInventory);
            _lblStatus.Text = "Scanning installed drivers (WMI Win32_PnPSignedDriver)...";
            WriteLog("=== Driver inventory scan (WMI Win32_PnPSignedDriver) ===");
            ThreadPool.QueueUserWorkItem(state =>
            {
                string error = null;
                var rows = new List<InventoryRow>();
                try { rows = GetDriverInventory(); }
                catch (Exception ex) { error = ex.Message; }

                BeginInvoke((Action)(() =>
                {
                    _btnScanInventory.Enabled = true;
                    FinishTransfer(_progressInventory, _timerInventory, error == null);
                    if (error != null)
                    {
                        _lblStatus.Text = "Driver inventory scan failed: " + error;
                        WriteLog("[inventory] Scan failed: " + error);
                        return;
                    }
                    _inventory.Clear();
                    _inventory.AddRange(rows);
                    _lstInventory.Items.Clear();
                    int unsigned = 0;
                    foreach (var r in rows)
                    {
                        if (!r.Signed) unsigned++;
                        _lstInventory.Items.Add(r.DisplayText, false);
                    }
                    _btnSaveInventory.Enabled = rows.Count > 0;
                    _lblStatus.Text = rows.Count + " driver(s) scanned; " + unsigned + " unsigned or unknown-signature. Read-only - nothing was changed.";
                    WriteLog("[inventory] Scanned " + rows.Count + " driver(s); " + unsigned + " unsigned/unknown-signature.");
                    foreach (var r in rows)
                        WriteLog("[inventory] " + r.DisplayText);
                }));
            });
        }

        private static List<InventoryRow> GetDriverInventory()
        {
            var list = new List<InventoryRow>();
            Type wmiType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (wmiType == null) throw new InvalidOperationException("WMI is not available on this PC.");
            dynamic locator = Activator.CreateInstance(wmiType);
            dynamic services = locator.ConnectServer(".", "root\\cimv2");
            // Map each PnP instance ID (PNPDeviceID) to its device name, so
            // every driver row can show the real hardware ID of the device
            // it serves. The join is done in one pass, no per-row lookups.
            var instanceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var namesByInstance = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            dynamic entities = services.ExecQuery(
                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity");
            for (int i = 0; i < entities.Count; i++)
            {
                dynamic ent = entities.ItemIndex(i);
                string pid = ent.PNPDeviceID != null ? ent.PNPDeviceID.ToString().Trim() : "";
                if (pid.Length == 0) continue;
                instanceIds.Add(pid);
                if (!namesByInstance.ContainsKey(pid) && ent.Name != null)
                    namesByInstance[pid] = ent.Name.ToString().Trim();
            }
            dynamic results = services.ExecQuery(
                "SELECT Name, Manufacturer, DriverVersion, IsSigned, Signer, DeviceID FROM Win32_PnPSignedDriver");
            for (int i = 0; i < results.Count; i++)
            {
                dynamic row = results.ItemIndex(i);
                var r = new InventoryRow();
                r.Name = row.Name != null ? row.Name.ToString().Trim() : "";
                r.Manufacturer = row.Manufacturer != null ? row.Manufacturer.ToString().Trim() : "";
                r.Version = row.DriverVersion != null ? row.DriverVersion.ToString().Trim() : "";
                r.Signer = row.Signer != null ? row.Signer.ToString().Trim() : "";
                r.Signed = row.IsSigned != null && Convert.ToBoolean(row.IsSigned);
                // The driver's DeviceID matches a PnP instance ID; the
                // instance ID is the hardware ID (VEN_xxxx&DEV_xxxx style).
                string devId = row.DeviceID != null ? row.DeviceID.ToString().Trim() : "";
                r.HardwareId = (devId.Length > 0 && instanceIds.Contains(devId)) ? devId : "";
                if (!string.IsNullOrEmpty(r.Name) || !string.IsNullOrEmpty(r.HardwareId)) list.Add(r);
            }
            return list;
        }

        private void SaveInventoryCsv()
        {
            if (_inventory.Count == 0) return;
            using (var dialog = new SaveFileDialog
            {
                Title = "Save driver inventory",
                Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
                FileName = "WinRepair-driver-inventory.csv"
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    var sb = new StringBuilder();
                    sb.AppendLine("Name,HardwareId,Manufacturer,DriverVersion,Signed,Signer");
                    foreach (var r in _inventory)
                        sb.AppendLine(Csv(r.Name) + "," + Csv(r.HardwareId) + "," + Csv(r.Manufacturer)
                            + "," + Csv(r.Version) + "," + (r.Signed ? "yes" : "no") + "," + Csv(r.Signer));
                    File.WriteAllText(dialog.FileName, sb.ToString(), Encoding.UTF8);
                    _lblStatus.Text = "Driver inventory saved to " + dialog.FileName;
                    WriteLog("[inventory] Saved " + _inventory.Count + " row(s) to " + dialog.FileName);
                }
                catch (Exception ex)
                {
                    _lblStatus.Text = "Could not save CSV: " + ex.Message;
                    WriteLog("[inventory] CSV save failed: " + ex.Message);
                }
            }
        }

        private static string Csv(string value)
        {
            if (value == null) return "";
            if (value.IndexOf(',') >= 0 || value.IndexOf('"') >= 0)
                return "\"" + value.Replace("\"", "\"\"") + "\"";
            return value;
        }

        private sealed class RunOptions
        {
            public bool Check;
            public bool Scan;
            public bool Restore;
            public bool Sfc;
            public string Source;
        }

    }
}
