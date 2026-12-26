using Microsoft.Win32;
using Scarlett.Services.Streaming;
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ScarlettHost
{
    internal static class Program
    {
        [STAThread]
        private static int Main()
        {
            using var single = new Mutex(true, @"Local\ScarlettHost" + (Dev.Folder != null ? "Dev" : ""), out bool first);
            if (!first) return 0;
            ApplicationConfiguration.Initialize();
            Application.Run(new TrayApp());
            return 0;
        }
    }

    /// <summary>
    /// Scarlett Host in the notification area: it answers handhelds' searches, serves its API on the network, shows a PIN
    /// when a handheld pairs, and lists the paired handhelds (each can be forgotten). Start with Windows is a per-user Run
    /// entry; Allow on the network adds the firewall rules (one administrator approval), and Remove takes it all back.
    /// </summary>
    internal sealed class TrayApp : ApplicationContext
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", Title = "Scarlett Host";
        private static readonly string Folder = Dev.Folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScarlettHost");
        private static readonly string LogFile = Path.Combine(Folder, "host.log");

        private readonly NotifyIcon _tray;
        private readonly HostState _state;
        private readonly PairingManager _pairing;
        private readonly MiniHttpServer? _server;
        private readonly DiscoveryResponder? _discovery;
        private readonly SynchronizationContext _ui;
        private readonly WindowsPc _pc;
        /// <summary>Runs only while a PIN is up (it runs out) or Sunshine still has to forget a handheld.</summary>
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 5000 };
        private PinForm? _pin;
        private bool _settingUp, _forgetting;

        public TrayApp()
        {
            _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            Directory.CreateDirectory(Folder);
            _state = HostState.Load(Path.Combine(Folder, "host.json"), Protect, Unprotect);
            _pairing = new PairingManager(_state);
            _pc = new WindowsPc(_state, Log);
            var api = new HostApi(_pc, _state, _pairing, new RequestGuard(_state), Log);
            _pairing.PinShown += (id, name, pin) => _ui.Post(_ => ShowPin(id, name, pin), null);
            _pairing.PinDone += id => _ui.Post(_ => HidePin(id), null);
            _state.Changed += () => _ui.Post(_ => { BuildMenu(); Watch(); }, null);
            _timer.Tick += (_, _) => { _pairing.Tidy(); Watch(); };

            _tray = new NotifyIcon { Icon = SystemIcons.Application, Text = Title, Visible = true };
            _tray.ContextMenuStrip = new ContextMenuStrip();
            _tray.ContextMenuStrip.Opening += (_, e) => { BuildMenu(); e.Cancel = false; };
            try
            {
                _server = new MiniHttpServer(Dev.Address, _state.Config.Port, api.HandleAsync);
                _server.Start();
                _discovery = new DiscoveryResponder(Dev.Address, HostProtocol.DiscoveryPort, _pc.Announce);
                _discovery.Start();
                Log($"listening: API on TCP {_state.Config.Port}, search on UDP {HostProtocol.DiscoveryPort}; games from {(WindowsPc.ScarlettFolder() != null ? "Scarlett" : "Steam")}");
            }
            catch (SocketException ex)
            {
                Log($"couldn't listen: {ex.SocketErrorCode}");
                Say($"Couldn't listen on the network: another program uses port {_state.Config.Port} or {HostProtocol.DiscoveryPort}.", ToolTipIcon.Error);
            }
            BuildMenu();
            Watch();
            _ = _pc.LookForPadsAsync();
            if (Dev.Folder != null) _ = SunshineSetup.TakeLoginAsync(_state, SunshineRelease.User, "pretend");
            else if (!Ready) Say("Set up streaming from this icon's menu: it installs Sunshine, which streams the picture.", ToolTipIcon.Info);
        }

        private bool Ready => WindowsPc.SunshinePath() != null && _state.SunshineLogin() != null;

        private void Say(string text, ToolTipIcon icon) => _tray.ShowBalloonTip(8000, Title, text, icon);

        private void BuildMenu()
        {
            var menu = _tray.ContextMenuStrip!;
            while (menu.Items.Count > 0) menu.Items[0].Dispose();
            menu.Items.Add(new ToolStripMenuItem($"{Title} · {_state.Name}") { Enabled = false });
            if (WindowsPc.OnPublicNetwork())
                menu.Items.Add("Windows counts this network as public, so handhelds can't reach this PC…", null, (_, _) => Open("ms-settings:network"));
            var clients = _state.Clients;
            var paired = new ToolStripMenuItem(clients.Count == 0 ? "No handhelds paired yet" : $"Paired handhelds ({clients.Count})") { Enabled = clients.Count > 0 };
            foreach (var client in clients)
                paired.DropDownItems.Add($"Forget {client.Name.Replace("&", "&&")}", null, (_, _) =>
                {
                    if (Ask($"Forget {client.Name}? It can't start or stream anything from this PC until it pairs again.")) _state.Forget(client.Id);
                });
            menu.Items.Add(paired);
            if (_pairing.Paused) menu.Items.Add("Let handhelds pair again", null, (_, _) => _pairing.AllowAgain());
            menu.Items.Add(new ToolStripMenuItem(_settingUp ? "Setting up streaming…" : Ready ? "Streaming: Sunshine is set up" : "Set up streaming (Sunshine)…",
                null, (_, _) => SetUpStreaming()) { Enabled = !_settingUp && !Ready });
            if (Ready && !_pc.ControllerReady)
                menu.Items.Add("Get the controller driver (ViGEmBus)…", null, (_, _) =>
                {
                    if (Ask("Sunshine needs a driver to play the handheld's controller to the games on this PC, and doesn't bring one. ViGEmBus is free and signed, but no longer developed.\n\n"
                        + "Open its download page? Install it, then restart this PC.")) Open("https://github.com/nefarius/ViGEmBus/releases/latest");
                });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Start with Windows", null, (_, _) => SetStartWithWindows(!StartsWithWindows())) { Checked = StartsWithWindows() });
            menu.Items.Add("Allow on the network (firewall)…", null, async (_, _) =>
                Log(await SunshineSetup.ElevatedAsync(ElevatedScripts.AllowOnNetwork(_state.Config.Port, Environment.ProcessPath!)) switch
                {
                    0 => "firewall rules added",
                    null => "firewall rules: approval declined",
                    var exit => $"firewall rules: ended with {exit}",
                }));
            menu.Items.Add("Open the log", null, (_, _) => { if (File.Exists(LogFile)) Open(LogFile); });
            menu.Items.Add("Remove Scarlett Host…", null, (_, _) => RemoveAll());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Quit", null, (_, _) => ExitThread());
        }

        private static void Open(string what) => Process.Start(new ProcessStartInfo(what) { UseShellExecute = true })?.Dispose();

        private static bool Ask(string question) =>
            MessageBox.Show(question, Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

        /// <summary>Installs and sets up Sunshine (or signs in to the player's), saying how it goes in the tray.</summary>
        private async void SetUpStreaming()
        {
            if (_settingUp) return;
            _settingUp = true;
            try
            {
                var result = await SunshineSetup.RunAsync(_state, _pc, Folder, say => Say(say, ToolTipIcon.Info), Log);
                await _pc.LookForPadsAsync();
                Say(result switch
                {
                    SunshineSetup.Result.Ready when !_pc.ControllerReady => "Streaming is set up. The controller needs one more driver: see this icon's menu.",
                    SunshineSetup.Result.Ready => "Streaming is set up. Pair a handheld from Scarlett: Settings → Library → Streaming.",
                    SunshineSetup.Result.Declined => "Streaming wasn't set up.",
                    _ => "Sunshine couldn't be set up. The log says why.",
                }, result == SunshineSetup.Result.Ready ? ToolTipIcon.Info : ToolTipIcon.Warning);
            }
            finally { _settingUp = false; }
        }

        /// <summary>
        /// Takes back everything Scarlett Host put on this PC but the program's own file and Sunshine, which may be the
        /// player's: Start with Windows, the firewall rules, the paired handhelds (in Sunshine too), its folder.
        /// </summary>
        private async void RemoveAll()
        {
            if (!Ask("Remove Scarlett Host from this PC? Paired handhelds are forgotten, and its firewall rules (administrator approval), its settings and its log go.\n\n"
                + "Sunshine stays: uninstall it in Windows' Settings → Apps if you don't use it. Then delete ScarlettHost.exe.")) return;
            foreach (var client in _state.Clients) _state.Forget(client.Id);
            await _pc.ForgetInSunshineAsync();
            if (_state.EngineForgets.Count > 0 && !Ask("Sunshine doesn't answer, so the handhelds' Moonlight stays paired with it. Remove them on Sunshine's own page, or uninstall it. Go on?")) return;
            SetStartWithWindows(false);
            if (await SunshineSetup.ElevatedAsync(ElevatedScripts.RemoveFromFirewall(Environment.ProcessPath!)) == null
                && !Ask("Without the approval its firewall rules stay. Go on?")) return;
            _server?.Dispose();
            _discovery?.Dispose();
            foreach (var file in new[] { "host.json", "host.json.tmp", "host.log", "host.log.old" })
                try { File.Delete(Path.Combine(Folder, file)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            try { Directory.Delete(Folder); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            ExitThread();
        }

        private void ShowPin(string pairingId, string name, string pin)
        {
            HidePin(_pin?.PairingId);
            _pin = new PinForm(pairingId, name, pin);
            // Closed by whoever is at this PC: they didn't ask to pair.
            _pin.FormClosed += (_, _) => { if (_pin?.PairingId == pairingId) { _pin = null; _pairing.Refuse(pairingId); } };
            _pin.Show();
            _pin.Activate();
            Watch();
        }

        private void HidePin(string? pairingId)
        {
            if (_pin is not { } pin || pin.PairingId != pairingId) return;
            _pin = null;
            pin.Close();
        }

        private async void Watch()
        {
            bool forget = _state.EngineForgets.Count > 0;
            _timer.Enabled = _pin != null || forget;
            if (!forget || _forgetting) return;
            _forgetting = true;
            try { await _pc.ForgetInSunshineAsync(); }
            finally { _forgetting = false; }
        }

        private static bool StartsWithWindows()
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("ScarlettHost") is string;
        }

        private static void SetStartWithWindows(bool on)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) key.SetValue("ScarlettHost", $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue("ScarlettHost", throwOnMissingValue: false);
        }

        private static string Protect(string token) =>
            Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser));

        private static string Unprotect(string stored) =>
            Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser));

        private static readonly object LogGate = new();

        /// <summary>Never a PIN, a token, a password or an address; names that came over the network were cleaned before.</summary>
        private static void Log(string line)
        {
            lock (LogGate)
            {
                try
                {
                    if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 1_000_000) File.Move(LogFile, LogFile + ".old", overwrite: true);
                    File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        protected override void ExitThreadCore()
        {
            _timer.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _server?.Dispose();
            _discovery?.Dispose();
            base.ExitThreadCore();
        }
    }

    /// <summary>The PIN a handheld is pairing with, big, on top of everything, until it pairs or gives up.</summary>
    internal sealed class PinForm : Form
    {
        public string PairingId { get; }

        public PinForm(string pairingId, string handheld, string pin)
        {
            PairingId = pairingId;
            Text = "Scarlett Host · Pairing";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            TopMost = true;
            StartPosition = FormStartPosition.CenterScreen;
            SuspendLayout();
            // The sizes here are for 100 %; without the dimensions they are of, the window isn't scaled and cuts the PIN off.
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(520, 260);
            BackColor = Color.FromArgb(24, 24, 24);
            ForeColor = Color.White;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Padding = new Padding(24) };
            layout.Controls.Add(new Label { Text = $"{handheld} wants to stream from this PC. Enter this PIN on it:", AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 12) });
            layout.Controls.Add(new Label { Text = $"{pin[..3]} {pin[3..]}", AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 44, FontStyle.Bold) });
            layout.Controls.Add(new Label { Text = "Close this window if you didn't ask to pair.", AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 9), ForeColor = Color.Silver });
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 30));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 20));
            Controls.Add(layout);
            ResumeLayout(performLayout: false);
            PerformLayout();
        }
    }
}
