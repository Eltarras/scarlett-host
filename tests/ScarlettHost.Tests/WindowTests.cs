using ScarlettHost;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ScarlettHost.Tests
{
    public sealed class WindowTests
    {
        private static readonly HostFacts New = new() { Allowed = false };
        private static readonly HostFacts Done = new() { SunshineInstalled = true, SunshineSignedIn = true, SunshineRuns = true, Allowed = true, ControllerReady = true };

        private static HostCheck Line(HostFacts facts, string title) => HostChecks.For(facts).Single(c => c.Title == title);

        [Fact]
        public void ANewPcIsToldEachStepWithItsButton()
        {
            Assert.Equal(new[] { HostAction.SetUpStreaming, HostAction.AllowOnNetwork, HostAction.None, HostAction.StartWithWindows }, HostChecks.For(New).Select(c => c.Action));
            Assert.All(HostChecks.For(New), c => Assert.Equal(c.Action == HostAction.None, c.Button == null));
            Assert.Equal("Not ready yet: 2 steps left.", HostChecks.Headline(New)); // the driver comes with Sunshine, and starting with Windows is up to the player
        }

        [Fact]
        public void APcWithEverythingSaysSoAndThenAsksForAHandheld()
        {
            Assert.All(HostChecks.For(Done).Take(3), c => Assert.Equal((CheckState.Good, (string?)null), (c.State, c.Button)));
            Assert.Equal("Ready. Pair a handheld to start playing.", HostChecks.Headline(Done));
            Assert.Equal("Ready to stream.", HostChecks.Headline(Done with { Handhelds = 1 }));
            Assert.Equal("Almost ready: one step left.", HostChecks.Headline(Done with { ControllerReady = false }));
        }

        [Fact]
        public void TheControllerDriverIsNamedBeforeItIsInstalledWithSunshine()
        {
            Assert.Contains("ViGEmBus", Line(New, "Streaming").Detail);
            Assert.Contains("along with Sunshine", Line(New, "Controller").Detail);
            // One that is here isn't installed again.
            Assert.DoesNotContain("ViGEmBus", Line(New with { ControllerReady = true }, "Streaming").Detail);
            Assert.DoesNotContain("ViGEmBus", Line(New with { ControllerWaits = true }, "Streaming").Detail);
        }

        [Fact]
        public void ASunshineWithoutTheDriverGetsItFromTheControllersOwnLine()
        {
            var without = Done with { ControllerReady = false };
            var line = Line(without, "Controller");
            Assert.Equal((CheckState.ToDo, HostAction.InstallController, "Install"), (line.State, line.Action, line.Button));
            line = Line(without with { ControllerProblem = "It was declined." }, "Controller");
            Assert.Equal((CheckState.Problem, "It was declined.", HostAction.InstallController, "Try again"), (line.State, line.Detail, line.Action, line.Button));
            Assert.True((without with { ControllerProblem = "x" }).StreamingReady); // Sunshine is set up all the same
            Assert.Equal((CheckState.Busy, (string?)null), (Line(without with { ControllerBusy = "Installing…" }, "Controller").State, Line(without with { ControllerBusy = "Installing…" }, "Controller").Button));
            line = Line(without with { ControllerWaits = true }, "Controller");
            Assert.Equal((CheckState.ToDo, HostAction.None), (line.State, line.Action));
            Assert.Contains("Restart this PC", line.Detail);
        }

        [Fact]
        public void WhatWentWrongIsSaidWhereItsButtonIs()
        {
            var declined = Line(New with { StreamingProblem = "It was declined." }, "Streaming");
            Assert.Equal((CheckState.Problem, "It was declined.", HostAction.SetUpStreaming, "Try again"), (declined.State, declined.Detail, declined.Action, declined.Button));
            var firewall = Line(New with { NetworkProblem = "It was declined." }, "Network");
            Assert.Equal((CheckState.Problem, HostAction.AllowOnNetwork), (firewall.State, firewall.Action));
            Assert.Equal("Something needs a look.", HostChecks.Headline(New with { NetworkProblem = "x" }));

            var port = Done with { ListenProblem = "Another program uses port 47631." };
            Assert.Equal((CheckState.Problem, "Another program uses port 47631."), (Line(port, "Network").State, Line(port, "Network").Detail));
            Assert.Equal("Handhelds can't reach this PC.", HostChecks.Headline(port));
        }

        [Fact]
        public void SunshineIsFollowedFromItsInstallationToItsFirstAnswer()
        {
            var busy = Line(New with { StreamingBusy = "Downloading Sunshine… 40 %" }, "Streaming");
            Assert.Equal((CheckState.Busy, "Downloading Sunshine… 40 %", (string?)null), (busy.State, busy.Detail, busy.Button)); // not started twice
            Assert.Equal("Sign in…", Line(New with { SunshineInstalled = true, SunshineRuns = true }, "Streaming").Button);
            Assert.Equal(CheckState.Busy, Line(Done with { SunshineRuns = false, SunshineStarting = true }, "Streaming").State);
            Assert.Equal(HostAction.StartStreaming, Line(Done with { SunshineRuns = false }, "Streaming").Action);
            Assert.False((Done with { SunshineRuns = false, SunshineStarting = true }).StreamingReady);
        }

        [Fact]
        public void TheLogSaysHowThePcStandsInOneLine()
        {
            Assert.Equal("Sunshine isn't installed; firewall keeps handhelds out; private network; no controller driver; no display part; 0 paired", New.ForTheLog());
            Assert.Equal("Sunshine answers; firewall lets handhelds in; public network; controller driver; no display part; 2 paired", (Done with { PublicNetwork = true, Handhelds = 2 }).ForTheLog());
        }

        [Fact]
        public void APublicNetworkIsNamedOnceTheFirewallAllowsIt()
        {
            Assert.Equal(HostAction.AllowOnNetwork, Line(New with { PublicNetwork = true }, "Network").Action);
            Assert.Equal(HostAction.NetworkSettings, Line(Done with { PublicNetwork = true }, "Network").Action);
            Assert.Equal(CheckState.Optional, Line(Done with { Allowed = null }, "Network").State);
        }

        private const string Program = @"C:\Games\ScarlettHost-x64.exe";
        private static FirewallRule Rule(int protocol, string? ports, bool allows = true, int profiles = FirewallRule.Private, string? program = null, bool enabled = true, bool inbound = true, string name = "Scarlett Host") =>
            new(name, program, allows, enabled, inbound, protocol, ports, profiles);
        private static bool In(params FirewallRule[] rules) => FirewallRule.LetsHandheldsIn(rules, Program, 47631, 47630);

        [Fact]
        public void TheFirewallHasToLetInBothPortsOnPrivateNetworks()
        {
            FirewallRule api = Rule(FirewallRule.Tcp, "47631"), search = Rule(FirewallRule.Udp, "47630");
            Assert.True(In(api, search));
            Assert.False(In(api));
            Assert.False(In(search));
            Assert.False(In());
            Assert.False(In(api, search with { Enabled = false }));
            Assert.False(In(api, search with { Inbound = false }));
            Assert.False(In(api, search with { Profiles = 4 })); // public networks only
            Assert.False(In(api with { Ports = "47632" }, search)); // from when it had another port
            Assert.False(In(api with { Name = "Another program", Program = @"C:\Other.exe" }, search));
        }

        [Fact]
        public void AnAnswerToWindowsOwnQuestionIsReplaced()
        {
            FirewallRule tcp = Rule(FirewallRule.Tcp, "*", program: Program.ToLowerInvariant(), name: "scarletthost-x64.exe"), udp = tcp with { Protocol = FirewallRule.Udp };
            FirewallRule api = Rule(FirewallRule.Tcp, "47631"), search = Rule(FirewallRule.Udp, "47630");
            Assert.False(In(tcp, udp)); // lets in every address
            Assert.False(In(api, search, tcp with { Profiles = 4 })); // and public networks
            // Closing the question leaves rules that block, and those win.
            Assert.False(In(api, search, tcp with { Allows = false }));
            Assert.True(In(api, search, tcp with { Program = @"C:\Other.exe" }));
        }

        [Fact]
        public void ASunshineThatStoppedTakingTheLoginIsntGood()
        {
            var line = Line(Done with { SunshineRefuses = true }, "Streaming");
            Assert.Equal((CheckState.Problem, HostAction.SetUpStreaming), (line.State, line.Action));
            Assert.False((Done with { SunshineRefuses = true }).StreamingReady);
            line = Line(Done with { SunshineSignedIn = false, SunshineUnfinished = true }, "Streaming");
            Assert.Equal((CheckState.ToDo, "Finish"), (line.State, line.Button));
        }

        [Theory]
        [InlineData(null, true)]
        [InlineData("80,47000-48000", true)]
        [InlineData("80, 47631", true)]
        [InlineData("80,443", false)]
        [InlineData("RPC", false)]
        public void PortsAreReadAsWindowsWritesThem(string? ports, bool covers) => Assert.Equal(covers, In(Rule(FirewallRule.Tcp, ports), Rule(FirewallRule.Udp, "*")));

        // ── The download ────────────────────────────────────────────────

        private sealed class Web(Func<HttpContent> content, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(status) { Content = content() });
        }

        private sealed class Stuck : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return 0; }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private static async Task<byte[]> Get(HttpMessageHandler web, long most, Action<int>? percent = null)
        {
            using var http = new HttpClient(web);
            return await Download.ReadAsync(http, "https://example.test/file", most, percent, CancellationToken.None, TimeSpan.FromMilliseconds(200));
        }

        [Fact]
        public async Task ADownloadSaysHowFarItIs()
        {
            var bytes = Enumerable.Range(0, 300_000).Select(i => (byte)i).ToArray();
            int last = 0;
            Assert.Equal(bytes, await Get(new Web(() => new ByteArrayContent(bytes)), bytes.Length, p => { Assert.True(p > last); last = p; }));
            Assert.Equal(100, last);
        }

        [Fact]
        public async Task ADownloadThatIsTooBigStopsOrFailsIsGivenUp()
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => Get(new Web(() => new ByteArrayContent(new byte[1001])), 1000));
            await Assert.ThrowsAsync<IOException>(() => Get(new Web(() => new StreamContent(new Stuck())), 1000));
            await Assert.ThrowsAsync<HttpRequestException>(() => Get(new Web(() => new ByteArrayContent([]), HttpStatusCode.NotFound), 1000));
        }

        // ── What is kept ────────────────────────────────────────────────

        [Fact]
        public void SunshinesFirstLoginIsKeptProtectedOnlyUntilItHasItsLastingOne()
        {
            var file = Path.Combine(Path.GetTempPath(), "scarlett-host-window-" + Guid.NewGuid().ToString("N") + ".json");
            HostState State() => HostState.Load(file, t => "p:" + t, t => t[2..]);
            try
            {
                Assert.Null(State().FirstLogin());
                State().SetFirstLogin("abc");
                Assert.Equal("abc", State().FirstLogin());
                Assert.Contains("p:abc", File.ReadAllText(file));
                State().SetFirstLogin(null);
                Assert.Null(State().FirstLogin());
            }
            finally { File.Delete(file); }
        }

        [Fact]
        public void ANewSunshineLoginIsLettersAndDigitsOnly()
        {
            Assert.Contains("--creds scarletthost abc1", ElevatedScripts.NewSunshineLogin("scarletthost", "abc1"));
            Assert.Throws<ArgumentException>(() => ElevatedScripts.NewSunshineLogin("scarletthost", "a'; calc"));
            Assert.EndsWith("exit (Run ($sys + '\\net.exe') 'start SunshineService')\"", ElevatedScripts.StartSunshine());
        }
    }
}
