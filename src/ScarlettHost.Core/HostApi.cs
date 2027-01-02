using Scarlett.Services.Streaming;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ScarlettHost
{
    /// <summary>What the host's API needs from the PC: what it announces, its games, and starting one.</summary>
    public interface IHostPc
    {
        /// <summary>Who this PC is, for anyone who asks: made from what is at hand, as strangers can ask without end.</summary>
        HostAnnouncement Who();

        /// <summary>Everything a paired handheld is told.</summary>
        HostAnnouncement Announce();

        IReadOnlyList<HostGame> Games();

        /// <summary>Starts a game by its key; false when it isn't one in <see cref="Games"/>, or couldn't be started.</summary>
        Task<bool> LaunchAsync(string key);

        /// <summary>
        /// Gives Sunshine the PIN Moonlight on the handheld at <paramref name="from"/> is pairing with. True when they
        /// paired, false when they didn't, null when Sunshine isn't set up here.
        /// </summary>
        Task<bool?> PairEngineAsync(IPAddress from, string pin, PairedClient client);
    }

    /// <summary>
    /// The host's HTTP API (<see cref="HostProtocol"/>), under /v1/: GET info (anyone, who it is), POST pair/start and
    /// pair/finish (anyone, guarded by the PIN), and for paired handhelds, signed: GET info (everything) and games, POST
    /// launch, stream, engine/pair and unpair. Answers only the local network, and never a web page.
    /// </summary>
    public sealed class HostApi
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private readonly IHostPc _pc;
        private readonly HostState _state;
        private readonly PairingManager _pairing;
        private readonly RequestGuard _guard;
        private readonly Action<string> _log;
        private readonly HandheldDisplay? _display;
        /// <summary>One game is started, and one Moonlight paired, at a time: a second start waits, a second pairing is refused.</summary>
        private readonly SemaphoreSlim _launching = new(1, 1), _enginePairing = new(1, 1);

        /// <summary>How long a start waits for the one before it: longer than a display that doesn't come takes, and less than the handheld waits.</summary>
        public TimeSpan LaunchWait { get; init; } = TimeSpan.FromSeconds(25);

        public HostApi(IHostPc pc, HostState state, PairingManager pairing, RequestGuard guard, Action<string>? log = null, HandheldDisplay? display = null)
        {
            _pc = pc;
            _display = display;
            _state = state;
            _pairing = pairing;
            _guard = guard;
            _log = log ?? (_ => { });
        }

        public async Task<HttpResponseData> HandleAsync(HttpRequestData request)
        {
            if (!HostNetwork.IsLocal(request.Remote) || FromAWebPage(request)) return HttpResponseData.Empty(403);
            if (request.Method == "POST" && request.Header("Content-Type")?.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) != true)
                return HttpResponseData.Empty(415);
            var path = request.PathAndQuery.Split('?')[0];
            try { return await AnswerAsync(request, path); }
            catch (Exception ex)
            {
                LogNowAndThen($"{Known(path)}: {ex.GetType().Name}");
                return HttpResponseData.Empty(500);
            }
        }

        private long _saidAt = long.MinValue / 2;
        private int _unsaid;

        /// <summary>What anyone on the network can cause without end is logged once a minute, so it can't push everything else out of the log.</summary>
        private void LogNowAndThen(string text)
        {
            int before;
            lock (_launching)
            {
                long now = Environment.TickCount64;
                if (now - _saidAt < 60_000)
                {
                    _unsaid++;
                    return;
                }
                (_saidAt, before, _unsaid) = (now, _unsaid, 0);
            }
            _log(before == 0 ? text : $"{text} (and {before} like it before)");
        }

        private async Task<HttpResponseData> AnswerAsync(HttpRequestData request, string path)
        {
            switch (request.Method, path)
            {
                case ("GET", "/v1/info") when request.Header(HostProtocol.SignatureHeader) == null:
                    return Ok(_pc.Who().Public());
                case ("POST", "/v1/pair/start"):
                {
                    if (Read<PairStartRequest>(request) is not { } start) return HttpResponseData.Empty(400);
                    var (outcome, answer) = _pairing.Start(start, request.Remote);
                    var said = $"pairing asked for by {PairingManager.Clean(start.ClientName)}: {outcome}";
                    if (outcome == PairStart.Started) _log(said);
                    else LogNowAndThen(said);
                    return outcome switch
                    {
                        PairStart.Started => Ok(answer!),
                        PairStart.Busy => HttpResponseData.Empty(409),
                        PairStart.TooMany => HttpResponseData.Empty(429),
                        _ => HttpResponseData.Empty(400),
                    };
                }
                case ("POST", "/v1/pair/finish"):
                {
                    if (Read<PairFinishRequest>(request) is not { } finish) return HttpResponseData.Empty(400);
                    var (outcome, answer, left) = _pairing.Finish(finish, request.Remote);
                    if (outcome == PairOutcome.Unknown) LogNowAndThen($"pairing: {outcome}");
                    else _log($"pairing: {outcome}");
                    return outcome switch
                    {
                        PairOutcome.Paired => Ok(answer!),
                        PairOutcome.WrongPin => Ok(new PairRefused { TriesLeft = left }) with { Status = 403 },
                        _ => HttpResponseData.Empty(404),
                    };
                }
                case ("GET", "/v1/info" or "/v1/games") or ("POST", "/v1/launch" or "/v1/stream" or "/v1/engine/pair" or "/v1/unpair"):
                {
                    var (result, client, token) = _guard.Check(request);
                    if (result == Signed.No) return HttpResponseData.Empty(401);
                    // Rightly signed but not from now: the handheld's clock is off (or this one's). It asks again with this time.
                    var answer = result == Signed.WrongTime
                        ? Ok(new HostClock { Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }) with { Status = 401 }
                        : await SignedAnswerAsync(request, path, client!, token!);
                    return answer with { Answer = HostProtocol.SignAnswer(token!, request.Header(HostProtocol.SignatureHeader)!, answer.Status, answer.Body) };
                }
                default:
                    return HttpResponseData.Empty(404);
            }
        }

        private async Task<HttpResponseData> SignedAnswerAsync(HttpRequestData request, string path, PairedClient client, string token)
        {
            switch (path)
            {
                case "/v1/info": return Ok(_pc.Announce());
                case "/v1/games": return Ok(_pc.Games());
                case "/v1/launch":
                {
                    if (Read<LaunchRequest>(request) is not { Key: { Length: > 0 and <= 200 } key } launch) return HttpResponseData.Empty(400);
                    // The PC's own list decides, and what is started is made from that list, not from what was sent.
                    if (_pc.Games().FirstOrDefault(g => string.Equals(g.Key, key, StringComparison.OrdinalIgnoreCase)) is not { } game)
                    {
                        _log($"{client.Name} asked for a game this PC doesn't have");
                        return HttpResponseData.Empty(404);
                    }
                    // One at a time. Somebody who left a start and begins another waits for the first, whose display may just be coming.
                    if (!await _launching.WaitAsync(LaunchWait)) return HttpResponseData.Empty(429);
                    try
                    {
                        // Its game would start on the display of the one that streams.
                        if (_display?.HeldByAnother(client.Id) == true)
                        {
                            _log($"{client.Name} asked for {game.Key} while {_display.For?.Name} streams: refused");
                            return HttpResponseData.Empty(409);
                        }
                        // Before the game, which opens on whatever is the main display then. An older Scarlett doesn't say how big its screen is.
                        string? display = null;
                        if (_display != null && launch is not { Width: 0, Height: 0 }) display = await _display.BeginAsync(client, new DisplayMode(launch.Width, launch.Height, launch.Rate), Name(launch.Stream));
                        else if (_display != null) await _display.OverAsync(client.Id);
                        bool started = await _pc.LaunchAsync(game.Key);
                        _log($"{client.Name} asked for {game.Key}: {(started ? "started" : "couldn't be started")}");
                        if (!started && _display != null) await _display.OverAsync(client.Id);
                        return !started ? HttpResponseData.Empty(503) : display == null ? HttpResponseData.Empty(204) : Ok(new LaunchAnswer { Display = display });
                    }
                    finally { _launching.Release(); }
                }
                case "/v1/stream":
                {
                    if (Read<StreamWord>(request) is not { } word) return HttpResponseData.Empty(400);
                    if (word.Over && _display != null) await _display.OverAsync(client.Id, Name(word.Stream));
                    return HttpResponseData.Empty(word.Over || _display?.Heard(client.Id, Name(word.Stream)) == true ? 204 : 410);
                }
                case "/v1/engine/pair":
                {
                    if (Read<EnginePairRequest>(request) is not { } pair || HostProtocol.OpenPin(token, pair.SealedPin) is not { } pin) return HttpResponseData.Empty(400);
                    if (!_enginePairing.Wait(0)) return HttpResponseData.Empty(429);
                    try
                    {
                        var paired = await _pc.PairEngineAsync(request.Remote, pin, client);
                        _log($"{client.Name}: Moonlight and Sunshine: {(paired == null ? "Sunshine isn't set up" : paired.Value ? "paired" : "didn't pair")}");
                        return HttpResponseData.Empty(paired switch { true => 204, false => 409, null => 503 });
                    }
                    finally
                    {
                        _state.EngineMayHavePaired(client.Id);
                        _enginePairing.Release();
                    }
                }
                case "/v1/unpair":
                    _state.Forget(client.Id);
                    _log($"{client.Name} forgot this PC");
                    if (_display != null) await _display.OverAsync(client.Id);
                    return HttpResponseData.Empty(204);
                default: return HttpResponseData.Empty(404);
            }
        }

        /// <summary>
        /// A browser sent this, for whatever page is open in it. Scarlett never sends these headers; and a page that had its
        /// own name point to this PC's address (DNS rebinding) still sends that name as the Host, where Scarlett uses the address.
        /// </summary>
        internal static bool FromAWebPage(HttpRequestData r)
        {
            if (r.Headers.Keys.Any(h => h.Equals("Origin", StringComparison.OrdinalIgnoreCase) || h.Equals("Referer", StringComparison.OrdinalIgnoreCase)
                || h.StartsWith("Sec-", StringComparison.OrdinalIgnoreCase))) return true;
            return r.Header("Host") is not { } host || !IPEndPoint.TryParse(host, out _);
        }

        private static string Name(string? stream) => HostProtocol.IsId(stream) ? stream! : "";

        private static string Known(string path) => path.StartsWith("/v1/", StringComparison.Ordinal) && path.Length < 32 && path.All(c => char.IsAsciiLetterOrDigit(c) || c == '/') ? path : "a request";

        private static T? Read<T>(HttpRequestData request) where T : class
        {
            try { return JsonSerializer.Deserialize<T>(request.Body, Json); }
            catch (JsonException) { return null; }
        }

        private static HttpResponseData Ok<T>(T value) => new(200, JsonSerializer.SerializeToUtf8Bytes(value, Json));
    }

    /// <summary>
    /// Answers a handheld's search (<see cref="HostProtocol.Probe"/>, broadcast to UDP <see cref="HostProtocol.DiscoveryPort"/>)
    /// with who this PC is, sent back to where the search came from. A few answers a second at most, and fewer to one address:
    /// with a forged sender address they would go to somebody else.
    /// </summary>
    public sealed class DiscoveryResponder : IDisposable
    {
        private const int AnswersPerSecond = 10, AnswersPerAddress = 3;
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private readonly UdpClient _udp;
        private readonly Func<HostAnnouncement> _who;
        private readonly Action<string> _log;
        private readonly CancellationTokenSource _stop = new();

        public DiscoveryResponder(IPAddress address, int port, Func<HostAnnouncement> who, Action<string>? log = null)
        {
            _udp = new UdpClient(AddressFamily.InterNetwork);
            // Nobody else may answer in this program's place by listening on the same port.
            _udp.ExclusiveAddressUse = true;
            _udp.Client.Bind(new IPEndPoint(address, port));
            _who = who;
            _log = log ?? (_ => { });
        }

        public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

        public void Start() => _ = Task.Run(Loop);

        private async Task Loop()
        {
            var probe = Encoding.ASCII.GetBytes(HostProtocol.Probe);
            long second = 0;
            int answers = 0;
            var to = new Dictionary<IPAddress, int>();
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var received = await _udp.ReceiveAsync(_stop.Token);
                    if (!received.Buffer.AsSpan().SequenceEqual(probe) || !HostNetwork.IsLocal(received.RemoteEndPoint.Address)) continue;
                    long now = Environment.TickCount64 / 1000;
                    if (now != second)
                    {
                        (second, answers) = (now, 0);
                        to.Clear();
                    }
                    int here = to.GetValueOrDefault(received.RemoteEndPoint.Address);
                    if (here >= AnswersPerAddress || answers >= AnswersPerSecond) continue;
                    to[received.RemoteEndPoint.Address] = here + 1;
                    answers++;
                    var answer = JsonSerializer.SerializeToUtf8Bytes(_who().Public(), Json);
                    await _udp.SendAsync(answer, answer.Length, received.RemoteEndPoint);
                }
                catch (Exception) when (_stop.IsCancellationRequested) { return; }
                catch (SocketException) { await Task.Delay(100); }
                catch (Exception ex)
                {
                    // Whatever it was, the next search is answered: ending here would hide this PC until it is started again.
                    _log($"search: {ex.GetType().Name}");
                    await Task.Delay(1000);
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _udp.Dispose();
        }
    }

    public static class HostNetwork
    {
        /// <summary>
        /// A local-network address: loopback, private IPv4 (10/8, 172.16/12, 192.168/16), link-local, or IPv6 unique-local or
        /// link-local. Not carrier-grade NAT (100.64/10): behind a provider that uses it, those are other customers.
        /// </summary>
        public static bool IsLocal(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address)) return true;
            var b = address.GetAddressBytes();
            return address.AddressFamily == AddressFamily.InterNetwork
                ? b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254)
                : address.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC;
        }

        /// <summary>The hardware addresses of the PC's wired and wireless adapters that are up ("AA-BB-CC-DD-EE-FF").</summary>
        public static List<string> Macs()
        {
            var macs = new List<string>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up
                        || nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet)) continue;
                    var bytes = nic.GetPhysicalAddress().GetAddressBytes();
                    if (bytes.Length == 6 && bytes.Any(b => b != 0)) macs.Add(string.Join("-", bytes.Select(b => b.ToString("X2"))));
                }
            }
            catch (NetworkInformationException) { }
            return macs.Distinct().ToList();
        }
    }
}
