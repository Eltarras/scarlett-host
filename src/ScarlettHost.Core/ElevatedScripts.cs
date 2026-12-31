using Scarlett.Services.Streaming;
using System;
using System.Globalization;
using System.Linq;

namespace ScarlettHost
{
    /// <summary>
    /// The only things Scarlett Host does as administrator, each asked for by the player: installing Sunshine and the
    /// controller driver, starting Sunshine, and the firewall's rules. Each is a short script for Windows PowerShell on the
    /// command line itself, which the administrator prompt shows and nothing can change afterwards; there is no script file.
    /// It names every program by its full path in Windows' own folder and loads modules from there only, so nothing in a
    /// folder of the player's is run.
    /// </summary>
    public static class ElevatedScripts
    {
        /// <summary>The download isn't the one Scarlett Host checked; nothing was installed.</summary>
        public const int HashExit = 90;
        /// <summary>The installer failed; Sunshine isn't there after it; its login couldn't be set; its service didn't start.</summary>
        public const int InstallExit = 91, MissingExit = 92, LoginExit = 93, ServiceExit = 94;
        /// <summary>The controller driver isn't the one Scarlett Host checked; its installer failed; it isn't there after it.</summary>
        public const int DriverNotGenuine = 1, DriverFailed = 2, DriverMissing = 3;

        public const string FirewallRule = "Scarlett Host";

        private const string Start =
            "$ErrorActionPreference = 'Stop'; $sys = [Environment]::SystemDirectory; $files = [Environment]::GetFolderPath('ProgramFiles'); "
            + "$env:PSModulePath = $sys + '\\WindowsPowerShell\\v1.0\\Modules'; "
            // With a limit in seconds, for a program that could stop at a question nobody sees.
            + "function Run([string]$file, [string]$with, [int]$most = 0) { $i = New-Object Diagnostics.ProcessStartInfo($file, $with); $i.UseShellExecute = $false; $i.CreateNoWindow = $true; "
            + "$i.WorkingDirectory = $sys; $p = [Diagnostics.Process]::Start($i); if ($most -gt 0 -and -not $p.WaitForExit($most * 1000)) { $p.Kill(); return -1 }; $p.WaitForExit(); return $p.ExitCode }; "
            + "function Hash([string]$file) { $s = [IO.File]::OpenRead($file); try { return [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($s)).Replace('-', '') } finally { $s.Dispose() } }; "
            + "$q = [string][char]34; ";

        /// <summary>
        /// Installs Sunshine from the downloaded installer and gives its API a first login. The installer is copied to a new
        /// folder in Program Files, where only an administrator can write; that copy is checked against the pinned hash and
        /// that copy is run, so nothing can take its place in between. Sunshine's own firewall rules, which let in every
        /// network, are narrowed to the local one, and its web page to this PC; it uses the free controller driver, and doesn't ask which.
        /// With <paramref name="driver"/>, that driver's downloaded installer, it is installed too, before Sunshine starts.
        /// <see cref="Read"/> says how both went.
        /// </summary>
        public static string InstallSunshine(string msi, string sha256, string user, string firstPassword, string? driver = null)
        {
            if (sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigit)) throw new ArgumentException("Not a SHA-256.", nameof(sha256));
            if (!Plain(user) || !Plain(firstPassword)) throw new ArgumentException("The login must be letters and digits.");
            return Arguments(Start + InOwnFolder(
                $"$msi = $dir + '\\Sunshine.msi'; [IO.File]::Copy({Quote(msi)}, $msi); "
                + $"if ((Hash $msi) -ne '{sha256.ToUpperInvariant()}') {{ $code = {HashExit} }} "
                + $"elseif (@(0, 1641, 3010) -notcontains (Run ($sys + '\\msiexec.exe') ('/i ' + $q + $msi + $q + ' /qn /norestart'))) {{ $code = {InstallExit} }} "
                + $"elseif (-not [IO.File]::Exists($files + '\\Sunshine\\sunshine.exe')) {{ $code = {MissingExit} }} else {{ "
                + $"[void](Run ($sys + '\\net.exe') 'stop {SunshineRelease.ServiceName}'); "
                + "$conf = $files + '\\Sunshine\\config\\sunshine.conf'; $text = ''; if ([IO.File]::Exists($conf)) { $text = [IO.File]::ReadAllText($conf) }; "
                + Configure
                + "[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($conf)); [IO.File]::WriteAllText($conf, $text.TrimStart()); "
                + "[void](Run ($sys + '\\netsh.exe') 'advfirewall firewall set rule name=Sunshine dir=in new profile=private remoteip=localsubnet'); "
                + $"if ((Run ($files + '\\Sunshine\\sunshine.exe') '--creds {user} {firstPassword}') -ne 0) {{ $code = {LoginExit} }}; "
                // Not for a Sunshine that was told before to use only its own, paid driver.
                + (driver == null ? "" : "if ($text -notmatch '(?m)^[ \\t]*gamepad_driver[ \\t]*=[ \\t]*virtualhid') { " + Driver(driver) + "}; ")
                + $"if ((Run ($sys + '\\net.exe') 'start {SunshineRelease.ServiceName}') -ne 0 -and $code -eq 0) {{ $code = {ServiceExit} }} }} "));
        }

        /// <summary>Installs only the controller driver, for a PC that has Sunshine. Sunshine looks for it whenever a controller comes, so it isn't restarted.</summary>
        public static string InstallDriver(string installer) => Arguments(Start + InOwnFolder(Driver(installer)));

        /// <summary>
        /// How it went, from the exit code of a script that installs: one of the codes above for Sunshine, and one of the
        /// driver's. 0 is good.
        /// </summary>
        public static (int Sunshine, int Driver) Read(int exit) => exit is >= 0 and < 1000 ? (exit % 100, exit / 100) : (exit, 0);

        /// <summary>
        /// The controller driver, from its downloaded installer; <c>$drv</c> says how it went. One that is here already is left
        /// alone, whatever its version. The checked copy only unpacks, into the same folder: run on its own it would unpack to
        /// ProgramData, where any program can write. Nothing that goes wrong here stops what comes after.
        /// </summary>
        private static string Driver(string installer) =>
            $"$sysfile = $sys + '\\{ControllerDriver.DriverFile}'; if (-not [IO.File]::Exists($sysfile)) {{ try {{ "
            + $"$own = $dir + '\\driver'; [void][IO.Directory]::CreateDirectory($own); $exe = $own + '\\ViGEmBus.exe'; [IO.File]::Copy({Quote(installer)}, $exe); "
            + $"$sig = $null; if ((Hash $exe) -eq '{ControllerDriver.Sha256.ToUpperInvariant()}') {{ $sig = Get-AuthenticodeSignature -LiteralPath $exe }}; "
            + $"if ($sig -eq $null -or $sig.Status -ne 'Valid' -or -not $sig.SignerCertificate.Subject.StartsWith('{ControllerDriver.Signer}')) {{ $drv = {DriverNotGenuine} }} else {{ "
            + "[void](Run $exe ('/extract:' + $q + $own + '\\out' + $q) 120); $found = [IO.Directory]::GetFiles($own, 'ViGEmBus.x64.msi', 'AllDirectories'); "
            + $"if ($found.Length -ne 1 -or @(0, 1641, 3010) -notcontains (Run ($sys + '\\msiexec.exe') ('/i ' + $q + $found[0] + $q + ' /qn /norestart') 300)) {{ $drv = {DriverFailed} }} "
            + $"elseif (-not [IO.File]::Exists($sysfile)) {{ $drv = {DriverMissing} }} }} }} catch {{ $drv = {DriverFailed} }} }}; ";

        /// <summary>
        /// Runs this with <c>$dir</c>, a new folder in Program Files that is gone afterwards, and ends with <c>$code</c> and
        /// <c>$drv</c> as <see cref="Read"/> takes them.
        /// </summary>
        private static string InOwnFolder(string script) =>
            "$code = 0; $drv = 0; $dir = $files + '\\ScarlettHost-' + [Guid]::NewGuid().ToString('N'); [void][IO.Directory]::CreateDirectory($dir); try { " + script
            + "} finally { for ($n = 0; $n -lt 10; $n++) { try { [IO.Directory]::Delete($dir, $true); break } catch { [Threading.Thread]::Sleep(500) } } }; exit ($code + 100 * $drv)";

        /// <summary>
        /// On <c>$text</c>, its configuration, which may be left from a Sunshine that was here before: its web page is for this PC
        /// whatever was set, and the free controller driver is used unless another was chosen.
        /// </summary>
        internal const string Configure =
            "$text = [Text.RegularExpressions.Regex]::Replace($text, '(?m)^[ \\t]*origin_web_ui_allowed[ \\t]*=.*(\\r?\\n|\\z)', '').TrimEnd() + [Environment]::NewLine + 'origin_web_ui_allowed = pc' + [Environment]::NewLine; "
            + "if ($text -notmatch '(?m)^[ \\t]*gamepad_driver[ \\t]*=') { $text += 'gamepad_driver = vigembus' + [Environment]::NewLine }; ";

        /// <summary>Gives the Sunshine that is here another login for its web page and API, for a player who doesn't know the one it has.</summary>
        public static string NewSunshineLogin(string user, string password)
        {
            if (!Plain(user) || !Plain(password)) throw new ArgumentException("The login must be letters and digits.");
            return Arguments(Start + $"$code = 0; [void](Run ($sys + '\\net.exe') 'stop {SunshineRelease.ServiceName}'); "
                + $"if ((Run ($files + '\\Sunshine\\sunshine.exe') '--creds {user} {password}') -ne 0) {{ $code = {LoginExit} }}; "
                + $"if ((Run ($sys + '\\net.exe') 'start {SunshineRelease.ServiceName}') -ne 0 -and $code -eq 0) {{ $code = {ServiceExit} }}; exit $code");
        }

        /// <summary>Starts Sunshine's service, which starts with Windows but was stopped.</summary>
        public static string StartSunshine() => Arguments(Start + $"exit (Run ($sys + '\\net.exe') 'start {SunshineRelease.ServiceName}')");

        /// <summary>
        /// Lets handhelds on the local network reach the API and the search, on networks Windows counts as private. Rules for
        /// this program that Windows made itself go first: closing its own question leaves one that blocks, which would win.
        /// </summary>
        public static string AllowOnNetwork(int port, string program) => Arguments(Start + "$net = $sys + '\\netsh.exe'; " + RemoveRules(program)
            + $"$a = Run $net ('{Rule("TCP", port)}'); $b = Run $net ('{Rule("UDP", HostProtocol.DiscoveryPort)}'); exit [Math]::Max($a, $b)");

        /// <summary>Takes those rules away again.</summary>
        public static string RemoveFromFirewall(string program) => Arguments(Start + "$net = $sys + '\\netsh.exe'; " + RemoveRules(program) + "exit 0");

        private static string RemoveRules(string program) =>
            $"[void](Run $net ('advfirewall firewall delete rule name=' + $q + '{FirewallRule}' + $q)); "
            + $"[void](Run $net ('advfirewall firewall delete rule name=all program=' + $q + {Quote(program)} + $q)); ";

        private static string Rule(string protocol, int port) =>
            $"advfirewall firewall add rule name=' + $q + '{FirewallRule}' + $q + ' dir=in action=allow protocol={protocol} localport={port.ToString(CultureInfo.InvariantCulture)} profile=private remoteip=localsubnet";

        private static string Arguments(string script) => script.Contains('"')
            ? throw new ArgumentException("A script here can't hold a double quote.")
            : "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" + script + "\"";

        private static bool Plain(string text) => text.Length > 0 && text.All(char.IsAsciiLetterOrDigit);

        /// <summary>A path as PowerShell's single-quoted text, in which only the quote itself (any of its shapes) means something.</summary>
        internal static string Quote(string path)
        {
            if (path.Any(c => c == '"' || char.IsControl(c))) throw new ArgumentException("Not a path.", nameof(path));
            return "'" + string.Concat(path.Select(c => c is '\'' or '\u2018' or '\u2019' or '\u201a' or '\u201b' ? new string(c, 2) : c.ToString())) + "'";
        }
    }
}
