// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ReflowLink.Model;
using ReflowLink.Protocol;
using ReflowLink.Services;

namespace ReflowLink.UI {
    public enum StatusKind { Normal, Success, Warning, Error }

    /// <summary>One PC410 (top IR or bed heat) with the state the pages share about it.</summary>
    public sealed class ControllerChannel(string name, string shortName, DeviceService device, bool isBed) {
        /// <summary>"Top IR" or "Bed Heat".</summary>
        public string Name { get; } = name;
        /// <summary>"IR" or "Bed".</summary>
        public string ShortName { get; } = shortName;
        public DeviceService Device { get; } = device;
        public bool IsBed { get; } = isBed;

        /// <summary>Control settings last read from the controller, or the default values while none have been read.</summary>
        public TuningSnapshot Tuning { get; private set; } = TuningSnapshot.Factory();

        /// <summary>Raised when <see cref="Tuning"/> is replaced.</summary>
        public event Action TuningChanged;

        private bool _autoTuneRunning;

        /// <summary>True while the controller's auto-tune runs (kept up to date by its Control Tuning page).</summary>
        public bool AutoTuneRunning {
            get => _autoTuneRunning;
            set {
                if (_autoTuneRunning == value) return;
                _autoTuneRunning = value;
                AutoTuneChanged?.Invoke();
            }
        }

        public event Action AutoTuneChanged;

        public void SetTuning(TuningSnapshot snapshot) {
            Tuning = snapshot ?? TuningSnapshot.Factory();
            TuningChanged?.Invoke();
        }
    }

    /// <summary>Shared application state passed to every page.</summary>
    public sealed class AppState {
        private int _busy, _stopping;
        // Cancelled by Stop, so a long operation (reading or writing a pattern) frees the bus at its next step.
        private CancellationTokenSource _opCts;

        public AppState(AppSettings settings, DeviceService device, DeviceService bed) {
            Settings = settings;
            Ir = new ControllerChannel("Top IR", "IR", device, false);
            BedChannel = new ControllerChannel("Bed Heat", "Bed", bed, true);
            // The bed switch handles each poll before the coordinator, so Wait for Bed sees the bed values of the same poll.
            BedSwitch = new BedSwitchController(device, settings) {
                KnownPattern = slot => slot is >= 0 and <= 9 ? SlotProfiles[slot] : null,
                PairedHint = settings.SegmentsPaired,
            };
            Sync = new SyncCoordinator(device, bed) { MaxWaitMinutes = settings.MaxWaitMinutes, PairedHint = settings.SegmentsPaired };
            Sync.PairedDetected += LearnPairedSegments;
            BedSwitch.PairedDetected += LearnPairedSegments;
            _blockedSlots = [.. settings.BlockedPatterns];
            device.StateChanged += (s, e) => OnConnected(Ir);
            bed.StateChanged += (s, e) => OnConnected(BedChannel);
            _irUnits = settings.Units;
            _bedUnits = settings.Bed.Units;
            _warnOnUnitChange = settings.StationChosen;
            ApplyBedMode();
        }

        private ControllerUnits _irUnits, _bedUnits;
        private bool _warnOnUnitChange;

        /// <summary>A run showed that the controllers count ramp and dwell as separate segments: remember it.</summary>
        private void LearnPairedSegments() {
            if (Settings.SegmentsPaired) return;
            Settings.SegmentsPaired = true;
            Sync.PairedHint = BedSwitch.PairedHint = true;
            Settings.Save();
        }

        public AppSettings Settings { get; }
        public ControllerChannel Ir { get; }
        public ControllerChannel BedChannel { get; }
        /// <summary>The top IR controller.</summary>
        public DeviceService Device => Ir.Device;
        /// <summary>The second (bed heat) PC410, only used with <see cref="BedMode.SecondPc410"/>.</summary>
        public DeviceService Bed => BedChannel.Device;
        public SyncCoordinator Sync { get; }
        /// <summary>Single PC410 bed control (IN2 + OUT2), only active with <see cref="BedMode.SinglePc410"/>.</summary>
        public BedSwitchController BedSwitch { get; }
        public Form Owner { get; set; }

        /// <summary>Checks GitHub for a newer release (set up by the main window).</summary>
        public UpdateNotifier Updates { get; set; }

        /// <summary>Asks what to do with unsaved changes in the profile editor; false to stay (set up by the main window).</summary>
        public Func<bool> ConfirmUnsaved { get; set; }

        /// <summary>Bed heat hardware chosen in Settings.</summary>
        public BedMode BedMode => Settings.Bed.Mode;

        /// <summary>A bed heater is controlled: bed targets, Wait for Bed, bed readings on the Dashboard.</summary>
        public bool BedEnabled => BedMode != BedMode.None;

        /// <summary>A second PC410 controls the bed: patterns are written to, read from and started on both controllers.</summary>
        public bool DualBed => BedMode == BedMode.SecondPc410;

        /// <summary>The top PC410 reads the bed on IN2 and ReflowLink switches it through OUT2.</summary>
        public bool SingleBed => BedMode == BedMode.SinglePc410;

        /// <summary>"IN2 (Top IR)" is shown as an informative reading (with a single PC410, IN2 is the bed temperature instead).</summary>
        public bool IrIn2Shown => !SingleBed && Settings.ReadIn2;

        /// <summary>"IN2 (Bed Heat)" is shown: the second PC410's second input, information only.</summary>
        public bool BedIn2Shown => DualBed && Settings.Bed.ReadIn2;

        /// <summary>Switches an informative IN2 reading on or off (the Top IR one, or the second PC410's).</summary>
        public void SetIn2Reading(bool bed, bool on) {
            if (bed) Settings.Bed.ReadIn2 = on;
            else Settings.ReadIn2 = on;
            ApplyBedMode();
            Settings.Save();
            BedEnabledChanged?.Invoke();
        }

        /// <summary>Profiles known to be stored in controller patterns 0..9 (read or written this session).</summary>
        public readonly ReflowProfile[] SlotProfiles = new ReflowProfile[10];

        // Patterns the controller rejected while being written; they can't be started until rewritten. What happens in the
        // simulator says nothing about the station: it has its own, which aren't saved.
        private readonly HashSet<int> _blockedSlots, _simulatorBlocks = [];

        private HashSet<int> Blocks => Device.IsConnected && Device.IsSimulator ? _simulatorBlocks : _blockedSlots;

        // Which controllers the known profiles belong to (port and address, or the simulator).
        private string _irLink, _bedLink;

        /// <summary>
        /// Another controller than before is connected: what's known about the patterns belongs to the previous one. Tried in
        /// the simulator, a profile would otherwise seem to be in the station's pattern as well.
        /// </summary>
        private void OnConnected(ControllerChannel channel) {
            if (channel.Device.State != LinkStatus.Connected) return;
            string link = $"{channel.Device.LinkName.Split(',')[0]}/{channel.Device.Address}"; // the port, or "Simulator"
            ref string known = ref channel.IsBed ? ref _bedLink : ref _irLink;
            if (known == link) return;
            bool other = known != null;
            known = link;
            if (other) ForgetPatterns();
            else if (!channel.IsBed) SlotProfilesChanged?.Invoke(); // the simulator's own blocks may show now
        }

        private void ForgetPatterns() {
            Array.Clear(SlotProfiles, 0, SlotProfiles.Length);
            SlotProfilesChanged?.Invoke();
        }

        /// <summary>
        /// A pattern was read or written, which also selects it on the controller: the Dashboard selects it too, so that
        /// Start runs the pattern that was just prepared.
        /// </summary>
        public event Action<int> PatternPrepared;

        public void NotePrepared(int slot) => PatternPrepared?.Invoke(slot);

        public event Action SlotProfilesChanged;
        public event Action<string, StatusKind> StatusChanged;
        /// <summary>null = hide, negative = indeterminate, 0..1 = progress.</summary>
        public event Action<double?> ProgressChanged;
        public event Action BusyChanged;
        public event Action<string> NavigateRequested;
        /// <summary>Raised after the station or its controller units change.</summary>
        public event Action StationChanged;
        /// <summary>Raised after the bed heat hardware (<see cref="BedMode"/>) or an IN2 reading is switched.</summary>
        public event Action BedEnabledChanged;
        /// <summary>Raised after a connection setting (port, baud rate, simulator…) was changed.</summary>
        public event Action ConnectionSettingsChanged;

        public void NoteConnectionSettings() => ConnectionSettingsChanged?.Invoke();

        /// <summary>An operation or a Stop is talking to the controllers.</summary>
        public bool Busy => _busy > 0 || _stopping > 0;

        /// <summary>A Stop is on its way (what went wrong with one may still be on the screen).</summary>
        public bool Stopping => _stopping > 0;

        /// <summary>Counts Stop requests, so an operation that finishes after a Stop can tell it was overtaken.</summary>
        public int StopCount { get; private set; }

        /// <summary>True while either controller's auto-tune runs.</summary>
        public bool AutoTuneRunning => Ir.AutoTuneRunning || BedChannel.AutoTuneRunning;

        /// <summary>
        /// Changes the bed heat hardware. Leaving single PC410 control switches OUT2 off first, since nothing would
        /// regulate the bed any more; if that can't be confirmed nothing changes and false is returned, unless
        /// <paramref name="forceIfNotOff"/> says to go ahead anyway.
        /// </summary>
        public bool SetBedMode(BedMode mode, Func<bool> forceIfNotOff = null) {
            if (Settings.Bed.Mode == mode) return true;
            if (SingleBed && Device.IsConnected) {
                bool off = BusyDialog.Run(Owner, "Switching the bed off…", () => BedSwitch.SwitchOffAsync());
                if (!off && (forceIfNotOff == null || !forceIfNotOff())) {
                    BedSwitch.ResumeAfterSwitchOff();
                    return false;
                }
            }
            LetGo();
            Settings.Bed.Mode = mode;
            Settings.Bed.Enabled = mode == BedMode.SecondPc410;
            ApplyBedMode();
            Settings.Save();
            BedEnabledChanged?.Invoke();
            return true;
        }

        /// <summary>
        /// Resumes a controller that's only on hold to wait for the other heater, before its connection is closed or the bed
        /// hardware changes: nobody would do it afterwards.
        /// </summary>
        /// <param name="quiet">Don't open a window if it can't be confirmed (Windows is shutting down).</param>
        public void LetGo(bool quiet = false) {
            if (Sync.HeldByUser) {
                // Somebody has put one of them on hold: the one that waits for it mustn't go on alone.
                Sync.UserHold = true;
                return;
            }
            if (!Sync.HoldsAnything) return;
            bool ok;
            try {
                ok = BusyDialog.Run(Owner, "Resuming the program…", Sync.LetGoAsync);
            } catch {
                ok = false;
            }
            if (!ok && !quiet) DarkDialog.Show(Owner, "Program may still be on hold",
                "A program was on hold to wait for the other heater, and its controller didn't confirm that it goes on. "
                + "Resume or stop it on the station's front panel.", DialogTone.Warning, ["OK"]);
        }

        /// <summary>Tells the controllers and services what to read and do for the current bed and IN2 settings.</summary>
        internal void ApplyBedMode() {
            bool single = SingleBed;
            Sync.Enabled = BedEnabled;
            Sync.VirtualBed = single ? BedSwitch.VirtualBed : null;
            Sync.HoldVirtualBed = single ? held => BedSwitch.VirtualHold = held : null;
            BedSwitch.IrHeldForBed = () => Sync.IrHeldForBed;
            BedSwitch.MayStartHold = single ? Sync.BedMayStartHold : null;
            BedSwitch.Enabled = single;
            Device.ReadIn2 = single || Settings.ReadIn2;
            Device.ReadAlarm2 = single;
            Device.LongestPollIntervalMs = single ? BedSwitchController.LongestPollIntervalMs : int.MaxValue;
            Bed.ReadIn2 = DualBed && Settings.Bed.ReadIn2;
        }

        public void SetSlotProfile(int slot, ReflowProfile p) {
            if (slot is < 0 or > 9) return;
            SlotProfiles[slot] = p?.Clone();
            if (p?.Holdback is double ir) SetHoldback(false, ir);
            if (DualBed && p?.BedHoldback is double bed) SetHoldback(true, bed);
            SlotProfilesChanged?.Invoke();
        }

        /// <summary>
        /// A controller's holdback was read or written: it has one for all patterns, so it's now the holdback of every
        /// pattern that's known here.
        /// </summary>
        public void NoteHoldback(bool bed, double value) {
            SetHoldback(bed, value);
            SlotProfilesChanged?.Invoke();
        }

        private void SetHoldback(bool bed, double value) {
            foreach (var known in SlotProfiles) {
                if (known == null) continue;
                if (bed) known.BedHoldback = value;
                else known.Holdback = value;
            }
            // The waits go by it too, also for a run that's started on the front panel later on.
            foreach (var saved in Settings.PatternSyncs) {
                if (bed) saved.BedHoldback = value;
                else saved.IrHoldback = value;
            }
        }

        public bool IsSlotBlocked(int slot) => Blocks.Contains(slot);

        /// <summary>Marks a pattern as unusable after the controller rejected part of a profile.</summary>
        public void BlockSlot(int slot) {
            if (slot is < 0 or > 9) return;
            Blocks.Add(slot);
            SlotProfiles[slot] = null;
            SaveBlockedSlots();
            SlotProfilesChanged?.Invoke();
        }

        public void UnblockSlot(int slot) {
            if (!Blocks.Remove(slot)) return;
            SaveBlockedSlots();
            SlotProfilesChanged?.Invoke();
        }

        /// <summary>Blocks survive a restart: a partly written pattern stays unusable until a valid profile is written.</summary>
        private void SaveBlockedSlots() {
            Settings.BlockedPatterns = [.. _blockedSlots.OrderBy(s => s)];
            Settings.Save();
        }

        public string SlotLabel(int slot) {
            if (IsSlotBlocked(slot)) return $"Pattern {slot}: rejected, write it again";
            var p = SlotProfiles[slot];
            if (p == null) return $"Pattern {slot}";
            string name = string.IsNullOrWhiteSpace(p.Name) ? (p.Steps.Count == 1 ? "1 step" : $"{p.Steps.Count} steps") : p.Name;
            return $"Pattern {slot}: {name}";
        }

        public IEnumerable<string> SlotLabels() {
            for (int i = 0; i < 10; i++) yield return SlotLabel(i);
        }

        public void SetStatus(string message, StatusKind kind = StatusKind.Normal) {
            AppLog.Write(kind switch { StatusKind.Error => "ERROR", StatusKind.Warning => "WARN", _ => "INFO" }, message);
            StatusChanged?.Invoke(message, kind);
        }

        /// <summary>
        /// A stop is about to be sent: counts it (so a start finishing afterwards isn't set up as a run) and cancels the
        /// operation in progress.
        /// </summary>
        public void BeginStop() {
            StopCount++;
            CancelOperation();
        }

        /// <summary>Cancels the operation in progress at its next step (used by Stop and before exiting).</summary>
        public void CancelOperation() {
            try { _opCts?.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void Navigate(string page) => NavigateRequested?.Invoke(page);

        /// <summary>Selects a station: applies its temperature limit (unless kept) and units, saves, and notifies the UI.</summary>
        public void ChangeStation(string id, bool keepLimit = false) {
            Settings.SelectStation(id, keepLimit);
            ApplyStation();
        }

        /// <summary>
        /// Call after the station, the generic station's units or the bed controller's units changed. When the units
        /// change, the patterns already in the controller were written for the old ones: what ReflowLink knew about them
        /// is forgotten, and the user is told.
        /// </summary>
        public void ApplyStation() {
            var ir = Settings.Units;
            var bed = Settings.Bed.Units;
            bool irChanged = !SameUnits(ir, _irUnits);
            bool bedChanged = DualBed && !SameUnits(bed, _bedUnits);
            _irUnits = ir;
            _bedUnits = bed;
            Device.SetUnits(ir);
            Bed.SetUnits(bed);
            Sync.PairedHint = BedSwitch.PairedHint = Settings.SegmentsPaired;
            Settings.Save();
            if ((irChanged || bedChanged) && _warnOnUnitChange) {
                ForgetPatterns();
                string which = irChanged && bedChanged ? "both controllers" : irChanged ? "the Top IR controller" : "the Bed Heat controller";
                DarkDialog.Show(Owner, "Controller units changed",
                    $"The ramp and hold units of {which} changed. Patterns already stored in the controller were written for the old units, "
                    + "so ReflowLink now reads their ramps and holds differently.\n\nRead each pattern back on the Profiles page and check it, "
                    + "or write your profiles again, before running them.", DialogTone.Warning, ["OK"]);
            }
            _warnOnUnitChange = true;
            StationChanged?.Invoke();
        }

        private static bool SameUnits(ControllerUnits a, ControllerUnits b) =>
            a != null && b != null && a.Ramp == b.Ramp && a.Dwell == b.Dwell;

        public bool EnsureConnected() => EnsureConnected(Ir);

        public bool EnsureConnected(ControllerChannel channel) {
            if (channel.Device.IsConnected) return true;
            int r = DarkDialog.Show(Owner, $"{channel.Name} not connected",
                $"Connect to the {channel.Name} controller first (use its Connect button in the sidebar).",
                DialogTone.Info, ["Connection settings", "Close"], 1);
            if (r == 0) Navigate("settings");
            return false;
        }

        /// <summary>Both controllers needed by a pattern operation are connected (the bed only when it's a second PC410).</summary>
        public bool EnsurePairConnected() => EnsureConnected(Ir) && (!DualBed || EnsureConnected(BedChannel));

        /// <summary>Runs an exclusive operation on the top IR controller with busy state, progress and error reporting.</summary>
        public Task<(bool ok, T result)> RunAsync<T>(string label, Func<Pc410Device, IProgress<OperationProgress>, CancellationToken, T> op) =>
            RunOnAsync(Ir, label, op);

        /// <summary>Runs an exclusive operation on one controller.</summary>
        public Task<(bool ok, T result)> RunOnAsync<T>(ControllerChannel channel, string label, Func<Pc410Device, IProgress<OperationProgress>, CancellationToken, T> op) =>
            RunCoreAsync(label, () => EnsureConnected(channel), (progress, ct) => channel.Device.RunAsync(d => op(d, progress, ct)));

        public Task<(bool ok, bool result)> RunOnAsync(ControllerChannel channel, string label, Action<Pc410Device> op) =>
            RunOnAsync(channel, label, (d, p, ct) => { op(d); return true; });

        /// <summary>
        /// Runs an operation on both controllers at once (both locked, IR first). The bed device is null unless a second
        /// PC410 controls the bed.
        /// </summary>
        public Task<(bool ok, T result)> RunPairAsync<T>(string label, Func<Pc410Device, Pc410Device, IProgress<OperationProgress>, CancellationToken, T> op) =>
            RunCoreAsync(label, EnsurePairConnected, (progress, ct) =>
                DeviceService.RunBothAsync(Device, DualBed ? Bed : null, (ir, bed) => op(ir, bed, progress, ct)));

        /// <summary>
        /// Stops the program on every connected controller. It never waits for, or is refused by, another operation:
        /// that operation is cancelled at its next step, and Stop is sent as soon as each controller's bus is free. Unlike
        /// <see cref="RunPairAsync{T}"/> it doesn't need both controllers connected, so Stop still works when one is offline.
        /// Returns false (after telling the user) when a controller didn't take the command.
        /// </summary>
        public async Task<bool> StopAllAsync() {
            var targets = new[] { Ir, BedChannel }.Where(ch => ch.Device.IsConnected && (!ch.IsBed || DualBed)).ToList();
            if (targets.Count == 0) {
                EnsureConnected(Ir);
                return false;
            }
            BeginStop();
            _stopping++;
            BusyChanged?.Invoke();
            SetStatus("Stopping the program…");
            List<string> failed;
            try {
                failed = await StopHeatingAsync(targets);
            } finally {
                _stopping--;
                BusyChanged?.Invoke();
                Device.PollNow();
                Bed.PollNow();
            }
            if (failed.Count == 0) {
                SetStatus("Stopped", StatusKind.Success);
                return true;
            }
            string msg = (targets.Count == 1 ? "Couldn't stop the program. " : "Couldn't stop every controller. ") + string.Join(" ", failed);
            SetStatus(msg, StatusKind.Error);
            DarkDialog.Error(Owner, "Stop failed", msg + "\n\nStop the program on the station's front panel.");
            return false;
        }

        /// <summary>Stops the program, or an auto-tune, on these controllers and makes sure of it.</summary>
        /// <param name="limitMs">The longest to wait for each of them.</param>
        /// <returns>What went wrong, one text for each controller that didn't confirm it.</returns>
        public static async Task<List<string>> StopHeatingAsync(IReadOnlyCollection<ControllerChannel> targets, int limitMs = Timeout.Infinite) {
            async Task<string> Tell(ControllerChannel channel, Action<Pc410Device> stop) {
                try {
                    var sent = channel.Device.RunStopAsync(stop);
                    if (await Task.WhenAny(sent, Task.Delay(limitMs)) != sent) return $"{channel.Name}: no answer in time";
                    await sent;
                    return null;
                } catch (Exception ex) {
                    return $"{channel.Name}: {DeviceService.Describe(ex)}";
                }
            }
            // Each is told once before making sure of it: on a shared port, one that doesn't answer holds up the other. There
            // they're told in turn, the Top IR first.
            if (targets.Count > 1) {
                bool shared = targets.Select(ch => ch.Device.PortName).Distinct(StringComparer.OrdinalIgnoreCase).Count() < targets.Count;
                var told = new List<Task>();
                foreach (var channel in targets) {
                    told.Add(Tell(channel, d => d.StopOnce()));
                    if (shared) await told[told.Count - 1];
                }
                await Task.WhenAll(told);
            }
            var errors = await Task.WhenAll(targets.Select(ch => Tell(ch, d => d.StopHeating())));
            return [.. errors.Where(e => e != null)];
        }

        private async Task<(bool ok, T result)> RunCoreAsync<T>(string label, Func<bool> ensure, Func<IProgress<OperationProgress>, CancellationToken, Task<T>> run) {
            if (!ensure()) return (false, default(T));
            if (Busy) {
                SetStatus("Another operation is still running…", StatusKind.Warning);
                return (false, default(T));
            }
            _busy++;
            var cts = new CancellationTokenSource();
            _opCts = cts;
            int stops = StopCount;
            BusyChanged?.Invoke();
            ProgressChanged?.Invoke(-1);
            SetStatus(label + "…");
            var progress = new Progress<OperationProgress>(p => {
                ProgressChanged?.Invoke(p.Total > 0 ? p.Done / (double)p.Total : -1);
                // Shown, but not logged: every step of every operation would flood the event log.
                if (!string.IsNullOrEmpty(p.Text)) StatusChanged?.Invoke(p.Text, StatusKind.Normal);
            });
            try {
                var r = await run(progress, cts.Token);
                SetStatus(label + ": done", StatusKind.Success);
                return (true, r);
            } catch (OperationCanceledException) {
                SetStatus(label + ": cancelled by Stop", StatusKind.Warning);
                return (false, default(T));
            } catch (ProfileRejectedException ex) {
                if (ex.PatternChanged) BlockSlot(ex.Slot);
                string title = ex.Interrupted ? label + (stops != StopCount ? " stopped" : " interrupted")
                    : ex.PatternChanged ? "Profile rejected by the controller" : label + " refused";
                SetStatus(title, StatusKind.Error);
                DarkDialog.Error(Owner, title, ex.Message);
                return (false, default(T));
            } catch (Exception ex) {
                string msg = ex is Pc410Exception or InvalidOperationException ? DeviceService.Describe(ex) : ex.Message;
                SetStatus(label + " failed: " + msg, StatusKind.Error);
                DarkDialog.Error(Owner, label + " failed", msg);
                return (false, default(T));
            } finally {
                if (_opCts == cts) _opCts = null;
                cts.Dispose();
                _busy--;
                ProgressChanged?.Invoke(null);
                BusyChanged?.Invoke();
                Device.PollNow();
                Bed.PollNow();
            }
        }

        public Task<(bool ok, bool result)> RunAsync(string label, Action<Pc410Device> op) =>
            RunAsync(label, (d, p, ct) => { op(d); return true; });

        public static Color StatusColor(StatusKind k) {
            return k switch {
                StatusKind.Success => Theme.Green,
                StatusKind.Warning => Theme.Yellow,
                StatusKind.Error => Theme.Red,
                _ => Theme.TextDim,
            };
        }
    }

    /// <summary>Base class for the main content pages.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public class PageBase : UserControl {
        private string _subtitle;

        public PageBase(AppState state, string title, string subtitle = "") {
            State = state;
            Title = title;
            _subtitle = subtitle;
            BackColor = Theme.Window;
            ForeColor = Theme.Text;
            Font = Theme.Body;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            HeaderTools = new FlowLayoutPanel {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                BackColor = Color.Transparent,
                Margin = Padding.Empty,
            };
        }

        protected AppState State { get; }
        public string Title { get; }

        /// <summary>Second line of the page header. Pages with something to say about their state put it here.</summary>
        public string Subtitle {
            get => _subtitle;
            protected set {
                if (_subtitle == value) return;
                _subtitle = value ?? "";
                SubtitleChanged?.Invoke();
            }
        }

        public event Action SubtitleChanged;

        /// <summary>The page's main actions; the main window shows them at the right end of the page header.</summary>
        public FlowLayoutPanel HeaderTools { get; }

        protected void AddHeaderTools(params Control[] tools) {
            foreach (var t in tools) t.Margin = new Padding(Theme.S(8), 0, 0, 0);
            HeaderTools.Controls.AddRange(tools);
        }

        public virtual void OnShown() { }

        /// <summary>Lets a page handle keyboard shortcuts (Ctrl+S…) while it is visible.</summary>
        public virtual bool HandleShortcut(Keys keys) => false;
    }
}
