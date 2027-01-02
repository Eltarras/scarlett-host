using Scarlett.Services.Streaming;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ScarlettHost
{
    /// <summary>A handheld this PC paired with. Its token is kept protected on disk (Windows' data protection, for this user).</summary>
    public sealed class PairedClient
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>The token, as the store keeps it on disk (protected); <see cref="HostState.TokenOf"/> gives it plain.</summary>
        public string ProtectedToken { get; set; } = "";
        public DateTimeOffset PairedAt { get; set; }

        /// <summary>What this handheld's Moonlight is called in Sunshine: found again by it when the handheld is forgotten.</summary>
        public string EngineName() => $"{Name} ({EngineTag(Id)})";

        /// <summary>The part of that name that is this handheld's alone. Only Scarlett Host gives Sunshine these names.</summary>
        public static string EngineTag(string id) => "Scarlett " + id[..Math.Min(12, id.Length)];
    }

    /// <summary>What Scarlett Host keeps between runs: who it is, where it listens, and the handhelds it paired with.</summary>
    public sealed class HostConfig
    {
        public string HostId { get; set; } = "";
        public string? Name { get; set; }
        public int Port { get; set; } = HostProtocol.ApiPort;
        public List<PairedClient> Clients { get; set; } = new();
        /// <summary>The login for Sunshine's API (the password protected, as tokens are); null until Sunshine is set up.</summary>
        public string? SunshineUser { get; set; }
        public string? SunshineProtectedPassword { get; set; }
        /// <summary>The password Sunshine was installed with, protected too: only until it answers and has its lasting one.</summary>
        public string? SunshineProtectedFirst { get; set; }
        /// <summary>The certificate Sunshine showed when it was set up (SHA-256): the login is only ever sent to that one.</summary>
        public string? SunshineCertificate { get; set; }
        /// <summary>Handhelds forgotten here whose Moonlight Sunshine still has to forget (<see cref="PairedClient.EngineTag"/>).</summary>
        public List<string> EngineForgets { get; set; } = new();
        /// <summary>The player was told that closing the window leaves Scarlett Host running.</summary>
        public bool ToldItStays { get; set; }
        /// <summary>A handheld gets a display of its own while it streams, when that is installed.</summary>
        public bool OwnDisplay { get; set; } = true;
        /// <summary>
        /// The monitors as they stood before a handheld's display came; null while there is none. Found at a start, the last
        /// run ended without putting them back.
        /// </summary>
        public List<MonitorPlace>? MonitorsBefore { get; set; }
        public DateTimeOffset MonitorsNotedAt { get; set; }
    }

    /// <summary>
    /// The host's state, saved as JSON: its ID (made once), its name (the PC's, unless changed), and the paired handhelds.
    /// Tokens go through <c>protect</c> and <c>unprotect</c> on their way to and from the file (DPAPI on Windows; the
    /// tests pass their own).
    /// </summary>
    public sealed class HostState
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
        private readonly string _path;
        private readonly Func<string, string> _protect, _unprotect;
        private readonly object _gate = new(), _file = new();

        public HostConfig Config { get; }

        public event Action? Changed;

        private HostState(string path, HostConfig config, Func<string, string> protect, Func<string, string> unprotect)
        {
            _path = path;
            Config = config;
            _protect = protect;
            _unprotect = unprotect;
        }

        public static HostState Load(string path, Func<string, string> protect, Func<string, string> unprotect)
        {
            HostConfig? config = null;
            try { if (File.Exists(path)) config = JsonSerializer.Deserialize<HostConfig>(File.ReadAllText(path), Json); }
            catch (JsonException) { }
            config ??= new HostConfig();
            config.Clients ??= new();
            config.EngineForgets ??= new();
            if (config.Port is < 1024 or > 65535) config.Port = HostProtocol.ApiPort;
            var state = new HostState(path, config, protect, unprotect);
            if (!HostProtocol.IsId(config.HostId))
            {
                config.HostId = HostProtocol.NewId();
                state.Save();
            }
            return state;
        }

        public string Name => string.IsNullOrWhiteSpace(Config.Name) ? Environment.MachineName : Config.Name!;

        public IReadOnlyList<PairedClient> Clients { get { lock (_gate) return Config.Clients.ToArray(); } }

        /// <summary>A paired handheld's token, or null when it isn't paired (or its token can't be read here any more).</summary>
        public string? TokenOf(string clientId)
        {
            PairedClient? client;
            lock (_gate) client = Config.Clients.FirstOrDefault(c => c.Id == clientId);
            if (client == null) return null;
            try { return _unprotect(client.ProtectedToken); }
            catch (Exception) { return null; }
        }

        public void Pair(string clientId, string clientName, string token, DateTimeOffset now)
        {
            var client = new PairedClient { Id = clientId, Name = clientName, ProtectedToken = _protect(token), PairedAt = now };
            lock (_gate)
            {
                Config.Clients.RemoveAll(c => c.Id == clientId);
                Config.Clients.Add(client);
                Config.EngineForgets.Remove(PairedClient.EngineTag(clientId));
            }
            Save();
        }

        /// <summary>The login for Sunshine's API, or null when there is none (or it can't be read here any more).</summary>
        public (string User, string Password)? SunshineLogin()
        {
            string? user, stored;
            lock (_gate) { user = Config.SunshineUser; stored = Config.SunshineProtectedPassword; }
            if (user == null || stored == null) return null;
            try { return (user, _unprotect(stored)); }
            catch (Exception) { return null; }
        }

        /// <param name="certificate">The one Sunshine showed as this login was tried (<see cref="HostConfig.SunshineCertificate"/>).</param>
        public void SetSunshineLogin(string user, string password, string certificate)
        {
            lock (_gate)
            {
                Config.SunshineUser = user;
                Config.SunshineProtectedPassword = _protect(password);
                Config.SunshineCertificate = certificate;
            }
            Save();
        }

        /// <summary>Sunshine has a login Scarlett Host knows, and not the first one any more, which was on a command line.</summary>
        public bool SunshineReady => FirstLogin() == null && SunshineLogin() != null;

        /// <summary>The password Sunshine was installed with and still has; null once it has its lasting one.</summary>
        public string? FirstLogin()
        {
            string? stored;
            lock (_gate) stored = Config.SunshineProtectedFirst;
            try { return stored == null ? null : _unprotect(stored); }
            catch (Exception) { return null; }
        }

        public void SetFirstLogin(string? password)
        {
            lock (_gate) Config.SunshineProtectedFirst = password == null ? null : _protect(password);
            Save();
        }

        /// <summary>The handheld is forgotten: nothing it signs is taken from now on, and Sunshine is to forget its Moonlight.</summary>
        public void Forget(string clientId)
        {
            lock (_gate)
            {
                if (Config.Clients.RemoveAll(c => c.Id == clientId) == 0) return;
                var tag = PairedClient.EngineTag(clientId);
                if (Config.SunshineUser != null && !Config.EngineForgets.Contains(tag)) Config.EngineForgets.Add(tag);
            }
            Save();
        }

        /// <summary>
        /// Sunshine may just have taken this handheld's Moonlight: when the handheld was forgotten while the two were pairing,
        /// Sunshine is to forget it again.
        /// </summary>
        public void EngineMayHavePaired(string clientId)
        {
            lock (_gate)
            {
                var tag = PairedClient.EngineTag(clientId);
                if (Config.SunshineUser == null || Config.Clients.Any(c => c.Id == clientId) || Config.EngineForgets.Contains(tag)) return;
                Config.EngineForgets.Add(tag);
            }
            Save();
        }

        public IReadOnlyList<string> EngineForgets { get { lock (_gate) return Config.EngineForgets.ToArray(); } }

        /// <summary>Sunshine has forgotten this one's Moonlight.</summary>
        public void EngineForgot(string tag)
        {
            lock (_gate) if (!Config.EngineForgets.Remove(tag)) return;
            Save();
        }

        public void Save()
        {
            lock (_file)
            {
                string text;
                lock (_gate) text = JsonSerializer.Serialize(Config, Json);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
                var temp = _path + ".tmp";
                File.WriteAllText(temp, text);
                File.Move(temp, _path, overwrite: true);
            }
            Changed?.Invoke();
        }
    }
}
