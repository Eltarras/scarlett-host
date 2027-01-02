using Microsoft.Win32;
using Scarlett.Services.Streaming;
using ScarlettHost;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace SetupTest
{
    /// <summary>The handheld's own display, with the real driver, the real task and the real helper. Nobody sees its picture here.</summary>
    internal static partial class Program
    {
        private static string Place => Path.Combine(Files, DisplayDriver.Folder);
        private static string HelperFile => Path.Combine(Place, DisplayDriver.Helper);

        private static string Conf() => Path.Combine(Sunshine, "config", "sunshine.conf") is var conf && File.Exists(conf) ? File.ReadAllText(conf) : "";

        private static string? SettingsAt() => Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + DisplayDriver.SettingsKey, DisplayDriver.SettingsValue, null) as string;

        private static bool SignerTrusted()
        {
            using var store = new X509Store(StoreName.TrustedPublisher, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly);
            return store.Certificates.Find(X509FindType.FindByThumbprint, DisplayDriver.Signer, false).Count > 0;
        }

        private static bool DriverInStore() => Directory.EnumerateDirectories(Path.Combine(Environment.SystemDirectory, @"DriverStore\FileRepository"), "mttvdd.inf_*").Any();

        private static void DisplayIsSetUp(HostUi ui)
        {
            Check("the display driver is in Windows' store, and no display is there", DriverInStore() && Ours() == null);
            Check("its helper is in Program Files, with a task", File.Exists(HelperFile) && Run("schtasks.exe", $"/query /tn \"{DisplayDriver.Task}\"").Exit == 0 && SettingsAt() == Place, SettingsAt() ?? "");
            Check("the driver's signer isn't trusted afterwards", !SignerTrusted());
            Check("Sunshine is told to stream it", Conf().Contains($"output_name = {DisplayDriver.SunshineId}"));
            Check("the window says so", ui.Until("A handheld gets a display of its own size", 20));
            Picture("set-up");
        }

        private static void DisplayIsGone()
        {
            Check("the display's driver, helper, task and settings are gone", !DriverInStore() && !Directory.Exists(Place) && Run("schtasks.exe", $"/query /tn \"{DisplayDriver.Task}\"").Exit != 0 && SettingsAt() == null,
                $"driver {DriverInStore()}, folder {Directory.Exists(Place)}, settings {SettingsAt()}");
            Check("and Sunshine's line", !Conf().Contains("output_name"));
        }

        private static async Task DisplayAsync(HostUi ui, Handheld handheld)
        {
            Console.WriteLine("\nA display of its own");
            var before = Screens();
            Console.WriteLine("     " + Said(before));
            async Task<(int Status, string Text)> Launch(int w, int h, int hz) => await handheld.AskAsync(HttpMethod.Post, "/v1/launch", new LaunchRequest { Key = "steam:1145360", Width = w, Height = h, Rate = hz });
            async Task<int> Word(bool over = false) => (await handheld.AskAsync(HttpMethod.Post, "/v1/stream", new StreamWord { Over = over })).Status;
            bool AsBefore() => ui.Until(() => Ours() == null && Said(Screens()) == Said(before), 15);

            foreach (var (w, h, hz) in new[] { (1920, 1200, 120), (1920, 1080, 120), (2880, 1800, 120), (1280, 800, 90) })
            {
                var took = Stopwatch.StartNew();
                var answer = await Launch(w, h, hz);
                var its = Ours();
                Check($"{w} x {h} at {hz} Hz is there, and the main one, once the game starts", answer.Status == 200 && answer.Text.Contains("\"own\"") && its is { Main: true, X: 0, Y: 0 } && (its.Width, its.Height, its.Rate) == (w, h, hz),
                    $"{answer.Status} {answer.Text} after {took.Elapsed.TotalSeconds:0.0} s: {Said(Screens())}");
                Check("this PC's own screens stay on, beside it", Screens().Count == before.Count + 1);
                Check("the PC says that it is still its own", await Word() == 204);
                Check("the stream over, it is gone and everything stands as before", await Word(over: true) == 204 && AsBefore(), Said(Screens()));
                Check("a word after that is answered with gone", await Word() == 410);
            }

            var (one, two) = (HostProtocol.NewId(), HostProtocol.NewId());
            foreach (var stream in new[] { one, two }) await handheld.AskAsync(HttpMethod.Post, "/v1/launch", new LaunchRequest { Key = "steam:1145360", Width = 1920, Height = 1200, Rate = 120, Stream = stream });
            await handheld.AskAsync(HttpMethod.Post, "/v1/stream", new StreamWord { Over = true, Stream = one });
            Check("the end of the game before leaves the next one's display there", Ours() != null);
            await handheld.AskAsync(HttpMethod.Post, "/v1/stream", new StreamWord { Over = true, Stream = two });
            Check("and its own end doesn't", AsBefore(), Said(Screens()));

            Console.WriteLine("\nSomebody at the PC");
            await Launch(1920, 1200, 120);
            Check("the window says who streams", ui.Until("Test handheld streams on a display of its own", 20));
            Thread.Sleep(3000);
            Picture("streaming");
            Check("a small window on the other screen says so too", ui.Shows("Test handheld is streaming from this PC"));
            using (var second = new Handheld("Second handheld"))
            {
                Check("a second handheld pairs", await second.PairAsync(ui.Pin));
                Check("and is told that the PC is in use", (await second.AskAsync(HttpMethod.Post, "/v1/launch", new LaunchRequest { Key = "steam:1145360", Width = 1280, Height = 800, Rate = 60 })).Status == 409);
                await second.AskAsync(HttpMethod.Post, "/v1/unpair", new { });
            }
            Check("Bring my screens back does", ui.Press("Display: Bring my screens back") && AsBefore(), Said(Screens()));
            Check("the handheld is told", await Word() == 410);

            Console.WriteLine("\nCrashes");
            await Launch(1920, 1200, 120);
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(DisplayDriver.Helper))) { p.Kill(); p.WaitForExit(); }
            Check("the helper killed: the display goes, and Scarlett Host sees it", AsBefore() && ui.Until(() => Log().Contains("its helper has ended"), 15) && await Word() == 410, Said(Screens()));
            await Launch(1920, 1200, 120);
            foreach (var p in ui.Running) { p.Kill(); p.WaitForExit(); }
            Check("Scarlett Host killed: the display goes", ui.Until(() => Ours() == null, 15) && ui.Until(() => Process.GetProcessesByName(Path.GetFileNameWithoutExtension(DisplayDriver.Helper)).Length == 0, 15), Said(Screens()));
            // As if Windows hadn't put them back: that is the next start's to do.
            ui.Start();
            Check("started again, everything stands as before", ui.Until("Sunshine is set up and running.", 60) && AsBefore() && ui.Until(() => !File.ReadAllText(Path.Combine(State, "host.json")).Contains("\"monitorsBefore\": ["), 15), Said(Screens()));
            Check("and it listens", ui.Until(() => Listens(HostProtocol.ApiPort), 60));
            await Launch(1920, 1200, 120);
            Check("without a word for a minute it goes", Ours() != null && ui.Until(() => Ours() == null, 90) && AsBefore() && ui.Until(() => Log().Contains("wasn't heard from for a minute"), 15), Said(Screens()));

            Console.WriteLine("\nWithout it");
            Check("turned off", ui.Press("Display: Turn off") && ui.Until("Off: handhelds stream your normal screen.", 20));
            var off = await Launch(1920, 1200, 120);
            Picture("turned-off");
            Check("the game starts on the normal screen, and the handheld is told", off is { Status: 200 } && off.Text.Contains("\"off\"") && Ours() == null);
            Check("turned on again", ui.Press("Display: Turn on") && ui.Until("A handheld gets a display of its own size", 20));
            Check("the task takes nothing but a screen's numbers", TaskRefuses("1920", "1080", "120 & calc") && TaskRefuses("1", "1", "1") && TaskRefuses("1920"));
            AsPlayer();
            Registry.SetValue(@"HKEY_LOCAL_MACHINE\" + DisplayDriver.SettingsKey, DisplayDriver.SettingsValue, @"C:\VirtualDisplayDriver");
            var taken = await Launch(1920, 1200, 120);
            Check("a driver from elsewhere isn't touched: the normal screen, and it says why", taken.Text.Contains("\"failed\"") && Ours() == null && ui.Until("Another program on this PC uses the display driver", 20) && SettingsAt() == @"C:\VirtualDisplayDriver", taken.Text);
            Picture("taken");
            Registry.SetValue(@"HKEY_LOCAL_MACHINE\" + DisplayDriver.SettingsKey, DisplayDriver.SettingsValue, Place);
        }

        /// <summary>
        /// A real stream, from the real Sunshine to the real Moonlight on the same machine: which screen Sunshine takes its
        /// picture from, by its own log. Encoded and decoded by the processor here, so nothing is said about how it runs.
        /// </summary>
        private static async Task StreamsAsync(HostUi ui, Handheld handheld, string moonlight)
        {
            Console.WriteLine("\nReal streams");
            var log = Path.Combine(Sunshine, "config", "sunshine.log");
            int from = 0;
            void Mark() => from = ReadShared(log).Length;
            string Since() => ReadShared(log) is var all && all.Length >= from ? all[from..] : all;
            bool Takes(int w, int h, int seconds = 45) => ui.Until(() => Since().Contains($"Desktop resolution [{w}x{h}]"), seconds);
            string Took() => string.Join("; ", Since().Split('\n').Where(l => l.Contains("Desktop resolution") || l.Contains("CLIENT") || l.Contains("Error") || l.Contains("Fatal")).Select(l => l.Trim()).Distinct().TakeLast(12));
            async Task<Process> Stream()
            {
                var answer = await handheld.AskAsync(HttpMethod.Post, "/v1/launch", new LaunchRequest { Key = "steam:1145360", Width = 1920, Height = 1200, Rate = 60 });
                Console.WriteLine($"     {answer.Text}");
                Mark();
                return Start(moonlight, "stream", "127.0.0.1", HostProtocol.StreamedApp, "--resolution", "1920x1200", "--fps", "60", "--display-mode", "borderless", "--quit-after");
            }
            void Over(Process stream)
            {
                End(stream);
                foreach (var left in Directory.EnumerateFiles(Path.GetDirectoryName(moonlight)!, "Moonlight-*.log").OrderBy(File.GetLastWriteTimeUtc).TakeLast(1)) Show(left, 12);
            }

            var screen = Screens().First(s => s.Main);
            using (var stream = await Stream())
            {
                Check("Sunshine streams the handheld's display", Takes(1920, 1200), Took());
                Check("and somebody is connected to it", ui.Until(() => Since().Contains("CLIENT CONNECTED"), 20));
                Thread.Sleep(5000);
                Check("it goes on", !stream.HasExited && Ours() != null);
                Picture("real-stream");
                Mark();
                Check("Bring my screens back, while it streams", ui.Press("Display: Bring my screens back") && ui.Until(() => Ours() == null, 15));
                Check("the stream goes on, with the normal screen", Takes(screen.Width, screen.Height) && !stream.HasExited, Took());
                Over(stream);
            }
            Check("everything stands as before", ui.Until(() => Said(Screens()) == Said([screen]), 15), Said(Screens()));
            ui.Until(() => Since().Contains("CLIENT DISCONNECTED"), 20);
            ui.Press("Display: Turn off");
            ui.Until("Off: handhelds stream your normal screen.", 20);
            using (var stream = await Stream())
            {
                Check("without a display of its own, Sunshine streams the normal screen", Takes(screen.Width, screen.Height) && ui.Until(() => Since().Contains("CLIENT CONNECTED"), 20), Took());
                Over(stream);
            }
            ui.Press("Display: Turn on");
        }

        /// <summary>The helper started with these ends at once, without a display.</summary>
        private static bool TaskRefuses(params string[] args)
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            service.Connect();
            dynamic task = service.GetFolder(@"\").GetTask(DisplayDriver.Task);
            task.Run(args);
            for (int i = 0; i < 50 && (int)task.State == 4; i++) Thread.Sleep(100);
            return (int)task.LastTaskResult == 1 && Ours() == null;
        }

        /// <summary>
        /// The task started by a program without an administrator's rights, as a player's is: these machines' own programs all
        /// have them, so one is started from Explorer's level with runas' basic user.
        /// </summary>
        private static void AsPlayer()
        {
            var said = Path.Combine(Work, "player.txt");
            var script = Path.Combine(Work, "player.ps1");
            File.Delete(said);
            File.WriteAllText(script, "$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)\r\n"
                + "$s = New-Object -ComObject Schedule.Service; $s.Connect(); $t = $s.GetFolder('\\').GetTask('" + DisplayDriver.Task + "')\r\n"
                + "$change = 'no'; try { $d = $t.Definition; $d.Actions.Item(1).Path = 'C:\\Windows\\System32\\cmd.exe'; [void]$s.GetFolder('\\').RegisterTaskDefinition('" + DisplayDriver.Task + "', $d, 4, $null, $null, 5, $null); $change = 'yes' } catch { }\r\n"
                + "$run = 'no'; try { [void]$t.Run([string[]]@('1', '1', '1')); $run = 'yes' } catch { }\r\n"
                + "$write = 'no'; try { [IO.File]::WriteAllText('" + Path.Combine(Place, "x.txt") + "', 'x'); $write = 'yes' } catch { }\r\n"
                + $"[IO.File]::WriteAllText('{said}', \"admin $admin; runs it $run; changes it $change; writes beside it $write\")\r\n");
            var ran = Run("runas.exe", $"/trustlevel:0x20000 \"powershell.exe -NoProfile -ExecutionPolicy Bypass -File {script}\"");
            for (int i = 0; i < 60 && !File.Exists(said); i++) Thread.Sleep(500);
            Thread.Sleep(300);
            var text = File.Exists(said) ? File.ReadAllText(said) : $"nothing: runas ended with {ran.Exit} {ran.Text.Trim()}";
            // Said, and not a failure by itself when the machine can't start such a program.
            if (!File.Exists(said)) Console.WriteLine($"     (not tried as a player: {text})");
            else Check("a player without an administrator's rights can start the task, and change neither it nor the helper", text == "admin False; runs it yes; changes it no; writes beside it no", text);
        }

        /// <summary>The scripts by themselves, on what Set up doesn't meet by itself.</summary>
        private static void DisplayAlone(HostUi ui)
        {
            Console.WriteLine("\nThe display's script by itself");
            var zip = Path.Combine(Work, "display.zip");
            using (var http = new HttpClient()) File.WriteAllBytes(zip, http.GetByteArrayAsync(DisplayDriver.DownloadUrl(Arm)).GetAwaiter().GetResult());
            var changed = Path.Combine(Work, "changed-display.zip");
            File.WriteAllBytes(changed, [.. File.ReadAllBytes(zip), 0]);
            var helper = Path.Combine(Work, "helper.exe");
            File.WriteAllText(helper, "stands for the helper");
            string player = WindowsIdentity.GetCurrent().User!.Value, hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(helper)));
            int Install(string driver, string helperHash) => ElevatedScripts.Read(Script(ElevatedScripts.InstallDisplay(new(driver, DisplayDriver.Sha256(Arm), helper, helperHash, player)))).Display;
            Check("a changed driver is refused", Install(changed, hash) == ElevatedScripts.DisplayNotGenuine && !DriverInStore() && !Directory.Exists(Place));
            Check("a changed helper is refused", Install(zip, new string('A', 64)) == ElevatedScripts.DisplayNotGenuine && !DriverInStore() && !Directory.Exists(Place));
            Registry.SetValue(@"HKEY_LOCAL_MACHINE\" + DisplayDriver.SettingsKey, DisplayDriver.SettingsValue, @"C:\VirtualDisplayDriver");
            Check("another program's driver is left alone", Install(zip, hash) == ElevatedScripts.DisplayTaken && !DriverInStore() && SettingsAt() == @"C:\VirtualDisplayDriver");
            Script(ElevatedScripts.Remove(@"C:\none.exe"));
            Check("also when Scarlett Host is removed", SettingsAt() == @"C:\VirtualDisplayDriver");
            Registry.LocalMachine.DeleteSubKeyTree(DisplayDriver.SettingsKey, false);

            // Two Windows accounts on one PC, and a file of the player's in the helper's folder.
            string other = "S-1-5-21-1111111111-2222222222-3333333333-1001", conf = Path.Combine(Sunshine, "config"), theirs = Path.Combine(Place, "theirs.txt");
            bool sunshine = Directory.Exists(Sunshine);
            Directory.CreateDirectory(conf);
            int Put(string who) => ElevatedScripts.Read(Script(ElevatedScripts.InstallDisplay(new(zip, DisplayDriver.Sha256(Arm), helper, hash, who)))).Display;
            string Who()
            {
                dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
                service.Connect();
                var may = new System.Security.AccessControl.RawSecurityDescriptor((string)service.GetFolder(@"\").GetTask(DisplayDriver.Task).GetSecurityDescriptor(5));
                return may.Owner + ": " + string.Join(", ", may.DiscretionaryAcl!.Cast<System.Security.AccessControl.CommonAce>().Select(a => a.SecurityIdentifier));
            }
            Check("installed by itself", Put(player) == 0 && DriverInStore() && Who().Contains(player), Who());
            Check("again for another account: both may start it", Put(other) == 0 && Who() is var who && who.Contains(player) && who.Contains(other) && who.StartsWith("S-1-5-32-544:"), Who());
            File.WriteAllText(theirs, "theirs");
            Script(ElevatedScripts.Remove(@"C:\none.exe"));
            Check("removed: the driver goes, a file of the player's in that folder stays", !DriverInStore() && File.Exists(theirs) && !File.Exists(HelperFile) && SettingsAt() == null && Registry.LocalMachine.OpenSubKey(DisplayDriver.NotesKey) == null);
            File.Delete(theirs);
            Directory.Delete(Place);

            // The driver was in Windows before; and a set-up that was cut short left its signer trusted.
            var unpacked = Path.Combine(Work, "display-by-hand");
            System.IO.Compression.ZipFile.ExtractToDirectory(zip, unpacked);
#pragma warning disable SYSLIB0057
            using (var signer = new X509Certificate2(X509Certificate.CreateFromSignedFile(Path.Combine(unpacked, "MttVDD.cat"))))
#pragma warning restore SYSLIB0057
            using (var store = new X509Store(StoreName.TrustedPublisher, StoreLocation.LocalMachine))
            {
                store.Open(OpenFlags.ReadWrite);
                store.Add(signer);
            }
            Run("pnputil.exe", $"/add-driver \"{Path.Combine(unpacked, "MttVDD.inf")}\"");
            Registry.SetValue(@"HKEY_LOCAL_MACHINE\" + DisplayDriver.NotesKey, DisplayDriver.NoteSigner, 1);
            Check("as a set-up that was cut short leaves it", DriverInStore() && SignerTrusted());
            Check("the next one takes the trust away", Put(player) == 0 && !SignerTrusted());
            Script(ElevatedScripts.Remove(@"C:\none.exe"));
            Check("a driver that was there before stays when Scarlett Host goes", DriverInStore() && !Directory.Exists(Place));
            if (!sunshine) Directory.Delete(Sunshine, true);
        }

        /// <summary>A picture of every screen, side by side as they stand, for somebody to look at afterwards.</summary>
        private static void Picture(string name)
        {
            if (Environment.GetEnvironmentVariable("SETUP_TEST_PICTURES") is not { Length: > 0 } folder) return;
            try
            {
                var screens = Screens();
                int left = screens.Min(s => s.X), top = screens.Min(s => s.Y), right = screens.Max(s => s.X + s.Width), bottom = screens.Max(s => s.Y + s.Height);
                using var picture = new System.Drawing.Bitmap(right - left, bottom - top);
                using (var g = System.Drawing.Graphics.FromImage(picture)) g.CopyFromScreen(left, top, 0, 0, picture.Size);
                picture.Save(Path.Combine(Directory.CreateDirectory(folder).FullName, name + ".png"));
            }
            catch (Exception ex) { Console.WriteLine($"     (no picture of {name}: {ex.Message})"); }
        }

        // ── Windows' displays, read on their own here ───────────────────

        private sealed record Screen(string Name, string Id, bool Main, int X, int Y, int Width, int Height, int Rate);

        private static Screen? Ours() => Screens().FirstOrDefault(s => s.Id.Contains(DisplayDriver.MonitorMark, StringComparison.OrdinalIgnoreCase));

        private static string Said(IReadOnlyList<Screen> screens) => screens.Count == 0 ? "no screen" : string.Join(", ", screens.Select(s => $"{s.Width} x {s.Height} at {s.X},{s.Y}{(s.Main ? " (main)" : "")}"));

        private static IReadOnlyList<Screen> Screens()
        {
            SetThreadDpiAwarenessContext(-4); // real pixels
            var found = new List<Screen>();
            for (uint i = 0; ; i++)
            {
                var card = new Device { Size = Marshal.SizeOf<Device>() };
                if (!EnumDisplayDevices(null, i, ref card, 0)) return found;
                if ((card.Flags & 1) == 0) continue;
                var monitor = new Device { Size = Marshal.SizeOf<Device>() };
                EnumDisplayDevices(card.Name, 0, ref monitor, 1);
                var mode = new DeviceMode { Size = (ushort)Marshal.SizeOf<DeviceMode>() };
                if (EnumDisplaySettings(card.Name, -1, ref mode)) found.Add(new(card.Name, monitor.Id ?? "", (card.Flags & 4) != 0, mode.X, mode.Y, (int)mode.Width, (int)mode.Height, (int)mode.Rate));
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Device
        {
            public int Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string About;
            public int Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DeviceMode
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
            public short Version, DriverVersion;
            public ushort Size, Extra;
            public uint Fields;
            public int X, Y;
            public uint Turned, Fixed;
            public short Color, Duplex, VerticalResolution, TrueType, Collate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Form;
            public ushort LogPixels;
            public uint Bits, Width, Height, Flags, Rate, A, B, C, D, E, F, G, H;
        }

        [DllImport("user32.dll")]
        private static extern nint SetThreadDpiAwarenessContext(nint context);

        [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplayDevices(string? device, uint index, ref Device found, uint flags);

        [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplaySettings(string device, int mode, ref DeviceMode found);
    }
}
