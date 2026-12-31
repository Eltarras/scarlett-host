using Microsoft.Win32;
using Scarlett.Services.Streaming;
using ScarlettHost;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SetupTest
{
    /// <summary>
    /// The whole way on a clean Windows, with the real program, the real Sunshine and the real Moonlight: Set up, Allow, pair,
    /// start a game, restart, forget, remove, uninstall. It installs a service, writes firewall rules and takes them away, so it
    /// runs on GitHub's throwaway machines only, where nobody has to approve an administrator prompt. It says nothing about
    /// the picture, which such a machine has no graphics card for.
    /// </summary>
    internal static class Program
    {
        private const string Moonlight = "https://github.com/moonlight-stream/moonlight-qt/releases/download/v6.2.0/MoonlightPortable-";
        private static readonly string Files = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Sunshine = Path.Combine(Files, "Sunshine");
        private static readonly string State = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScarlettHost");
        private static readonly string Work = Path.Combine(Path.GetTempPath(), "setup-test");
        private static readonly bool Arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        private static int _good, _bad;

        private static bool Check(string what, bool so, string more = "")
        {
            if (so) _good++; else _bad++;
            Console.WriteLine($"{(so ? "ok  " : "FAIL")} {what}{(more.Length > 0 ? " · " + more : "")}");
            return so;
        }

        private static async Task<int> Main(string[] args)
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            {
                Console.WriteLine("This installs and removes programs. It runs on GitHub's own machines only.");
                return 2;
            }
            var ui = new HostUi(Path.GetFullPath(args[0]));
            Directory.CreateDirectory(Work);
            try { await RunAsync(ui); }
            catch (Exception ex) { Check("nothing unexpected", false, ex.ToString()); }
            Console.WriteLine($"\n{_good} ok, {_bad} failed");
            if (_bad > 0)
            {
                try { Console.WriteLine("\nThe window says:\n  " + string.Join("\n  ", ui.Names())); }
                catch (Exception ex) { Console.WriteLine($"\nIts window can't be read: {ex.GetType().Name}"); }
                foreach (var log in new[] { Path.Combine(State, "host.log"), Path.Combine(Sunshine, "config", "sunshine.log") })
                    Show(log);
            }
            return _bad == 0 ? 0 : 1;
        }

        private static async Task RunAsync(HostUi ui)
        {
            Console.WriteLine($"{RuntimeInformation.OSDescription}, {RuntimeInformation.OSArchitecture}\n");
            PretendSteam();

            Console.WriteLine("First start");
            ui.Start();
            if (!Check("its window opens", ui.Until("Not ready yet", 60))) return;
            Check("it asks for Sunshine and the firewall", ui.Shows("Streaming: Set up") && ui.Shows("Network: Allow"));
            Check("it doesn't listen yet", !Listens(HostProtocol.ApiPort));

            Console.WriteLine("\nStreaming: Set up");
            Check("pressed", ui.Press("Streaming: Set up"));
            var took = Stopwatch.StartNew();
            Check("Sunshine is set up and running", ui.Until("Sunshine is set up and running.", 420), $"after {took.Elapsed.TotalSeconds:0} s");
            var program = Path.Combine(Sunshine, "sunshine.exe");
            if (!Check("sunshine.exe is there, for this processor", File.Exists(program) && Machine(program) == (Arm ? 0xAA64 : 0x8664), File.Exists(program) ? $"0x{Machine(program):X4}" : "")) return;
            Check("its service runs, and starts with Windows", Run("sc.exe", $"query {SunshineRelease.ServiceName}").Text.Contains("RUNNING")
                && Run("sc.exe", $"qc {SunshineRelease.ServiceName}").Text.Contains("AUTO_START"));
            var conf = File.ReadAllText(Path.Combine(Sunshine, "config", "sunshine.conf"));
            Check("its web page is for this PC only, and the free driver is chosen", conf.Contains("origin_web_ui_allowed = pc") && conf.Contains("gamepad_driver = vigembus"), conf.Trim().ReplaceLineEndings(" | "));
            var its = Rules("Sunshine");
            Check("its firewall rules are for private networks and the local subnet", its.Count > 0 && its.All(r => r is { Profiles: FirewallRule.Private, From: "LocalSubnet" }), Said(its));
            Check("the installer is gone", !Directory.EnumerateDirectories(Files, "ScarlettHost-*").Any() && !Directory.EnumerateFiles(State, "*.msi").Any());
            var kept = File.ReadAllText(Path.Combine(State, "host.json"));
            Check("no first login is left", !kept.Contains("\"SunshineProtectedFirst\":\"", StringComparison.OrdinalIgnoreCase));

            Console.WriteLine("\nNetwork: Allow");
            Check("pressed", ui.Press("Network: Allow"));
            Check("it listens", ui.Until(() => Listens(HostProtocol.ApiPort), 60));
            var ours = Rules(ElevatedScripts.FirewallRule);
            Check("two rules, for private networks and the local subnet", ours.Count == 2 && ours.All(r => r is { Profiles: FirewallRule.Private, From: "LocalSubnet" }), Said(ours));

            Console.WriteLine("\nA handheld");
            using var handheld = new Handheld("Test handheld");
            if (!Check("pairs with the PIN in the window", await handheld.PairAsync(ui.Pin))) return;
            var info = await handheld.AskAsync(HttpMethod.Get, "/v1/info");
            Check("is told that streaming is ready", info.Status == 200 && info.Text.Contains("\"engineReady\":true"), info.Text);
            var games = await handheld.AskAsync(HttpMethod.Get, "/v1/games");
            Check("gets Steam's installed games", games.Text.Contains("steam:1145360") && games.Text.Contains("Hades") && !games.Text.Contains("228980"), games.Text);
            var asked = Path.Combine(Work, "steam.txt");
            var launched = await handheld.AskAsync(HttpMethod.Post, "/v1/launch", new LaunchRequest { Key = "steam:1145360" });
            Check("starts that game through Steam's link", launched.Status == 204 && ui.Until(() => File.Exists(asked), 20) && File.ReadAllText(asked).Contains("steam://rungameid/1145360"), File.Exists(asked) ? File.ReadAllText(asked).Trim() : "");
            Check("can't start another", (await handheld.AskAsync(HttpMethod.Post, "/v1/launch", new LaunchRequest { Key = "steam:1" })).Status == 404);

            Console.WriteLine("\nIts Moonlight");
            var moonlight = await MoonlightAsync();
            if (!Check("the pinned release, checked", moonlight != null)) return;
            Check("isn't paired with Sunshine at first", !Paired(moonlight!));
            // More than once, each with a Moonlight that has never been here: its first start, and Sunshine's answer, take differently long.
            int rounds = int.TryParse(Environment.GetEnvironmentVariable("SETUP_TEST_PAIRINGS"), out int wanted) ? wanted : 3;
            int first = 0;
            for (int round = 1; round <= rounds; round++)
            {
                moonlight = FreshMoonlight(round);
                // One time in 18 Moonlight calls the right PIN incorrect (CutShort), so Scarlett tries up to five times.
                int tries = 1;
                bool paired;
                while (!(paired = Paired(moonlight) || (await PairAsync(handheld, moonlight, HostProtocol.NewEnginePin()) && Paired(moonlight))) && tries < 5) tries++;
                Check($"pairs, {round} of {rounds}", paired, $"tries: {tries}");
                if (paired && tries == 1) first++;
            }
            Console.WriteLine($"     ({first} of {rounds} the first time; {_left} Moonlights hung while they exited, and were ended)");

            Console.WriteLine("\nStart with Windows, and a restart of the program");
            Check("turned on", ui.Press("Start with Windows: Turn on") && ui.Until(() => RunValue() != null, 15), RunValue() ?? "");
            foreach (var p in ui.Running) { p.Kill(); p.WaitForExit(); }
            ui.Start("--background");
            Check("started quietly, it listens and opens no window", ui.Until(() => Listens(HostProtocol.ApiPort), 60) && !ui.Shows("Streaming"));
            ui.Start();
            Check("opened again, the window comes, and Sunshine is still set up", ui.Until("Sunshine is set up and running.", 60));
            Check("the handheld is still paired", (await handheld.AskAsync(HttpMethod.Get, "/v1/games")).Status == 200);
            Check("one program runs", ui.Until(() => ui.Running.Length == 1, 20), $"{ui.Running.Length}");

            Console.WriteLine("\nSunshine stopped");
            Run("net.exe", $"stop {SunshineRelease.ServiceName}");
            Check("the window says so, and starts it", ui.Press("Streaming: Start it", 60) && ui.Until("Sunshine is set up and running.", 120));

            Console.WriteLine("\nRemove Scarlett Host…");
            // Its window may just be drawn anew after Sunshine came back, and the press then goes to a link that is gone.
            bool pressed = ui.Press("Remove Scarlett Host…") && ui.Press("Yes", 8);
            if (!pressed) Console.WriteLine("     (no question came: pressed again)");
            Check("pressed, and Yes", pressed || (ui.Press("Remove Scarlett Host…") && ui.Press("Yes")));
            if (!Check("it ends", ui.Until(() => ui.Running.Length == 0, 90))) Console.WriteLine("     " + string.Join("\n     ", ui.Names()));
            Check("its rules are gone", Rules(ElevatedScripts.FirewallRule).Count == 0);
            Check("its folder and Start with Windows are gone", !Directory.Exists(State) && RunValue() == null);
            Check("Sunshine stays, and has forgotten the handheld's Moonlight", File.Exists(program) && !Paired(moonlight!));

            Console.WriteLine("\nSunshine uninstalled, as Windows' Settings does");
            Uninstall(program);

            // It leaves its configuration, its old login among it, which the next one finds.
            Console.WriteLine("\nSet up again, over what the first one left");
            ui.Start();
            Check("a clean start", ui.Until("Streaming: Set up", 60));
            Check("Sunshine is set up and running", ui.Press("Streaming: Set up") && ui.Until("Sunshine is set up and running.", 420));
            Check("the Moonlight from before isn't paired", !Paired(moonlight!));
            Check("removed again", ui.Press("Remove Scarlett Host…") && ui.Press("Yes") && ui.Until(() => ui.Running.Length == 0, 90) && !Directory.Exists(State));
            Uninstall(program);
        }

        private static void Uninstall(string program)
        {
            var product = ProductCode();
            Check("Windows lists it, and it uninstalls", product != null && Run("msiexec.exe", $"/x {product} /qn /norestart").Exit is 0 or 3010, product ?? "");
            string Left() => string.Join(", ", new[]
            {
                Run("sc.exe", $"query {SunshineRelease.ServiceName}").Exit == 0 ? "the service" : null, File.Exists(program) ? "the program" : null, Rules("Sunshine").Count > 0 ? "firewall rules" : null,
            }.Where(l => l != null));
            var first = Left();
            for (int i = 0; i < 30 && Left() != ""; i++) Thread.Sleep(1000);
            Check("its service, program and rules are gone", Left() == "", $"left at once: {(first == "" ? "nothing" : first)}; after a wait: {(Left() == "" ? "nothing" : Left())}");
        }

        // ── What a player's PC has ──────────────────────────────────────

        /// <summary>A Steam with one game and one of its tools, whose links only write down what they were asked.</summary>
        private static void PretendSteam()
        {
            var steam = Directory.CreateDirectory(Path.Combine(Work, "Steam", "steamapps")).Parent!.FullName;
            foreach (var (id, name) in new[] { ("1145360", "Hades"), ("228980", "Steamworks Common Redistributables") })
                File.WriteAllText(Path.Combine(steam, "steamapps", $"appmanifest_{id}.acf"), $"\"AppState\"\n{{\n\t\"appid\"\t\"{id}\"\n\t\"name\"\t\"{name}\"\n\t\"StateFlags\"\t\"4\"\n}}\n");
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Valve\Steam");
            key.SetValue("SteamPath", steam.Replace('\\', '/'));
            using var link = Registry.CurrentUser.CreateSubKey(@"Software\Classes\steam");
            link.SetValue("", "URL:steam");
            link.SetValue("URL Protocol", "");
            using var command = link.CreateSubKey(@"shell\open\command");
            command.SetValue("", $"cmd.exe /c (echo %1)> \"{Path.Combine(Work, "steam.txt")}\"");
        }

        private static async Task<string?> MoonlightAsync()
        {
            // As Scarlett pins it (PinnedTool.cs there).
            var (url, hash) = Arm ? (Moonlight + "arm64-6.2.0.zip", "8f7f24fc0bc54871c01484387c3e480d6f21c599a86632b14dc65a8439182c6a")
                : (Moonlight + "x64-6.2.0.zip", "6f91d268b41ed5ca8066d9d7578dc403b8db190991ff48f00b1700465f8f7ebf");
            using var http = new HttpClient();
            var bytes = await http.GetByteArrayAsync(url);
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase)) return null;
            File.WriteAllBytes(Path.Combine(Work, "moonlight.zip"), bytes);
            return FreshMoonlight(0);
        }

        private static string FreshMoonlight(int number)
        {
            var folder = Path.Combine(Work, $"moonlight-{number}");
            ZipFile.ExtractToDirectory(Path.Combine(Work, "moonlight.zip"), folder);
            var program = Directory.EnumerateFiles(folder, "Moonlight.exe", SearchOption.AllDirectories).First();
            var settings = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(program)!, "Moonlight Game Streaming Project"));
            File.WriteAllText(Path.Combine(settings.FullName, "Moonlight.ini"), "[General]\r\nrichpresence=false\r\ndetectnetblocking=false\r\nmdns=false\r\n");
            return program;
        }

        /// <summary>As Scarlett does it (PcHostStreams.PairEngineAsync there).</summary>
        private static async Task<bool> PairAsync(Handheld handheld, string moonlight, string pin)
        {
            using var pairing = Start(moonlight, "pair", "127.0.0.1", "--pin", pin);
            await Task.Delay(1500);
            var gave = await handheld.AskAsync(HttpMethod.Post, "/v1/engine/pair", new EnginePairRequest { SealedPin = HostProtocol.SealPin(handheld.Token!, pin) });
            await Task.Delay(1500);
            bool ended = pairing.HasExited;
            // Asked to close first, as Scarlett does: killed outright it can lose what it was just given.
            End(pairing);
            if (gave.Status == 204)
            {
                if (Paired(moonlight)) return true;
                Console.WriteLine($"     (Sunshine said it paired, Moonlight's list says no; its Moonlight had ended: {ended}; Sunshine's connections: {Connections()})");
                Show(Path.Combine(Sunshine, "config", "sunshine.log"), 12);
                foreach (var log in Directory.EnumerateFiles(Path.GetDirectoryName(moonlight)!, "Moonlight-*.log").OrderBy(File.GetLastWriteTimeUtc).TakeLast(2)) Show(log, 25);
                return false;
            }
            Console.WriteLine($"     (Scarlett Host answered {gave.Status}; Moonlight cut its key short: {CutShort(moonlight, pin)})");
            return false;
        }

        /// <summary>Moonlights that had their exit code and were still there, so far.</summary>
        private static int _left;

        /// <summary>As Scarlett ends one (ToolProcess there): asked first, and not left behind when it hangs while it exits.</summary>
        private static void End(Process moonlight)
        {
            if (!moonlight.HasExited && moonlight.CloseMainWindow())
                for (var waited = Stopwatch.StartNew(); !moonlight.HasExited && waited.Elapsed.TotalSeconds < 3; Thread.Sleep(50)) { }
            bool ended = moonlight.HasExited;
            if (ended && moonlight.WaitForExit(1000)) return;
            if (ended) _left++;
            moonlight.Kill();
            if (!moonlight.WaitForExit(5000)) Console.WriteLine("     (a Moonlight couldn't be ended)");
        }

        /// <summary>
        /// Moonlight 6.2.0's own fault behind a right PIN it calls incorrect: its key, made of its salt and the PIN, ends at
        /// the first zero byte. Null when its log doesn't have the salt.
        /// </summary>
        private static bool? CutShort(string moonlight, string pin)
        {
            var log = Directory.EnumerateFiles(Path.GetDirectoryName(moonlight)!, "Moonlight-*.log").MaxBy(File.GetLastWriteTimeUtc);
            var salt = log == null ? null : Regex.Match(File.ReadAllText(log), "[?&]salt=([0-9a-f]{32})");
            return salt is not { Success: true } ? null
                : SHA256.HashData([.. Convert.FromHexString(salt.Groups[1].Value), .. Encoding.ASCII.GetBytes(pin)]).AsSpan(0, 15).Contains((byte)0);
        }

        /// <summary>How many connections to Sunshine there are, by port and state.</summary>
        private static string Connections() => string.Join(", ", IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections().Where(c => c.LocalEndPoint.Port is 47984 or 47989 or 47990)
            .GroupBy(c => (c.LocalEndPoint.Port, c.State)).Select(g => $"{g.Key.Port} {g.Key.State} {g.Count()}"));

        private static Process Start(string program, params string[] arguments) =>
            Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(program)! })!;

        private static bool Paired(string moonlight)
        {
            // Now and then it doesn't end, which says nothing.
            for (int i = 0; i < 3; i++)
            {
                using var list = Start(moonlight, "list", "127.0.0.1");
                // Asked, not waited for, as Scarlett does.
                for (var waited = Stopwatch.StartNew(); waited.Elapsed.TotalSeconds < 20; Thread.Sleep(150))
                    if (list.HasExited)
                    {
                        int code = list.ExitCode;
                        End(list);
                        return code == 0;
                    }
                list.Refresh();
                Console.WriteLine($"     (Moonlight's list didn't end: {list.Threads.Count} threads, {list.TotalProcessorTime.TotalSeconds:0.0} s of work, window \"{list.MainWindowTitle}\")");
                foreach (var log in Directory.EnumerateFiles(Path.GetDirectoryName(moonlight)!, "Moonlight-*.log").OrderBy(File.GetLastWriteTimeUtc).TakeLast(1)) Show(log, 25);
                End(list);
            }
            throw new TimeoutException("Moonlight's list never ends");
        }

        // ── What Windows says ───────────────────────────────────────────

        private sealed record Rule(string Protocol, string Ports, int Profiles, string From);

        private static List<Rule> Rules(string name)
        {
            dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2")!)!;
            var found = new List<Rule>();
            foreach (dynamic rule in policy.Rules)
                if ((string)rule.Name == name && (int)rule.Direction == 1) found.Add(new Rule(((int)rule.Protocol).ToString(), rule.LocalPorts as string ?? "*", (int)rule.Profiles, (string)rule.RemoteAddresses));
            return found;
        }

        private static string Said(IEnumerable<Rule> rules) => string.Join("; ", rules.Select(r => $"protocol {r.Protocol}, ports {r.Ports}, profiles {r.Profiles}, from {r.From}"));

        private static bool Listens(int port) => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(l => l.Port == port);

        private static string? RunValue()
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            return key?.GetValue("ScarlettHost") as string;
        }

        private static string? ProductCode()
        {
            using var products = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")!;
            return products.GetSubKeyNames().Where(n => n.StartsWith('{')).FirstOrDefault(n =>
            {
                using var product = products.OpenSubKey(n);
                return product?.GetValue("DisplayName") as string == "Sunshine";
            });
        }

        /// <summary>Which processor a program is for: 0x8664 is x64, 0xAA64 is ARM64.</summary>
        private static int Machine(string program)
        {
            using var reader = new BinaryReader(File.OpenRead(program));
            reader.BaseStream.Position = 0x3C;
            reader.BaseStream.Position = reader.ReadInt32() + 4;
            return reader.ReadUInt16();
        }

        private static (int Exit, string Text) Run(string program, string arguments)
        {
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, program), arguments) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, text);
        }

        private static void Show(string log, int lines = 60)
        {
            if (File.Exists(log)) Console.WriteLine($"\n{log}:\n  " + string.Join("\n  ", ReadShared(log).Split('\n').TakeLast(lines)) + "\n");
        }

        private static string ReadShared(string file)
        {
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return reader.ReadToEnd();
        }
    }
}
