// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using ReflowLink.Model;
using ReflowLink.Protocol;
using ReflowLink.Services;
using ReflowLink.UI.Controls;

namespace ReflowLink.UI.Pages {
    /// <summary>
    /// Control Tuning: the controller's PID, output and alarm settings, what each of them does, a simulated response graph
    /// for P, I, D and the output limit, and the controller's auto-tune.
    /// </summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class TuningPage : PageBase {
        private sealed class WriteReport {
            /// <summary>Settings written and confirmed by reading them back.</summary>
            public readonly List<TuningParameter> Written = [];
            public TuningParameter Failed;
            public string Error;
            public TuningSnapshot Snapshot;
        }

        /// <summary>What's known about the controller's auto-tune on the current connection.</summary>
        private enum TuneState { Unknown, NotReported, Off, Running }

        private readonly ControllerChannel _ch;
        private readonly List<SettingRow> _rows = [];
        private readonly ScrollHost _left, _right;
        private readonly ThemedLabel _notice, _backupText;
        private readonly InfoRow _setpoint;
        private readonly Section _tune;
        private readonly ModernButton _readAll, _discard, _writeChanges, _tuneButton, _restore;
        private readonly AboutPanel _about;
        private readonly ChartView _chart;
        private readonly ChartSeries _spSeries, _nowSeries, _editSeries;
        private readonly ResponseTable _figures;
        private readonly NumberBox _simRate, _simTarget;
        private readonly Timer _previewTimer = new() { Interval = 150 };
        private readonly Timer _hoverTimer = new() { Interval = 120 };
        private readonly Timer _tunePoll = new() { Interval = 3000 };
        private readonly ToolTip _tip = Theme.CreateToolTip();

        private TuningSnapshot _shown;
        private SettingRow _selected, _hovered;
        private PidSimulation _response;
        private bool _wasConnected, _reading;
        /// <summary>Counts connections, so results from an earlier connection are never shown as current.</summary>
        private int _connection, _readConnection = -1;

        private TuneState _tuneState;
        // The values a running tune will replace; null while they aren't known.
        private TuningSnapshot _beforeTune;
        // Stop requests counted when the tune was last seen running: more of them at its end means Stop ended it.
        private int _tuneStops;
        private bool _tunePollBusy, _tuneStopped, _finishing;

        private static readonly TuningParameter[] Pid = [TuningCatalog.Proportional, TuningCatalog.Integral, TuningCatalog.Derivative];

        private DeviceService Dev => _ch.Device;

        /// <summary>"factory values of an ACHI IR6500" for the top IR; plain defaults for the separately bought bed PC410.</summary>
        private string DefaultsName => _ch.IsBed ? "default values" : "factory values of an ACHI IR6500";

        public TuningPage(AppState state, ControllerChannel channel) : base(state, $"{channel.Name} Control Tuning") {
            _ch = channel;

            // ---------------------------------------------------------------- page header
            _readAll = new ModernButton("Read", Glyph.Download);
            _readAll.Click += async (s, e) => await ReadAll();
            _discard = new ModernButton("Discard changes", Glyph.Refresh);
            _discard.Click += (s, e) => DiscardChanges();
            // As wide as it gets with a count behind it, so the other buttons don't move while someone is typing.
            _writeChanges = new ModernButton($"Write changes ({TuningCatalog.All.Length})", Glyph.Upload, ButtonKind.Primary) { AutoWidth = false };
            _writeChanges.Click += async (s, e) => await WriteChanges();
            _tip.SetToolTip(_readAll, "Read every control setting from the controller");
            _tip.SetToolTip(_discard, "Put back the values shown for the controller");
            _tip.SetToolTip(_writeChanges, "Write the changed settings to the controller (each one is read back)");
            AddHeaderTools(_readAll, _discard, _writeChanges);

            // ---------------------------------------------------------------- settings
            var list = new Stack(12);
            _notice = list.Add(new ThemedLabel("", Theme.Small, Theme.Yellow));
            list.Add(Group("PID control", TuningGroup.Pid));
            list.Add(Group("Heater output", TuningGroup.Output));

            _tune = list.Add(new Section("Auto-tune", "Not connected", 10));
            _tuneButton = new ModernButton("Start auto-tune", Glyph.Spark) { AutoWidth = false };
            _tuneButton.Click += async (s, e) => await ToggleAutoTune();
            _tune.AddTools(_tuneButton);
            _tune.Add(new ThemedLabel(
                "The controller switches the heater fully on and off a few times around the setpoint and measures how quickly your station "
                + "heats up and cools down. From that it calculates new P, I and D and replaces the current ones.", Theme.Small, Theme.TextDim));
            _tune.Add(new ThemedLabel("It works around the controller's current setpoint, so one near room temperature won't give useful values.", Theme.Small, Theme.TextDim));
            _setpoint = _tune.Add(new InfoRow("Controller setpoint now"));
            _tune.Add(new Caution("The temperature swings above the setpoint while it tunes."));
            _tune.Add(new Caution("Set the station up as for a real job: board in place and the thermocouple attached as you normally use it. "
                + "Tuning with nothing on the station gives values that don't suit real boards."));
            _tune.Add(new Caution("Stay with the station until it finishes. It can take several minutes, and programs can't be started meanwhile."));
            _restore = _tune.Natural(new ModernButton("Restore P, I, D from before auto-tune", Glyph.Refresh), 6);
            _restore.Click += async (s, e) => await RestoreBackup();
            _backupText = _tune.Add(new ThemedLabel("", Theme.Small, Theme.TextFaint));

            list.Add(Group("Advanced", TuningGroup.Advanced,
                "ACHI hides these settings on the controller's front panel, and what they mean comes from the AL808 protocol, not from ACHI. "
                + "Changing them can stop the station heating properly or switch on the alarm output. Only change one if you know why, "
                + "and note the old value first."));

            // ---------------------------------------------------------------- simulated response
            _spSeries = new ChartSeries { Name = "Setpoint", Color = Theme.SeriesSp, Width = 1.3f };
            _nowSeries = new ChartSeries { Color = Theme.SeriesPlan, Width = 1.6f, Dashed = true };
            _editSeries = new ChartSeries { Color = Theme.Accent, Width = 2.4f, Glow = true };
            _chart = new ChartView { ShowSecondaryAxis = false, EmptyText = "" };
            _chart.Series.AddRange([_spSeries, _nowSeries, _editSeries]);
            _figures = new ResponseTable();
            _tip.SetToolTip(_figures, "Ramp lag: how far the temperature trails the setpoint on the way up. Settles: the time after the ramp until it stays "
                + "within ±1 °C of the target. Swings: how often it crosses the target during the hold.");

            _simRate = new NumberBox(0.1, 5, 2, 0.1) { Suffix = "°C/s", Width = Theme.S(84), Value = 1.0 };
            _simTarget = new NumberBox(50, 400, 0, 5) { Suffix = "°C", Width = Theme.S(76), Value = 150 };
            _simRate.ValueChanged += (s, e) => SchedulePreview();
            _simTarget.ValueChanged += (s, e) => SchedulePreview();
            var header = new CardHeader("Simulated response", "Not measured on your station") { Dock = DockStyle.None, Height = Theme.S(38) };
            _tip.SetToolTip(header, "Simulated on a generic IR heater. It shows which way a change moves the curve and roughly how far: check it with a real run.");
            header.Tools.Controls.AddRange([Word("Ramp"), _simRate, Word("to"), _simTarget]);
            foreach (Control c in header.Tools.Controls) if (c is NumberBox) c.Margin = Padding.Empty;

            _about = new AboutPanel(_ch.IsBed);
            var response = new FillStack(8, _chart, Theme.S(120), header, _chart, _figures) { BackColor = Theme.Surface, Padding = Theme.Pad(18, 14, 18, 14) };

            // ---------------------------------------------------------------- layout: see OnLayout
            _left = new ScrollHost(list) { Dock = DockStyle.None };
            _right = new ScrollHost(new FillStack(12, response, 0, response, _about)) { Dock = DockStyle.None };
            Controls.AddRange([_left, _right]);

            // ---------------------------------------------------------------- wiring
            _previewTimer.Tick += (s, e) => { _previewTimer.Stop(); UpdatePreview(); };
            _hoverTimer.Tick += (s, e) => { _hoverTimer.Stop(); SelectRow(_hovered); };
            _tunePoll.Tick += async (s, e) => await PollAutoTune();
            _ch.TuningChanged += () => ShowSnapshot(_ch.Tuning);
            State.BusyChanged += OnBusyChanged;
            State.BedEnabledChanged += UpdateState;
            Dev.StateChanged += (s, e) => OnConnectionChanged();
            Dev.ProgramStateChanged += (a, b) => UpdateState();
            Dev.TelemetryReceived += t => UpdateSetpoint();

            SelectRow(_rows[0]);
            ShowSnapshot(_ch.Tuning);
        }

        // ==================================================================== building blocks

        private static ThemedLabel Word(string text) => new(text, Theme.Small, Theme.TextDim) { Margin = Theme.Pad(8, 9, 6, 0) };

        /// <summary>
        /// A panel with the settings of one group. The lines reach a little further out than the title, to leave room around
        /// their text when one is highlighted.
        /// </summary>
        private Stack Group(string title, TuningGroup group, string caution = "") {
            var panel = new Stack { BackColor = Theme.Surface, Padding = Theme.Pad(10, 14, 10, 10) };
            var indent = new Padding(SettingRow.Inset, 0, SettingRow.Inset, 0);
            panel.Add(new ThemedLabel(title, Theme.Heading) { Padding = indent });
            if (caution.Length > 0) panel.Add(new Caution(caution, SettingRow.Inset), 8);
            int top = 8;
            foreach (var p in TuningCatalog.InGroup(group)) {
                var row = panel.Add(new SettingRow(p), top);
                top = 0;
                _rows.Add(row);
                row.Box.ValueChanged += (s, e) => { SelectRow(row); ShowChanges(); SchedulePreview(); };
                row.Box.InnerTextBox.Enter += (s, e) => SelectRow(row);
                // Pointing at a setting explains it. Not at once: on the way to the graph the pointer crosses other lines.
                foreach (Control c in new Control[] { row, row.Box, row.Box.InnerTextBox }) {
                    c.MouseEnter += (s, e) => { _hovered = row; _hoverTimer.Stop(); _hoverTimer.Start(); };
                    c.MouseLeave += (s, e) => _hoverTimer.Stop();
                }
            }
            return panel;
        }

        /// <summary>The list as wide as it needs to be, and the graph with what's left. Each scrolls on its own.</summary>
        protected override void OnLayout(LayoutEventArgs e) {
            base.OnLayout(e);
            if (_right == null) return; // still being built
            int gap = Theme.S(12), left = Math.Max(Theme.S(440), Math.Min(Theme.S(540), (int)(Width * 0.44f)));
            _left.SetBounds(0, 0, left, Height);
            _right.SetBounds(left + gap, 0, Math.Max(Theme.S(240), Width - left - gap), Height);
        }

        // ==================================================================== values

        private SettingRow RowFor(TuningParameter p) => _rows.First(r => r.Parameter == p);

        /// <summary>Shows a snapshot. Rows the user has edited keep their edited value.</summary>
        private void ShowSnapshot(TuningSnapshot snap) {
            var previous = _shown;
            _shown = snap;
            foreach (var row in _rows) {
                double? now = snap[row.Parameter];
                if (previous == null || !IsEdited(row, previous)) row.Box.Value = now;
                row.Box.Enabled = now.HasValue;
            }
            ShowChanges();
            UpdatePreview();
        }

        /// <summary>
        /// True when the box differs from the snapshot. A box showing the snapshot's own value is never "edited", even if
        /// that value is outside the range ReflowLink allows (for example 0 meaning "off").
        /// </summary>
        private static bool IsEdited(SettingRow row, TuningSnapshot snap) {
            double? now = snap[row.Parameter];
            if (!now.HasValue) return false;
            if (row.Box.Value is not double v) return true;
            return !row.Parameter.Same(row.Parameter.Round(v), now.Value);
        }

        /// <summary>Edited rows with a valid value, rounded to the resolution they're written with.</summary>
        private List<(TuningParameter Parameter, double Old, double New)> Changes() =>
            [.. _rows.Where(r => r.Box.IsValid && IsEdited(r, _shown)).Select(r => (r.Parameter, _shown[r.Parameter].Value, r.Parameter.Round(r.Box.Value.Value)))];

        /// <summary>Marks the changed rows, with the value that the controller has (or, for an impossible one, what it accepts).</summary>
        private void ShowChanges() {
            if (_shown == null) return;
            string source = _shown.FromController ? "now" : _ch.IsBed ? "default" : "factory";
            foreach (var row in _rows) {
                var p = row.Parameter;
                bool edited = IsEdited(row, _shown);
                // Only what was typed here can be wrong. What the controller has itself isn't an error: 0 switches I or D off.
                row.Box.Invalid = edited && !row.Box.IsValid;
                row.Changed = edited;
                if (_shown[p] is not double now) row.SetNote("not reported", Theme.TextFaint);
                else if (row.Box.Invalid) row.SetNote($"{Plain(p, p.Min, false)} to {Plain(p, p.Max)}", Theme.Red);
                else row.SetNote(edited ? $"{source} {Plain(p, now)}" : "", Theme.Accent);
            }
            UpdateState();
        }

        /// <summary>A value the way its field shows it: "3 s", not "3.0 s". I and D are switched off by 0.</summary>
        private static string Plain(TuningParameter p, double value, bool unit = true) {
            if (value == 0 && (p == TuningCatalog.Integral || p == TuningCatalog.Derivative)) return "off";
            string number = value.ToString(p.Decimals == 0 ? "0" : "0." + new string('#', p.Decimals), CultureInfo.InvariantCulture);
            return unit && p.Unit.Length > 0 ? $"{number} {p.Unit}" : number;
        }

        private static string Celsius(double value, string format = "0.#") => value.ToString(format, CultureInfo.InvariantCulture) + " °C";

        private void DiscardChanges() {
            foreach (var row in _rows) row.Box.Value = _shown[row.Parameter];
            ShowChanges();
            UpdatePreview();
        }

        /// <summary>Drops what was typed for P, I and D, which the controller has just replaced. Other changes stay.</summary>
        private void DiscardPid() {
            foreach (var p in Pid) RowFor(p).Box.Value = _shown[p];
            ShowChanges();
        }

        private bool ProgramActive => Dev.IsConnected && Dev.Last?.State is ProgramState.Running or ProgramState.Hold;

        private bool IsTuning => Dev.IsConnected && _tuneState == TuneState.Running;

        /// <summary>True when the values shown were read from the controller on the current connection.</summary>
        private bool ReadThisConnection => Dev.IsConnected && _shown != null && _shown.FromController && _readConnection == _connection;

        private void UpdateState() {
            if (_shown == null) return;
            bool conn = Dev.IsConnected, busy = State.Busy;
            bool locked = ProgramActive || IsTuning;
            bool fresh = ReadThisConnection;
            int changes = Changes().Count;
            _ch.AutoTuneRunning = IsTuning;

            _readAll.Enabled = conn && !busy && !ProgramActive;
            _writeChanges.Text = changes > 0 ? $"Write changes ({changes})" : "Write changes";
            _writeChanges.Enabled = conn && !busy && fresh && !locked && changes > 0;
            _discard.Enabled = _rows.Any(r => IsEdited(r, _shown));

            string when = _shown.ReadAt?.ToString("HH:mm:ss") ?? "";
            int missing = _shown.Values.Count(v => v.Value == null);
            Subtitle = fresh ? $"Read from the controller at {when}" + (missing > 0 ? $", {missing} not reported" : "")
                : _reading ? "Reading the settings from the controller…"
                : _shown.FromController ? conn ? $"Read at {when}, may have changed since" : $"Not connected, values read at {when}"
                : conn ? $"Not read yet, showing the {DefaultsName}" : $"Not connected, showing the {DefaultsName}";
            // Why nothing can be written, when that isn't obvious.
            _notice.Text = !conn ? _ch.IsBed && !State.DualBed ? "This page is for a second PC410 on the bed (Settings → Station → Bed heat). You can still try changes in the graph." : ""
                : _reading ? ""
                : !fresh ? "Read the controller before writing to it: these aren't its current values."
                : ProgramActive ? "A program is running: settings can't be changed until it stops."
                : IsTuning ? "Auto-tune is running: settings can't be changed until it finishes."
                : "";

            // Auto-tune
            (_tune.Header.Subtitle, _tune.Header.SubtitleColor) = !conn ? ("Not connected", Theme.TextFaint) : _tuneState switch {
                TuneState.Running => ("Tuning…", Theme.Yellow),
                TuneState.Off => ("Off", Theme.TextFaint),
                TuneState.NotReported => ("Not reported by this controller", Theme.TextFaint),
                _ => ("Unknown until the controller is read", Theme.TextFaint),
            };
            _tuneButton.Text = IsTuning ? "Stop auto-tune" : "Start auto-tune";
            _tuneButton.Glyph = IsTuning ? Glyph.Stop : Glyph.Spark;
            _tuneButton.Kind = IsTuning ? ButtonKind.Danger : ButtonKind.Secondary;
            _tuneButton.Enabled = conn && !busy && !_finishing && (IsTuning || (fresh && _tuneState == TuneState.Off && !ProgramActive));
            var backup = Backup;
            _restore.Enabled = backup != null && conn && !busy && fresh && !locked && !_finishing;
            _backupText.Text = backup == null
                ? "Nothing saved yet: ReflowLink saves P, I and D when it starts an auto-tune."
                : "Saved: " + BackupText(backup);
            UpdateSetpoint();
        }

        private void UpdateSetpoint() => _setpoint.Value = Dev.IsConnected && Dev.Last?.Sp is double sp ? Celsius(sp) : "—";

        // ==================================================================== connection and reading

        private void OnConnectionChanged() {
            bool conn = Dev.IsConnected;
            if (conn && !_wasConnected) {
                _wasConnected = true;
                _connection++;
                _tuneState = TuneState.Unknown;
                _ = ReadSettings(_connection);
            } else if (!conn && _wasConnected) {
                _wasConnected = false;
                _tunePoll.Stop();
            }
            UpdateState();
        }

        /// <summary>An operation or a Stop started or ended.</summary>
        private void OnBusyChanged() {
            UpdateState();
            // Stop switches a running auto-tune off as well: look at once instead of at the next poll.
            if (!State.Busy && IsTuning && State.StopCount != _tuneStops) _ = PollAutoTune();
        }

        /// <summary>Shows values read on the current connection.</summary>
        private void ApplyRead(TuningSnapshot snap) {
            _readConnection = _connection;
            SetTuneState(snap.AutoTune);
            // A tune that was already running keeps these values until it ends. None running: nothing to compare with.
            if (IsTuning) _beforeTune ??= snap;
            else if (!_tunePoll.Enabled && !_finishing) _beforeTune = null;
            _ch.SetTuning(snap);
        }

        private void SetTuneState(bool? on) {
            // A reading that's missing once doesn't mean that a running tune has ended, or that there's no auto-tune.
            if (on == null && _tuneState is TuneState.Running or TuneState.Off) return;
            _tuneState = on switch { true => TuneState.Running, false => TuneState.Off, _ => TuneState.NotReported };
            if (on == true && !_tunePoll.Enabled && !_finishing) StartTunePolling();
        }

        /// <summary>
        /// One request to the controller, on its own. It waits until no operation or Stop needs the controller, and is asked
        /// again when a Stop cuts it short. Returns the default value once it's <paramref name="over"/>.
        /// </summary>
        private async Task<T> Ask<T>(Func<bool> over, Func<Pc410Device, T> request) {
            while (!over()) {
                if (!State.Busy) {
                    try { return await Dev.RunInBackgroundAsync(request); } catch (OperationCanceledException) { }
                }
                await Task.Delay(50);
            }
            return default;
        }

        /// <summary>
        /// Reads every setting without dialogs (a station may not report them all): right after connecting, and when it isn't
        /// known what the controller has. Setting by setting, so the bus is free in between: a Stop never waits for all of it,
        /// and the readings carry on.
        /// </summary>
        private async Task ReadSettings(int connection) {
            // Also over when the settings have been read with the Read button meanwhile.
            bool Over() => connection != _connection || !Dev.IsConnected || ReadThisConnection;
            if (Over()) return;
            State.SetStatus($"Reading {_ch.Name} control settings…");
            _reading = true;
            try {
                var snap = new TuningSnapshot { FromController = true };
                // Auto-tune comes first: whether one is running matters more than any value.
                snap.AutoTune = await Ask(Over, d => d.ReadAutoTune());
                if (Over()) return;
                SetTuneState(snap.AutoTune);
                UpdateState();
                foreach (var p in TuningCatalog.All) {
                    snap.Values[p.Mnemonic] = await Ask(Over, d => d.ReadSetting(p));
                    if (Over()) return;
                }
                if (snap.AutoTune == null && snap.Values.Values.All(v => v == null))
                    throw new Pc410Exception("The controller didn't report any control settings.");
                snap.ReadAt = DateTime.Now;
                // A tune may have been started or stopped since it was asked for.
                snap.AutoTune = _tuneState switch { TuneState.Running => true, TuneState.Off => false, _ => null };
                ApplyRead(snap);
                State.SetStatus($"{_ch.Name} control settings read", StatusKind.Success);
            } catch (Exception ex) {
                if (!Over()) State.SetStatus($"Couldn't read the {_ch.Name} control settings: " + ex.Message, StatusKind.Warning);
            } finally {
                if (connection == _connection) {
                    _reading = false;
                    UpdateState();
                }
            }
        }

        /// <summary>It isn't known what the controller has now: reads it again, and nothing can be written until then.</summary>
        private void ReadAgain() {
            _readConnection = -1;
            _ = ReadSettings(_connection);
        }

        private async Task ReadAll() {
            if (_rows.Any(r => IsEdited(r, _shown)) &&
                !DarkDialog.Confirm(FindForm(), "Discard your changes?", "Reading the controller replaces the values you've changed but not written.", "Read", "Cancel"))
                return;
            int connection = _connection;
            var (ok, snap) = await State.RunOnAsync(_ch, $"Reading {_ch.Name} control settings", (d, progress, ct) => d.ReadTuning(progress, ct));
            if (!ok || connection != _connection) return;
            DiscardChanges();
            ApplyRead(snap);
            State.SetStatus($"{_ch.Name} control settings read", StatusKind.Success);
        }

        // ==================================================================== writing

        private async Task WriteChanges() {
            var invalid = _rows.Where(r => r.Box.Invalid).Select(r => r.Parameter.RangeText).ToList();
            if (invalid.Count > 0) {
                DarkDialog.Error(FindForm(), "Check the values", string.Join("\n", invalid));
                return;
            }
            var changes = Changes();
            if (changes.Count == 0) return;

            var msg = new StringBuilder();
            foreach (var (p, old, value) in changes) msg.AppendLine($"• {p.Name}: {p.Format(old)} → {p.Format(value)}");
            msg.AppendLine();
            msg.Append("The controller uses the new values straight away, and keeps them after it's switched off.");
            bool risky = false;
            if (changes.Any(c => c.Parameter.Group == TuningGroup.Advanced)) {
                risky = true;
                msg.Append("\n\nSome of these are advanced settings that ACHI hides on the front panel. Make sure you know what they do.");
            }
            if (changes.Any(c => c.Parameter == TuningCatalog.SensorBreakPower && c.New > 0)) {
                risky = true;
                msg.Append("\n\nSensor break power above 0 % keeps the heater on if the thermocouple fails.");
            }
            if (changes.Any(c => c.Parameter == TuningCatalog.CycleTime && c.New < c.Old)) {
                risky = true;
                msg.Append("\n\nA shorter cycle time switches the heater more often. Only do this if it's switched by a solid-state relay.");
            }
            if (!DarkDialog.Confirm(FindForm(), changes.Count == 1 ? "Write 1 change?" : $"Write {changes.Count} changes?", msg.ToString(), "Write", "Cancel", risky))
                return;

            int connection = _connection;
            var (ok, report) = await State.RunOnAsync(_ch, $"Writing {_ch.Name} control settings", (d, progress, ct) => {
                var rep = new WriteReport();
                for (int i = 0; i < changes.Count && !ct.IsCancellationRequested; i++) {
                    var (p, _, value) = changes[i];
                    progress.Report(new OperationProgress(i, changes.Count + 1, $"Writing {p.Name}…"));
                    try {
                        d.WriteSetting(p, value);
                        rep.Written.Add(p);
                    } catch (OperationCanceledException) {
                        rep.Failed = p; // cut short by Stop
                        break;
                    } catch (Exception ex) {
                        rep.Failed = p;
                        rep.Error = ex is Pc410TimeoutException ? DeviceService.Describe(ex) : ex.Message;
                        break;
                    }
                }
                // Read everything back, so the report shows what the controller really has now.
                try { rep.Snapshot = d.ReadTuning(progress, ct); } catch (Exception) { }
                return rep;
            });
            if (!ok) return;
            if (connection == _connection) {
                if (report.Snapshot != null) {
                    ApplyRead(report.Snapshot);
                } else {
                    // Each setting was read back when it was written. Only one that failed can be anything now: look again.
                    foreach (var p in report.Written) _shown.Values[p.Mnemonic] = changes.First(c => c.Parameter == p).New;
                    _ch.SetTuning(_shown);
                    if (report.Failed != null) ReadAgain();
                }
            }

            if (report.Error == null) {
                if (report.Written.Count < changes.Count)
                    State.SetStatus($"Stopped: {report.Written.Count} of {changes.Count} control settings written", StatusKind.Warning);
                else
                    State.SetStatus(report.Written.Count == 1 ? $"{report.Written[0].Name} written" : $"{report.Written.Count} control settings written", StatusKind.Success);
                return;
            }
            var lines = new StringBuilder();
            if (report.Snapshot != null) {
                lines.AppendLine("What the controller has now:");
                foreach (var (p, old, value) in changes) {
                    double? now = report.Snapshot[p];
                    string state = now is not double v ? "couldn't be read"
                        : p.Same(v, value) ? "changed"
                        : p.Same(v, old) ? "not changed"
                        : "changed to a different value";
                    lines.AppendLine($"• {p.Name}: {(now is double n ? p.Format(n) : "?")} ({state})");
                }
            } else {
                lines.AppendLine($"The settings couldn't be read back, so it isn't known whether {report.Failed.Name} changed. "
                    + "ReflowLink reads the controller again now: check the values before continuing.");
                if (report.Written.Count > 0) lines.AppendLine("Written and confirmed before that: " + string.Join(", ", report.Written.Select(w => w.Name)) + ".");
            }
            DarkDialog.Error(FindForm(), "Not all settings were written", $"{report.Error}\n\n{lines.ToString().TrimEnd()}");
        }

        // ==================================================================== auto-tune

        private async Task ToggleAutoTune() {
            if (IsTuning) {
                var (stopped, _) = await State.RunOnAsync(_ch, $"Stopping {_ch.Name} auto-tune", d => d.SetAutoTune(false));
                if (stopped) {
                    _tuneStopped = true;
                    await FinishAutoTune();
                }
                return;
            }
            double? setpoint = Dev.Last?.Sp;
            string sp = setpoint is double v ? Celsius(v) : "unknown";
            string message =
                "The controller will drive the heater fully on and off around the current setpoint (" + sp + ") and then replace P, I and D "
                + "with the values it calculates.\n\n"
                + "• The temperature will swing above the setpoint.\n"
                + "• The station must be set up as for a real job, with the board in place and the thermocouple attached.\n"
                + "• Stay with the station until it finishes. You can stop it here at any time, but not after disconnecting.\n\n"
                + $"Current values: {PidText}. Note them down first.";
            if (setpoint is double low && low < 80)
                message += $"\n\n⚠ The setpoint is only {Celsius(low)}. Tuning this close to room temperature gives values that don't suit soldering temperatures.";
            if (!DarkDialog.Confirm(FindForm(), $"Start {_ch.Name} auto-tune?", message, "Start auto-tune", "Cancel", danger: true)) return;

            var before = _shown;
            int stops = State.StopCount, connection = _connection;
            var (ok, _) = await State.RunOnAsync(_ch, $"Starting {_ch.Name} auto-tune", (d, progress, ct) => {
                ct.ThrowIfCancellationRequested(); // Stop pressed while this waited for the bus
                d.SetAutoTune(true);
                return true;
            });
            if (!ok || State.StopCount != stops) {
                // The start may have reached the controller even though the reply was lost, or a Stop pressed meanwhile may have
                // ended the tune already: ask.
                bool? running = null;
                try { running = await Ask(() => connection != _connection || !Dev.IsConnected, d => d.ReadAutoTune()); } catch (Exception) { }
                if (running != true) {
                    if (running == null)
                        State.SetStatus("Couldn't confirm whether auto-tune started. Check the controller's display.", StatusKind.Warning);
                    return;
                }
            }
            if (connection != _connection) return;
            _beforeTune = before;
            SaveBackup(before);
            _tuneStopped = false;
            SetTuneState(true);
            UpdateState();
            State.SetStatus("Auto-tune started: stay with the station until it finishes", StatusKind.Warning);
        }

        /// <summary>"P 10 °C, I 61 s, D 9 s": what the controller has now.</summary>
        private string PidText {
            get {
                string Value(TuningParameter p) => _shown[p] is double v ? p.Format(v) : "not reported";
                return $"P {Value(TuningCatalog.Proportional)}, I {Value(TuningCatalog.Integral)}, D {Value(TuningCatalog.Derivative)}";
            }
        }

        /// <summary>P, I and D from before this controller's last auto-tune (kept in the settings).</summary>
        private TuningBackup Backup {
            get => _ch.IsBed ? State.Settings.BedTuningBackup : State.Settings.IrTuningBackup;
            set {
                if (_ch.IsBed) State.Settings.BedTuningBackup = value;
                else State.Settings.IrTuningBackup = value;
                State.Settings.Save();
            }
        }

        /// <summary>Keeps the values an auto-tune is about to replace (only when all three were read).</summary>
        private void SaveBackup(TuningSnapshot before) {
            if (before?[TuningCatalog.Proportional] is not double p || before[TuningCatalog.Integral] is not double i
                || before[TuningCatalog.Derivative] is not double d || !before.FromController)
                return;
            Backup = new TuningBackup { P = p, I = i, D = d, Saved = DateTime.Now };
            UpdateState();
        }

        private static string BackupText(TuningBackup b) =>
            $"P {TuningCatalog.Proportional.Format(b.P)}, I {TuningCatalog.Integral.Format(b.I)}, D {TuningCatalog.Derivative.Format(b.D)}, from {b.Saved:yyyy-MM-dd HH:mm}";

        /// <summary>Writes back the P, I and D saved before the last auto-tune, and reads the controller again.</summary>
        private async Task RestoreBackup() {
            var b = Backup;
            if (b == null) return;
            (TuningParameter Parameter, double Value)[] values = [(TuningCatalog.Proportional, b.P), (TuningCatalog.Integral, b.I), (TuningCatalog.Derivative, b.D)];
            // Checked before the first one is written: stopping halfway would leave a mix of old and new values.
            var refused = values.Where(v => !v.Parameter.InRange(v.Parameter.Round(v.Value))).Select(v => v.Parameter.RangeText).ToList();
            if (refused.Count > 0) {
                DarkDialog.Error(FindForm(), "The saved values can't be written", $"Saved: {BackupText(b)}.\n\n{string.Join("\n", refused)}\n\n"
                    + "Nothing was changed. Set P, I and D on the station's front panel instead.");
                return;
            }
            if (!DarkDialog.Confirm(FindForm(), "Put the old values back?",
                    $"The {_ch.Name} controller gets the values from before its last auto-tune:\n\n{BackupText(b)}\n\n"
                    + $"Now it has: {PidText}.",
                    "Restore", "Cancel"))
                return;
            int connection = _connection;
            var (ok, snap) = await State.RunOnAsync(_ch, $"Restoring {_ch.Name} P, I and D", (d, progress, ct) => {
                foreach (var (p, value) in values) {
                    ct.ThrowIfCancellationRequested();
                    d.WriteSetting(p, value);
                }
                return d.ReadTuning(progress, ct);
            });
            if (connection != _connection || !Dev.IsConnected) return;
            DiscardPid();
            if (!ok) {
                ReadAgain(); // some of the three may have been written
                return;
            }
            ApplyRead(snap);
            State.SetStatus($"{_ch.Name} P, I and D restored", StatusKind.Success);
        }

        private void StartTunePolling() {
            _tuneStops = State.StopCount;
            _tunePoll.Start();
        }

        private async Task PollAutoTune() {
            if (_tunePollBusy || _finishing) return;
            if (!Dev.IsConnected) { _tunePoll.Stop(); return; }
            if (State.Busy) return;
            _tunePollBusy = true;
            int stops = State.StopCount;
            try {
                bool? on = await Dev.RunAsync(d => d.ReadAutoTune());
                // Still running after a Stop, which then couldn't switch it off: when it ends later, it has finished by itself.
                if (on == true) _tuneStops = stops;
                // The tune may have been stopped from the button while this read was on its way.
                else if (on == false && _tunePoll.Enabled) await FinishAutoTune();
            } catch (Exception) {
                // A missed poll is harmless; try again on the next tick.
            } finally {
                _tunePollBusy = false;
            }
        }

        /// <summary>Auto-tune has ended: read the new values and show what changed.</summary>
        private async Task FinishAutoTune() {
            if (_finishing) return;
            _finishing = true;
            _tunePoll.Stop();
            try {
                var before = _beforeTune;
                int connection = _connection;
                var (ok, snap) = await State.RunOnAsync(_ch, $"Reading the new {_ch.Name} control settings", (d, progress, ct) => d.ReadTuning(progress, ct));
                if (connection != _connection) return;
                if (!ok) {
                    // Couldn't read (busy or a glitch): keep watching and try again on the next poll.
                    if (Dev.IsConnected) _tunePoll.Start();
                    return;
                }
                bool byButton = _tuneStopped, stopped = byButton || State.StopCount != _tuneStops;
                _beforeTune = null;
                _tuneStopped = false;
                _tuneState = TuneState.Off;
                DiscardPid();
                ApplyRead(snap);

                bool changed = before != null && Pid.Any(p => before[p] is double a && snap[p] is double b && !p.Same(a, b));
                string end = stopped ? "stopped" : changed || before == null ? "finished" : "ended";
                State.SetStatus($"{_ch.Name} auto-tune {end}", StatusKind.Success);
                // After Stop (F12) nothing may stand in the way of pressing it again, unless there's something to know.
                if (stopped && !byButton && !changed) return;
                string body = before == null ? $"The controller now uses {PidText}."
                    : changed ? "The controller is now using new values:\n\n"
                        + string.Join("\n", Pid.Select(p => $"• {p.Name}: {(before[p] is double a ? p.Format(a) : "?")} → {(snap[p] is double b ? p.Format(b) : "?")}"))
                        + "\n\nCheck them with a real run. You can put the old values back here if the result is worse."
                    : $"P, I and D didn't change: {PidText}.\n\n"
                        + (stopped ? "It was stopped before it finished." : "The controller may have stopped the tune before it finished.");
                DarkDialog.Show(FindForm(), $"Auto-tune {end}", body, DialogTone.Info, ["OK"]);
            } finally {
                _finishing = false;
                // Started again meanwhile, on the front panel.
                if (IsTuning && !_tunePoll.Enabled) StartTunePolling();
                UpdateState();
            }
        }

        // ==================================================================== graph

        private void SchedulePreview() {
            _previewTimer.Stop();
            _previewTimer.Start();
        }

        /// <summary>The settings the simulation uses.</summary>
        private static readonly TuningParameter[] Simulated = [.. Pid, TuningCatalog.OutputLimit];

        /// <summary>Value for the simulation. One that isn't reported falls back to the default; 0 is taken as "off".</summary>
        private double Current(TuningParameter p) => _shown[p] ?? p.Factory;

        private double Edited(TuningParameter p) {
            var box = RowFor(p).Box;
            return box.Enabled && box.ValidValue is double v ? p.Round(v) : Current(p);
        }

        private void UpdatePreview() {
            if (_shown == null) return;
            double rate = _simRate.ValidValue ?? 1, target = _simTarget.ValidValue ?? 150;
            PidSimulation Simulate(Func<TuningParameter, double> value) => PidSimulator.Run(value(TuningCatalog.Proportional), value(TuningCatalog.Integral),
                value(TuningCatalog.Derivative), value(TuningCatalog.OutputLimit), rate, target);
            var now = Simulate(Current);
            _response = Simulate(Edited);
            bool differs = Simulated.Any(p => !p.Same(Current(p), Edited(p)));

            Fill(_spSeries, now, pt => pt.Setpoint);
            Fill(_nowSeries, now, pt => pt.Temperature);
            Fill(_editSeries, _response, pt => pt.Temperature);
            _nowSeries.Name = _shown.FromController && Pid.Any(p => _shown[p].HasValue) ? "Controller" : _ch.IsBed ? "Default values" : "Factory values";
            _nowSeries.Visible = differs;
            _editSeries.Name = differs ? "Your values" : "Temperature";
            _chart.XMin = 0;
            _chart.XMax = now.Duration;
            UpdateBand();
            _figures.Show(_nowSeries.Name, now, differs ? _response : null);
        }

        private static void Fill(ChartSeries series, PidSimulation sim, Func<SimPoint, double> value) {
            series.Clear();
            foreach (var pt in sim.Points) series.Points.Add(new PointD(pt.Time, value(pt)));
        }

        /// <summary>Explains a setting, and marks the part of the curve it affects.</summary>
        private void SelectRow(SettingRow row) {
            _hoverTimer.Stop();
            if (_selected == row) return;
            _selected?.Selected = false;
            _selected = row;
            row.Selected = true;
            _about.Show(row.Parameter);
            UpdateBand();
        }

        private void UpdateBand() {
            _chart.Bands.Clear();
            if (_response != null && _selected != null) {
                double end = _response.RampEnd, total = _response.Duration;
                var p = _selected.Parameter;
                ChartBand band = p == TuningCatalog.Proportional || p == TuningCatalog.OutputLimit ? new() { XFrom = 0, XTo = end, Label = "Ramp" }
                    : p == TuningCatalog.Integral ? new() { XFrom = end, XTo = total, Label = "Hold" }
                    : p == TuningCatalog.Derivative ? new() { XFrom = Math.Max(0, end - Math.Min(20, end / 4)), XTo = Math.Min(total, end + 60), Label = "End of ramp" }
                    : null;
                if (band != null) {
                    band.Color = Theme.TextDim;
                    _chart.Bands.Add(band);
                }
            }
            _chart.Invalidate();
        }

        public override void OnShown() {
            UpdateState();
            UpdatePreview();
        }

        // ==================================================================== parts of the page

        /// <summary>One setting: its name, its field, and a note next to it (the controller's value, while the field differs from it).</summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class SettingRow : Panel {
            private static readonly int NameWidth = TuningCatalog.All.Max(p => Theme.TextWidth(p.Name, Theme.Body));
            private string _note = "";
            private Color _noteColor = Theme.TextFaint;
            private bool _changed, _selected;

            public SettingRow(TuningParameter p) {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                Parameter = p;
                BackColor = Theme.Surface;
                Height = Theme.S(38);
                Box = new NumberBox(p.Min, p.Max, p.Decimals, Math.Pow(10, -p.Decimals)) { Suffix = p.Unit, Width = Theme.S(112) };
                Box.Location = new Point(Inset + NameWidth + Theme.S(20), (Height - Box.Height) / 2);
                Controls.Add(Box);
            }

            /// <summary>Room between the edge of the highlight and the text.</summary>
            public static int Inset => Theme.S(8);

            public TuningParameter Parameter { get; }
            public NumberBox Box { get; }

            /// <summary>Differs from the controller's value: marked with a dot.</summary>
            public bool Changed { get => _changed; set { if (_changed == value) return; _changed = value; Invalidate(); } }

            /// <summary>The one that's explained next to the list.</summary>
            public bool Selected {
                get => _selected;
                set {
                    if (_selected == value) return;
                    _selected = value;
                    BackColor = value ? Theme.SurfaceRaised : Theme.Surface;
                    Invalidate(true);
                }
            }

            public void SetNote(string text, Color color) {
                if (_note == text && _noteColor == color) return;
                _note = text;
                _noteColor = color;
                Invalidate();
            }

            /// <summary>A click on the name goes to its field.</summary>
            protected override void OnMouseDown(MouseEventArgs e) {
                base.OnMouseDown(e);
                if (e.Button == MouseButtons.Left && Box.Enabled) Box.InnerTextBox.Focus();
            }

            protected override void OnPaintBackground(PaintEventArgs e) => CardPanel.PaintSurface(e.Graphics, this);

            protected override void OnPaint(PaintEventArgs e) {
                var g = e.Graphics;
                TextRenderer.DrawText(g, Parameter.Name, Theme.Body, new Rectangle(Inset, 0, Box.Left - Inset, Height), Box.Enabled ? Theme.Text : Theme.TextDisabled, Theme.LeftMiddle);
                if (_changed) {
                    float d = Theme.Sf(6);
                    Theme.HighQuality(g);
                    using var b = new SolidBrush(Box.Invalid ? Theme.Red : Theme.Accent);
                    g.FillEllipse(b, Box.Left - Theme.S(7) - d, (Height - d) / 2, d, d);
                }
                int x = Box.Right + Theme.S(12);
                TextRenderer.DrawText(g, _note, Theme.Small, new Rectangle(x, 0, Width - x - Theme.S(4), Height), _noteColor, Theme.LeftMiddle);
            }
        }

        /// <summary>
        /// Something to know before using a part of the page: a yellow sign with normal text. (Yellow text is for what's going
        /// on right now.)
        /// </summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class Caution : ThemedControl, IHeightForWidth {
            private readonly int _inset;

            /// <param name="inset">Room left and right of it (pixels).</param>
            public Caution(string text, int inset = 0) {
                _inset = inset;
                Text = text;
                Font = Theme.Small;
            }

            public static int Indent => Theme.S(21);

            public int HeightFor(int width) => Theme.TextHeight(Text, Font, width - Indent - _inset * 2);

            /// <summary>The sign, centred on the first line of a text that starts at <paramref name="y"/>.</summary>
            public static void PaintSign(Graphics g, int x, int y, Font font) {
                int s = Theme.S(14);
                IconPainter.Draw(g, Glyph.Warning, new RectangleF(x, y + (font.Height - s) / 2f, s, s), Theme.Yellow);
            }

            protected override void OnPaint(PaintEventArgs e) {
                PaintSign(e.Graphics, _inset, 0, Font);
                TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(_inset + Indent, 0, Width - Indent - _inset * 2, Height), Theme.TextDim, Theme.Wrapped);
            }
        }

        /// <summary>
        /// What the selected setting does. As tall as the longest of these texts needs, so nothing moves when another one is
        /// selected.
        /// </summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class AboutPanel : ThemedControl, IHeightForWidth {
            private readonly bool _bed;
            private TuningParameter _parameter;
            private (int Width, int Height) _measured;

            public AboutPanel(bool bed) {
                _bed = bed;
                BackColor = Theme.Surface;
            }

            public void Show(TuningParameter p) {
                _parameter = p;
                Invalidate();
            }

            public int HeightFor(int width) {
                if (_measured.Width != width) _measured = (width, TuningCatalog.All.Max(p => Write(null, p, width)));
                return _measured.Height;
            }

            protected override void OnPaintBackground(PaintEventArgs e) => CardPanel.PaintSurface(e.Graphics, this);

            protected override void OnPaint(PaintEventArgs e) {
                if (_parameter != null) Write(e.Graphics, _parameter, Width);
            }

            /// <summary>Writes the texts below each other (or only measures them, without a <paramref name="g"/>). Returns the height.</summary>
            private int Write(Graphics g, TuningParameter p, int width) {
                int pad = Theme.S(18), y = Theme.S(14);
                void Text(string text, Font font, Color color, int gap, int indent = 0, bool advance = true) {
                    if (text.Length == 0) return;
                    int w = width - pad * 2 - indent, h = Theme.TextHeight(text, font, w);
                    if (g != null) TextRenderer.DrawText(g, text, font, new Rectangle(pad + indent, y + gap, w, h), color, Theme.Wrapped);
                    if (advance) y += gap + h;
                }
                // Next to a narrow graph the smaller font, so that everything fits the smallest window without scrolling.
                bool narrow = width < Theme.S(560);
                Font font = narrow ? Theme.Small : Theme.Body, bold = narrow ? Theme.SmallBold : Theme.BodyBold;
                string panel = p.FrontPanel.Length > 0 ? $"Front panel {p.FrontPanel}" : "Hidden on the front panel";
                int column = Math.Max(Theme.TextWidth("Higher", bold), Theme.TextWidth("Lower", bold)) + Theme.S(12);
                Text(p.Name, Theme.Heading, Theme.Text, 0);
                Text($"{panel}, code {p.Mnemonic}, {(_bed ? "default" : "factory")} value {Plain(p, p.Factory)}", Theme.Small, Theme.TextFaint, Theme.S(1));
                Text(p.What, font, Theme.TextDim, Theme.S(8));
                Text("Higher", bold, Theme.Text, Theme.S(8), advance: false);
                Text(p.Higher, font, Theme.TextDim, Theme.S(8), column);
                Text("Lower", bold, Theme.Text, Theme.S(4), advance: false);
                Text(p.Lower, font, Theme.TextDim, Theme.S(4), column);
                if (g != null && p.Caution.Length > 0) Caution.PaintSign(g, pad, y + Theme.S(8), font);
                Text(p.Caution, font, Theme.TextDim, Theme.S(8), Caution.Indent);
                Text(GraphHint(p), Theme.Small, Theme.TextFaint, Theme.S(8));
                return y + Theme.S(14);
            }

            private static string GraphHint(TuningParameter p) =>
                p == TuningCatalog.Proportional ? "In the graph, watch the ramp."
                : p == TuningCatalog.Integral ? "In the graph, watch the hold."
                : p == TuningCatalog.Derivative ? "In the graph, watch the end of the ramp."
                : p == TuningCatalog.OutputLimit ? "In the graph, watch the ramp: with too low a limit the temperature falls behind the setpoint."
                : "The simulated response doesn't include this setting.";
        }

        /// <summary>Key figures of the simulated response: with the controller's values, and with yours once they differ.</summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class ResponseTable : ThemedControl {
            private static readonly string[] Heads = ["Ramp lag", "Overshoot", "Settles (±1 °C)", "Swings"];
            private string _source = "";
            private PidSimulation _now, _yours;

            public ResponseTable() => Height = RowHeight * 3;

            private static int RowHeight => Theme.Body.Height + Theme.S(3);

            public void Show(string source, PidSimulation now, PidSimulation yours) {
                _source = source;
                _now = now;
                _yours = yours;
                Invalidate();
            }

            /// <summary>"Never" means it doesn't stay within ±1 °C of the target during the simulated hold.</summary>
            private static string[] Figures(PidSimulation s) => [
                Celsius(s.RampLag, "0.0"),
                s.Overshoot < 0.05 ? "None" : Celsius(s.Overshoot, "0.0"),
                s.SettleSeconds is double t ? ChartView.FormatTime(t) : "Never",
                s.Swings == 0 ? "None" : s.Swings.ToString(),
            ];

            protected override void OnPaint(PaintEventArgs e) {
                if (_now == null) return;
                var g = e.Graphics;
                int first = Math.Max(Theme.TextWidth(_source, Theme.Body), Theme.TextWidth("Your values", Theme.Body)) + Theme.S(16);
                int cell = Math.Max(1, (Width - first) / Heads.Length), y = 0;
                void Row(string name, Color nameColor, string[] values, Font font, Color color) {
                    TextRenderer.DrawText(g, name, Theme.Body, new Rectangle(0, y, first, RowHeight), nameColor, Theme.LeftMiddle);
                    for (int i = 0; i < values.Length; i++)
                        TextRenderer.DrawText(g, values[i], font, new Rectangle(first + i * cell, y, cell - Theme.S(4), RowHeight), color, Theme.LeftMiddle);
                    y += RowHeight;
                }
                Row("", Theme.TextFaint, Heads, Theme.Small, Theme.TextFaint);
                if (_yours != null) {
                    Row("Your values", Theme.Text, Figures(_yours), Theme.BodyBold, Theme.Text);
                    Row(_source, Theme.TextDim, Figures(_now), Theme.Body, Theme.TextDim);
                } else {
                    Row(_source, Theme.Text, Figures(_now), Theme.BodyBold, Theme.Text);
                    TextRenderer.DrawText(g, "Change P, I, D or the output limit to compare.", Theme.Small, new Rectangle(0, y, Width, RowHeight), Theme.TextFaint, Theme.LeftMiddle);
                }
            }
        }

        /// <summary>
        /// Children below each other, of which one takes the height that's left. In a window that's too low for all of them it
        /// keeps its minimum, and the column scrolls.
        /// </summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class FillStack : LayoutPanel {
            private readonly Control _elastic;
            private readonly int _gap, _minimum;

            /// <param name="gap">Space between the children (96-DPI pixels).</param>
            /// <param name="minimum">Least height of <paramref name="elastic"/> (pixels), when it can't tell by itself.</param>
            public FillStack(int gap, Control elastic, int minimum, params Control[] children) {
                _gap = Theme.S(gap);
                _elastic = elastic;
                _minimum = minimum;
                Controls.AddRange(children);
            }

            protected override int Arrange(int width, bool apply) {
                int inner = Math.Max(1, width - Padding.Horizontal);
                int Least(Control c) => c == _elastic && c is not IHeightForWidth ? _minimum : HeightOf(c, inner);
                int needed = Padding.Vertical + _gap * (Controls.Count - 1) + Controls.Cast<Control>().Sum(Least);
                if (!apply) return Parent is ScrollHost view ? Math.Max(needed, view.Height) : needed;
                int y = Padding.Top;
                foreach (Control c in Controls) {
                    int h = Least(c) + (c == _elastic ? Math.Max(0, Height - needed) : 0);
                    Place(c, Padding.Left, y, inner, h);
                    y += h + _gap;
                }
                return needed;
            }
        }
    }
}
