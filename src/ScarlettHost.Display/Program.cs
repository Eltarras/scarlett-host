using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ScarlettHost.Display
{
    /// <summary>
    /// Holds a display for a handheld while it streams. Windows runs it as its own account, from a task that the player approved
    /// once (ElevatedScripts.Display) and may start without being asked again. So it takes three checked numbers and nothing
    /// else, reads no file, and writes one: the driver's settings, beside itself, where only an administrator can write.
    /// The display is there for as long as this runs: Windows takes it away when this ends, however it ends. It ends when
    /// Scarlett Host does or lets go of the pipe, and when it isn't told for a while that the handheld is still there.
    /// </summary>
    internal static unsafe class Program
    {
        /// <summary>How long Scarlett Host has to come to the pipe, and Windows to make the device.</summary>
        private const int ComeLimit = 15_000, MakeLimit = 15_000;
        /// <summary>Longer than Scarlett Host's own minute, which should come first.</summary>
        private const int WordLimit = 75_000;

        /// <summary>When something has to have happened by; <see cref="long.MaxValue"/> while nothing has to.</summary>
        private static long _due;
        private static int _made = -1;
        private static readonly ManualResetEvent Made = new(false);

        private static int Main(string[] args)
        {
            if (DisplayMode.Parse(args) is not { } mode) return 1;
            Interlocked.Exchange(ref _due, Environment.TickCount64 + ComeLimit);
            new Thread(Watch) { IsBackground = true }.Start();

            // Only this PC's own signed-in players, and only one helper: a second one doesn't get the pipe.
            void* access = null;
            fixed (char* who = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;IU)")
                if (ConvertStringSecurityDescriptorToSecurityDescriptorW(who, 1, &access, null) == 0) return 2;
            var security = new SecurityAttributes { Length = (uint)sizeof(SecurityAttributes), Descriptor = access };
            IntPtr pipe;
            fixed (char* name = @"\\.\pipe\" + DisplayDriver.Pipe)
                pipe = CreateNamedPipeW(name, 3 /* both ways */ | 0x00080000 /* the first of this name */, 8 /* no other PC */, 1, 64, 64, 0, &security);
            if (pipe == -1) return 3;
            if (ConnectNamedPipe(pipe, null) == 0 && Marshal.GetLastSystemError() != 535 /* it came before this waited */) return 4;

            Interlocked.Exchange(ref _due, Environment.TickCount64 + MakeLimit + 5000);
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, DisplayDriver.SettingsFile), mode.DriverSettings);
            IntPtr device = 0;
            int result = Make(&device);
            byte answer = result == 0 ? (byte)1 : (byte)0;
            uint moved;
            WriteFile(pipe, &answer, 1, &moved, null);
            WriteFile(pipe, (byte*)&result, 4, &moved, null);
            if (result == 0)
            {
                Interlocked.Exchange(ref _due, Environment.TickCount64 + WordLimit);
                byte word;
                while (ReadFile(pipe, &word, 1, &moved, null) != 0 && moved == 1) Interlocked.Exchange(ref _due, Environment.TickCount64 + WordLimit);
            }
            Interlocked.Exchange(ref _due, Environment.TickCount64 + 10_000);
            if (device != 0) SwDeviceClose(device);
            return result == 0 ? 0 : 5;
        }

        /// <summary>Ends this, and the display with it, when what has to happen doesn't.</summary>
        private static void Watch()
        {
            while (Environment.TickCount64 < Interlocked.Read(ref _due)) Thread.Sleep(500);
            ExitProcess(6);
        }

        /// <summary>A device that lives as long as this program, which the driver is for.</summary>
        private static int Make(IntPtr* device)
        {
            fixed (char* owner = "ScarlettHost", parent = @"HTREE\ROOT\0", instance = "Display", ids = "MttVDD\0\0", about = "Scarlett Host's display")
            {
                var info = new DeviceInfo
                {
                    Size = (uint)sizeof(DeviceInfo), Instance = instance, Hardware = ids, Compatible = ids,
                    Can = 1 /* be removed */ | 2 /* without a word */ | 8 /* needs its driver */, Description = about,
                };
                int asked = SwDeviceCreate(owner, parent, &info, 0, null, &Came, null, device);
                if (asked != 0) return asked;
            }
            return Made.WaitOne(MakeLimit) ? Volatile.Read(ref _made) : unchecked((int)0x800705B4) /* it took too long */;
        }

        [UnmanagedCallersOnly]
        private static void Came(IntPtr device, int result, void* context, char* id)
        {
            Volatile.Write(ref _made, result);
            Made.Set();
        }

        private struct DeviceInfo
        {
            public uint Size;
            public char* Instance, Hardware, Compatible;
            public Guid* Container;
            public uint Can;
            public char* Description, Place;
            public void* Security;
        }

        private struct SecurityAttributes
        {
            public uint Length;
            public void* Descriptor;
            public int Inherit;
        }

        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern int SwDeviceCreate(char* enumerator, char* parent, DeviceInfo* info, uint properties, void* property, delegate* unmanaged<IntPtr, int, void*, char*, void> came, void* context, IntPtr* device);

        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern void SwDeviceClose(IntPtr device);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern int ConvertStringSecurityDescriptorToSecurityDescriptorW(char* text, uint revision, void** descriptor, uint* size);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr CreateNamedPipeW(char* name, uint open, uint mode, uint most, uint output, uint input, uint wait, SecurityAttributes* security);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern int ConnectNamedPipe(IntPtr pipe, void* overlapped);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern int ReadFile(IntPtr file, void* into, uint most, uint* got, void* overlapped);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern int WriteFile(IntPtr file, void* from, uint length, uint* wrote, void* overlapped);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern void ExitProcess(uint code);
    }
}
