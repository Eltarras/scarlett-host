using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace ScarlettHost
{
    /// <summary>
    /// For somebody at this PC while a handheld streams: whose display is the main one now, and a button that ends it. A window
    /// of its own in the corner of one of this PC's monitors, as Windows would show its notifications on the handheld's display.
    /// It never takes the keyboard, and stays until it is hidden or the stream is over.
    /// </summary>
    internal sealed class DisplayNotice : Form
    {
        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var with = base.CreateParams;
                with.ExStyle |= 0x08000000 /* never in front of a game */ | 0x80 /* not in the taskbar's list */;
                return with;
            }
        }

        /// <summary>Shown on one of this PC's own monitors; null when it has none.</summary>
        public static DisplayNotice? Show(string handheld, Action bringBack)
        {
            if (Screen.AllScreens.Where(s => !s.Primary).OrderBy(s => s.Bounds.X).FirstOrDefault() is not { } screen) return null;
            var notice = new DisplayNotice(handheld, bringBack) { Location = screen.WorkingArea.Location };
            notice.Show();
            // Once it is there it has that monitor's scaling.
            var area = Screen.FromControl(notice).WorkingArea;
            notice.Location = new Point(area.Right - notice.Width - 16, area.Bottom - notice.Height - 16);
            return notice;
        }

        private DisplayNotice(string handheld, Action bringBack)
        {
            Text = "Scarlett Host";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(400, 138);
            BackColor = Color.FromArgb(32, 32, 32);
            ForeColor = Color.White;
            Controls.Add(new Label { Text = $"{handheld} is streaming from this PC", UseMnemonic = false, AutoEllipsis = true, Bounds = new Rectangle(16, 12, 368, 24), Font = new Font("Segoe UI Semibold", 11) });
            Controls.Add(new Label { Text = "Its display is the main one for now: the taskbar and new windows are there. Your screens come back when the stream is over.", Bounds = new Rectangle(16, 38, 368, 44), Font = new Font("Segoe UI", 9), ForeColor = Color.Silver });
            var back = Press("Bring my screens back", 16, 220);
            var hide = Press("Hide", 244, 140);
            back.Click += (_, _) => { back.Enabled = false; bringBack(); };
            hide.Click += (_, _) => Close();
            ResumeLayout(performLayout: false);
            PerformLayout();
        }

        private Button Press(string text, int x, int width)
        {
            var button = new Button { Text = text, Bounds = new Rectangle(x, 92, width, 32), FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 9), Cursor = Cursors.Hand };
            button.FlatAppearance.BorderColor = Color.FromArgb(96, 96, 96);
            Controls.Add(button);
            return button;
        }
    }
}
