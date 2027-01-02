using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

namespace SetupTest
{
    /// <summary>Scarlett Host's windows, read and pressed from outside as a player would.</summary>
    internal sealed class HostUi(string program)
    {
        public Process[] Running => Process.GetProcessesByName(Path.GetFileNameWithoutExtension(program));

        public void Start(string? with = null) => Process.Start(new ProcessStartInfo(program, with ?? "") { UseShellExecute = true })?.Dispose();

        /// <summary>Everything with a name in its windows, top windows included.</summary>
        private List<AutomationElement> All()
        {
            var found = new List<AutomationElement>();
            var ids = Running.Select(p => p.Id).ToHashSet();
            foreach (AutomationElement window in AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition))
                try
                {
                    if (!ids.Contains(window.Current.ProcessId)) continue;
                    found.Add(window);
                    found.AddRange(window.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>());
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or System.Runtime.InteropServices.COMException) { } // a window that comes or goes right now
            return found;
        }

        public string[] Names() => All().Select(NameOf).Where(n => n.Length > 0).Distinct().ToArray();

        private static string NameOf(AutomationElement e)
        {
            try { return e.Current.Name ?? ""; }
            catch (ElementNotAvailableException) { return ""; }
        }

        public bool Shows(string text) => Names().Any(n => n.Contains(text, StringComparison.Ordinal));

        public bool Until(Func<bool> so, int seconds)
        {
            for (var waited = Stopwatch.StartNew(); waited.Elapsed.TotalSeconds < seconds; Thread.Sleep(500))
                if (so()) return true;
            return so();
        }

        public bool Until(string shown, int seconds) => Until(() => Shows(shown), seconds);

        /// <summary>Presses a button or a link. It doesn't wait for what that opens.</summary>
        public bool Press(string name, int seconds = 20)
        {
            AutomationElement? button = null;
            Until(() => (button = All().FirstOrDefault(e => NameOf(e) == name && Pressable(e))) != null, seconds);
            if (button == null) return false;
            // As messages, which wait for nothing: UI Automation's own press stays in the program until what it opened has closed.
            var at = button.Current.BoundingRectangle;
            var on = button;
            while (on.Current.NativeWindowHandle == 0) on = TreeWalker.RawViewWalker.GetParent(on);
            var handle = new IntPtr(on.Current.NativeWindowHandle);
            PostMessage(GetAncestor(handle, 2), 6 /* WM_ACTIVATE */, 1, 0);
            if (button.Current.ControlType == ControlType.Button) return PostMessage(handle, 0xF5 /* BM_CLICK */, 0, 0);
            var point = new Point { X = (int)(at.X + at.Width / 2), Y = (int)(at.Y + at.Height / 2) };
            ScreenToClient(handle, ref point);
            nint where = (point.Y << 16) | (point.X & 0xFFFF);
            return PostMessage(handle, 0x200 /* WM_MOUSEMOVE */, 0, where) && PostMessage(handle, 0x201 /* WM_LBUTTONDOWN */, 1, where) && PostMessage(handle, 0x202 /* WM_LBUTTONUP */, 0, where);
        }

        private static bool Pressable(AutomationElement e)
        {
            try { return e.Current.IsEnabled && (e.Current.ControlType == ControlType.Button || e.Current.ControlType == ControlType.Hyperlink); }
            catch (ElementNotAvailableException) { return false; }
        }

        /// <summary>The PIN it shows for a handheld that asked, or null.</summary>
        public string? Pin()
        {
            string? pin = null;
            Until(() => (pin = Names().Select(n => n.Replace(" ", "")).FirstOrDefault(n => n.Length == 6 && n.All(char.IsAsciiDigit))) != null, 15);
            return pin;
        }

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr window, uint message, nint w, nint l);

        private struct Point { public int X, Y; }

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr window, ref Point point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr window, uint which);
    }
}
