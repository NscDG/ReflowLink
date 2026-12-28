// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using ReflowLink.Model;
using ReflowLink.Protocol;
using ReflowLink.Services;
using ReflowLink.UI.Controls;
using ReflowLink.UI.Pages;

namespace ReflowLink.UI {
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class MainForm : Form, IMessageFilter {
        private const int RailWidth = 212;

        private readonly AppState _state;
        private readonly DeviceService _device, _bedDevice;
        private readonly Panel _pageHost;
        private readonly PageHeader _header;
        private readonly Dictionary<string, PageBase> _pages = [];
        private readonly Dictionary<string, NavButton> _nav = [];
        private readonly ToolTip _navTip = Theme.CreateToolTip();
        private readonly DashboardPage _dashboard;
        private readonly ProfilesPage _profiles;
        private readonly SettingsPage _settings;
        private readonly Stack _connections;
        private readonly ConnectionPanel _irLink, _bedLink;
        private readonly ThemedLabel _statusText;
        private readonly ModernProgressBar _progress;
        private readonly Timer _statusFade = new() { Interval = 8000 };
        private PageBase _current;

        public MainForm(AppSettings settings) {
            Text = "ReflowLink";
            BackColor = Theme.Window;
            ForeColor = Theme.Text;
            Font = Theme.Body;
            AutoScaleMode = AutoScaleMode.None;
            var work = Screen.PrimaryScreen.WorkingArea;
            MinimumSize = new Size(Math.Min(Theme.S(1180), work.Width), Math.Min(Theme.S(700), work.Height));
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            DoubleBuffered = true;
            try {
                using var s = typeof(MainForm).Assembly.GetManifestResourceStream("ReflowLink.app.ico");
                if (s != null) Icon = new System.Drawing.Icon(s);
            } catch { }

            _device = new DeviceService { PollIntervalMs = settings.PollIntervalMs };
            _bedDevice = new DeviceService { PollIntervalMs = settings.Bed.PollIntervalMs };
            _state = new AppState(settings, _device, _bedDevice) { Owner = this };

            // ---------------------------------------------------------------- sidebar
            var sidebar = new Panel { Dock = DockStyle.Left, Width = Theme.S(RailWidth), BackColor = Theme.Sidebar };
            var brand = new BrandPanel { Dock = DockStyle.Top, Height = Theme.S(64), Subtitle = settings.StationChosen ? settings.Station.Name : "PC410 controller" };

            // Fits the smallest window; on an even smaller screen it scrolls.
            var navStack = new Stack(1) { Padding = Theme.Pad(0, 10, 0, 8) };
            void AddNav(string key, string text, Glyph glyph) {
                var b = navStack.Add(new NavButton(text, glyph));
                b.Click += (s, e) => ShowPage(key);
                _nav[key] = b;
            }
            AddNav("dashboard", "Dashboard", Glyph.Dashboard);
            AddNav("profiles", "Profiles", Glyph.Profile);
            navStack.Add(new NavHeader("Top IR"));
            AddNav("tuning", "Control Tuning", Glyph.Tune);
            AddNav("console", "Console", Glyph.Console);
            navStack.Add(new NavHeader("Bed Heat"));
            AddNav("bedswitch", "Switching", Glyph.Spark);
            AddNav("bedtuning", "Control Tuning", Glyph.Tune);
            AddNav("bedconsole", "Console", Glyph.Console);
            navStack.Add(new NavHeader("ReflowLink"));
            AddNav("settings", "Settings", Glyph.Settings);
            AddNav("backup", "Backup & Restore", Glyph.Save);

            // The connections at the bottom of the sidebar: top IR, then bed heat (when there is one)
            _connections = new Stack(10) { Dock = DockStyle.Bottom, Padding = Theme.Pad(20, 14, 12, 14) };
            _irLink = _connections.Add(new ConnectionPanel("Top IR"));
            _irLink.Button.Click += async (s, e) => await ToggleConnection();
            _bedLink = _connections.Add(new ConnectionPanel("Bed Heat"));
            _bedLink.Button.Click += async (s, e) => await ToggleBedConnection();

            sidebar.Controls.Add(new ScrollHost(navStack) { BackColor = Theme.Sidebar });
            sidebar.Controls.Add(new Divider(1));
            sidebar.Controls.Add(brand);
            sidebar.Controls.Add(_connections);

            // ---------------------------------------------------------------- status bar
            var statusBar = new Panel { Dock = DockStyle.Bottom, Height = Theme.S(28), BackColor = Theme.Sidebar, Padding = Theme.Pad(24, 0, 24, 0) };
            _statusText = new ThemedLabel("Ready", Theme.Small, Theme.TextDim) { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
            var copyright = new ThemedLabel("© 2026 Marius Sumutiu", Theme.Small, Theme.TextFaint) { AutoSize = false, Dock = DockStyle.Right, TextAlign = ContentAlignment.MiddleRight };
            copyright.Width = copyright.GetPreferredSize(Size.Empty).Width;
            var progHost = new Panel { Dock = DockStyle.Right, Width = Theme.S(200), BackColor = Theme.Sidebar, Padding = Theme.Pad(20, 12, 20, 12), Visible = false };
            _progress = new ModernProgressBar { Dock = DockStyle.Fill };
            progHost.Controls.Add(_progress);
            statusBar.Controls.Add(_statusText);
            statusBar.Controls.Add(progHost);
            statusBar.Controls.Add(copyright);
            _statusText.BringToFront();

            // ---------------------------------------------------------------- content
            var content = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Window, Padding = Theme.Pad(24, 0, 24, 20) };
            _header = new PageHeader { Dock = DockStyle.Top, Height = Theme.S(68) };
            _pageHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Window };
            content.Controls.Add(_pageHost);
            content.Controls.Add(_header);

            Controls.Add(content);
            Controls.Add(statusBar);
            Controls.Add(sidebar);
            content.BringToFront();
            // Tab goes through the window as it's read: sidebar, the page's header, the page.
            sidebar.TabIndex = _header.TabIndex = 0;
            content.TabIndex = _pageHost.TabIndex = 1;

            // ---------------------------------------------------------------- pages
            _dashboard = new DashboardPage(_state);
            _profiles = new ProfilesPage(_state);
            _settings = new SettingsPage(_state);
            AddPage("dashboard", _dashboard);
            AddPage("profiles", _profiles);
            AddPage("tuning", new TuningPage(_state, _state.Ir));
            AddPage("bedswitch", new BedSwitchPage(_state));
            AddPage("bedtuning", new TuningPage(_state, _state.BedChannel));
            AddPage("console", new ConsolePage(_state, _state.Ir));
            AddPage("bedconsole", new ConsolePage(_state, _state.BedChannel));
            AddPage("settings", _settings);
            AddPage("backup", new BackupPage(_state));
            // Offers a newer release only while nothing is going on: no run, no operation, no other dialog open.
            _state.ConfirmUnsaved = _profiles.ConfirmClose;
            _state.Updates = new UpdateNotifier(_state, this, () => !_dashboard.IsProgramActive && !_state.Busy && ActiveForm == this);

            // ---------------------------------------------------------------- wiring
            _state.StatusChanged += ShowStatus;
            _state.ProgressChanged += p => {
                progHost.Visible = p.HasValue;
                _progress.Indeterminate = p.HasValue && p.Value < 0;
                if (p.HasValue && p.Value >= 0) _progress.Value = p.Value;
            };
            _state.NavigateRequested += key => {
                if (key == "settings") ShowConnectionSettings();
                else ShowPage(key);
            };
            _state.StationChanged += () => brand.Subtitle = _state.Settings.Station.Name;
            _state.BusyChanged += UpdateConnectionUi;
            _state.ConnectionSettingsChanged += UpdateConnectionUi;
            _device.StateChanged += (s, e) => { UpdateConnectionUi(); UpdateTitle(); };
            _bedDevice.StateChanged += (s, e) => { UpdateConnectionUi(); UpdateTitle(); };
            _state.BedEnabledChanged += () => {
                if (!_state.DualBed && _bedDevice.IsConnected) _bedDevice.Disconnect();
                UpdateConnectionUi();
                UpdateNav();
            };
            _state.BedSwitch.CommandFailed += msg => _state.SetStatus(msg, StatusKind.Error);
            _dashboard.ActiveChanged += active => UpdateTitle();
            _statusFade.Tick += (s, e) => { _statusFade.Stop(); _statusText.ForeColor = Theme.TextFaint; };

            ApplySavedBounds(settings);
            UpdateConnectionUi();
            UpdateNav();
            ShowPage("dashboard");
            Application.AddMessageFilter(this);
        }

        /// <summary>Sidebar pages that need bed hardware are faded out unless that hardware is selected.</summary>
        private void UpdateNav() {
            SetAvailable("bedswitch", _state.SingleBed, "Choose \"Single PC410 (IN2 + OUT2)\" under Settings → Station → Bed heat to use this page.");
            SetAvailable("bedtuning", _state.DualBed, "Choose \"Second PC410\" under Settings → Station → Bed heat to use this page.");
            SetAvailable("bedconsole", _state.DualBed, _state.SingleBed
                ? "With a single PC410 the bed is on the Top IR controller: use the Top IR Console (P2 reads IN2)."
                : "Choose \"Second PC410\" under Settings → Station → Bed heat to use this page.");
            if (_current != null && _nav.TryGetValue(KeyOf(_current), out var nav) && !nav.Available) ShowPage("dashboard");
        }

        private void SetAvailable(string key, bool available, string hint) {
            var b = _nav[key];
            b.Available = available;
            _navTip.SetToolTip(b, available ? "" : hint);
            b.Tag = available ? null : hint;
        }

        private string KeyOf(PageBase page) {
            foreach (var kv in _pages)
                if (kv.Value == page) return kv.Key;
            return "";
        }

        private void AddPage(string key, PageBase page) {
            page.Dock = DockStyle.Fill;
            page.Visible = false;
            _pages[key] = page;
            _pageHost.Controls.Add(page);
            _header.Add(page);
        }

        private void ShowPage(string key) {
            if (!_pages.TryGetValue(key, out var page)) return;
            if (_nav.TryGetValue(key, out var nav) && !nav.Available) {
                _state.SetStatus(nav.Tag as string ?? "This page doesn't apply to the current setup.", StatusKind.Warning);
                return;
            }
            SuspendLayout();
            foreach (var kv in _pages) kv.Value.Visible = kv.Value == page;
            foreach (var kv in _nav) kv.Value.Selected = kv.Key == key;
            _header.Show(page);
            _current = page;
            ResumeLayout();
            page.OnShown();
        }

        /// <summary>Settings, on the tab with the ports: what's needed when a connection is missing or failed.</summary>
        private void ShowConnectionSettings() {
            _settings.ShowConnections();
            ShowPage("settings");
        }

        private void ShowStatus(string message, StatusKind kind) {
            _statusText.Text = message;
            // A long path or error doesn't fit: the whole text is in the tooltip then.
            _navTip.SetToolTip(_statusText, Theme.TextWidth(message, _statusText.Font) > _statusText.Width ? message : "");
            _statusText.ForeColor = kind == StatusKind.Normal ? Theme.TextDim : AppState.StatusColor(kind);
            _statusFade.Stop();
            _statusFade.Start();
        }

        // ==================================================================== connection

        private void UpdateConnectionUi() {
            var set = _state.Settings;
            var bed = set.Bed;
            _irLink.Show(_device, !_state.Busy, set.UseSimulator, set.PortName, set.BaudRate);
            if (_state.SingleBed && !_bedDevice.IsConnected) _bedLink.ShowShared(_device);
            else _bedLink.Show(_bedDevice, !_state.Busy, bed.UseSimulator, bed.PortName, bed.BaudRate);
            _connections.SetShown(_bedLink, _state.BedEnabled || _bedDevice.IsConnected);
            _connections.Height = _connections.HeightFor(_connections.Width);
        }

        private async Task ToggleConnection() {
            if (_device.IsConnected) {
                if (_dashboard.IsProgramActive &&
                    !DarkDialog.Confirm(this, "Disconnect while running?", $"{ProgramAfterwards("you disconnect", both: false)} Monitoring and recording will stop.{BedAfterwards}", "Disconnect", "Cancel"))
                    return;
                if (_state.Ir.AutoTuneRunning &&
                    !DarkDialog.Confirm(this, "Disconnect during auto-tune?", AutoTuneWarning, "Disconnect", "Cancel", danger: true))
                    return;
                // ReflowLink regulates a single PC410's bed: switch OUT2 off while it still can.
                if (_state.SingleBed && !SwitchBedOff() &&
                    !DarkDialog.Confirm(this, "Bed not confirmed off", BedOffWarning, "Disconnect anyway", "Cancel", danger: true)) {
                    _state.BedSwitch.ResumeAfterSwitchOff();
                    return;
                }
                _state.LetGo();
                _dashboard.Shutdown();
                _device.Disconnect();
                _state.SetStatus("Top IR controller disconnected", StatusKind.Normal);
                return;
            }
            // Both controllers may share a port (multidrop), but not an address on it.
            if (!_state.Settings.UseSimulator && _bedDevice.IsConnectedAt(_state.Settings.PortName, _state.Settings.Address)) {
                DarkDialog.Error(this, "Same port and address", $"The Bed Heat controller already uses address {_state.Settings.Address:00} on {_state.Settings.PortName}. Two PC410s on one port need different addresses; change the address under Top IR Connection in Settings.");
                return;
            }
            try {
                _state.SetStatus(_state.Settings.UseSimulator ? "Starting simulator…" : $"Connecting to {_state.Settings.PortName}…", StatusKind.Normal);
                await _device.ConnectAsync(_state.Settings.IrConnection());
                _state.Settings.Save();
                _state.SetStatus($"Top IR connected to {_device.LinkName}", StatusKind.Success);
            } catch (Exception ex) {
                _state.SetStatus("Top IR connection failed", StatusKind.Error);
                int r = DarkDialog.Show(this, "Could not connect to the Top IR controller", ex.Message, DialogTone.Error, ["Open settings", "Close"], 1);
                if (r == 0) ShowConnectionSettings();
            }
        }

        private async Task ToggleBedConnection() {
            if (_bedDevice.IsConnected) {
                if (_dashboard.IsProgramActive &&
                    !DarkDialog.Confirm(this, "Disconnect the bed controller while running?",
                        _state.Sync.BedStaysOnHold ? "The bed's program is on hold, and stays on hold after you disconnect: resume or stop it on the front panel."
                            : "The bed controller keeps running its program on its own, but ReflowLink can no longer keep the two heaters in step or record the bed.",
                        "Disconnect", "Cancel"))
                    return;
                if (_state.BedChannel.AutoTuneRunning &&
                    !DarkDialog.Confirm(this, "Disconnect during auto-tune?", AutoTuneWarning, "Disconnect", "Cancel", danger: true))
                    return;
                _state.LetGo();
                _bedDevice.Disconnect();
                _state.SetStatus("Bed heat controller disconnected", StatusKind.Normal);
                return;
            }
            if (!_state.DualBed) return;
            var bed = _state.Settings.Bed;
            // Both controllers may share a port (multidrop), but not an address on it.
            if (!bed.UseSimulator && _device.IsConnectedAt(bed.PortName, bed.Address)) {
                DarkDialog.Error(this, "Same port and address", $"The Top IR controller already uses address {bed.Address:00} on {bed.PortName}. Two PC410s on one port need different addresses; change the address under Bed Heat Connection in Settings.");
                return;
            }
            try {
                _state.SetStatus(bed.UseSimulator ? "Starting bed simulator…" : $"Connecting to {bed.PortName}…", StatusKind.Normal);
                await _bedDevice.ConnectAsync(bed.Connection());
                _state.Settings.Save();
                _state.SetStatus($"Bed heat connected to {_bedDevice.LinkName}", StatusKind.Success);
            } catch (Exception ex) {
                _state.SetStatus("Bed heat connection failed", StatusKind.Error);
                int r = DarkDialog.Show(this, "Could not connect to the Bed Heat controller", ex.Message, DialogTone.Error, ["Open settings", "Close"], 1);
                if (r == 0) ShowConnectionSettings();
            }
        }

        /// <summary>What becomes of a program that runs when the Top IR is disconnected, or ReflowLink closes.</summary>
        /// <param name="both">The bed's own controller is left too.</param>
        private string ProgramAfterwards(string when, bool both) {
            var sync = _state.Sync;
            if (sync.IrLeftOnHold)
                return "The Top IR program is on hold, waiting for the bed, and can't be resumed from here while its controller isn't answering. "
                    + "Resume or stop it on the front panel, or connect again and press Resume.";
            bool ir = sync.IrStaysOnHold, bed = both && sync.BedStaysOnHold;
            if (!ir && !bed) return $"The controller keeps running the program on its own after {when}.";
            // Somebody can have put only one of them on hold: the other one doesn't stop heating.
            var (what, other) = ir && both && _bedDevice.Program == ProgramState.Running ? ("The Top IR program", " The bed's program goes on.")
                : bed && !ir && _device.Program == ProgramState.Running ? ("The bed's program", " The Top IR program goes on.")
                : ("The program", "");
            return $"{what} is on hold, and stays on hold after {when}: resume or stop it on the front panel.{other}";
        }

        // Not promised while the controller doesn't answer; if it can't be switched off, that's a question of its own.
        private string BedAfterwards =>
            _state.SingleBed && _device.State == LinkStatus.Connected ? " The bed is switched off (OUT2), since only ReflowLink regulates it." : "";

        /// <summary>Switches a single PC410's bed off (OUT2) with a wait window. False if that couldn't be confirmed.</summary>
        private bool SwitchBedOff(int timeoutMs = 4000) {
            try {
                return BusyDialog.Run(this, "Switching the bed off…", () => _state.BedSwitch.SwitchOffAsync(timeoutMs));
            } catch {
                return false;
            }
        }

        /// <summary>Shows in the title bar (and the taskbar) whether a program is running.</summary>
        private void UpdateTitle() {
            string title = _dashboard.IsProgramActive && (_device.IsConnected || _bedDevice.IsConnected) ? "ReflowLink: running" : "ReflowLink";
            if (Text != title) Text = title;
        }

        private const string BedOffWarning =
            "The Top IR controller didn't confirm that OUT2 was switched off (A2 = 500). Once disconnected, ReflowLink can't switch the bed off: "
            + "the bed controller behind OUT2 keeps heating to its own setpoint. Check the bed on the station.";

        private const string AutoTuneWarning =
            "The controller keeps tuning on its own, and ReflowLink can't stop it once it's disconnected. "
            + "Stop the tune first on its Control Tuning page, or switch Tune off on the controller's front panel.";

        // ==================================================================== window

        private void ApplySavedBounds(AppSettings s) {
            // The size it starts with is meant for 100 % display scaling; one that was saved is already in this screen's pixels.
            bool saved = s.WindowX != int.MinValue;
            int width = saved ? s.WindowWidth : Theme.S(s.WindowWidth), height = saved ? s.WindowHeight : Theme.S(s.WindowHeight);
            var screen = Screen.FromPoint(saved ? new Point(s.WindowX, s.WindowY) : Point.Empty).WorkingArea;
            var size = new Size(Math.Min(screen.Width, Math.Max(MinimumSize.Width, width)), Math.Min(screen.Height, Math.Max(MinimumSize.Height, height)));
            var centred = new Point(screen.X + (screen.Width - size.Width) / 2, screen.Y + (screen.Height - size.Height) / 2);
            var rect = new Rectangle(saved ? new Point(s.WindowX, s.WindowY) : centred, size);
            // Saved on a monitor that's gone, or almost: there must be enough of the title bar left to drag it back.
            var title = Rectangle.Intersect(new Rectangle(rect.X, rect.Y, rect.Width, Theme.S(30)), screen);
            if (title.Width < Theme.S(200) || title.Height < Theme.S(15)) rect.Location = centred;
            Bounds = rect;
            if (s.WindowMaximized) WindowState = FormWindowState.Maximized;
        }

        protected override void OnShown(EventArgs e) {
            base.OnShown(e);
            if (_state.Settings.LoadWarning != null)
                DarkDialog.Show(this, "Settings couldn't be read", _state.Settings.LoadWarning, DialogTone.Warning, ["OK"]);
            if (_state.Settings.InterruptedWrite is int slot) {
                _state.Settings.Save(); // keeps the block
                DarkDialog.Show(this, $"Pattern {slot} may be half-written",
                    $"ReflowLink closed while it was writing pattern {slot}. The pattern may hold part of the new profile and part of the old one, "
                    + "so it's blocked: write a profile to it on the Profiles page before running it.", DialogTone.Warning, ["OK"]);
            }
            ShowPendingCrash();
            _state.Updates.CheckOnStartup();
            if (_state.Settings.StationChosen) return;
            // First run: ask which station the PC410 is in (sets units and temperature limit).
            string id = StationPickerDialog.Pick(this, StationCatalog.DefaultId);
            // Closed without an answer: asked again at the next start, rather than taking units that may be wrong.
            if (id != null) _state.ChangeStation(id);
        }

        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);
            Theme.ApplyDarkTitleBar(this);
        }

        /// <summary>ReflowLink closed unexpectedly last time: say where the report is.</summary>
        private void ShowPendingCrash() {
            string path = AppLog.PendingCrashPath;
            try {
                if (!File.Exists(path)) return;
                string kept = Path.Combine(AppLog.Folder, $"crash-{File.GetLastWriteTime(path):yyyyMMdd-HHmmss}.log");
                File.Delete(path);
                int r = DarkDialog.Show(this, "ReflowLink closed unexpectedly",
                    "ReflowLink stopped because of an unexpected error the last time it ran. A report was saved:\n\n" + kept
                    + "\n\nIf a program was running, check the station: the controller carried on with it on its own.",
                    DialogTone.Warning, ["Open folder", "Close"], 1);
                if (r == 0) DashboardPage.OpenFolder(AppLog.Folder);
            } catch { }
        }

        /// <summary>A key that's held down, repeating.</summary>
        private static bool IsRepeat(Message m) => (m.LParam.ToInt64() & 0x40000000) != 0;

        /// <summary>
        /// F12 stops the program from any page, even while another operation is running and with one of ReflowLink's dialogs
        /// open (they get the keys then, not this window).
        /// </summary>
        bool IMessageFilter.PreFilterMessage(ref Message m) {
            const int keyDown = 0x100;
            if (m.Msg != keyDown || (Keys)m.WParam.ToInt32() != Keys.F12) return false;
            if (!IsRepeat(m)) _dashboard.StopFromShortcut();
            return true;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
            // Once per press: held down, F6 would go on holding and resuming.
            switch (keyData) {
                case Keys.F5 when _current == _dashboard:
                    if (!IsRepeat(msg)) _dashboard.StartFromShortcut();
                    return true;
                case Keys.F6 when _current == _dashboard:
                    if (!IsRepeat(msg)) _dashboard.HoldFromShortcut();
                    return true;
            }
            if (_current != null && (keyData & Keys.Control) != 0 && _current.HandleShortcut(keyData)) return true;
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnFormClosing(FormClosingEventArgs e) {
            if (e.CloseReason == CloseReason.UserClosing) {
                // Every question first, so nothing is stopped or switched off before the user has agreed to all of it.
                if (_state.Busy &&
                    DarkDialog.Show(this, "An operation is in progress",
                        "ReflowLink is still talking to the controller (for example writing a profile). Closing now can leave a pattern half-written.",
                        DialogTone.Warning, ["Exit anyway", "Cancel"], 1, ButtonKind.Danger) != 0) { e.Cancel = true; return; }

                bool stop = false;
                if (_dashboard.IsProgramActive && (_device.IsConnected || _bedDevice.IsConnected)) {
                    bool held = (_state.Sync.HeldByUser || _state.Sync.IrLeftOnHold)
                        && _device.Program != ProgramState.Running && _bedDevice.Program != ProgramState.Running;
                    int r = DarkDialog.Show(this, "A program is running", ProgramAfterwards("ReflowLink closes", both: true) + BedAfterwards,
                        DialogTone.Warning, ["Stop program and exit", held ? "Exit, keep on hold" : "Exit, keep running", "Cancel"], 2);
                    if (r is 2 or < 0) { e.Cancel = true; return; }
                    stop = r == 0;
                }
                if (_state.AutoTuneRunning && (_device.IsConnected || _bedDevice.IsConnected) &&
                    !DarkDialog.Confirm(this, "Auto-tune is running", AutoTuneWarning, "Exit anyway", "Cancel", danger: true)) { e.Cancel = true; return; }
                if (!_profiles.ConfirmClose()) { e.Cancel = true; return; }

                // Then act. A failure still lets the user stay.
                if (_state.Busy) FinishOperationBeforeExit();
                if (stop && !TryStopBeforeExit()) {
                    int r2 = DarkDialog.Show(this, "Could not stop the program",
                        "The controller did not confirm the stop command. The heater program may still be running: stop it on the station's front panel.",
                        DialogTone.Error, ["Exit anyway", "Cancel"], 1, ButtonKind.Danger);
                    if (r2 != 0) { e.Cancel = true; return; }
                }
                if (_state.SingleBed && _device.IsConnected && !SwitchBedOff() &&
                    !DarkDialog.Confirm(this, "Bed not confirmed off", BedOffWarning, "Exit anyway", "Cancel", danger: true)) {
                    _state.BedSwitch.ResumeAfterSwitchOff();
                    e.Cancel = true;
                    return;
                }
            } else if (_state.SingleBed && _device.IsConnected) {
                // Windows shutting down or logging off: no questions, but still switch the bed off.
                SwitchBedOff(2000);
            }
            _state.LetGo(quiet: e.CloseReason != CloseReason.UserClosing);
            var s = _state.Settings;
            s.WindowMaximized = WindowState == FormWindowState.Maximized;
            var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            s.WindowX = b.X; s.WindowY = b.Y; s.WindowWidth = b.Width; s.WindowHeight = b.Height;
            s.Save();
            Application.RemoveMessageFilter(this);
            _dashboard.Shutdown();
            _device.Dispose();
            _bedDevice.Dispose();
            base.OnFormClosing(e);
        }

        /// <summary>
        /// "Exit anyway" during an operation: cancel it and give it a few seconds to finish, so a half-written pattern gets
        /// cleared and blocked before the ports close.
        /// </summary>
        private void FinishOperationBeforeExit() {
            _state.CancelOperation();
            try {
                BusyDialog.Run(this, "Finishing the current operation…", async () => {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (_state.Busy && sw.ElapsedMilliseconds < 6000) await Task.Delay(50);
                    return true;
                });
            } catch { }
        }

        /// <summary>
        /// Sends Stop to every connected controller and confirms they report idle. False if that couldn't be confirmed;
        /// nothing is resumed by itself then (as after a failed Stop on the Dashboard).
        /// </summary>
        private bool TryStopBeforeExit() {
            _state.BeginStop();
            _state.Sync.Halt();
            if (_state.SingleBed) _state.BedSwitch.Stop();
            var connected = new[] { _state.Ir, _state.BedChannel }.Where(ch => ch.Device.IsConnected).ToList();
            List<string> failed;
            try {
                failed = BusyDialog.Run(this, "Stopping the program…", () => AppState.StopHeatingAsync(connected, 8000));
            } catch (Exception ex) {
                failed = [ex.Message];
            }
            if (failed.Count == 0) AppLog.Write("INFO", "Program stopped before exit");
            else AppLog.Write("ERROR", "Stop before exit not confirmed. " + string.Join(" ", failed));
            return failed.Count == 0;
        }

        // ==================================================================== parts of the window

        /// <summary>A controller's connection in the sidebar: its state, what it's connected to, and its button.</summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class ConnectionPanel : ThemedControl {
            private Color _color = Theme.TextFaint;
            private string _detail = "";

            public ConnectionPanel(string name) {
                Text = name;
                Height = Theme.S(28) + Theme.Small.Height + Theme.S(1);
                Button = new ModernButton("Connect", Glyph.None, ButtonKind.Primary) { Font = Theme.SmallBold, Height = Theme.S(26), AutoWidth = false };
                Button.Width = Math.Max(Theme.TextWidth("Connecting…", Button.Font), Theme.TextWidth("Disconnect", Button.Font)) + Theme.S(18);
                Controls.Add(Button);
            }

            public ModernButton Button { get; }

            protected override void OnResize(EventArgs e) { base.OnResize(e); Button?.Location = new Point(Width - Button.Width, 0); }

            private void Set(Color color, string detail, string button = null, ButtonKind kind = ButtonKind.Primary, bool enabled = true) {
                _color = color;
                _detail = detail;
                Button.Visible = button != null;
                Button.Text = button ?? "";
                Button.Kind = kind;
                Button.Enabled = button != null && enabled;
                Invalidate();
            }

            /// <summary>Single PC410: the bed has no connection of its own.</summary>
            public void ShowShared(DeviceService ir) => Set(ir.State switch {
                LinkStatus.Connected => ir.IsSimulator ? Theme.Purple : Theme.Green,
                LinkStatus.NoResponse => Theme.Red,
                LinkStatus.Connecting => Theme.Yellow,
                _ => Theme.TextDisabled,
            }, ir.State == LinkStatus.NoResponse ? "Not answering" : "On the Top IR controller");

            /// <param name="idle">No operation is running: connecting and disconnecting are possible.</param>
            public void Show(DeviceService device, bool idle, bool simulator, string port, int baud) {
                switch (device.State) {
                    case LinkStatus.Connected:
                        Set(device.IsSimulator ? Theme.Purple : Theme.Green, device.IsSimulator ? device.LinkName : $"{device.LinkName}, address {device.Address:00}", "Disconnect", ButtonKind.Secondary, idle);
                        break;
                    case LinkStatus.NoResponse:
                        Set(Theme.Red, "Not answering", "Disconnect", ButtonKind.Secondary, idle);
                        break;
                    case LinkStatus.Connecting:
                        Set(Theme.Yellow, simulator ? "Simulator" : port, "Connecting…", ButtonKind.Secondary, false);
                        break;
                    default:
                        Set(Theme.TextDisabled, simulator ? "Simulator" : string.IsNullOrEmpty(port) ? "No port chosen" : $"{port}, {baud} baud", "Connect", ButtonKind.Primary, idle);
                        break;
                }
            }

            protected override void OnPaint(PaintEventArgs e) {
                var g = e.Graphics;
                Theme.HighQuality(g);
                int row = Theme.S(26), dot = Theme.S(8), x = Theme.S(18);
                using (var b = new SolidBrush(_color)) g.FillEllipse(b, 0.5f, (row - dot) / 2f, dot, dot);
                TextRenderer.DrawText(g, Text, Theme.BodyBold, new Rectangle(x, 0, Width - x, row), Theme.Text, Theme.LeftMiddle);
                TextRenderer.DrawText(g, _detail, Theme.Small, new Rectangle(x, Theme.S(28), Width - x, Theme.Small.Height), Theme.TextFaint, Theme.LeftMiddle);
            }
        }

        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class BrandPanel : ThemedControl {
            private string _subtitle = "";

            /// <summary>Second line under the product name (the selected station).</summary>
            public string Subtitle { get => _subtitle; set { _subtitle = value ?? ""; Invalidate(); } }

            protected override void OnPaint(PaintEventArgs e) {
                var g = e.Graphics;
                int s = Theme.S(32), x = Theme.S(16), tx = x + s + Theme.S(11), w = Width - tx - Theme.S(2);
                LogoPainter.Draw(g, new RectangleF(x, (Height - s) / 2f, s, s));
                int h = Theme.Heading.Height + Theme.Small.Height, y = (Height - h) / 2;
                TextRenderer.DrawText(g, "ReflowLink", Theme.Heading, new Rectangle(tx, y, w, Theme.Heading.Height), Theme.Text, Theme.LeftMiddle);
                TextRenderer.DrawText(g, _subtitle, Theme.Small, new Rectangle(tx, y + Theme.Heading.Height, w, Theme.Small.Height), Theme.TextFaint, Theme.LeftMiddle);
            }
        }

        /// <summary>Title of the page with its main actions at the right.</summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class PageHeader : ThemedControl {
            private PageBase _page;

            public void Add(PageBase page) {
                page.HeaderTools.Visible = false;
                page.HeaderTools.AutoSize = false;
                page.HeaderTools.Layout += (s, e) => PlaceTools();
                page.SubtitleChanged += () => { if (page == _page) Invalidate(); };
                Controls.Add(page.HeaderTools);
            }

            public void Show(PageBase page) {
                _page = page;
                PlaceTools();
                foreach (Control c in Controls) c.Visible = c == page.HeaderTools;
                Invalidate();
            }

            /// <summary>Puts the actions at the right end. Sized here from what's in them: hidden until now, they have no size of their own yet.</summary>
            private void PlaceTools() {
                if (_page?.HeaderTools is not FlowLayoutPanel tools || tools.Controls.Count == 0) return;
                var items = tools.Controls.Cast<Control>().ToList();
                var size = new Size(items.Sum(c => c.Width + c.Margin.Horizontal), items.Max(c => c.Height + c.Margin.Vertical));
                var bounds = new Rectangle(new Point(Width - size.Width, (Height - size.Height) / 2), size);
                if (tools.Bounds == bounds) return;
                tools.Bounds = bounds;
                Invalidate();
            }

            protected override void OnResize(EventArgs e) { base.OnResize(e); PlaceTools(); }

            protected override void OnPaint(PaintEventArgs e) {
                if (_page == null) return;
                var g = e.Graphics;
                int width = Width - (_page.HeaderTools.Controls.Count > 0 ? _page.HeaderTools.Width + Theme.S(12) : 0);
                int titleH = Theme.Title.Height, subH = _page.Subtitle.Length > 0 ? Theme.Body.Height : 0;
                int y = (Height - titleH - subH) / 2;
                TextRenderer.DrawText(g, _page.Title, Theme.Title, new Rectangle(0, y, width, titleH), Theme.Text, Theme.LeftMiddle);
                if (subH > 0) TextRenderer.DrawText(g, _page.Subtitle, Theme.Body, new Rectangle(0, y + titleH, width, subH), Theme.TextFaint, Theme.LeftMiddle);
            }
        }
    }
}
