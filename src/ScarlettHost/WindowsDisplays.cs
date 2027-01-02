using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ScarlettHost
{
    /// <summary>
    /// This PC's monitors, and the handheld's display among them: whether what it needs is set up, making it (the helper's task,
    /// which Windows starts without a question), and where each stands. Nothing here needs an administrator.
    /// </summary>
    internal sealed class WindowsDisplays(WindowsPc pc, Action<string> log) : IDisplayPc
    {
        private static readonly string Place = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), DisplayDriver.Folder);
        private static readonly TimeSpan ComeLimit = TimeSpan.FromSeconds(12), AnswerLimit = TimeSpan.FromSeconds(3);

        // ── Set up ──────────────────────────────────────────────────────

        /// <summary>The helper as this program carries it; null in a build made without it.</summary>
        public static byte[]? Helper()
        {
            using var inside = typeof(WindowsDisplays).Assembly.GetManifestResourceStream(DisplayDriver.Helper);
            if (inside == null) return null;
            var bytes = new byte[inside.Length];
            inside.ReadExactly(bytes);
            return bytes;
        }

        public static bool HasHelper { get; } = Dev.Folder == null && typeof(WindowsDisplays).Assembly.GetManifestResourceInfo(DisplayDriver.Helper) != null;

        /// <summary>How this PC stands, without Sunshine's word on it; null when this build can't set it up and nobody else did.</summary>
        public static DisplaySetUp? Look()
        {
            if (Dev.Folder != null) return null;
            if (Taken()) return DisplaySetUp.Taken;
            if (File.Exists(Path.Combine(Place, DisplayDriver.Helper)) && Settings() != null && HasTask()) return DisplaySetUp.Ready;
            return HasHelper ? DisplaySetUp.NotInstalled : null;
        }

        public async Task<DisplaySetUp> SetUpAsync()
        {
            var here = Look() ?? DisplaySetUp.NotInstalled;
            return here == DisplaySetUp.Ready && await AnotherChosenAsync() ? DisplaySetUp.AnotherChosen : here;
        }

        /// <summary>Sunshine was told by somebody to stream another display. With none chosen it streams the main one, which the handheld's is.</summary>
        private async Task<bool> AnotherChosenAsync()
        {
            using var sunshine = pc.Sunshine();
            if (sunshine == null) return false;
            using var cts = new CancellationTokenSource(AnswerLimit);
            try { return await sunshine.OutputAsync(cts.Token) is { Length: > 0 } output && !output.Equals(DisplayDriver.SunshineId, StringComparison.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException) { return false; }
        }

        private static string? Settings() => Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + DisplayDriver.SettingsKey, DisplayDriver.SettingsValue, null) is string { Length: > 0 } s ? s : null;

        /// <summary>As the script that installs asks it (<c>ElevatedScripts.Taken</c>): the driver is another program's.</summary>
        private static bool Taken()
        {
            if (Settings() is { } at && !at.TrimEnd('\\').Equals(Place, StringComparison.OrdinalIgnoreCase)) return true;
            try
            {
                using var devices = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT");
                foreach (var kind in devices?.GetSubKeyNames() ?? [])
                {
                    using var those = devices!.OpenSubKey(kind);
                    foreach (var name in those?.GetSubKeyNames() ?? [])
                    {
                        using var device = those!.OpenSubKey(name);
                        if (device?.GetValue("HardwareID") is string[] ids && ids.Contains(DisplayDriver.OthersDevice, StringComparer.OrdinalIgnoreCase)) return true;
                    }
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { }
            return false;
        }

        private static bool HasTask()
        {
            try { return OurTask() != null; }
            catch (Exception ex) when (Scheduler(ex)) { return false; }
        }

        private static object? OurTask()
        {
            if (Type.GetTypeFromProgID("Schedule.Service") is not { } type || Activator.CreateInstance(type) is not { } instance) return null;
            dynamic service = instance;
            service.Connect();
            return service.GetFolder(@"\").GetTask(DisplayDriver.Task);
        }

        /// <summary>What Windows' task scheduler says when a task isn't there, or isn't for this player.</summary>
        private static bool Scheduler(Exception ex) => ex is COMException or FileNotFoundException or UnauthorizedAccessException or InvalidCastException or RuntimeBinderException;

        // ── Making it ───────────────────────────────────────────────────

        public async Task<IMadeDisplay?> MakeAsync(DisplayMode mode)
        {
            var took = Stopwatch.StartNew();
            object task;
            try
            {
                if (OurTask() is not { } found) return null;
                task = found;
                // As one argument each, which the task puts in place of its own three.
                ((dynamic)task).Run(mode.Arguments);
            }
            catch (Exception ex) when (Scheduler(ex))
            {
                log($"the display's task didn't start: {ex.GetType().Name} 0x{ex.HResult:X8}");
                return null;
            }
            var pipe = new NamedPipeClientStream(".", DisplayDriver.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            bool came = false;
            try
            {
                using var limit = new CancellationTokenSource(ComeLimit);
                while (true)
                    try
                    {
                        await pipe.ConnectAsync(TimeSpan.FromSeconds(3), limit.Token);
                        break;
                    }
                    // Windows starts no second helper while the last one still ends, and says nothing.
                    catch (TimeoutException) { ((dynamic)task).Run(mode.Arguments); }
                var answer = new byte[5];
                await pipe.ReadExactlyAsync(answer, limit.Token);
                if (answer[0] != 1)
                {
                    log($"the display's device wasn't made: 0x{BitConverter.ToInt32(answer, 1):X8}");
                    return null;
                }
                // The device is there; its monitor comes a moment later. Windows knows it from the last time, or puts it beside the others.
                for (; !limit.IsCancellationRequested; await Task.Delay(100))
                {
                    if (All().Any(m => m.Handhelds && m.On)) break;
                    // It can also know it as one that is off: MakeMain turns it on.
                    if (took.Elapsed > ComeLimit / 2 && All().Any(m => m.Handhelds)) break;
                }
                if (limit.IsCancellationRequested)
                {
                    log("the display's device was made, but no monitor came");
                    return null;
                }
                came = true;
                log($"the display came after {took.Elapsed.TotalSeconds:0.0} s");
                return new Made(pipe);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException || Scheduler(ex))
            {
                log($"the display's helper didn't answer: {ex.GetType().Name}");
                return null;
            }
            finally
            {
                if (!came)
                {
                    await pipe.DisposeAsync();
                    await GoneAsync();
                }
            }
        }

        /// <summary>Waits until no display of a handheld's is there, and none has come for a second: one that came too late would be the main one under the game.</summary>
        private static async Task GoneAsync()
        {
            var since = Stopwatch.StartNew();
            for (var all = Stopwatch.StartNew(); since.ElapsedMilliseconds < 1000 && all.Elapsed < TimeSpan.FromSeconds(8); await Task.Delay(100))
                if (All().Any(m => m.Handhelds && m.On)) since.Restart();
        }

        /// <summary>The helper, by the pipe to it. It ends when the pipe does, and the display with it.</summary>
        private sealed class Made : IMadeDisplay
        {
            private static readonly byte[] Word = [1];
            private readonly NamedPipeClientStream _pipe;

            public Task Gone { get; }

            public Made(NamedPipeClientStream pipe)
            {
                _pipe = pipe;
                Gone = Task.Run(WaitAsync);
            }

            private async Task WaitAsync()
            {
                try { while (await _pipe.ReadAsync(new byte[16]) > 0) { } }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
                for (int i = 0; i < 40 && All().Any(m => m.Handhelds && m.On); i++) await Task.Delay(100);
            }

            public async void StillThere()
            {
                try { await _pipe.WriteAsync(Word); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            }

            public void TakeAway() => _pipe.Dispose();
        }

        // ── Where the monitors are ──────────────────────────────────────

        /// <summary>One of Windows' displays. <paramref name="Id"/> names its monitor, and stays; <paramref name="Name"/> (\\.\DISPLAY1) doesn't.</summary>
        private sealed record Shown(string Name, bool Handhelds, bool On, MonitorPlace At);

        public IReadOnlyList<MonitorPlace> Monitors() => All().Where(m => m.On && !m.Handhelds).Select(m => m.At).ToArray();

        private static List<Shown> All()
        {
            var all = new List<Shown>();
            for (uint i = 0; ; i++)
            {
                var card = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
                if (!EnumDisplayDevices(null, i, ref card, 0)) return all;
                var monitor = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
                if (!EnumDisplayDevices(card.Name, 0, ref monitor, 1 /* its whole name */)) monitor.Id = "";
                bool on = (card.Flags & 1) != 0, handhelds = monitor.Id.Contains(DisplayDriver.MonitorMark, StringComparison.OrdinalIgnoreCase);
                var mode = Mode();
                if (on && !EnumDisplaySettings(card.Name, -1, ref mode)) on = false;
                if (!on && monitor.Id.Length == 0) continue;
                all.Add(new Shown(card.Name, handhelds, on, new MonitorPlace(monitor.Id.Length > 0 ? monitor.Id : card.Name, mode.X, mode.Y, (int)mode.Width, (int)mode.Height, (int)mode.Rate, (card.Flags & 4) != 0)));
            }
        }

        public bool MakeMain(DisplayMode mode, IReadOnlyList<MonitorPlace> others)
        {
            // Windows may still be putting it in its place, and then takes back what was set.
            for (int i = 0; i < 4; i++)
            {
                if (All().Where(m => m.Handhelds).OrderByDescending(m => m.On).FirstOrDefault() is not { } its) return false;
                Set(its.Name, 0, 0, mode, main: true);
                Put(others);
                int applied = ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
                Thread.Sleep(400);
                if (All().Any(m => m is { Handhelds: true, On: true, At: { Main: true, X: 0, Y: 0 } at } && at.Width == mode.Width && at.Height == mode.Height)) return true;
                log($"the display isn't the main one yet ({applied})");
            }
            return false;
        }

        public bool Arrange(IReadOnlyList<MonitorPlace> places)
        {
            Put(places);
            return ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero) == 0;
        }

        private static void Put(IReadOnlyList<MonitorPlace> places)
        {
            var now = All();
            // The main one first: the others' places count from it. One that Windows turned off for the handheld's display ("Second screen only") is turned on with its mode.
            foreach (var place in places.OrderByDescending(p => p.Main))
                if (now.FirstOrDefault(m => m.At.Id == place.Id) is { } monitor)
                    Set(monitor.Name, place.X, place.Y, place.Main || !monitor.On ? new DisplayMode(place.Width, place.Height, place.Rate) : null, place.Main);
        }

        /// <summary>Noted for when everything is applied at once. Without a mode it keeps its own.</summary>
        private static void Set(string name, int x, int y, DisplayMode? mode, bool main)
        {
            var to = Mode();
            (to.X, to.Y, to.Fields) = (x, y, 0x20 /* the place */);
            if (mode is { } m)
            {
                (to.Width, to.Height, to.Rate) = ((uint)m.Width, (uint)m.Height, (uint)m.Rate);
                to.Fields |= 0x80000 | 0x100000 | 0x400000;
            }
            _ = ChangeDisplaySettingsEx(name, ref to, IntPtr.Zero, 0x10000000 /* not yet */ | 1 /* kept */ | (main ? 0x10u : 0), IntPtr.Zero);
        }

        private static DeviceMode Mode() => new() { Size = (ushort)Marshal.SizeOf<DeviceMode>() };

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DisplayDevice
        {
            public int Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string About;
            public int Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
        }

        /// <summary>Windows' DEVMODE, as it is for a display.</summary>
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
            public uint Bits, Width, Height, Flags, Rate, IcmMethod, IcmIntent, Media, Dither, Reserved1, Reserved2, PanWidth, PanHeight;
        }

        [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice found, uint flags);

        [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplaySettings(string device, int mode, ref DeviceMode found);

        [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW", CharSet = CharSet.Unicode)]
        private static extern int ChangeDisplaySettingsEx(string device, ref DeviceMode mode, IntPtr window, uint flags, IntPtr parameter);

        [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW", CharSet = CharSet.Unicode)]
        private static extern int ChangeDisplaySettingsEx(string? device, IntPtr mode, IntPtr window, uint flags, IntPtr parameter);
    }
}
