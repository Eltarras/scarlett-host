namespace ScarlettHost
{
    /// <summary>
    /// The release of Virtual Display Driver that Scarlett Host installs (github.com/VirtualDrivers/Virtual-Display-Driver, MIT),
    /// with which a handheld gets a display of its own: the same one Scarlett has. And the names of what is set up around it.
    /// </summary>
    public static class DisplayDriver
    {
        public const string Version = "26.12.3";

        public static string DownloadUrl(bool arm) =>
            $"https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/download/{Version}/VirtualDisplayDriver-{(arm ? "ARM64" : "x64")}.Driver.Only.zip";

        /// <summary>As GitHub's API gives it for the release's file.</summary>
        public static string Sha256(bool arm) => arm
            ? "7cab01391c58219fd37d04d01114a1f9b55241c321b3b0b074ffbaa3868c2274"
            : "9238068c6288e05445381e7bfb111d71e1a554d44f5f9293d5156d181c83c066";

        /// <summary>It has 190 KB: a download that goes on past this isn't it.</summary>
        public const long MaxBytes = 4L * 1024 * 1024;

        /// <summary>The certificate its catalog is signed with (CN=SignPath Foundation), by its thumbprint.</summary>
        public const string Signer = "3CF8CF26D8BA266C3A483AB7D26D4A818E317D76";

        /// <summary>Its settings file is in the folder this value names, one for the whole PC. That is why only one program can use the driver.</summary>
        public const string SettingsKey = @"SOFTWARE\MikeTheTech\VirtualDisplayDriver", SettingsValue = "VDDPATH", SettingsFile = "vdd_settings.xml";

        /// <summary>The device the helper makes, which is only there while it runs; and what a program that installs the driver for good calls its own.</summary>
        public const string Device = @"SWD\ScarlettHost\Display", OthersDevice = @"Root\MttVDD";

        /// <summary>A part of its monitor's name in Windows.</summary>
        public const string MonitorMark = "#MTT1337#";

        /// <summary>
        /// What Sunshine calls that monitor ("device_id"). Sunshine makes it from the monitor's own data and from where it hangs,
        /// which are the same on every PC: the driver always shows the same monitor, and the helper always makes the same device.
        /// </summary>
        public const string SunshineId = "{61f5f0d5-26d6-5083-9794-55498a67e630}";

        /// <summary>The helper that holds the display (src/ScarlettHost.Display): its folder in Program Files, its file, its task and its pipe.</summary>
        public const string Folder = "Scarlett Host", Helper = "ScarlettHostDisplay.exe", Task = "Scarlett Host display", Pipe = "ScarlettHostDisplay";

        /// <summary>
        /// What was put on this PC, for the removal, where only an administrator can write: that the set-up began, the hash of
        /// the driver's .inf when this brought it into Windows, and that its signer is trusted just now.
        /// </summary>
        public const string NotesKey = @"SOFTWARE\Scarlett Host", NoteSetUp = "Display", NoteDriver = "Driver", NoteSigner = "Signer";
    }
}
