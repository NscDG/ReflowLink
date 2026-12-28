// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace ReflowLink.UI.Controls {
    /// <summary>A control whose height follows from its width: wrapped text, or content stacked below each other.</summary>
    public interface IHeightForWidth {
        int HeightFor(int width);
    }

    /// <summary>
    /// Base for the containers below. They place their children themselves, from the width they really have, so nothing is
    /// cut off or needs a horizontal scrollbar at another window size, font or display scaling.
    /// </summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public abstract class LayoutPanel : Panel, IHeightForWidth {
        // Control.Visible is also false while the page around it is hidden, so what's hidden on purpose is kept here.
        private readonly HashSet<Control> _hidden = [];

        protected LayoutPanel() {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Margin = Padding = Padding.Empty;
        }

        /// <summary>Shows or hides a child; a hidden one takes no room.</summary>
        public void SetShown(Control child, bool shown) {
            if (shown ? _hidden.Remove(child) : _hidden.Add(child)) {
                child.Visible = shown;
                Relayout(this);
            }
        }

        public bool IsShown(Control child) => !_hidden.Contains(child);

        protected IEnumerable<Control> Shown => Controls.Cast<Control>().Where(IsShown);

        /// <summary>Places the children for <paramref name="width"/> (only measures without <paramref name="apply"/>); returns the height needed.</summary>
        protected abstract int Arrange(int width, bool apply);

        public int HeightFor(int width) => Arrange(width, false);

        /// <summary>Height of a child at a given width.</summary>
        protected static int HeightOf(Control c, int width) => c is IHeightForWidth h ? h.HeightFor(width) : c.Height;

        /// <summary>Width of a child that isn't stretched.</summary>
        protected static int WidthOf(Control c) => c is ThemedLabel ? c.GetPreferredSize(Size.Empty).Width : c.Width;

        /// <summary>Moves a child into place, and has it lay out its own content even when its size stays the same.</summary>
        internal static void Place(Control c, int x, int y, int width, int height) {
            bool same = c.Width == width && c.Height == height;
            c.SetBounds(x, y, width, height);
            if (same && c is LayoutPanel) c.PerformLayout();
        }

        protected override void OnLayout(LayoutEventArgs levent) {
            if (ClientSize.Width > 0) Arrange(ClientSize.Width, true);
        }

        /// <summary>Content changed size: lays out everything from the outermost of these containers.</summary>
        public static void Relayout(Control c) {
            Control top = c;
            for (var p = c; p != null; p = p.Parent)
                if (p is IHeightForWidth or ScrollHost) top = p;
            top?.PerformLayout();
        }

        protected override void OnPaintBackground(PaintEventArgs e) {
            if (BackColor.A == 255) CardPanel.PaintSurface(e.Graphics, this);
            else e.Graphics.Clear(ThemedControl.BackOf(Parent));
        }
    }

    /// <summary>Children below each other, each as wide as the stack (or its own width, see <see cref="Natural"/>).</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public class Stack(int gap = 0) : LayoutPanel {
        private readonly HashSet<Control> _natural = [];

        /// <summary>Space between children (pixels); a child's top margin comes on top of it.</summary>
        public int Gap { get; set; } = Theme.S(gap);

        public T Add<T>(T child, int top = 0) where T : Control {
            // The stack gives it its width, and the text wraps in it.
            if (child is ThemedLabel label && !_natural.Contains(child)) label.AutoSize = false;
            child.Margin = new Padding(0, Theme.S(top), 0, 0);
            Controls.Add(child);
            return child;
        }

        /// <summary>Adds a child that keeps its own width (a button, a field), aligned left.</summary>
        public T Natural<T>(T child, int top = 0) where T : Control {
            _natural.Add(child);
            return Add(child, top);
        }

        protected override int Arrange(int width, bool apply) {
            int inner = Math.Max(1, width - Padding.Horizontal), y = Padding.Top;
            bool first = true;
            foreach (var c in Shown) {
                int w = _natural.Contains(c) ? WidthOf(c) : inner, h = HeightOf(c, w);
                // An empty text takes no room, and no gap either.
                if (h > 0) {
                    if (!first) y += Gap;
                    first = false;
                    y += c.Margin.Top;
                }
                if (apply) Place(c, Padding.Left, y, w, h);
                y += h;
            }
            return y + Padding.Bottom;
        }
    }

    /// <summary>Children side by side at fixed shares of the width, or below each other when it gets too narrow.</summary>
    /// <param name="minimum">Narrowest a column may get before they're stacked (96-DPI pixels).</param>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class Columns(int gap, int minimum, params float[] shares) : LayoutPanel {
        private readonly float[] _shares = shares;

        public int Gap { get; } = Theme.S(gap);
        public int Minimum { get; } = Theme.S(minimum);

        /// <summary>Makes panels next to each other end at the same line.</summary>
        public bool SameHeight { get; set; }

        protected override int Arrange(int width, bool apply) {
            // Measured first: the tallest column sets the height of the others.
            int height = Arrange(width, false, 0);
            return apply ? Arrange(width, true, SameHeight ? height : 0) : height;
        }

        private int Arrange(int width, bool apply, int least) {
            var shown = Shown.ToList();
            if (shown.Count == 0) return 0;
            int height = 0;
            var shares = shown.Select(c => _shares[Math.Min(Controls.IndexOf(c), _shares.Length - 1)]).ToList();
            float total = shares.Sum();
            int room = width - Gap * (shown.Count - 1);
            bool stacked = shares.Any(s => room * s / total < Minimum);
            float x = 0;
            for (int i = 0; i < shown.Count; i++) {
                var c = shown[i];
                if (stacked) {
                    if (i > 0) height += Gap;
                    int h = HeightOf(c, width);
                    if (apply) Place(c, 0, height, width, h);
                    height += h;
                } else {
                    int left = (int)Math.Round(x), w = (int)Math.Round(x + room * shares[i] / total) - left;
                    int h = HeightOf(c, w);
                    if (apply) Place(c, left, 0, w, Math.Max(h, least));
                    height = Math.Max(height, h);
                    x += room * shares[i] / total + Gap;
                }
            }
            return height;
        }
    }

    /// <summary>Controls next to each other, vertically centred; they wrap onto more lines when there's no room.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class Row : LayoutPanel {
        private readonly int _gap;

        public Row(params Control[] children) : this(8, children) { }

        public Row(int gap, params Control[] children) {
            _gap = Theme.S(gap);
            foreach (var c in children) {
                c.Margin = Padding.Empty;
                Controls.Add(c);
            }
        }

        /// <summary>Width of everything on one line.</summary>
        public int NaturalWidth => Shown.Sum(WidthOf) + _gap * Math.Max(0, Shown.Count() - 1);

        protected override int Arrange(int width, bool apply) {
            int y = 0;
            var line = new List<Control>();
            int used = 0;
            void Flush() {
                if (line.Count == 0) return;
                int h = line.Max(c => HeightOf(c, WidthOf(c))), x = 0;
                foreach (var c in line) {
                    int w = WidthOf(c), own = HeightOf(c, w);
                    if (apply) Place(c, x, y + (h - own) / 2, w, own);
                    x += w + _gap;
                }
                y += h + Theme.S(6);
                line.Clear();
                used = 0;
            }
            foreach (var c in Shown) {
                int w = WidthOf(c);
                if (line.Count > 0 && used + w > width) Flush();
                line.Add(c);
                used += w + _gap;
            }
            Flush();
            return Math.Max(0, y - Theme.S(6));
        }
    }

    /// <summary>One line of a form: a label, its control, and a hint that wraps below the control.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class FormRow : LayoutPanel {
        private readonly ThemedLabel _label, _hint;
        private readonly Control _control;
        private readonly int _labelWidth, _controlWidth;

        public FormRow(string label, Control control, string hint = null, int labelWidth = 164) {
            _labelWidth = Theme.S(labelWidth);
            _control = control;
            _controlWidth = control.Width;
            _label = new ThemedLabel(label, Theme.Body, Theme.TextDim) { AutoSize = false };
            if (control is ThemedLabel text) text.AutoSize = false;
            control.Margin = Padding.Empty;
            Controls.Add(_label);
            Controls.Add(control);
            if (string.IsNullOrEmpty(hint)) return;
            _hint = new ThemedLabel(hint, Theme.Small, Theme.TextFaint) { AutoSize = false };
            Controls.Add(_hint);
        }

        /// <summary>The text below the control (only for a row that was made with one).</summary>
        public string Hint { get => _hint?.Text ?? ""; set { if (_hint != null) _hint.Text = value; } }

        /// <summary>Greys out the label and the hint along with the control.</summary>
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(true); }

        protected override int Arrange(int width, bool apply) {
            // With little room the label goes above the control instead of squeezing it.
            bool above = width < _labelWidth + Theme.S(200);
            int left = above ? 0 : _labelWidth, room = Math.Max(1, width - left);
            int labelH = _label.HeightFor(above ? width : _labelWidth - Theme.S(12));
            bool text = _control is ThemedLabel;
            bool fills = text || _control is IHeightForWidth;
            int cw = fills ? room : Math.Min(room, _controlWidth), ch = HeightOf(_control, cw);
            // The label lines up with the first line of the control: with its text, or with the middle of a field.
            int line = text ? _control.Font.Height : _control is Row or ModernTextBox or ClickableControl ? Math.Min(ch, Theme.S(32)) : _label.Font.Height;
            int labelY = above ? 0 : Math.Max(0, (line - _label.Font.Height) / 2);
            int y = above ? labelH + Theme.S(4) : 0;
            if (apply) {
                Place(_label, 0, labelY, above ? width : _labelWidth - Theme.S(12), labelH);
                Place(_control, left, y, cw, ch);
            }
            int bottom = Math.Max(y + ch, labelY + labelH);
            if (_hint == null) return bottom;
            int hintY = y + ch + Theme.S(4), hintH = _hint.HeightFor(room);
            if (apply) Place(_hint, left, hintY, room, hintH);
            return Math.Max(bottom, hintY + hintH);
        }
    }

    /// <summary>A titled panel with its content stacked below the title. Its height follows its content.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public class Section : Stack {
        public Section(string title, string subtitle = "", int gap = 14) : base(gap) {
            BackColor = Theme.Surface;
            Padding = Theme.Pad(18, 14, 18, 18);
            Header = Add(new CardHeader(title, subtitle));
            Header.Dock = DockStyle.None;
            Header.Height = Theme.S(subtitle.Length > 0 ? 38 : 22);
        }

        public CardHeader Header { get; }

        /// <summary>Puts controls at the right end of the title.</summary>
        public void AddTools(params Control[] tools) {
            foreach (var t in tools) t.Margin = new Padding(Theme.S(8), 0, 0, 0);
            Header.Tools.Controls.AddRange(tools);
            Header.Height = Math.Max(Header.Height, tools.Max(t => t.Height));
        }

        /// <summary>Adds a labelled form line.</summary>
        public FormRow AddRow(string label, Control control, string hint = null) => Add(new FormRow(label, control, hint));
    }

    /// <summary>One point of a list. The text wraps next to the bullet, not under it.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class BulletItem : ThemedControl, IHeightForWidth {
        public BulletItem(string text) {
            Text = text;
            ForeColor = Theme.TextDim;
        }

        private static int Indent => Theme.S(14);

        public int HeightFor(int width) => Theme.TextHeight(Text, Font, width - Indent);

        protected override void OnPaint(PaintEventArgs e) {
            float dot = Theme.Sf(4);
            Theme.HighQuality(e.Graphics);
            using (var b = new SolidBrush(Theme.TextFaint)) e.Graphics.FillEllipse(b, 0, (Font.Height - dot) / 2f + 0.5f, dot, dot);
            TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(Indent, 0, Width - Indent, Height), ForeColor, Theme.Wrapped);
        }
    }

    /// <summary>
    /// Scrolls one <see cref="LayoutPanel"/> up and down. The content is always as wide as the view, so there's never a
    /// horizontal scrollbar.
    /// </summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class ScrollHost : Panel {
        private readonly LayoutPanel _content;
        private bool _placing;

        public ScrollHost(LayoutPanel content) {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            _content = content;
            Dock = DockStyle.Fill;
            AutoScroll = true;
            BackColor = Theme.Window;
            Margin = Padding.Empty;
            Theme.ApplyDarkScrollbars(this);
            Controls.Add(content);
        }

        protected override void OnLayout(LayoutEventArgs levent) {
            if (_placing) return;
            _placing = true;
            try {
                // Whether the scrollbar will be there is worked out first: letting Windows find out would lay out everything
                // for the full width, and show a horizontal scrollbar for the part that the vertical one then covers.
                int width = Width - Padding.Horizontal;
                if (width <= 0) return;
                int height = _content.HeightFor(width);
                if (height > Height - Padding.Vertical) height = _content.HeightFor(width -= SystemInformation.VerticalScrollBarWidth);
                var pos = AutoScrollPosition;
                LayoutPanel.Place(_content, pos.X + Padding.Left, pos.Y + Padding.Top, width, height);
                base.OnLayout(levent);
            } finally {
                _placing = false;
            }
        }

        // Jumping to a control that gets the focus would scroll a long section to its top while something in it is used.
        protected override Point ScrollToControl(Control activeControl) =>
            activeControl != null && ClientRectangle.IntersectsWith(RectangleToClient(activeControl.RectangleToScreen(activeControl.ClientRectangle)))
                ? DisplayRectangle.Location
                : base.ScrollToControl(activeControl);

        protected override void OnScroll(ScrollEventArgs se) { base.OnScroll(se); Invalidate(true); }
        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Invalidate(true); }
    }
}
