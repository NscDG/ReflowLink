// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using ReflowLink.Protocol;
using ReflowLink.UI.Controls;

namespace ReflowLink.UI.Pages {
    [System.ComponentModel.DesignerCategory("Code")]
    public sealed class ConsolePage : PageBase {
        private const int MaxLines = 4000;
        /// <summary>The hex bytes start in the same column, after the readable text.</summary>
        private const int BodyWidth = 30;

        /// <summary>One line of the log.</summary>
        private sealed class Line(DateTime time, TrafficKind kind, bool poll, string body, string hex) {
            public DateTime Time { get; } = time;
            public TrafficKind Kind { get; } = kind;
            public bool Poll { get; } = poll;
            public string Body { get; } = body;
            /// <summary>The bytes in hex; empty when they aren't shown.</summary>
            public string Hex { get; } = hex;
        }

        private readonly ControllerChannel _channel;
        private readonly CardHeader _manualHeader;
        private readonly RichTextBox _log;
        private readonly ToggleSwitch _showPoll, _showHex, _pause;
        private readonly ModernTextBox _mnemonic, _value;
        private readonly ModernButton[] _commands;
        private readonly List<Line> _lines = [];
        // The box doesn't show the lines of the list: they came while the page was hidden.
        private bool _stale;

        public ConsolePage(AppState state, ControllerChannel channel)
            : base(state, $"{channel.Name} Console", $"Raw serial traffic and manual parameter access for the {channel.Name} controller") {
            _channel = channel;
            var tip = Theme.CreateToolTip();

            // ---------------------------------------------------------------- manual access
            _mnemonic = new ModernTextBox { Width = Theme.S(72), Placeholder = "PV" };
            _mnemonic.InnerTextBox.MaxLength = 2;
            _mnemonic.Committed += async (s, e) => { if (_mnemonic.InnerTextBox.Focused) await ManualRead(_mnemonic.Text.Trim()); };
            _value = new ModernTextBox { Width = Theme.S(150), Placeholder = "Value to write" };
            var read = new ModernButton("Read", Glyph.Download);
            read.Click += async (s, e) => await ManualRead(_mnemonic.Text.Trim());
            var write = new ModernButton("Write", Glyph.Send);
            write.Click += async (s, e) => await ManualWrite();
            var quick = new List<ModernButton>();
            foreach (string mn in new[] { "PV", "SP", "OP", "OS", "SW", "SE", "ch", "Hb", "SL", "r1", "l1", "t1" }) {
                var b = new ModernButton(mn, Glyph.None, ButtonKind.Ghost) { Height = Theme.S(28), Font = Theme.Mono };
                b.FitWidth();
                b.Click += async (s, e) => { _mnemonic.Text = mn; await ManualRead(mn); };
                quick.Add(b);
            }
            _commands = [read, write, .. quick];

            var manual = new Section("Manual access", " ", 10);
            _manualHeader = manual.Header;
            manual.AddRow("Parameter", new Row(_mnemonic, _value, read, write));
            manual.AddRow("Quick read", new Row(2, [.. quick]));
            manual.Add(new ThemedLabel(
                "Parameters are two-letter codes, and capitals matter. r1–r8 = ramp (or END), l1–l8 = target, t1–t8 = hold, in the controller's own units "
                + $"(Settings → {(channel.IsBed ? "Connections" : "Station")}); ch = pattern 0–9, OS = program control (>0000 stop, >0002 run, >0003 hold).", Theme.Small, Theme.TextFaint), 2);
            manual.Add(new ThemedLabel("A value is written exactly as typed: ReflowLink's temperature limits and checks don't apply here.", Theme.Small, Theme.Yellow), -4);

            // ---------------------------------------------------------------- log
            _log = new RichTextBox {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                BackColor = Theme.Input,
                ForeColor = Theme.Text,
                Font = Theme.Mono,
                WordWrap = false,
                DetectUrls = false,
                HideSelection = false,
            };
            Theme.ApplyDarkScrollbars(_log);
            var well = new CardPanel { Dock = DockStyle.Fill, BackColor = Theme.Input, Padding = Theme.Pad(12, 10, 4, 6) };
            well.Controls.Add(_log);

            _showPoll = new ToggleSwitch("Polling");
            _showHex = new ToggleSwitch("Hex") { Checked = true };
            _pause = new ToggleSwitch("Pause");
            var copy = new ModernButton("", Glyph.Copy);
            copy.Click += (s, e) => CopyLog();
            var save = new ModernButton("", Glyph.Save);
            save.Click += (s, e) => SaveLog();
            var clear = new ModernButton("", Glyph.Trash);
            clear.Click += (s, e) => { _lines.Clear(); _log.Clear(); };
            tip.SetToolTip(_showPoll, "Also show the background telemetry polling");
            tip.SetToolTip(_showHex, "Show the bytes of new lines in hex too");
            tip.SetToolTip(_pause, "Leave out what comes in from now on");
            tip.SetToolTip(copy, "Copy the log");
            tip.SetToolTip(save, "Save the log to a text file");
            tip.SetToolTip(clear, "Clear the log");
            foreach (var t in new[] { _showPoll, _showHex, _pause }) t.Margin = Theme.Pad(14, 3, 0, 0);
            copy.Margin = Theme.Pad(18, 0, 0, 0);
            save.Margin = clear.Margin = Theme.Pad(8, 0, 0, 0);

            var header = new CardHeader("Serial traffic", "TX is sent to the controller, RX comes from it");
            header.Tools.Controls.AddRange([_showPoll, _showHex, _pause, copy, save, clear]);
            var traffic = new CardPanel { Padding = Theme.Pad(18, 14, 18, 18) };
            traffic.Controls.Add(well);
            traffic.Controls.Add(header);

            Controls.Add(new Split(manual, traffic) { Dock = DockStyle.Fill });

            _channel.Device.Traffic += OnTraffic;
            _channel.Device.StateChanged += (s, e) => UpdateButtons();
            State.BusyChanged += UpdateButtons;
            UpdateButtons();
            AddInfo("Console ready. Manual commands appear here; switch on “Polling” to see the background telemetry too.");
        }

        /// <summary>Two panels below each other: the first as high as its content, the second in the room that's left.</summary>
        private sealed class Split : Panel {
            private readonly LayoutPanel _top;
            private readonly Control _rest;

            public Split(LayoutPanel top, Control rest) {
                BackColor = Theme.Window;
                _top = top;
                _rest = rest;
                Controls.Add(top);
                Controls.Add(rest);
            }

            protected override void OnLayout(LayoutEventArgs levent) {
                if (_rest == null || Width <= 0) return;
                int height = _top.HeightFor(Width), y = height + Theme.S(12);
                _top.SetBounds(0, 0, Width, height);
                _rest.SetBounds(0, y, Width, Math.Max(Theme.S(120), Height - y));
            }
        }

        private void UpdateButtons() {
            bool connected = _channel.Device.IsConnected;
            foreach (var b in _commands) b.Enabled = connected && !State.Busy;
            _manualHeader.Subtitle = connected ? "Read or write a single controller parameter" : $"Connect the {_channel.Name} controller to read or write its parameters";
        }

        /// <summary>The log isn't kept up to date while the page is hidden: with Polling on, that's several lines a second for nobody.</summary>
        public override void OnShown() {
            if (_stale) Rebuild();
        }

        // ---------------------------------------------------------------- log

        private void OnTraffic(TrafficEntry e) {
            if (_pause.Checked) return;
            if (e.IsPoll && !_showPoll.Checked && e.Kind != TrafficKind.Error) return;
            string body = e.Bytes == null ? e.Text ?? "" : Pc410Protocol.Describe(e.Bytes, 0, e.Bytes.Length);
            string hex = e.Bytes != null && _showHex.Checked ? Pc410Protocol.ToHex(e.Bytes, 0, e.Bytes.Length) : "";
            Add(new Line(e.Time, e.Kind, e.IsPoll, OneLine(body), hex));
        }

        private void AddInfo(string text) => Add(new Line(DateTime.Now, TrafficKind.Info, false, OneLine(text), ""));

        /// <summary>One entry is one line, also when an error message has several.</summary>
        private static string OneLine(string text) => text.Replace("\r", "").Replace("\n", " ");

        private void Add(Line line) {
            _lines.Add(line);
            if (!Visible) _stale = true;
            int cut = _lines.Count > MaxLines ? MaxLines / 4 : 0;
            _lines.RemoveRange(0, cut);
            if (_stale) return;
            if (cut > 0 && _log.GetFirstCharIndexFromLine(cut) is > 0 and var end) {
                _log.Select(0, end);
                _log.ReadOnly = false;
                _log.SelectedText = "";
                _log.ReadOnly = true;
            }
            _log.Select(_log.TextLength, 0);
            foreach (var (text, color) in Parts(line)) {
                _log.SelectionColor = color;
                _log.AppendText(text);
            }
            _log.AppendText(Environment.NewLine);
            _log.ScrollToCaret();
        }

        private static string TagOf(TrafficKind kind) => kind switch {
            TrafficKind.Tx => "TX ",
            TrafficKind.Rx => "RX ",
            TrafficKind.Error => "ERR",
            _ => "   ",
        };

        /// <summary>A line as it's shown, in pieces of one colour.</summary>
        private static IEnumerable<(string Text, Color Color)> Parts(Line line) {
            yield return (line.Time.ToString("HH:mm:ss.fff") + "  ", Theme.TextFaint);
            yield return (TagOf(line.Kind) + "  ", line.Kind switch {
                TrafficKind.Tx => Theme.Blue,
                TrafficKind.Rx => Theme.Green,
                TrafficKind.Error => Theme.Red,
                _ => Theme.TextDim,
            });
            yield return (line.Hex.Length > 0 ? line.Body.PadRight(BodyWidth) : line.Body, line.Kind == TrafficKind.Info || line.Poll ? Theme.TextDim : Theme.Text);
            if (line.Hex.Length > 0) yield return ("  " + line.Hex, Theme.TextFaint);
        }

        /// <summary>Fills the box with the whole list. As one RTF text: adding thousands of lines one by one would take seconds.</summary>
        private void Rebuild() {
            _stale = false;
            var colors = new List<Color>();
            var body = new StringBuilder();
            foreach (var line in _lines) {
                foreach (var (text, color) in Parts(line)) {
                    int c = colors.IndexOf(color);
                    if (c < 0) {
                        c = colors.Count;
                        colors.Add(color);
                    }
                    body.Append(@"\cf").Append(c + 1).Append(' ');
                    foreach (char ch in text) {
                        if (ch is '\\' or '{' or '}') body.Append('\\').Append(ch);
                        else if (ch < 128) body.Append(ch);
                        else body.Append(@"\u").Append((short)ch).Append('?');
                    }
                }
                body.AppendLine(@"\par");
            }
            string table = string.Concat(colors.Select(c => $@"\red{c.R}\green{c.G}\blue{c.B};"));
            int size = (int)Math.Round(Theme.Mono.SizeInPoints * 2);
            _log.Rtf = $@"{{\rtf1\ansi\deff0\uc1{{\fonttbl{{\f0\fnil {Theme.Mono.Name};}}}}{{\colortbl ;{table}}}\f0\fs{size}{Environment.NewLine}{body}}}";
            // Whether the last line break of an RTF text counts differs between Windows versions.
            if (_log.TextLength > 0 && !_log.Text.EndsWith("\n", StringComparison.Ordinal)) _log.AppendText(Environment.NewLine);
            _log.Select(_log.TextLength, 0);
            _log.ScrollToCaret();
        }

        private string PlainText() => string.Concat(_lines.Select(l => string.Concat(Parts(l).Select(p => p.Text)).TrimEnd() + Environment.NewLine));

        private void CopyLog() {
            if (_lines.Count == 0) return;
            try {
                Clipboard.SetText(PlainText());
                State.SetStatus("Log copied to the clipboard", StatusKind.Success);
            } catch (Exception ex) { State.SetStatus("Couldn't copy the log: " + ex.Message, StatusKind.Error); }
        }

        private void SaveLog() {
            using var d = new SaveFileDialog { Filter = "Text file (*.txt)|*.txt", FileName = $"ReflowLink_{_channel.ShortName}_serial_{DateTime.Now:yyyy-MM-dd_HHmmss}.txt" };
            if (d.ShowDialog(this) != DialogResult.OK) return;
            try {
                File.WriteAllText(d.FileName, PlainText(), Encoding.UTF8);
                State.SetStatus("Log saved to " + d.FileName, StatusKind.Success);
            } catch (Exception ex) { DarkDialog.Error(FindForm(), "Couldn't save the log", ex.Message); }
        }

        // ---------------------------------------------------------------- manual access

        private async Task ManualRead(string mn) {
            if (mn.Length != 2) { State.SetStatus("Enter a two-letter parameter code", StatusKind.Warning); return; }
            var (ok, v) = await State.RunOnAsync(_channel, $"Reading {_channel.ShortName} {mn}", (d, p, ct) => d.Client.Read(mn));
            if (!ok) return;
            AddInfo($"{mn} = {v}");
            _value.Text = v.Trim();
        }

        private async Task ManualWrite() {
            string mn = _mnemonic.Text.Trim();
            string v = _value.Text.Trim();
            if (mn.Length != 2) { State.SetStatus("Enter a two-letter parameter code", StatusKind.Warning); return; }
            if (v.Length == 0) { State.SetStatus("Enter a value to write", StatusKind.Warning); return; }
            if (!DarkDialog.Confirm(FindForm(), $"Write {mn} = {v} to the {_channel.Name} controller?",
                    "The value is sent exactly as typed, without ReflowLink's checks. Writing the wrong parameter can change controller behaviour.", "Write", "Cancel", true))
                return;
            var (ok, _) = await State.RunOnAsync(_channel, $"Writing {_channel.ShortName} {mn}", d => d.Client.Write(mn, v));
            if (ok) AddInfo($"{mn} = {v} written and accepted");
        }
    }
}
