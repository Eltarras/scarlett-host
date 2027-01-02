using Scarlett.Services.Streaming;
using ScarlettHost;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace ScarlettHost.Tests
{
    public sealed class DisplayTests : IDisposable
    {
        private static readonly PairedClient Ally = new() { Id = new('a', 32), Name = "Ally" }, Go = new() { Id = new('b', 32), Name = "Go" };
        private static readonly DisplayMode Full = new(1920, 1200, 120);
        private static readonly MonitorPlace Desk = new("desk", 0, 0, 2560, 1440, 144, true), Side = new("side", -1920, 120, 1920, 1080, 60, false);
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "scarlett-host-display-" + Guid.NewGuid().ToString("N"));
        private readonly List<string> _log = new();
        private readonly Pc _pc = new();
        private long _now = 1_000_000;

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }

        private HostState State() => HostState.Load(Path.Combine(_dir, "host.json"), t => t, t => t);

        private HandheldDisplay Display(HostState state) => new(_pc, state, _log.Add, () => _now, TimeSpan.Zero);

        private sealed class Made(Pc pc) : IMadeDisplay
        {
            private readonly TaskCompletionSource _gone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int Words;
            public void StillThere() => Words++;
            public void TakeAway() => End();
            /// <summary>As when the helper crashes: the display goes, and nobody here asked for it.</summary>
            public void End()
            {
                pc.There = null;
                _gone.TrySetResult();
            }
            public Task Gone => _gone.Task;
        }

        private sealed class Pc : IDisplayPc
        {
            public DisplaySetUp How = DisplaySetUp.Ready;
            public List<MonitorPlace> Own = new() { Desk, Side };
            public Made? There, Last;
            public bool Comes = true, TakesMain = true, Locked;
            public Exception? Fails;
            public TaskCompletionSource? Coming;
            public int Arranged, MadeCount;
            public Task<DisplaySetUp> SetUpAsync() => Task.FromResult(How);
            public IReadOnlyList<MonitorPlace> Monitors() => Own.ToArray();
            public async Task<IMadeDisplay?> MakeAsync(DisplayMode mode)
            {
                MadeCount++;
                if (Fails != null) throw Fails;
                if (Coming != null) await Coming.Task;
                return Comes ? Last = There = new Made(this) : null;
            }
            public bool MakeMain(DisplayMode mode, IReadOnlyList<MonitorPlace> others)
            {
                Own = others.ToList();
                return TakesMain;
            }
            public bool Arrange(IReadOnlyList<MonitorPlace> places)
            {
                Arranged++;
                if (!Locked) Own = places.ToList();
                return !Locked;
            }
        }

        private static async Task Until(Func<bool> so)
        {
            for (int i = 0; i < 200 && !so(); i++) await Task.Delay(10);
            Assert.True(so());
        }

        private void AsBefore(HostState state)
        {
            Assert.Null(_pc.There);
            Assert.Equal(new[] { Desk, Side }, _pc.Own);
            Assert.Null(state.Config.MonitorsBefore);
        }

        // ── What a handheld may ask for ─────────────────────────────────

        [Theory]
        [InlineData(1920, 1080, 120, true)]
        [InlineData(1280, 800, 60, true)]
        [InlineData(2880, 1800, 120, true)]
        [InlineData(0, 0, 0, false)]
        [InlineData(-1920, 1080, 60, false)]
        [InlineData(1921, 1080, 60, false)]
        [InlineData(1920, 1080, 0, false)]
        [InlineData(1920, 1080, 1000, false)]
        [InlineData(100000, 1080, 60, false)]
        public void OnlyAScreenAHandheldCanHaveIsMade(int width, int height, int rate, bool sensible)
        {
            var mode = new DisplayMode(width, height, rate);
            Assert.Equal(sensible, mode.Sensible);
            Assert.Equal(sensible ? mode : null, DisplayMode.Parse(mode.Arguments));
        }

        [Theory]
        [InlineData("1920", "1080")]
        [InlineData("1920", "1080", "120", "more")]
        [InlineData("1920", "1080", "120 & calc")]
        [InlineData("1920", "1080", " 120")]
        [InlineData("+1920", "1080", "120")]
        [InlineData("1920", "1080", "$(Arg2)")]
        [InlineData("1920", "1080", "")]
        public void TheHelperTakesThreeNumbersAndNothingElse(params string[] args) => Assert.Null(DisplayMode.Parse(args));

        // ── Where the monitors go ───────────────────────────────────────

        [Fact]
        public void TheOtherMonitorsMoveBesideItAsTheyWereToEachOther()
        {
            var beside = DisplayLayout.Beside([Desk, Side], Full);
            Assert.Equal(new[] { Desk with { X = 1920 + 1920, Y = -120, Main = false }, Side with { X = 1920, Y = 0 } }, beside);
            Assert.Empty(DisplayLayout.Beside([], Full)); // none: a PC without a monitor
        }

        [Fact]
        public void TheyArePutBackOnlyWhenTheSameOnesAreThereAndStandOtherwise()
        {
            var moved = DisplayLayout.Beside([Desk, Side], Full);
            Assert.Equal(new[] { Desk, Side }, DisplayLayout.PutBack([Desk, Side], moved));
            Assert.Null(DisplayLayout.PutBack([Desk, Side], [Side, Desk])); // Windows did it
            Assert.Null(DisplayLayout.PutBack([Desk, Side], [Desk with { X = 1920 }])); // one was unplugged meanwhile
            Assert.Null(DisplayLayout.PutBack([], [Desk]));
        }

        // ── A stream ────────────────────────────────────────────────────

        [Fact]
        public async Task ItComesBeforeTheGameAndGoesWithTheStream()
        {
            var state = State();
            var display = Display(state);
            Assert.Equal(StreamedDisplay.Own, await display.BeginAsync(Ally, Full));
            Assert.Equal("Ally", display.For!.Name);
            Assert.Equal(new[] { Desk, Side }, State().Config.MonitorsBefore!); // on the disk, for after a crash
            Assert.False(_pc.Own[0].Main);
            Assert.True(display.Heard(Ally.Id));
            Assert.False(display.Heard(Go.Id));

            await display.OverAsync(Go.Id); // not its own
            Assert.NotNull(display.For);
            await display.OverAsync(Ally.Id);
            Assert.Null(display.For);
            AsBefore(state);
            Assert.False(display.Heard(Ally.Id));
        }

        [Fact]
        public async Task AHandheldThatIsSilentForAMinuteLosesIt()
        {
            var state = State();
            var display = Display(state);
            await display.BeginAsync(Ally, Full);
            _now += 59_000;
            await display.TickAsync();
            Assert.NotNull(display.For);
            Assert.True(display.Heard(Ally.Id));
            _now += 59_000;
            await display.TickAsync();
            Assert.NotNull(display.For);
            _now += 1_000;
            await display.TickAsync();
            Assert.Null(display.For);
            AsBefore(state);
        }

        [Fact]
        public async Task TheSameHandheldKeepsItForItsNextGameAndGetsAnotherForAnotherSize()
        {
            var display = Display(State());
            await display.BeginAsync(Ally, Full);
            Assert.Equal(StreamedDisplay.Own, await display.BeginAsync(Ally, Full));
            Assert.Equal(1, _pc.MadeCount);
            Assert.Equal(StreamedDisplay.Own, await display.BeginAsync(Ally, new DisplayMode(1280, 800, 60)));
            Assert.Equal(2, _pc.MadeCount);
            Assert.True(display.HeldByAnother(Go.Id));
            Assert.False(display.HeldByAnother(Ally.Id));
        }

        [Fact]
        public async Task SomebodyAtThePcGetsTheirScreensBack()
        {
            var state = State();
            var display = Display(state);
            int changed = 0;
            display.Changed += () => changed++;
            await display.BeginAsync(Ally, Full);
            await display.BringBackAsync("asked");
            Assert.Equal(2, changed);
            AsBefore(state);
            Assert.False(display.Heard(Ally.Id)); // and the handheld is told
        }

        [Fact]
        public async Task AHelperThatCrashesTakesTheDisplayWithItAndTheMonitorsComeBack()
        {
            var state = State();
            var display = Display(state);
            await display.BeginAsync(Ally, Full);
            _pc.Last!.End();
            await Until(() => display.For == null && state.Config.MonitorsBefore == null);
            AsBefore(state);
        }

        // ── Over the network ────────────────────────────────────────────

        private static readonly string TokenA = Convert.ToBase64String(new byte[32]), TokenB = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

        private sealed class Games(Func<bool> starts, Action started) : IHostPc
        {
            public HostAnnouncement Who() => new();
            public HostAnnouncement Announce() => new();
            public IReadOnlyList<HostGame> Games_ => [new HostGame { Key = "steam:1", Name = "One" }];
            IReadOnlyList<HostGame> IHostPc.Games() => Games_;
            public Task<bool> LaunchAsync(string key)
            {
                started();
                return Task.FromResult(starts());
            }
            public Task<bool?> PairEngineAsync(IPAddress from, string pin, PairedClient client) => Task.FromResult<bool?>(null);
        }

        [Fact]
        public async Task OldAndNewHandheldsAreAnsweredAsTheyExpect()
        {
            var state = State();
            state.Pair(Ally.Id, "Ally", TokenA, DateTimeOffset.UnixEpoch);
            state.Pair(Go.Id, "Go", TokenB, DateTimeOffset.UnixEpoch);
            var display = Display(state);
            bool starts = true, there = false;
            int games = 0;
            var api = new HostApi(new Games(() => starts, () => { games++; there = _pc.There != null; }), state, new PairingManager(state), new RequestGuard(state), _log.Add, display);
            var sized = new LaunchRequest { Key = "steam:1", Width = 1920, Height = 1200, Rate = 120 };

            async Task<(int, string)> Ask(PairedClient who, string path, object body)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var nonce = HostProtocol.NewNonce();
                var answer = await api.HandleAsync(new HttpRequestData("POST", path, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Host"] = "192.168.1.2:47631", ["Content-Type"] = "application/json", [HostProtocol.ClientHeader] = who.Id, [HostProtocol.TimeHeader] = now.ToString(), [HostProtocol.NonceHeader] = nonce,
                    [HostProtocol.SignatureHeader] = HostProtocol.SignRequest(who == Ally ? TokenA : TokenB, "POST", path, now, nonce, bytes),
                }, bytes, IPAddress.Parse("192.168.1.40")));
                return (answer.Status, Encoding.UTF8.GetString(answer.Body));
            }

            // A Scarlett from before this: answered as always, and no display is made for it.
            Assert.Equal((204, ""), await Ask(Ally, "/v1/launch", new { key = "steam:1" }));
            Assert.Equal(0, _pc.MadeCount);
            Assert.Equal(410, (await Ask(Ally, "/v1/stream", new StreamWord())).Item1);

            Assert.Equal((200, "{\"display\":\"own\"}"), await Ask(Ally, "/v1/launch", sized));
            Assert.True(there); // before the game
            Assert.Equal(204, (await Ask(Ally, "/v1/stream", new StreamWord())).Item1);

            // The next game of the same handheld takes the display over; then the end of the stream before arrives.
            string one = HostProtocol.NewId(), two = HostProtocol.NewId();
            LaunchRequest Named(string stream) => new() { Key = "steam:1", Width = 1920, Height = 1200, Rate = 120, Stream = stream };
            await Ask(Ally, "/v1/launch", Named(one));
            await Ask(Ally, "/v1/launch", Named(two));
            Assert.Equal(1, _pc.MadeCount);
            Assert.Equal(204, (await Ask(Ally, "/v1/stream", new StreamWord { Over = true, Stream = one })).Item1);
            Assert.NotNull(display.For);
            Assert.Equal(410, (await Ask(Ally, "/v1/stream", new StreamWord { Stream = one })).Item1); // and nobody goes on for it
            Assert.Equal(204, (await Ask(Ally, "/v1/stream", new StreamWord { Stream = two })).Item1);
            await Ask(Ally, "/v1/launch", sized);

            // Another one meanwhile: refused, and its game isn't started.
            games = 0;
            Assert.Equal(409, (await Ask(Go, "/v1/launch", sized)).Item1);
            Assert.Equal(409, (await Ask(Go, "/v1/launch", new { key = "steam:1" })).Item1);
            Assert.Equal(410, (await Ask(Go, "/v1/stream", new StreamWord())).Item1);
            Assert.Equal(204, (await Ask(Go, "/v1/stream", new StreamWord { Over = true })).Item1); // ends nobody else's
            Assert.Equal(0, games);
            Assert.NotNull(display.For);

            Assert.Equal(204, (await Ask(Ally, "/v1/stream", new StreamWord { Over = true })).Item1);
            Assert.Null(display.For);

            // A game that doesn't start takes its display with it.
            starts = false;
            Assert.Equal(503, (await Ask(Go, "/v1/launch", sized)).Item1);
            AsBefore(state);

            // None to be had: the game starts all the same.
            (starts, _pc.How) = (true, DisplaySetUp.NotInstalled);
            Assert.Equal((200, "{\"display\":\"missing\"}"), await Ask(Go, "/v1/launch", sized));
            Assert.Equal(410, (await Ask(Go, "/v1/stream", new StreamWord())).Item1);

            // Forgotten while it streams.
            _pc.How = DisplaySetUp.Ready;
            await Ask(Ally, "/v1/launch", sized);
            await Ask(Ally, "/v1/unpair", new { });
            AsBefore(state);
        }

        // ── When it can't be had ────────────────────────────────────────

        [Theory]
        [InlineData(DisplaySetUp.NotInstalled, StreamedDisplay.Missing)]
        [InlineData(DisplaySetUp.Taken, StreamedDisplay.Failed)]
        [InlineData(DisplaySetUp.AnotherChosen, StreamedDisplay.Failed)]
        public async Task WithoutItTheNormalScreenIsStreamedAndNothingMoves(DisplaySetUp how, string said)
        {
            _pc.How = how;
            var state = State();
            Assert.Equal(said, await Display(state).BeginAsync(Ally, Full));
            Assert.Equal((0, 0), (_pc.MadeCount, _pc.Arranged));
            AsBefore(state);
        }

        [Fact]
        public async Task TurnedOffItIsntMade()
        {
            var state = State();
            state.Config.OwnDisplay = false;
            Assert.Equal(StreamedDisplay.Off, await Display(state).BeginAsync(Ally, Full));
            Assert.Equal(0, _pc.MadeCount);
        }

        [Fact]
        public async Task ASizeNobodyHasIsntMade()
        {
            Assert.Equal(StreamedDisplay.Failed, await Display(State()).BeginAsync(Ally, new DisplayMode(99999, 1, 60)));
            Assert.Equal(0, _pc.MadeCount);
        }

        [Fact]
        public async Task WhateverGoesWrongLeavesTheMonitorsAsTheyWere()
        {
            foreach (var wrong in new Action[] { () => _pc.Comes = false, () => (_pc.Comes, _pc.TakesMain) = (true, false), () => (_pc.TakesMain, _pc.Fails) = (true, new InvalidOperationException()) })
            {
                wrong();
                var state = State();
                var display = Display(state);
                Assert.Equal(StreamedDisplay.Failed, await display.BeginAsync(Ally, Full));
                Assert.True(display.LastFailed);
                Assert.Null(display.For);
                AsBefore(state);
            }
            _pc.Fails = null;
            var again = Display(State());
            Assert.Equal(StreamedDisplay.Own, await again.BeginAsync(Ally, Full));
            Assert.False(again.LastFailed);
        }

        // ── After a crash or a restart ──────────────────────────────────

        [Fact]
        public async Task TheNextStartPutsBackWhatACrashLeft()
        {
            await Display(State()).BeginAsync(Ally, Full);
            _pc.There = null; // Scarlett Host was killed: the helper ends, and nobody puts the monitors back

            var state = State();
            await Display(state).TidyAsync();
            AsBefore(state);
            Assert.Equal(1, _pc.Arranged);
            await Display(State()).TidyAsync();
            Assert.Equal(1, _pc.Arranged);
        }

        [Fact]
        public async Task ALockedPcGetsItsMonitorsBackOnceWindowsLetsThem()
        {
            var state = State();
            var display = Display(state);
            await display.BeginAsync(Ally, Full);
            _pc.Locked = true;
            await display.OverAsync(Ally.Id);
            Assert.True(display.Waits);
            await display.TickAsync();
            Assert.True(display.Waits);
            Assert.Equal(new[] { Desk, Side }, State().Config.MonitorsBefore!); // still on the disk
            Assert.Single(_log, l => l.Contains("tried again"));

            // Another stream before that: how they stood first is what counts.
            await display.BeginAsync(Ally, Full);
            Assert.False(display.Waits);
            await display.OverAsync(Ally.Id);
            _pc.Locked = false;
            await display.TickAsync();
            Assert.False(display.Waits);
            AsBefore(state);
        }

        [Fact]
        public async Task ScreensWantedBackWhileTheDisplayIsMadeComeBackToo()
        {
            var state = State();
            var display = Display(state);
            _pc.Coming = new();
            var made = display.BeginAsync(Ally, Full);
            var back = display.BringBackAsync("Scarlett Host ends");
            Assert.False(back.IsCompleted);
            _pc.Coming.SetResult();
            await made;
            await back;
            Assert.Null(display.For);
            AsBefore(state);
        }

        [Fact]
        public async Task ANoteFromLongAgoIsForgotten()
        {
            await Display(State()).BeginAsync(Ally, Full);
            var state = State();
            state.Config.MonitorsNotedAt -= TimeSpan.FromDays(1);
            await Display(state).TidyAsync();
            Assert.Equal(0, _pc.Arranged);
            Assert.Null(state.Config.MonitorsBefore);
        }

        // ── Its line in the window ──────────────────────────────────────

        private static readonly HostFacts Done = new() { SunshineInstalled = true, SunshineSignedIn = true, SunshineRuns = true, Allowed = true, ControllerReady = true, Display = DisplaySetUp.Ready, DisplayOn = true };

        private static HostCheck Line(HostFacts facts) => HostChecks.For(facts).Single(c => c.Title == "Display");

        [Fact]
        public void TheWindowSaysHowItStandsWithAtMostOneButton()
        {
            Assert.Equal((CheckState.Good, HostAction.NoOwnDisplay), (Line(Done).State, Line(Done).Action));
            Assert.Equal((CheckState.Optional, HostAction.OwnDisplay), (Line(Done with { DisplayOn = false }).State, Line(Done with { DisplayOn = false }).Action));
            var streams = Line(Done with { DisplayFor = "Ally" });
            Assert.Equal((CheckState.Good, HostAction.BringScreensBack), (streams.State, streams.Action));
            Assert.StartsWith("Ally streams", streams.Detail);
            Assert.Equal(CheckState.Problem, Line(Done with { DisplayLastFailed = true }).State);
            Assert.Null(Line(Done with { Display = DisplaySetUp.Taken }).Button);
            Assert.Contains("Another program", Line(Done with { Display = DisplaySetUp.Taken }).Detail);
            Assert.Null(Line(Done with { Display = DisplaySetUp.AnotherChosen }).Button);
            Assert.Equal((CheckState.Problem, "Declined.", "Try again"), Line(Done with { Display = DisplaySetUp.NotInstalled, DisplayProblem = "Declined." }) is var l ? (l.State, l.Detail, l.Button!) : default);
            Assert.DoesNotContain(HostChecks.For(Done with { Display = null }), c => c.Title == "Display");
        }

        [Fact]
        public void APcWithoutItIsReadyAllTheSame()
        {
            var without = Done with { Display = DisplaySetUp.NotInstalled, Handhelds = 1 };
            Assert.Equal((CheckState.Optional, HostAction.InstallDisplay, "Install"), (Line(without).State, Line(without).Action, Line(without).Button));
            Assert.Equal("Ready to stream.", HostChecks.Headline(without));
            // With Sunshine it comes along, and that is said before.
            var fresh = new HostFacts { Display = DisplaySetUp.NotInstalled };
            Assert.Null(Line(fresh).Button);
            Assert.Contains("Virtual Display Driver", HostChecks.For(fresh)[0].Detail);
            Assert.DoesNotContain("Virtual Display Driver", HostChecks.For(fresh with { Display = DisplaySetUp.Ready })[0].Detail);
        }

        // ── The administrator's scripts ─────────────────────────────────

        private const string Player = "S-1-5-21-1-2-3-1001";
        private static ElevatedScripts.DisplayParts Parts(string player = Player, string? hash = null) =>
            new(@"C:\Users\O'Neil\d.zip", hash ?? DisplayDriver.Sha256(false), @"C:\Users\O'Neil\h.exe", new string('a', 64), player);

        [Fact]
        public void TheDriverIsCheckedBeforeItIsInstalledAndTheTaskIsThePlayersToStartOnly()
        {
            var script = ElevatedScripts.InstallDisplay(Parts());
            int copied = script.IndexOf("O''Neil\\d.zip", StringComparison.Ordinal), hashed = script.IndexOf(DisplayDriver.Sha256(false).ToUpperInvariant(), StringComparison.Ordinal),
                signed = script.IndexOf("-ne '" + DisplayDriver.Signer, StringComparison.Ordinal), installed = script.IndexOf("/add-driver", StringComparison.Ordinal);
            Assert.True(copied > 0 && copied < hashed && hashed < signed && signed < installed);
            Assert.Equal(2, script.Split("O''Neil").Length - 1); // the player's files are only ever copied from
            Assert.Contains($"$may = @('{Player}')", script);
            Assert.Contains("'(A;;GRGX;;;'", script);
            Assert.Contains("O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)", script);
            Assert.Contains("$store.Remove(", script); // the signer isn't left trusted
            Assert.Contains($"output_name = {DisplayDriver.SunshineId}", script);
            var all = ElevatedScripts.InstallSunshine("s.msi", SunshineRelease.Sha256(false), "user", "pw", "driver.exe", Parts());
            Assert.Contains("/add-driver", all);
            Assert.True(all.Length < 16000, $"{all.Length}");
            var remove = ElevatedScripts.Remove(@"C:\x.exe");
            Assert.True(remove.Length < 9000, $"{remove.Length}");
            Assert.DoesNotContain("Get-WindowsDriver", remove); // it runs what it puts where the player's programs can write
        }

        [Fact]
        public void NothingButAnAccountAndHashesGetsIntoThatScript()
        {
            foreach (var account in new[] { "", "husse", "S-1-5-21)(A;;FA;;;WD", "S-1-'; calc; '" }) Assert.Throws<ArgumentException>(() => ElevatedScripts.InstallDisplay(Parts(account)));
            Assert.Throws<ArgumentException>(() => ElevatedScripts.InstallDisplay(Parts(hash: "x")));
        }
    }
}
