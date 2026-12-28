// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ReflowLink.UI {
    /// <summary>
    /// Palette, typography and DPI helpers. The surfaces are neutral greys without a tint, so the only colours on the screen
    /// are the ones that mean something: heat (<see cref="Glow"/>), a state, or the main action.
    /// </summary>
    public static class Theme {
        // Surfaces
        public static readonly Color Window = Color.FromArgb(30, 31, 33);
        public static readonly Color Sidebar = Color.FromArgb(22, 23, 24);
        public static readonly Color Surface = Color.FromArgb(40, 41, 44);
        public static readonly Color SurfaceRaised = Color.FromArgb(51, 53, 57);
        /// <summary>Fields sit below the surface: darker than the panel they're on.</summary>
        public static readonly Color Input = Color.FromArgb(27, 28, 30);
        public static readonly Color InputHover = Color.FromArgb(32, 33, 36);
        public static readonly Color Button = Color.FromArgb(57, 59, 64);
        public static readonly Color ButtonHover = Color.FromArgb(68, 71, 77);
        public static readonly Color ButtonPressed = Color.FromArgb(48, 50, 54);
        public static readonly Color Border = Color.FromArgb(59, 61, 66);
        public static readonly Color BorderStrong = Color.FromArgb(94, 97, 104);
        public static readonly Color Grid = Color.FromArgb(52, 54, 58);

        // Text
        public static readonly Color Text = Color.FromArgb(237, 237, 235);
        public static readonly Color TextDim = Color.FromArgb(184, 186, 190);
        public static readonly Color TextFaint = Color.FromArgb(146, 149, 156);
        public static readonly Color TextDisabled = Color.FromArgb(104, 107, 113);

        // Accents
        public static readonly Color Accent = Color.FromArgb(255, 122, 64);
        public static readonly Color AccentHover = Color.FromArgb(255, 145, 95);
        public static readonly Color AccentPressed = Color.FromArgb(226, 100, 46);
        public static readonly Color Blue = Color.FromArgb(104, 172, 240);
        public static readonly Color Green = Color.FromArgb(88, 201, 140);
        public static readonly Color Yellow = Color.FromArgb(236, 189, 84);
        public static readonly Color Red = Color.FromArgb(238, 88, 80);
        public static readonly Color Purple = Color.FromArgb(178, 154, 240);
        /// <summary>The bed heater, wherever it's shown next to the top IR.</summary>
        public static readonly Color Bed = Color.FromArgb(56, 190, 170);

        // Chart series
        public static readonly Color SeriesPv = Accent;
        public static readonly Color SeriesSp = Color.FromArgb(214, 217, 222);
        public static readonly Color SeriesOp = Color.FromArgb(132, 140, 156);
        public static readonly Color SeriesPlan = Color.FromArgb(136, 140, 148);
        public static readonly Color SeriesBedSp = Color.FromArgb(150, 226, 212);
        public static readonly Color SeriesBedOp = Color.FromArgb(62, 132, 122);

        /// <summary>
        /// Temperatures are coloured like heated metal: steel grey while cold, then dull red, orange and amber towards the
        /// 260 °C limit. The same scale everywhere, so a colour always means the same temperature.
        /// </summary>
        private static readonly (double Celsius, Color Color)[] GlowStops = [
            (45, Color.FromArgb(188, 193, 200)),
            (95, Color.FromArgb(205, 140, 124)),
            (140, Color.FromArgb(232, 94, 72)),
            (185, Color.FromArgb(249, 124, 58)),
            (225, Color.FromArgb(255, 168, 66)),
            (260, Color.FromArgb(255, 214, 122)),
        ];

        public static Color Glow(double celsius) {
            if (celsius <= GlowStops[0].Celsius) return GlowStops[0].Color;
            for (int i = 1; i < GlowStops.Length; i++) {
                var (t, c) = GlowStops[i];
                if (celsius > t) continue;
                var (t0, c0) = GlowStops[i - 1];
                return Blend(c0, c, (float)((celsius - t0) / (t - t0)));
            }
            return GlowStops[GlowStops.Length - 1].Color;
        }

        /// <summary>
        /// Vertical brush for a curve on a temperature axis from <paramref name="top"/> (<paramref name="hot"/> °C) to
        /// <paramref name="bottom"/> (<paramref name="cold"/> °C): each height gets the colour of its temperature.
        /// </summary>
        public static LinearGradientBrush GlowBrush(float top, float bottom, double hot, double cold, int alpha = 255) {
            // A few pixels more on both ends, so a thick line at the very top or bottom doesn't run into the brush's repeat.
            var brush = new LinearGradientBrush(new PointF(0, top - 4), new PointF(0, bottom + 4), Color.White, Color.White);
            const int n = 24;
            var blend = new ColorBlend(n + 1);
            for (int i = 0; i <= n; i++) {
                float f = i / (float)n;
                blend.Positions[i] = f;
                blend.Colors[i] = WithAlpha(Glow(hot + (cold - hot) * f), alpha);
            }
            brush.InterpolationColors = blend;
            return brush;
        }

        private static float _scale = 1f;
        public static float Scale => _scale;

        public static void Initialize() {
            try {
                using var g = Graphics.FromHwnd(IntPtr.Zero);
                _scale = Math.Max(1f, g.DpiX / 96f);
            } catch { _scale = 1f; }
        }

        /// <summary>Scales a 96-DPI design pixel value to the current DPI.</summary>
        public static int S(float px) => (int)Math.Round(px * _scale);
        public static float Sf(float px) => px * _scale;
        public static Padding Pad(int all) => new(S(all));
        public static Padding Pad(int l, int t, int r, int b) => new(S(l), S(t), S(r), S(b));

        /// <summary>Corner radius of panels, buttons and fields.</summary>
        public static float Radius => Sf(4);

        // Typography (point sizes scale with DPI automatically). Read-outs and titles use the DIN lettering of control
        // panels, which Windows 10 and 11 include as Bahnschrift.
        private static readonly string UiFamily = PickFamily("Segoe UI", "Tahoma");
        private static readonly string UiSemibold = PickFamily("Segoe UI Semibold", "Segoe UI");
        private static readonly FontStyle SemiStyle = StyleOf(UiSemibold);
        private static readonly string PanelFamily = PickFamily("Bahnschrift", "Segoe UI");
        private static readonly string PanelSemibold = PickFamily("Bahnschrift SemiBold", "Segoe UI Semibold", "Segoe UI");
        private static readonly string MonoFamily = PickFamily("Cascadia Mono", "Consolas", "Courier New");

        public static readonly Font Body = new(UiFamily, 9.75f);
        public static readonly Font Small = new(UiFamily, 9f);
        public static readonly Font SmallBold = new(UiSemibold, 9f, SemiStyle);
        public static readonly Font BodyBold = new(UiSemibold, 9.75f, SemiStyle);
        public static readonly Font Heading = new(UiSemibold, 11.25f, SemiStyle);
        public static readonly Font Title = new(PanelSemibold, 17f, StyleOf(PanelSemibold));
        /// <summary>Main read-out of a faceplate, and the size for one that would be too wide (a run of hours).</summary>
        public static readonly Font Readout = new(PanelFamily, 31f);
        public static readonly Font ReadoutNarrow = new(PanelFamily, 22f);
        public static readonly Font Mono = new(MonoFamily, 9f);

        /// <summary>A semibold family carries its weight itself; the fallback family is drawn bold instead.</summary>
        private static FontStyle StyleOf(string family) =>
            family.IndexOf("Semibold", StringComparison.OrdinalIgnoreCase) >= 0 ? FontStyle.Regular : FontStyle.Bold;

        private static string PickFamily(params string[] names) {
            bool mono = Array.IndexOf(names, "Courier New") >= 0;
            foreach (var n in names) {
                try {
                    using var f = new Font(n, 10f);
                    if (string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase)) return n;
                } catch { }
            }
            return mono ? FontFamily.GenericMonospace.Name : SystemFonts.MessageBoxFont.FontFamily.Name;
        }

        public static Color Blend(Color a, Color b, float t) {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        public static Color WithAlpha(Color c, int alpha) => Color.FromArgb(Math.Max(0, Math.Min(255, alpha)), c.R, c.G, c.B);

        public static GraphicsPath Rounded(RectangleF r, float radius) => LogoPainter.RoundedRect(r, radius);

        public static void HighQuality(Graphics g) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        }

        /// <summary>
        /// No padding, so text starts exactly at its rectangle's edge and lines up with whatever is above it. (Windows
        /// otherwise insets text by a few pixels, depending on the font size.)
        /// </summary>
        private const TextFormatFlags Line = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;

        public static readonly TextFormatFlags LeftMiddle = Line | TextFormatFlags.Left | TextFormatFlags.VerticalCenter;
        public static readonly TextFormatFlags CenterMiddle = Line | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;
        public static readonly TextFormatFlags RightMiddle = Line | TextFormatFlags.Right | TextFormatFlags.VerticalCenter;
        /// <summary>Wrapped text. A word longer than the line (a file path) is broken instead of running out of the window.</summary>
        public static readonly TextFormatFlags Wrapped = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl;

        /// <summary>Width of one line of text, without padding.</summary>
        public static int TextWidth(string text, Font font) =>
            string.IsNullOrEmpty(text) ? 0 : TextRenderer.MeasureText(text, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;

        /// <summary>Height of text wrapped to <paramref name="width"/>.</summary>
        public static int TextHeight(string text, Font font, int width) =>
            string.IsNullOrEmpty(text) ? 0 : TextRenderer.MeasureText(text, font, new Size(Math.Max(1, width), int.MaxValue), Wrapped).Height;

        /// <summary>Owner-drawn dark tooltip; long texts wrap.</summary>
        public static ToolTip CreateToolTip() {
            var t = new ToolTip { OwnerDraw = true, InitialDelay = 400, ReshowDelay = 100, AutoPopDelay = 15000 };
            t.Popup += (s, e) => {
                string text = ((ToolTip)s).GetToolTip(e.AssociatedControl) ?? "";
                int width = Math.Min(S(340), TextWidth(text, Small) + 1);
                e.ToolTipSize = new Size(width + S(20), TextHeight(text, Small, width) + S(14));
            };
            t.Draw += (s, e) => {
                using (var b = new SolidBrush(SurfaceRaised)) e.Graphics.FillRectangle(b, e.Bounds);
                using (var pen = new Pen(BorderStrong)) e.Graphics.DrawRectangle(pen, 0, 0, e.Bounds.Width - 1, e.Bounds.Height - 1);
                TextRenderer.DrawText(e.Graphics, e.ToolTipText, Small, new Rectangle(S(10), S(7), e.Bounds.Width - S(20) + 1, e.Bounds.Height - S(7)), Text, Wrapped);
            };
            return t;
        }

        // ------------------------------------------------------------------ native dark-mode helpers

        public static bool IsWindows => Environment.OSVersion.Platform == PlatformID.Win32NT;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string appName, string idList);

        /// <summary>Dark title bar (Windows 10 1809+ / 11) and a matching caption colour on Windows 11.</summary>
        public static void ApplyDarkTitleBar(Form f) {
            if (!IsWindows) return;
            try {
                int on = 1;
                if (DwmSetWindowAttribute(f.Handle, 20, ref on, 4) != 0)
                    DwmSetWindowAttribute(f.Handle, 19, ref on, 4); // pre-20H1 builds
                int caption = ColorTranslator.ToWin32(Sidebar);
                DwmSetWindowAttribute(f.Handle, 35, ref caption, 4); // DWMWA_CAPTION_COLOR (Win11)
                int corners = 2;
                DwmSetWindowAttribute(f.Handle, 33, ref corners, 4); // rounded corners (Win11)
            } catch { }
        }

        /// <summary>Dark scrollbars for native controls (TextBox, RichTextBox, ListBox…).</summary>
        public static void ApplyDarkScrollbars(Control c) {
            if (!IsWindows) return;
            try {
                if (c.IsHandleCreated) SetWindowTheme(c.Handle, "DarkMode_Explorer", null);
                else c.HandleCreated += (s, e) => { try { SetWindowTheme(((Control)s).Handle, "DarkMode_Explorer", null); } catch { } };
            } catch { }
        }
    }
}
