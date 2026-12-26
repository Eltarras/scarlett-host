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
        private readonly object _gate = new();
        private IReadOnlyList<HostGame> _games = Array.Empty<HostGame>();
        private DateTime _gamesAt = DateTime.MinValue;
        private bool _throughScarlett;

        public WindowsPc(HostState state, Action<string> log)
        {
            _state = state;
            _log = log;
        }

        public HostAnnouncement Announce() => new()
        {
            Id = _state.Config.HostId,
            Name = _state.Name,
            Port = _state.Config.Port,
            Version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "",
            Macs = HostNetwork.Macs(),
            Scarlett = ScarlettFolder() != null,
            Engine = SunshinePath() != null ? HostProtocol.Sunshine : null,
            EngineReady = SunshinePath() != null && _state.SunshineLogin() != null && SunshineRuns(),
            ControllerReady = ControllerReady,
        };

        /// <summary>
        /// Sunshine can play a controller to games here: with ViGEmBus, a driver of its own that Sunshine no longer brings, or
        /// with the paid one Sunshine offers in its place.
        /// </summary>
        public bool ControllerReady => _ownPads || File.Exists(Path.Combine(Environment.SystemDirectory, "drivers", "ViGEmBus.sys"));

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

        // ── Sunshine ────────────────────────────────────────────────────

        public async Task<bool?> PairEngineAsync(IPAddress from, string pin, PairedClient client)
        {
            using var sunshine = Sunshine();
            if (sunshine == null) return null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            try { return await sunshine.PairAsync(from, pin, client.EngineName(), TimeSpan.FromSeconds(20), cts.Token); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                _log($"Sunshine pairing: {ex.GetType().Name}");
                return false;
            }
        }

        /// <summary>
        /// Has Sunshine forget the Moonlights of handhelds that were forgotten here: until then they could still stream. What
        /// can't be done now (Sunshine isn't running) stays noted and is tried again.
        /// </summary>
        public async Task ForgetInSunshineAsync()
        {
            foreach (var tag in _state.EngineForgets)
            {
                using var sunshine = Sunshine();
                if (sunshine == null) return;
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    if (!await sunshine.ForgetAsync(tag, cts.Token)) return;
                    _state.EngineForgot(tag);
                    _log("Sunshine forgot a handheld's Moonlight");
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException) { return; }
            }
        }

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

        private static bool SunshineRuns()
        {
            if (Dev.Folder != null) return true;
            var found = Process.GetProcessesByName("sunshine");
            foreach (var p in found) p.Dispose();
            return found.Length > 0;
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
                    _throughScarlett = scarlett != null;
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
            if (LaunchPlan.For(key, games, _throughScarlett) is not { } command) return Task.FromResult(false);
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
                Process.Start(new ProcessStartInfo(command.Uri) { UseShellExecute = true })?.Dispose();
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

        private const uint SystemRequired = 1, DisplayRequired = 2;

        [DllImport("kernel32.dll")]
        private static extern uint SetThreadExecutionState(uint flags);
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
