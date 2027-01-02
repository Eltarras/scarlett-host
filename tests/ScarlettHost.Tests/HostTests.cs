using Scarlett.Services.Streaming;
using ScarlettHost;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ScarlettHost.Tests
{
    public sealed class HostTests : IDisposable
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private static readonly string Ally = new('a', 32), Go = new('b', 32);
        private static readonly IPAddress Home = IPAddress.Parse("192.168.1.40"), Other = IPAddress.Parse("192.168.1.41");
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "scarlett-host-tests-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }

        private HostState State() => HostState.Load(Path.Combine(_dir, "host.json"), t => "p:" + t, t => t.StartsWith("p:") ? t[2..] : throw new FormatException());

        private sealed class FakePc : IHostPc
        {
            public readonly List<string> Launched = new();
            public TaskCompletionSource<bool>? Starting;
            public HostAnnouncement Who() => new() { Id = "host-1", Name = "Desk" };
            public HostAnnouncement Announce() => new() { Id = "host-1", Name = "Desk", Macs = { "AA-BB-CC-DD-EE-FF" }, Engine = "sunshine", EngineReady = true, ControllerReady = true };
            public IReadOnlyList<HostGame> Games() => new[] { new HostGame { Key = "steam:1030300", Name = "Silksong" } };
            public Task<bool> LaunchAsync(string key)
            {
                Launched.Add(key);
                return Starting?.Task ?? Task.FromResult(true);
            }
            public readonly List<string> EnginePins = new();
            public bool? EngineAnswer = true;
            public Action? WhileEnginePairs;
            public Task<bool?> PairEngineAsync(IPAddress from, string pin, PairedClient client)
            {
                EnginePins.Add($"{client.EngineName()}:{pin}");
                WhileEnginePairs?.Invoke();
                return Task.FromResult(EngineAnswer);
            }
        }

        // ── State ───────────────────────────────────────────────────────

        [Fact]
        public void TheHostKeepsItsIdAndProtectsTokensOnDisk()
        {
            var state = State();
            state.Pair(Ally, "Ally", "secret-token", DateTimeOffset.UnixEpoch);

            var again = State();
            Assert.True(HostProtocol.IsId(state.Config.HostId));
            Assert.Equal(state.Config.HostId, again.Config.HostId);
            Assert.Equal("secret-token", again.TokenOf(Ally));
            Assert.DoesNotContain("\"secret-token\"", File.ReadAllText(Path.Combine(_dir, "host.json")));
            again.Forget(Ally);
            Assert.Null(State().TokenOf(Ally));
        }

        [Fact]
        public void AForgottenHandheldsMoonlightIsNotedUntilSunshineForgetsIt()
        {
            var state = State();
            state.Pair(Go, "Go", "t", DateTimeOffset.UnixEpoch);
            state.Forget(Go);
            Assert.Empty(state.EngineForgets); // no Sunshine set up: nothing it could know

            state.SetSunshineLogin("scarletthost", "pw", "AB");
            state.Pair(Ally, "Ally", "t", DateTimeOffset.UnixEpoch);
            Assert.Equal("Ally (Scarlett aaaaaaaaaaaa)", Assert.Single(state.Clients).EngineName());
            state.Forget(Ally);
            state.Forget(Ally);
            Assert.Equal("Scarlett aaaaaaaaaaaa", Assert.Single(State().EngineForgets)); // across a restart
            state.EngineForgot("Scarlett aaaaaaaaaaaa");
            Assert.Empty(State().EngineForgets);
        }

        // ── Pairing ─────────────────────────────────────────────────────

        private static (PairingManager Pairing, List<string> Pins) Pairing(HostState state, Func<DateTimeOffset>? now = null)
        {
            var pins = new List<string>();
            var pairing = new PairingManager(state, now, () => "123456");
            pairing.PinShown += (_, name, pin) => pins.Add($"{name}:{pin}");
            return (pairing, pins);
        }

        /// <summary>The handheld's half: its share and proof for the PIN typed, as Scarlett sends them.</summary>
        private static (PairFinishRequest Request, byte[] Secret) Typed(PairStartResponse start, string client, string pin)
        {
            using var exchange = HostProtocol.Exchange(pin, start.PairingId, start.HostId, client);
            var secret = exchange.Finish(Convert.FromBase64String(start.HostShare), first: false)!;
            return (new PairFinishRequest { PairingId = start.PairingId, ClientShare = Convert.ToBase64String(exchange.Share), Proof = HostProtocol.ClientProof(secret, start.PairingId) }, secret);
        }

        private static PairStartRequest Asks(string client, string name = "ROG Ally") => new() { ClientId = client, ClientName = name };

        [Fact]
        public void AHandheldWithThePinIsPairedAndBothKnowTheSameToken()
        {
            var state = State();
            var (pairing, pins) = Pairing(state);

            var start = pairing.Start(Asks(Ally), Home).Answer!;
            Assert.Equal(new[] { "ROG Ally:123456" }, pins);
            var (request, secret) = Typed(start, Ally, "123456");
            var (outcome, answer, _) = pairing.Finish(request, Home);

            Assert.Equal(PairOutcome.Paired, outcome);
            Assert.True(HostProtocol.Same(answer!.Proof, HostProtocol.HostProof(secret, start.PairingId)));
            Assert.Equal(HostProtocol.Token(secret, start.PairingId), state.TokenOf(Ally));
            Assert.Equal(PairOutcome.Unknown, pairing.Finish(request, Home).Outcome); // sent again
        }

        [Fact]
        public void AWrongPinCanBeCorrectedAndTheThirdEndsThePairing()
        {
            var (pairing, _) = Pairing(State());
            var ended = new List<string>();
            pairing.PinDone += ended.Add;
            var first = pairing.Start(Asks(Ally), Home).Answer!;
            Assert.Equal((PairOutcome.WrongPin, 2), Try("000000", first));
            Assert.Equal((PairOutcome.Paired, 0), Try("123456", first));

            var start = pairing.Start(Asks(Ally), Home).Answer!;
            Assert.Equal((PairOutcome.WrongPin, 2), Try("000000", start));
            Assert.Equal((PairOutcome.WrongPin, 1), Try("000001", start));
            Assert.Equal((PairOutcome.WrongPin, 0), Try("000002", start));
            Assert.Equal((PairOutcome.Unknown, 0), Try("123456", start));
            Assert.Equal(new[] { first.PairingId, start.PairingId }, ended);

            (PairOutcome, int) Try(string pin, PairStartResponse to)
            {
                var (outcome, _, left) = pairing.Finish(Typed(to, Ally, pin).Request, Home);
                return (outcome, left);
            }
        }

        [Fact]
        public void ATryThatHoldsNothingCountsToo()
        {
            var (pairing, _) = Pairing(State());
            var start = pairing.Start(Asks(Ally), Home).Answer!;

            Assert.Equal(2, pairing.Finish(new PairFinishRequest { PairingId = start.PairingId }, Home).TriesLeft);
            Assert.Equal(1, pairing.Finish(new PairFinishRequest { PairingId = start.PairingId, ClientShare = "bm90IGEga2V5", Proof = "x" }, Home).TriesLeft);
            Assert.Equal(0, pairing.Finish(new PairFinishRequest { PairingId = start.PairingId, ClientShare = Convert.ToBase64String(new byte[32]), Proof = null! }, Home).TriesLeft);
        }

        [Fact]
        public void APairingIsFinishedOnlyFromWhereItStartedAndInTime()
        {
            var now = DateTimeOffset.UnixEpoch;
            var (pairing, _) = Pairing(State(), () => now);
            var ended = new List<string>();
            pairing.PinDone += ended.Add;
            var start = pairing.Start(Asks(Ally), Home).Answer!;
            var request = Typed(start, Ally, "123456").Request;

            Assert.Equal(PairOutcome.Unknown, pairing.Finish(request, Other).Outcome);
            now += PairingManager.Lifetime;
            pairing.Tidy();
            Assert.Equal(new[] { start.PairingId }, ended); // its window goes by itself
            Assert.Equal(PairOutcome.Unknown, pairing.Finish(request, Home).Outcome);
        }

        [Fact]
        public void OnePairingAtATimeAndOnlyFromAHandheldThatSaysWhoItIs()
        {
            var (pairing, pins) = Pairing(State());
            var ended = new List<string>();
            pairing.PinDone += ended.Add;
            var first = pairing.Start(Asks(Ally), Home).Answer!;

            Assert.Equal(PairStart.Busy, pairing.Start(Asks(Go), Other).Outcome);
            Assert.Equal(PairStart.Busy, pairing.Start(Asks(Ally), Other).Outcome); // somebody else with its ID doesn't end it
            Assert.Empty(ended);
            Assert.Equal(PairStart.Started, pairing.Start(Asks(Ally), Home).Outcome); // the same handheld starts over
            Assert.Equal(new[] { first.PairingId }, ended);
            Assert.Equal(2, pins.Count);
            Assert.Equal(PairStart.NotARequest, pairing.Start(Asks(""), Home).Outcome);
            Assert.Equal(PairStart.NotARequest, pairing.Start(Asks("../../x"), Home).Outcome);
        }

        [Fact]
        public void PinWindowsCantBeMadeToPopUpWithoutEnd()
        {
            var now = DateTimeOffset.UnixEpoch;
            var (pairing, pins) = Pairing(State(), () => now);
            for (int i = 0; i < 100; i++) pairing.Start(Asks(Ally), Home);
            Assert.Equal(PairingManager.StartsPerAddress, pins.Count);
            // Other addresses, each its own: the network as a whole has a limit too.
            for (int i = 0; i < 100; i++)
            {
                now += TimeSpan.FromSeconds(4);
                pairing.Refuse(pairing.Start(Asks(Go), IPAddress.Parse($"192.168.2.{i + 1}")).Answer?.PairingId ?? "");
            }
            Assert.Equal(PairingManager.StartsInAll, pins.Count);
            pairing.AllowAgain();
            Assert.False(pairing.Paused);
        }

        [Fact]
        public void ClosingThePinsWindowKeepsThatAddressOutForAWhile()
        {
            var now = DateTimeOffset.UnixEpoch;
            var (pairing, _) = Pairing(State(), () => now);
            var start = pairing.Start(Asks(Ally), Home).Answer!;
            pairing.Refuse(start.PairingId);

            Assert.Equal(PairOutcome.Unknown, pairing.Finish(Typed(start, Ally, "123456").Request, Home).Outcome);
            Assert.Equal(PairStart.TooMany, pairing.Start(Asks(Ally), Home).Outcome);
            Assert.True(pairing.Paused);
            pairing.AllowAgain();
            Assert.Equal(PairStart.Started, pairing.Start(Asks(Ally), Home).Outcome);
            pairing.Refuse(pairing.Start(Asks(Ally), Home).Answer!.PairingId);
            now += PairingManager.Window;
            Assert.False(pairing.Paused);
            Assert.Equal(PairStart.Started, pairing.Start(Asks(Ally), Home).Outcome);
        }

        [Fact]
        public void GuessingPinsStopsAfterAFewWhereverItComesFrom()
        {
            var now = DateTimeOffset.UnixEpoch;
            var (pairing, _) = Pairing(State(), () => now);
            int guesses = 0;
            for (int i = 0; i < 55; i++, now += TimeSpan.FromMinutes(1))
            {
                var from = IPAddress.Parse($"192.168.3.{i + 1}");
                if (pairing.Start(Asks(Go), from).Answer is not { } start) continue;
                for (int j = 0; j < 5; j++)
                    if (pairing.Finish(Typed(start, Go, $"{i * 10 + j:D6}").Request, from).Outcome == PairOutcome.WrongPin) guesses++;
            }
            Assert.Equal(PairingManager.WrongLimit, guesses);
            Assert.True(pairing.Paused);
            now += PairingManager.WrongWindow;
            Assert.Equal(PairStart.Started, pairing.Start(Asks(Ally), Home).Outcome);
        }

        [Theory]
        [InlineData("ROG Ally", "ROG Ally")]
        [InlineData("a\r\n2026-01-01 forged line", "a2026-01-01 forged line")]
        [InlineData("\u202Eylla", "ylla")]
        [InlineData("  ", "Handheld")]
        [InlineData(null, "Handheld")]
        public void ANameFromTheNetworkIsCleanedBeforeItIsShownOrLogged(string? sent, string shown) => Assert.Equal(shown, PairingManager.Clean(sent));

        // ── Signed requests ─────────────────────────────────────────────

        private static readonly string Token = Convert.ToBase64String(new byte[32]);

        private static HttpRequestData SignedRequest(string client, string token, long time, string method = "GET", string path = "/v1/games", byte[]? body = null, string nonce = "nonce-01") =>
            new(method, path, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Host"] = "192.168.1.2:47631", ["Content-Type"] = "application/json", [HostProtocol.ClientHeader] = client, [HostProtocol.TimeHeader] = time.ToString(),
                [HostProtocol.NonceHeader] = nonce, [HostProtocol.SignatureHeader] = HostProtocol.SignRequest(token, method, path, time, nonce, body),
            }, body ?? [], Home);

        [Fact]
        public void ASignedRequestIsTakenOnce()
        {
            var state = State();
            state.Pair(Ally, "Ally", Token, DateTimeOffset.UnixEpoch);
            var now = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);
            var guard = new RequestGuard(state, () => now);
            long time = now.ToUnixTimeSeconds();
            var request = SignedRequest(Ally, Token, time);

            Assert.Equal(Signed.Yes, guard.Check(request).Result);
            Assert.Equal(Signed.No, guard.Check(request).Result); // sent again
            Assert.Equal(Signed.Yes, guard.Check(SignedRequest(Ally, Token, time, nonce: "nonce-02")).Result); // the same wish in the same second
            Assert.Equal(Signed.No, guard.Check(SignedRequest(Go, Token, time)).Result);
            Assert.Equal(Signed.No, guard.Check(SignedRequest(Ally, Convert.ToBase64String(new byte[31]), time)).Result);
            Assert.Equal(Signed.No, guard.Check(request with { PathAndQuery = "/v1/info" }).Result);
            Assert.Equal(Signed.No, guard.Check(request with { Body = [1] }).Result);
            now += TimeSpan.FromMinutes(3);
            Assert.Equal(Signed.WrongTime, guard.Check(request).Result);
            state.Forget(Ally);
            Assert.Equal(Signed.No, guard.Check(SignedRequest(Ally, Token, now.ToUnixTimeSeconds())).Result);
        }

        [Fact]
        public void ARequestFromBeforeTheHostStartedIsNotTakenAgainAfterIt()
        {
            var state = State();
            state.Pair(Ally, "Ally", Token, DateTimeOffset.UnixEpoch);
            var now = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);
            var request = SignedRequest(Ally, Token, now.ToUnixTimeSeconds());
            Assert.Equal(Signed.Yes, new RequestGuard(state, () => now).Check(request).Result);

            now += TimeSpan.FromSeconds(10);
            Assert.Equal(Signed.WrongTime, new RequestGuard(state, () => now).Check(request).Result); // the PC restarted
        }

        [Fact]
        public void AClockThatIsPutRightAfterTheHostStartedLocksNobodyOut()
        {
            var state = State();
            state.Pair(Ally, "Ally", Token, DateTimeOffset.UnixEpoch);
            var right = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);
            var now = right + TimeSpan.FromHours(2); // as another system on the same PC may leave it
            var running = TimeSpan.Zero;
            var guard = new RequestGuard(state, () => now, () => running);
            var early = SignedRequest(Ally, Token, right.ToUnixTimeSeconds(), nonce: "nonce-early");

            running = TimeSpan.FromSeconds(30);
            now = right + running;
            Assert.Equal(Signed.Yes, guard.Check(SignedRequest(Ally, Token, now.ToUnixTimeSeconds())).Result);
            Assert.Equal(Signed.Yes, guard.Check(early).Result);
            Assert.Equal(Signed.No, guard.Check(early).Result);
            Assert.Equal(Signed.WrongTime, guard.Check(SignedRequest(Ally, Token, right.ToUnixTimeSeconds() - 1, nonce: "nonce-before")).Result);
        }

        // ── The API ─────────────────────────────────────────────────────

        private HostApi Api(FakePc pc, HostState state, List<string>? log = null) => new(pc, state, Pairing(state).Pairing, new RequestGuard(state), log == null ? null : log.Add);

        [Fact]
        public async Task AHandheldPairsListsGamesAndStartsOneOverHttp()
        {
            var state = State();
            var pc = new FakePc();
            var log = new List<string>();
            using var server = new MiniHttpServer(IPAddress.Loopback, 0, Api(pc, state, log).HandleAsync);
            server.Start();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };

            // Anyone sees who it is, and no more.
            var info = JsonSerializer.Deserialize<HostAnnouncement>(await http.GetStringAsync("/v1/info"), Json)!;
            Assert.Equal(("host-1", 0, null), (info.Id, info.Macs.Count, info.Engine));

            var start = await Read<PairStartResponse>(await http.PostAsync("/v1/pair/start", Body(Asks(Ally, "Ally"))));
            var wrong = await http.PostAsync("/v1/pair/finish", Body(Typed(start, Ally, "654321").Request));
            Assert.Equal((HttpStatusCode.Forbidden, 2), (wrong.StatusCode, (await Read<PairRefused>(wrong)).TriesLeft));
            var (request, secret) = Typed(start, Ally, "123456");
            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/v1/pair/finish", Body(request))).StatusCode);
            var token = HostProtocol.Token(secret, start.PairingId);

            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/v1/games")).StatusCode);
            Assert.Equal("steam:1030300", Assert.Single(await Read<List<HostGame>>(await Send(HttpMethod.Get, "/v1/games"))).Key);
            Assert.Equal("AA-BB-CC-DD-EE-FF", Assert.Single((await Read<HostAnnouncement>(await Send(HttpMethod.Get, "/v1/info"))).Macs));
            Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, "/v1/launch", new LaunchRequest { Key = "STEAM:1030300" })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/v1/launch", new LaunchRequest { Key = "steam:1" })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/v1/launch", new LaunchRequest { Key = "C:\\Windows\\System32\\calc.exe" })).StatusCode);
            Assert.Equal(new[] { "steam:1030300" }, pc.Launched); // as the PC's own list writes it, and nothing else

            Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, "/v1/engine/pair", new EnginePairRequest { SealedPin = HostProtocol.SealPin(token, "0427") })).StatusCode);
            Assert.Equal(new[] { "Ally (Scarlett aaaaaaaaaaaa):0427" }, pc.EnginePins);
            pc.EngineAnswer = null;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Send(HttpMethod.Post, "/v1/engine/pair", new EnginePairRequest { SealedPin = HostProtocol.SealPin(token, "0427") })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/v1/engine/pair", new EnginePairRequest { SealedPin = "0427" })).StatusCode);

            // The handheld forgets the PC: nothing it signs is taken after that.
            Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, "/v1/unpair")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/v1/games", signedAnswer: false)).StatusCode);

            var logged = string.Join('\n', log);
            foreach (var secretText in new[] { token, "123456", "654321", "0427", "127.0.0.1", start.PairingId }) Assert.DoesNotContain(secretText, logged);

            async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null, bool signedAnswer = true)
            {
                var bytes = body == null ? [] : JsonSerializer.SerializeToUtf8Bytes(body, Json);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                string nonce = HostProtocol.NewNonce(), signature = HostProtocol.SignRequest(token, method.Method, path, now, nonce, bytes);
                using var message = new HttpRequestMessage(method, path);
                if (method == HttpMethod.Post) message.Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("application/json") } };
                message.Headers.Add(HostProtocol.ClientHeader, Ally);
                message.Headers.Add(HostProtocol.TimeHeader, now.ToString());
                message.Headers.Add(HostProtocol.NonceHeader, nonce);
                message.Headers.Add(HostProtocol.SignatureHeader, signature);
                var answer = await http.SendAsync(message);
                Assert.Equal(signedAnswer, answer.Headers.TryGetValues(HostProtocol.AnswerHeader, out var proof));
                if (signedAnswer) Assert.Equal(HostProtocol.SignAnswer(token, signature, (int)answer.StatusCode, await answer.Content.ReadAsByteArrayAsync()), proof!.Single());
                return answer;
            }
        }

        private static StringContent Body<T>(T value) => new(JsonSerializer.Serialize(value, Json), Encoding.UTF8, "application/json");

        private static async Task<T> Read<T>(HttpResponseMessage answer) => JsonSerializer.Deserialize<T>(await answer.Content.ReadAsStringAsync(), Json)!;

        [Fact]
        public async Task AHandheldWhoseClockIsOffIsToldTheTimeInASignedAnswer()
        {
            var state = State();
            state.Pair(Ally, "Ally", Token, DateTimeOffset.UnixEpoch);
            var api = Api(new FakePc(), state);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var request = SignedRequest(Ally, Token, now - 3 * 3600); // the hours a second system on it shifts the clock by

            var answer = await api.HandleAsync(request);
            Assert.Equal(401, answer.Status);
            Assert.InRange(JsonSerializer.Deserialize<HostClock>(answer.Body, Json)!.Time, now, now + 10);
            Assert.Equal(HostProtocol.SignAnswer(Token, request.Header(HostProtocol.SignatureHeader)!, 401, answer.Body), answer.Answer);
            // Who isn't paired learns nothing from it.
            Assert.Null((await api.HandleAsync(SignedRequest(Go, Token, now - 3 * 3600))).Answer);
        }

        [Fact]
        public async Task OneGameStartsAtATime()
        {
            var state = State();
            state.Pair(Ally, "Ally", Token, DateTimeOffset.UnixEpoch);
            var pc = new FakePc { Starting = new() };
            var api = new HostApi(pc, state, new PairingManager(state), new RequestGuard(state)) { LaunchWait = TimeSpan.FromMilliseconds(50) };
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var body = JsonSerializer.SerializeToUtf8Bytes(new LaunchRequest { Key = "steam:1030300" }, Json);

            var first = api.HandleAsync(SignedRequest(Ally, Token, now, "POST", "/v1/launch", body, "nonce-01"));
            Assert.Equal(429, (await api.HandleAsync(SignedRequest(Ally, Token, now, "POST", "/v1/launch", body, "nonce-02"))).Status);
            pc.Starting.SetResult(true);
            Assert.Equal(204, (await first).Status);
            Assert.Single(pc.Launched);

            // Somebody who leaves a start and begins another at once: that waits for the first.
            pc.Starting = new();
            api = new HostApi(pc, state, new PairingManager(state), new RequestGuard(state));
            first = api.HandleAsync(SignedRequest(Ally, Token, now, "POST", "/v1/launch", body, "nonce-03"));
            var second = api.HandleAsync(SignedRequest(Ally, Token, now, "POST", "/v1/launch", body, "nonce-04"));
            await Task.Delay(50);
            Assert.False(second.IsCompleted);
            pc.Starting.SetResult(true);
            Assert.Equal((204, 204), ((await first).Status, (await second).Status));
        }

        [Fact]
        public async Task OnlyTheLocalNetworkIsAnswered()
        {
            var api = Api(new FakePc(), State());
            var request = new HttpRequestData("GET", "/v1/info", new Dictionary<string, string> { ["Host"] = "192.168.1.2:47631" }, [], IPAddress.Parse("8.8.8.8"));

            Assert.Equal(403, (await api.HandleAsync(request)).Status);
            Assert.Equal(200, (await api.HandleAsync(request with { Remote = Home })).Status);
        }

        [Theory]
        [InlineData("Host", "evil.example:47631")] // a page whose name was made to point here
        [InlineData("Host", "localhost:47631")]
        [InlineData("Origin", "http://evil.example")]
        [InlineData("Origin", "null")]
        [InlineData("Referer", "http://192.168.1.2/")]
        [InlineData("Sec-Fetch-Site", "cross-site")]
        [InlineData("Host", null)]
        public async Task AWebPageIsNotAnswered(string header, string? value)
        {
            var api = Api(new FakePc(), State());
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Host"] = "192.168.1.2:47631", ["Content-Type"] = "application/json" };
            var asks = new HttpRequestData("POST", "/v1/pair/start", headers, JsonSerializer.SerializeToUtf8Bytes(Asks(Ally), Json), Home);
            if (value == null) headers.Remove(header);
            else headers[header] = value;
            Assert.Equal(403, (await api.HandleAsync(asks)).Status);

            headers.Remove(header);
            headers["Host"] = "192.168.1.2";
            headers["Content-Type"] = "text/plain"; // what a page can send without asking first
            Assert.Equal(415, (await api.HandleAsync(asks)).Status);
            headers["Content-Type"] = "application/json; charset=utf-8";
            Assert.Equal(200, (await api.HandleAsync(asks)).Status);
        }

        [Theory]
        [InlineData("GET / HTTP/1.1\r\nHost: x\r\nHost: y\r\n\r\n")]
        [InlineData("hello\r\n\r\n")]
        [InlineData("GET http://x/ HTTP/1.1\r\n\r\n")]
        [InlineData("POST / HTTP/1.1\r\nContent-Length: -1\r\n\r\n")]
        [InlineData("POST / HTTP/1.1\r\nContent-Length: 16385\r\n\r\n")]
        [InlineData("POST / HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n")]
        [InlineData("POST / HTTP/1.1\r\nContent-Length: 5\r\n\r\nabc")]
        [InlineData("GET / HTTP/1.1\r\nno colon\r\n\r\n")]
        [InlineData("GET / HTTP/1.1\r\nHost: x\r\n")]
        public async Task TheServerRefusesWhatIsntARequestItTakes(string sent) =>
            Assert.Null(await MiniHttpServer.ReadAsync(new MemoryStream(Encoding.ASCII.GetBytes(sent)), IPAddress.Loopback, CancellationToken.None));

        [Fact]
        public async Task ARequestIsReadAndAHeadWithoutEndIsNot()
        {
            var ok = await MiniHttpServer.ReadAsync(new MemoryStream(Encoding.ASCII.GetBytes("post /v1/launch?x=1 HTTP/1.1\r\nHost: x\r\nContent-Length: 3\r\n\r\nabcdef")), IPAddress.Loopback, CancellationToken.None);
            Assert.Equal(("POST", "/v1/launch?x=1", "abc"), (ok!.Method, ok.PathAndQuery, Encoding.ASCII.GetString(ok.Body)));
            Assert.Null(await MiniHttpServer.ReadAsync(new MemoryStream(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nA: " + new string('a', MiniHttpServer.MaxHeaders))), IPAddress.Loopback, CancellationToken.None));
        }

        [Fact]
        public async Task ConnectionsLeftOpenDontTakeTheServer()
        {
            using var server = new MiniHttpServer(IPAddress.Loopback, 0, _ => Task.FromResult(HttpResponseData.Empty(204)));
            server.Start();
            var idle = new List<TcpClient>();
            try
            {
                for (int i = 0; i < MiniHttpServer.MaxPerAddress; i++)
                {
                    idle.Add(new TcpClient());
                    await idle[^1].ConnectAsync(IPAddress.Loopback, server.Port);
                }
                await Task.Delay(200);
                using var more = new TcpClient();
                await more.ConnectAsync(IPAddress.Loopback, server.Port);
                Assert.Equal(0, await Closed(more)); // hung up on
                foreach (var one in idle) one.Dispose();
                await Task.Delay(200);
                using var http = new HttpClient();
                Assert.Equal(HttpStatusCode.NoContent, (await http.GetAsync($"http://127.0.0.1:{server.Port}/")).StatusCode);
            }
            finally { foreach (var one in idle) one.Dispose(); }
        }

        [Fact]
        public async Task AnAddressThatIsntLocalIsHungUpOnBeforeItIsRead()
        {
            bool asked = false;
            using var server = new MiniHttpServer(IPAddress.Loopback, 0, _ => { asked = true; return Task.FromResult(HttpResponseData.Empty(204)); }, takes: _ => false);
            server.Start();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, server.Port);
            Assert.Equal(0, await Closed(client));
            Assert.False(asked);
        }

        /// <summary>What is read from a connection the other side closed: nothing, or Windows says it was cut.</summary>
        private static async Task<int> Closed(TcpClient client)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { return await client.GetStream().ReadAsync(new byte[1], cts.Token); }
            catch (IOException) { return 0; }
        }

        [Theory]
        [InlineData("127.0.0.1", true)]
        [InlineData("10.1.2.3", true)]
        [InlineData("172.16.0.1", true)]
        [InlineData("172.31.255.1", true)]
        [InlineData("172.15.0.1", false)]
        [InlineData("172.32.0.1", false)]
        [InlineData("192.168.0.5", true)]
        [InlineData("192.169.0.5", false)]
        [InlineData("169.254.3.4", true)]
        [InlineData("100.101.102.103", false)] // other customers of the same provider
        [InlineData("8.8.8.8", false)]
        [InlineData("::1", true)]
        [InlineData("fd00::1", true)]
        [InlineData("fc12::1", true)]
        [InlineData("fe80::1", true)]
        [InlineData("fec0::1", false)]
        [InlineData("2001:4860::8888", false)]
        [InlineData("::ffff:192.168.1.2", true)]
        [InlineData("::ffff:8.8.8.8", false)]
        [InlineData("64:ff9b::c0a8:102", false)]
        [InlineData("::", false)]
        public void LocalAddresses(string address, bool local) => Assert.Equal(local, HostNetwork.IsLocal(IPAddress.Parse(address)));

        [Fact]
        public async Task TheHostAnswersASearchWithWhoItIsAndNoMore()
        {
            using var responder = new DiscoveryResponder(IPAddress.Loopback, 0, new FakePc().Who);
            responder.Start();
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            var to = new IPEndPoint(IPAddress.Loopback, responder.Port);
            await udp.SendAsync(Encoding.ASCII.GetBytes("SCARLETT-HOST? 2"), to);
            await udp.SendAsync(Encoding.ASCII.GetBytes(HostProtocol.Probe), to);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var answer = JsonSerializer.Deserialize<HostAnnouncement>((await udp.ReceiveAsync(cts.Token)).Buffer, Json)!;

            Assert.Equal(("host-1", "Desk", 0, null), (answer.Id, answer.Name, answer.Macs.Count, answer.Engine));
            Assert.Equal(0, udp.Available);
        }

        [Fact]
        public async Task AHandheldForgottenWhileItsMoonlightPairsLosesTheMoonlightToo()
        {
            var state = State();
            state.SetSunshineLogin("scarletthost", "pw", "AB");
            state.Pair(Ally, "Ally", Token, DateTimeOffset.UnixEpoch);
            var pc = new FakePc();
            // Forgotten here, and Sunshine, which has nothing of it yet, has said so; then it takes the PIN.
            pc.WhileEnginePairs = () => { state.Forget(Ally); state.EngineForgot(PairedClient.EngineTag(Ally)); };
            var api = new HostApi(pc, state, new PairingManager(state), new RequestGuard(state));
            var body = JsonSerializer.SerializeToUtf8Bytes(new EnginePairRequest { SealedPin = HostProtocol.SealPin(Token, "0427") }, Json);
            await api.HandleAsync(SignedRequest(Ally, Token, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "POST", "/v1/engine/pair", body));
            Assert.Equal(PairedClient.EngineTag(Ally), Assert.Single(state.EngineForgets));

            // One that stays paired keeps it.
            state.EngineForgot(PairedClient.EngineTag(Ally));
            state.Pair(Ally, "Ally", Token, DateTimeOffset.UnixEpoch);
            pc.WhileEnginePairs = null;
            await api.HandleAsync(SignedRequest(Ally, Token, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "POST", "/v1/engine/pair", body, "nonce-02"));
            Assert.Empty(state.EngineForgets);
        }

        [Fact]
        public async Task AStrangerWhoKeepsAskingDoesntFillTheLog()
        {
            var state = State();
            var log = new List<string>();
            var api = new HostApi(new FakePc(), state, new PairingManager(state), new RequestGuard(state), log.Add);
            var body = JsonSerializer.SerializeToUtf8Bytes(Asks(Ally), Json);
            for (int i = 0; i < 50; i++)
                await api.HandleAsync(new HttpRequestData("POST", "/v1/pair/start", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Host"] = "192.168.1.2:47631", ["Content-Type"] = "application/json" }, body, Home));
            Assert.Equal(PairingManager.StartsPerAddress + 1, log.Count);
        }

        [Fact]
        public async Task ASearchThatGoesWrongDoesntEndTheAnswers()
        {
            int asked = 0;
            var log = new List<string>();
            using var responder = new DiscoveryResponder(IPAddress.Loopback, 0, () => ++asked == 1 ? throw new InvalidOperationException("192.168.1.9") : new FakePc().Who(), log.Add);
            responder.Start();
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            var to = new IPEndPoint(IPAddress.Loopback, responder.Port);
            await udp.SendAsync(Encoding.ASCII.GetBytes(HostProtocol.Probe), to);
            await udp.SendAsync(Encoding.ASCII.GetBytes(HostProtocol.Probe), to);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.Equal("host-1", JsonSerializer.Deserialize<HostAnnouncement>((await udp.ReceiveAsync(cts.Token)).Buffer, Json)!.Id);
            Assert.Equal(new[] { "search: InvalidOperationException" }, log);
        }

        [Theory]
        [InlineData("0.1.2", "0.1.0", true)]
        [InlineData("0.1.2+25c36b6", "0.1.1+4ad28b3", true)]
        [InlineData("0.2", "0.1.9", true)]
        [InlineData("0.1.2+a", "0.1.2+b", false)]
        [InlineData("0.1.1", "0.1.2", false)]
        [InlineData("0.1.2", null, false)]
        [InlineData("0.1.2", "", false)]
        public void ANewerScarlettHostTakesTheOlderOnesPlace(string mine, string? running, bool newer) => Assert.Equal(newer, Takeover.IsNewer(mine, running));

        // ── The library ─────────────────────────────────────────────────

        [Fact]
        public void ScarlettsLibraryGivesItsGamesWithTheirKeys()
        {
            const string json = """
                [{"Key":"steam:1030300","Source":"Steam","Name":"Silksong"},
                 {"Key":"xbox:Forza","Source":"Xbox","Name":"FH5 (renamed)","StoreName":"Forza Horizon 5","StoreId":"9nkx70bbcdrn"},
                 {"Key":"manual:discord","Source":"Manual","Name":"Discord","IsApp":true},
                 {"Key":"emu:zelda","Source":"Emulated","Name":"Zelda"}]
                """;
            var games = HostLibrary.FromScarlett(json);

            Assert.Equal(new[] { "steam:1030300", "xbox:Forza" }, games.Select(g => g.Key));
            Assert.Equal("Forza Horizon 5", games[1].Name);
            Assert.Equal(new[] { "9NKX70BBCDRN" }, games[1].StoreIds);
            Assert.Empty(HostLibrary.FromScarlett("{}"));
        }

        [Fact]
        public void SteamsInstalledGamesAreReadFromEveryLibraryFolder()
        {
            var files = new Dictionary<string, string>
            {
                [Path.Combine("C:/Steam", "steamapps", "libraryfolders.vdf")] = """
                    "libraryfolders"
                    {
                        "0" { "path" "C:\\Steam" }
                        "1" { "path" "D:\\Games" "apps" { "1245620" "1" } }
                    }
                    """,
                ["m1"] = "\"AppState\" { \"appid\" \"1030300\" \"name\" \"Hollow Knight: Silksong\" \"StateFlags\" \"4\" }",
                ["m2"] = "\"AppState\" { \"appid\" \"228980\" \"name\" \"Steamworks Common Redistributables\" \"StateFlags\" \"4\" }",
                ["m3"] = "\"AppState\" { \"appid\" \"1245620\" \"name\" \"ELDEN RING\" \"StateFlags\" \"6\" }",
                ["m4"] = "\"AppState\" { \"appid\" \"570\" \"name\" \"Dota 2\" \"StateFlags\" \"1026\" }",
            };
            var manifests = new Dictionary<string, string[]>
            {
                [Path.Combine("C:/Steam", "steamapps")] = new[] { "m1", "m2" },
                [Path.Combine(@"D:\Games", "steamapps")] = new[] { "m3", "m4" },
            };

            var games = HostLibrary.FromSteam("C:/Steam", p => files.TryGetValue(p, out var t) ? t : null,
                f => manifests.TryGetValue(f, out var m) ? m : Array.Empty<string>());

            Assert.Equal(new[] { "ELDEN RING", "Hollow Knight: Silksong" }, games.Select(g => g.Name)); // Dota 2 is still downloading
            Assert.Equal("steam:1245620", games[0].Key);
        }

        [Fact]
        public void AGameStartsThroughScarlettWhenItIsInstalled()
        {
            var games = new[] { new HostGame { Key = "steam:1030300", Name = "Silksong" }, new HostGame { Key = "epic:Fortnite", Name = "Fortnite" } };

            Assert.Equal(new LaunchCommand("scarlett://play/steam%3A1030300", true), LaunchPlan.For("steam:1030300", games, throughScarlett: true));
            Assert.Equal(new LaunchCommand("steam://rungameid/1030300", false), LaunchPlan.For("steam:1030300", games, throughScarlett: false));
            Assert.Null(LaunchPlan.For("epic:Fortnite", games, throughScarlett: false));
            Assert.Null(LaunchPlan.For("steam:1", games, throughScarlett: true));
        }

        [Theory]
        [InlineData("steam:12/../../x")]
        [InlineData("steam:1030300 -applaunch 5")]
        [InlineData("steam:")]
        [InlineData("steam:12345678901234567890")]
        [InlineData("file:///C:/Windows/System32/calc.exe")]
        public void AKeyThatIsntASteamNumberIsNotGivenToSteam(string key) =>
            Assert.Null(LaunchPlan.For(key, new[] { new HostGame { Key = key, Name = "x" } }, throughScarlett: false));

        [Theory]
        [InlineData("""{"UpdateChannel":"experimental","Streaming":{"PlaysLinks":true}}""", true)]
        [InlineData("""{"UpdateChannel":null,"Streaming":{"PlaysLinks":true}}""", false)]
        [InlineData("""{"UpdateChannel":"experimental","Streaming":{}}""", false)]
        [InlineData("""{"UpdateChannel":"experimental"}""", false)]
        [InlineData("[]", false)]
        [InlineData("{", false)]
        public void OnlyAScarlettThatPlaysLinksIsSentOne(string settings, bool plays) => Assert.Equal(plays, HostLibrary.PlaysLinks(settings));
    }
}
