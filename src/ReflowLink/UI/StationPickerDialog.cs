// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using ReflowLink.Model;
using ReflowLink.UI.Controls;

namespace ReflowLink.UI {
    /// <summary>First-run dialog: choose the station the PC410 is installed in.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class StationPickerDialog : DialogBase {
        private readonly ChoiceList _stations;

        private StationPickerDialog(string selectedId) : base("ReflowLink") {
            _stations = new ChoiceList([.. StationCatalog.All.Select(s => (s.Name, s.Controls))]) { SelectedIndex = StationCatalog.IndexOf(selectedId) };
            _stations.Confirmed += (s, e) => Accept();

            var content = new Stack(8) { Padding = Theme.Pad(24, 22, 24, 22) };
            content.Add(new ThemedLabel("Which station do you have?", Theme.Heading));
            content.Add(new ThemedLabel("ReflowLink matches the controller's units and temperature limit to your station. You can change this later in Settings.",
                Theme.Body, Theme.TextDim));
            content.Add(_stations, 8);
            int width = Theme.S(540), height = content.HeightFor(width);
            content.Bounds = new Rectangle(0, 0, width, height);
            Controls.Add(content);
            ClientSize = new Size(width, height + FooterHeight);

            AcceptButton = AddButton("Continue", ButtonKind.Primary, Accept);
            ActiveControl = _stations;
        }

        private void Accept() {
            DialogResult = DialogResult.OK;
            Close();
        }

        /// <summary>
        /// Up and Down choose a station wherever the focus is. (Windows would use them to move the focus between the controls.)
        /// Escape closes the window without choosing one.
        /// </summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
            switch (keyData) {
                case Keys.Up or Keys.Down:
                    _stations.Step(keyData == Keys.Down ? 1 : -1);
                    return true;
                case Keys.Escape:
                    Close();
                    return true;
                default:
                    return base.ProcessCmdKey(ref msg, keyData);
            }
        }

        /// <summary>
        /// Shows the picker and returns the chosen station id; null when it was closed without choosing. The units come with
        /// the station, so a station nobody chose mustn't be taken as one that was.
        /// </summary>
        public static string Pick(IWin32Window owner, string selectedId) {
            using var d = new StationPickerDialog(selectedId);
            if (owner == null) d.StartPosition = FormStartPosition.CenterScreen;
            return d.ShowDialog(owner) == DialogResult.OK ? StationCatalog.All[d._stations.SelectedIndex].Id : null;
        }
    }

    /// <summary>Choices below each other, each with a line that explains it, where one is selected.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    internal sealed class ChoiceList : ClickableControl, IHeightForWidth {
        private readonly (string Title, string Detail)[] _items;
        // The item with the keyboard outline: the selected one, unless the arrow keys don't select.
        private int _selected, _cursor, _hoverItem = -1;

        public ChoiceList(params (string Title, string Detail)[] items) {
            _items = items;
            SetStyle(ControlStyles.StandardDoubleClick, true);
        }

        public event EventHandler SelectedIndexChanged;

        /// <summary>An item was double-clicked.</summary>
        public event EventHandler Confirmed;

        /// <summary>
        /// Up and Down select. Off for a choice that takes effect at once: they then only move the outline, and Space or Enter
        /// selects it, so that the choices in between aren't applied on the way.
        /// </summary>
        public bool SelectWithArrows { get; set; } = true;

        public int SelectedIndex {
            get => _selected;
            set {
                _cursor = Math.Max(0, Math.Min(_items.Length - 1, value));
                Invalidate();
                if (_cursor == _selected) return;
                _selected = _cursor;
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>Goes up (-1) or down (1) one item.</summary>
        public void Step(int by) {
            int next = Math.Max(0, Math.Min(_items.Length - 1, _cursor + by));
            if (SelectWithArrows) SelectedIndex = next;
            else _cursor = next;
            Invalidate();
        }

        private static int TextLeft => Theme.S(42);
        private static int Pad => Theme.S(10);

        private List<Rectangle> Rows(int width) {
            var rows = new List<Rectangle>();
            int y = 0;
            foreach (var (_, detail) in _items) {
                int h = Pad * 2 + Theme.BodyBold.Height + Theme.S(1) + Theme.TextHeight(detail, Theme.Small, width - TextLeft - Theme.S(12));
                rows.Add(new Rectangle(0, y, width, h));
                y += h + Theme.S(4);
            }
            return rows;
        }

        public int HeightFor(int width) => Rows(width).Last().Bottom;

        private int ItemAt(Point p) => Rows(Width).FindIndex(r => r.Contains(p));

        protected override void OnMouseMove(MouseEventArgs e) {
            base.OnMouseMove(e);
            int i = ItemAt(e.Location);
            Cursor = i >= 0 ? Cursors.Hand : Cursors.Default;
            if (i == _hoverItem) return;
            _hoverItem = i;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e) { _hoverItem = -1; base.OnMouseLeave(e); }

        /// <summary>A click on an item, or the space bar for the one with the outline.</summary>
        protected override void OnClick(EventArgs e) {
            base.OnClick(e);
            if (e is not MouseEventArgs m) SelectedIndex = _cursor;
            else if (m.Button == MouseButtons.Left && ItemAt(m.Location) is >= 0 and var i) SelectedIndex = i;
        }

        protected override void OnDoubleClick(EventArgs e) {
            base.OnDoubleClick(e);
            if (e is not MouseEventArgs { Button: MouseButtons.Left } m || ItemAt(m.Location) is not (>= 0 and var i)) return;
            SelectedIndex = i;
            Confirmed?.Invoke(this, EventArgs.Empty);
        }

        protected override bool IsInputKey(Keys keyData) => keyData is Keys.Up or Keys.Down || base.IsInputKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e) {
            base.OnKeyDown(e);
            if (e.KeyCode is Keys.Up or Keys.Down) Step(e.KeyCode == Keys.Down ? 1 : -1);
            else if (e.KeyCode == Keys.Enter && !SelectWithArrows) SelectedIndex = _cursor;
            else return;
            e.Handled = true;
        }

        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); _cursor = _selected; }

        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics;
            Theme.HighQuality(g);
            var rows = Rows(Width);
            for (int i = 0; i < _items.Length; i++) {
                var (title, detail) = _items[i];
                bool selected = i == _selected;
                var r = new RectangleF(rows[i].X + 0.5f, rows[i].Y + 0.5f, rows[i].Width - 1.5f, rows[i].Height - 1.5f);
                if (selected || (i == _hoverItem && Enabled))
                    using (var p = Theme.Rounded(r, Theme.Radius))
                    using (var b = new SolidBrush(selected ? Theme.SurfaceRaised : Theme.Blend(ParentBack, Theme.SurfaceRaised, 0.5f)))
                        g.FillPath(b, p);

                var mark = !Enabled ? Theme.TextDisabled : selected ? Theme.Accent : Theme.BorderStrong;
                float d = Theme.Sf(15), x = Theme.Sf(13), y = rows[i].Y + Pad + (Theme.BodyBold.Height - d) / 2f;
                using (var pen = new Pen(mark, Theme.Sf(1.5f))) g.DrawEllipse(pen, x, y, d, d);
                if (selected)
                    using (var b = new SolidBrush(mark))
                        g.FillEllipse(b, x + d * 0.25f, y + d * 0.25f, d * 0.5f, d * 0.5f);

                int w = rows[i].Width - TextLeft - Theme.S(12), ty = rows[i].Y + Pad;
                TextRenderer.DrawText(g, title, Theme.BodyBold, new Rectangle(TextLeft, ty, w, Theme.BodyBold.Height), Enabled ? Theme.Text : Theme.TextDisabled, Theme.LeftMiddle);
                ty += Theme.BodyBold.Height + Theme.S(1);
                TextRenderer.DrawText(g, detail, Theme.Small, new Rectangle(TextLeft, ty, w, rows[i].Bottom - ty), Enabled ? Theme.TextDim : Theme.TextDisabled, Theme.Wrapped);
                if (i == _cursor) PaintFocus(g, r, Theme.Radius);
            }
        }
    }
}
