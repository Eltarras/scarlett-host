using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace ScarlettHost
{
    /// <summary>Opens links: in the one app they are meant for, where that is known.</summary>
    internal static class AppLink
    {
        /// <summary>Opens the link the ordinary way: in the app Windows has for it. Throws a Win32Exception when there is none.</summary>
        public static void Open(string uri) => Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose();

        /// <summary>
        /// Opens the link in this package's app, which starts for it when it isn't running. The ordinary way, with a second
        /// app that answers such links, Windows asks which one to use, on a PC nobody sits at, and nothing starts. Where
        /// Windows doesn't list the package's app for links, the ordinary way is left.
        /// </summary>
        public static void OpenIn(string packageFamily, string uri)
        {
            if (HandlerOf(packageFamily) is not { } handler) { Open(uri); return; }
            var info = new ShellExecuteInfo { Size = Marshal.SizeOf<ShellExecuteInfo>(), Mask = WithClassName | NoWindows, File = uri, Class = handler, Show = 1 };
            if (!ShellExecuteEx(ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        /// <summary>What Windows calls the package's app where it opens links ("AppX…", in the user's classes), or null.</summary>
        private static string? HandlerOf(string packageFamily)
        {
            using var classes = Registry.CurrentUser.OpenSubKey(@"Software\Classes");
            return classes?.GetSubKeyNames().Where(n => n.StartsWith("AppX", StringComparison.Ordinal)).FirstOrDefault(name =>
            {
                using var app = classes.OpenSubKey(name + @"\Application");
                if (app?.GetValue("AppUserModelID") is not string id || !id.StartsWith(packageFamily + "!", StringComparison.OrdinalIgnoreCase)) return false;
                using var open = classes.OpenSubKey(name + @"\Shell\open");
                return open?.GetValue("ContractId") as string == "Windows.Protocol";
            });
        }

        private const uint WithClassName = 0x1, NoWindows = 0x400;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShellExecuteInfo
        {
            public int Size;
            public uint Mask;
            public IntPtr Window;
            public string? Verb, File, Parameters, Folder;
            public int Show;
            public IntPtr Instance, IdList;
            public string? Class;
            public IntPtr ClassKey;
            public uint HotKey;
            public IntPtr Icon, Process;
        }

        [DllImport("shell32.dll", EntryPoint = "ShellExecuteExW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShellExecuteEx(ref ShellExecuteInfo info);
    }
}
