// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Drawing;
using System.Windows.Forms;
using ReflowLink.Services;
using ReflowLink.UI.Controls;

namespace ReflowLink.UI {
    public enum DialogTone { Info, Warning, Error, Question }

    /// <summary>Themed replacement for MessageBox.</summary>
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class DarkDialog : DialogBase {
        private readonly DialogTone _tone;
        private readonly string _title, _message;
        private bool _answered;

        private DarkDialog(string title, string message, DialogTone tone, string[] buttons, int defaultIndex, int cancelIndex, ButtonKind kind) : base("ReflowLink") {
            _tone = tone;
            _title = title;
            _message = message ?? "";

            // As wide as the title or the text needs, between a small and a comfortable reading width.
            int left = TextLeft, pad = Theme.S(24);
            int needed = Math.Max(Theme.TextWidth(title, Theme.Heading), _message.Length > 160 ? Theme.S(460) : Theme.S(360));
            int textW = Math.Max(Theme.S(340), Math.Min(Theme.S(460), needed + 2));
            int bodyH = Theme.TextHeight(title, Theme.Heading, textW) + Theme.S(8) + Theme.TextHeight(_message, Theme.Body, textW);
            // Three long button texts can need more room than the message.
            int buttonsW = Theme.S(24);
            for (int i = 0; i < buttons.Length; i++) {
                int index = i;
                // A dangerous dialog marks its first button, the one that goes ahead. Otherwise it's the default that stands out.
                bool marked = kind == ButtonKind.Danger ? i == 0 : i == defaultIndex;
                var b = AddButton(buttons[i], marked ? kind : ButtonKind.Secondary, () => Answer(index));
                buttonsW += b.Width + b.Margin.Horizontal;
                if (i == defaultIndex) AcceptButton = b;
                if (i == cancelIndex) CancelButton = b;
            }
            SetDefaults((ModernButton)AcceptButton, (ModernButton)CancelButton);
            ClientSize = new Size(Math.Max(left + textW + pad, buttonsW + pad), pad + bodyH + pad + FooterHeight);
            // Closing the window answers the same as Escape.
            Result = cancelIndex;
        }

        public int Result { get; private set; }

        private static int TextLeft => Theme.S(24 + 22 + 14);

        private void Answer(int index) {
            Result = index;
            _answered = true;
            DialogResult = DialogResult.OK;
            Close();
        }

        protected override void OnPaint(PaintEventArgs e) {
            base.OnPaint(e);
            var g = e.Graphics;
            Theme.HighQuality(g);
            var (color, glyph) = _tone switch {
                DialogTone.Warning => (Theme.Yellow, Glyph.Warning),
                DialogTone.Error => (Theme.Red, Glyph.Warning),
                DialogTone.Question => (Theme.Accent, Glyph.Info),
                _ => (Theme.Blue, Glyph.Info),
            };
            int pad = Theme.S(24), icon = Theme.S(22);
            IconPainter.Draw(g, glyph, new RectangleF(pad, pad + (Theme.Heading.Height - icon) / 2f, icon, icon), color);
            int w = ClientSize.Width - TextLeft - pad, titleH = Theme.TextHeight(_title, Theme.Heading, w);
            TextRenderer.DrawText(g, _title, Theme.Heading, new Rectangle(TextLeft, pad, w, titleH), Theme.Text, Theme.Wrapped);
            TextRenderer.DrawText(g, _message, Theme.Body, new Rectangle(TextLeft, pad + titleH + Theme.S(8), w, ClientSize.Height), Theme.TextDim, Theme.Wrapped);
        }

        /// <summary>Shows the dialog and returns the button that was chosen.</summary>
        /// <param name="defaultIndex">Button for Enter; it has the focus.</param>
        /// <param name="kind"><see cref="ButtonKind.Danger"/> marks the first button as the dangerous one.</param>
        /// <param name="cancelIndex">Answer for Escape and for closing the window: the last button unless given.</param>
        public static int Show(IWin32Window owner, string title, string message, DialogTone tone, string[] buttons, int defaultIndex = 0,
            ButtonKind kind = ButtonKind.Primary, int? cancelIndex = null) {
            using var d = new DarkDialog(title, message, tone, buttons, defaultIndex, cancelIndex ?? buttons.Length - 1, kind);
            if (owner == null) d.StartPosition = FormStartPosition.CenterScreen;
            AppLog.Write(tone switch { DialogTone.Error => "ERROR", DialogTone.Warning => "WARN", _ => "INFO" }, $"Dialog \"{title}\": {message}");
            d.ShowDialog(owner);
            if (buttons.Length > 1) AppLog.Info($"Dialog \"{title}\": {(d._answered ? "answered" : "closed, taken as")} \"{buttons[d.Result]}\"");
            return d.Result;
        }

        public static void Error(IWin32Window owner, string title, string message) =>
            Show(owner, title, message, DialogTone.Error, ["OK"]);

        /// <param name="danger">Marks <paramref name="yes"/> in red and makes <paramref name="no"/> the answer for Enter.</param>
        public static bool Confirm(IWin32Window owner, string title, string message, string yes = "Continue", string no = "Cancel", bool danger = false) =>
            Show(owner, title, message, danger ? DialogTone.Warning : DialogTone.Question, [yes, no], danger ? 1 : 0, danger ? ButtonKind.Danger : ButtonKind.Primary) == 0;
    }
}
