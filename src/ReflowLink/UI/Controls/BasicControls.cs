// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace ReflowLink.UI.Controls {
    /// <summary>Base for owner-drawn controls: double buffered, paints the parent background behind rounded shapes.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public abstract class ThemedControl : Control {
        protected ThemedControl() {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            // Only controls that do something with the keyboard take the focus (see ClickableControl).
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            ForeColor = Theme.Text;
            Font = Theme.Body;
        }

        protected Color ParentBack => BackOf(Parent);

        /// <summary>The first solid background colour from <paramref name="c"/> upwards.</summary>
        internal static Color BackOf(Control c) {
            for (; c != null; c = c.Parent)
                if (c.BackColor.A == 255) return c.BackColor;
            return Theme.Window;
        }

        protected override void OnPaintBackground(PaintEventArgs e) => e.Graphics.Clear(ParentBack);

        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
    }

    /// <summary>
    /// Base for owner-drawn controls that are clicked: takes the focus like a normal Windows control, and handles hover,
    /// press and the space bar.
    /// </summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public abstract class ClickableControl : ThemedControl {
        private bool _spaceDown;
        private int? _focusLeftAt;

        protected ClickableControl() {
            SetStyle(ControlStyles.Selectable | ControlStyles.StandardClick, true);
            // Otherwise Windows turns every second click of a fast series into a double click, which nothing handles.
            SetStyle(ControlStyles.StandardDoubleClick, false);
            Cursor = Cursors.Hand;
            TabStop = true;
        }

        protected bool Hover { get; private set; }
        protected bool Down { get; private set; }

        /// <summary>
        /// Windows Forms hands the focus of a control that gets disabled on to the next one. After a click on Start that would
        /// be Stop, and the next press of the space bar would stop the program. The window itself keeps the focus instead,
        /// and gives it back if the control can be used again within a moment.
        /// </summary>
        public new bool Enabled {
            get => base.Enabled;
            set {
                var form = FindForm();
                if (!value && base.Enabled && form != null && ContainsFocus) {
                    form.ActiveControl = null;
                    _focusLeftAt = Environment.TickCount;
                }
                base.Enabled = value;
                if (!value || _focusLeftAt is not int left) return;
                _focusLeftAt = null;
                // Later than that something else has happened, a whole run for example: a key mustn't start the next one.
                if (unchecked(Environment.TickCount - left) is >= 0 and < 3000 && form is { ActiveControl: null, ContainsFocus: true }) Focus();
            }
        }

        /// <summary>Click is also raised for the right and middle button; those must not start or write anything.</summary>
        protected override void OnClick(EventArgs e) {
            if (e is MouseEventArgs m && m.Button != MouseButtons.Left) return;
            base.OnClick(e);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Hover = Down = false; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e) {
            if (e.Button == MouseButtons.Left) {
                // Taking the focus also makes the field that had it apply its value. That can open a question, and the button
                // has been let go of by the time it's answered.
                Focus();
                Down = (MouseButtons & MouseButtons.Left) != 0;
                Invalidate();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Down = false; Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); _spaceDown = false; Invalidate(); }

        protected override void OnKeyDown(KeyEventArgs e) {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Space && !e.Handled) _spaceDown = true;
        }

        /// <summary>
        /// Space acts when it's released, but only if it was pressed here too: a dialog that opens while someone is typing
        /// gets the release of that space, and must not take it as an answer.
        /// </summary>
        protected override void OnKeyUp(KeyEventArgs e) {
            base.OnKeyUp(e);
            if (e.KeyCode != Keys.Space || !_spaceDown) return;
            _spaceDown = false;
            e.Handled = true;
            if (Enabled) OnClick(EventArgs.Empty);
        }

        protected override void OnEnabledChanged(EventArgs e) {
            if (!Enabled) Hover = Down = _spaceDown = false;
            base.OnEnabledChanged(e);
        }

        /// <summary>Outline of the control that has the keyboard focus (shown once the keyboard is used).</summary>
        protected void PaintFocus(Graphics g, RectangleF r, float radius) {
            if (!Focused || !ShowFocusCues) return;
            using var p = Theme.Rounded(r, radius);
            using var pen = new Pen(Theme.Text, Theme.Sf(1.5f));
            g.DrawPath(pen, p);
        }
    }

    // =====================================================================================

    public enum ButtonKind {
        Primary, Secondary, Danger, Success, Ghost,
        /// <summary>Red outline: a stop that's available but not what's expected next.</summary>
        DangerQuiet,
    }

    [System.ComponentModel.DesignerCategory("Code")]
    public class ModernButton : ClickableControl, IButtonControl {
        private ButtonKind _kind = ButtonKind.Secondary;
        private Glyph _glyph;

        public ModernButton() {
            Font = Theme.BodyBold;
            Height = Theme.S(32);
        }

        public ModernButton(string text, Glyph glyph = Glyph.None, ButtonKind kind = ButtonKind.Secondary) : this() {
            _glyph = glyph;
            _kind = kind;
            Text = text;
            FitWidth();
        }

        [DefaultValue(ButtonKind.Secondary)]
        public ButtonKind Kind { get => _kind; set { if (_kind == value) return; _kind = value; Invalidate(); } }

        public Glyph Glyph { get => _glyph; set { if (_glyph == value) return; _glyph = value; FitWidth(); Invalidate(); } }

        /// <summary>When true (default) the width follows the content.</summary>
        public bool AutoWidth { get; set; } = true;

        public DialogResult DialogResult { get; set; }
        public void NotifyDefault(bool value) { }
        public void PerformClick() { if (Enabled) OnClick(EventArgs.Empty); }

        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); FitWidth(); }

        public void FitWidth() {
            if (AutoWidth) Width = GetPreferredSize(Size.Empty).Width;
        }

        public override Size GetPreferredSize(Size proposedSize) {
            bool text = !string.IsNullOrEmpty(Text), icon = _glyph != Glyph.None;
            int pad = Theme.S(text ? 13 : 8);
            return new Size(pad * 2 + (icon ? Theme.S(16) : 0) + (icon && text ? Theme.S(8) : 0) + Theme.TextWidth(Text, Font), Height);
        }

        private void Colors(out Color bg, out Color fg, out Color border) {
            border = Color.Empty;
            if (!Enabled) {
                bg = _kind == ButtonKind.Ghost ? Color.Transparent : Theme.Blend(Theme.Button, ParentBack, 0.6f);
                fg = Theme.TextDisabled;
                return;
            }
            Color Solid(Color c) => Down ? Theme.Blend(c, Color.Black, 0.14f) : Hover ? Theme.Blend(c, Color.White, 0.14f) : c;
            switch (_kind) {
                case ButtonKind.Primary: bg = Solid(Theme.Accent); fg = Theme.Sidebar; break;
                case ButtonKind.Success: bg = Solid(Theme.Green); fg = Theme.Sidebar; break;
                case ButtonKind.Danger: bg = Solid(Theme.Red); fg = Theme.Sidebar; break;
                case ButtonKind.DangerQuiet:
                    bg = Down ? Theme.WithAlpha(Theme.Red, 60) : Hover ? Theme.WithAlpha(Theme.Red, 40) : Color.Transparent;
                    fg = border = Theme.Red;
                    break;
                case ButtonKind.Ghost:
                    bg = Down ? Theme.ButtonPressed : Hover ? Theme.Button : Color.Transparent;
                    fg = Hover ? Theme.Text : Theme.TextDim;
                    break;
                default: bg = Down ? Theme.ButtonPressed : Hover ? Theme.ButtonHover : Theme.Button; fg = Theme.Text; break;
            }
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Theme.HighQuality(g);
            Colors(out var bg, out var fg, out var border);
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var p = Theme.Rounded(r, Theme.Radius)) {
                if (bg.A > 0) using (var b = new SolidBrush(bg)) g.FillPath(b, p);
                if (border != Color.Empty) using (var pen = new Pen(border)) g.DrawPath(pen, p);
            }
            PaintFocus(g, r, Theme.Radius);

            bool text = !string.IsNullOrEmpty(Text);
            int icon = _glyph != Glyph.None ? Theme.S(16) : 0;
            int gap = icon > 0 && text ? Theme.S(8) : 0;
            // Text that doesn't fit a fixed width is cut with an ellipsis rather than running over the edge.
            int tw = Math.Min(Theme.TextWidth(Text, Font), Math.Max(0, Width - icon - gap - Theme.S(12)));
            int x = (Width - icon - gap - tw) / 2;
            if (icon > 0) IconPainter.Draw(g, _glyph, new RectangleF(x, (Height - icon) / 2f, icon, icon), fg);
            if (text) TextRenderer.DrawText(g, Text, Font, new Rectangle(x + icon + gap, 0, tw + 1, Height), fg, Theme.LeftMiddle);
        }
    }

    // =====================================================================================

    /// <summary>Panel surface that hosts content.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public class CardPanel : Panel {
        public CardPanel() {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Surface;
            ForeColor = Theme.Text;
            Padding = Theme.Pad(16);
        }

        // Windows scrolls by copying pixels; repaint so the rounded corners don't smear.
        protected override void OnScroll(ScrollEventArgs se) { base.OnScroll(se); Invalidate(true); }
        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); if (AutoScroll) Invalidate(true); }

        protected override void OnPaintBackground(PaintEventArgs e) => PaintSurface(e.Graphics, this);

        /// <summary>Fills a control with its own background colour, with rounded corners on its parent's background.</summary>
        internal static void PaintSurface(Graphics g, Control c) {
            g.Clear(ThemedControl.BackOf(c.Parent));
            Theme.HighQuality(g);
            using var p = Theme.Rounded(new RectangleF(0, 0, c.Width - 0.5f, c.Height - 0.5f), Theme.Radius);
            using var b = new SolidBrush(c.BackColor);
            g.FillPath(b, p);
        }
    }

    /// <summary>Title row of a panel, with an optional second line and tools at the right end.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public class CardHeader : Panel {
        private string _title, _subtitle;

        public CardHeader(string title, string subtitle = "") {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            _title = title;
            _subtitle = subtitle;
            Tools = new FlowLayoutPanel {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                Margin = Padding.Empty,
                BackColor = Color.Transparent,
            };
            Tools.SizeChanged += (s, e) => PlaceTools();
            Controls.Add(Tools);
            Dock = DockStyle.Top;
            BackColor = Color.Transparent;
            Height = Theme.S(subtitle.Length > 0 ? 50 : 42);
        }

        public FlowLayoutPanel Tools { get; }

        public string Title { get => _title; set { if (_title == value) return; _title = value ?? ""; Invalidate(); } }
        public string Subtitle { get => _subtitle; set { if (_subtitle == value) return; _subtitle = value ?? ""; Invalidate(); } }

        /// <summary>Colour of the second line, for a state worth noticing (a recording, unsaved changes).</summary>
        public Color SubtitleColor { get => _subtitleColor; set { if (_subtitleColor == value) return; _subtitleColor = value; Invalidate(); } }
        private Color _subtitleColor = Theme.TextFaint;

        private void PlaceTools() => Tools.Location = new Point(Width - Tools.Width, 0);

        protected override void OnResize(EventArgs e) { base.OnResize(e); PlaceTools(); }

        protected override void OnPaintBackground(PaintEventArgs e) => e.Graphics.Clear(ThemedControl.BackOf(Parent));

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            // The text gives way to the tools instead of running underneath them.
            int width = Width - (Tools.Controls.Count > 0 ? Tools.Width + Theme.S(12) : 0);
            int titleH = Theme.Heading.Height;
            int y = _subtitle.Length > 0 || Tools.Controls.Count == 0 ? 0 : (Theme.S(32) - titleH) / 2;
            TextRenderer.DrawText(g, _title, Theme.Heading, new Rectangle(0, y, width, titleH), Theme.Text, Theme.LeftMiddle);
            if (_subtitle.Length > 0)
                TextRenderer.DrawText(g, _subtitle, Theme.Small, new Rectangle(0, y + titleH + Theme.S(1), width, Theme.Small.Height), _subtitleColor, Theme.LeftMiddle);
        }
    }

    // =====================================================================================

    [System.ComponentModel.DesignerCategory("Code")]
    public class NavButton : ClickableControl {
        private bool _selected, _available = true;

        public NavButton(string text, Glyph glyph) {
            Text = text;
            Glyph = glyph;
            Height = Theme.S(33);
            Font = Theme.Body;
        }

        public Glyph Glyph { get; }
        public bool Selected { get => _selected; set { if (_selected == value) return; _selected = value; Invalidate(); } }

        /// <summary>
        /// False when the page doesn't apply to the current setup: drawn faded, but still clickable (and showing a
        /// tooltip), so the click can explain how to switch it on. A disabled control would do neither.
        /// </summary>
        public bool Available {
            get => _available;
            set {
                if (_available == value) return;
                _available = value;
                Cursor = value ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnKeyDown(KeyEventArgs e) {
            base.OnKeyDown(e);
            if (e.KeyCode != Keys.Enter) return;
            e.Handled = true;
            OnClick(EventArgs.Empty);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Theme.HighQuality(g);
            var r = new RectangleF(Theme.S(8), 0.5f, Width - Theme.S(16), Height - 1.5f);
            bool hover = Hover && _available;
            if (_selected || hover)
                using (var p = Theme.Rounded(r, Theme.Radius))
                using (var b = new SolidBrush(_selected ? Theme.Surface : Theme.Window))
                    g.FillPath(b, p);
            if (_selected)
                using (var b = new SolidBrush(Theme.Accent))
                    g.FillRectangle(b, 0, Theme.S(7), Theme.S(3), Height - Theme.S(14));
            PaintFocus(g, r, Theme.Radius);
            var fg = !_available ? Theme.TextDisabled : _selected || hover ? Theme.Text : Theme.TextDim;
            int icon = Theme.S(17);
            IconPainter.Draw(g, Glyph, new RectangleF(r.X + Theme.S(12), (Height - icon) / 2f, icon, icon), _selected ? Theme.Accent : fg);
            int x = (int)r.X + Theme.S(40);
            TextRenderer.DrawText(g, Text, _selected ? Theme.BodyBold : Theme.Body, new Rectangle(x, 0, (int)r.Right - x - Theme.S(4), Height), fg, Theme.LeftMiddle);
        }
    }

    /// <summary>Small caption above a group of sidebar items (Top IR, Bed Heat).</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public class NavHeader : ThemedControl {
        public NavHeader(string text) {
            Text = text;
            Height = Theme.S(27);
        }

        protected override void OnPaint(PaintEventArgs e) =>
            TextRenderer.DrawText(e.Graphics, Text, Theme.Small, new Rectangle(Theme.S(20), Theme.S(8), Width - Theme.S(28), Height - Theme.S(9)), Theme.TextFaint, Theme.LeftMiddle);
    }

    // =====================================================================================

    [System.ComponentModel.DesignerCategory("Code")]
    public class ToggleSwitch : ClickableControl {
        private bool _checked;
        private Color _onColor = Theme.Accent;

        public ToggleSwitch(string text = "") {
            Text = text;
            Height = Theme.S(26);
            FitWidth();
        }

        public event EventHandler CheckedChanged;

        public bool Checked {
            get => _checked;
            set { if (_checked == value) return; _checked = value; Invalidate(); CheckedChanged?.Invoke(this, EventArgs.Empty); }
        }

        /// <summary>Colour when switched on.</summary>
        public Color OnColor { get => _onColor; set { _onColor = value; Invalidate(); } }

        private static int TrackWidth => Theme.S(32);

        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); FitWidth(); }

        private void FitWidth() => Width = TrackWidth + Theme.S(2) + (string.IsNullOrEmpty(Text) ? 0 : Theme.S(8) + Theme.TextWidth(Text, Font) + 1);

        protected override void OnClick(EventArgs e) {
            if (e is MouseEventArgs m && m.Button != MouseButtons.Left) return;
            Checked = !Checked;
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Theme.HighQuality(g);
            float tw = TrackWidth, th = Theme.Sf(18);
            var track = new RectangleF(0.5f, (Height - th) / 2f, tw, th);
            Color fill = _checked ? (Hover ? Theme.Blend(_onColor, Color.White, 0.14f) : _onColor) : Hover ? Theme.InputHover : Theme.Input;
            if (!Enabled) fill = Theme.Blend(fill, ParentBack, 0.65f);
            using (var p = Theme.Rounded(track, th / 2)) {
                using (var b = new SolidBrush(fill)) g.FillPath(b, p);
                if (!_checked) using (var pen = new Pen(Enabled ? Theme.BorderStrong : Theme.Border)) g.DrawPath(pen, p);
            }
            PaintFocus(g, track, th / 2);
            float inset = Theme.Sf(3), k = th - inset * 2;
            float kx = _checked ? track.Right - k - inset : track.X + inset;
            var knob = _checked ? (Enabled ? Theme.Sidebar : Theme.Blend(Theme.Sidebar, ParentBack, 0.4f)) : Enabled ? Theme.TextDim : Theme.TextDisabled;
            using (var b = new SolidBrush(knob)) g.FillEllipse(b, kx, track.Y + inset, k, k);
            if (!string.IsNullOrEmpty(Text)) {
                int x = TrackWidth + Theme.S(10);
                TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, Width - x, Height), Enabled ? Theme.Text : Theme.TextDisabled, Theme.LeftMiddle);
            }
        }
    }

    // =====================================================================================

    /// <summary>A row of choices where one is selected, for switching between views (arrow keys move the selection).</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public class SegmentedControl : ClickableControl {
        private readonly string[] _items;
        private readonly int[] _edges = [];
        private int _index, _hoverItem = -1;

        public SegmentedControl(params string[] items) {
            _items = items;
            Font = Theme.BodyBold;
            Height = Theme.S(32);
            int x = 0;
            _edges = [0, .. items.Select(i => x += Theme.TextWidth(i, Font) + Theme.S(26))];
            Width = x + Theme.S(4);
        }

        public event EventHandler SelectedIndexChanged;

        public int SelectedIndex {
            get => _index;
            set {
                int v = Math.Max(0, Math.Min(_items.Length - 1, value));
                if (v == _index) return;
                _index = v;
                Invalidate();
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private int ItemAt(int x) {
            for (int i = 0; i < _items.Length; i++)
                if (x >= _edges[i] + Theme.S(2) && x < _edges[i + 1] + Theme.S(2)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e) {
            base.OnMouseMove(e);
            int i = ItemAt(e.X);
            if (i == _hoverItem) return;
            _hoverItem = i;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e) { _hoverItem = -1; base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e) {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && ItemAt(e.X) is >= 0 and var i) SelectedIndex = i;
        }

        protected override bool IsInputKey(Keys keyData) => keyData is Keys.Left or Keys.Right || base.IsInputKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e) {
            base.OnKeyDown(e);
            if (e.KeyCode is not (Keys.Left or Keys.Right)) return;
            SelectedIndex += e.KeyCode == Keys.Right ? 1 : -1;
            e.Handled = true;
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Theme.HighQuality(g);
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var p = Theme.Rounded(r, Theme.Radius))
            using (var b = new SolidBrush(Theme.Input))
                g.FillPath(b, p);
            int pad = Theme.S(2);
            for (int i = 0; i < _items.Length; i++) {
                var item = new Rectangle(_edges[i] + pad, pad, _edges[i + 1] - _edges[i], Height - pad * 2 - 1);
                if (i == _index)
                    using (var p = Theme.Rounded(item, Theme.Sf(3)))
                    using (var b = new SolidBrush(Theme.Button))
                        g.FillPath(b, p);
                var fg = !Enabled ? Theme.TextDisabled : i == _index || i == _hoverItem ? Theme.Text : Theme.TextFaint;
                TextRenderer.DrawText(g, _items[i], Font, item, fg, Theme.CenterMiddle);
            }
            PaintFocus(g, r, Theme.Radius);
        }
    }

    // =====================================================================================

    [System.ComponentModel.DesignerCategory("Code")]
    public class ModernProgressBar : ThemedControl {
        private double _value;
        private bool _indeterminate;
        private float _phase;
        private readonly Timer _timer = new() { Interval = 30 };

        public ModernProgressBar() {
            Height = Theme.S(4);
            _timer.Tick += (s, e) => { _phase = (_phase + 0.02f) % 1.4f; Invalidate(); };
        }

        public double Value { get => _value; set { _value = Math.Max(0, Math.Min(1, value)); Invalidate(); } }

        public bool Indeterminate {
            get => _indeterminate;
            set { if (_indeterminate == value) return; _indeterminate = value; _timer.Enabled = value; Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            using (var b = new SolidBrush(Theme.Button)) g.FillRectangle(b, 0, 0, Width, Height);
            var fill = _indeterminate
                ? RectangleF.Intersect(new RectangleF((_phase - 0.3f) * Width, 0, Width * 0.3f, Height), new RectangleF(0, 0, Width, Height))
                : new RectangleF(0, 0, (float)(Width * _value), Height);
            using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, fill);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }
    }

    // =====================================================================================

    /// <summary>
    /// Text label. Without <see cref="Control.AutoSize"/> it wraps inside its bounds (or cuts with an ellipsis when
    /// <see cref="Label.AutoEllipsis"/> is on); with it, it wraps at <see cref="Control.MaximumSize"/>.
    /// </summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public class ThemedLabel : Label, IHeightForWidth {
        public ThemedLabel(string text, Font font = null, Color? color = null) {
            Text = text;
            Font = font ?? Theme.Body;
            ForeColor = color ?? Theme.Text;
            BackColor = Color.Transparent;
            AutoSize = true;
            UseMnemonic = false;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public int HeightFor(int width) => string.IsNullOrEmpty(Text) ? 0 : Theme.TextHeight(Text, Font, width - Padding.Horizontal) + Padding.Vertical;

        /// <summary>A longer or shorter text makes the containers around it move everything below it.</summary>
        protected override void OnTextChanged(EventArgs e) {
            int height = Height;
            base.OnTextChanged(e);
            if (Parent is LayoutPanel && (AutoSize || HeightFor(Width) != height)) LayoutPanel.Relayout(Parent);
        }

        public override Size GetPreferredSize(Size proposedSize) {
            int max = MaximumSize.Width > 0 ? MaximumSize.Width - Padding.Horizontal : int.MaxValue;
            var size = string.IsNullOrEmpty(Text)
                ? new Size(0, Font.Height)
                : TextRenderer.MeasureText(Text, Font, new Size(max, int.MaxValue), Theme.Wrapped);
            return new Size(size.Width + Padding.Horizontal + 1, size.Height + Padding.Vertical);
        }

        protected override void OnPaint(PaintEventArgs e) {
            // Drawn here so it lines up with everything else, and because Windows draws a disabled label in its own light
            // grey, which on a dark background stands out more than the enabled text around it.
            var r = new Rectangle(Padding.Left, Padding.Top, Width - Padding.Horizontal, Height - Padding.Vertical);
            var flags = AutoEllipsis ? Theme.LeftMiddle & ~(TextFormatFlags.VerticalCenter | TextFormatFlags.Left) : Theme.Wrapped;
            flags |= TextAlign switch {
                ContentAlignment.TopRight or ContentAlignment.MiddleRight or ContentAlignment.BottomRight => TextFormatFlags.Right,
                ContentAlignment.TopCenter or ContentAlignment.MiddleCenter or ContentAlignment.BottomCenter => TextFormatFlags.HorizontalCenter,
                _ => TextFormatFlags.Left,
            };
            if (!AutoSize && TextAlign is not (ContentAlignment.TopLeft or ContentAlignment.TopCenter or ContentAlignment.TopRight)) {
                // Wrapped text can only be aligned at the top by Windows: move the rectangle instead.
                int spare = r.Height - (AutoEllipsis ? Font.Height : Theme.TextHeight(Text, Font, r.Width));
                bool bottom = TextAlign is ContentAlignment.BottomLeft or ContentAlignment.BottomCenter or ContentAlignment.BottomRight;
                if (spare > 0) r = new Rectangle(r.X, r.Y + (bottom ? spare : spare / 2), r.Width, r.Height - (bottom ? spare : spare / 2));
            }
            TextRenderer.DrawText(e.Graphics, Text, Font, r, Enabled ? ForeColor : Theme.TextDisabled, flags);
        }
    }

    /// <summary>Thin horizontal divider.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public class Divider : ThemedControl {
        public Divider(int height = 17) {
            Height = Theme.S(height);
            Dock = DockStyle.Top;
        }

        protected override void OnPaint(PaintEventArgs e) {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, 0, Height / 2, Width, Height / 2);
        }
    }

    // =====================================================================================

    public sealed class DarkColorTable : ProfessionalColorTable {
        public override Color ToolStripDropDownBackground => Theme.SurfaceRaised;
        public override Color ImageMarginGradientBegin => Theme.SurfaceRaised;
        public override Color ImageMarginGradientMiddle => Theme.SurfaceRaised;
        public override Color ImageMarginGradientEnd => Theme.SurfaceRaised;
        public override Color MenuBorder => Theme.BorderStrong;
        public override Color MenuItemBorder => Theme.ButtonHover;
        public override Color MenuItemSelected => Theme.ButtonHover;
        public override Color MenuItemSelectedGradientBegin => Theme.ButtonHover;
        public override Color MenuItemSelectedGradientEnd => Theme.ButtonHover;
        public override Color SeparatorDark => Theme.Border;
        public override Color SeparatorLight => Theme.Border;
        public override Color CheckBackground => Color.Transparent;
        public override Color CheckSelectedBackground => Color.Transparent;
        public override Color CheckPressedBackground => Color.Transparent;
    }

    public sealed class DarkMenuRenderer : ToolStripProfessionalRenderer {
        public DarkMenuRenderer() : base(new DarkColorTable()) { RoundedEdges = false; }

        /// <summary>A menu in the style of the rest of the interface; its items' texts are shown as they are ("&amp;" included).</summary>
        public static ContextMenuStrip CreateMenu(bool checks = false) => new() {
            Renderer = new DarkMenuRenderer(),
            ShowImageMargin = false,
            ShowCheckMargin = checks,
            Font = Theme.Body,
            BackColor = Theme.SurfaceRaised,
            ForeColor = Theme.Text,
        };

        public static ToolStripMenuItem CreateItem(string text, Action click) {
            var item = new ToolStripMenuItem(text.Replace("&", "&&")) { Padding = new Padding(0, Theme.S(3), 0, Theme.S(3)) };
            item.Click += (s, e) => click();
            return item;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) {
            e.TextColor = e.Item.Enabled ? Theme.Text : Theme.TextDisabled;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e) {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            var g = e.Graphics;
            Theme.HighQuality(g);
            using var p = Theme.Rounded(new RectangleF(Theme.S(4), 1, e.Item.Width - Theme.S(8), e.Item.Height - 2), Theme.Sf(3));
            using var b = new SolidBrush(Theme.ButtonHover);
            g.FillPath(b, p);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) {
            var r = e.ImageRectangle;
            IconPainter.Draw(e.Graphics, Glyph.Check, new RectangleF(r.X, r.Y, r.Width, r.Height), Theme.Accent);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) {
            e.ArrowColor = Theme.TextDim;
            base.OnRenderArrow(e);
        }
    }

    // =====================================================================================

    /// <summary>Themed drop-down list (replacement for ComboBox).</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public class ModernDropDown : ClickableControl {
        private readonly List<string> _items = [];
        private int _index = -1;
        private bool _open;
        private int _closedAt;

        public ModernDropDown() {
            Height = Theme.S(32);
            Width = Theme.S(180);
        }

        public event EventHandler SelectedIndexChanged;

        public IReadOnlyList<string> Items => _items;

        public void SetItems(IEnumerable<string> items, int selected = 0) {
            _items.Clear();
            _items.AddRange(items);
            _index = _items.Count == 0 ? -1 : Math.Max(0, Math.Min(_items.Count - 1, selected));
            Invalidate();
        }

        public int SelectedIndex {
            get => _index;
            set {
                int v = _items.Count == 0 ? -1 : Math.Max(-1, Math.Min(_items.Count - 1, value));
                if (v == _index) return;
                _index = v;
                Invalidate();
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public string SelectedItem => _index >= 0 && _index < _items.Count ? _items[_index] : null;

        protected override void OnMouseDown(MouseEventArgs e) {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || !Enabled) return;
            // The click that closed the open list arrives here too: it closes the list, it doesn't open it again.
            if (unchecked(Environment.TickCount - _closedAt) is >= 0 and < 250) return;
            ShowMenu();
        }

        /// <summary>The space bar opens the list.</summary>
        protected override void OnClick(EventArgs e) {
            base.OnClick(e);
            if (e is not MouseEventArgs) ShowMenu();
        }

        protected override bool IsInputKey(Keys keyData) => keyData is Keys.Up or Keys.Down || base.IsInputKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e) {
            base.OnKeyDown(e);
            bool open = e.Alt ? e.KeyCode is Keys.Down or Keys.Up : e.KeyCode is Keys.Enter or Keys.F4;
            if (open) ShowMenu();
            else if (e.Alt) return; // Alt+F4 closes the window
            else if (e.KeyCode == Keys.Down) SelectedIndex = Math.Min(_items.Count - 1, _index + 1);
            else if (e.KeyCode == Keys.Up) SelectedIndex = Math.Max(0, _index - 1);
            else return;
            e.Handled = true;
        }

        private void ShowMenu() {
            if (_items.Count == 0 || _open) return;
            var menu = DarkMenuRenderer.CreateMenu(checks: true);
            for (int i = 0; i < _items.Count; i++) {
                int index = i;
                var item = DarkMenuRenderer.CreateItem(_items[i], () => SelectedIndex = index);
                item.Checked = i == _index;
                menu.Items.Add(item);
            }
            menu.MinimumSize = new Size(Width, 0);
            menu.Closed += (s, e) => {
                _open = false;
                _closedAt = Environment.TickCount;
                Invalidate();
                BeginInvoke(new Action(menu.Dispose));
            };
            _open = true;
            Invalidate();
            menu.Show(this, new Point(0, Height + Theme.S(2)));
            if (_index >= 0) menu.Items[_index].Select();
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Theme.HighQuality(g);
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var p = Theme.Rounded(r, Theme.Radius))
            using (var b = new SolidBrush(!Enabled ? Theme.Blend(Theme.Button, ParentBack, 0.6f) : Hover || _open ? Theme.ButtonHover : Theme.Button))
                g.FillPath(b, p);
            PaintFocus(g, r, Theme.Radius);
            int pad = Theme.S(11), chevron = Theme.S(11);
            TextRenderer.DrawText(g, SelectedItem ?? "", Font, new Rectangle(pad, 0, Width - pad * 2 - chevron - Theme.S(6), Height), Enabled ? Theme.Text : Theme.TextDisabled, Theme.LeftMiddle);
            IconPainter.Draw(g, Glyph.Chevron, new RectangleF(Width - pad - chevron, (Height - chevron) / 2f, chevron, chevron), Enabled ? Theme.TextDim : Theme.TextDisabled);
        }
    }

    // =====================================================================================

    /// <summary>Text field with an optional unit and validation state.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public class ModernTextBox : ThemedControl {
        protected readonly TextBox Inner;
        private string _suffix = "";
        private bool _invalid, _hover;

        public ModernTextBox() {
            Height = Theme.S(32);
            Width = Theme.S(160);
            Inner = new TextBox {
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Input,
                ForeColor = Theme.Text,
                Font = Theme.Body,
            };
            Inner.TextChanged += (s, e) => OnTextChanged(e);
            Inner.GotFocus += (s, e) => Invalidate();
            Inner.LostFocus += (s, e) => { Invalidate(); OnCommitted(); };
            Inner.KeyDown += InnerKeyDown;
            Inner.MouseEnter += (s, e) => { _hover = true; Invalidate(); };
            Inner.MouseLeave += (s, e) => { _hover = ClientRectangle.Contains(PointToClient(MousePosition)); Invalidate(); };
            Controls.Add(Inner);
            Cursor = Cursors.IBeam;
        }

        /// <summary>Enter was pressed or the focus left the field.</summary>
        public event EventHandler Committed;

        public override string Text { get => Inner?.Text ?? ""; set { Inner?.Text = value ?? ""; } }

        public string Suffix { get => _suffix; set { _suffix = value ?? ""; LayoutInner(); Invalidate(); } }

        public bool Invalid { get => _invalid; set { if (_invalid == value) return; _invalid = value; Invalidate(); } }

        public bool ReadOnly { get => Inner.ReadOnly; set => Inner.ReadOnly = value; }

        public HorizontalAlignment TextAlign { get => Inner.TextAlign; set => Inner.TextAlign = value; }

        public TextBox InnerTextBox => Inner;

        public string Placeholder {
            set {
                if (!Theme.IsWindows) return;
                void apply() { try { SendMessage(Inner.Handle, 0x1501, (IntPtr)1, value ?? ""); } catch { } }
                if (Inner.IsHandleCreated) apply(); else Inner.HandleCreated += (s, e) => apply();
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        protected virtual void InnerKeyDown(object sender, KeyEventArgs e) {
            if (e.KeyCode == Keys.Enter) { OnCommitted(); e.SuppressKeyPress = true; }
        }

        protected virtual void OnCommitted() => Committed?.Invoke(this, EventArgs.Empty);

        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); if (Inner == null) return; Inner.Font = Font; LayoutInner(); }
        protected override void OnResize(EventArgs e) { base.OnResize(e); LayoutInner(); }
        protected override void OnEnabledChanged(EventArgs e) {
            base.OnEnabledChanged(e);
            if (Inner == null) return;
            Inner.BackColor = Fill;
            Inner.ForeColor = Enabled ? Theme.Text : Theme.TextDisabled;
        }
        protected override void OnParentChanged(EventArgs e) { base.OnParentChanged(e); if (Inner != null) Inner.BackColor = Fill; }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Inner.Focus(); }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }

        private Color Fill => Enabled ? Theme.Input : Theme.Blend(Theme.Input, ParentBack, 0.75f);

        private void LayoutInner() {
            if (Inner == null) return;
            int pad = Theme.S(9);
            int sfx = string.IsNullOrEmpty(_suffix) ? 0 : Theme.TextWidth(_suffix, Theme.Small) + Theme.S(5);
            int h = Inner.PreferredHeight;
            Inner.SetBounds(pad, Math.Max(1, (Height - h) / 2), Math.Max(10, Width - pad * 2 - sfx), h);
        }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Theme.HighQuality(g);
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            bool focused = Inner.Focused;
            Color border = !Enabled ? Theme.Border : _invalid ? Theme.Red : focused ? Theme.Accent : _hover ? Theme.BorderStrong : Theme.Blend(Theme.Border, Theme.BorderStrong, 0.4f);
            using (var p = Theme.Rounded(r, Theme.Radius)) {
                using (var b = new SolidBrush(Fill)) g.FillPath(b, p);
                using var pen = new Pen(border, Enabled && (focused || _invalid) ? Theme.Sf(1.4f) : 1f);
                g.DrawPath(pen, p);
            }
            if (!string.IsNullOrEmpty(_suffix))
                TextRenderer.DrawText(g, _suffix, Theme.Small, new Rectangle(0, 0, Width - Theme.S(9), Height), Enabled ? Theme.TextFaint : Theme.TextDisabled, Theme.RightMiddle);
        }
    }

    /// <summary>Numeric input accepting '.' or ',' as decimal separator; Up/Down arrows step the value.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public class NumberBox : ModernTextBox {
        private bool _setting;

        public NumberBox(double min, double max, int decimals, double step = 1) {
            Minimum = min;
            Maximum = max;
            Decimals = decimals;
            Step = step;
            TextAlign = HorizontalAlignment.Right;
            Width = Theme.S(110);
        }

        public double Minimum { get; set; }
        public double Maximum { get; set; }
        public int Decimals { get; set; }
        public double Step { get; set; }

        public event EventHandler ValueChanged;

        /// <summary>The number in the field, also when it's out of range (see <see cref="IsValid"/>); null when it isn't one.</summary>
        public double? Value {
            get => TryParse(Text, out double v) ? v : null;
            set {
                _setting = true;
                Text = value.HasValue ? Format(value.Value) : "";
                _setting = false;
                Validate();
            }
        }

        public bool IsValid => TryParse(Text, out double v) && v >= Minimum - 1e-9 && v <= Maximum + 1e-9;

        /// <summary>The number in the field when it's valid; otherwise null.</summary>
        public double? ValidValue => IsValid ? Value : null;

        /// <summary>
        /// Calls <paramref name="apply"/> with a new value once it's complete (Enter, or leaving the field), never halfway
        /// through typing: "1" on the way to "120" would already take effect. Anything invalid goes back to the last value.
        /// </summary>
        public void ApplyOnCommit(Action<double> apply) {
            double? applied = Value;
            Committed += (s, e) => {
                if (ValidValue is not double v) {
                    Value = applied;
                    return;
                }
                if (applied is double old && Math.Abs(v - old) < 1e-9) return;
                applied = v;
                apply(v);
            };
        }

        public string Format(double v) =>
            v.ToString(Decimals <= 0 ? "0" : "0." + new string('#', Decimals), System.Globalization.CultureInfo.InvariantCulture);

        public static bool TryParse(string s, out double v) {
            v = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim().Replace(',', '.');
            // "NaN" and "Infinity" parse as numbers too, and would pass every limit check.
            return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v)
                && !double.IsNaN(v) && !double.IsInfinity(v);
        }

        private void Validate() => Invalid = !IsValid;

        protected override void OnTextChanged(EventArgs e) {
            base.OnTextChanged(e);
            Validate();
            if (!_setting) ValueChanged?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnCommitted() {
            if (TryParse(Text, out double v)) {
                string f = Format(Math.Round(v, Math.Max(0, Decimals), MidpointRounding.AwayFromZero));
                if (f != Text) Text = f;
            }
            base.OnCommitted();
        }

        protected override void InnerKeyDown(object sender, KeyEventArgs e) {
            if (e.KeyCode is Keys.Up or Keys.Down) {
                double cur = TryParse(Text, out double v) ? v : Minimum;
                double step = e.Shift ? Step * 10 : Step;
                cur += e.KeyCode == Keys.Up ? step : -step;
                cur = Math.Max(Minimum, Math.Min(Maximum, Math.Round(cur, Math.Max(0, Decimals))));
                Text = Format(cur);
                Inner.SelectionStart = Inner.Text.Length;
                e.SuppressKeyPress = true;
                e.Handled = true;
                return;
            }
            base.InnerKeyDown(sender, e);
        }
    }
}
