// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ReflowLink.Model;
using ReflowLink.Protocol;

namespace ReflowLink.Services {
    /// <summary>What the coordinator needs to know about one controller.</summary>
    public readonly struct SyncSide(ProgramState state, double? pv, double? sp, int? step, double? target = null) {
        public ProgramState State { get; } = state;
        public double? Pv { get; } = pv;
        public double? Sp { get; } = sp;
        /// <summary>Current program step (1-based); null when the controller doesn't report it.</summary>
        public int? Step { get; } = step;
        /// <summary>Target of the current step (°C); null when not known (a pattern saved before version 2.1).</summary>
        public double? Target { get; } = target;

        public bool Active => State is ProgramState.Running or ProgramState.Hold;

        /// <summary>The step's ramp is done: the setpoint has reached the step's target (its hold time would start now).</summary>
        public bool AtTarget => Sp is double sp && Target is double t && Math.Abs(sp - t) <= 0.15;

        /// <summary>The heater is at the step's set temperature: ramp done, and the temperature within the holdback band.</summary>
        public bool Reached(double holdback) => AtTarget && Pv is double pv && Math.Abs(pv - Target.Value) <= holdback;
    }

    /// <summary>
    /// Keeps the top IR and bed heat programs in step. The two PC410s can't talk to each other, so ReflowLink holds
    /// whichever one is ahead:
    /// <list type="bullet">
    /// <item>Wait for Bed on a step: when the IR reaches the step's set temperature (its ramp is done), it's held before
    /// its hold time until the bed is at its set temperature too (ramp done, temperature within the bed holdback). Then
    /// both do the hold time together.</item>
    /// <item>Wait for IR on a step: the same for the bed, waiting for the IR (within the IR holdback).</item>
    /// <item>With no hold time (or a missed reading), the waiting heater can reach the next step before it's held: it's
    /// then held there until the other one has started that step too. With a single PC410 the bed's program doesn't
    /// even get there: it waits at the end of the step (<see cref="BedMayStartHold"/>).</item>
    /// <item>Without either toggle on a step, the heaters run it independently.</item>
    /// </list>
    /// While held, a controller keeps regulating at its set temperature, so a heater that's above it gets no power.
    /// So a toggle goes on the step where the heaters drift apart (Wait for Bed where the bed has the longer ramp). A
    /// program held by the user is never resumed automatically.
    /// <para>With a single PC410 (<see cref="VirtualBed"/>) the bed's program is run by ReflowLink, and Wait for IR holds
    /// it there (<see cref="HoldVirtualBed"/>). For a pattern written before the bed had its own ramps, the bed follows the
    /// IR program and only Wait for Bed applies: the IR is held while the bed lags its setpoint.</para>
    /// </summary>
    public sealed class SyncCoordinator {
        private sealed class Side(DeviceService device) {
            public readonly DeviceService Device = device;
            /// <summary>The coordinator put this controller on hold (as opposed to the user).</summary>
            public bool AutoHeld;
            public bool Pending;
            /// <summary>When the current automatic wait began (real time); null while not waiting.</summary>
            public DateTime? HeldSince;
            /// <summary>When a wait was last released; a wait that comes back soon after counts as the same wait.</summary>
            public DateTime? ReleasedAt;
            /// <summary>Step the current wait is in: one in another step is a new one.</summary>
            public int? HeldStep;
            public bool TimeoutReported;

            // A resume was sent and no reading has shown it yet; readings since then that still said Hold.
            private bool _resuming;
            private int _stillHeld;
            private DateTime _lastReading;

            /// <summary>On hold for the other heater, or about to be held or resumed: not a hold of the user's.</summary>
            public bool HeldForOther => AutoHeld || Pending || _resuming;

            public void NoteResumed() {
                _resuming = true;
                _stillHeld = 0;
            }

            public void ForgetResume() => _resuming = false;

            /// <summary>Compares the latest reading with a resume that was sent (the first one can have begun before it).</summary>
            public void NoteReading() {
                var t = Device.Last;
                if (!_resuming || t == null || t.Time == _lastReading || NoState(t)) return;
                _lastReading = t.Time;
                if (t.State != ProgramState.Hold || ++_stillHeld > 1) _resuming = false;
            }

            /// <summary>Starts the wait time from scratch with the next wait.</summary>
            public void ForgetWaitTime() {
                HeldSince = ReleasedAt = null;
                HeldStep = null;
                TimeoutReported = false;
            }
        }

        private readonly Side _ir, _bed;
        private bool _wasPairRun, _wasBedRun, _bedLostReported, _irLostReported;
        private int _pairedEvidence;
        // Step in which both heaters have reached their set temperature: they're doing its hold time, nobody waits again.
        private int _syncedStep;
        // Since when the polls have been incomplete (cut short for a command, or a reading missing); null while complete.
        private DateTime? _incompleteSince;
        // Read from the command threads: a stop, a user hold or a lost link must cancel commands already queued.
        private volatile bool _userHold;
        // Why nothing is sent: stopped (until the next run), the Top IR's link lost (until it's back), or a connection being
        // closed (until the next one).
        private volatile bool _stopped, _irLost, _closing;
        private volatile int _generation;
        // Where the Top IR is on hold to wait for the bed (a program on hold keeps its step and setpoint), and where it was
        // when its link was lost.
        private (int? Step, double? Sp) _irHeldAt;
        private (int? Step, double? Sp)? _irLeftAt;
        // The user's hold has shown on a controller; when they all run again after that, it was resumed on the front panel.
        private bool _userHoldSeen;

        private bool Latched => _stopped || _irLost || _closing;

        public SyncCoordinator(DeviceService ir, DeviceService bed) {
            _ir = new Side(ir);
            _bed = new Side(bed);
            ir.TelemetryReceived += t => Evaluate();
            bed.TelemetryReceived += t => Evaluate();
            bed.StateChanged += (s, e) => OnLinkChanged(bed);
            ir.StateChanged += (s, e) => OnLinkChanged(ir);
        }

        /// <summary>Bed heat control is switched on in Settings.</summary>
        public bool Enabled { get; set; }

        /// <summary>Wait for Bed / Wait for IR choices of the running pattern; null when there are none.</summary>
        public PatternSync Sync { get; set; }

        /// <summary>
        /// Single PC410: the bed's temperature, setpoint and step come from here instead of a second controller (the bed's
        /// program run by ReflowLink). Null with a second PC410.
        /// </summary>
        public Func<VirtualBedState?> VirtualBed { get; set; }

        /// <summary>Single PC410: holds (true) or releases the bed's program run by ReflowLink, for Wait for IR.</summary>
        public Action<bool> HoldVirtualBed { get; set; }

        /// <summary>
        /// The user holds the program: leave both controllers alone until it's cleared, here or by resuming on the front
        /// panel. Setting it also cancels any hold or resume the coordinator has queued; clearing it means the user wants the
        /// program to go on, also after a Stop that failed (<see cref="Halt"/>).
        /// </summary>
        public bool UserHold {
            get => _userHold;
            set {
                _userHold = value;
                _userHoldSeen = value && (_ir.Device.Program == ProgramState.Hold || _bed.Device.Program == ProgramState.Hold);
                _generation++;
                if (!value) {
                    _stopped = false;
                } else {
                    _ir.AutoHeld = false;
                    _irLeftAt = null;
                    _ir.ForgetResume();
                    _bed.ForgetResume();
                    ReleaseVirtualBed();
                    // Time on the user's hold isn't time waited for the other heater.
                    _ir.ForgetWaitTime();
                    _bed.ForgetWaitTime();
                }
            }
        }

        /// <summary>The user's hold didn't get through to every controller: it's over once the readings show them all running.</summary>
        public void UserHoldRefused() => _userHoldSeen = true;

        public bool IrWaiting => _ir.AutoHeld;
        /// <summary>The IR is held, or about to be held or resumed, by the coordinator (not by the user).</summary>
        public bool IrHeldForBed => _ir.HeldForOther || _irLeftAt != null;
        public bool BedWaiting => _bed.AutoHeld;
        /// <summary>The same for the bed's controller.</summary>
        public bool BedHeldForIr => _bed.HeldForOther;

        /// <summary>The Top IR is on hold because somebody wanted that, here or on its front panel.</summary>
        public bool IrHeldByUser => _ir.Device.Program == ProgramState.Hold && !IrHeldForBed;
        /// <summary>The same for the bed's own controller.</summary>
        public bool BedHeldByUser => Enabled && VirtualBed == null && _bed.Device.Program == ProgramState.Hold && !BedHeldForIr;
        /// <summary>Somebody has put a program on hold; one that only waits for the other heater doesn't count.</summary>
        public bool HeldByUser => IrHeldByUser || BedHeldByUser;

        public string WaitingText => _ir.AutoHeld ? "IR waiting for bed" : _bed.AutoHeld ? "Bed waiting for IR" : "";

        /// <summary>Segments seem to count ramp and dwell separately (1..16), so a step is two segments.</summary>
        public bool PairedSegments { get; private set; }

        /// <summary>
        /// The controllers were seen counting ramp and dwell separately in an earlier run: assume it from the start of each
        /// run, rather than only once a segment above the number of steps has been seen.
        /// </summary>
        public bool PairedHint { get; set; }

        /// <summary>
        /// Raised when a run shows that the controllers count ramp and dwell as separate segments. Only for a run started
        /// from ReflowLink after its pattern was checked (<see cref="CheckedRun"/>), where the step count is certain.
        /// </summary>
        public event Action PairedDetected;

        /// <summary>The run was started from ReflowLink on a pattern it just read back; cleared by <see cref="Reset"/>.</summary>
        public bool CheckedRun { get; set; }

        /// <summary>
        /// Longest automatic wait, in minutes of process time, before <see cref="WaitTimeout"/> asks the user what to do;
        /// 0 = no limit.
        /// </summary>
        public double MaxWaitMinutes { get; set; } = 10;

        /// <summary>Raised once per wait when a controller has been held longer than <see cref="MaxWaitMinutes"/>.</summary>
        public event Action<string> WaitTimeout;

        /// <summary>The user chose to keep waiting after <see cref="WaitTimeout"/>: start the wait time again.</summary>
        public void KeepWaiting() {
            foreach (var side in new[] { _ir, _bed }) {
                if (side.HeldSince.HasValue) side.HeldSince = DateTime.Now;
                side.TimeoutReported = false;
            }
        }

        /// <summary>The controllers don't report their current step, so the per-step choices can't be applied.</summary>
        public bool StepUnknown { get; private set; }

        /// <summary>Raised on the UI thread when a controller is held or resumed by the coordinator.</summary>
        public event Action Changed;

        /// <summary>
        /// Raised once when the bed controller stops answering during a run with bed heat control. True: the Top IR's program
        /// was running too; false: only the bed's was left.
        /// </summary>
        public event Action<bool> BedLost;

        /// <summary>Raised once when the top IR controller stops answering during a run with bed heat control.</summary>
        public event Action IrLost;

        /// <summary>Raised when a hold or resume command failed.</summary>
        public event Action<string> CommandFailed;

        /// <summary>Forgets automatic holds and re-arms the coordinator (before a new run, or after the program ended).</summary>
        public void Reset() {
            _generation++;
            _ir.AutoHeld = false;
            ReleaseVirtualBed();
            PairedSegments = PairedHint;
            _pairedEvidence = 0;
            _syncedStep = 0;
            _incompleteSince = null;
            CheckedRun = false;
            _irLeftAt = null;
            _ir.ForgetWaitTime();
            _bed.ForgetWaitTime();
            ForgetSteps();
            _wasPairRun = _wasBedRun = false;
            _bedLostReported = _irLostReported = false;
            _stopped = _irLost = _closing = false;
            _userHold = _userHoldSeen = false;
            Changed?.Invoke();
        }

        private void ForgetSteps() {
            _lastIrStep = null;
            _lastIrStepAt = DateTime.Now; // the first reading of a run may take a moment
            _stepsBack = 0;
        }

        /// <summary>
        /// Called when a new run starts (also from the front panel). Clears a latch or user hold left from the previous
        /// run, unless the coordinator still holds a controller.
        /// </summary>
        public void RunStarted() {
            if (_ir.AutoHeld || _bed.AutoHeld) return;
            _stopped = _irLost = _closing = false;
            _irLeftAt = null;
            _userHold = _userHoldSeen = false;
            ForgetSteps();
            _bedLostReported = _irLostReported = false;
            PairedSegments = PairedHint;
            _pairedEvidence = 0;
            _syncedStep = 0;
        }

        /// <summary>
        /// Stops the coordinator from sending anything until the next run (used when the program is being stopped, also if
        /// that fails: nothing is resumed by itself then).
        /// </summary>
        public void Halt() {
            _stopped = true;
            _irLeftAt = null;
            ForgetHolds();
        }

        private void ForgetHolds() {
            _generation++;
            _ir.AutoHeld = false;
            ReleaseVirtualBed();
            Changed?.Invoke();
        }

        /// <summary>Controllers on hold (or about to be) only to wait for the other heater. Not while the user holds them.</summary>
        private List<Side> Held() =>
            _userHold ? [] : [.. new[] { _ir, _bed }.Where(s => (s.AutoHeld || s.Pending) && (s == _ir || VirtualBed == null))];

        /// <summary>A controller is on hold to wait for the other one: nobody would resume it once its connection is closed.</summary>
        public bool HoldsAnything => Held().Count > 0;

        /// <summary>The Top IR was on hold, waiting for the bed, when its link was lost: it stays there until the link is back.</summary>
        public bool IrLeftOnHold => _irLost && _irLeftAt != null;

        /// <summary>
        /// The Top IR's program is on hold and stays there when its connection is closed: somebody has put one of the two on
        /// hold, and the one that waits for it doesn't go on alone.
        /// </summary>
        public bool IrStaysOnHold => HeldByUser && _ir.Device.Program == ProgramState.Hold;
        /// <summary>The same for the bed's own controller.</summary>
        public bool BedStaysOnHold => HeldByUser && VirtualBed == null && _bed.Device.Program == ProgramState.Hold;

        /// <summary>
        /// Resumes whatever is only on hold to wait for the other heater. Used before a connection is closed while the programs
        /// carry on: the controllers would stay on hold for ever. Nothing is held again until the next connection or run.
        /// </summary>
        /// <returns>False when a controller didn't confirm it.</returns>
        public async Task<bool> LetGoAsync() {
            var held = Held();
            _closing = true;
            ForgetHolds();
            bool ok = true;
            foreach (var side in held) {
                try {
                    await side.Device.RunAsync(d => d.ResumeIfHeld());
                } catch (Exception ex) {
                    ok = false;
                    CommandFailed?.Invoke("Couldn't resume " + NameOf(side) + ": " + DeviceService.Describe(ex.GetBaseException()));
                }
            }
            return ok;
        }

        private string NameOf(Side side) => side == _ir ? "the IR program" : "the bed program";

        /// <summary>
        /// Maps a reported segment to a program step. Some controllers count ramp and dwell as separate segments
        /// (1..16); that's assumed once a segment above the number of steps has been seen.
        /// </summary>
        public static int? StepOf(int? segment, int steps, bool pairedSegments) {
            if (segment is not int s || s <= 0) return null;
            return pairedSegments || (steps > 0 && s > steps) ? (s + 1) / 2 : s;
        }

        /// <summary>
        /// Decides which controller should be held. Pure function, so it can be tested.
        /// </summary>
        /// <param name="syncedStep">Step in which both have already reached their set temperature (0: none).</param>
        public static (bool HoldIr, bool HoldBed) Decide(PatternSync sync, SyncSide ir, SyncSide bed, int syncedStep = 0) {
            if (sync == null || !sync.Any || !ir.Active || !bed.Active) return (false, false);
            if (ir.Step is not int irStep || bed.Step is not int bedStep) return (false, false);
            // At its set temperature, before the hold time: it waits until the other one is at its set temperature in this step
            // too (or already past it). The other one can still be in an earlier step.
            bool holdIr = irStep != syncedStep && sync.WaitForBed(irStep) && ir.AtTarget && !Beyond(bed, bedStep, irStep, sync.BedHoldback);
            bool holdBed = bedStep != syncedStep && sync.WaitForIr(bedStep) && bed.AtTarget && !Beyond(ir, irStep, bedStep, sync.IrHoldback);
            // Already past a step in which it should have waited (no hold time, or a missed reading): held where it is until the
            // other has got past that step as well.
            for (int s = bedStep; s < irStep; s++) holdIr |= sync.WaitForBed(s);
            for (int s = irStep; s < bedStep; s++) holdBed |= sync.WaitForIr(s);
            return (holdIr, holdBed);

            static bool Beyond(SyncSide side, int at, int step, double holdback) => at > step || (at == step && side.Reached(holdback));
        }

        /// <summary>
        /// Single PC410: whether the bed's program may do the hold time of <paramref name="step"/> and go on to the next step.
        /// With Wait for IR on the step, not before the IR is at its set temperature in that step (or past it); so the bed
        /// waits exactly at the start of the hold time, or at the end of a step without one.
        /// </summary>
        public bool BedMayStartHold(int step) {
            var sync = Sync;
            if (!Enabled || _userHold || Latched || sync == null || !sync.WaitForIr(step) || step == _syncedStep) return true;
            var ir = _ir.Device.Last;
            if (ir == null || (ir.State == ProgramState.Idle && !ir.OldState)) return true; // nothing to wait for
            if (NoState(ir)) return false; // the next reading decides
            int? irStep = StepOf(ir.Segment, sync.Steps, PairedSegments);
            if (irStep < _lastIrStep) irStep = _lastIrStep; // back to the start at the end of the program (see Evaluate)
            if (irStep.HasValue) {
                NoteStep(irStep.Value);
            } else if ((DateTime.Now - _lastIrStepAt).TotalSeconds <= IncompleteSeconds) {
                // A missed SE reading: the IR is still in the step it last reported. (Nothing reported yet: wait for it.)
                if (_lastIrStep == null) return false;
                irStep = _lastIrStep;
            }
            if (irStep is not int s) return true; // steps not reported: the per-step choices can't be applied
            if (s != step) return s > step;
            double? target = sync.HasTargets ? sync.IrTargets[step - 1] : null;
            return target == null || new SyncSide(ir.State, ir.Pv, ir.Sp, s, target).Reached(sync.IrHoldback);
        }

        private int? _lastIrStep;
        private DateTime _lastIrStepAt = DateTime.MinValue;
        private int _stepsBack;

        private void NoteStep(int step) {
            _lastIrStep = step;
            _lastIrStepAt = DateTime.Now;
        }

        /// <summary>How long incomplete polls are waited out before deciding on them anyway (s).</summary>
        private const double IncompleteSeconds = 5;

        private static bool NoState(Telemetry t) => t.State == ProgramState.Unknown || t.OldState;

        private static bool Incomplete(Telemetry t) =>
            t.Partial || t.Sp == null || t.Pv == null || (t.State is ProgramState.Running or ProgramState.Hold && t.Segment == null);

        /// <summary>Target of <paramref name="step"/> from a list saved with the pattern; null when unknown.</summary>
        private static double? TargetOf(IReadOnlyList<double> targets, int? step) =>
            step is int s && s >= 1 && s <= targets.Count ? targets[s - 1] : null;

        /// <summary>How long a wait may take: asked about after <see cref="MaxWaitMinutes"/>.</summary>
        private void CheckWaits(int? irStep = null, int? bedStep = null) {
            CheckWaitTime(_ir, "The Top IR program has been waiting for the bed", _ir.Device.TimeScale, irStep);
            CheckWaitTime(_bed, "The bed program has been waiting for the Top IR", (VirtualBed != null ? _ir : _bed).Device.TimeScale, bedStep);
        }

        private void Evaluate() {
            var ir = _ir.Device.Last;
            var virtualBed = VirtualBed;
            bool single = virtualBed != null;
            var bed = single ? null : _bed.Device.Last;
            _ir.NoteReading();
            _bed.NoteReading();
            // Also while nothing may be sent, and without the IR: whether losing the bed is worth an alarm.
            if (bed != null && !NoState(bed)) _wasBedRun = bed.State is ProgramState.Running or ProgramState.Hold;
            // The bed can still be waiting for a Top IR that doesn't answer (see OnLinkChanged), until somebody resumes or stops it.
            if (_irLost && _bed.AutoHeld && bed != null && !NoState(bed) && bed.State != ProgramState.Hold) {
                _bed.AutoHeld = false;
                Changed?.Invoke();
            }
            if (Latched) return;
            if (_irLeftAt is not null && ir != null && _ir.Device.State == LinkStatus.Connected && !NoState(ir) && (ir.Sp.HasValue || !ir.Partial)) TakeBackHold(ir);
            var virt = single ? virtualBed() : null;
            bool linked = Enabled && _ir.Device.State == LinkStatus.Connected && ir != null
                && (single ? virt.HasValue : _bed.Device.State == LinkStatus.Connected && bed != null);
            // A poll whose program state couldn't be read (or that shows the one from before) says nothing: decide on the next
            // one. (Acting on it would forget a hold the coordinator made, and the held controller would never be resumed.)
            if (linked && (NoState(ir) || (!single && NoState(bed)))) {
                CheckWaits();
                return;
            }
            if (linked) {
                bool irRuns = ir.State is ProgramState.Running or ProgramState.Hold;
                _wasPairRun = irRuns && (single || _wasBedRun);
                if (_userHold) {
                    if (ir.State == ProgramState.Hold || (!single && bed.State == ProgramState.Hold)) {
                        _userHoldSeen = true;
                    } else if (_userHoldSeen && irRuns) {
                        // Resumed on the front panel: from here on the waits apply again.
                        _userHold = _userHoldSeen = false;
                        Changed?.Invoke();
                    }
                }
            }
            if (!linked || _userHold || Sync == null) {
                StepUnknown = false;
                // Bed heat switched off, a controller disconnected on purpose, or no waits: let anything we held carry on.
                // (A controller that stopped answering latches the coordinator instead, see OnLinkChanged.)
                if (!_userHold) ReleaseAll();
                return;
            }

            // A poll cut short for a command (its program state and setpoint may then be up to 3 s old) or with a reading
            // missing says too little: acting on it could resume a waiting heater. Decide on the next complete one; only
            // after a few seconds without one, decide on what there is.
            if (Incomplete(ir) || (!single && Incomplete(bed))) {
                _incompleteSince ??= DateTime.Now;
                if ((DateTime.Now - _incompleteSince.Value).TotalSeconds < IncompleteSeconds) {
                    CheckWaits();
                    return;
                }
            } else {
                _incompleteSince = null;
            }

            int steps = Sync.Steps;
            // A segment above the step count (up to twice as many) in a few readings means ramp and dwell are counted
            // separately; one bad reading isn't enough.
            static bool Above(int? segment, int n) => segment > n && segment <= 2 * n;
            if (!PairedSegments && (Above(ir.Segment, steps) || (!single && Above(bed.Segment, steps))) && ++_pairedEvidence >= 3) {
                PairedSegments = true;
                if (!PairedHint && CheckedRun) PairedDetected?.Invoke();
            }
            var irTargets = Sync.HasTargets ? Sync.IrTargets : [];
            var bedTargets = Sync.HasTargets ? Sync.BedTargets : [];
            int? irStep = StepOf(ir.Segment, steps, PairedSegments);
            if (irStep is int now) {
                // SE goes back to 0 a moment before the program state shows the end; that isn't step 1 all over again.
                if (now < _lastIrStep && ++_stepsBack < 2) return;
                _stepsBack = 0;
                NoteStep(now);
            }
            var irSide = new SyncSide(ir.State, ir.Pv, ir.Sp, irStep, TargetOf(irTargets, irStep));
            // A single PC410's bed "runs" exactly when the IR program does; in its own step, or in the IR's when it follows it.
            int? bedStep = single ? virt.Value.Step ?? irStep : StepOf(bed.Segment, steps, PairedSegments);
            var bedSide = single
                ? new SyncSide(ir.State, virt.Value.Pv, virt.Value.Sp, bedStep, TargetOf(bedTargets, bedStep))
                : new SyncSide(bed.State, bed.Pv, bed.Sp, bedStep, TargetOf(bedTargets, bedStep));
            StepUnknown = Sync.Any && irSide.Active && bedSide.Active && (irSide.Step == null || bedSide.Step == null);
            // Both at their set temperature in the same step: they do its hold time together, without waiting again.
            if (irStep is int both && both == bedStep && irSide.Reached(Sync.IrHoldback) && bedSide.Reached(Sync.BedHoldback))
                _syncedStep = both;

            var (holdIr, holdBed) = Decide(Sync, irSide, bedSide, _syncedStep);
            if (holdIr) _irHeldAt = (ir.Segment, ir.Sp);
            Apply(_ir, holdIr, ir.State);
            if (!single) Apply(_bed, holdBed, bed.State);
            else if (virt.Value.Step.HasValue) ApplyVirtual(holdBed);
            CheckWaits(irStep, bedStep);
        }

        /// <summary>Single PC410: holds or releases the bed's program run by ReflowLink (it has no controller to send it to).</summary>
        private void ApplyVirtual(bool hold) {
            if (hold == _bed.AutoHeld || _userHold || Latched) return;
            _bed.AutoHeld = hold;
            HoldVirtualBed?.Invoke(hold);
            Changed?.Invoke();
        }

        /// <summary>Forgets a hold of the bed (and releases the bed's program run by ReflowLink).</summary>
        private void ReleaseVirtualBed() {
            _bed.AutoHeld = false;
            if (VirtualBed != null) HoldVirtualBed?.Invoke(false);
        }

        /// <summary>Asks the user once per wait when a hold lasts longer than <see cref="MaxWaitMinutes"/>.</summary>
        private void CheckWaitTime(Side side, string what, double timeScale, int? step) {
            double scale = Math.Max(1, timeScale);
            if (!side.AutoHeld) {
                // Released: a wait that comes back within a minute is the same wait (a heater hovering at the holdback edge).
                if (side.HeldSince == null) return;
                side.ReleasedAt ??= DateTime.Now;
                if ((DateTime.Now - side.ReleasedAt.Value).TotalSeconds * scale > 60) side.ForgetWaitTime();
                return;
            }
            if (step.HasValue && side.HeldStep.HasValue && step != side.HeldStep) side.ForgetWaitTime(); // a wait of its own
            side.HeldStep = step ?? side.HeldStep;
            side.ReleasedAt = null;
            side.HeldSince ??= DateTime.Now;
            if (MaxWaitMinutes <= 0 || side.TimeoutReported) return;
            double minutes = (DateTime.Now - side.HeldSince.Value).TotalMinutes * scale;
            if (minutes < MaxWaitMinutes) return;
            side.TimeoutReported = true;
            WaitTimeout?.Invoke($"{what} for {minutes:0} minute{(minutes < 1.5 ? "" : "s")}.");
        }

        private void ReleaseAll() {
            if (_ir.AutoHeld) Apply(_ir, false, _ir.Device.Last?.State ?? ProgramState.Unknown);
            if (_bed.AutoHeld && VirtualBed != null) {
                ReleaseVirtualBed();
                Changed?.Invoke();
            } else if (_bed.AutoHeld) {
                Apply(_bed, false, _bed.Device.Last?.State ?? ProgramState.Unknown);
            }
        }

        private async void Apply(Side side, bool hold, ProgramState state) {
            if (side.Pending || Latched || _userHold) return;
            // Hold again if someone else resumed a controller the coordinator was holding.
            bool start = hold && state == ProgramState.Running;
            bool resume = !hold && side.AutoHeld;
            if (!start && !resume) return;
            // A resume is always checked with the controller itself (ResumeIfHeld reads its state first): the reading
            // passed in here can be from a poll that started before the hold went out. Trusting its "Running" forgot a
            // hold that had landed, and the controller was never resumed (both heaters entering step 5 together, the IR
            // held for the bed's stale step 4, SAC305 2026-12-02).
            if (side.Device.State != LinkStatus.Connected) {
                // Can't be resumed from here any more; stop showing it as waiting.
                if (resume) {
                    side.AutoHeld = false;
                    Changed?.Invoke();
                }
                return;
            }
            int generation = _generation;
            side.Pending = true;
            try {
                // Re-check inside the controller's lock: a Stop, a user hold or a lost link may have happened since this
                // decision, and Run sent to an idle controller would restart its pattern.
                bool sent = await side.Device.RunAsync(d => {
                    if (generation != _generation || Latched || _userHold) return false;
                    return start ? d.HoldIfRunning() : d.ResumeIfHeld();
                });
                if (generation == _generation) {
                    if (start) side.AutoHeld = sent || side.AutoHeld;
                    else side.AutoHeld = false;
                    if (!start && sent) side.NoteResumed();
                }
                side.Device.PollNow();
            } catch (Exception ex) {
                // A hold whose reply was lost may still have reached the controller. Count it as ours: if the controller
                // is in fact still running, the next decision sees that and forgets it; left uncounted, a hold that did
                // land is never resumed and both programs wait on each other for ever.
                if (start && generation == _generation) side.AutoHeld = true;
                // Giving way to a Stop, or to switching the bed off, isn't a failure: the next reading decides again.
                if (ex is not OperationCanceledException) CommandFailed?.Invoke((start ? "Couldn't hold " : "Couldn't resume ") + NameOf(side) + ": " + ex.Message);
            } finally {
                side.Pending = false;
                Changed?.Invoke();
            }
        }

        private void OnLinkChanged(DeviceService device) {
            bool isBed = device == _bed.Device;
            var side = isBed ? _bed : _ir;
            var st = device.State;
            if (st == LinkStatus.Connected) {
                _closing = false;
                if (isBed) {
                    _bedLostReported = false;
                } else {
                    _irLostReported = false;
                    if (_irLost) {
                        _irLost = false; // the same connection is back: the next reading goes on where it was cut off
                        Changed?.Invoke();
                    }
                }
                return;
            }
            if (st == LinkStatus.Disconnected) {
                // What it was doing says nothing about the next connection: by then somebody may have stopped it, or started
                // and held another program, and that one must not be resumed.
                side.AutoHeld = false;
                side.ForgetWaitTime();
                if (isBed) _wasBedRun = false;
                _wasPairRun = false;
                if (!isBed) {
                    _irLost = CheckedRun = false;
                    _irLeftAt = null;
                    if (VirtualBed != null) ReleaseVirtualBed();
                }
                Changed?.Invoke();
                return;
            }
            if (st != LinkStatus.NoResponse || !Enabled) return;
            if (isBed && !_bedLostReported && (_wasPairRun || _wasBedRun)) {
                _bedLostReported = true;
                bool irRuns = _wasPairRun;
                Halt(); // never resume anything after this; the IR gets stopped by the handler
                BedLost?.Invoke(irRuns);
            } else if (!isBed && _wasPairRun && !_irLostReported) {
                _irLostReported = true;
                bool bedHeld = _bed.AutoHeld && VirtualBed == null, irHeldByUser = IrHeldByUser;
                _irLeftAt = !_userHold && (_ir.AutoHeld || _ir.Pending) ? _irHeldAt : null; // a hold on its way may have landed
                _irLost = true;
                ForgetHolds();
                // The IR keeps running on its own; let the bed carry on too rather than leaving it held. If somebody has put the
                // IR on hold, it stays there, and the bed goes on waiting for it.
                if (bedHeld && irHeldByUser) _bed.AutoHeld = true;
                else if (bedHeld && _bed.Device.State == LinkStatus.Connected) ResumeBed();
                IrLost?.Invoke();
            }
        }

        /// <summary>
        /// The first reading after a dropout: if the IR is still on hold where ReflowLink had put it, it goes on waiting (or
        /// gets resumed). Anywhere else in the program, somebody else has held it since.
        /// </summary>
        private void TakeBackHold(Telemetry ir) {
            var (step, sp) = _irLeftAt.Value;
            _irLeftAt = null;
            bool same = (step == null || ir.Segment == null || ir.Segment == step) && (sp == null || ir.Sp == null || Math.Abs(ir.Sp.Value - sp.Value) < 0.3);
            _ir.AutoHeld = ir.State == ProgramState.Hold && same;
            Changed?.Invoke();
        }

        /// <summary>Lets the bed's program carry on without the IR.</summary>
        private async void ResumeBed() {
            int generation = _generation;
            _bed.Pending = true; // still on hold for the IR until then, not for the user
            try {
                if (await _bed.Device.RunAsync(d => generation == _generation && !_userHold && d.ResumeIfHeld())) _bed.NoteResumed();
            } catch (Exception ex) {
                CommandFailed?.Invoke("Couldn't resume the bed program: " + DeviceService.Describe(ex.GetBaseException()));
            } finally {
                _bed.Pending = false;
            }
        }
    }
}
