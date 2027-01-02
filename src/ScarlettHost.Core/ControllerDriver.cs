namespace ScarlettHost
{
    /// <summary>
    /// The release of ViGEmBus that Scarlett Host installs (github.com/nefarius/ViGEmBus, BSD-3-Clause): the driver Sunshine
    /// plays the handheld's controller through, which Sunshine doesn't bring. It is the last one; its maker has retired it.
    /// </summary>
    public static class ControllerDriver
    {
        public const string Version = "1.22.0";

        /// <summary>One installer for every processor.</summary>
        public const string InstallerUrl = $"https://github.com/nefarius/ViGEmBus/releases/download/v{Version}/ViGEmBus_{Version}_x64_x86_arm64.exe";

        /// <summary>GitHub's API gives none for a release this old: of the file itself, and the same as in Microsoft's winget-pkgs (ViGEm.ViGEmBus).</summary>
        public const string Sha256 = "89220a7865076b342892f98865f3499fb7c4cfd673159e89d352c360fd014c6a";

        /// <summary>How the name on its signature starts.</summary>
        public const string Signer = "CN=Nefarius Software Solutions e.U.,";

        /// <summary>It has 6 MB: a download that goes on past this isn't it.</summary>
        public const long MaxBytes = 20L * 1024 * 1024;

        /// <summary>The driver's file, in Windows' system folder.</summary>
        public const string DriverFile = @"drivers\ViGEmBus.sys";
    }
}
