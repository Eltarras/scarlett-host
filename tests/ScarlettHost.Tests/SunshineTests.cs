using ScarlettHost;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ScarlettHost.Tests
{
    public sealed class SunshineTests
    {
        /// <summary>Sunshine's API as far as it is used: pending pairings appear after a few polls; what is posted is noted.</summary>
        private sealed class FakeSunshine : HttpMessageHandler
        {
            public int PollsBeforePending = 2;
            public string Pending = """{"pairings":[{"id":"0123456789abcdef0123456789abcdef","name":"","address":"::ffff:192.168.1.40"}]}""";
            public string Clients = """{"named_certs":[],"status":true}""";
            public string Status = "true", VirtualInput = "{}";
            public readonly List<string> Posted = new();
            private int _polls;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (request.Headers.Authorization?.ToString() != "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("scarletthost:pw"))) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                var path = request.RequestUri!.AbsolutePath;
                if (request.Method == HttpMethod.Get) return path switch
                {
                    "/api/pin" => Json(++_polls > PollsBeforePending ? Pending : """{"pairings":[]}"""),
                    "/api/clients/list" => Json(Clients),
                    "/api/virtual-input/status" => Json(VirtualInput),
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                };
                Posted.Add(path + " " + await request.Content!.ReadAsStringAsync(ct));
                return Json($$"""{"status":{{Status}}}""");
            }

            private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }

        private static readonly IPAddress Ally = IPAddress.Parse("192.168.1.40");

        private static Task<EnginePairing> Pair(FakeSunshine sunshine, string pin = "0427") => new SunshineClient(sunshine, "scarletthost", "pw")
            .PairAsync(Ally, pin, "ROG Ally (Scarlett 0f0f)", TimeSpan.FromMilliseconds(300), CancellationToken.None, TimeSpan.FromMilliseconds(1));

        [Fact]
        public async Task ThePinGoesToThePairingFromTheHandheld()
        {
            var sunshine = new FakeSunshine();
            Assert.Equal(EnginePairing.Paired, await Pair(sunshine));
            var posted = Assert.Single(sunshine.Posted);
            Assert.Contains("\"pairing_id\":\"0123456789abcdef0123456789abcdef\"", posted);
            Assert.Contains("\"pin\":\"0427\"", posted);
            Assert.Contains("\"name\":\"ROG Ally (Scarlett 0f0f)\"", posted);
            Assert.Equal(EnginePairing.Paired, await Pair(new FakeSunshine { Status = "\"true\"" }));
            Assert.Equal(EnginePairing.Refused, await Pair(new FakeSunshine { Status = "false" }));
        }

        [Theory]
        [InlineData("""{"pairings":[]}""", EnginePairing.NobodyAsked)]
        [InlineData("""{"pairings":[{"id":"a","name":"","address":"192.168.1.66"}]}""", EnginePairing.NobodyAsked)] // the only one waiting, but somebody else's
        [InlineData("""{"pairings":[{"id":"a","address":"192.168.1.40"},{"id":"b","address":"192.168.1.40"}]}""", EnginePairing.Several)] // which is Moonlight's?
        public async Task ThePinGoesToNobodyElse(string pending, EnginePairing how)
        {
            var sunshine = new FakeSunshine { Pending = pending };
            Assert.Equal(how, await Pair(sunshine));
            Assert.Empty(sunshine.Posted);
        }

        [Fact]
        public async Task OnlyFourDigitsAreAPin()
        {
            var sunshine = new FakeSunshine();
            Assert.Equal(EnginePairing.Refused, await Pair(sunshine, "42"));
            Assert.Empty(sunshine.Posted);
        }

        [Fact]
        public async Task AForgottenHandheldsMoonlightsAreUnpairedAndNoOthers()
        {
            var sunshine = new FakeSunshine
            {
                Clients = """
                    {"named_certs":[{"name":"ROG Ally (Scarlett aaaa)","uuid":"1"},{"name":"Living room TV","uuid":"2"},
                                    {"name":"Old name (Scarlett aaaa)","uuid":"3"},{"name":"Go (Scarlett bbbb)","uuid":"4"}],"status":true}
                    """,
            };
            Assert.True(await new SunshineClient(sunshine, "scarletthost", "pw").ForgetAsync("Scarlett aaaa", CancellationToken.None));
            Assert.Equal(new[] { """/api/clients/unpair {"uuid":"1"}""", """/api/clients/unpair {"uuid":"3"}""" }, sunshine.Posted);
        }

        /// <summary>A Sunshine with one Moonlight, that refuses to unpair one it doesn't have (any more), and takes a moment for everything.</summary>
        private sealed class SlowSunshine(string tag) : HttpMessageHandler
        {
            public int Unpaired;
            private int _has = 1;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                bool list = request.Method == HttpMethod.Get, has = Volatile.Read(ref _has) == 1;
                bool done = !list && Interlocked.Exchange(ref _has, 0) == 1;
                await Task.Delay(done ? 400 : 50, ct); // gone at once, said later
                if (done) Interlocked.Increment(ref Unpaired);
                var text = list ? $$"""{"status":true,"named_certs":[{{(has ? $$"""{"name":"Ally ({{tag}})","uuid":"1"}""" : "")}}]}""" : $$"""{"status":{{(done ? "true" : "false")}}}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
            }

            protected override void Dispose(bool disposing) { } // each pass connects anew
        }

        /// <summary>Removing everything forgets the handhelds, which starts a pass of its own beside it: neither may take the other's work for a refusal.</summary>
        [Fact]
        public async Task ForgettingTwiceAtOnceLeavesNothingToForget()
        {
            var dir = Directory.CreateTempSubdirectory("scarletthost").FullName;
            try
            {
                var state = HostState.Load(Path.Combine(dir, "host.json"), t => "p:" + t, t => t[2..]);
                state.SetSunshineLogin("scarletthost", "pw", "AB12");
                var id = Guid.NewGuid().ToString("N");
                state.Pair(id, "Ally", "token", DateTimeOffset.UtcNow);
                state.Forget(id);
                Assert.Single(state.EngineForgets);
                var sunshine = new SlowSunshine(PairedClient.EngineTag(id));
                var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
                var forgets = new SunshineForgets(state, () => new SunshineClient(sunshine, "scarletthost", "pw"), log.Enqueue);
                var first = forgets.RunAsync();
                await forgets.RunAsync();
                Assert.Empty(state.EngineForgets); // as soon as the second is back, whichever of them did it
                await first;
                Assert.Equal((1, 1), (sunshine.Unpaired, log.Count));
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public async Task AWrongLoginIsNotSignedIn()
        {
            Assert.True(await new SunshineClient(new FakeSunshine(), "scarletthost", "pw").SignedInAsync(CancellationToken.None));
            Assert.False(await new SunshineClient(new FakeSunshine(), "scarletthost", "nope").SignedInAsync(CancellationToken.None));
        }

        /// <summary>Another program on this PC that listens in Sunshine's place doesn't get the login.</summary>
        [Fact]
        public async Task TheLoginIsSentOnlyToTheSunshineThatWasSetUp()
        {
            using X509Certificate2 real = Certificate(), other = Certificate();
            var heard = new List<string>();
            string? seen = null;
            await With(real, async url => Assert.True(await new SunshineClient(SunshineClient.Local(null, s => seen = s), "u", "secret", url).SignedInAsync(CancellationToken.None)));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(real.RawData)), seen);
            Assert.Contains(heard, h => h.Contains("Authorization: Basic"));
            await With(real, async url => Assert.True(await new SunshineClient(SunshineClient.Local(seen), "u", "secret", url).SignedInAsync(CancellationToken.None)));
            heard.Clear();
            await With(other, async url => Assert.Null(await new SunshineClient(SunshineClient.Local(seen), "u", "secret", url).SignedInAsync(CancellationToken.None)));
            Assert.Empty(heard);

            async Task With(X509Certificate2 certificate, Func<string, Task> action)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var serving = Task.Run(async () =>
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    try
                    {
                        using var tls = new SslStream(client.GetStream());
                        await tls.AuthenticateAsServerAsync(certificate);
                        var buffer = new byte[4096];
                        int n = await tls.ReadAsync(buffer);
                        if (n > 0) heard.Add(Encoding.ASCII.GetString(buffer, 0, n));
                        await tls.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}"));
                    }
                    catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException) { }
                });
                try { await action($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"); await serving.WaitAsync(TimeSpan.FromSeconds(10)); }
                finally { listener.Stop(); }
            }

            static X509Certificate2 Certificate()
            {
                using var key = RSA.Create(2048);
                using var made = new CertificateRequest("CN=Sunshine Gamestream Host", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                    .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
                return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
            }
        }

        [Theory]
        [InlineData("192.168.1.40", true)]
        [InlineData("::ffff:192.168.1.40", true)]
        [InlineData("192.168.1.40:51234", true)]
        [InlineData("192.168.1.41", false)]
        [InlineData("[fe80::1]:5000", false)]
        [InlineData("not an address", false)]
        public void AddressesMatchHoweverSunshineWritesThem(string written, bool same) => Assert.Equal(same, SunshineClient.SameAddress(written, Ally));

        // ── What runs as administrator ──────────────────────────────────

        [Fact]
        public void TheInstallerThatRunsIsTheCopyThatWasChecked()
        {
            var script = ElevatedScripts.InstallSunshine(@"C:\Users\O'Neil\AppData\Local\ScarlettHost\s.msi", SunshineRelease.Sha256(false), SunshineRelease.User, SunshineRelease.NewPassword());

            int copy = script.IndexOf(@"Copy('C:\Users\O''Neil\AppData\Local\ScarlettHost\s.msi', $msi)", StringComparison.Ordinal), check = script.IndexOf("(Hash $msi)", StringComparison.Ordinal),
                compare = script.IndexOf(SunshineRelease.Sha256(false).ToUpperInvariant(), StringComparison.Ordinal), run = script.IndexOf("msiexec.exe", StringComparison.Ordinal);
            Assert.True(copy > 0 && copy < check && check < compare && compare < run);
            Assert.Equal(1, script.Split("O''Neil").Length - 1); // the player's own file is only ever copied from
            Assert.Contains("GetFolderPath('ProgramFiles')", script);
            Assert.Contains("remoteip=localsubnet", script);
            Assert.Equal(2, script.Count(c => c == '"')); // the one pair around it
            Assert.Contains("'origin_web_ui_allowed = pc'", script);
        }

        [Fact]
        public void TheDriverIsCheckedInAFolderOfItsOwnBeforeItUnpacksThere()
        {
            const string file = @"C:\Users\O'Neil\AppData\Local\ScarlettHost\v.exe";
            var alone = ElevatedScripts.InstallDriver(file);
            var both = ElevatedScripts.InstallSunshine("s.msi", SunshineRelease.Sha256(false), SunshineRelease.User, SunshineRelease.NewPassword(), file);
            foreach (var script in new[] { alone, both })
            {
                int At(string text) => script.IndexOf(text, StringComparison.Ordinal);
                int here = At("if (-not [IO.File]::Exists($sysfile))"), copy = At(@"Copy('C:\Users\O''Neil\AppData\Local\ScarlettHost\v.exe', $exe)"), hash = At("(Hash $exe) -eq '" + ControllerDriver.Sha256.ToUpperInvariant()),
                    signature = At("Get-AuthenticodeSignature"), unpack = At("/extract:"), run = script.LastIndexOf("msiexec.exe", StringComparison.Ordinal);
                Assert.True(here > 0 && here < copy && copy < hash && hash < signature && signature < unpack && unpack < run);
                Assert.Equal(1, script.Split("O''Neil").Length - 1);
                Assert.Equal(2, script.Count(c => c == '"'));
                Assert.EndsWith("exit ($code + 100 * $drv + 1000 * $dsp)\"", script);
                Assert.True(script.Length < 8000, $"{script.Length}"); // well under what Windows takes
            }
            Assert.DoesNotContain("Sunshine", alone);
            // Before Sunshine starts, and not at all without a downloaded one.
            Assert.True(both.IndexOf("/extract:", StringComparison.Ordinal) < both.IndexOf("'start SunshineService'", StringComparison.Ordinal));
            Assert.DoesNotContain("ViGEmBus.exe", ElevatedScripts.InstallSunshine("s.msi", SunshineRelease.Sha256(false), "user", "pw"));
        }

        [Theory]
        [InlineData(0, 0, 0)]
        [InlineData(ElevatedScripts.ServiceExit, ElevatedScripts.ServiceExit, 0)]
        [InlineData(100, 0, ElevatedScripts.DriverNotGenuine)]
        [InlineData(294, ElevatedScripts.ServiceExit, ElevatedScripts.DriverFailed)]
        [InlineData(1, 1, 0)] // PowerShell's own, when the script fails
        [InlineData(-1073741510, -1073741510, 0)]
        public void OneExitCodeSaysHowBothWent(int exit, int sunshine, int driver) => Assert.Equal((sunshine, driver, 0), ElevatedScripts.Read(exit));

        [Fact]
        public void AndHowTheDisplayWent() => Assert.Equal((ElevatedScripts.ServiceExit, ElevatedScripts.DriverFailed, ElevatedScripts.DisplayTaken), ElevatedScripts.Read(3294));

        [Theory]
        [InlineData("""{"vigembus":{"installed":true,"version":"1.21.442.0","version_compatible":true}}""", "Sunshine sees the controller driver 1.21.442.0")]
        [InlineData("""{"vigembus":{"installed":true,"version":"1.16.116.0","version_compatible":false}}""", "Sunshine sees the controller driver 1.16.116.0, which is too old for it")]
        [InlineData("""{"vigembus":{"installed":false,"version":""}}""", "Sunshine doesn't see the controller driver")]
        [InlineData("""{"virtualhid":{}}""", "Sunshine doesn't say whether it sees the controller driver")]
        public async Task SunshineSaysWhetherItSeesTheDriver(string status, string said)
        {
            using var sunshine = new SunshineClient(new FakeSunshine { VirtualInput = status }, "scarletthost", "pw");
            Assert.Equal(said, await sunshine.SeesDriverAsync(CancellationToken.None));
        }

        [Fact]
        public void NothingButAPathAndALoginGetsIntoAScript()
        {
            Assert.Throws<ArgumentException>(() => ElevatedScripts.InstallSunshine("a.msi", SunshineRelease.Sha256(false), "user", "p'; calc; '"));
            Assert.Throws<ArgumentException>(() => ElevatedScripts.InstallSunshine("a.msi", "nothash", "user", "pw"));
            Assert.Throws<ArgumentException>(() => ElevatedScripts.InstallSunshine("a\".msi", SunshineRelease.Sha256(false), "user", "pw"));
            Assert.Equal("'a\u2019\u2019; calc'", ElevatedScripts.Quote("a\u2019; calc")); // PowerShell takes these for quotes as well
        }

        [Fact]
        public void TheFirewallLetsInTheLocalNetworkOnly()
        {
            var script = ElevatedScripts.AllowOnNetwork(47631, @"C:\Tools\ScarlettHost.exe");
            Assert.Contains("protocol=TCP localport=47631 profile=private remoteip=localsubnet", script);
            Assert.Contains("protocol=UDP localport=47630 profile=private remoteip=localsubnet", script);
            Assert.DoesNotContain("add rule", ElevatedScripts.Remove(@"C:\Tools\ScarlettHost.exe"));
        }

        [Fact]
        public void PasswordsAreLongAndPlain()
        {
            var password = SunshineRelease.NewPassword();
            Assert.True(password.Length == 28 && password.All(char.IsAsciiLetterOrDigit));
            Assert.NotEqual(password, SunshineRelease.NewPassword());
        }

        [Fact]
        public void TheHostKeepsSunshinesLoginProtected()
        {
            var dir = Path.Combine(Path.GetTempPath(), "sh-" + Guid.NewGuid().ToString("N"));
            try
            {
                HostState Load() => HostState.Load(Path.Combine(dir, "host.json"), t => "p:" + t, t => t[2..]);
                var state = Load();
                Assert.Null(state.SunshineLogin());
                state.SetSunshineLogin("scarletthost", "pw", "AB12");
                Assert.Equal(("scarletthost", "pw"), Load().SunshineLogin());
                Assert.Equal("AB12", Load().Config.SunshineCertificate);
                Assert.DoesNotContain("\"pw\"", File.ReadAllText(Path.Combine(dir, "host.json")));
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }
    }
}
