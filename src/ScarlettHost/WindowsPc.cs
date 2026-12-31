using Microsoft.Win32;
using Scarlett.Services.Streaming;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ScarlettHost
{
    /// <summary>
    /// This PC, as the API sees it: its announcement (name, port, adapters, whether Scarlett and Sunshine are here), its
    /// games (Scarlett's library, or Steam's), and starting one (through Scarlett when that starts games by a link).
    /// </summary>
    internal sealed class WindowsPc : IHostPc
    {
        private static readonly TimeSpan GamesFresh = TimeSpan.FromSeconds(30);
        private readonly HostState _state;
        private readonly Action<string> _log;
        private readonly SunshineForgets _forgets;
        private readonly object _gate = new();
        private IReadOnlyList<HostGame> _games = Array.Empty<HostGame>();
        private DateTime _gamesAt = DateTime.MinValue;
        /// <summary>The package of the Scarlett that starts the games, or null: Steam does.</summary>
        private string? _scarlett;

        public WindowsPc(HostState state, Action<string> log)
        {
            _state = state;
            _log = log;
            _forgets = new SunshineForgets(state, Sunshine, log);
        }

        private static readonly string Version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "";

        public HostAnnouncement Who() => new() { Id = _state.Config.HostId, Name = _state.Name, Port = _state.Config.Port, Version = Version };

        public HostAnnouncement Announce() => new()
        {
            Id = _state.Config.HostId,
            Name = _state.Name,
            Port = _state.Config.Port,
            Version = Version,
            Macs = HostNetwork.Macs(),
            Scarlett = ScarlettFolder() != null,
            Engine = SunshinePath() != null ? HostProtocol.Sunshine : null,
            EngineReady = SunshinePath() != null && _state.SunshineReady && SunshineState().Answers,
            ControllerReady = ControllerReady,
        };

        /// <summary>
        /// Sunshine can play a controller to games here: with ViGEmBus, a driver of its own that Sunshine no longer brings, or
        /// with the paid one Sunshine offers in its place.
        /// </summary>
        public bool ControllerReady => _ownPads || (DriverInstalled && DriverRuns());

        /// <summary>ViGEmBus is on this PC, whether it runs or not.</summary>
        public static bool DriverInstalled => File.Exists(Path.Combine(Environment.SystemDirectory, ControllerDriver.DriverFile));

        /// <summary>ViGEmBus runs: its device is there, which is what Sunshine looks for whenever a handheld's controller comes.</summary>
        private static bool DriverRuns()
        {
            var bus = new Guid("96E42B22-F5E9-42F8-B043-ED0F932F014F");
            return CM_Get_Device_Interface_List_Size(out uint length, ref bus, null, 0) != 0 || length > 1; // an empty list has only its end
        }

        private volatile bool _ownPads;

        /// <summary>Asks Sunshine for the paid driver, when ViGEmBus isn't here.</summary>
        public async Task LookForPadsAsync()
        {
            if (ControllerReady) return;
            using var sunshine = Sunshine();
            if (sunshine == null) return;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { _ownPads = await sunshine.HasOwnPadsAsync(cts.Token); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException) { }
        }

        /// <summary>Notes whether Sunshine sees the driver, after one was installed.</summary>
        public async Task LogDriverAsync()
        {
            using var sunshine = Sunshine();
            if (sunshine == null) return;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { _log(await sunshine.SeesDriverAsync(cts.Token)); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException) { _log($"Sunshine and the controller driver: {ex.GetType().Name}"); }
        }

        // ── Sunshine ────────────────────────────────────────────────────

        public async Task<bool?> PairEngineAsync(IPAddress from, string pin, PairedClient client)
        {
            using var sunshine = Sunshine();
            if (sunshine == null) return null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            try
            {
                var how = await sunshine.PairAsync(from, pin, client.EngineName(), TimeSpan.FromSeconds(20), cts.Token);
                if (how != EnginePairing.Paired)
                    _log("Sunshine pairing: " + how switch
                    {
                        EnginePairing.NobodyAsked => "the handheld's Moonlight didn't reach Sunshine (its ports are 47984, 47989 and 48010 TCP, 47998-48000 UDP)",
                        EnginePairing.Several => "several Moonlights asked from the same address at once",
                        _ => "Sunshine and Moonlight didn't finish",
                    });
                return how == EnginePairing.Paired;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                _log($"Sunshine pairing: {ex.GetType().Name}");
                return false;
            }
        }

        /// <summary>Sunshine answers, but not to the login kept here (or with another certificate).</summary>
        public async Task<bool> SunshineRefusesAsync()
        {
            using var sunshine = Sunshine();
            if (sunshine == null || !SunshineState().Answers) return false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { return await sunshine.SignedInAsync(cts.Token) != true; }
            catch (OperationCanceledException) { return false; }
        }

        /// <summary>Has Sunshine forget the Moonlights of handhelds that were forgotten here.</summary>
        public Task ForgetInSunshineAsync() => _forgets.RunAsync();

        /// <summary>Sunshine's API with the host's login; null when Sunshine isn't installed or set up here.</summary>
        public SunshineClient? Sunshine() =>
            SunshinePath() != null && _state.SunshineLogin() is { } login && _state.Config.SunshineCertificate is { } certificate
                ? new SunshineClient(SunshineClient.Local(certificate), login.User, login.Password, SunshineApi) : null;

        public static string SunshineApi => Dev.Folder != null ? Dev.SunshineApi : SunshineRelease.ApiBase;

        public static string? SunshinePath()
        {
            var path = Dev.Folder is { } dev ? Path.Combine(dev, "sunshine.exe")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sunshine", "sunshine.exe");
            return File.Exists(path) ? path : null;
        }

        /// <summary>
        /// Whether Sunshine is up, and whether it answers yet: after it starts it looks for controllers and encoders first,
        /// up to a minute (longest without ViGEmBus), and until then neither Moonlight nor its API gets anywhere.
        /// </summary>
        public static (bool Starting, bool Answers) SunshineState()
        {
            if (Dev.Folder != null) return (true, true);
            var found = Process.GetProcessesByName("sunshine");
            foreach (var p in found) p.Dispose();
            if (found.Length == 0) return (false, false);
            try
            {
                var ports = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(l => l.Port).ToHashSet();
                return (true, ports.Contains(SunshineRelease.StreamPort) && ports.Contains(SunshineRelease.ApiPort));
            }
            catch (NetworkInformationException) { return (true, true); }
        }

        // ── Games ───────────────────────────────────────────────────────

        public IReadOnlyList<HostGame> Games()
        {
            lock (_gate)
            {
                if (DateTime.UtcNow - _gamesAt < GamesFresh) return _games;
                try
                {
                    var scarlett = ScarlettFolder();
                    _scarlett = scarlett != null ? Path.GetFileName(Path.GetDirectoryName(scarlett)) : null;
                    _games = scarlett != null ? HostLibrary.FromScarlett(File.ReadAllText(Path.Combine(scarlett, "library.json")))
                        : Dev.Folder == null && SteamRoot() is { } steam ? HostLibrary.FromSteam(steam) : Array.Empty<HostGame>();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Being written right now: what was read before stands, and it is read again at the next request.
                    _log($"games: {ex.GetType().Name}");
                    return _games;
                }
                _gamesAt = DateTime.UtcNow;
                return _games;
            }
        }

        public Task<bool> LaunchAsync(string key)
        {
            var games = Games();
            if (LaunchPlan.For(key, games, _scarlett != null) is not { } command) return Task.FromResult(false);
            // A PC woken over the network goes back to sleep after two minutes unless somebody is there: somebody is, and
            // Sunshine keeps it awake from when the picture starts.
            SetThreadExecutionState(SystemRequired | DisplayRequired);
            if (Dev.Folder is { } dev)
            {
                File.AppendAllText(Path.Combine(dev, "launched.txt"), command.Uri + Environment.NewLine);
                return Task.FromResult(true);
            }
            try
            {
                // Scarlett starts for the link when it isn't running, and plays the game once its library is there.
                if (command.ThroughScarlett && _scarlett is { } package) AppLink.OpenIn(package, command.Uri);
                else AppLink.Open(command.Uri);
                return Task.FromResult(true);
            }
            catch (Win32Exception ex)
            {
                _log($"Windows couldn't open it: {ex.NativeErrorCode}");
                return Task.FromResult(false);
            }
        }

        /// <summary>
        /// Scarlett's own folder (LocalState), when it is installed for this user, starts games by a link and has a library;
        /// null otherwise, and then Steam's games are what this PC has.
        /// </summary>
        public static string? ScarlettFolder()
        {
            if (Dev.Folder is { } dev) return File.Exists(Path.Combine(dev, "library.json")) ? dev : null;
            var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
            if (!Directory.Exists(packages)) return null;
            try
            {
                foreach (var folder in Directory.EnumerateDirectories(packages, "Scarlett_*").Select(d => Path.Combine(d, "LocalState"))
                    .Where(d => File.Exists(Path.Combine(d, "library.json"))).OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d, "library.json"))))
                {
                    var settings = Path.Combine(folder, "scarlett-settings.json");
                    if (File.Exists(settings) && HostLibrary.PlaysLinks(File.ReadAllText(settings))) return folder;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return null;
        }

        private static string? SteamRoot()
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            return key?.GetValue("SteamPath") is string path && Directory.Exists(path) ? path.Replace('/', '\\') : null;
        }

        // ── The network ─────────────────────────────────────────────────

        /// <summary>
        /// Whether Windows counts a network this PC is on as public: the firewall then keeps handhelds out whatever the rules
        /// say, as they are for private ones only. False when Windows doesn't say.
        /// </summary>
        public static bool OnPublicNetwork()
        {
            try
            {
                if (Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")) is not { } type || Activator.CreateInstance(type) is not { } instance) return false;
                dynamic manager = instance;
                foreach (dynamic network in manager.GetNetworks(1 /* connected */))
                    if ((int)network.GetCategory() == 0 /* public */) return true;
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
            return false;
        }

        /// <summary>
        /// Whether Windows Firewall lets handhelds in (<see cref="FirewallRule.LetsHandheldsIn"/>); null when it can't be
        /// read. Reading needs no administrator. It takes a moment: there are hundreds of rules.
        /// </summary>
        public static bool? AllowedOnNetwork(int apiPort)
        {
            try
            {
                if (Type.GetTypeFromProgID("HNetCfg.FwPolicy2") is not { } type || Activator.CreateInstance(type) is not { } instance) return null;
                string program = Environment.ProcessPath!;
                var rules = new List<FirewallRule>();
                dynamic policy = instance;
                if (Off(policy)) return true;
                foreach (dynamic rule in policy.Rules)
                {
                    string? name = rule.Name as string, path = rule.ApplicationName as string;
                    if (name != ElevatedScripts.FirewallRule && !string.Equals(path, program, StringComparison.OrdinalIgnoreCase)) continue;
                    int protocol = (int)rule.Protocol;
                    rules.Add(new FirewallRule(name ?? "", path, (int)rule.Action == 1, (bool)rule.Enabled, (int)rule.Direction == 1, protocol,
                        protocol is FirewallRule.Tcp or FirewallRule.Udp ? rule.LocalPorts as string : null, (int)rule.Profiles));
                }
                return FirewallRule.LetsHandheldsIn(rules, program, apiPort, HostProtocol.DiscoveryPort);
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or UnauthorizedAccessException) { return null; }
        }

        /// <summary>Windows Firewall is off on private networks: nothing to set.</summary>
        private static bool Off(dynamic policy)
        {
            try { return !(bool)policy.FirewallEnabled[FirewallRule.Private]; }
            catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return false; }
        }

        private const uint SystemRequired = 1, DisplayRequired = 2;

        [DllImport("kernel32.dll")]
        private static extern uint SetThreadExecutionState(uint flags);

        [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_List_SizeW", CharSet = CharSet.Unicode)]
        private static extern uint CM_Get_Device_Interface_List_Size(out uint length, ref Guid kind, string? device, uint flags);
    }

    /// <summary>
    /// For trying it without a real game or Sunshine: a debug build started with SCARLETTHOST_DEV set to a folder keeps its
    /// state there, has the games of its library.json, only notes what it would start (launched.txt), takes a pretend
    /// Sunshine, and listens to this PC alone. A release build doesn't have it.
    /// </summary>
    internal static class Dev
    {
#if DEBUG
        public static readonly string? Folder = Environment.GetEnvironmentVariable("SCARLETTHOST_DEV") is { Length: > 0 } f && Directory.Exists(f) ? f : null;
#else
        public static readonly string? Folder = null;
#endif
        public const string SunshineApi = "https://127.0.0.1:47995";

        /// <summary>
        /// Where it listens. IPv4 only: handhelds find this PC with an IPv4 broadcast, so nothing would come over IPv6 but
        /// strangers.
        /// </summary>
        public static IPAddress Address => Folder != null ? IPAddress.Loopback : IPAddress.Any;
    }
}
