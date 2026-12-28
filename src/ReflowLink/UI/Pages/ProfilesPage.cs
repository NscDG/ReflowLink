// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using ReflowLink.Model;
using ReflowLink.Protocol;
using ReflowLink.UI.Controls;

namespace ReflowLink.UI.Pages {
    /// <summary>
    /// Profiles: the editor (steps, or one constant temperature), its files, a preview of what the profile does, and reading
    /// and writing the controller's patterns.
    /// </summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class ProfilesPage : PageBase {
        private readonly List<StepRow> _rows = [];
        private readonly ModernTextBox _name;
        private readonly ModernDropDown _slot;
        private readonly ModernButton _read, _write, _new, _readHoldback, _writeHoldback, _readBedHoldback, _writeBedHoldback, _notesButton, _overlay;
        private readonly FieldBox _holdback, _bedHoldback, _constTarget, _constBed, _constRamp, _constBedRamp;
        private readonly NumberBox _startTemp;
        private readonly SegmentedControl _mode;
        private readonly ToolTip _tip = Theme.CreateToolTip();
        private readonly EditorPane _editor;
        private readonly PreviewPane _preview;
        private readonly Stack _body, _constant, _hold;
        private readonly StepTable _table;
        private readonly FormRow _constBedRow, _bedHoldbackRow;
        private readonly ThemedLabel _holdbackHint;
        private readonly MessageList _messages;
        private readonly ChartView _chart;
        private readonly ChartSeries _curve, _bedCurve, _overlayIr, _overlayBed;
        private readonly StatStrip _stats;
        private readonly Timer _previewTimer = new() { Interval = 120 };

        private string _filePath = "";
        private string _notes = "";
        private bool _dirty, _loading;
        // Counts the changes made in the editor, to notice one made while a pattern is being read.
        private int _edits;
        // The bed targets came from a pattern without saved ones, so they're only the IR targets; until one of them is changed.
        private bool _bedTargetsUnknown;
        // What was wrong with the profile that was open last time; told when the page is first shown.
        private string _startNote;

        /// <summary>Figures below the preview, in the order they're shown.</summary>
        private enum Stat { Total, Peak, Ramping, Above, Steepest, Steps }

        public ProfilesPage(AppState state) : base(state, "Profiles") {
            // ---------------------------------------------------------------- the controller's patterns, in the page header
            var patterns = new ModernButton("Patterns…");
            patterns.Click += async (s, e) => await ShowPatterns();
            _slot = new ModernDropDown { Width = Theme.S(230) };
            _slot.SetItems(State.SlotLabels(), State.Settings.LastSlot);
            _slot.SelectedIndexChanged += (s, e) => State.Settings.LastSlot = _slot.SelectedIndex;
            _read = new ModernButton("Read", Glyph.Download);
            _read.Click += async (s, e) => await ReadFromController();
            _write = new ModernButton("Write to controller", Glyph.Upload, ButtonKind.Primary);
            _write.Click += async (s, e) => await WriteToController();
            _tip.SetToolTip(patterns, "All ten controller patterns: read them all, compare one with the editor, or write a file to one");
            _tip.SetToolTip(_read, "Read the selected pattern into the editor (with a second PC410 for the bed, from both controllers)");
            _tip.SetToolTip(_write, "Store the edited profile in the selected pattern (with a second PC410 for the bed, of both controllers)");
            AddHeaderTools(patterns, _slot, _read, _write);

            // ---------------------------------------------------------------- the profile's file, name and notes
            _new = new ModernButton("New", Glyph.Plus);
            _new.Click += (s, e) => ShowNewMenu();
            var open = new ModernButton("Open", Glyph.Folder);
            open.Click += (s, e) => OpenProfile();
            var save = new ModernButton("Save", Glyph.Save);
            save.Click += (s, e) => SaveProfile(false);
            var saveAs = new ModernButton("Save as…");
            saveAs.Click += (s, e) => SaveProfile(true);
            var header = new CardHeader("Profile") { Dock = DockStyle.None, Height = Theme.S(32) };
            foreach (var b in new[] { _new, open, save, saveAs }) b.Margin = Theme.Pad(6, 0, 0, 0);
            header.Tools.Controls.AddRange([_new, open, save, saveAs]);

            _name = new ModernTextBox { Placeholder = "Profile name" };
            _name.TextChanged += (s, e) => MarkDirty();
            _notesButton = new ModernButton("Add notes");
            _notesButton.Click += (s, e) => EditNotes();
            _tip.SetToolTip(_notesButton, "Notes saved with the profile file");
            var head = new Stack(10) { Padding = Theme.Pad(18, 14, 18, 14) };
            head.Add(header);
            head.Add(new NameRow(_name, _notesButton));

            // ---------------------------------------------------------------- what it runs: its steps, or one temperature
            _mode = new SegmentedControl("Steps", "Constant temperature");
            _mode.SelectedIndexChanged += (s, e) => {
                if (_loading) return;
                ApplyRowStates();
                MarkDirty();
            };
            _tip.SetToolTip(_mode, "Run the steps, or hold one temperature until you press Stop");
            for (int i = 0; i < Pc410Protocol.SegmentCount; i++) {
                int index = i;
                var r = new StepRow();
                r.Use.CheckedChanged += (s, e) => OnUseChanged(index);
                foreach (var box in r.Fields) box.TextChanged += (s, e) => MarkDirty();
                r.BedTarget.ValueChanged += (s, e) => _bedTargetsUnknown = false;
                r.WaitForBed.CheckedChanged += (s, e) => MarkDirty();
                r.WaitForIr.CheckedChanged += (s, e) => MarkDirty();
                _rows.Add(r);
            }
            _table = new StepTable(_rows, _tip);

            // Constant temperature: one temperature until Stop, instead of the steps.
            FieldBox ConstantBox(double min, double max, int decimals, double step, string unit, double value) {
                var box = new FieldBox(min, max, decimals, step) { Suffix = unit, Width = Theme.S(104) };
                box.Load(value);
                box.TextChanged += (s, e) => MarkDirty();
                return box;
            }
            _constTarget = ConstantBox(0, StationModel.HighestLimit, 1, 1, "°C", ReflowProfile.DefaultConstantTarget);
            _constRamp = ConstantBox(0.01, 10, 2, 0.1, "°C/s", ReflowProfile.DefaultConstantRamp);
            _constBed = ConstantBox(0, StationModel.HighestLimit, 1, 1, "°C", ReflowProfile.DefaultConstantTarget);
            _constBed.ValueChanged += (s, e) => _bedTargetsUnknown = false;
            _constBedRamp = ConstantBox(0.01, 10, 2, 0.1, "°C/s", ReflowProfile.DefaultConstantRamp);
            static ThemedLabel At() => new("at", Theme.Body, Theme.TextDim);
            _tip.SetToolTip(_constRamp.InnerTextBox, "How fast the top IR heats up to the constant temperature");
            _constant = new Stack(10);
            _constant.Add(new FormRow("Top IR", new Row(10, _constTarget, At(), _constRamp), labelWidth: 84));
            _constBedRow = _constant.Add(new FormRow("Bed Heat", new Row(10, _constBed, At(), _constBedRamp), labelWidth: 84));
            _constant.Add(new ThemedLabel(
                "Holds the temperature until you press Stop, for at most about 22 hours. It's written to the controller as a pattern of 8 steps "
                + "at that temperature (the ramp, then the longest hold), because the station only heats while a program runs. "
                + "The profile keeps its steps, for when you switch back to them.", Theme.Small, Theme.TextFaint), 4);

            // ---------------------------------------------------------------- holdback
            FormRow HoldbackRow(string heater, out FieldBox box, out ModernButton read, out ModernButton write) {
                box = new FieldBox(ReflowProfile.HoldbackMin, ReflowProfile.HoldbackMax, 1, 0.5) { Suffix = "°C", Width = Theme.S(84) };
                box.Load(ReflowProfile.HoldbackDefault);
                box.TextChanged += (s, e) => MarkDirty();
                read = new ModernButton("Read", Glyph.Download);
                write = new ModernButton("Write", Glyph.Upload);
                _tip.SetToolTip(box.InnerTextBox, "The program pauses while the temperature is further from the setpoint than this. Holdback can't be switched off; "
                    + $"{ReflowProfile.HoldbackMax:0} °C means it practically never triggers. Wait for Bed and Wait for IR use the same band to decide when a heater "
                    + "is at its set temperature.");
                _tip.SetToolTip(read, $"Read the {heater} controller's holdback into the editor");
                _tip.SetToolTip(write, $"Write only the holdback to the {heater} controller (applies to all its patterns)");
                return new FormRow(heater, new Row(8, box, read, write), labelWidth: 84);
            }
            _hold = new Stack(6);
            _hold.Add(new ThemedLabel("Holdback", Theme.BodyBold));
            _hold.Add(HoldbackRow("Top IR", out _holdback, out _readHoldback, out _writeHoldback), 4);
            _bedHoldbackRow = _hold.Add(HoldbackRow("Bed Heat", out _bedHoldback, out _readBedHoldback, out _writeBedHoldback));
            _holdbackHint = _hold.Add(new ThemedLabel("", Theme.Small, Theme.TextFaint), 2);
            _readHoldback.Click += async (s, e) => await ReadHoldback(State.Ir);
            _writeHoldback.Click += async (s, e) => await WriteHoldback(State.Ir);
            _readBedHoldback.Click += async (s, e) => await ReadHoldback(State.BedChannel);
            _writeBedHoldback.Click += async (s, e) => await WriteHoldback(State.BedChannel);

            _body = new Stack { Padding = Theme.Pad(18, 2, 18, 16) };
            _body.Natural(_mode);
            _body.Add(_table, 14);
            _body.Add(_constant, 18);
            _body.Add(new Divider(1) { Dock = DockStyle.None }, 20);
            _body.Add(_hold, 14);
            _messages = new MessageList();
            _editor = new EditorPane(head, _body, _messages);

            // ---------------------------------------------------------------- preview
            _curve = new ChartSeries { Name = "Top IR", Color = Theme.SeriesPv, Width = 2.4f, FillArea = true, Glow = true };
            _bedCurve = new ChartSeries { Name = "Bed Heat", Color = Theme.Bed, Width = 2f };
            _overlayIr = new ChartSeries { Name = "Recorded IR", Color = Theme.SeriesSp, Width = 1.4f };
            _overlayBed = new ChartSeries { Name = "Recorded bed", Color = Theme.SeriesBedSp, Width = 1.3f };
            _chart = new ChartView { ShowSecondaryAxis = false, EmptyText = "Add a step to see the curve", XMin = 0, MinXSpan = 60 };
            _chart.Series.AddRange([_overlayBed, _overlayIr, _bedCurve, _curve]);
            _startTemp = new NumberBox(0, 200, 0, 1) { Suffix = "°C", Width = Theme.S(72), Value = State.Settings.PreviewStartTemperature };
            _startTemp.TextChanged += (s, e) => {
                if (_startTemp.ValidValue is double start) State.Settings.PreviewStartTemperature = start;
                SchedulePreview();
            };
            _overlay = new ModernButton("Overlay run…");
            _overlay.Click += (s, e) => ToggleOverlay();
            _tip.SetToolTip(_overlay, "Lay a recorded run (CSV) over the preview, to compare what the station did with the plan");
            _tip.SetToolTip(_startTemp.InnerTextBox, "Temperature the preview starts from");
            _stats = new StatStrip(124, "Total", "Peak", "Ramping", "Above 183 / 217 °C", "Steepest ramp", "Steps");
            _tip.SetToolTip(_stats, "Above 183 / 217 °C: time the planned IR curve spends above the melting points of leaded and lead-free solder. "
                + $"Ramps steeper than {ProfileMath.SteepRamp:0} °C/s can crack components and boards.");
            _preview = new PreviewPane(new Row(10, _overlay, new ThemedLabel("Start at", Theme.Small, Theme.TextDim), _startTemp), _chart, _stats);

            Controls.Add(_editor);
            Controls.Add(_preview);

            // ---------------------------------------------------------------- events
            _previewTimer.Tick += (s, e) => { _previewTimer.Stop(); UpdatePreview(); };
            State.SlotProfilesChanged += () => _slot.SetItems(State.SlotLabels(), _slot.SelectedIndex);
            State.BusyChanged += UpdateButtons;
            State.StationChanged += () => { ApplyRampDecimals(); UpdatePreview(); };
            State.Device.StateChanged += (s, e) => UpdatePreview(); // also refreshes the buttons
            State.Bed.StateChanged += (s, e) => UpdatePreview();
            State.BedEnabledChanged += () => {
                ApplyRampDecimals();
                ApplyRowStates();
                UpdatePreview();
            };

            ApplyRampDecimals();
            LoadLastProfile();
        }

        /// <summary>The profile that was open last time, or else the lead-free example.</summary>
        private void LoadLastProfile() {
            string path = State.Settings.LastProfilePath;
            ReflowProfile last = null;
            if (!string.IsNullOrEmpty(path)) {
                try {
                    last = ReflowProfile.Load(path);
                    if (last.LoadNote != null) _startNote = $"{Path.GetFileName(path)}: {last.LoadNote}";
                } catch (Exception ex) {
                    string why = ex is FileNotFoundException or DirectoryNotFoundException ? "the file is gone" : ex.InnerException?.Message ?? ex.Message;
                    _startNote = $"The last profile couldn't be opened, so the editor shows an example: {path} ({why})";
                }
            }
            LoadProfile(last ?? ProfilePresets.All[0].Create(), last != null ? path : "");
        }

        // ==================================================================== layout

        protected override void OnLayout(LayoutEventArgs e) {
            base.OnLayout(e);
            if (_preview == null || ClientSize.Width <= 0) return;
            // The table needs its room; what the editor could use beyond that serves the preview better.
            bool bed = State.BedEnabled;
            int gap = Theme.S(12), width = ClientSize.Width, height = ClientSize.Height;
            int least = Theme.S(bed ? 584 : 456), most = Theme.S(bed ? 680 : 520);
            int editor = Math.Max(least, Math.Min(most, (int)(width * (bed ? 0.56f : 0.44f))));
            editor = Math.Max(Theme.S(300), Math.Min(editor, width - gap - Theme.S(300)));
            _editor.SetBounds(0, 0, editor, height);
            _preview.SetBounds(editor + gap, 0, width - editor - gap, height);
        }

        /// <summary>The profile that's open: file commands and name at the top, its steps scrolling below, its problems always in view.</summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class EditorPane : CardPanel {
            private readonly Stack _head;
            private readonly ScrollHost _body;
            private readonly MessageList _messages;

            public EditorPane(Stack head, Stack body, MessageList messages) {
                _head = head;
                _body = new ScrollHost(body) { Dock = DockStyle.None, BackColor = Theme.Surface };
                _messages = messages;
                Controls.AddRange([head, _body, messages]);
            }

            protected override void OnLayout(LayoutEventArgs levent) {
                if (_messages == null || Width <= 0) return;
                int top = _head.HeightFor(Width), bottom = _messages.HeightFor(Width, (Height - top) / 3);
                // The panel's rounded corners stay free.
                int edge = bottom > 0 ? 0 : Theme.S(4);
                LayoutPanel.Place(_head, 0, 0, Width, top);
                _body.SetBounds(0, top, Width, Math.Max(0, Height - top - bottom - edge));
                _messages.SetBounds(0, Height - bottom, Width, bottom);
            }
        }

        /// <summary>The preview: its title and settings, the chart in the room there is, and the figures below it.</summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class PreviewPane : CardPanel {
            private readonly ThemedLabel _title = new("Preview", Theme.Heading) { AutoSize = false };
            private readonly Row _tools;
            private readonly ChartView _chart;
            private readonly StatStrip _stats;

            public PreviewPane(Row tools, ChartView chart, StatStrip stats) {
                _tools = tools;
                _chart = chart;
                _stats = stats;
                Controls.AddRange([_title, tools, chart, stats]);
            }

            protected override void OnLayout(LayoutEventArgs levent) {
                int pad = Theme.S(18), w = Width - pad * 2, line = Theme.S(32), y = Theme.S(14);
                if (_stats == null || w <= 0) return;
                int titleW = _title.GetPreferredSize(Size.Empty).Width, toolsW = _tools.NaturalWidth;
                _title.SetBounds(pad, y + (line - Theme.Heading.Height) / 2, titleW, Theme.Heading.Height);
                // On a narrow window the settings go below the title.
                bool below = titleW + Theme.S(16) + toolsW > w;
                if (below) y += line;
                int toolsH = _tools.HeightFor(below ? w : toolsW);
                LayoutPanel.Place(_tools, below ? pad : Width - pad - toolsW, y, below ? w : toolsW, toolsH);
                y += toolsH + Theme.S(12);
                int statsH = _stats.HeightFor(w), bottom = Height - Theme.S(16) - statsH;
                _stats.SetBounds(pad, bottom, w, statsH);
                _chart.SetBounds(pad, y, w, Math.Max(0, bottom - Theme.S(14) - y));
            }
        }

        /// <summary>The profile's name across the panel, with the notes button at its end.</summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class NameRow : LayoutPanel {
            private readonly ThemedLabel _label = new("Name", Theme.Body, Theme.TextDim) { AutoSize = false };
            private readonly ModernTextBox _name;
            private readonly ModernButton _notes;

            public NameRow(ModernTextBox name, ModernButton notes) {
                _name = name;
                _notes = notes;
                Controls.AddRange([_label, name, notes]);
            }

            protected override int Arrange(int width, bool apply) {
                int height = _name.Height, left = Theme.S(52), gap = Theme.S(8);
                if (apply) {
                    int line = _label.HeightFor(left);
                    _label.SetBounds(0, (height - line) / 2, left, line);
                    _name.SetBounds(left, 0, Math.Max(Theme.S(60), width - left - gap - _notes.Width), height);
                    _notes.Location = new Point(width - _notes.Width, 0);
                }
                return height;
            }
        }

        // ==================================================================== the step table

        /// <summary>
        /// A number of the profile. The profile can hold more decimals than the field shows (a ramp of 1 °C/min is 0.0167
        /// °C/s): the value it was given stays as it is until someone enters another one.
        /// </summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class FieldBox : NumberBox {
            private double? _given;

            public FieldBox(double min, double max, int decimals, double step) : base(min, max, decimals, step) => ValueChanged += (s, e) => _given = null;

            public void Load(double value) {
                Value = value;
                _given = value;
            }

            /// <summary>The number for the profile: the one it was given, or else what the field shows. Null when that isn't a number.</summary>
            public double? Number => _given ?? (Value is double v ? Math.Round(v, Decimals, MidpointRounding.AwayFromZero) : null);

            /// <summary>Finishes what's being typed, as leaving the field does: a number with too many decimals is rounded.</summary>
            public void Commit() => OnCommitted();

            /// <summary>Shows more or fewer decimals; the number stays the same.</summary>
            public void SetDecimals(int decimals, double step) {
                if (Decimals == decimals) return;
                double? number = Number;
                Decimals = decimals;
                Step = step;
                if (number is double v) Load(v);
            }
        }

        /// <summary>The fields of one step.</summary>
        private sealed class StepRow {
            public readonly ToggleSwitch Use = new() { OnColor = Theme.TextDim };
            public readonly FieldBox Ramp = new(0.01, 10, 2, 0.1), Target = new(0, StationModel.HighestLimit, 1, 1);
            public readonly FieldBox BedRamp = new(0.01, 10, 2, 0.1), BedTarget = new(0, StationModel.HighestLimit, 1, 1);
            public readonly FieldBox Hold = new(0, 9999, 0, 5);
            // In the colours of the bands that show the waits on the Dashboard's chart.
            public readonly ToggleSwitch WaitForBed = new() { OnColor = Theme.Yellow }, WaitForIr = new() { OnColor = Theme.Bed };
            /// <summary>How long the step takes; empty for one that isn't used.</summary>
            public string Time = "";

            public FieldBox[] Fields => [Ramp, Target, BedRamp, BedTarget, Hold];
            public ToggleSwitch[] Waits => [WaitForBed, WaitForIr];
        }

        /// <summary>
        /// The steps, one per line, with the columns grouped by heater. A step that isn't used shows the values it would get as
        /// faint figures instead of fields.
        /// </summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class StepTable : LayoutPanel {
            private enum Column { Number, Use, Ramp, Target, BedRamp, BedTarget, Hold, WaitForBed, WaitForIr, Time }

            private readonly List<StepRow> _steps;
            private readonly Dictionary<Column, ThemedLabel> _heads = [];
            private readonly ThemedLabel _ir, _bedHeat, _waits;
            private bool _bed, _longRamps;

            public StepTable(List<StepRow> steps, ToolTip tip) {
                _steps = steps;
                static ThemedLabel Group(string text) => new(text, Theme.SmallBold, Theme.TextDim) { AutoSize = false };
                void Add(Column column, string text, string hint, ContentAlignment align = ContentAlignment.TopRight) {
                    var label = new ThemedLabel(text, Theme.Small, Theme.TextFaint) { AutoSize = false, TextAlign = align };
                    // Lined up with the switches, which start with a round end.
                    if (column is Column.WaitForBed or Column.WaitForIr) label.Padding = Theme.Pad(2, 0, 0, 0);
                    if (hint != null) tip.SetToolTip(label, hint);
                    _heads[column] = label;
                }
                _ir = Group("Top IR");
                _bedHeat = Group("Bed Heat");
                _waits = Group("Wait for");
                Add(Column.Number, "Step", null, ContentAlignment.TopLeft);
                Add(Column.Ramp, "Ramp\n°C/s", "How fast the top IR heats (or cools) to this step's target");
                Add(Column.Target, "Target\n°C", "Set temperature of the top IR in this step");
                Add(Column.BedRamp, "Ramp\n°C/s", "How fast the bed heats (or cools) to this step's bed target");
                Add(Column.BedTarget, "Target\n°C", "Set temperature of the bed in this step");
                Add(Column.Hold, "Hold\ns", "How long the heaters stay at the step's set temperatures");
                Add(Column.WaitForBed, "Bed", "Wait for Bed: when the top IR reaches its set temperature first, it waits there for the bed; "
                    + "then both do the hold time together", ContentAlignment.TopLeft);
                Add(Column.WaitForIr, "IR", "Wait for IR: when the bed reaches its set temperature first, it waits there for the top IR; "
                    + "then both do the hold time together", ContentAlignment.TopLeft);
                Add(Column.Time, "Time", "How long the step takes: its ramp (the slower one) and its hold");
                // Step by step from left to right, which is the order of the Tab key too.
                Controls.AddRange([_ir, _bedHeat, _waits, .. _heads.Values, .. steps.SelectMany(r => (Control[])[r.Use, .. r.Fields, .. r.Waits])]);
            }

            private static int RowHeight => Theme.S(32);
            private static int GroupHeight => Theme.SmallBold.Height + Theme.S(7);
            private static int HeadHeight => GroupHeight + Theme.Small.Height * 2 + Theme.S(6);

            /// <summary>Shows the columns there are now, and fields only for the steps in use.</summary>
            /// <param name="longRamps">Ramps have 4 decimals.</param>
            public void Show(bool bed, bool longRamps) {
                _bed = bed;
                _longRamps = longRamps;
                SuspendLayout();
                foreach (var head in _heads) head.Value.Visible = Has(head.Key);
                _bedHeat.Visible = _waits.Visible = bed;
                foreach (var r in _steps) {
                    bool on = r.Use.Checked;
                    r.Ramp.Visible = r.Target.Visible = r.Hold.Visible = on;
                    r.BedRamp.Visible = r.BedTarget.Visible = r.WaitForBed.Visible = r.WaitForIr.Visible = on && bed;
                }
                ResumeLayout(false);
                Relayout(this);
                Invalidate();
            }

            private bool Has(Column column) => _bed || column is not (Column.BedRamp or Column.BedTarget or Column.WaitForBed or Column.WaitForIr);

            /// <summary>Columns with a number field, in the order of <see cref="StepRow.Fields"/>.</summary>
            private static readonly Column[] FieldColumns = [Column.Ramp, Column.Target, Column.BedRamp, Column.BedTarget, Column.Hold];

            private static bool StartsGroup(Column column) => column is Column.Ramp or Column.BedRamp or Column.Hold or Column.WaitForBed;

            /// <summary>Left edge and width of each column that's shown.</summary>
            private Dictionary<Column, (int X, int Width)> Columns(int width) {
                int ramp = _longRamps ? 68 : 60;
                (Column Column, int Gap, int Width)[] all = [
                    (Column.Number, 0, 20), (Column.Use, 0, 34),
                    (Column.Ramp, 12, ramp), (Column.Target, 6, 58),
                    (Column.BedRamp, 16, ramp), (Column.BedTarget, 6, 58),
                    (Column.Hold, 16, 54),
                    (Column.WaitForBed, 16, 34), (Column.WaitForIr, 10, 34),
                    (Column.Time, 8, 46),
                ];
                var shown = all.Where(c => Has(c.Column)).Select(c => (c.Column, Gap: Theme.S(c.Gap), Width: Theme.S(c.Width))).ToList();
                // Spare room goes to the fields first, then between the groups; the time stands at the right edge.
                int fields = shown.Count(c => FieldColumns.Contains(c.Column)), groups = shown.Count(c => StartsGroup(c.Column));
                int spare = width - shown.Sum(c => c.Gap + c.Width);
                int wider = Math.Max(-Theme.S(16), Math.Min(Theme.S(_bed ? 16 : 28), (int)Math.Floor(spare / (double)fields)));
                int apart = Math.Max(0, Math.Min(Theme.S(14), (spare - wider * fields) / groups));
                var result = new Dictionary<Column, (int, int)>();
                int x = 0;
                foreach (var c in shown) {
                    x += c.Gap + (StartsGroup(c.Column) ? apart : 0);
                    int w = c.Width + (FieldColumns.Contains(c.Column) ? wider : 0);
                    result[c.Column] = (c.Column == Column.Time ? Math.Max(x, width - w) : x, w);
                    x += w;
                }
                return result;
            }

            protected override int Arrange(int width, bool apply) {
                int height = HeadHeight + RowHeight * _steps.Count;
                if (!apply) return height;
                var columns = Columns(width);
                int inset = Theme.S(9); // figures end this far from the edge of their field
                foreach (var head in _heads) {
                    if (!columns.TryGetValue(head.Key, out var c)) continue;
                    // A title can be wider than its column of figures; it then reaches into the free room next to it. Not the ones
                    // above toggles: the next title starts right after them.
                    int extra = Theme.S(12);
                    if (head.Value.TextAlign == ContentAlignment.TopRight)
                        head.Value.SetBounds(c.X - extra, GroupHeight, c.Width + extra - (head.Key == Column.Time ? 0 : inset), Theme.Small.Height * 2);
                    else head.Value.SetBounds(c.X, GroupHeight, c.Width + (head.Key == Column.Number ? extra : 0), Theme.Small.Height * 2);
                }
                foreach (var (label, first, last) in Groups)
                    if (columns.ContainsKey(first)) label.SetBounds(columns[first].X, 0, columns[last].X + columns[last].Width - columns[first].X, Theme.SmallBold.Height);
                int box = Theme.S(28);
                for (int i = 0; i < _steps.Count; i++) {
                    var r = _steps[i];
                    int y = HeadHeight + i * RowHeight;
                    void Put(Control control, Column column, int w) {
                        if (columns.TryGetValue(column, out var c)) control.SetBounds(c.X, y + (box - control.Height) / 2, w > 0 ? w : c.Width, control.Height);
                    }
                    Put(r.Use, Column.Use, r.Use.Width);
                    foreach (var (field, column) in r.Fields.Zip(FieldColumns, (f, c) => (f, c))) {
                        field.Height = box;
                        Put(field, column, 0);
                    }
                    Put(r.WaitForBed, Column.WaitForBed, r.WaitForBed.Width);
                    Put(r.WaitForIr, Column.WaitForIr, r.WaitForIr.Width);
                }
                return height;
            }

            private (ThemedLabel Label, Column First, Column Last)[] Groups =>
                [(_ir, Column.Ramp, Column.Target), (_bedHeat, Column.BedRamp, Column.BedTarget), (_waits, Column.WaitForBed, Column.WaitForIr)];

            protected override void OnPaint(PaintEventArgs e) {
                var g = e.Graphics;
                var columns = Columns(Width);
                using (var pen = new Pen(Theme.BorderStrong)) {
                    int y = Theme.SmallBold.Height + Theme.S(3);
                    foreach (var (_, first, last) in Groups)
                        if (columns.ContainsKey(first)) g.DrawLine(pen, columns[first].X, y, columns[last].X + columns[last].Width - 1, y);
                }
                int box = Theme.S(28), inset = Theme.S(9);
                for (int i = 0; i < _steps.Count; i++) {
                    var r = _steps[i];
                    bool on = r.Use.Checked;
                    int y = HeadHeight + i * RowHeight;
                    var (numberX, numberW) = columns[Column.Number];
                    TextRenderer.DrawText(g, (i + 1).ToString(CultureInfo.InvariantCulture), Theme.BodyBold, new Rectangle(numberX, y, numberW, box),
                        on ? Theme.Text : Theme.TextDisabled, Theme.LeftMiddle);
                    var (timeX, timeW) = columns[Column.Time];
                    if (on) {
                        TextRenderer.DrawText(g, r.Time, Theme.Small, new Rectangle(timeX, y, timeW, box), Theme.TextDim, Theme.RightMiddle);
                        continue;
                    }
                    foreach (var (field, column) in r.Fields.Zip(FieldColumns, (f, c) => (f, c)))
                        if (columns.TryGetValue(column, out var c))
                            TextRenderer.DrawText(g, field.Text, Theme.Body, new Rectangle(c.X, y, c.Width - inset, box), Theme.TextDisabled, Theme.RightMiddle);
                }
            }
        }

        // ==================================================================== problems

        /// <summary>
        /// What's wrong with the profile: errors, which keep it from being written, before warnings. Never taller than it's
        /// allowed to be; it then says how many more there are.
        /// </summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class MessageList : ThemedControl {
            private List<(string Text, bool Error)> _messages = [];
            private int _shown;

            /// <summary>Replaces the messages. True when they're different from the ones before.</summary>
            public bool Set(List<(string Text, bool Error)> messages) {
                if (messages.SequenceEqual(_messages)) return false;
                _messages = messages;
                Invalidate();
                return true;
            }

            private static int TextLeft => Theme.S(18 + 22);
            private static int Gap => Theme.S(4);
            private static int TextHeight(string text, int width) => Theme.TextHeight(text, Theme.Small, width - TextLeft - Theme.S(18));

            /// <summary>Height for as many messages as fit in <paramref name="limit"/> (at least one).</summary>
            public int HeightFor(int width, int limit) {
                _shown = 0;
                if (_messages.Count == 0) return 0;
                int frame = Theme.S(11 + 12), height = frame - Gap, more = Gap + Theme.Small.Height;
                while (_shown < _messages.Count) {
                    int next = height + Gap + TextHeight(_messages[_shown].Text, width);
                    bool last = _shown == _messages.Count - 1;
                    if (_shown > 0 && next + (last ? 0 : more) > limit) break;
                    height = next;
                    _shown++;
                }
                return height + (_shown < _messages.Count ? more : 0);
            }

            protected override void OnPaint(PaintEventArgs e) {
                var g = e.Graphics;
                Theme.HighQuality(g);
                using (var pen = new Pen(Theme.Border)) g.DrawLine(pen, 0, 0, Width, 0);
                int y = Theme.S(11), w = Width - TextLeft - Theme.S(18), icon = Theme.S(14);
                foreach (var (text, error) in _messages.Take(_shown)) {
                    var color = error ? Theme.Red : Theme.Yellow;
                    IconPainter.Draw(g, error ? Glyph.Warning : Glyph.Info, new RectangleF(Theme.S(18), y + (Theme.Small.Height - icon) / 2f, icon, icon), color);
                    int h = TextHeight(text, Width);
                    TextRenderer.DrawText(g, text, Theme.Small, new Rectangle(TextLeft, y, w, h), Theme.Blend(color, Theme.Text, 0.45f), Theme.Wrapped);
                    y += h + Gap;
                }
                if (_shown < _messages.Count)
                    TextRenderer.DrawText(g, $"… and {_messages.Count - _shown} more", Theme.Small, new Rectangle(TextLeft, y, w, Theme.Small.Height), Theme.TextFaint, Theme.LeftMiddle);
            }
        }

        // ==================================================================== editor <-> model

        /// <summary>The profile holds one temperature until Stop instead of running its steps.</summary>
        private bool ConstantMode => _mode.SelectedIndex == 1;

        /// <summary>Every number of the profile.</summary>
        private IEnumerable<FieldBox> Fields => _rows.SelectMany(r => r.Fields).Concat([_constTarget, _constRamp, _constBed, _constBedRamp, _holdback, _bedHoldback]);

        private void LoadProfile(ReflowProfile p, string path) {
            _loading = true;
            _name.Text = p.Name ?? "";
            _notes = p.Notes ?? "";
            for (int i = 0; i < _rows.Count; i++) {
                var r = _rows[i];
                var s = i < p.Steps.Count ? p.Steps[i] : null;
                r.Use.Checked = s != null || i == 0;
                var src = s ?? DefaultStepAfter(p, i);
                r.Ramp.Load(src.RampRate);
                r.BedRamp.Load(src.BedRampRate);
                r.Target.Load(src.Target);
                r.BedTarget.Load(src.BedTarget);
                r.Hold.Load(src.HoldSeconds);
                // A step that isn't used yet starts with both waits on, like the steps of a new profile.
                r.WaitForBed.Checked = s?.WaitForBed ?? true;
                r.WaitForIr.Checked = s?.WaitForIr ?? true;
            }
            _holdback.Load(p.Holdback ?? ReflowProfile.HoldbackDefault);
            _bedHoldback.Load(p.BedHoldback ?? ReflowProfile.HoldbackDefault);
            _mode.SelectedIndex = p.ConstantTemperature ? 1 : 0;
            _constTarget.Load(p.ConstantTarget);
            _constBed.Load(p.ConstantBedTarget);
            _constRamp.Load(p.ConstantRamp);
            _constBedRamp.Load(p.ConstantBedRamp);
            _filePath = path ?? "";
            _bedTargetsUnknown = false;
            _loading = false;
            UpdateNotesButton();
            ApplyRowStates();
            _dirty = false;
            UpdateHeader();
            UpdatePreview();
        }

        /// <summary>
        /// A controller counting ramps per minute stores steps of 1/60 °C/s, so the editor shows 4 decimals then (0.0167
        /// °C/s is 1 °C/min); otherwise 2. The bed ramps follow the bed controller's setting (a single PC410's bed is
        /// ramped by ReflowLink: 2 decimals).
        /// </summary>
        private void ApplyRampDecimals() {
            bool wasLoading = _loading;
            _loading = true;
            foreach (var box in _rows.Select(r => r.Ramp).Append(_constRamp)) SetRampDecimals(box, IrPerMinute);
            foreach (var box in _rows.Select(r => r.BedRamp).Append(_constBedRamp)) SetRampDecimals(box, BedPerMinute);
            _loading = wasLoading;
            _table.Show(State.BedEnabled, IrPerMinute || BedPerMinute);
        }

        private bool IrPerMinute => State.Settings.Units.Ramp == RampUnit.PerMinute;
        private bool BedPerMinute => State.DualBed && State.Settings.Bed.Units.Ramp == RampUnit.PerMinute;

        private static void SetRampDecimals(FieldBox box, bool perMinute) => box.SetDecimals(perMinute ? 4 : 2, perMinute ? 1 / 60.0 : 0.1);

        // Fields that don't hold a usable number.

        private IEnumerable<string> StepFieldErrors() {
            for (int i = 0; i < _rows.Count && _rows[i].Use.Checked; i++) {
                var r = _rows[i];
                if (!r.Ramp.IsValid) yield return $"Step {i + 1}: IR ramp rate must be between 0.01 and 10 °C/s.";
                if (!r.Target.IsValid) yield return $"Step {i + 1}: enter a valid target temperature.";
                if (!r.Hold.IsValid) yield return $"Step {i + 1}: hold time must be 0–9999 s.";
                if (!State.BedEnabled) continue;
                if (!r.BedRamp.IsValid) yield return $"Step {i + 1}: bed ramp rate must be between 0.01 and 10 °C/s.";
                if (!r.BedTarget.IsValid) yield return $"Step {i + 1}: enter a valid bed heat target.";
            }
        }

        private IEnumerable<string> ConstantFieldErrors() {
            static string Ramp(string who) => $"The constant temperature ramp of the {who} must be between 0.01 and 10 °C/s.";
            if (!_constTarget.IsValid) yield return "Enter a valid constant temperature for the Top IR.";
            if (!_constRamp.IsValid) yield return Ramp("Top IR");
            if (!State.BedEnabled) yield break;
            if (!_constBed.IsValid) yield return "Enter a valid constant temperature for the bed.";
            if (!_constBedRamp.IsValid) yield return Ramp("bed");
        }

        private IEnumerable<string> HoldbackErrors() {
            if (!_holdback.IsValid) yield return ReflowProfile.HoldbackRangeMessage;
            if (State.BedEnabled && !_bedHoldback.IsValid) yield return $"Bed holdback must be between {ReflowProfile.HoldbackMin:0} and {ReflowProfile.HoldbackMax:0} °C.";
        }

        private void EditNotes() {
            string name = string.IsNullOrWhiteSpace(_name.Text) ? "Untitled profile" : _name.Text.Trim();
            string notes = NotesDialog.Edit(FindForm(), name, _notes);
            if (notes == null || notes == _notes) return;
            _notes = notes;
            MarkDirty();
            UpdateNotesButton();
        }

        private void UpdateNotesButton() {
            _notesButton.Text = string.IsNullOrWhiteSpace(_notes) ? "Add notes" : "Edit notes";
            _notesButton.Parent?.PerformLayout();
        }

        private ProfileStep DefaultStepAfter(ReflowProfile p, int index) {
            var last = p.Steps.Count > 0 ? p.Steps[p.Steps.Count - 1] : null;
            int ahead = index - p.Steps.Count + 1;
            double target = last != null ? Math.Min(last.Target + 10 * ahead, State.Settings.MaxTemperature) : 150;
            double bed = last != null ? Math.Min(last.BedTarget + 10 * ahead, State.Settings.Bed.MaxTemperature) : 150;
            return new ProfileStep(1.0, target, 20) { BedTarget = bed };
        }

        /// <summary>
        /// The profile in the editor. In constant temperature mode its steps are still built (they're saved with the file),
        /// but only the constant temperature is checked: use <see cref="ReflowProfile.ForController"/> for what's written.
        /// </summary>
        private ReflowProfile BuildProfile(List<string> errors) {
            bool constant = ConstantMode;
            // A field without a usable number has its own message: a harmless value keeps the checks below from adding more.
            double Take(FieldBox box, double harmless) => box.IsValid ? box.Number ?? harmless : harmless;
            double safe = Math.Min(ReflowProfile.DefaultConstantTarget, State.Settings.MaxTemperature);
            var p = new ReflowProfile {
                Name = string.IsNullOrWhiteSpace(_name.Text) ? "Untitled profile" : _name.Text.Trim(),
                Notes = _notes,
                ConstantTemperature = constant,
                ConstantTarget = Take(_constTarget, safe),
                ConstantBedTarget = Take(_constBed, Math.Min(safe, State.Settings.Bed.MaxTemperature)),
                ConstantRamp = Take(_constRamp, ReflowProfile.DefaultConstantRamp),
                ConstantBedRamp = Take(_constBedRamp, ReflowProfile.DefaultConstantRamp),
                // Always set: every profile write also writes the (global) holdbacks.
                Holdback = _holdback.Number ?? ReflowProfile.HoldbackDefault,
                BedHoldback = _bedHoldback.IsValid ? _bedHoldback.Number : ReflowProfile.HoldbackDefault,
            };
            for (int i = 0; i < _rows.Count && _rows[i].Use.Checked; i++) {
                var r = _rows[i];
                double ramp = Take(r.Ramp, 1), target = Take(r.Target, safe);
                p.Steps.Add(new ProfileStep(ramp, target, (int)Math.Round(Take(r.Hold, 0))) {
                    BedTarget = Take(r.BedTarget, Math.Min(target, State.Settings.Bed.MaxTemperature)),
                    BedRampRate = Take(r.BedRamp, ramp),
                    WaitForBed = r.WaitForBed.Checked,
                    WaitForIr = r.WaitForIr.Checked,
                });
            }
            if (errors == null) return p;
            errors.AddRange(constant ? ConstantFieldErrors() : StepFieldErrors());
            errors.AddRange(HoldbackErrors());
            // What the controller gets: the steps, or the constant temperature pattern.
            var written = p.ForController();
            foreach (var e in written.Validate(State.Settings.MaxTemperature, State.BedEnabled ? State.Settings.Bed.MaxTemperature : null))
                if (!errors.Contains(e)) errors.Add(Constant(e, constant));
            // When connected, also check against the controllers' own setpoint limits (HS / LS). One message per target is
            // enough: it's left out when the target is above ReflowLink's limit already.
            void AddLimits(IEnumerable<string> issues) {
                foreach (string e in issues.Select(e => Constant(e, constant))) {
                    string target = e.Substring(0, e.IndexOf("°C", StringComparison.Ordinal) + 2); // "Step 2: target 270 °C"
                    if (!errors.Any(x => x.StartsWith(target, StringComparison.Ordinal))) errors.Add(e);
                }
            }
            if (State.Device.IsConnected) AddLimits(Pc410Device.CheckTargets(written, State.Device.ControllerLimits));
            if (State.DualBed && State.Bed.IsConnected)
                AddLimits(Pc410Device.CheckTargets(written.ForBed(), State.Bed.ControllerLimits)
                    .Select(e => e.Replace("target", "bed target").Replace("the controller's", "the bed controller's")));
            // In the order of the steps, with what isn't about one of them at the end.
            static int StepIn(string message) =>
                Regex.Match(message, @"^Step (\d+)") is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : int.MaxValue;
            var sorted = errors.Distinct().OrderBy(StepIn).ToList();
            errors.Clear();
            errors.AddRange(sorted);
            return p;
        }

        /// <summary>
        /// A message about a step of the constant temperature pattern, worded for the constant temperature (all 8 steps give
        /// the same message, so it then shows once).
        /// </summary>
        private static string Constant(string message, bool constant) {
            if (!constant) return message;
            message = Regex.Replace(message, @"Step \d+: bed target", "Constant bed temperature");
            return Regex.Replace(message, @"Step \d+: target", "Constant temperature");
        }

        private void OnUseChanged(int idx) {
            if (_loading) return;
            _loading = true;
            bool on = _rows[idx].Use.Checked;
            if (idx == 0 && !on) _rows[0].Use.Checked = true; // at least one step
            else if (on) for (int i = 0; i < idx; i++) _rows[i].Use.Checked = true;
            else for (int i = idx + 1; i < _rows.Count; i++) _rows[i].Use.Checked = false;
            _loading = false;
            ApplyRowStates();
            MarkDirty();
        }

        /// <summary>Shows what applies: the steps or the constant temperature, and the bed's part only when there's a bed heater.</summary>
        private void ApplyRowStates() {
            bool bed = State.BedEnabled;
            _rows[0].Use.Enabled = false; // a program has at least one step
            _table.Show(bed, IrPerMinute || BedPerMinute);
            _body.SetShown(_table, !ConstantMode);
            _body.SetShown(_constant, ConstantMode);
            _constant.SetShown(_constBedRow, bed);
            _hold.SetShown(_bedHoldbackRow, bed);
            // A single PC410's bed has no controller to read a holdback from: ReflowLink keeps it with the pattern.
            _readBedHoldback.Visible = _writeBedHoldback.Visible = State.DualBed;
            _holdbackHint.Text = State.SingleBed
                ? "The Top IR controller has one holdback for all its patterns, and it's written with every profile. ReflowLink keeps the bed's for each pattern."
                : "One setting per controller for all its patterns. It's written with every profile.";
            _tip.SetToolTip(_constBedRamp.InnerTextBox, State.SingleBed
                ? "How fast the bed heats up to the constant temperature: ReflowLink ramps the bed setpoint and switches OUT2 on the IN2 reading"
                : "How fast the bed heats up to the constant temperature (the bed controller's own pattern)");
            PerformLayout(); // with or without a bed, the editor needs another width
        }

        private void MarkDirty() {
            if (_loading) return;
            _edits++;
            if (!_dirty) { _dirty = true; UpdateHeader(); }
            SchedulePreview();
        }

        private void UpdateHeader() =>
            Subtitle = string.IsNullOrEmpty(_filePath) ? "Not saved to a file yet" : Path.GetFileName(_filePath) + (_dirty ? ", unsaved changes" : "");

        // ==================================================================== preview

        private void SchedulePreview() {
            _previewTimer.Stop();
            _previewTimer.Start();
        }

        private void UpdatePreview() {
            var errors = new List<string>();
            var edited = BuildProfile(errors);
            // The preview shows what the controller would run: the steps, or the constant temperature pattern.
            bool constant = edited.ConstantTemperature, bed = State.BedEnabled;
            var p = edited.ForController();
            double start = _startTemp.ValidValue ?? State.Settings.PreviewStartTemperature;
            // With bed heat, both heaters' paths: each with its own ramps, lined up by Wait for Bed / Wait for IR (a single
            // PC410's bed too: ReflowLink runs its program).
            var (c, bc) = bed ? ProfileMath.BuildPairedCurves(p, start, start) : (ProfileMath.BuildPlannedCurve(p, start), null);
            Plot(_curve, c);
            Plot(_bedCurve, bc);
            _bedCurve.Visible = bed;
            _overlayIr.Visible = _overlayIr.Points.Count > 0;
            _overlayBed.Visible = bed && _overlayBed.Points.Count > 0;
            _chart.Markers.Clear();
            _chart.Steps.Clear();
            if (constant) {
                _chart.Markers.Add(new ChartMarker { X = 0, Label = "Constant until Stop" });
            } else {
                for (int i = 0; i < c.StepStarts.Count; i++)
                    _chart.Steps.Add(new ChartStep(c.StepStarts[i], i + 1 < c.StepStarts.Count ? c.StepStarts[i + 1] : c.TotalSeconds));
            }
            double total = bed ? Math.Max(c.TotalSeconds, bc.TotalSeconds) : c.TotalSeconds;
            double overlayEnd = _overlayIr.Points.Count > 0 ? _overlayIr.Points[_overlayIr.Points.Count - 1].X : 0;
            // A constant temperature lasts until Stop: show the way up and 15 minutes of it, not the full 22 hours.
            double reached = !constant ? 0 : Math.Max(c.Points.Count > 1 ? c.Points[1].Time : 0, bed && bc.Points.Count > 1 ? bc.Points[1].Time : 0);
            _chart.XMax = Math.Max(60, Math.Max(constant ? reached + 900 : total, overlayEnd) * 1.04);
            _chart.LimitLine = State.Settings.MaxTemperature;
            _chart.LimitLabel = $"Limit {State.Settings.MaxTemperature:0} °C";
            _chart.Invalidate();

            // Each heater reaches a step's target in its own time; Wait for Bed / Wait for IR make the faster one wait, so the
            // step then takes as long as the slower ramp.
            double rampTime = 0;
            var ramps = ProfileMath.RampTimes(p, start, start);
            List<(int Step, double Late)> bedLate = [], irLate = [];
            for (int i = 0; i < _rows.Count; i++) {
                if (constant || i >= p.Steps.Count) {
                    _rows[i].Time = "";
                    continue;
                }
                var s = p.Steps[i];
                double ramp = bed ? Math.Max(ramps[i].Ir, ramps[i].Bed) : ramps[i].Ir;
                rampTime += ramp;
                _rows[i].Time = ProfileMath.FormatDuration(ramp + s.HoldSeconds);
                double late = bed ? ramps[i].Bed - ramps[i].Ir : 0;
                if (late > 5 && !s.WaitForBed) bedLate.Add((i + 1, late));
                else if (-late > 5 && !s.WaitForIr) irLate.Add((i + 1, -late));
            }
            _table.Invalidate();

            double above183 = ProfileMath.TimeAbove(c, 183), above217 = ProfileMath.TimeAbove(c, 217);
            double steepest = Math.Max(ProfileMath.SteepestRamp(p), bed ? ProfileMath.SteepestRamp(p.ForBed()) : 0);
            bool steep = steepest > ProfileMath.SteepRamp;
            void Show(Stat stat, string value, Color? color = null, string label = null) => _stats.Set((int)stat, value, color, label);
            Show(Stat.Total, constant ? "Until Stop" : ProfileMath.FormatDuration(total));
            Show(Stat.Peak, bed ? $"{c.PeakTemp:0} / {bc.PeakTemp:0} °C" : $"{c.PeakTemp:0.#} °C", label: (constant ? "Temperature" : "Peak") + (bed ? " IR / bed" : ""));
            Show(Stat.Ramping, ProfileMath.FormatDuration(constant ? reached : rampTime));
            Show(Stat.Above, above183 <= 0 ? "—" : constant ? "Until Stop"
                : $"{ProfileMath.FormatDuration(above183)} / {(above217 > 0 ? ProfileMath.FormatDuration(above217) : "0")}");
            Show(Stat.Steepest, $"{steepest:0.##} °C/s", steep ? Theme.Yellow : null);
            Show(Stat.Steps, constant ? "Constant" : $"{p.Steps.Count} of {ReflowProfile.MaxSteps}");

            var warnings = new List<string>();
            if (bed && _bedTargetsUnknown) warnings.Add(BedTargetsUnknownText);
            if (steep) warnings.Add($"A ramp of {steepest:0.##} °C/s is steeper than {ProfileMath.SteepRamp:0} °C/s: components and boards can crack.");
            if (bedLate.Count > 0) warnings.Add(Drift(bedLate, "the bed", "the top IR", "Wait for Bed"));
            if (irLate.Count > 0) warnings.Add(Drift(irLate, "the top IR", "the bed", "Wait for IR"));
            MarkFields();
            if (_messages.Set([.. errors.Select(e => (e, true)), .. warnings.Select(w => (w, false))])) _editor.PerformLayout();
            UpdateButtons();
        }

        private static void Plot(ChartSeries series, PlannedCurve curve) {
            series.Clear();
            if (curve != null) series.Points.AddRange(curve.Points.Select(p => new PointD(p.Time, p.Temp)));
        }

        /// <summary>Steps where one heater gets to its target later than the other, which doesn't wait for it.</summary>
        private static string Drift(List<(int Step, double Late)> steps, string late, string other, string wait) {
            string numbers = string.Join(", ", steps.Take(steps.Count - 1).Select(s => s.Step)) + (steps.Count > 1 ? " and " : "") + steps[steps.Count - 1].Step;
            string time = (steps.Count > 1 ? "up to " : "") + ProfileMath.FormatDuration(steps.Max(s => s.Late));
            return $"Step{(steps.Count > 1 ? "s" : "")} {numbers}: {late} reaches its target {time} after {other}. Turn on {wait} there to keep them in step.";
        }

        /// <summary>Marks the targets that are above ReflowLink's limits (a field only checks whether it holds a possible number).</summary>
        private void MarkFields() {
            double limit = State.Settings.MaxTemperature, bedLimit = State.Settings.Bed.MaxTemperature;
            static void Mark(FieldBox box, double max) => box.Invalid = !box.IsValid || box.Number > max;
            foreach (var r in _rows) {
                Mark(r.Target, limit);
                Mark(r.BedTarget, bedLimit);
            }
            Mark(_constTarget, limit);
            Mark(_constBed, bedLimit);
        }

        /// <summary>Loads a CSV recording over the preview, or removes the one shown.</summary>
        private void ToggleOverlay() {
            if (_overlayIr.Points.Count > 0 || _overlayBed.Points.Count > 0) {
                _overlayIr.Clear();
                _overlayBed.Clear();
                ShowOverlay("Overlay run…");
                return;
            }
            using var d = new OpenFileDialog { Filter = "ReflowLink recordings (*.csv)|*.csv|All files (*.*)|*.*", InitialDirectory = State.Settings.EffectiveLogFolder };
            if (d.ShowDialog(this) != DialogResult.OK) return;
            try {
                var run = RecordedRun.Load(d.FileName);
                _overlayIr.Points.AddRange(run.Ir.Select(p => new PointD(p.Time, p.Temp)));
                _overlayBed.Points.AddRange(run.Bed.Select(p => new PointD(p.Time, p.Temp)));
                State.SetStatus("Overlaid " + Path.GetFileName(d.FileName) + ": time 0 is where the program started", StatusKind.Success);
                ShowOverlay("Remove overlay");
            } catch (Exception ex) {
                DarkDialog.Error(FindForm(), "Cannot overlay this file", ex.Message);
            }
        }

        private void ShowOverlay(string button) {
            _overlay.Text = button;
            _preview.PerformLayout(); // the button has another width now
            UpdatePreview();
        }

        private void UpdateButtons() {
            bool conn = State.Device.IsConnected, busy = State.Busy;
            bool bedConn = State.DualBed && State.Bed.IsConnected;
            // With a second PC410, patterns are read and written on both controllers.
            bool pair = conn && (!State.DualBed || bedConn);
            _read.Enabled = _write.Enabled = pair && !busy;
            _readHoldback.Enabled = _writeHoldback.Enabled = conn && !busy;
            _readBedHoldback.Enabled = _writeBedHoldback.Enabled = bedConn && !busy;
            _slot.Enabled = !busy;
        }

        // ==================================================================== file commands

        private bool ConfirmDiscard() {
            if (!_dirty) return true;
            int r = DarkDialog.Show(FindForm(), "Unsaved changes", "The current profile has changes that are not saved to a file.",
                DialogTone.Warning, ["Save", "Discard", "Cancel"], 0);
            if (r == 0) return SaveProfile(false);
            return r == 1;
        }

        private void ShowNewMenu() {
            var menu = DarkMenuRenderer.CreateMenu();
            foreach (var preset in ProfilePresets.All)
                menu.Items.Add(DarkMenuRenderer.CreateItem(preset.Title, () => {
                    if (!ConfirmDiscard()) return;
                    LoadProfile(preset.Create(), "");
                    _dirty = true;
                    UpdateHeader();
                }));
            menu.Closed += (s, e) => BeginInvoke(new Action(menu.Dispose));
            menu.Show(_new, new Point(0, _new.Height + Theme.S(2)));
        }

        private void OpenProfile() {
            if (!ConfirmDiscard()) return;
            using var d = new OpenFileDialog { Filter = ReflowProfile.FileFilter, InitialDirectory = EnsureProfilesFolder() };
            if (d.ShowDialog(this) != DialogResult.OK) return;
            OpenFile(d.FileName);
        }

        private bool OpenFile(string path) {
            try {
                var p = ReflowProfile.Load(path);
                LoadProfile(p, path);
                State.Settings.LastProfilePath = path;
                if (p.LoadNote != null) {
                    DarkDialog.Show(FindForm(), "Profile adjusted", p.LoadNote, DialogTone.Warning, ["OK"]);
                    _dirty = true;
                    UpdateHeader();
                }
                State.SetStatus("Opened " + Path.GetFileName(path), StatusKind.Success);
                return true;
            } catch (Exception ex) {
                DarkDialog.Error(FindForm(), "Cannot open profile", ex.InnerException?.Message ?? ex.Message);
                return false;
            }
        }

        private bool SaveProfile(bool saveAs) {
            // Ctrl+S leaves the focus in its field, which would round the number only after it has been saved.
            foreach (var box in Fields) box.Commit();
            // The file keeps both the steps and the constant temperature, so both have to be right, also the one that isn't shown.
            var hidden = (ConstantMode ? StepFieldErrors() : ConstantFieldErrors()).ToList();
            var invalid = (ConstantMode ? ConstantFieldErrors() : StepFieldErrors()).Concat(HoldbackErrors()).Concat(hidden).ToList();
            if (invalid.Count > 0) {
                string where = hidden.Count == 0 ? ""
                    : ConstantMode ? "\n\nThe file keeps the steps too: switch to Steps to correct them."
                    : "\n\nThe file keeps the constant temperature too: switch to Constant temperature to correct it.";
                DarkDialog.Error(FindForm(), "Fix the profile first", "Some fields don't hold a valid number, so they can't be saved:\n\n" + string.Join("\n", invalid.Take(8)) + where);
                return false;
            }
            var p = BuildProfile(null);
            string path = _filePath;
            if (saveAs || string.IsNullOrEmpty(path)) {
                using var d = new SaveFileDialog {
                    Filter = ReflowProfile.SaveFilter,
                    InitialDirectory = string.IsNullOrEmpty(_filePath) ? EnsureProfilesFolder() : Path.GetDirectoryName(_filePath),
                    FileName = SafeName(p.Name) + ReflowProfile.FileExtension,
                    DefaultExt = ReflowProfile.FileExtension,
                };
                if (d.ShowDialog(this) != DialogResult.OK) return false;
                path = d.FileName;
            }
            try {
                p.Save(path);
                _filePath = path;
                _dirty = false;
                State.Settings.LastProfilePath = path;
                UpdateHeader();
                State.SetStatus("Saved " + Path.GetFileName(path), StatusKind.Success);
                return true;
            } catch (Exception ex) {
                DarkDialog.Error(FindForm(), "Cannot save profile", ex.InnerException?.Message ?? ex.Message);
                return false;
            }
        }

        private static string EnsureProfilesFolder() {
            try { Directory.CreateDirectory(AppSettings.ProfilesFolder); } catch { }
            return AppSettings.ProfilesFolder;
        }

        private static string SafeName(string s) {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return string.IsNullOrWhiteSpace(s) ? "profile" : s.Trim();
        }

        // ==================================================================== controller transfer

        private const string BedTargetsUnknownText = "No bed targets are saved for this pattern, so they're set to the IR targets. Check them, then write the profile again.";

        private async Task ShowPatterns() {
            var (choice, slot) = PatternsDialog.Show(FindForm(), State, () => BuildProfile(null), _slot.SelectedIndex);
            if (choice == PatternsDialog.Choice.None) return;
            if (choice == PatternsDialog.Choice.LoadIntoEditor) {
                if (State.SlotProfiles[slot] == null || !ConfirmDiscard()) return;
                _slot.SelectedIndex = slot;
                OpenPattern(slot, $"Pattern {slot} loaded into the editor");
                return;
            }
            // Write a file: open it in the editor, then the usual checks and confirmation.
            if (!ConfirmDiscard()) return;
            using (var d = new OpenFileDialog { Filter = ReflowProfile.FileFilter, InitialDirectory = EnsureProfilesFolder() }) {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                if (!OpenFile(d.FileName)) return;
            }
            _slot.SelectedIndex = slot;
            await WriteToController();
        }

        private async Task ReadFromController() {
            int slot = _slot.SelectedIndex;
            if (slot < 0 || !ConfirmDiscard()) return;
            bool both = State.DualBed;
            int edits = _edits;
            var (ok, read) = await State.RunPairAsync(both ? $"Reading pattern {slot} from both controllers" : $"Reading pattern {slot}",
                (ir, bed, progress, ct) => PatternPair.Read(ir, bed, slot, progress, ct));
            if (!ok) return;
            State.Device.NotePattern(slot);
            if (both) State.Bed.NotePattern(slot);
            if (!PatternReading.Store(State, slot, read)) {
                DarkDialog.Show(FindForm(), $"Pattern {slot} is empty", "There are no steps in it. The editor keeps its profile.", DialogTone.Info, ["OK"]);
                return;
            }
            State.NotePrepared(slot);
            // The editor stays usable while a pattern is being read: don't throw away what was entered meanwhile.
            if (_edits != edits && !ConfirmDiscard()) {
                State.SetStatus($"Read pattern {slot}; the editor keeps your profile", StatusKind.Success);
                return;
            }
            OpenPattern(slot, $"Read pattern {slot}");
        }

        /// <summary>
        /// Opens what's known to be in a pattern in the editor, and says so when the bed's part of it can't be relied on.
        /// </summary>
        private void OpenPattern(int slot, string done) {
            var p = State.SlotProfiles[slot].Clone();
            if (string.IsNullOrWhiteSpace(p.Name)) p.Name = p.ConstantTemperature ? $"Constant {p.ConstantTarget:0.#} °C" : $"Pattern {slot} profile";
            LoadProfile(p, "");
            _dirty = true;
            _bedTargetsUnknown = PatternReading.BedTargetsUnknown(State, slot);
            UpdateHeader();
            UpdatePreview();
            string what = p.ConstantTemperature ? $"constant temperature {p.ConstantTarget:0.#} °C" : p.Steps.Count == 1 ? "1 step" : $"{p.Steps.Count} steps";
            var mismatch = PatternReading.Mismatch(State, slot);
            if (_bedTargetsUnknown) State.SetStatus($"{done}: {what}. {BedTargetsUnknownText}", StatusKind.Warning);
            else State.SetStatus($"{done}: {what}{(State.SingleBed ? ", bed targets from ReflowLink" : "")}", mismatch.Count > 0 ? StatusKind.Warning : StatusKind.Success);
            if (mismatch.Count > 0)
                DarkDialog.Show(FindForm(), "The two patterns don't match",
                    $"The bed controller's copy of pattern {slot} differs from the IR controller's:\n\n" + string.Join("\n", mismatch.Take(10))
                    + "\n\nWrite the profile again to make both controllers run the same steps.",
                    DialogTone.Warning, ["OK"]);
        }

        private async Task WriteToController() {
            int slot = _slot.SelectedIndex;
            if (slot < 0) return;
            var errors = new List<string>();
            var edited = BuildProfile(errors);
            if (errors.Count > 0) {
                DarkDialog.Error(FindForm(), "Fix the profile first", string.Join("\n", errors));
                return;
            }
            bool both = State.DualBed, single = State.SingleBed;
            // What the controller gets: the steps, or in constant temperature mode the 8-step pattern that holds it.
            var p = edited.ForController();
            // Without a bed heater there's nothing to wait for. (The profile in the editor, and its file, keep the waits.)
            if (!State.BedEnabled) foreach (var st in p.Steps) st.WaitForBed = st.WaitForIr = false;
            var curves = PatternReading.Curves(State, p);
            string where = both ? $"pattern {slot} of both the Top IR and the Bed Heat controller"
                : single ? $"controller pattern {slot} (ReflowLink keeps the bed targets for it)"
                : $"controller pattern {slot}";
            string what = edited.ConstantTemperature
                ? $"constant temperature {edited.ConstantTarget:0.#} °C at {edited.ConstantRamp:0.####} °C/s"
                    + (State.BedEnabled ? $", bed {edited.ConstantBedTarget:0.#} °C at {edited.ConstantBedRamp:0.####} °C/s" : "")
                    + ", held until Stop or for about 22 hours"
                : $"{(p.Steps.Count == 1 ? "1 step" : $"{p.Steps.Count} steps")}, peak {curves.Ir.PeakTemp:0.#} °C, about {ProfileMath.FormatDuration(PatternReading.Seconds(curves))}";
            if (!DarkDialog.Confirm(FindForm(), $"Write to pattern {slot}?",
                $"\"{p.Name}\" ({what}) will replace whatever is stored in {where}.",
                "Write", "Cancel"))
                return;

            var mode = State.Settings.UnusedSteps;
            bool verify = State.Settings.VerifyAfterWrite;
            var bedMode = State.Settings.Bed.UnusedSteps;
            bool bedVerify = State.Settings.Bed.VerifyAfterWrite;
            // Saved before writing: if ReflowLink closes, crashes or loses power halfway, the pattern is blocked at the next
            // start. Nothing is left behind half-written in the simulator.
            bool guard = !State.Device.IsSimulator;
            void Guard(int pattern) {
                if (!guard) return;
                State.Settings.WritingPattern = pattern;
                State.Settings.Save();
            }
            Guard(slot);
            bool ok;
            UploadResult res;
            try {
                (ok, res) = await State.RunPairAsync($"Writing pattern {slot}",
                    (ir, bed, progress, ct) => PatternPair.Write(ir, bed, p, slot, mode, verify, progress, ct, bedMode, bedVerify));
            } finally {
                Guard(-1);
            }
            if (!ok) return;
            State.UnblockSlot(slot);
            State.SetSlotProfile(slot, p);
            State.Settings.SetSync(slot, p, State.BedEnabled);
            State.Settings.Save();
            State.Device.NotePattern(slot);
            if (both) State.Bed.NotePattern(slot);
            State.NotePrepared(slot);
            _bedTargetsUnknown = false;
            UpdatePreview();
            if (res.Warnings.Count > 0)
                DarkDialog.Show(FindForm(), "Written with warnings",
                    "The controllers accepted the profile but some values read back differently (they may round them):\n\n" + string.Join("\n", res.Warnings.Take(12)),
                    DialogTone.Warning, ["OK"]);
            else
                State.SetStatus($"Pattern {slot} written" + (both ? " to both controllers" : "") + (verify && (!both || bedVerify) ? " and verified" : "")
                    + (single ? "; bed targets saved in ReflowLink" : ""), StatusKind.Success);
        }

        private async Task ReadHoldback(ControllerChannel channel) {
            var (ok, value) = await State.RunOnAsync(channel, $"Reading {channel.Name} holdback", (d, progress, ct) => d.ReadHoldback());
            if (!ok) return;
            (channel.IsBed ? _bedHoldback : _holdback).Load(value);
            State.NoteHoldback(channel.IsBed, value);
            State.SetStatus($"{channel.Name} holdback is {value:0.#} °C", StatusKind.Success);
        }

        private async Task WriteHoldback(ControllerChannel channel) {
            var box = channel.IsBed ? _bedHoldback : _holdback;
            if (!box.IsValid || box.Number is not double value) {
                DarkDialog.Error(FindForm(), "Check the holdback", ReflowProfile.HoldbackRangeMessage);
                return;
            }
            // Holdback is one setting for every pattern, so it also changes a program that's running now.
            bool running = channel.Device.Last?.State is ProgramState.Running or ProgramState.Hold;
            if (running && !DarkDialog.Confirm(FindForm(), $"Change the {channel.Name} holdback during a run?",
                    $"The {channel.Name} controller is running a program. The new holdback ({value:0.#} °C) applies to it straight away.",
                    "Write", "Cancel"))
                return;
            var (ok, stored) = await State.RunOnAsync(channel, $"Writing {channel.Name} holdback", (d, progress, ct) => d.WriteHoldback(value));
            if (!ok) return;
            State.NoteHoldback(channel.IsBed, stored);
            State.SetStatus($"{channel.Name} holdback set to {stored:0.#} °C for all its patterns", StatusKind.Success);
        }

        public override bool HandleShortcut(Keys keys) {
            switch (keys) {
                case Keys.Control | Keys.S: SaveProfile(false); return true;
                case Keys.Control | Keys.Shift | Keys.S: SaveProfile(true); return true;
                case Keys.Control | Keys.O: OpenProfile(); return true;
                case Keys.Control | Keys.N: ShowNewMenu(); return true;
            }
            return false;
        }

        public bool ConfirmClose() => ConfirmDiscard();

        public override void OnShown() {
            UpdatePreview();
            if (_startNote == null) return;
            State.SetStatus(_startNote, StatusKind.Warning);
            _startNote = null;
        }
    }
}
