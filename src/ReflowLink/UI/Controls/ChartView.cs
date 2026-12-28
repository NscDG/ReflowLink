// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace ReflowLink.UI.Controls {
    public sealed class ChartSeries {
        public string Name;
        public Color Color;
        public float Width = 2f;
        public bool Dashed;
        public bool FillArea;
        /// <summary>Drawn in the colour of the temperature it shows (<see cref="Theme.Glow"/>) instead of <see cref="Color"/>.</summary>
        public bool Glow;
        /// <summary>Plot against the right-hand 0..100 % axis.</summary>
        public bool Secondary;
        public bool Visible = true;
        /// <summary>Switched off by clicking its legend entry (separate from <see cref="Visible"/>, which the page controls).</summary>
        public bool Hidden;
        public bool ShowInLegend = true;
        public string Unit = "°C";
        public string Format = "0.0";
        /// <summary>Points must be added in increasing X order.</summary>
        public readonly List<PointD> Points = [];
        /// <summary>X of the last reading before each interruption: nothing is drawn from there to the next one.</summary>
        public readonly List<double> Gaps = [];

        /// <summary>The readings are interrupted here: what comes next isn't joined to what's there.</summary>
        public void Interrupt() {
            if (Points.Count == 0) return;
            double last = Points[Points.Count - 1].X;
            if (Gaps.Count == 0 || Gaps[Gaps.Count - 1] != last) Gaps.Add(last);
        }

        public void Clear() {
            Points.Clear();
            Gaps.Clear();
        }
    }

    public struct PointD(double x, double y) {
        public double X = x, Y = y;
    }

    public sealed class ChartMarker {
        public double X;
        public string Label;
        public Color Color = Theme.TextFaint;
    }

    /// <summary>One step of the program, shown in the strip above the plot.</summary>
    public sealed class ChartStep(double from, double to) {
        public double XFrom { get; } = from;
        public double XTo { get; } = to;
    }

    /// <summary>Shaded time range, used to point at part of a curve.</summary>
    public sealed class ChartBand {
        public double XFrom, XTo;
        public string Label;
        public Color Color = Theme.Accent;
        /// <summary>
        /// Named once in the legend (one entry per label, click it to hide those bands) and at the cursor, instead of being
        /// written on the band. For bands that come back many times, which would fill the chart with text.
        /// </summary>
        public bool InLegend;
    }

    /// <summary>Which values the legend shows next to the names.</summary>
    public enum LegendValues {
        /// <summary>Only those under the cursor.</summary>
        AtCursor,
        /// <summary>Those under the cursor, or else the ones at <see cref="ChartView.NowX"/>.</summary>
        Current,
    }

    /// <summary>
    /// Time/temperature chart. The legend doubles as the read-out: it shows each curve's value under the cursor, so nothing
    /// ever covers the curves.
    /// </summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public class ChartView : Control {
        private int? _mouseX;

        /// <summary>One legend entry: a curve, or a kind of band (by its label).</summary>
        private sealed class LegendItem {
            public ChartSeries Series;
            public string Band;
            public Color BandColor;
            public Rectangle Bounds;
            public int NameWidth;
        }

        private List<LegendItem> _legend = [];
        private Rectangle _plot;
        private readonly HashSet<string> _hiddenBands = [];

        public ChartView() {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            BackColor = Theme.Surface;
            Font = Theme.Small;
        }

        public readonly List<ChartSeries> Series = [];
        public readonly List<ChartMarker> Markers = [];
        public readonly List<ChartBand> Bands = [];
        /// <summary>Steps of the program; empty for a chart without them.</summary>
        public readonly List<ChartStep> Steps = [];

        /// <summary>Step the program is in (1-based); 0 when none is running.</summary>
        public int CurrentStep { get; set; }

        public double? XMin { get; set; }
        public double? XMax { get; set; }
        /// <summary>X shown as 0:00 on the time axis.</summary>
        public double XOrigin { get; set; }
        /// <summary>X of the latest reading, for <see cref="LegendValues.Current"/>.</summary>
        public double? NowX { get; set; }
        public LegendValues LegendValues { get; set; }
        /// <summary>Minimum span of the X axis in seconds.</summary>
        public double MinXSpan { get; set; } = 60;
        public double YMinFloor { get; set; } = 0;
        public double YMaxMinimum { get; set; } = 100;
        /// <summary>Horizontal limit line (e.g. maximum temperature).</summary>
        public double? LimitLine { get; set; }
        public string LimitLabel { get; set; } = "";
        public bool ShowSecondaryAxis { get; set; } = true;
        public string EmptyText { get; set; } = "No data yet";
        public bool ShowLegend { get; set; } = true;

        /// <summary>Drawn: shown by the page and not switched off in the legend.</summary>
        private static bool Drawn(ChartSeries s) => s.Visible && !s.Hidden;

        private bool BandShown(ChartBand band) => !band.InLegend || !_hiddenBands.Contains(band.Label ?? "");

        /// <summary>Lays the legend out from left to right, wrapping onto more rows when it doesn't fit.</summary>
        private List<LegendItem> LayoutLegend(int left, int right) {
            var items = new List<LegendItem>();
            for (int si = Series.Count - 1; si >= 0; si--)
                if (Series[si].ShowInLegend && Series[si].Visible) items.Add(new LegendItem { Series = Series[si] });
            // Each kind of band once, once there is one.
            foreach (var band in Bands) {
                if (!band.InLegend || string.IsNullOrEmpty(band.Label) || items.Any(i => i.Band == band.Label)) continue;
                items.Add(new LegendItem { Band = band.Label, BandColor = band.Color });
            }
            int x = left, row = 0, rowH = Theme.S(21);
            foreach (var item in items) {
                item.NameWidth = Theme.TextWidth(item.Series?.Name ?? item.Band, Font);
                // Room for the widest value, so the entries don't shift while the numbers change.
                int value = item.Series == null ? 0 : Theme.S(6) + Theme.TextWidth(item.Series.Secondary ? "100 %" : "888.8 °C", Theme.SmallBold);
                int w = Theme.S(20) + item.NameWidth + value;
                if (x > left && x + w > right) {
                    row++;
                    x = left;
                }
                item.Bounds = new Rectangle(x, row * rowH, w, rowH);
                x += w + Theme.S(16);
            }
            return items;
        }

        protected override void OnMouseClick(MouseEventArgs e) {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            foreach (var item in _legend) {
                if (!item.Bounds.Contains(e.Location)) continue;
                if (item.Series != null) item.Series.Hidden = !item.Series.Hidden;
                else if (!_hiddenBands.Remove(item.Band)) _hiddenBands.Add(item.Band);
                Invalidate();
                return;
            }
        }

        public static string FormatTime(double s) {
            int t = (int)Math.Round(Math.Abs(s));
            string sign = s < 0 && t > 0 ? "−" : "";
            return sign + (t >= 3600 ? $"{t / 3600}:{t / 60 % 60:00}:{t % 60:00}" : $"{t / 60}:{t % 60:00}");
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            base.OnMouseMove(e);
            int? x = _plot.Contains(e.Location) ? e.X : null;
            Cursor = _legend.Any(i => i.Bounds.Contains(e.Location)) ? Cursors.Hand : Cursors.Default;
            if (x == _mouseX) return;
            _mouseX = x;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _mouseX = null; Invalidate(); }

        private void DataRange(out double xmin, out double xmax, out double ymin, out double ymax, out bool any) {
            xmin = double.MaxValue; xmax = double.MinValue; ymin = double.MaxValue; ymax = double.MinValue; any = false;
            foreach (var s in Series) {
                if (!Drawn(s) || s.Points.Count == 0) continue;
                any = true;
                xmin = Math.Min(xmin, s.Points[0].X);
                xmax = Math.Max(xmax, s.Points[s.Points.Count - 1].X);
            }
            if (!any) { xmin = 0; xmax = MinXSpan; }
            if (XMin.HasValue) xmin = XMin.Value;
            if (XMax.HasValue) xmax = XMax.Value;
            if (xmax - xmin < MinXSpan) xmax = xmin + MinXSpan;

            foreach (var s in Series) {
                if (!Drawn(s) || s.Secondary) continue;
                int i0 = LowerBound(s.Points, xmin);
                if (i0 > 0) i0--;
                for (int i = i0; i < s.Points.Count; i++) {
                    var p = s.Points[i];
                    ymin = Math.Min(ymin, p.Y);
                    ymax = Math.Max(ymax, p.Y);
                    if (p.X > xmax) break;
                }
            }
            if (ymin == double.MaxValue) { ymin = YMinFloor; ymax = YMaxMinimum; }
            ymin = Math.Min(ymin, YMinFloor);
            ymax = Math.Max(ymax * 1.06 + 2, YMaxMinimum);
            if (LimitLine.HasValue && ymax > LimitLine.Value * 0.8) ymax = Math.Max(ymax, LimitLine.Value * 1.04);
        }

        private static int LowerBound(List<PointD> pts, double x) {
            int lo = 0, hi = pts.Count;
            while (lo < hi) {
                int mid = (lo + hi) / 2;
                if (pts[mid].X < x) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        /// <summary>
        /// Value of a curve at <paramref name="x"/>: the nearest reading, or a point on the line for a planned curve. Null
        /// outside the curve and in its gaps (a reading may be up to <paramref name="reach"/> away).
        /// </summary>
        private static double? ValueAt(ChartSeries s, double x, double reach) {
            var pts = s.Points;
            if (pts.Count == 0) return null;
            int i = LowerBound(pts, x);
            if (i == 0) return pts[0].X - x <= reach ? pts[0].Y : null;
            if (i == pts.Count) return x - pts[i - 1].X <= reach ? pts[i - 1].Y : null;
            PointD a = pts[i - 1], b = pts[i];
            if (s.Dashed && b.X > a.X) return a.Y + (b.Y - a.Y) * (x - a.X) / (b.X - a.X);
            var near = x - a.X < b.X - x ? a : b;
            return Math.Abs(near.X - x) > reach && s.Gaps.Contains(a.X) ? null : near.Y;
        }

        private static double NiceStep(double range, int targetTicks) {
            double raw = range / Math.Max(1, targetTicks);
            double mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
            double n = raw / mag;
            double nice = n < 1.5 ? 1 : n < 3 ? 2 : n < 7 ? 5 : 10;
            return nice * mag;
        }

        private static double NiceTimeStep(double range, int targetTicks) {
            double raw = range / Math.Max(1, targetTicks);
            const double day = 86400;
            foreach (double step in new[] { 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 14400, 21600, 43200, day }) if (step >= raw) return step;
            return Math.Ceiling(raw / day) * day;
        }

        protected override void OnPaint(PaintEventArgs e) => Draw(e.Graphics, _mouseX);

        private void Draw(Graphics g, int? mouseX) {
            g.Clear(BackColor);
            Theme.HighQuality(g);

            DataRange(out double xmin, out double xmax, out double ymin, out double ymax, out bool any);
            double yStep = NiceStep(ymax - ymin, Math.Max(3, Height / Theme.S(64)));
            ymax = Math.Ceiling(ymax / yStep) * yStep;
            ymin = Math.Floor(ymin / yStep) * yStep;

            int left = Theme.S(48), right = ShowSecondaryAxis ? Theme.S(44) : Theme.S(8), bottom = Theme.S(24);
            _legend = ShowLegend ? LayoutLegend(0, Width) : [];
            int legendH = _legend.Count == 0 ? 0 : _legend.Max(l => l.Bounds.Bottom) + Theme.S(8);
            int stripH = Steps.Count > 0 ? Theme.S(20) : 0;
            int top = legendH + stripH + Theme.S(4);
            var plot = _plot = new Rectangle(left, top, Math.Max(10, Width - left - right), Math.Max(10, Height - top - bottom));

            float X(double x) => (float)(plot.Left + (x - xmin) / (xmax - xmin) * plot.Width);
            float Y(double y) => (float)(plot.Bottom - (y - ymin) / (ymax - ymin) * plot.Height);
            float Y2(double y) => (float)(plot.Bottom - y / 100.0 * plot.Height);

            // Cursor: its time stands in the place of the axis labels around it.
            double? hover = any && mouseX is int pointer && pointer >= plot.Left && pointer <= plot.Right ? xmin + (pointer - plot.Left) / (double)plot.Width * (xmax - xmin) : null;
            string tag = hover is double at ? CursorText(at) : null;
            var tagRect = tag == null ? Rectangle.Empty : CursorRect(plot, tag, mouseX.Value);

            // Grid, with the unit on the top label of each axis
            using (var grid = new Pen(Theme.Grid)) {
                for (double y = ymin; y <= ymax + 1e-9; y += yStep) {
                    float py = Y(y);
                    g.DrawLine(grid, plot.Left, py, plot.Right, py);
                    string label = y.ToString("0", CultureInfo.InvariantCulture) + (y > ymax - yStep / 2 ? " °C" : "");
                    TextRenderer.DrawText(g, label, Font, new Rectangle(0, (int)py - Theme.S(9), left - Theme.S(8), Theme.S(18)), Theme.TextFaint, Theme.RightMiddle);
                }
                if (ShowSecondaryAxis)
                    for (int p = 0; p <= 100; p += 25)
                        TextRenderer.DrawText(g, p == 100 ? "100 %" : p.ToString(CultureInfo.InvariantCulture), Font,
                            new Rectangle(plot.Right + Theme.S(8), (int)Y2(p) - Theme.S(9), right - Theme.S(8), Theme.S(18)), Theme.TextFaint, Theme.LeftMiddle);

                double xStep = NiceTimeStep(xmax - xmin, Math.Max(2, plot.Width / Theme.S(92)));
                for (double x = XOrigin + Math.Ceiling((xmin - XOrigin) / xStep - 1e-9) * xStep; x <= xmax + 1e-9; x += xStep) {
                    float px = X(x);
                    if (Steps.Count == 0) g.DrawLine(grid, px, plot.Top, px, plot.Bottom);
                    else g.DrawLine(grid, px, plot.Bottom, px, plot.Bottom + Theme.S(3));
                    string time = FormatTime(x - XOrigin);
                    int half = Theme.TextWidth(time, Font) / 2 + Theme.S(4);
                    if (tag != null && px + half > tagRect.Left && px - half < tagRect.Right) continue;
                    TextRenderer.DrawText(g, time, Font, new Rectangle((int)px - Theme.S(50), plot.Bottom + Theme.S(5), Theme.S(100), Theme.S(18)), Theme.TextFaint, Theme.CenterMiddle);
                }
            }
            DrawSteps(g, plot, xmin, xmax, X);

            // Bands
            foreach (var band in Bands) {
                if (!BandShown(band)) continue;
                double from = Math.Max(xmin, band.XFrom), to = Math.Min(xmax, band.XTo);
                if (to <= from) continue;
                var rect = new RectangleF(X(from), plot.Top, X(to) - X(from), plot.Height);
                using (var b = new SolidBrush(Theme.WithAlpha(band.Color, 34))) g.FillRectangle(b, rect);
                if (!band.InLegend && !string.IsNullOrEmpty(band.Label))
                    TextRenderer.DrawText(g, band.Label, Theme.SmallBold, new Rectangle((int)rect.Left + Theme.S(6), plot.Top + Theme.S(4), Math.Max(Theme.S(70), (int)rect.Width - Theme.S(8)), Theme.S(18)),
                        Theme.Blend(band.Color, Theme.Text, 0.35f), Theme.LeftMiddle);
            }

            // Limit line
            if (LimitLine is double limit && limit <= ymax && limit >= ymin) {
                float ly = Y(limit);
                using (var pen = new Pen(Theme.WithAlpha(Theme.Red, 170), 1f) { DashStyle = DashStyle.Dash })
                    g.DrawLine(pen, plot.Left, ly, plot.Right, ly);
                if (!string.IsNullOrEmpty(LimitLabel))
                    TextRenderer.DrawText(g, LimitLabel, Font, new Rectangle(plot.Left + Theme.S(6), (int)ly - Theme.S(18), plot.Width - Theme.S(12), Theme.S(16)), Theme.Red, Theme.RightMiddle);
            }

            // Markers
            foreach (var m in Markers) {
                if (m.X < xmin || m.X > xmax) continue;
                float mx = X(m.X);
                using (var pen = new Pen(Theme.WithAlpha(m.Color, 150)) { DashStyle = DashStyle.Dot }) g.DrawLine(pen, mx, plot.Top, mx, plot.Bottom);
                if (string.IsNullOrEmpty(m.Label)) continue;
                // Near the right edge the text goes to the left of its line.
                int w = Theme.TextWidth(m.Label, Font) + 2, x = (int)mx + Theme.S(5);
                if (x + w > plot.Right) x = (int)mx - Theme.S(5) - w;
                TextRenderer.DrawText(g, m.Label, Font, new Rectangle(x, plot.Bottom - Theme.S(20), w, Theme.S(18)), m.Color, Theme.LeftMiddle);
            }

            // Series
            using (var oldClip = g.Clip) {
                g.SetClip(new Rectangle(plot.Left, plot.Top - 2, plot.Width + 1, plot.Height + 3));
                foreach (var s in Series) {
                    if (!Drawn(s) || s.Points.Count == 0) continue;
                    using Brush line = s.Glow ? Theme.GlowBrush(plot.Top, plot.Bottom, ymax, ymin) : new SolidBrush(s.Color);
                    using var pen = new Pen(line, Theme.Sf(s.Width)) { LineJoin = LineJoin.Round };
                    if (s.Dashed) pen.DashPattern = [4f, 3f];
                    foreach (var pts in Pieces(s, xmin, xmax, plot.Width, s.Secondary ? Y2 : Y, X)) {
                        if (pts.Count == 1) pts.Add(new PointF(pts[0].X + 0.5f, pts[0].Y));
                        if (s.FillArea) {
                            PointF[] poly = [.. pts, new(pts[pts.Count - 1].X, plot.Bottom), new(pts[0].X, plot.Bottom)];
                            using Brush fill = s.Glow ? Theme.GlowBrush(plot.Top, plot.Bottom, ymax, ymin, 38) : new SolidBrush(Theme.WithAlpha(s.Color, 26));
                            g.FillPolygon(fill, poly);
                        }
                        g.DrawLines(pen, pts.ToArray());
                    }
                }
                g.Clip = oldClip;
            }

            if (!any) TextRenderer.DrawText(g, EmptyText, Theme.Body, plot, Theme.TextFaint, Theme.CenterMiddle);

            // A line, a dot on each curve and the time; the values are in the legend.
            double reach = (xmax - xmin) * 0.02;
            if (hover is double hx) DrawCursor(g, plot, hx, reach, mouseX.Value, tag, tagRect, Y, Y2);
            DrawLegend(g, hover ?? (LegendValues == LegendValues.Current ? NowX : null), hover.HasValue, reach);
        }

        /// <summary>
        /// The program's steps as a strip above the plot, lined up with the time axis: done steps filled, the current one
        /// bright, the rest outlined. Without a running program they're all the same.
        /// </summary>
        private void DrawSteps(Graphics g, Rectangle plot, double xmin, double xmax, Func<double, float> x) {
            if (Steps.Count == 0) return;
            int h = Theme.S(15), top = plot.Top - h - Theme.S(4);
            for (int i = 0; i < Steps.Count; i++) {
                double from = Math.Max(xmin, Steps[i].XFrom), to = Math.Min(xmax, Steps[i].XTo);
                if (to <= from) continue;
                float a = x(from), b = x(to);
                if (Steps[i].XFrom >= xmin && i > 0)
                    using (var pen = new Pen(Theme.Blend(Theme.Grid, Theme.BorderStrong, 0.35f)))
                        g.DrawLine(pen, a, plot.Top, a, plot.Bottom);
                var r = new RectangleF(a + 0.5f, top + 0.5f, Math.Max(1, b - a - Theme.S(2)), h - 1);
                bool current = i + 1 == CurrentStep, done = CurrentStep > 0 && i + 1 < CurrentStep, ahead = CurrentStep > 0 && !current && !done;
                using (var p = Theme.Rounded(r, Theme.Sf(2))) {
                    if (ahead) using (var pen = new Pen(Theme.Border)) g.DrawPath(pen, p);
                    else using (var fill = new SolidBrush(current ? Theme.Text : Theme.Button)) g.FillPath(fill, p);
                }
                string label = (i + 1).ToString(CultureInfo.InvariantCulture);
                if (r.Width >= Theme.TextWidth(label, Theme.SmallBold) + 2)
                    TextRenderer.DrawText(g, label, Theme.SmallBold, Rectangle.Round(r), current ? Theme.Sidebar : ahead ? Theme.TextFaint : Theme.TextDim, Theme.CenterMiddle);
            }
        }

        /// <summary>The time under the cursor, and what a heater was waiting for at that moment.</summary>
        private string CursorText(double x) =>
            string.Join(", ", new[] { FormatTime(x - XOrigin) }.Concat(Bands.Where(b => b.InLegend && BandShown(b) && x >= b.XFrom && x <= b.XTo).Select(b => b.Label).Distinct()));

        private static Rectangle CursorRect(Rectangle plot, string text, int px) {
            int w = Theme.TextWidth(text, Theme.SmallBold) + Theme.S(14);
            return new Rectangle(Math.Max(plot.Left, Math.Min(plot.Right - w, px - w / 2)), plot.Bottom + Theme.S(3), w, Theme.S(20));
        }

        private void DrawCursor(Graphics g, Rectangle plot, double hx, double reach, int px, string tag, Rectangle tagRect, Func<double, float> y, Func<double, float> y2) {
            using (var pen = new Pen(Theme.WithAlpha(Theme.Text, 90))) g.DrawLine(pen, px, plot.Top, px, plot.Bottom);
            float d = Theme.Sf(7);
            foreach (var s in Series) {
                if (!Drawn(s) || !s.ShowInLegend || ValueAt(s, hx, reach) is not double v) continue;
                float py = s.Secondary ? y2(v) : y(v);
                using var b = new SolidBrush(s.Glow ? Theme.Glow(v) : s.Color);
                g.FillEllipse(b, px - d / 2, py - d / 2, d, d);
            }
            using (var p = Theme.Rounded(tagRect, Theme.Sf(3)))
            using (var b = new SolidBrush(Theme.Text))
                g.FillPath(b, p);
            TextRenderer.DrawText(g, tag, Theme.SmallBold, tagRect, Theme.Sidebar, Theme.CenterMiddle);
        }

        /// <summary>The legend, with the values at <paramref name="x"/>. Click an entry to hide or show its curve (or its bands).</summary>
        private void DrawLegend(Graphics g, double? x, bool hovering, double reach) {
            foreach (var item in _legend) {
                var r = item.Bounds;
                int cy = r.Top + r.Height / 2, sw = Theme.S(14);
                bool shown = item.Series != null ? !item.Series.Hidden : !_hiddenBands.Contains(item.Band);
                bool active = item.Series == null && hovering && x is double at && Bands.Any(b => b.Label == item.Band && at >= b.XFrom && at <= b.XTo);
                if (item.Series == null) {
                    var swatch = new Rectangle(r.Left, cy - Theme.S(6), sw, Theme.S(12));
                    using var b = new SolidBrush(Theme.WithAlpha(shown ? item.BandColor : Theme.TextDisabled, active ? 170 : 80));
                    g.FillRectangle(b, swatch);
                } else {
                    var s = item.Series;
                    using Brush brush = shown && s.Glow ? GlowSwatch(r.Left, sw) : new SolidBrush(shown ? s.Color : Theme.TextDisabled);
                    using var pen = new Pen(brush, Theme.Sf(2.5f));
                    if (s.Dashed) pen.DashPattern = [1.6f, 1f];
                    g.DrawLine(pen, r.Left, cy, r.Left + sw, cy);
                }
                int tx = r.Left + Theme.S(20);
                TextRenderer.DrawText(g, item.Series?.Name ?? item.Band, Font, new Rectangle(tx, r.Top, item.NameWidth + 1, r.Height),
                    !shown ? Theme.TextDisabled : active ? Theme.Text : Theme.TextDim, Theme.LeftMiddle);
                if (!shown) {
                    using var strike = new Pen(Theme.TextDisabled);
                    g.DrawLine(strike, tx, cy, tx + item.NameWidth, cy);
                } else if (item.Series != null && x is double vx && ValueAt(item.Series, vx, reach) is double v) {
                    int vl = tx + item.NameWidth + Theme.S(6);
                    TextRenderer.DrawText(g, $"{v.ToString(item.Series.Format, CultureInfo.InvariantCulture)} {item.Series.Unit}", Theme.SmallBold,
                        new Rectangle(vl, r.Top, r.Right - vl + Theme.S(4), r.Height), Theme.Text, Theme.LeftMiddle);
                }
            }
        }

        /// <summary>Short sample of a glowing curve, cold to hot, for the legend.</summary>
        internal static LinearGradientBrush GlowSwatch(int left, int width) =>
            new(new PointF(left - 1, 0), new PointF(left + width + 1, 0), Color.White, Color.White) {
                InterpolationColors = new ColorBlend(4) {
                    Positions = [0f, 0.35f, 0.7f, 1f],
                    Colors = [Theme.Glow(45), Theme.Glow(140), Theme.Glow(190), Theme.Glow(250)],
                },
            };

        /// <summary>The visible part of a curve in screen space: in one piece, or in several where the readings were interrupted.</summary>
        private static IEnumerable<List<PointF>> Pieces(ChartSeries s, double xmin, double xmax, int width, Func<double, float> y, Func<double, float> x) {
            var pts = s.Points;
            int from = LowerBound(pts, xmin), to = LowerBound(pts, xmax);
            if (from > 0) from--;
            if (to < pts.Count) to++;
            foreach (double gap in s.Gaps) {
                int last = LowerBound(pts, gap);
                if (last < from || last + 1 >= to || pts[last].X != gap) continue;
                yield return Project(s, from, last + 1, width, y, x);
                from = last + 1;
            }
            if (from < to) yield return Project(s, from, to, width, y, x);
        }

        /// <summary>Projects the points from <paramref name="i0"/> up to <paramref name="i1"/> to screen space, decimating to min/max per pixel column.</summary>
        private static List<PointF> Project(ChartSeries s, int i0, int i1, int width, Func<double, float> y, Func<double, float> x) {
            var pts = s.Points;
            var res = new List<PointF>();
            if (i1 - i0 <= width * 2 || s.Dashed) {
                for (int i = i0; i < i1; i++) res.Add(new PointF(x(pts[i].X), y(pts[i].Y)));
                return res;
            }
            int col = int.MinValue;
            double mn = 0, mxv = 0, first = 0, last = 0;
            for (int i = i0; i < i1; i++) {
                int c = (int)x(pts[i].X);
                if (c != col) {
                    if (col != int.MinValue) Flush(res, col, first, mn, mxv, last, y);
                    col = c; mn = mxv = first = last = pts[i].Y;
                } else {
                    if (pts[i].Y < mn) mn = pts[i].Y;
                    if (pts[i].Y > mxv) mxv = pts[i].Y;
                    last = pts[i].Y;
                }
            }
            if (col != int.MinValue) Flush(res, col, first, mn, mxv, last, y);
            return res;
        }

        private static void Flush(List<PointF> res, int col, double first, double mn, double mx, double last, Func<double, float> y) {
            res.Add(new PointF(col, y(first)));
            if (mn != first && mn != last) res.Add(new PointF(col, y(mn)));
            if (mx != first && mx != last) res.Add(new PointF(col, y(mx)));
            if (last != first) res.Add(new PointF(col, y(last)));
        }

        /// <summary>Renders the chart into a bitmap (for PNG export), without the cursor.</summary>
        public Bitmap Snapshot() {
            var bmp = new Bitmap(Math.Max(1, Width), Math.Max(1, Height));
            using (var g = Graphics.FromImage(bmp)) Draw(g, null);
            return bmp;
        }
    }
}
