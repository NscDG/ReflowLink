// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Drawing;
using System.Windows.Forms;
using ReflowLink.UI.Controls;

namespace ReflowLink.UI {
    /// <summary>What the dialogs have in common: the dark title bar, and a row of buttons at the bottom right.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public abstract class DialogBase : Form {
        private readonly FlowLayoutPanel _buttons;

        protected DialogBase(string caption) {
            Text = caption;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Surface;
            ForeColor = Theme.Text;
            Font = Theme.Body;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            _buttons = new FlowLayoutPanel {
                Dock = DockStyle.Right,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                Padding = Theme.Pad(0, 12, 16, 12),
                BackColor = Theme.Window,
            };
            Footer = new Panel { Dock = DockStyle.Bottom, Height = FooterHeight, BackColor = Theme.Window };
            Footer.Controls.Add(_buttons);
            Controls.Add(Footer);
        }

        protected static int FooterHeight => Theme.S(56);

        /// <summary>Strip below the content; the buttons are at its right end.</summary>
        protected Panel Footer { get; }

        /// <summary>Adds a button to the right of the ones already there.</summary>
        protected ModernButton AddButton(string text, ButtonKind kind, Action click) {
            var b = new ModernButton(text, Glyph.None, kind) { Margin = new Padding(Theme.S(8), 0, 0, 0) };
            if (b.Width < Theme.S(88)) {
                b.AutoWidth = false;
                b.Width = Theme.S(88);
            }
            b.Click += (s, e) => click();
            _buttons.Controls.Add(b);
            return b;
        }

        /// <summary>Button for Enter (it also gets the focus, unless a field has it) and the one for Escape.</summary>
        protected void SetDefaults(ModernButton accept, ModernButton cancel, bool focus = true) {
            AcceptButton = accept;
            CancelButton = cancel;
            // Windows clicks the button that has the focus on Enter, whatever AcceptButton says.
            if (focus) ActiveControl = accept;
        }

        protected override void OnHandleCreated(EventArgs e) {
            base.OnHandleCreated(e);
            Theme.ApplyDarkTitleBar(this);
        }
    }
}
