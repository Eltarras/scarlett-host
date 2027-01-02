using Microsoft.Win32;
using Scarlett.Services.Streaming;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScarlettHost
{
    internal static class Program
    {
        /// <summary>How Windows starts it (Start with Windows): no window, only the icon.</summary>
        public const string Quietly = "--background";
        private const string Title = "Scarlett Host";
        private static readonly string Named = @"Local\ScarlettHost" + (Dev.Folder != null ? "Dev" : "");

        /// <summary>
        /// Opened by hand it always shows something: its window; the window of the one that runs already, or the question whether
        /// to take that one's place when it is older; or what is wrong.
        /// </summary>
        [STAThread]
        private static int Main(string[] args)
        {
            bool quietly = args.Contains(Quietly, StringComparer.OrdinalIgnoreCase);
            using var single = new Mutex(true, Named, out bool first);
            ApplicationConfiguration.Initialize();
            if (!first && (quietly || !TookOver(single)))
            {
                if (!quietly && !ShowTheOther())
                    MessageBox.Show("Scarlett Host is running already, but didn't answer. Quit it from its icon next to the clock, or restart this PC, then open it again.",
                        Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 0;
            }
            using var asked = new EventWaitHandle(false, EventResetMode.AutoReset, Named + "Show");
            using var goes = new EventWaitHandle(false, EventResetMode.AutoReset, Named + "Quit");
            goes.Reset();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) => TrayApp.Failed(e.Exception);
            try { Application.Run(new TrayApp(quietly, asked, goes)); }
            catch (Exception ex)
            {
                TrayApp.Failed(ex);
                return 1;
            }
            return 0;
        }

        /// <summary>
        /// An older Scarlett Host runs, and the player wants this one in its place: that one is quit. Everything it knows is in
        /// its folder, which both use. False when the one that runs isn't older, or stays.
        /// </summary>
        private static bool TookOver(Mutex single)
        {
            if (TheOther() is not { } other) return false;
            using (other)
            {
                string? mine = Application.ProductVersion, running = null;
                try { running = FileOf(other)?.ProductVersion; }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
                if (!Takeover.IsNewer(mine, running)) return false;
                if (MessageBox.Show($"Scarlett Host {Takeover.Shown(running)} is running. Switch to {Takeover.Shown(mine)}?\n\nYour handhelds stay paired. A stream that is running goes on.",
                    Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return false;
                try
                {
                    // Versions before 0.1.2 don't know this and have to be ended; they write their file in one step, so nothing is lost.
                    if (EventWaitHandle.TryOpenExisting(Named + "Quit", out var goes))
                        using (goes) goes.Set();
                    if (!other.WaitForExit(goes == null ? 0 : 5000)) other.Kill();
                    other.WaitForExit(5000);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            }
            try { return single.WaitOne(5000); }
            catch (AbandonedMutexException) { return true; }
        }

        /// <summary>The Scarlett Host that runs already, whatever its file is called; null when it can't be told.</summary>
        private static Process? TheOther()
        {
            using var me = Process.GetCurrentProcess();
            Process? found = null;
            foreach (var process in Process.GetProcesses())
            {
                bool it = false;
                try
                {
                    it = found == null && process.Id != me.Id && process.SessionId == me.SessionId && process.ProcessName.StartsWith("ScarlettHost", StringComparison.OrdinalIgnoreCase)
                        && FileOf(process)?.ProductName is Title or "ScarlettHost"; // as 0.1.0 and 0.1.1 have it
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
                if (it) found = process;
                else process.Dispose();
            }
            return found;
        }

        /// <summary>
        /// What a program that runs says of itself, read from where its file is now: Scarlett renames an older one's while it
        /// runs and puts the new one in its place, and MainModule still names that place.
        /// </summary>
        private static FileVersionInfo? FileOf(Process process)
        {
            var path = new StringBuilder(1024);
            int length = path.Capacity;
            try { return QueryFullProcessImageName(process.Handle, 0, path, ref length) ? FileVersionInfo.GetVersionInfo(path.ToString()) : null; }
            catch (FileNotFoundException) { return null; }
        }

        /// <summary>Has the Scarlett Host that runs already show its window. False when it can't be asked (one from before it had a window).</summary>
        private static bool ShowTheOther()
        {
            // Windows only lets the program the player just opened come to the front, unless that one passes it on.
            AllowSetForegroundWindow(-1);
            for (int i = 0; i < 20; i++) // it may only just be starting
            {
                if (EventWaitHandle.TryOpenExisting(Named + "Show", out var asked))
                    using (asked) return asked.Set();
                Thread.Sleep(100);
            }
            return false;
        }

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int process);

        [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int length);
    }

    /// <summary>
    /// Scarlett Host as it runs: it answers handhelds' searches, serves its API on the network, and shows a PIN when a
    /// handheld pairs. Its window says what streaming still needs and lists the paired handhelds (<see cref="HostWindow"/>);
    /// closed, everything goes on from the notification area, whose menu offers the same. Start with Windows is a per-user
    /// Run entry; Allow adds the firewall rules (one administrator approval), and Remove takes it all back.
    /// </summary>
    internal sealed class TrayApp : ApplicationContext
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", Title = "Scarlett Host";
        private static readonly string Folder = Dev.Folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScarlettHost");
        private static readonly string LogFile = Path.Combine(Folder, "host.log");
        /// <summary>The firewall's rules are read again this often while the window is open: they are many, and change rarely.</summary>
        private static readonly TimeSpan RulesFresh = TimeSpan.FromSeconds(30);

        private readonly NotifyIcon _tray;
        private readonly Icon _icon;
        private readonly HostState _state;
        private readonly PairingManager _pairing;
        private readonly HostApi _api;
        private readonly SynchronizationContext _ui;
        private readonly WindowsPc _pc;
        private readonly WindowsDisplays _displays;
        private readonly HandheldDisplay _display;
        private DisplayNotice? _notice;
        private readonly RegisteredWaitHandle _asked, _goes;
        /// <summary>Runs only while a PIN is up (it runs out), a handheld has a display, or Sunshine still has to forget one.</summary>
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 5000 };
        /// <summary>Runs only while the window is open: what it says may change under it.</summary>
        private readonly System.Windows.Forms.Timer _look = new() { Interval = 2500 };
        private MiniHttpServer? _server;
        private DiscoveryResponder? _discovery;
        private HostWindow? _window;
        private PinForm? _pin;
        private HostFacts _facts = new();
        private DateTime _rulesAt = DateTime.MinValue;
        private string? _logged, _listenProblem, _streamingBusy, _streamingProblem, _networkBusy, _networkProblem, _controllerBusy, _controllerProblem, _displayBusy, _displayProblem;
        private bool _looking, _lookAgain, _forgetting, _finished, _removing;
        /// <summary>The firewall took the rules just now, whatever reading them says.</summary>
        private bool _justAllowed;

        public TrayApp(bool quietly, EventWaitHandle asked, EventWaitHandle goes)
        {
            _ui = SynchronizationContext.Current is WindowsFormsSynchronizationContext now ? now : new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(_ui);
            Directory.CreateDirectory(Folder);
            using (var icon = typeof(TrayApp).Assembly.GetManifestResourceStream("ScarlettHost.ico")!) _icon = new Icon(icon);
            _state = HostState.Load(Path.Combine(Folder, "host.json"), Protect, Unprotect);
            _pairing = new PairingManager(_state);
            _pc = new WindowsPc(_state, Log);
            _displays = new WindowsDisplays(_pc, Log);
            _display = new HandheldDisplay(_displays, _state, Log);
            _display.Changed += () => _ui.Post(_ => DisplayChanged(), null);
            _api = new HostApi(_pc, _state, _pairing, new RequestGuard(_state), Log, _display);
            _pairing.PinShown += (id, name, pin) => _ui.Post(_ => ShowPin(id, name, pin), null);
            _pairing.PinDone += id => _ui.Post(_ => HidePin(id), null);
            _state.Changed += () => _ui.Post(_ => { Look(); Watch(); }, null);
            _timer.Tick += (_, _) => { _pairing.Tidy(); _ = Task.Run(_display.TickAsync); Watch(); };
            _look.Tick += (_, _) => Look();

            _tray = new NotifyIcon { Icon = new Icon(_icon, SystemInformation.SmallIconSize), Text = Title, Visible = true };
            _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
            _tray.BalloonTipClicked += (_, _) => ShowWindow();
            _tray.ContextMenuStrip = new ContextMenuStrip();
            _tray.ContextMenuStrip.Opening += (_, e) => { BuildMenu(); e.Cancel = false; };
            _asked = ThreadPool.RegisterWaitForSingleObject(asked, (_, _) => _ui.Post(_ => ShowWindow(), null), null, Timeout.Infinite, executeOnlyOnce: false);
            _goes = ThreadPool.RegisterWaitForSingleObject(goes, (_, _) => _ui.Post(_ => { Log("a newer version takes over"); ExitThread(); }, null), null, Timeout.Infinite, executeOnlyOnce: true);
            Log($"Scarlett Host {_pc.Announce().Version} on Windows {Environment.OSVersion.Version} ({RuntimeInformation.OSArchitecture}, this program {RuntimeInformation.ProcessArchitecture}){(quietly ? ", started with Windows" : "")}");
            if (Dev.Folder != null) Listen();
            KeepStartup();
            _ = Task.Run(_display.TidyAsync);
            if (quietly) Look();
            else ShowWindow();
            Watch();
            if (Dev.Folder != null) _ = SunshineSetup.TakeLoginAsync(_state, SunshineRelease.User, "pretend");
            LookForPads();
        }

        private async void LookForPads()
        {
            await _pc.LookForPadsAsync();
            Look();
        }

        /// <summary>
        /// Opens its two ports, once the firewall has its rules (<see cref="Look"/>): before that nobody could reach them, and
        /// Windows would ask a question of its own, to which either answer is wrong. When another program has one, it is tried
        /// again while the window is open.
        /// </summary>
        private void Listen()
        {
            MiniHttpServer? server = null;
            try
            {
                server = new MiniHttpServer(Dev.Address, _state.Config.Port, _api.HandleAsync);
                server.Start();
                _discovery = new DiscoveryResponder(Dev.Address, HostProtocol.DiscoveryPort, _pc.Who, Log);
                _discovery.Start();
                _server = server;
                _listenProblem = null;
                Log($"listening: API on TCP {_state.Config.Port}, search on UDP {HostProtocol.DiscoveryPort}; games from {(WindowsPc.ScarlettFolder() != null ? "Scarlett" : "Steam")}");
            }
            catch (SocketException ex)
            {
                server?.Dispose();
                bool known = _listenProblem != null;
                _listenProblem = $"Handhelds can't be heard: another program uses port {_state.Config.Port} (TCP) or {HostProtocol.DiscoveryPort} (UDP). Close it, or restart this PC.";
                if (known) return;
                Log($"couldn't listen: {ex.SocketErrorCode}");
                Say(_listenProblem, ToolTipIcon.Error);
            }
        }

        // ── The window ──────────────────────────────────────────────────

        private void ShowWindow()
        {
            if (_removing) return;
            if (_window == null)
            {
                _window = new HostWindow(_icon, Do, Forget, () => { _pairing.AllowAgain(); Look(); }, OpenDownloads, OpenLog, RemoveAll, ExitThread);
                _window.FormClosing += (_, e) =>
                {
                    if (e.CloseReason != CloseReason.UserClosing) return;
                    e.Cancel = true;
                    CloseWindow();
                };
                // Closed from outside (another program, Windows shutting down): the next time it is wanted it is a new one.
                _window.FormClosed += (_, _) =>
                {
                    _look.Stop();
                    _window = null;
                };
                _window.Activated += (_, _) => Look();
                Draw();
            }
            _rulesAt = DateTime.MinValue;
            if (!_window.Visible) _window.Show();
            if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
            _window.Activate();
            SetForegroundWindow(_window.Handle);
            _look.Start();
            Look();
        }

        /// <summary>Its window goes, Scarlett Host stays: said the first time, where it can't be missed.</summary>
        private void CloseWindow()
        {
            if (!_state.Config.ToldItStays)
            {
                var stay = new TaskDialogButton("Keep it running");
                var quit = new TaskDialogButton("Quit");
                var answer = TaskDialog.ShowDialog(_window!, new TaskDialogPage
                {
                    Caption = Title,
                    Heading = "Scarlett Host keeps running",
                    Text = "Handhelds can go on finding this PC. Its icon is next to the clock (maybe behind the arrow there); click it, or open Scarlett Host again, to get this window back.",
                    Icon = TaskDialogIcon.Information,
                    Buttons = { stay, quit },
                    DefaultButton = stay,
                    AllowCancel = true,
                });
                if (answer == quit)
                {
                    ExitThread();
                    return;
                }
                if (answer == stay)
                {
                    _state.Config.ToldItStays = true;
                    _state.Save();
                }
            }
            _look.Stop();
            _window!.Hide();
        }

        /// <summary>Finds out how things are, off the window's thread, and shows it. One at a time.</summary>
        private async void Look()
        {
            if (_removing) return;
            if (_looking)
            {
                _lookAgain = true;
                return;
            }
            _looking = true;
            try
            {
                do
                {
                    _lookAgain = false;
                    bool rules = (_window is { Visible: true } || _server == null) && DateTime.UtcNow - _rulesAt > RulesFresh;
                    if (rules) _rulesAt = DateTime.UtcNow;
                    var before = _facts;
                    int port = _state.Config.Port;
                    var facts = await Task.Run(async () =>
                    {
                        var (starting, answers) = WindowsPc.SunshineState();
                        return new HostFacts
                        {
                            SunshineInstalled = WindowsPc.SunshinePath() != null, SunshineSignedIn = _state.SunshineReady, SunshineUnfinished = _state.FirstLogin() != null,
                            SunshineRefuses = rules ? await _pc.SunshineRefusesAsync() : before.SunshineRefuses, SunshineStarting = starting, SunshineRuns = answers,
                            Allowed = rules ? WindowsPc.AllowedOnNetwork(port) : before.Allowed, PublicNetwork = WindowsPc.OnPublicNetwork(),
                            ControllerReady = _pc.ControllerReady, ControllerWaits = !_pc.ControllerReady && WindowsPc.DriverInstalled, StartsWithWindows = StartsWithWindows(),
                            Display = WindowsDisplays.Look() is { } look ? look == DisplaySetUp.Ready && (rules ? await _displays.SetUpAsync() : before.Display) == DisplaySetUp.AnotherChosen ? DisplaySetUp.AnotherChosen : look : null,
                        };
                    });
                    if (_removing) return;
                    if (facts.StreamingReady) _streamingProblem = null;
                    if (facts.Allowed == true) _networkProblem = null;
                    if (facts.ControllerReady) _controllerProblem = null;
                    if (facts.Display != DisplaySetUp.NotInstalled) _displayProblem = null;
                    _facts = facts;
                    if (_server == null && (_justAllowed || facts.Allowed != false)) Listen();
                    Draw();
                    // Installed from here, but it didn't answer in time then: it gets its lasting login as soon as it does.
                    if (facts is { SunshineUnfinished: true, SunshineInstalled: true, SunshineRuns: true } && !_finished)
                    {
                        _finished = true;
                        SetUpStreaming(onlyFinish: true);
                    }
                    if (_facts.ForTheLog() is var now && now != _logged) Log("this PC: " + (_logged = now));
                } while (_lookAgain);
            }
            finally { _looking = false; }
        }

        private void Draw()
        {
            _facts = _facts with
            {
                ListenProblem = _listenProblem, StreamingBusy = _streamingBusy, StreamingProblem = _streamingProblem, NetworkBusy = _networkBusy,
                NetworkProblem = _networkProblem, ControllerBusy = _controllerBusy, ControllerProblem = _controllerProblem,
                DisplayBusy = _displayBusy, DisplayProblem = _displayProblem, DisplayOn = _state.Config.OwnDisplay, DisplayLastFailed = _display.LastFailed, DisplayFor = _display.For?.Name, Handhelds = _state.Clients.Count,
            };
            _window?.Render(new HostView(_state.Name, HostChecks.Headline(_facts), HostChecks.For(_facts), _state.Clients, _pairing.Paused));
        }

        /// <summary>What a line's button, or the menu, asks for.</summary>
        private void Do(HostAction action)
        {
            switch (action)
            {
                case HostAction.SetUpStreaming: SetUpStreaming(); break;
                case HostAction.StartStreaming: StartStreaming(); break;
                case HostAction.AllowOnNetwork: AllowOnNetwork(); break;
                case HostAction.NetworkSettings: Open("ms-settings:network"); break;
                case HostAction.InstallController: InstallController(); break;
                case HostAction.InstallDisplay: InstallDisplay(); break;
                case HostAction.OwnDisplay or HostAction.NoOwnDisplay:
                    _state.Config.OwnDisplay = action == HostAction.OwnDisplay;
                    _state.Save();
                    Look();
                    break;
                case HostAction.BringScreensBack: BringScreensBack(); break;
                case HostAction.StartWithWindows or HostAction.DontStartWithWindows:
                    SetStartWithWindows(action == HostAction.StartWithWindows);
                    Look();
                    break;
            }
        }

        private void Forget(PairedClient client)
        {
            if (!Ask($"Forget {client.Name}? It can't start or stream anything from this PC until it pairs again.")) return;
            _state.Forget(client.Id);
            _ = Task.Run(() => _display.OverAsync(client.Id));
        }

        // ── A handheld's display ────────────────────────────────────────

        /// <summary>It came or went: somebody at this PC is told whose it is, and can end it.</summary>
        private void DisplayChanged()
        {
            _notice?.Close();
            if (_removing) return;
            _notice = _display.For is { } who ? DisplayNotice.Show(who.Name, BringScreensBack) : null;
            if (_notice is { } notice) notice.FormClosed += (_, _) => { if (_notice == notice) _notice = null; };
            Draw();
            Look();
            Watch();
        }

        private void BringScreensBack() => Task.Run(() => _display.BringBackAsync("somebody at this PC wanted their screens back"));

        /// <summary>Installs what a handheld's display needs on its own: Sunshine was here before, or this didn't make it the first time.</summary>
        private async void InstallDisplay()
        {
            if (_displayBusy != null || _controllerBusy != null || _streamingBusy != null) return;
            _displayProblem = null;
            _displayBusy = "Setting up…";
            Draw();
            string? why = null;
            try { why = await SunshineSetup.InstallDisplayAsync(Folder, say => _ui.Post(_ => { if (_displayBusy != null) { _displayBusy = say; Draw(); } }, null), Log); }
            finally
            {
                _displayBusy = null;
                _displayProblem = why;
                _rulesAt = DateTime.MinValue;
                Look();
            }
            Say(why ?? "A handheld now gets a display of its own while it streams.", why == null ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }

        private static void OpenLog()
        {
            if (File.Exists(LogFile)) Open(LogFile);
        }

        /// <summary>Said in the notification area, when the window isn't open to say it.</summary>
        private void Say(string text, ToolTipIcon icon)
        {
            if (_window is not { Visible: true }) _tray.ShowBalloonTip(8000, Title, text, icon);
        }

        private void BuildMenu()
        {
            var menu = _tray.ContextMenuStrip!;
            while (menu.Items.Count > 0) menu.Items[0].Dispose();
            menu.Items.Add(new ToolStripMenuItem($"Open {Title}", null, (_, _) => ShowWindow()) { Font = new Font(menu.Font, FontStyle.Bold) });
            menu.Items.Add(new ToolStripMenuItem($"{_state.Name.Replace("&", "&&")}: {HostChecks.Headline(_facts)}") { Enabled = false });
            menu.Items.Add(new ToolStripSeparator());
            if (_display.For is { } who) menu.Items.Add($"Bring my screens back ({who.Name.Replace("&", "&&")} is streaming)", null, (_, _) => BringScreensBack());
            if (_facts.PublicNetwork)
                menu.Items.Add("Windows counts this network as public, so handhelds can't reach this PC…", null, (_, _) => Do(HostAction.NetworkSettings));
            var clients = _state.Clients;
            var paired = new ToolStripMenuItem(clients.Count == 0 ? "No handhelds paired yet" : $"Paired handhelds ({clients.Count})") { Enabled = clients.Count > 0 };
            foreach (var client in clients)
                paired.DropDownItems.Add($"Forget {client.Name.Replace("&", "&&")}…", null, (_, _) => Forget(client));
            menu.Items.Add(paired);
            if (_pairing.Paused) menu.Items.Add("Let handhelds pair again", null, (_, _) => { _pairing.AllowAgain(); Look(); });
            var streaming = HostChecks.For(_facts)[0];
            menu.Items.Add(new ToolStripMenuItem(streaming.State switch
            {
                CheckState.Busy => "Setting up streaming…",
                CheckState.Good => "Streaming: Sunshine is set up",
                _ => streaming.Action == HostAction.StartStreaming ? "Start Sunshine…" : "Set up streaming (Sunshine)…",
            }, null, (_, _) => Do(streaming.Action)) { Enabled = streaming.Action != HostAction.None });
            if (HostChecks.For(_facts).Any(c => c.Action == HostAction.InstallController))
                menu.Items.Add(new ToolStripMenuItem("Install the controller driver (ViGEmBus)…", null, (_, _) => Do(HostAction.InstallController)) { Enabled = _streamingBusy == null });
            if (HostChecks.For(_facts).Any(c => c.Action == HostAction.InstallDisplay))
                menu.Items.Add(new ToolStripMenuItem("Install the display driver…", null, (_, _) => Do(HostAction.InstallDisplay)) { Enabled = _streamingBusy == null });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Start with Windows", null, (_, _) => { SetStartWithWindows(!StartsWithWindows()); Look(); }) { Checked = StartsWithWindows() });
            menu.Items.Add(new ToolStripMenuItem("Allow on the network (firewall)…", null, (_, _) => Do(HostAction.AllowOnNetwork)) { Enabled = _networkBusy == null });
            menu.Items.Add("Check for updates", null, (_, _) => OpenDownloads());
            menu.Items.Add("Open the log", null, (_, _) => OpenLog());
            menu.Items.Add("Remove Scarlett Host…", null, (_, _) => RemoveAll());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Quit", null, (_, _) => ExitThread());
        }

        /// <summary>Its download page, whose newest version the player compares with this one's. Scarlett Host never looks there itself.</summary>
        private void OpenDownloads()
        {
            try { Open("https://github.com/Eltarras/scarlett-host/releases/latest"); }
            catch (Win32Exception ex) { Log($"the download page didn't open: {ex.NativeErrorCode}"); }
        }

        private static void Open(string what) => Process.Start(new ProcessStartInfo(what) { UseShellExecute = true })?.Dispose();

        private IWin32Window? Owner => _window is { Visible: true } ? _window : null;

        private bool Ask(string question) =>
            MessageBox.Show(Owner, question, Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

        /// <summary>Installs and sets up Sunshine (or signs in to the player's); its line says how it goes.</summary>
        private async void SetUpStreaming(bool onlyFinish = false)
        {
            if (_streamingBusy != null) return;
            _streamingProblem = null;
            _streamingBusy = "Setting up…";
            Draw();
            var outcome = new SunshineSetup.Outcome(false);
            try
            {
                outcome = await SunshineSetup.RunAsync(_state, _pc, Folder, Owner, say => _ui.Post(_ => { if (_streamingBusy != null) { _streamingBusy = say; Draw(); } }, null), Log, onlyFinish);
                await _pc.LookForPadsAsync();
                if (outcome.Ready && !onlyFinish) await _pc.LogDriverAsync();
            }
            finally
            {
                _streamingBusy = null;
                _streamingProblem = outcome.Why;
                _controllerProblem = outcome.Driver ?? _controllerProblem;
                _displayProblem = outcome.Display ?? _displayProblem;
                _rulesAt = DateTime.MinValue;
                Look();
            }
            if (outcome is { Ready: true, Driver: { } driver }) Say("Streaming is set up, but not the controller. " + driver, ToolTipIcon.Warning);
            else if (outcome is { Ready: true, Display: { } display }) Say("Streaming is set up, but a handheld gets no display of its own. " + display, ToolTipIcon.Warning);
            else if (outcome.Ready) Say("Streaming is set up. Click here to see what else is needed.", ToolTipIcon.Info);
            else if (outcome.Why != null) Say(outcome.Why, ToolTipIcon.Warning);
        }

        /// <summary>Installs the controller driver on its own: Sunshine was here before, or the driver didn't make it the first time.</summary>
        private async void InstallController()
        {
            if (_controllerBusy != null || _displayBusy != null || _streamingBusy != null) return;
            _controllerProblem = null;
            _controllerBusy = "Setting up…";
            Draw();
            string? why = null;
            try
            {
                why = await SunshineSetup.InstallDriverAsync(Folder, say => _ui.Post(_ => { if (_controllerBusy != null) { _controllerBusy = say; Draw(); } }, null), Log);
                if (why == null) await _pc.LogDriverAsync();
            }
            finally
            {
                _controllerBusy = null;
                _controllerProblem = why;
                Look();
            }
            Say(why ?? "The controller driver is installed.", why == null ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }

        private async void StartStreaming()
        {
            if (_streamingBusy != null) return;
            _streamingBusy = "Starting Sunshine. That can take a minute…";
            Draw();
            var exit = await SunshineSetup.ElevatedAsync(ElevatedScripts.StartSunshine());
            Log($"starting Sunshine: {Ended(exit)}");
            _streamingBusy = null;
            _streamingProblem = exit switch
            {
                0 => null, null => "Sunshine isn't running: Windows' question for approval was declined.", _ => "Sunshine didn't start. Restart this PC, then try again.",
            };
            Look();
        }

        private async void AllowOnNetwork()
        {
            if (_networkBusy != null) return;
            _networkProblem = null;
            _networkBusy = "Windows asks for your approval…";
            Draw();
            var exit = await SunshineSetup.ElevatedAsync(ElevatedScripts.AllowOnNetwork(_state.Config.Port, Environment.ProcessPath!));
            Log($"firewall rules: {Ended(exit)}");
            _justAllowed |= exit == 0;
            _networkBusy = null;
            _networkProblem = exit switch
            {
                0 => null, null => "Nothing was changed: Windows' question for approval was declined.", _ => "Windows Firewall didn't take the rules. The log has the number it gave.",
            };
            _rulesAt = DateTime.MinValue;
            Look();
        }

        private static string Ended(int? exit) => exit switch { 0 => "done", null => "approval declined", _ => $"ended with {exit}" };

        /// <summary>
        /// Takes back everything Scarlett Host put on this PC but the program's own file and Sunshine, which may be the
        /// player's: Start with Windows, the firewall rules, the paired handhelds (in Sunshine too), its folder.
        /// </summary>
        private async void RemoveAll()
        {
            if (_removing || !Ask("Remove Scarlett Host from this PC? Paired handhelds are forgotten, and its firewall rules and display driver (administrator approval), its settings and its log go.\n\n"
                + "Sunshine and the controller driver stay: uninstall them (Sunshine, ViGEm Bus Driver) in Windows' Settings → Apps if you don't use them. Then delete the program.")) return;
            _removing = true;
            bool gone = false;
            try { gone = await TakeAwayAsync(); }
            finally { _removing = false; }
            if (gone) ExitThread();
            else Look();
        }

        /// <summary>False when the player stopped it halfway.</summary>
        private async Task<bool> TakeAwayAsync()
        {
            // Nobody pairs while everything goes; when it is stopped halfway, Look listens again.
            _server?.Dispose();
            _discovery?.Dispose();
            (_server, _discovery, _justAllowed) = (null, null, false);
            foreach (var client in _state.Clients) _state.Forget(client.Id);
            await _pc.ForgetInSunshineAsync();
            if (_state.EngineForgets.Count > 0 && !Ask("Sunshine doesn't answer, so the handhelds' Moonlight stays paired with it. Remove them on Sunshine's own page, or uninstall it. Go on?")) return false;
            SetStartWithWindows(false);
            await Task.Run(() => _display.BringBackAsync("Scarlett Host is being removed"));
            if (await SunshineSetup.ElevatedAsync(ElevatedScripts.Remove(Environment.ProcessPath!)) == null
                && !Ask("Without the approval its firewall rules and its display driver stay. Go on?")) return false;
            foreach (var file in new[] { "host.json", "host.json.tmp", "host.log", "host.log.old" })
                try { File.Delete(Path.Combine(Folder, file)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            try { Directory.Delete(Folder); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return true;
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
            _timer.Enabled = _pin != null || forget || _display.For != null || _display.Waits;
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

        private static string StartupCommand => $"\"{Environment.ProcessPath}\" {Program.Quietly}";

        /// <summary>Start with Windows is on, but for the program where it was before: it starts this one from now on.</summary>
        private static void KeepStartup()
        {
            if (Dev.Folder == null && StartsWithWindows()) SetStartWithWindows(true);
        }

        private static void SetStartWithWindows(bool on)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) key.SetValue("ScarlettHost", StartupCommand);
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

        /// <summary>Something nobody thought of: noted, and said rather than gone without a word.</summary>
        public static void Failed(Exception ex)
        {
            // Not its message, which can name an address or a file of the player's.
            var said = new StringBuilder("failed:");
            for (var e = ex; e != null; e = e.InnerException) said.Append(' ').Append(e.GetType().FullName).Append(Environment.NewLine).Append(e.StackTrace);
            Log(said.ToString());
            MessageBox.Show($"Something went wrong in Scarlett Host: {ex.Message}\n\nThe log has more: {LogFile}", Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        protected override void ExitThreadCore()
        {
            _removing = true; // nothing is looked at or drawn any more
            _asked.Unregister(null);
            _goes.Unregister(null);
            _look.Dispose();
            _notice?.Dispose();
            // No handheld starts anything from here on.
            _server?.Dispose();
            _discovery?.Dispose();
            // Ending would end the display too; this way the monitors are back before it does.
            Task.Run(() => _display.BringBackAsync("Scarlett Host ends")).Wait(TimeSpan.FromSeconds(4));
            _window?.Dispose();
            _timer.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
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
