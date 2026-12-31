using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ScarlettHost
{
    /// <summary>What the window shows, made anew at each look; it is drawn again only when something in it changed.</summary>
    internal sealed record HostView(string Name, string Headline, IReadOnlyList<HostCheck> Checks, IReadOnlyList<PairedClient> Handhelds, bool PairingPaused)
    {
        public bool SameAs(HostView? other) => other != null && Name == other.Name && Headline == other.Headline && PairingPaused == other.PairingPaused
            && Checks.SequenceEqual(other.Checks) && Handhelds.Select(h => (h.Id, h.Name, h.PairedAt)).SequenceEqual(other.Handhelds.Select(h => (h.Id, h.Name, h.PairedAt)));
    }

    /// <summary>
    /// Scarlett Host's window: what streaming needs on this PC, a line each with how it stands and at most one button, then
    /// the paired handhelds and how to pair one. It decides nothing itself: <see cref="HostChecks"/> writes the lines and
    /// <see cref="TrayApp"/> does what the buttons say.
    /// </summary>
    internal sealed class HostWindow : Form
    {
        private const int Wide = 600, Side = 24;

        private static bool Contrast => SystemInformation.HighContrast;
        private static Color Back => Contrast ? SystemColors.Window : Color.FromArgb(18, 18, 18);
        private static Color Card => Contrast ? SystemColors.Window : Color.FromArgb(32, 32, 32);
        private static Color Ink => Contrast ? SystemColors.WindowText : Color.White;
        private static Color Quiet => Contrast ? SystemColors.WindowText : Color.FromArgb(178, 178, 178);

        private readonly Action<HostAction> _do;
        private readonly Action<PairedClient> _forget;
        private readonly Action _allowPairing, _updates, _openLog, _remove, _quit;
        private readonly Bitmap _logo;
        private readonly List<Font> _fonts = new();
        private HostView? _view;
        private Panel? _page;

        public HostWindow(Icon icon, Action<HostAction> act, Action<PairedClient> forget, Action allowPairing, Action updates, Action openLog, Action remove, Action quit)
        {
            (_do, _forget, _allowPairing, _updates, _openLog, _remove, _quit) = (act, forget, allowPairing, updates, openLog, remove, quit);
            using (var large = new Icon(icon, 256, 256)) _logo = large.ToBitmap();
            Text = "Scarlett Host";
            Icon = icon;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.Manual; // Render centres it, once it knows how tall it is
            // Sizes are worked out here for the screen's scaling, as the lines are made anew while it is open.
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Back;
            ForeColor = Ink;
        }

        private int Px(int at96) => (int)Math.Round(at96 * DeviceDpi / 96.0);

        private Font Letters(float at96, bool bold = false)
        {
            var font = new Font(bold ? "Segoe UI Semibold" : "Segoe UI", at96 * DeviceDpi / 96f, FontStyle.Regular, GraphicsUnit.Pixel);
            _fonts.Add(font);
            return font;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dark = Contrast ? 0 : 1;
            _ = DwmSetWindowAttribute(Handle, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            if (_view is { } view) { _view = null; Render(view); }
        }

        /// <summary>Draws what is so now. Whatever has the keyboard keeps it when it is still there.</summary>
        public void Render(HostView view)
        {
            if (view.SameAs(_view)) return;
            _view = view;
            string? focused = ActiveControl?.Name;
            int scrolled = _page == null ? 0 : -_page.AutoScrollPosition.Y;
            var old = _page;
            var oldFonts = _fonts.ToArray();
            _fonts.Clear();

            SuspendLayout();
            var page = new Panel { Dock = DockStyle.Fill, BackColor = Back };
            page.SuspendLayout();
            int y = Px(20);
            Add(page, new PictureBox { Image = _logo, SizeMode = PictureBoxSizeMode.Zoom, TabStop = false }, Px(Side), y, Px(44), Px(44));
            int beside = Px(Side + 44 + 14);
            Write(page, "Scarlett Host", Letters(20, bold: true), Ink, beside, y - Px(3), Px(Wide - Side) - beside);
            y += Math.Max(Px(44), Px(24) + Write(page, view.Headline, Letters(14), Quiet, beside, y + Px(24), Px(Wide - Side) - beside)) + Px(18);

            foreach (var check in view.Checks) y = Line(page, check, y) + Px(6);

            y += Px(14);
            y += Write(page, "Paired handhelds", Letters(14, bold: true), Ink, Px(Side), y, Px(Wide - 2 * Side)) + Px(6);
            foreach (var handheld in view.Handhelds)
                y = Row(page, null, handheld.Name, $"Paired {handheld.PairedAt.LocalDateTime:d MMMM yyyy}", "Forget…", $"Forget {handheld.Name}", "forget-" + handheld.Id, false, () => _forget(handheld), y) + Px(6);
            if (view.PairingPaused)
                y = Row(page, CheckState.Problem, "Pairing is paused", "Too many wrong PINs or requests, or a PIN closed here: for a while, handhelds can't pair.", "Allow again", "Let handhelds pair again", "allow-again", true, _allowPairing, y) + Px(6);
            y += Write(page, $"{(view.Handhelds.Count == 0 ? "To pair a handheld" : "To pair another one")}, open Scarlett on it: Settings → Library → Streaming → Pair with a PC. "
                + $"Choose {view.Name}, then type the PIN that shows up here. Streaming needs Scarlett's Experimental update channel.", Letters(13), Quiet, Px(Side), y + Px(2), Px(Wide - 2 * Side)) + Px(18);

            int x = Px(Side);
            foreach (var (text, act) in new[] { ("Check for updates", _updates), ("Open the log", _openLog), ("Remove Scarlett Host…", _remove), ("Quit", _quit) })
            {
                var link = new LinkLabel
                {
                    Text = text, Name = text, AutoSize = true, Font = Letters(13), LinkColor = Quiet, ActiveLinkColor = Ink, VisitedLinkColor = Quiet,
                    LinkBehavior = LinkBehavior.HoverUnderline, BackColor = Back, Location = new Point(x, y), UseMnemonic = false,
                };
                link.LinkClicked += (_, _) => act();
                page.Controls.Add(link);
                x += link.PreferredWidth + Px(20);
            }
            string version = "Version " + Application.ProductVersion.Split('+')[0];
            var small = Letters(12);
            int across = TextRenderer.MeasureText(version, small).Width + Px(4);
            Write(page, version, small, Quiet, Px(Wide - Side) - across, y + Px(1), across);
            y += Px(20 + 18);

            page.ResumeLayout(false);
            Controls.Add(page);
            page.BringToFront();
            var screen = Screen.FromControl(this).WorkingArea;
            int most = screen.Height - (Height - ClientSize.Height) - Px(24);
            bool scrolls = page.AutoScroll = y > most;
            ClientSize = new Size(Px(Wide) + (scrolls ? SystemInformation.GetVerticalScrollBarWidthForDpi(DeviceDpi) : 0), Math.Min(y, most));
            _page = page;
            ResumeLayout(true);
            if (!Visible && old == null) Location = new Point(screen.Left + (screen.Width - Width) / 2, screen.Top + (screen.Height - Height) / 2);
            else if (Bottom > screen.Bottom) Top = Math.Max(screen.Top, screen.Bottom - Height);
            if (scrolls) page.AutoScrollPosition = new Point(0, scrolled);
            if (focused is { Length: > 0 } && page.Controls.Find(focused, true).FirstOrDefault() is { } again) ActiveControl = again;
            if (old != null)
            {
                Controls.Remove(old);
                old.Dispose();
            }
            foreach (var font in oldFonts) font.Dispose();
        }

        private int Line(Panel page, HostCheck check, int y) => Row(page, check.State, check.Title, check.Detail, check.Button,
            check.Button == null ? "" : $"{check.Title}: {check.Button}", "check-" + check.Title, check.State is CheckState.ToDo or CheckState.Problem, () => _do(check.Action), y);

        /// <summary>One line: a sign, what it is about over how it stands, and its button on the right. Gives where it ends.</summary>
        private int Row(Panel page, CheckState? state, string title, string detail, string? button, string spoken, string name, bool first, Action act, int y)
        {
            var card = new Panel { BackColor = Card, BorderStyle = Contrast ? BorderStyle.FixedSingle : BorderStyle.None };
            int wide = Px(Wide - 2 * Side), pad = Px(14), left = pad, right = wide - pad;
            if (state is { } sign)
            {
                Add(card, new Sign(sign, Ink) { BackColor = Card }, pad, Px(15), Px(20), Px(20));
                left = pad + Px(20 + 12);
            }
            Button? press = null;
            if (button != null)
            {
                bool filled = first && !Contrast;
                press = new Button
                {
                    Text = button, Name = name, AccessibleName = spoken, UseMnemonic = false, FlatStyle = Contrast ? FlatStyle.Standard : FlatStyle.Flat,
                    Font = Letters(13, bold: filled), BackColor = filled ? Color.White : Card, ForeColor = filled ? Color.Black : Ink, Cursor = Cursors.Hand,
                };
                if (!Contrast)
                {
                    press.FlatAppearance.BorderColor = filled ? Color.White : Color.FromArgb(96, 96, 96);
                    press.FlatAppearance.MouseOverBackColor = filled ? Color.FromArgb(214, 214, 214) : Color.FromArgb(56, 56, 56);
                    press.FlatAppearance.MouseDownBackColor = filled ? Color.FromArgb(180, 180, 180) : Color.FromArgb(72, 72, 72);
                }
                press.Click += (_, _) => act();
                int width = Math.Max(Px(96), TextRenderer.MeasureText(button, press.Font).Width + Px(28));
                right -= width + Px(14);
                Add(card, press, wide - pad - width, 0, width, Px(32));
            }
            int text = Px(12);
            text += Write(card, title, Letters(14, bold: true), Ink, left, text, right - left) + Px(1);
            text += Write(card, detail, Letters(13), Quiet, left, text, right - left) + Px(12);
            if (press != null) press.Top = (text - press.Height) / 2;
            Add(page, card, Px(Side), y, wide, text);
            return y + text;
        }

        private static void Add(Control to, Control control, int x, int y, int width, int height)
        {
            control.SetBounds(x, y, width, height);
            to.Controls.Add(control);
        }

        /// <summary>A text that takes the lines it needs; gives its height.</summary>
        private static int Write(Control to, string text, Font font, Color color, int x, int y, int width)
        {
            int height = TextRenderer.MeasureText(text, font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
            Add(to, new Label { Text = text, Font = font, ForeColor = color, BackColor = to.BackColor, UseMnemonic = false, Padding = Padding.Empty, Margin = Padding.Empty }, x, y, width, height);
            return height;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing) return;
            foreach (var font in _fonts) font.Dispose();
            _logo.Dispose();
        }

        /// <summary>How a line stands, told by its shape as well as its colour: a tick, an exclamation mark, dots, an empty ring.</summary>
        private sealed class Sign : Control
        {
            private readonly CheckState _state;
            private readonly Color _ink;

            public Sign(CheckState state, Color ink)
            {
                (_state, _ink) = (state, ink);
                SetStyle(ControlStyles.Selectable, false);
                TabStop = false;
                AccessibleRole = AccessibleRole.Graphic;
                AccessibleName = state switch
                {
                    CheckState.Good => "Ready", CheckState.ToDo => "To do", CheckState.Problem => "Problem", CheckState.Busy => "Working", _ => "Optional",
                };
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float s = Math.Min(Width, Height) - 1, line = Math.Max(1.5f, s / 11);
                var color = Contrast ? _ink : _state switch
                {
                    CheckState.Good => Color.FromArgb(108, 203, 95), CheckState.ToDo => Color.FromArgb(252, 200, 60), CheckState.Problem => Color.FromArgb(255, 107, 98),
                    _ => Color.FromArgb(140, 140, 140),
                };
                using var pen = new Pen(color, line) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                using var fill = new SolidBrush(color);
                g.DrawEllipse(pen, line / 2, line / 2, s - line, s - line);
                switch (_state)
                {
                    case CheckState.Good:
                        g.DrawLines(pen, [new PointF(s * .30f, s * .52f), new PointF(s * .45f, s * .67f), new PointF(s * .71f, s * .36f)]);
                        break;
                    case CheckState.ToDo or CheckState.Problem:
                        g.DrawLine(pen, s / 2, s * .27f, s / 2, s * .55f);
                        g.FillEllipse(fill, s / 2 - line * .7f, s * .70f - line * .7f, line * 1.4f, line * 1.4f);
                        break;
                    case CheckState.Busy:
                        foreach (var x in new[] { .30f, .5f, .70f }) g.FillEllipse(fill, s * x - line * .7f, s / 2 - line * .7f, line * 1.4f, line * 1.4f);
                        break;
                }
            }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    }
}
