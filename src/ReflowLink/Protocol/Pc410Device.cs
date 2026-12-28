// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using ReflowLink.Model;

namespace ReflowLink.Protocol {
    public enum ProgramState { Unknown, Idle, Running, Hold }

    public enum UnusedStepMode {
        /// <summary>Write 0 / 0 / 0 to every unused segment (behaviour confirmed on ACHI stations).</summary>
        Zeros,
        /// <summary>Write ramp = END to the first unused segment, zeros after it.</summary>
        EndMarker,
    }

    public sealed class Telemetry {
        public DateTime Time;
        public double? Pv;
        public double? Sp;
        public double? Op;
        public int? Os;
        public int? Segment;
        public int? StatusWord;
        public int? Pattern;
        public ProgramState State;
        /// <summary>Second input IN2 (P2): the bed thermocouple with a single PC410, or an informative reading. Only read when asked for.</summary>
        public double? Pv2;
        /// <summary>Alarm 2 value (A2), which switches OUT2 with a single PC410. Read every other poll when asked for.</summary>
        public double? Alarm2;
        /// <summary>The poll stopped early to let a command (Stop, a write) use the bus: readings after PV are missing.</summary>
        public bool Partial;
        /// <summary><see cref="State"/> wasn't read in this poll: it's the one from the poll before, for display only.</summary>
        public bool OldState;
    }

    public struct OperationProgress(int done, int total, string text) {
        public int Done = done;
        public int Total = total;
        public string Text = text;
    }

    public sealed class UploadResult {
        public List<string> Warnings = [];
    }

    /// <summary>Setpoint limits configured in the controller (LS / HS). Null when the controller doesn't report them.</summary>
    public readonly struct SetpointLimits(double? low, double? high) {
        public double? Low { get; } = low;
        public double? High { get; } = high;
        public bool Known => Low.HasValue || High.HasValue;
    }

    /// <summary>
    /// A profile that the controller cannot run as written: targets outside its setpoint limits,
    /// values it refused (NAK) or values it changed (clamped) while being written.
    /// </summary>
    /// <param name="situation">What the controllers hold now, when that needs more than "cleared" or "not cleared".</param>
    public sealed class ProfileRejectedException(int slot, IReadOnlyList<string> issues, bool patternChanged, bool patternCleared,
        bool interrupted = false, string situation = null)
        : Pc410Exception(BuildMessage(slot, issues, patternChanged, patternCleared, interrupted, situation)) {
        public int Slot { get; } = slot;
        public IReadOnlyList<string> Issues { get; } = issues;
        /// <summary>True when part of the profile had already been written to the pattern.</summary>
        public bool PatternChanged { get; } = patternChanged;
        /// <summary>True when the partly written pattern was emptied so it can't run.</summary>
        public bool PatternCleared { get; } = patternCleared;
        /// <summary>True when the write stopped because of a communication error rather than a rejected value.</summary>
        public bool Interrupted { get; } = interrupted;

        private static string BuildMessage(int slot, IReadOnlyList<string> issues, bool changed, bool cleared, bool interrupted, string situation) {
            string list = string.Join("\n", issues.Select(i => "• " + i));
            if (!changed) return $"Pattern {slot} was not changed:\n\n{list}";
            string what = interrupted ? "Writing the profile was interrupted" : "The controller rejected part of the profile";
            if (situation != null) return $"{what}:\n\n{list}\n\n{situation}";
            return cleared
                ? $"{what}, so pattern {slot} was cleared to stop it running with partial settings:\n\n{list}"
                : $"{what} and pattern {slot} could not be cleared. ReflowLink won't start it until a valid profile is written:\n\n{list}";
        }
    }

    /// <summary>The controller refused a holdback value, or stored a different one.</summary>
    public sealed class HoldbackRejectedException(string message) : Pc410Exception(message) { }

    /// <summary>The controller refused a control setting, or stored a different value.</summary>
    public sealed class SettingRejectedException(string message) : Pc410Exception(message) { }

    /// <summary>High-level PC410 operations (telemetry, profiles, program control).</summary>
    public sealed class Pc410Device(Pc410Client client) {
        public const string Pv = "PV", Sp = "SP", Op = "OP", Os = "OS", Sw = "SW", Se = "SE", Pattern = "ch", Holdback = "Hb", Sl = "SL", Hs = "HS", Ls = "LS";

        public const int OsStop = 0x0000, OsRun = 0x0002, OsHold = 0x0003;

        // Single PC410 bed control: the bed thermocouple is read on IN2 as P2, and OUT2
        // (configured 0P2 = AL02, AL02 = HIAL) is switched by writing alarm 2: "001" makes the high alarm active, so OUT2
        // closes and the bed controller may heat; "500" clears it, so OUT2 opens.
        public const string BedInput = "P2", BedAlarm = "A2";
        public const string BedOnValue = "001", BedOffValue = "500";
        /// <summary>An A2 value below this means OUT2 may be on (anything under 500 counts as not switched off).</summary>
        public const double BedOffThreshold = 500;

        // null = not tried yet, false = the controller doesn't report it, true = it answered before.
        private bool? _hsSupported, _lsSupported, _xsSupported;
        // IN2 and A2 matter for the bed: one refusal doesn't give up on them.
        private readonly OptionalReading _step = new(), _status = new(), _in2 = new() { MayBeMissing = false }, _a2 = new() { MayBeMissing = false };
        private int _cycle;
        private int? _lastSegment;

        /// <summary>
        /// When to ask for a reading the poll can do without. Every miss costs a timeout, so after a few in a row it isn't
        /// asked for in every poll any more: only every 10 s if it never answered (this controller doesn't have it), or every
        /// 2 s if it did. The bed control and the waits bridge gaps of up to 5 s, so a short disturbance on the cable mustn't
        /// be stretched past that.
        /// </summary>
        private sealed class OptionalReading {
            private readonly Stopwatch _since = new();
            private int _misses;
            private bool _answered;

            /// <summary>Whether a refusal (NAK) means that the controller doesn't have it, or is just another miss.</summary>
            public bool MayBeMissing { get; set; } = true;

            public bool Due => _misses < 3 || _since.Elapsed.TotalSeconds >= (_answered ? 2 : 10);

            public void Answered() {
                _answered = true;
                _misses = 0;
            }

            public void Missed(Pc410Exception why) {
                _misses = why is Pc410NakException && MayBeMissing ? 3 : _misses + 1;
                _since.Restart();
            }
        }

        public Pc410Client Client { get; } = client;

        /// <summary>Raised (on the calling thread) whenever the setpoint limits have been read from the controller.</summary>
        public event Action<SetpointLimits> LimitsRead;

        private volatile ControllerUnits _units = ControllerUnits.SecondsBased;

        /// <summary>
        /// Units the controller uses for ramp (r1..r8) and dwell (t1..t8) values. Can be changed while an operation runs:
        /// each one takes them once, at its start.
        /// </summary>
        public ControllerUnits Units { get => _units; set => _units = value; }

        public static ProgramState DecodeOs(int word) {
            if (word == 0) return ProgramState.Idle;
            if ((word & 0x0004) != 0 || (word & 0x0003) == 0x0003) return ProgramState.Hold;
            if ((word & 0x0002) != 0) return ProgramState.Running;
            return ProgramState.Unknown;
        }

        public static string[] SegmentMnemonics(int n) {
            if (n is < 1 or > Pc410Protocol.SegmentCount) throw new ArgumentOutOfRangeException(nameof(n));
            string s = n.ToString(CultureInfo.InvariantCulture);
            return ["r" + s, "l" + s, "t" + s];
        }

        /// <summary>Quick check used when connecting: reads PV once.</summary>
        public double Probe() => Client.ReadNumber(Pv);

        /// <param name="includePattern">Also read the selected pattern (ch).</param>
        /// <param name="in2">Also read the second input IN2 (P2) every poll.</param>
        /// <param name="alarm2">Also read alarm 2 (A2) every other poll, for single PC410 bed control.</param>
        /// <remarks>
        /// The bus is locked per reading, not for the whole poll, and once a command is waiting for the bus (Stop, a write)
        /// the readings still to come are skipped, so the command goes out after at most one reading. Everything but PV is
        /// optional: asked once, without retries, so a missing answer costs one timeout. A reading skipped or missed this
        /// way is bridged by the next poll (the bed control and the Dashboard keep the last good values for a few seconds).
        /// </remarks>
        public Telemetry ReadTelemetry(bool includePattern = false, bool in2 = false, bool alarm2 = false) {
            // The time is taken after the reading: it may have had to wait for a command to finish first.
            double pv = Client.ReadNumber(Pv);
            var t = new Telemetry {
                Time = DateTime.Now,
                Pv = pv,
                State = ProgramState.Unknown,
            };
            try {
                if (Yield()) return Partial(t);
                t.Sp = TryNumber(Sp);
                if (Yield()) return Partial(t);
                // The program state comes early: the bed control and Wait for Bed rely on it.
                try { t.Os = Client.ReadOptionalHexWord(Os); t.State = DecodeOs(t.Os.Value); } catch (Pc410Exception) { t.State = ProgramState.Unknown; }
                if (Yield()) return Partial(t);
                // (While the bed isn't read, a single PC410 keeps it off: its temperature is unknown.)
                if (in2) t.Pv2 = TryOptional(BedInput, _in2);
                if (Yield()) return Partial(t);
                if (alarm2 && _cycle % 2 == 0) t.Alarm2 = TryOptional(BedAlarm, _a2);
                if (Yield()) return Partial(t);
                t.Op = TryNumber(Op);
                if (Yield()) return Partial(t);
                if (TryOptional(Se, _step) is double se) {
                    t.Segment = DecodeSegment(se, t.State);
                    if (t.Segment == 1 && _lastSegment > 1) {
                        // At the end of the program SE goes back to 0, which is also step 1 of one that runs. OS was read
                        // before it: ask again, instead of reporting step 1 for a moment.
                        t.Segment = null;
                        if (Yield()) return Partial(t);
                        try { t.Os = Client.ReadOptionalHexWord(Os); t.State = DecodeOs(t.Os.Value); } catch (Pc410Exception) { t.State = ProgramState.Unknown; }
                        t.Segment = DecodeSegment(se, t.State);
                    }
                    _lastSegment = t.Segment;
                }
                if (Yield()) return Partial(t);
                if (_cycle % 5 == 0 && _status.Due) {
                    try {
                        t.StatusWord = Client.ReadOptionalHexWord(Sw);
                        _status.Answered();
                    } catch (Pc410Exception ex) {
                        _status.Missed(ex);
                    }
                }
                if (includePattern) {
                    if (Yield()) return Partial(t);
                    try { t.Pattern = (int)Math.Round(Client.ReadOptionalNumber(Pattern)); } catch (Pc410Exception) { }
                }
                return t;
            } catch (OperationCanceledException) {
                return Partial(t); // a Stop cut it short
            } finally {
                _cycle++;
            }
        }

        /// <summary>
        /// The program step from SE. Some PC410s report a plain step number; others report "0.0NN", where NN is the
        /// zero-based segment with ramp and dwell counted separately (0.000 = step 1 ramp, 0.001 = step 1 dwell,
        /// 0.011 = step 6 dwell). "0.000" is also what those report while idle, so it's only a step while a program
        /// runs or is held; with the program state unknown, the step is too (null).
        /// </summary>
        public static int? DecodeSegment(double se, ProgramState state) {
            if (se >= 1) return (int)se;
            if (state == ProgramState.Unknown) return null;
            return state is ProgramState.Running or ProgramState.Hold ? (int)Math.Round(se * 1000) / 2 + 1 : 0;
        }

        /// <summary>A command waits for the bus: leave the rest of this poll's readings for the next one.</summary>
        private bool Yield() => Client.CommandWaiting;

        private static Telemetry Partial(Telemetry t) {
            t.Partial = true;
            return t;
        }

        private double? TryNumber(string m) {
            try { return Client.ReadOptionalNumber(m); } catch (Pc410Exception) { return null; }
        }

        private double? TryOptional(string m, OptionalReading reading) {
            if (!reading.Due) return null;
            try {
                double v = Client.ReadOptionalNumber(m);
                reading.Answered();
                return v;
            } catch (Pc410Exception ex) {
                reading.Missed(ex);
                return null;
            }
        }

        public ProgramState ReadState() {
            return DecodeOs(Client.ReadHexWord(Os));
        }

        /// <summary>
        /// Switches OUT2 (single PC410 bed control) by writing alarm 2:
        /// A2 = 001 (on) or A2 = 500 (off).
        /// </summary>
        public void SetBedSwitch(bool on) => Client.Write(BedAlarm, on ? BedOnValue : BedOffValue);

        /// <summary>Reads alarm 2; below <see cref="BedOffThreshold"/> means OUT2 may be on.</summary>
        public double ReadBedAlarm() => Client.ReadNumber(BedAlarm);

        public int ReadPattern() {
            return (int)Math.Round(Client.ReadNumber(Pattern));
        }

        /// <summary>Reads the holdback band (°C). The PC410 has one holdback shared by all patterns.</summary>
        public double ReadHoldback() => Client.ReadNumber(Holdback);

        /// <summary>
        /// Writes the holdback band (°C) and reads it back. Throws if the controller refuses the value or stores a
        /// different one. Returns the value the controller holds. Applies to every pattern.
        /// </summary>
        public double WriteHoldback(double value) {
            if (value is not (>= ReflowProfile.HoldbackMin and <= ReflowProfile.HoldbackMax))
                throw new ArgumentOutOfRangeException(nameof(value), ReflowProfile.HoldbackRangeMessage);
            value = Math.Round(value, 1, MidpointRounding.AwayFromZero); // as it's sent, so that it's compared with the same value
            lock (Client.SyncRoot) {
                try {
                    Client.WriteNumber(Holdback, value, 1);
                } catch (Pc410NakException) {
                    throw new HoldbackRejectedException($"The controller refused holdback {value:0.#} °C.");
                }
                double actual = ReadHoldback();
                if (Math.Abs(actual - value) > 0.05)
                    throw new HoldbackRejectedException($"The controller stored holdback {actual:0.#} °C instead of {value:0.#} °C.");
                return actual;
            }
        }

        // ------------------------------------------------------------------ control tuning

        /// <summary>Tuning parameters this controller doesn't answer (found out once per connection).</summary>
        private readonly HashSet<string> _unsupported = [];

        /// <summary>
        /// Reads every Control Tuning setting. Settings the controller doesn't report are left null. Inside
        /// <c>DeviceService.RunAsync</c> the bus stays with this until it's done or cancelled (checked before each setting); to
        /// let a Stop or the telemetry poll in between, read them one by one (<see cref="ReadSetting"/>).
        /// </summary>
        public TuningSnapshot ReadTuning(IProgress<OperationProgress> progress, CancellationToken ct) {
            var snap = new TuningSnapshot { FromController = true, ReadAt = DateTime.Now };
            int total = TuningCatalog.All.Length + 1, done = 0;
            foreach (var p in TuningCatalog.All) {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new OperationProgress(done++, total, $"Reading {p.Name}…"));
                snap.Values[p.Mnemonic] = ReadSetting(p);
            }
            ct.ThrowIfCancellationRequested();
            progress?.Report(new OperationProgress(done, total, "Reading auto-tune…"));
            try { snap.AutoTune = ReadAutoTune(); } catch (Pc410Exception) { snap.AutoTune = null; }
            if (snap.Values.Values.All(v => v == null) && snap.AutoTune == null)
                throw new Pc410Exception("The controller didn't report any control settings.");
            return snap;
        }

        /// <summary>
        /// Reads one setting; null when this controller doesn't have it, which is remembered, so it doesn't cost a timeout
        /// every time. Throws when the controller doesn't answer at all.
        /// </summary>
        public double? ReadSetting(TuningParameter p) {
            if (_unsupported.Contains(p.Mnemonic)) return null;
            double? value = ReadIfPresent(p.Mnemonic, Client.ReadOptionalNumber);
            if (value == null) _unsupported.Add(p.Mnemonic);
            return value;
        }

        /// <summary>
        /// Reads a parameter that this controller may not have. Null when it doesn't: it refuses the read, or stays silent
        /// twice while it answers for PV in between, so a reply lost on the way doesn't count as a missing parameter.
        /// </summary>
        private T? ReadIfPresent<T>(string mnemonic, Func<string, T> read) where T : struct {
            for (int attempt = 1; ; attempt++) {
                try {
                    return read(mnemonic);
                } catch (Pc410NakException) {
                    return null;
                } catch (Pc410Exception) {
                    if (!LinkAlive()) throw;
                    if (attempt == 2) return null;
                }
            }
        }

        private bool LinkAlive() {
            try { Probe(); return true; } catch (Pc410Exception) { return false; }
        }

        /// <summary>
        /// Writes one control setting and reads it back. Refused while a program or auto-tune runs. Throws
        /// <see cref="SettingRejectedException"/> if the controller refuses the value (NAK) or stores a different one;
        /// in the second case the controller's value has changed.
        /// </summary>
        public double WriteSetting(TuningParameter p, double value) {
            if (p == null) throw new ArgumentNullException(nameof(p));
            value = p.Round(value);
            if (!p.InRange(value)) throw new ArgumentOutOfRangeException(nameof(value), p.RangeText);
            lock (Client.SyncRoot) {
                EnsureIdle("change control settings");
                if (ReadAutoTune() == true) throw new Pc410Exception("Auto-tune is running. Wait for it to finish before changing control settings.");
                try {
                    Client.WriteNumber(p.Mnemonic, value, p.Decimals);
                } catch (Pc410NakException) {
                    throw new SettingRejectedException($"The controller refused {p.Name} = {p.Format(value)}.");
                }
                double actual = Client.ReadNumber(p.Mnemonic);
                _unsupported.Remove(p.Mnemonic);
                if (!p.Same(actual, value))
                    throw new SettingRejectedException($"The controller stored {p.Name} as {p.Format(actual)} instead of {p.Format(value)}.");
                return actual;
            }
        }

        /// <summary>
        /// True while the controller's auto-tune runs; null when the controller doesn't have it. Once the controller has
        /// answered, a failed read throws instead of switching the check off.
        /// </summary>
        public bool? ReadAutoTune() {
            if (_xsSupported == false) return null;
            int? word = _xsSupported == true ? Client.ReadHexWord(TuningCatalog.AutoTune) : ReadIfPresent(TuningCatalog.AutoTune, Client.ReadOptionalHexWord);
            _xsSupported = word.HasValue;
            return word is int w ? (w & 0x0001) != 0 : null;
        }

        /// <summary>Starts or stops the controller's auto-tune (bit 0 of XS) and checks that it took effect.</summary>
        public void SetAutoTune(bool on) {
            lock (Client.SyncRoot) {
                if (on) EnsureIdle("start auto-tune");
                int word = 0;
                try { word = Client.ReadHexWord(TuningCatalog.AutoTune); } catch (Pc410Exception) { }
                word = on ? word | 0x0001 : word & ~0x0001;
                try {
                    Client.WriteHexWord(TuningCatalog.AutoTune, word);
                } catch (Pc410NakException) {
                    throw new SettingRejectedException(on ? "The controller refused to start auto-tune." : "The controller refused to stop auto-tune.");
                }
                bool running = (Client.ReadHexWord(TuningCatalog.AutoTune) & 0x0001) != 0;
                _xsSupported = true;
                if (running != on)
                    throw new SettingRejectedException(on ? "The controller didn't start auto-tune." : "The controller reports that auto-tune is still running.");
            }
        }

        public void SelectPattern(int slot) {
            if (slot is < Pc410Protocol.PatternMin or > Pc410Protocol.PatternMax)
                throw new ArgumentOutOfRangeException(nameof(slot), "Pattern must be 0..9.");
            lock (Client.SyncRoot) {
                EnsureIdle("change the active pattern");
                Client.WriteInteger(Pattern, slot);
                int actual = ReadPattern();
                if (actual != slot)
                    throw new Pc410Exception($"Controller reports pattern {actual} after selecting {slot}.");
            }
        }

        public void EnsureIdle(string action) {
            ProgramState st;
            try { st = ReadState(); } catch (Pc410Exception) { return; } // OS not readable: let the controller decide.
            if (st is ProgramState.Running or ProgramState.Hold)
                throw new Pc410Exception($"Stop the running program before trying to {action}.");
        }

        public ReflowProfile DownloadProfile(int slot, IProgress<OperationProgress> progress, CancellationToken ct) {
            var units = Units;
            lock (Client.SyncRoot) {
                int total = 2 + Pc410Protocol.SegmentCount;
                progress?.Report(new OperationProgress(0, total, $"Selecting pattern {slot}…"));
                // Already selected: nothing to change, which also allows reading the pattern that's running. Another pattern
                // can't be selected while a program runs, since that would change the program.
                int current = -1;
                try { current = ReadPattern(); } catch (Pc410Exception) { }
                if (current != slot) {
                    // Selecting another pattern changes the program, so only when the controller is known to be idle.
                    ProgramState state;
                    try {
                        state = ReadState();
                    } catch (Pc410Exception) {
                        if (!LinkAlive()) throw; // the connection is what's wrong
                        state = ProgramState.Unknown;
                    }
                    if (state is ProgramState.Running or ProgramState.Hold)
                        throw new Pc410Exception($"{(current >= 0 ? $"Pattern {current}" : "A program")} is running. Stop it before reading pattern {slot}: "
                            + "the PC410 can only read the selected pattern.");
                    if (state == ProgramState.Unknown)
                        throw new Pc410Exception($"The controller didn't report whether a program is running, so pattern {slot} wasn't selected. Try again.");
                    SelectPattern(slot);
                }

                var p = new ReflowProfile { Name = "" };
                progress?.Report(new OperationProgress(1, total, "Reading holdback…"));
                try { p.Holdback = Client.ReadNumber(Holdback); } catch (Pc410Exception) { p.Holdback = null; }

                bool ended = false;
                for (int n = 1; n <= Pc410Protocol.SegmentCount; n++) {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report(new OperationProgress(1 + n, total, $"Reading step {n}…"));
                    if (ended) continue;
                    var m = SegmentMnemonics(n);
                    string rampRaw = Client.Read(m[0]);
                    if (Pc410Protocol.IsEnd(rampRaw)) { ended = true; continue; }
                    double target = Client.ReadNumber(m[1]);
                    double hold = Client.ReadNumber(m[2]);
                    if (!Pc410Protocol.TryParseNumber(rampRaw, out double ramp))
                        throw new Pc410FrameException($"Step {n}: invalid ramp value '{rampRaw}'.");
                    if (ramp <= 0 && target <= 0 && hold <= 0) { ended = true; continue; }
                    p.Steps.Add(new ProfileStep(Math.Round(units.RampFromNative(ramp), 4), target, units.DwellFromNative(hold)));
                }
                progress?.Report(new OperationProgress(total, total, "Done"));
                return p;
            }
        }

        /// <summary>
        /// Reads the controller's setpoint limits (LS / HS). Null for one that this controller doesn't have (see
        /// <see cref="ReadIfPresent{T}"/>). Once it has answered, a later failure is a communication error and is thrown, so a
        /// glitch can never switch the limit checks off.
        /// </summary>
        public SetpointLimits ReadSetpointLimits() {
            lock (Client.SyncRoot) {
                double? high = ReadLimit(Hs, ref _hsSupported);
                double? low = ReadLimit(Ls, ref _lsSupported);
                var limits = new SetpointLimits(low, high);
                LimitsRead?.Invoke(limits);
                return limits;
            }
        }

        private double? ReadLimit(string mnemonic, ref bool? supported) {
            if (supported == false) return null;
            if (supported == true) return Client.ReadNumber(mnemonic);
            double? value = ReadIfPresent(mnemonic, Client.ReadOptionalNumber);
            supported = value.HasValue;
            return value;
        }

        /// <summary>Lists the steps whose targets are outside the given limits.</summary>
        public static List<string> CheckTargets(ReflowProfile profile, SetpointLimits limits, double? softwareLimit = null) {
            var issues = new List<string>();
            for (int i = 0; i < profile.Steps.Count; i++) {
                double t = profile.Steps[i].Target;
                if (softwareLimit is double max && t > max + 0.05)
                    issues.Add($"Step {i + 1}: target {t:0.#} °C is above ReflowLink's limit of {max:0.#} °C.");
                if (limits.High is double hs && t > hs + 0.05)
                    issues.Add($"Step {i + 1}: target {t:0.#} °C is above the controller's setpoint limit (HS = {hs:0.#} °C).");
                if (limits.Low is double ls && t < ls - 0.05)
                    issues.Add($"Step {i + 1}: target {t:0.#} °C is below the controller's setpoint limit (LS = {ls:0.#} °C).");
            }
            return issues;
        }

        /// <summary>
        /// Reads a pattern and checks it can run: targets within ReflowLink's limit and the controller's setpoint limits.
        /// Throws <see cref="ProfileRejectedException"/> otherwise. Used before starting a program.
        /// </summary>
        public ReflowProfile CheckPattern(int slot, double softwareLimit, IProgress<OperationProgress> progress, CancellationToken ct) {
            lock (Client.SyncRoot) {
                var profile = DownloadProfile(slot, progress, ct);
                if (profile.Steps.Count == 0)
                    throw new ProfileRejectedException(slot, ["The pattern is empty."], false, false);
                var issues = CheckTargets(profile, ReadSetpointLimits(), softwareLimit);
                if (issues.Count > 0) throw new ProfileRejectedException(slot, issues, false, false);
                return profile;
            }
        }

        /// <summary>
        /// Writes a profile to a pattern. Targets outside the controller's setpoint limits are refused before anything
        /// is written. If the controller rejects (NAK) or changes (clamps) a value during the write, writing stops,
        /// the pattern is cleared and a <see cref="ProfileRejectedException"/> is thrown.
        /// </summary>
        public UploadResult UploadProfile(ReflowProfile profile, int slot, UnusedStepMode unusedMode, bool verify,
            IProgress<OperationProgress> progress, CancellationToken ct) {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            if (profile.Steps.Count is < 1 or > Pc410Protocol.SegmentCount)
                throw new ArgumentException("Profile must have 1 to 8 steps.");

            var units = Units;
            var result = new UploadResult();
            lock (Client.SyncRoot) {
                int total = 3 + Pc410Protocol.SegmentCount * 2;
                int done = 0;
                progress?.Report(new OperationProgress(done, total, "Checking the controller's setpoint limits…"));
                var limitIssues = CheckTargets(profile, ReadSetpointLimits());
                if (limitIssues.Count > 0) throw new ProfileRejectedException(slot, limitIssues, false, false);
                done++;

                progress?.Report(new OperationProgress(done, total, $"Selecting pattern {slot}…"));
                SelectPattern(slot);
                done++;

                // Holdback goes first: if the controller refuses it, the pattern hasn't been touched yet.
                progress?.Report(new OperationProgress(done, total, "Writing holdback…"));
                if (profile.Holdback is double holdback) {
                    try {
                        WriteHoldback(holdback);
                    } catch (HoldbackRejectedException ex) {
                        throw new ProfileRejectedException(slot, [ex.Message], false, false);
                    }
                }
                done++;

                // Planned (mnemonic, data) for each segment so we can verify afterwards.
                var planned = new List<string[]>();
                for (int n = 1; n <= Pc410Protocol.SegmentCount; n++) {
                    var m = SegmentMnemonics(n);
                    if (n <= profile.Steps.Count) {
                        var s = profile.Steps[n - 1];
                        planned.Add([m[0], Pc410Protocol.FormatNumber(units.RampToNative(s.RampRate), units.RampDecimals)]);
                        planned.Add([m[1], Pc410Protocol.FormatNumber(s.Target, 1)]);
                        planned.Add([m[2], Pc410Protocol.FormatNumber(units.DwellToNative(s.HoldSeconds), units.DwellDecimals)]);
                    } else {
                        bool first = n == profile.Steps.Count + 1;
                        planned.Add([m[0], unusedMode == UnusedStepMode.EndMarker && first ? Pc410Protocol.EndValue : "0"]);
                        planned.Add([m[1], "0"]);
                        planned.Add([m[2], "0"]);
                    }
                }

                // Stop pressed before anything was written: the pattern is still what it was, so it isn't cleared either.
                ct.ThrowIfCancellationRequested();
                var rejected = new List<string>();
                int step = 1;
                try {
                    for (; step <= Pc410Protocol.SegmentCount && rejected.Count == 0; step++) {
                        ct.ThrowIfCancellationRequested();
                        progress?.Report(new OperationProgress(done, total, $"Writing step {step}…"));
                        for (int k = 0; k < 3; k++) {
                            var item = planned[(step - 1) * 3 + k];
                            try {
                                Client.Write(item[0], item[1]);
                            } catch (Pc410NakException) {
                                rejected.Add(step <= profile.Steps.Count
                                    ? $"Step {step}: the controller rejected {ValueName(k)} {item[1]}{UnitSuffix(k, units)} ({item[0]})."
                                    : $"Step {step} is unused, and the controller refused {item[1]} for {item[0]}." +
                                      (Pc410Protocol.IsEnd(item[1]) ? " Set Unused steps to “Write zeros” in Settings." : ""));
                                break;
                            }
                        }
                        done++;
                    }
                } catch (Pc410Exception ex) {
                    throw Interrupted(slot, $"Communication failed while writing step {step}: {ex.Message}");
                } catch (OperationCanceledException) {
                    // Stop pressed while writing: the pattern is only partly written.
                    throw Interrupted(slot, $"Writing was cancelled at step {step}.");
                }
                if (rejected.Count > 0) throw new ProfileRejectedException(slot, rejected, true, TryClearPattern());

                // Read back. Targets of the profile's steps are always checked, because a controller may silently
                // limit a setpoint instead of rejecting it. Everything else is checked when verification is on.
                for (int n = 1; n <= Pc410Protocol.SegmentCount; n++) {
                    // Cancelled before the targets were checked: the controller may hold clamped values.
                    if (ct.IsCancellationRequested) throw Interrupted(slot, $"Checking was cancelled at step {n}.");
                    progress?.Report(new OperationProgress(done, total, $"Verifying step {n}…"));
                    for (int k = 0; k < 3; k++) {
                        bool isTarget = k == 1 && n <= profile.Steps.Count;
                        if (!verify && !isTarget) continue;
                        var item = planned[(n - 1) * 3 + k];
                        string back;
                        try {
                            back = Client.Read(item[0]).Trim();
                        } catch (Pc410Exception ex) {
                            throw Interrupted(slot, $"Communication failed while checking step {n}: {ex.Message}");
                        } catch (OperationCanceledException) {
                            throw Interrupted(slot, $"Checking was cancelled at step {n}.");
                        }
                        if (ValuesMatch(item[1], back, k switch { 0 => units.RampDecimals, 1 => 1, _ => units.DwellDecimals })) continue;
                        if (isTarget)
                            rejected.Add($"Step {n}: target {item[1]} °C was changed to {back} °C by the controller (its setpoint limit is probably lower).");
                        else
                            result.Warnings.Add($"Step {n} {item[0]}: wrote {item[1]}, controller reports {back}.");
                    }
                    done++;
                }
                if (rejected.Count > 0) throw new ProfileRejectedException(slot, rejected, true, TryClearPattern());
                progress?.Report(new OperationProgress(total, total, "Done"));
            }
            return result;
        }

        /// <summary>Clears a partly written pattern after a communication error and builds the exception to throw.</summary>
        private ProfileRejectedException Interrupted(int slot, string issue) {
            bool cleared = TryClearPattern();
            return new ProfileRejectedException(slot, [issue], true, cleared, interrupted: true);
        }

        private static string ValueName(int k) => k switch {
            0 => "ramp rate",
            1 => "target",
            _ => "hold time",
        };

        private static string UnitSuffix(int k, ControllerUnits units) => k switch {
            0 => units.Ramp == RampUnit.PerMinute ? " °C/min" : " °C/s",
            1 => " °C",
            _ => units.Dwell == DwellUnit.Minutes ? " min" : " s",
        };

        /// <summary>
        /// Empties the selected pattern after a rejected write so it can't run with partial settings:
        /// ends the program at step 1 (END), or writes zeros to step 1 if END isn't accepted.
        /// </summary>
        private bool TryClearPattern() {
            // Also when a Stop is what interrupted the write. Nothing runs while a pattern is written, so that can wait for it.
            using var context = Pc410Client.StopContext();
            var m = SegmentMnemonics(1);
            try {
                Client.Write(m[0], Pc410Protocol.EndValue);
                return true;
            } catch (Pc410Exception) { }
            try {
                Client.Write(m[0], "0");
                Client.Write(m[1], "0");
                Client.Write(m[2], "0");
                return true;
            } catch (Pc410Exception) {
                return false;
            }
        }

        /// <param name="decimals">Decimals the value was written with: a difference in the last one counts.</param>
        public static bool ValuesMatch(string written, string readBack, int decimals = 1) {
            if (Pc410Protocol.IsEnd(written) || Pc410Protocol.IsEnd(readBack))
                return Pc410Protocol.IsEnd(written) && Pc410Protocol.IsEnd(readBack);
            if (Pc410Protocol.TryParseNumber(written, out double a) && Pc410Protocol.TryParseNumber(readBack, out double b))
                return Math.Abs(a - b) <= Math.Min(0.051, 0.51 * Math.Pow(10, -decimals));
            return string.Equals(written.Trim(), readBack.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Checks that a program can be started and selects its pattern. Nothing runs yet, so after an error here there's
        /// nothing to stop.
        /// </summary>
        public void PrepareStart(int? slot) {
            lock (Client.SyncRoot) {
                if (ReadAutoTune() == true)
                    throw new Pc410Exception("Auto-tune is running. Wait for it to finish, or stop it on the Control Tuning page, before starting a program.");
                // Run sent to a program on hold would carry on with it from where it was held.
                var state = ReadState();
                if (state != ProgramState.Idle)
                    throw new Pc410Exception(state switch {
                        ProgramState.Hold => "A program is on hold. Resume it, or stop it before starting another.",
                        ProgramState.Running => "A program is already running. Stop it before starting another.",
                        _ => "The controller didn't report whether a program is running, so nothing was started. Try again.",
                    });
                if (slot is not int pattern) return;
                int current = -1;
                try { current = ReadPattern(); } catch (Pc410Exception) { }
                if (current != pattern) SelectPattern(pattern);
            }
        }

        /// <summary>Starts the selected pattern (see <see cref="PrepareStart"/>).</summary>
        public void Run() => Client.WriteHexWord(Os, OsRun);

        public void Start(int? slot) {
            lock (Client.SyncRoot) {
                PrepareStart(slot);
                Run();
            }
        }

        /// <summary>
        /// Stops the program, ahead of everything else on the bus, and makes sure of it: the controller is asked whether it's
        /// idle, and told again if it isn't. Throws when it can't be confirmed.
        /// </summary>
        public void Stop() {
            using var announced = Client.AnnounceStop();
            using var context = Pc410Client.StopContext();
            lock (Client.SyncRoot) {
                for (int attempt = 1; ; attempt++) {
                    try {
                        Client.WriteHexWord(Os, OsStop);
                    } catch (Pc410Exception) {
                        // Whatever became of the command, what counts is that nothing runs.
                        if (StateAfterStop() == ProgramState.Idle) return;
                        throw;
                    }
                    if (StateAfterStop() is ProgramState.Idle or null) return;
                    Thread.Sleep(100); // it may need a moment
                    if (StateAfterStop() is ProgramState.Idle or null) return;
                    if (attempt == 3) throw new Pc410Exception("The controller took the Stop, but reports that its program is still running.");
                }
            }
        }

        /// <summary>The program state; null when the controller answers, but doesn't report it. Throws when it doesn't answer.</summary>
        private ProgramState? StateAfterStop() {
            try {
                return ReadState();
            } catch (Pc410Exception) {
                if (!LinkAlive()) throw;
                return null;
            }
        }

        /// <summary>
        /// Stops the program, and an auto-tune if one runs: that drives the heater too, and carries on when only the program is
        /// stopped. Both are tried, whatever happens to the other.
        /// </summary>
        public void StopHeating() {
            using var announced = Client.AnnounceStop();
            using var context = Pc410Client.StopContext();
            lock (Client.SyncRoot) {
                Exception failed = null;
                try { Stop(); } catch (Pc410Exception ex) { failed = ex; }
                try {
                    if (ReadAutoTune() == true) SetAutoTune(false);
                } catch (Pc410Exception ex) {
                    failed ??= ex;
                }
                if (failed != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed).Throw();
            }
        }

        /// <summary>
        /// Sends Stop without making sure of it. When two controllers have to stop, each gets this first: they can share a
        /// serial port, where one that doesn't answer would hold up the other's Stop for as long as its retries take.
        /// </summary>
        public void StopOnce() {
            using var announced = Client.AnnounceStop();
            using var context = Pc410Client.StopContext();
            Client.TryWriteHexWord(Os, OsStop);
        }

        public void Hold() => Client.WriteHexWord(Os, OsHold);
        public void Resume() => Client.WriteHexWord(Os, OsRun);

        /// <summary>Holds the program only if it's running. Returns true when a hold was sent.</summary>
        public bool HoldIfRunning() {
            lock (Client.SyncRoot) {
                if (ReadState() != ProgramState.Running) return false;
                Hold();
                return true;
            }
        }

        /// <summary>
        /// Resumes the program only if it's on hold. Writing Run to an idle controller would start the selected pattern
        /// from the beginning, so a resume must never be sent blind. Returns true when a resume was sent.
        /// </summary>
        public bool ResumeIfHeld() {
            lock (Client.SyncRoot) {
                if (ReadState() != ProgramState.Hold) return false;
                Resume();
                return true;
            }
        }
    }
}
