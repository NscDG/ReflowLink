// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Drawing;
using System.Windows.Forms;
using ReflowLink.UI.Controls;

namespace ReflowLink.UI {
    /// <summary>Edits a profile's notes (board, paste, nozzle, what worked…). They're saved with the profile file.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class NotesDialog : DialogBase {
        private readonly NotesField _field;

        private NotesDialog(string profileName, string notes) : base("Notes for " + profileName) {
            ClientSize = new Size(Theme.S(540), Theme.S(400));
            int pad = Theme.S(20), width = ClientSize.Width - pad * 2;
            var hint = new ThemedLabel("Board, solder paste, nozzle, what worked and what didn't. Saved with the profile file (not in the controller).",
                Theme.Small, Theme.TextDim) { AutoSize = false };
            hint.SetBounds(pad, Theme.S(16), width, hint.HeightFor(width));
            _field = new NotesField(notes ?? "");
            int top = hint.Bottom + Theme.S(10);
            _field.SetBounds(pad, top, width, ClientSize.Height - FooterHeight - Theme.S(16) - top);
            Controls.Add(_field);
            Controls.Add(hint);

            // Enter starts a new line in the text, so no button takes it; Tab goes on to OK and Cancel.
            AddButton("OK", ButtonKind.Primary, () => { DialogResult = DialogResult.OK; Close(); });
            CancelButton = AddButton("Cancel", ButtonKind.Secondary, () => { DialogResult = DialogResult.Cancel; Close(); });
            ActiveControl = _field;
        }

        /// <summary>Shows the editor; returns the new notes, or null when cancelled.</summary>
        public static string Edit(IWin32Window owner, string profileName, string notes) {
            using var d = new NotesDialog(profileName, notes);
            return d.ShowDialog(owner) == DialogResult.OK ? d._field.Notes : null;
        }

        /// <summary>A text field of several lines that looks like the other fields.</summary>
        [System.ComponentModel.DesignerCategory("Code")]
        private sealed class NotesField : ThemedControl {
            private readonly TextBox _box;

            public NotesField(string notes) {
                _box = new TextBox {
                    Multiline = true,
                    AcceptsReturn = true,
                    ScrollBars = ScrollBars.Vertical,
                    BorderStyle = BorderStyle.None,
                    BackColor = Theme.Input,
                    ForeColor = Theme.Text,
                    Font = Theme.Body,
                    // The text box needs Windows' line ends; the profile keeps plain ones.
                    Text = notes.Replace("\r\n", "\n").Replace("\n", "\r\n"),
                };
                _box.Select(_box.TextLength, 0);
                _box.GotFocus += (s, e) => Invalidate();
                _box.LostFocus += (s, e) => Invalidate();
                Theme.ApplyDarkScrollbars(_box);
                Controls.Add(_box);
            }

            public string Notes => _box.Text.Replace("\r\n", "\n").TrimEnd();

            protected override void OnResize(EventArgs e) {
                base.OnResize(e);
                _box?.SetBounds(Theme.S(10), Theme.S(8), Width - Theme.S(12), Height - Theme.S(16));
            }

            /// <summary>The frame passes the focus on to the text in it.</summary>
            protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); _box.Focus(); }

            protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); _box.Focus(); }

            protected override void OnPaint(PaintEventArgs e) {
                var g = e.Graphics;
                Theme.HighQuality(g);
                bool focused = _box.Focused;
                using var p = Theme.Rounded(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Theme.Radius);
                using var b = new SolidBrush(Theme.Input);
                using var pen = new Pen(focused ? Theme.Accent : Theme.Blend(Theme.Border, Theme.BorderStrong, 0.4f), focused ? Theme.Sf(1.4f) : 1f);
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
        }
    }
}
