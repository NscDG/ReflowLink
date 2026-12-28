// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace ReflowLink.UI.Controls {
    /// <summary>
    /// The read-outs of one heater, or of the program, like the front panel of a controller: the value that matters most in
    /// large figures with a bar below it, and the values that belong to it on the right.
    /// </summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class Faceplate : ThemedControl {
        /// <summary>One line on the right: a label and its value.</summary>
        public sealed class Line {
            private readonly Faceplate _owner;
            private string _value = "—";
            private Color _color = Theme.Text;
            private bool _shown = true;

            internal Line(Faceplate owner, string label) {
                _owner = owner;
                Label = label;
            }

            public string Label { get; }
            public string Value { get => _value; set { if (_value == value) return; _value = value; _owner.Invalidate(); } }
            public Color Color { get => _color; set { if (_color == value) return; _color = value; _owner.Invalidate(); } }

            /// <summary>A line that's off takes no room.</summary>
            public bool Shown {
                get => _shown;
                set {
                    if (_shown == value) return;
                    _shown = value;
                    (_owner.Parent as FaceplateBand)?.Align();
                    _owner.Invalidate();
                }
            }
        }

        private const string Digits = "0123456789";
        private readonly List<Line> _lines = [];
        private bool _stale;
        private string _status = "", _value = "—", _unit, _barText = "";
        private Color _statusColor = Theme.TextFaint, _valueColor = Theme.Text, _barTextColor = Theme.TextFaint;
        private double? _bar;
        private int _slots = 3;

        public Faceplate(string caption, string unit, Color key) {
            Text = caption;
            _unit = unit;
            Key = key;
        }

        /// <summary>Colour of this heater's curve on the chart, shown next to the caption; empty for none.</summary>
        public Color Key { get; }

        /// <summary>The curve is drawn in the colours of its temperature (see <see cref="Theme.Glow"/>), and so is its key.</summary>
        public bool GlowKey { get; set; }

        public Line Add(string label) {
            var line = new Line(this, label);
            _lines.Add(line);
            return line;
        }

        /// <summary>Main value ("186.3", "2:43", or a dash).</summary>
        public string Value { get => _value; set { if (_value == value) return; _value = value; Invalidate(); } }
        public Color ValueColor { get => _valueColor; set { if (_valueColor == value) return; _valueColor = value; Invalidate(); } }
        public string Unit { get => _unit; set { if (_unit == value) return; _unit = value; Invalidate(); } }

        /// <summary>Fill of the bar (0..1); null for an empty one.</summary>
        public double? Bar { get => _bar; set { if (_bar == value) return; _bar = value; Invalidate(); } }
        /// <summary>Line below the bar that says what it shows.</summary>
        public string BarText { get => _barText; set { if (_barText == value) return; _barText = value; Invalidate(); } }
        public Color BarTextColor { get => _barTextColor; set { if (_barTextColor == value) return; _barTextColor = value; Invalidate(); } }

        /// <summary>The values are the last ones that were read, not current ones: they're all greyed out.</summary>
        public bool Stale { get => _stale; set { if (_stale == value) return; _stale = value; Invalidate(); } }

        private Color Tone(Color color) => _stale ? Theme.TextDisabled : color;

        /// <summary>Sets the state shown next to the caption.</summary>
        public void SetStatus(string text, Color color) {
            if (_status == text && _statusColor == color) return;
            _status = text;
            _statusColor = color;
            Invalidate();
        }

        internal int ShownLines => _lines.Count(l => l.Shown);

        /// <summary>Lines the plates next to each other make room for, so that theirs line up.</summary>
        internal int Slots { get => _slots; set { if (_slots == value) return; _slots = value; Invalidate(); } }

        private static int CaptionHeight => Theme.Heading.Height;
        private static int BodyHeight => Theme.Readout.Height - Theme.S(4) + Theme.S(4 + 6) + Theme.Small.Height;

        /// <summary>Height every faceplate has (it follows from the fonts, so it also fits with other fonts or scalings).</summary>
        public static int PlateHeight => Theme.S(14) + CaptionHeight + Theme.S(6) + Math.Max(BodyHeight, 4 * (Theme.Body.Height + Theme.S(3))) + Theme.S(14);

        /// <summary>Widths of the characters of a number: every digit gets the same, so it doesn't move while its digits change.</summary>
        private static int[] Cells(string text, Font font) {
            int digit = Digits.Max(d => Theme.TextWidth(d.ToString(), font));
            return [.. text.Select(c => Digits.IndexOf(c) >= 0 ? digit : Theme.TextWidth(c.ToString(), font))];
        }

        private static float Ascent(Font f) => f.FontFamily.GetCellAscent(f.Style) / (float)f.FontFamily.GetLineSpacing(f.Style) * f.Height;

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Theme.HighQuality(g);
            int pad = Theme.S(18), right = Width - pad, y = Theme.S(14);

            // Caption with the key of its curve, and the state
            int x = pad;
            if (Key != Color.Empty) {
                int kw = Theme.S(14), ky = y + CaptionHeight / 2;
                using Brush brush = GlowKey ? ChartView.GlowSwatch(x, kw) : new SolidBrush(Key);
                using var pen = new Pen(brush, Theme.Sf(3));
                g.DrawLine(pen, x, ky, x + kw, ky);
                x += kw + Theme.S(8);
            }
            TextRenderer.DrawText(g, Text, Theme.Heading, new Rectangle(x, y, right - x, CaptionHeight), Theme.Text, Theme.LeftMiddle);
            if (_status.Length > 0) {
                int free = right - x - Theme.TextWidth(Text, Theme.Heading) - Theme.S(16);
                int w = Math.Min(free, Theme.TextWidth(_status, Theme.Small) + 1);
                TextRenderer.DrawText(g, _status, Theme.Small, new Rectangle(right - w, y, w, CaptionHeight), _statusColor, Theme.LeftMiddle);
                int dot = Theme.S(7);
                using var b = new SolidBrush(_statusColor);
                g.FillEllipse(b, right - w - dot - Theme.S(6), y + (CaptionHeight - dot) / 2f, dot, dot);
            }
            y += CaptionHeight + Theme.S(6);

            // Main value and its bar
            const TextFormatFlags figure = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoClipping | TextFormatFlags.HorizontalCenter;
            int inner = right - pad, gap = Theme.S(22);
            int left = Math.Max((int)(inner * 0.44f), Theme.TextWidth("888.8", Theme.Readout) + Theme.S(28));
            int unitW = Theme.S(5) + Theme.TextWidth(_unit, Theme.Body);
            var font = Theme.Readout;
            var cells = Cells(_value, font);
            if (cells.Sum() + unitW > left + gap - Theme.S(4)) cells = Cells(_value, font = Theme.ReadoutNarrow);
            // Figures and unit stand on one line, whatever their size.
            int top = y - Theme.S(4);
            float baseline = top + Ascent(Theme.Readout);
            int fx = pad;
            for (int i = 0; i < _value.Length; i++) {
                TextRenderer.DrawText(g, _value[i].ToString(), font, new Rectangle(fx, (int)Math.Round(baseline - Ascent(font)), cells[i], font.Height), Tone(_valueColor), figure);
                fx += cells[i];
            }
            TextRenderer.DrawText(g, _unit, Theme.Body, new Rectangle(fx + Theme.S(5), (int)Math.Round(baseline - Ascent(Theme.Body)), unitW, Theme.Body.Height), Theme.TextFaint, Theme.LeftMiddle);
            int by = top + Theme.Readout.Height + Theme.S(2), bh = Theme.S(4);
            using (var b = new SolidBrush(Theme.Input)) g.FillRectangle(b, pad, by, left, bh);
            if (_bar is double v && v > 0) {
                using var b = new SolidBrush(Tone(_valueColor));
                g.FillRectangle(b, pad, by, (float)(left * Math.Min(1, v)), bh);
            }
            TextRenderer.DrawText(g, _barText, Theme.Small, new Rectangle(pad, by + bh + Theme.S(4), left, Theme.Small.Height), Tone(_barTextColor), Theme.LeftMiddle);

            // The values that go with it
            int lx = pad + left + gap, lw = right - lx;
            int lh = Math.Min(Theme.S(27), (Height - y - Theme.S(14)) / Math.Max(1, _slots));
            foreach (var line in _lines) {
                if (!line.Shown) continue;
                int vw = Theme.TextWidth(line.Value, Theme.BodyBold) + 1;
                TextRenderer.DrawText(g, line.Label, Theme.Body, new Rectangle(lx, y, Math.Max(0, lw - vw - Theme.S(6)), lh), Theme.TextFaint, Theme.LeftMiddle);
                TextRenderer.DrawText(g, line.Value, Theme.BodyBold, new Rectangle(lx, y, lw, lh), Tone(line.Color), Theme.RightMiddle);
                y += lh;
            }
        }
    }

    /// <summary>Faceplates next to each other on one panel, divided by thin lines.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class FaceplateBand : LayoutPanel {
        public FaceplateBand(params Faceplate[] plates) {
            BackColor = Theme.Surface;
            Controls.AddRange(plates);
            Align();
        }

        private IEnumerable<Faceplate> Plates => Shown.OfType<Faceplate>();

        /// <summary>Shows or hides a plate; the others share its room.</summary>
        public void Show(Faceplate plate, bool shown) {
            SetShown(plate, shown);
            Align();
            Invalidate();
        }

        /// <summary>Gives every plate the same line height.</summary>
        internal void Align() {
            var plates = Plates.ToList();
            int slots = plates.Count == 0 ? 0 : plates.Max(p => p.ShownLines);
            foreach (var p in plates) p.Slots = Math.Max(3, slots);
        }

        protected override int Arrange(int width, bool apply) {
            int height = Faceplate.PlateHeight;
            if (!apply) return height;
            var plates = Plates.ToList();
            for (int i = 0; i < plates.Count; i++) {
                int x = width * i / plates.Count;
                Place(plates[i], x + 1, 0, width * (i + 1) / plates.Count - x - 1, height);
            }
            return height;
        }

        protected override void OnPaint(PaintEventArgs e) {
            using var pen = new Pen(Theme.Window, Theme.Sf(1));
            foreach (var p in Plates.Skip(1))
                e.Graphics.DrawLine(pen, p.Left - 1, 0, p.Left - 1, Height);
        }
    }

    // =====================================================================================

    /// <summary>Key figures below a chart: each value with its name, in as many columns as fit.</summary>
    /// <param name="minimum">Narrowest a column may get (96-DPI pixels).</param>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class StatStrip(int minimum, params string[] labels) : ThemedControl, IHeightForWidth {
        private readonly (string Label, string Value, Color Color)[] _stats = [.. labels.Select(l => (l, "—", Theme.Text))];
        private readonly int _minimum = Theme.S(minimum);

        /// <summary>Sets a figure (by its position), and its name when that changes too.</summary>
        public void Set(int index, string value, Color? color = null, string label = null) {
            var next = (label ?? _stats[index].Label, value, color ?? Theme.Text);
            if (_stats[index] == next) return;
            _stats[index] = next;
            Invalidate();
        }

        private int ColumnsFor(int width) {
            int fit = Math.Max(1, width / _minimum);
            // Full rows look better than one figure left over: 6 in rows of 3 rather than 5 and 1.
            for (int n = Math.Min(fit, _stats.Length); n > 1; n--)
                if (_stats.Length % n == 0) return n;
            return Math.Min(fit, _stats.Length);
        }

        private static int RowHeight => Theme.Heading.Height + Theme.Small.Height + Theme.S(12);

        public int HeightFor(int width) {
            int columns = ColumnsFor(width);
            return RowHeight * ((_stats.Length + columns - 1) / columns) - Theme.S(12);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            int columns = ColumnsFor(Width), cell = Width / columns;
            for (int i = 0; i < _stats.Length; i++) {
                int x = i % columns * cell, y = i / columns * RowHeight, w = cell - Theme.S(10);
                TextRenderer.DrawText(g, _stats[i].Value, Theme.Heading, new Rectangle(x, y, w, Theme.Heading.Height), _stats[i].Color, Theme.LeftMiddle);
                TextRenderer.DrawText(g, _stats[i].Label, Theme.Small, new Rectangle(x, y + Theme.Heading.Height, w, Theme.Small.Height), Theme.TextFaint, Theme.LeftMiddle);
            }
        }
    }

    /// <summary>A label with its value at the right end of the line.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class InfoRow : ThemedControl {
        private string _value = "—";
        private Color _valueColor = Theme.Text;

        public InfoRow(string label) {
            Text = label;
            Height = Theme.S(26);
        }

        public string Value { get => _value; set { if (_value == value) return; _value = value; Invalidate(); } }
        public Color ValueColor { get => _valueColor; set { if (_valueColor == value) return; _valueColor = value; Invalidate(); } }

        protected override void OnPaint(PaintEventArgs e) {
            // The value is what counts: the label gives way when there isn't room for both.
            int vw = Math.Min(Width - Theme.S(40), Theme.TextWidth(_value, Theme.BodyBold) + 1);
            TextRenderer.DrawText(e.Graphics, Text, Theme.Body, new Rectangle(0, 0, Math.Max(0, Width - vw - Theme.S(10)), Height), Theme.TextFaint, Theme.LeftMiddle);
            TextRenderer.DrawText(e.Graphics, _value, Theme.BodyBold, new Rectangle(Width - vw, 0, vw, Height), _valueColor, Theme.RightMiddle);
        }
    }
}
