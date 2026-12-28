// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using ReflowLink.Model;
using ReflowLink.Protocol;
using ReflowLink.UI.Controls;

namespace ReflowLink.UI {
    /// <summary>
    /// Turns a pattern as the controllers hold it into a profile: they don't store the waits, the name or (with a single
    /// PC410) the bed's part, which come from what ReflowLink last wrote to that pattern.
    /// </summary>
    internal static class PatternReading {
        // Kept with the stored profile itself, so it's gone once something else is known to be in the pattern.
        private static readonly ConditionalWeakTable<ReflowProfile, List<string>> Mismatches = new();

        /// <summary>
        /// Completes a pattern that was just read and remembers it as the contents of <paramref name="slot"/>. False when the
        /// pattern is empty.
        /// </summary>
        public static bool Store(AppState state, int slot, PairRead read) {
            var p = read.Profile;
            if (p.Steps.Count == 0) {
                state.SetSlotProfile(slot, null);
                return false;
            }
            var sync = state.Settings.SyncFor(slot);
            // A second PC410 holds the bed's steps itself. Otherwise they're kept here, and used as long as the pattern still
            // has the steps they were written with; also while bed heat is off, for when it's switched on again.
            bool bedRestored = !state.DualBed && sync?.ApplyTo(p, true) == true;
            if (!bedRestored) sync?.ApplyTo(p);
            // A pattern changed elsewhere (front panel, other software) isn't the profile it was, even with as many steps.
            var known = state.SlotProfiles[slot];
            if (ProfileMath.SameProgram(known, p, state.BedEnabled)) {
                p.Name = known.Name;
                p.Notes = known.Notes;
                if (!bedRestored && !state.BedEnabled) CopyBed(known.ForController(), p);
            }
            // A constant temperature pattern (8 equal steps with the longest holds) opens in constant temperature mode.
            p.MarkConstantIfItIs();
            state.SetSlotProfile(slot, p);
            if (read.Warnings.Count > 0) Mismatches.Add(state.SlotProfiles[slot], read.Warnings);
            return true;
        }

        private static void CopyBed(ReflowProfile from, ReflowProfile to) {
            for (int i = 0; i < to.Steps.Count; i++) {
                to.Steps[i].BedTarget = from.Steps[i].BedTarget;
                to.Steps[i].BedRampRate = from.Steps[i].BedRampRate;
            }
            to.BedHoldback = from.BedHoldback;
        }

        /// <summary>How the bed controller's copy of a pattern differed from the IR controller's when it was read; empty if it didn't.</summary>
        public static IReadOnlyList<string> Mismatch(AppState state, int slot) =>
            state.DualBed && state.SlotProfiles[slot] is ReflowProfile p && Mismatches.TryGetValue(p, out var list) ? list : [];

        /// <summary>
        /// Single PC410: no bed targets are saved for what the pattern holds now (it was changed elsewhere, or never written
        /// here), so the ones shown are only the IR targets.
        /// </summary>
        public static bool BedTargetsUnknown(AppState state, int slot) =>
            state.SingleBed && state.SlotProfiles[slot]?.ForController() is ReflowProfile p && p.Steps.All(s => s.BedTarget == s.Target)
            && state.Settings.SyncFor(slot)?.Matches(p) != true;

        /// <summary>
        /// Planned curves of what a pattern runs, from the preview's start temperature; Bed is null without a bed heater.
        /// </summary>
        /// <param name="slot">Pattern it's in; null for a profile that's still to be written.</param>
        public static (PlannedCurve Ir, PlannedCurve Bed) Curves(AppState state, ReflowProfile profile, int? slot = null) {
            var p = profile.ForController();
            double start = state.Settings.PreviewStartTemperature;
            if (!state.BedEnabled) return (ProfileMath.BuildPlannedCurve(p, start), null);
            // With a single PC410, the bed follows the IR in a pattern that was written before the bed had its own ramps.
            bool follows = slot is int s && state.SingleBed && state.Settings.SyncFor(s)?.HasBedProgram != true;
            return ProfileMath.BuildRunCurves(p, start, start, follows);
        }

        /// <summary>How long a run takes: until both heaters are done.</summary>
        public static double Seconds((PlannedCurve Ir, PlannedCurve Bed) curves) => Math.Max(curves.Ir.TotalSeconds, curves.Bed?.TotalSeconds ?? 0);
    }

    /// <summary>
    /// Overview of the ten controller patterns: what ReflowLink knows about each, reading them all at once, loading one
    /// into the editor, comparing one with the editor, or writing a profile file to one.
    /// </summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class PatternsDialog : DialogBase {
        private readonly AppState _state;
        private readonly Func<ReflowProfile> _editorProfile;
        private readonly PatternList _list;
        // Patterns read in this dialog that turned out to be empty (as opposed to not read yet).
        private readonly HashSet<int> _empty = [];
        private readonly ModernButton _readAll, _load, _compare, _writeFile;

        /// <summary>What the user chose to do once the dialog closes.</summary>
        public enum Choice { None, LoadIntoEditor, WriteFile }

        public Choice Result { get; private set; }
        public int Slot => _list.Selected;

        private PatternsDialog(AppState state, Func<ReflowProfile> editorProfile, int slot) : base("Controller patterns") {
            _state = state;
            _editorProfile = editorProfile;

            // Read all on the left, what to do with the selected pattern on the right.
            _readAll = new ModernButton("Read all", Glyph.Download) { Location = new Point(Theme.S(16), Theme.S(12)) };
            _readAll.Click += async (s, e) => await ReadAll();
            Footer.Controls.Add(_readAll);
            _writeFile = AddButton("Write a file…", ButtonKind.Secondary, () => Choose(Choice.WriteFile));
            _compare = AddButton("Compare with editor", ButtonKind.Secondary, Compare);
            _load = AddButton("Load into editor", ButtonKind.Primary, () => Choose(Choice.LoadIntoEditor));
            var close = AddButton("Close", ButtonKind.Secondary, Close);

            _list = new PatternList(state, _empty) { Selected = Math.Max(0, slot) };
            _list.SelectedChanged += UpdateButtons;
            _list.Activated += () => { if (_load.Enabled) Choose(Choice.LoadIntoEditor); };
            var hint = new ThemedLabel(state.DualBed
                    ? "Patterns are read from both controllers. Reading selects each pattern in turn; the selected pattern is put back afterwards."
                    : "Reading selects each pattern in turn on the controller; the selected pattern is put back afterwards.",
                Theme.Small, Theme.TextFaint) { AutoSize = false };

            // The window is as wide as its buttons need, with a gap between the left one and the others.
            int pad = Theme.S(20);
            int buttons = new[] { _writeFile, _compare, _load, close }.Sum(b => b.Width + b.Margin.Horizontal);
            int width = Math.Max(Theme.S(state.BedEnabled ? 800 : 740), Theme.S(16) + _readAll.Width + Theme.S(32) + buttons + Theme.S(16));
            int inner = width - pad * 2, listTop = Theme.S(10), hintTop = listTop + _list.FullHeight + Theme.S(12), hintHeight = hint.HeightFor(inner);
            ClientSize = new Size(width, hintTop + hintHeight + Theme.S(16) + FooterHeight);
            _list.SetBounds(Theme.S(10), listTop, width - Theme.S(20), _list.FullHeight);
            hint.SetBounds(pad, hintTop, inner, hintHeight);
            Controls.Add(_list);
            Controls.Add(hint);

            SetDefaults(_load, close, focus: false);
            ActiveControl = _list;

            var tip = Theme.CreateToolTip();
            tip.SetToolTip(_readAll, "Read patterns 0–9 from the controller" + (state.DualBed ? "s" : ""));
            tip.SetToolTip(_writeFile, "Open a profile file and write it to the selected pattern");
            state.BusyChanged += UpdateButtons;
            UpdateButtons();
        }

        protected override void OnFormClosed(FormClosedEventArgs e) {
            _state.BusyChanged -= UpdateButtons;
            base.OnFormClosed(e);
        }

        /// <summary>Shows the dialog. The caller acts on <see cref="Result"/> and <see cref="Slot"/> afterwards.</summary>
        public static (Choice Choice, int Slot) Show(IWin32Window owner, AppState state, Func<ReflowProfile> editorProfile, int slot) {
            using var d = new PatternsDialog(state, editorProfile, slot);
            d.ShowDialog(owner);
            return (d.Result, d.Slot);
        }

        private void UpdateButtons() {
            if (IsDisposed) return;
            bool busy = _state.Busy;
            bool connected = _state.Device.IsConnected && (!_state.DualBed || _state.Bed.IsConnected);
            var known = _state.SlotProfiles[_list.Selected];
            _readAll.Enabled = connected && !busy;
            _load.Enabled = known != null && !busy;
            _compare.Enabled = known != null && !busy;
            _writeFile.Enabled = connected && !busy;
            _list.Invalidate();
        }

        private void Choose(Choice c) {
            Result = c;
            Close();
        }

        private async Task ReadAll() {
            bool both = _state.DualBed;
            var (ok, read) = await _state.RunPairAsync(both ? "Reading all patterns from both controllers" : "Reading all patterns", (ir, bed, progress, ct) => {
                int original = ir.ReadPattern();
                int bedOriginal = bed?.ReadPattern() ?? -1;
                var results = new PairRead[10];
                try {
                    for (int slot = 0; slot <= 9; slot++) {
                        ct.ThrowIfCancellationRequested();
                        results[slot] = PatternPair.Read(ir, bed, slot, progress == null ? null : new SlotProgress(progress, slot), ct);
                    }
                } finally {
                    // Put back the pattern that was selected before.
                    try { ir.SelectPattern(original); } catch (Pc410Exception) { }
                    try { bed?.SelectPattern(bedOriginal); } catch (Pc410Exception) { }
                }
                return results;
            });
            if (!ok) return;
            for (int slot = 0; slot <= 9; slot++) {
                if (PatternReading.Store(_state, slot, read[slot])) _empty.Remove(slot);
                else _empty.Add(slot);
            }
            var slots = Enumerable.Range(0, 10).ToList();
            int differ = slots.Count(s => PatternReading.Mismatch(_state, s).Count > 0), unknown = slots.Count(s => PatternReading.BedTargetsUnknown(_state, s));
            string problem = differ > 0 ? $"; {differ} differ between the two controllers"
                : unknown > 0 ? $"; {unknown} without saved bed targets (their IR targets are shown for the bed)" : "";
            _state.SetStatus("Read all 10 patterns" + problem, problem.Length > 0 ? StatusKind.Warning : StatusKind.Success);
            UpdateButtons();
        }

        /// <summary>
        /// One pattern's progress as a part of all ten. Passed on right away, in order: a <see cref="Progress{T}"/> made on the
        /// reading thread would hand its reports to other threads, and the last of them could arrive after the end.
        /// </summary>
        private sealed class SlotProgress(IProgress<OperationProgress> inner, int slot) : IProgress<OperationProgress> {
            public void Report(OperationProgress p) {
                int total = Math.Max(1, p.Total);
                inner.Report(new OperationProgress(slot * total + p.Done, 10 * total, $"Pattern {slot}: {p.Text}"));
            }
        }

        private void Compare() {
            var stored = _state.SlotProfiles[_list.Selected]?.ForController();
            // What the editor would write: its steps, or the constant temperature pattern.
            var editor = _editorProfile()?.ForController();
            if (stored == null || editor == null) return;
            var diff = ProfileMath.Differences(editor, stored, _state.BedEnabled);
            DarkDialog.Show(this, $"Editor and pattern {_list.Selected}",
                diff.Count == 0 ? "The editor holds the same steps as this pattern." : string.Join("\n", diff.Take(16)) + (diff.Count > 16 ? $"\n… and {diff.Count - 16} more." : ""),
                diff.Count == 0 ? DialogTone.Info : DialogTone.Question, ["OK"]);
        }

        /// <summary>The ten patterns, one row each. Click or use the arrow keys to select; double-click to open one.</summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class PatternList : ClickableControl {
            private readonly AppState _state;
            private readonly HashSet<int> _empty;
            private int _selected, _hover = -1;

            public PatternList(AppState state, HashSet<int> empty) {
                SetStyle(ControlStyles.StandardDoubleClick, true);
                _state = state;
                _empty = empty;
            }

            public event Action SelectedChanged;
            /// <summary>A pattern was double-clicked.</summary>
            public event Action Activated;

            public int Selected {
                get => _selected;
                set {
                    int v = Math.Max(0, Math.Min(9, value));
                    if (v == _selected) return;
                    _selected = v;
                    Invalidate();
                    SelectedChanged?.Invoke();
                }
            }

            private static int RowHeight => Theme.S(34);
            private static int HeadHeight => Theme.S(30);
            public int FullHeight => HeadHeight + RowHeight * 10;

            /// <summary>The pattern at a height; -1 for the column titles.</summary>
            private static int RowAt(int y) => y >= HeadHeight && (y - HeadHeight) / RowHeight is <= 9 and var row ? row : -1;

            protected override void OnMouseDown(MouseEventArgs e) {
                base.OnMouseDown(e);
                if (e.Button == MouseButtons.Left && RowAt(e.Y) is >= 0 and var row) Selected = row;
            }

            protected override void OnMouseMove(MouseEventArgs e) {
                base.OnMouseMove(e);
                int row = RowAt(e.Y);
                if (row == _hover) return;
                _hover = row;
                Cursor = row >= 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e) { _hover = -1; base.OnMouseLeave(e); }

            protected override void OnMouseDoubleClick(MouseEventArgs e) {
                base.OnMouseDoubleClick(e);
                if (e.Button == MouseButtons.Left && RowAt(e.Y) >= 0) Activated?.Invoke();
            }

            protected override bool IsInputKey(Keys keyData) => keyData is Keys.Up or Keys.Down or Keys.Home or Keys.End || base.IsInputKey(keyData);

            protected override void OnKeyDown(KeyEventArgs e) {
                base.OnKeyDown(e);
                int? next = e.KeyCode switch {
                    Keys.Up => _selected - 1,
                    Keys.Down => _selected + 1,
                    Keys.Home => 0,
                    Keys.End => 9,
                    _ => null,
                };
                if (next is not int row) return;
                Selected = row;
                e.Handled = true;
            }

            protected override void OnPaint(PaintEventArgs e) {
                var g = e.Graphics;
                Theme.HighQuality(g);
                bool bed = _state.BedEnabled;
                int pad = Theme.S(10), gap = Theme.S(16);
                // The figures and the state take the room they need, and the profile's name the rest.
                int stateW = Theme.S(150), lengthW = Theme.S(70), peakW = Theme.S(bed ? 100 : 64), stepsW = Theme.S(64);
                int stateX = Width - pad - stateW, lengthX = stateX - gap - lengthW, peakX = lengthX - gap - peakW, stepsX = peakX - gap - stepsW;
                int nameX = pad + Theme.S(34), nameW = stepsX - gap - nameX;
                void Text(string text, Font font, int x, int y, int w, int h, Color color, bool right) =>
                    TextRenderer.DrawText(g, text, font, new Rectangle(x, y, w, h), color, right ? Theme.RightMiddle : Theme.LeftMiddle);
                void Figures(int y, int h, Font font, Color color, string steps, string peak, string length) {
                    Text(steps, font, stepsX, y, stepsW, h, color, true);
                    Text(peak, font, peakX, y, peakW, h, color, true);
                    Text(length, font, lengthX, y, lengthW, h, color, true);
                }
                Text("Profile", Theme.Small, nameX, 0, nameW, HeadHeight, Theme.TextFaint, false);
                Figures(0, HeadHeight, Theme.Small, Theme.TextFaint, "Steps", bed ? "Peak IR / bed" : "Peak", "Length");
                using (var pen = new Pen(Theme.Border)) g.DrawLine(pen, 0, HeadHeight - 1, Width, HeadHeight - 1);

                for (int slot = 0; slot <= 9; slot++) {
                    var r = new Rectangle(0, HeadHeight + slot * RowHeight, Width, RowHeight);
                    bool selected = slot == _selected;
                    if (selected || slot == _hover) {
                        var box = new RectangleF(0.5f, r.Top + 1.5f, Width - 1.5f, r.Height - 3);
                        using (var p = Theme.Rounded(box, Theme.Radius))
                        using (var b = new SolidBrush(selected ? Theme.Button : Theme.SurfaceRaised))
                            g.FillPath(b, p);
                        if (selected) {
                            PaintFocus(g, box, Theme.Radius);
                            using var accent = new SolidBrush(Theme.Accent);
                            g.FillRectangle(accent, 0, r.Top + Theme.S(8), Theme.S(3), r.Height - Theme.S(16));
                        }
                    }
                    Text(slot.ToString(CultureInfo.InvariantCulture), Theme.BodyBold, pad, r.Top, nameX - pad, r.Height, selected ? Theme.Text : Theme.TextDim, false);

                    var known = _state.SlotProfiles[slot];
                    if (known == null) {
                        Text(_empty.Contains(slot) ? "Empty" : "Not read yet", Theme.Body, nameX, r.Top, nameW, r.Height, Theme.TextFaint, false);
                    } else {
                        var curves = PatternReading.Curves(_state, known, slot);
                        string peak = curves.Bed == null ? $"{curves.Ir.PeakTemp:0} °C" : $"{curves.Ir.PeakTemp:0} / {curves.Bed.PeakTemp:0} °C";
                        bool named = !string.IsNullOrWhiteSpace(known.Name);
                        Text(named ? known.Name : "No name", Theme.Body, nameX, r.Top, nameW, r.Height, named ? Theme.Text : Theme.TextFaint, false);
                        Figures(r.Top, r.Height, Theme.Body, Theme.Text, known.ConstantTemperature ? "Constant" : known.Steps.Count.ToString(CultureInfo.InvariantCulture), peak,
                            known.ConstantTemperature ? "Until Stop" : ProfileMath.FormatDuration(PatternReading.Seconds(curves)));
                    }
                    var (state, color) = StateOf(slot);
                    Text(state, Theme.Small, stateX, r.Top, stateW, r.Height, color, false);
                }
            }

            private (string Text, Color Color) StateOf(int slot) =>
                _state.IsSlotBlocked(slot) ? ("Rejected, write it again", Theme.Red)
                : PatternReading.Mismatch(_state, slot).Count > 0 ? ("Bed pattern differs", Theme.Yellow)
                : PatternReading.BedTargetsUnknown(_state, slot) ? ("Bed targets not known", Theme.Yellow)
                : _state.Device.ActivePattern == slot ? ("Selected", Theme.Green)
                : ("", Theme.TextFaint);
        }
    }
}
