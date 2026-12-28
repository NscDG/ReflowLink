// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using ReflowLink.Model;

namespace ReflowLink.Protocol {
    /// <summary>A pattern read from both controllers.</summary>
    public sealed class PairRead {
        public ReflowProfile Profile;
        /// <summary>Differences between the two controllers' patterns (step count, holds; each heater has its own ramps).</summary>
        public List<string> Warnings = [];
    }

    /// <summary>
    /// Operations on one pattern number in both the top IR and the bed heat controller. The bed controller runs the same
    /// steps and holds with its own ramps, targets and holdback. When <c>bed</c> is null, only the IR controller is used.
    /// </summary>
    public static class PatternPair {
        private const string IrName = "Top IR", BedName = "Bed Heat";
        public const string IrPrefix = IrName + ": ", BedPrefix = BedName + ": ";

        /// <summary>Runs a step on one of two controllers; an error says which one it's about.</summary>
        private static T Named<T>(string name, Func<T> step) {
            try {
                return step();
            } catch (Pc410Exception ex) when (ex is not (ProfileRejectedException or NamedControllerException)) {
                throw new NamedControllerException(name, ex);
            }
        }

        private static void Named(string name, Action step) => Named(name, () => { step(); return true; });

        /// <summary>
        /// Writes a profile to pattern <paramref name="slot"/> of both controllers. Both controllers' setpoint limits are
        /// checked before anything is written. If the bed controller refuses part of its profile after the IR pattern
        /// was written, the pair no longer matches, so the pattern counts as changed and gets blocked.
        /// </summary>
        /// <param name="mode">How the IR controller's unused steps are cleared.</param>
        /// <param name="verify">Whether the IR pattern is read back and compared.</param>
        /// <param name="bedMode">How the bed controller's unused steps are cleared (default: same as the IR).</param>
        /// <param name="bedVerify">Whether the bed pattern is read back and compared (default: same as the IR).</param>
        public static UploadResult Write(Pc410Device ir, Pc410Device bed, ReflowProfile profile, int slot, UnusedStepMode mode, bool verify,
            IProgress<OperationProgress> progress, CancellationToken ct, UnusedStepMode? bedMode = null, bool? bedVerify = null) {
            if (bed == null) return ir.UploadProfile(profile, slot, mode, verify, progress, ct);

            // Both must be idle before anything is written, so a busy bed can't leave the pair half-written.
            Named(IrName, () => ir.EnsureIdle("write a profile to the Top IR controller"));
            Named(BedName, () => bed.EnsureIdle("write a profile to the Bed Heat controller"));
            var bedProfile = profile.ForBed();
            var irLimits = Named(IrName, ir.ReadSetpointLimits);
            var bedLimits = Named(BedName, bed.ReadSetpointLimits);
            var issues = Pc410Device.CheckTargets(profile, irLimits).Select(i => IrPrefix + i)
                .Concat(Pc410Device.CheckTargets(bedProfile, bedLimits).Select(i => BedPrefix + i)).ToList();
            if (issues.Count > 0) throw new ProfileRejectedException(slot, issues, false, false);

            UploadResult irResult;
            try {
                irResult = Named(IrName, () => ir.UploadProfile(profile, slot, mode, verify, Half(progress, 0, IrName), ct));
            } catch (ProfileRejectedException ex) {
                throw new ProfileRejectedException(slot, [.. ex.Issues.Select(i => IrPrefix + i)], ex.PatternChanged, ex.PatternCleared, ex.Interrupted);
            }
            try {
                var bedResult = bed.UploadProfile(bedProfile, slot, bedMode ?? mode, bedVerify ?? verify, Half(progress, 1, BedName), ct);
                var result = new UploadResult();
                result.Warnings.AddRange(irResult.Warnings.Select(w => IrPrefix + w));
                result.Warnings.AddRange(bedResult.Warnings.Select(w => BedPrefix + w));
                return result;
            } catch (Exception ex) {
                // The IR pattern already holds the new profile: the pair is inconsistent either way, whatever the bed has now.
                var bedFailure = ex as ProfileRejectedException;
                List<string> why = bedFailure != null ? [.. bedFailure.Issues.Select(i => BedPrefix + i)]
                    : [BedPrefix + (ex is OperationCanceledException ? "writing was cancelled." : "writing failed: " + ex.Message)];
                string bedNow = bedFailure?.PatternCleared == true ? $"Pattern {slot} of the Bed Heat controller was cleared"
                    : bedFailure?.PatternChanged == false || ex is OperationCanceledException ? $"The Bed Heat controller still has its old pattern {slot}"
                    : $"The Bed Heat controller may have part of the profile in pattern {slot}";
                throw new ProfileRejectedException(slot, why, true, bedFailure?.PatternCleared == true, bedFailure?.Interrupted ?? true,
                    $"{bedNow}, but the Top IR controller already has the new profile. ReflowLink won't start this pattern until a profile has been "
                    + "written to both; don't start it on the front panels either.");
            }
        }

        /// <summary>Reads pattern <paramref name="slot"/> from both controllers and combines them.</summary>
        public static PairRead Read(Pc410Device ir, Pc410Device bed, int slot, IProgress<OperationProgress> progress, CancellationToken ct) {
            var read = new PairRead();
            if (bed == null) {
                read.Profile = ir.DownloadProfile(slot, progress, ct);
                return read;
            }
            var irProfile = Named(IrName, () => ir.DownloadProfile(slot, Half(progress, 0, IrName), ct));
            var bedProfile = Named(BedName, () => bed.DownloadProfile(slot, Half(progress, 1, BedName), ct));
            read.Profile = ReflowProfile.Combine(irProfile, bedProfile, read.Warnings);
            return read;
        }

        /// <summary>
        /// Reads both patterns back and checks them against each controller's limits before a start. Patterns that don't
        /// have the same number of steps and the same holds are refused, because the two heaters would drift apart.
        /// </summary>
        public static ReflowProfile Check(Pc410Device ir, Pc410Device bed, int slot, double irLimit, double bedLimit,
            IProgress<OperationProgress> progress, CancellationToken ct) {
            if (bed == null) return ir.CheckPattern(slot, irLimit, progress, ct);
            ReflowProfile irProfile, bedProfile;
            try {
                irProfile = Named(IrName, () => ir.CheckPattern(slot, irLimit, Half(progress, 0, IrName), ct));
            } catch (ProfileRejectedException ex) {
                throw new ProfileRejectedException(slot, [.. ex.Issues.Select(i => IrPrefix + i)], false, false);
            }
            try {
                bedProfile = Named(BedName, () => bed.CheckPattern(slot, bedLimit, Half(progress, 1, BedName), ct));
            } catch (ProfileRejectedException ex) {
                throw new ProfileRejectedException(slot, [.. ex.Issues.Select(i => BedPrefix + i)], false, false);
            }
            var mismatch = new List<string>();
            var combined = ReflowProfile.Combine(irProfile, bedProfile, mismatch);
            if (mismatch.Count > 0) {
                mismatch.Add("Write the profile to this pattern again with bed heat control on.");
                throw new ProfileRejectedException(slot, mismatch, false, false);
            }
            return combined;
        }

        /// <summary>
        /// Starts pattern <paramref name="slot"/> on both (or on the IR alone). Everything that can go wrong before a heater
        /// runs is checked on both first. If one of them then doesn't confirm the start, whatever may be running is stopped.
        /// </summary>
        public static void Start(Pc410Device ir, Pc410Device bed, int slot) {
            if (bed == null) {
                ir.PrepareStart(slot);
            } else {
                Named(IrName, () => ir.PrepareStart(slot));
                Named(BedName, () => bed.PrepareStart(slot));
            }
            foreach (var (device, name) in new[] { (ir, IrName), (bed, BedName) }) {
                if (device == null) continue;
                try {
                    device.Run();
                } catch (Pc410Exception ex) {
                    // The start may have reached the controller even though its reply was lost.
                    throw new Pc410Exception($"The {(bed == null ? "" : name + " ")}controller didn't confirm the start ({ex.Message}). {StopAfterFailedStart(ir, bed)}");
                }
            }
        }

        /// <summary>Stops whatever may have started, then says what may still be running.</summary>
        private static string StopAfterFailedStart(Pc410Device ir, Pc410Device bed) {
            var still = new List<string>();
            // Both at once before making sure of it: waiting for one that doesn't answer would keep the other one heating.
            if (bed != null) {
                ir.StopOnce();
                bed.StopOnce();
            }
            foreach (var (device, name) in new[] { (ir, IrName), (bed, BedName) }) {
                if (device == null) continue;
                try { device.Stop(); } catch (Pc410Exception) { still.Add(name); }
            }
            if (still.Count == 0) return bed == null ? "It was stopped again." : "Both controllers were stopped again.";
            return bed == null ? "It couldn't be stopped again either: check the station's front panel."
                : $"Couldn't confirm that every program stopped: {string.Join(", ", still)}. Check the station's front panels.";
        }

        public static void Stop(Pc410Device ir, Pc410Device bed) => Both(ir, bed, d => d.Stop(), "stop");

        /// <summary>Holds whichever controllers are running (an idle one is left alone).</summary>
        public static void Hold(Pc410Device ir, Pc410Device bed) => Both(ir, bed, d => d.HoldIfRunning(), "hold");

        /// <summary>Resumes whichever controllers are on hold. Never sends Run to an idle controller, which would restart it.</summary>
        public static void Resume(Pc410Device ir, Pc410Device bed) => Both(ir, bed, d => d.ResumeIfHeld(), "resume");

        /// <summary>Sends a command to both controllers; both get it even if the first one fails.</summary>
        private static void Both(Pc410Device ir, Pc410Device bed, Action<Pc410Device> command, string verb) {
            if (bed == null) {
                command(ir);
                return;
            }
            var errors = new List<string>();
            foreach (var (device, name) in new[] { (ir, IrName), (bed, BedName) }) {
                try { command(device); } catch (Pc410Exception ex) { errors.Add($"{name}: {ex.Message}"); }
            }
            if (errors.Count > 0) throw new Pc410Exception($"Couldn't {verb} every controller. " + string.Join(" ", errors));
        }

        /// <summary>Maps the progress of one controller's operation onto half of the overall progress.</summary>
        private static IProgress<OperationProgress> Half(IProgress<OperationProgress> progress, int half, string name) =>
            progress == null ? null : new HalfProgress(progress, half, name);

        private sealed class HalfProgress(IProgress<OperationProgress> inner, int half, string name) : IProgress<OperationProgress> {
            public void Report(OperationProgress p) {
                int total = Math.Max(1, p.Total);
                inner.Report(new OperationProgress(half * total + p.Done, total * 2, string.IsNullOrEmpty(p.Text) ? p.Text : $"{name}: {p.Text}"));
            }
        }
    }

    /// <summary>An error of one of the two controllers, with its name.</summary>
    public sealed class NamedControllerException(string name, Pc410Exception inner) : Pc410Exception($"{name}: {inner.Message}", inner) {
        public string ControllerName { get; } = name;
    }
}
