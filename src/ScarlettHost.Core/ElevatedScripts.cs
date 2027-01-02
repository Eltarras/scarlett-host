using Scarlett.Services.Streaming;
using System;
using System.Globalization;
using System.Linq;

namespace ScarlettHost
{
    /// <summary>
    /// The only things Scarlett Host does as administrator, each asked for by the player: installing Sunshine and the
    /// two drivers, for the controller and for the handheld's display, starting Sunshine, and the firewall's rules. Each is a short script for Windows PowerShell on the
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

        /// <summary>
        /// The handheld's display: its driver or helper isn't the one Scarlett Host checked; it couldn't be installed; another
        /// program has the driver; it is installed, but Sunshine is set to another display, which stays so.
        /// </summary>
        public const int DisplayNotGenuine = 1, DisplayFailed = 2, DisplayTaken = 3, DisplayAnotherChosen = 4;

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
        /// With <paramref name="driver"/>, that driver's downloaded installer, it is installed too, before Sunshine starts, and
        /// so is what a handheld's display needs, with <paramref name="display"/>.
        /// <see cref="Read"/> says how both went.
        /// </summary>
        public static string InstallSunshine(string msi, string sha256, string user, string firstPassword, string? driver = null, DisplayParts? display = null)
        {
            if (!IsHash(sha256)) throw new ArgumentException("Not a SHA-256.", nameof(sha256));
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
                + (display == null ? "" : Display(display))
                + $"if ((Run ($sys + '\\net.exe') 'start {SunshineRelease.ServiceName}') -ne 0 -and $code -eq 0) {{ $code = {ServiceExit} }} }} "));
        }

        /// <summary>Installs only the controller driver, for a PC that has Sunshine. Sunshine looks for it whenever a controller comes, so it isn't restarted.</summary>
        public static string InstallDriver(string installer) => Arguments(Start + InOwnFolder(Driver(installer)));

        /// <summary>Installs only what a handheld's display needs, for a PC that has Sunshine, which starts anew when it has to learn of it.</summary>
        public static string InstallDisplay(DisplayParts display) => Arguments(Start + InOwnFolder(Display(display)
            + $"if ($told) {{ [void](Run ($sys + '\\net.exe') 'stop {SunshineRelease.ServiceName}'); if ((Run ($sys + '\\net.exe') 'start {SunshineRelease.ServiceName}') -ne 0) {{ $code = {ServiceExit} }} }}; "));

        /// <summary>
        /// How it went, from the exit code of a script that installs: one of the codes above for Sunshine, one for the
        /// controller driver, and one for the display. 0 is good.
        /// </summary>
        public static (int Sunshine, int Driver, int Display) Read(int exit) => exit is >= 0 and < 10000 ? (exit % 100, exit / 100 % 10, exit / 1000) : (exit, 0, 0);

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

        /// <summary>What a handheld's display is made of, downloaded and unpacked for the script, and whose streams may start its helper.</summary>
        /// <param name="Driver">The driver's downloaded archive.</param>
        /// <param name="Helper">The helper, as this Scarlett Host carries it, and its SHA-256.</param>
        /// <param name="Player">The player's Windows account, as its SID: whoever answers the administrator prompt may be another one.</param>
        public sealed record DisplayParts(string Driver, string DriverSha256, string Helper, string HelperSha256, string Player);

        /// <summary>Scarlett Host's folder in Program Files, which only the helper is in.</summary>
        private const string DisplayFolder = "$place = $files + '\\" + DisplayDriver.Folder + "'; ";
        private const string Settings = @"'HKEY_LOCAL_MACHINE\" + DisplayDriver.SettingsKey + "', '" + DisplayDriver.SettingsValue + "'";
        /// <summary>
        /// <c>Note</c> and <c>Noted</c>: what this put on the PC (<see cref="DisplayDriver.NotesKey"/>). <c>Infs</c>: the names of the drivers in Windows
        /// whose .inf has this hash; Windows keeps them as oem1.inf and so on. <c>Distrust</c>: the driver's signer is no
        /// longer trusted, when a script that was cut short left it so.
        /// </summary>
        private const string Notes =
            "$notes = 'HKEY_LOCAL_MACHINE\\" + NotesKey + "'; function Note([string]$n, $v) { [Microsoft.Win32.Registry]::SetValue($notes, $n, $v) }; function Noted([string]$n) { return [Microsoft.Win32.Registry]::GetValue($notes, $n, $null) }; "
            + "function Forget([string]$n) { $k = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('" + NotesKey + "', $true); if ($k) { $k.DeleteValue($n, $false); $k.Close() } }; "
            + "function Infs([string]$hash) { foreach ($i in [IO.Directory]::GetFiles([Environment]::GetFolderPath('Windows') + '\\INF', 'oem*.inf')) { try { if ((Hash $i) -eq $hash) { [IO.Path]::GetFileName($i) } } catch { } } }; "
            + "function Distrust { if (Noted '" + DisplayDriver.NoteSigner + "') { $t = New-Object Security.Cryptography.X509Certificates.X509Store('TrustedPublisher', 'LocalMachine'); $t.Open('ReadWrite'); "
            + "foreach ($c in @($t.Certificates.Find('FindByThumbprint', '" + DisplayDriver.Signer + "', $false))) { $t.Remove($c) }; $t.Close(); Forget '" + DisplayDriver.NoteSigner + "' } }; ";
        /// <summary>As PowerShell's text in single quotes has it.</summary>
        private const string NotesKey = DisplayDriver.NotesKey;
        private const string Scheduler = "$tasks = New-Object -ComObject Schedule.Service; $tasks.Connect(); $root = $tasks.GetFolder('\\'); ";

        /// <summary>The configuration's line that says which display Sunshine streams, as <c>$text</c> has it: only its value.</summary>
        private const string Chosen = "$chosen = [Text.RegularExpressions.Regex]::Match($text, '(?m)^[ \\t]*output_name[ \\t]*=[ \\t]*([^\\r\\n]*?)[ \\t]*\\r?$').Groups[1].Value; ";
        private const string WithoutChosen = "[Text.RegularExpressions.Regex]::Replace($text, '(?m)^[ \\t]*output_name[ \\t]*=.*(\\r?\\n|\\z)', '').TrimEnd() + [Environment]::NewLine";

        /// <summary>
        /// Sets up what a handheld's display needs; <c>$dsp</c> says how it went, and <c>$told</c> whether Sunshine's settings
        /// changed. The driver goes into Windows' driver store only: there is no display until the helper makes one. Windows
        /// takes a driver without a question of its own only from a publisher it was told to trust, so its signer is that
        /// while this runs, and not afterwards unless it was before. The helper gets a folder in Program Files and a task that runs it as
        /// Windows' own account, which the player may start and nothing else. A driver that another program brought isn't
        /// touched. Nothing that goes wrong here stops what comes after.
        /// </summary>
        private static string Display(DisplayParts parts)
        {
            if (!IsHash(parts.DriverSha256) || !IsHash(parts.HelperSha256)) throw new ArgumentException("Not a SHA-256.", nameof(parts));
            if (!parts.Player.StartsWith("S-1-", StringComparison.Ordinal) || parts.Player.Length > 184 || !parts.Player[4..].All(c => char.IsAsciiDigit(c) || c == '-')) throw new ArgumentException("Not an account.", nameof(parts));
            return "$told = $false; try { " + DisplayFolder + Notes + "Distrust; " + Taken
                + $"if ($taken) {{ $dsp = {DisplayTaken} }} else {{ $zip = $dir + '\\display.zip'; $exe = $dir + '\\{DisplayDriver.Helper}'; [IO.File]::Copy({Quote(parts.Driver)}, $zip); [IO.File]::Copy({Quote(parts.Helper)}, $exe); $sig = $null; "
                + $"if ((Hash $zip) -eq '{parts.DriverSha256.ToUpperInvariant()}' -and (Hash $exe) -eq '{parts.HelperSha256.ToUpperInvariant()}') {{ Add-Type -AssemblyName System.IO.Compression.FileSystem; "
                + "[IO.Compression.ZipFile]::ExtractToDirectory($zip, $dir + '\\display'); $sig = Get-AuthenticodeSignature -LiteralPath ($dir + '\\display\\MttVDD.cat') }; "
                + $"if ($sig -eq $null -or $sig.Status -ne 'Valid' -or $sig.SignerCertificate.Thumbprint -ne '{DisplayDriver.Signer}') {{ $dsp = {DisplayNotGenuine} }} else {{ "
                + "$store = New-Object Security.Cryptography.X509Certificates.X509Store('TrustedPublisher', 'LocalMachine'); $store.Open('ReadWrite'); "
                + $"$known = $store.Certificates.Find('FindByThumbprint', '{DisplayDriver.Signer}', $false).Count -gt 0; "
                + $"Note '{DisplayDriver.NoteSetUp}' 1; $inf = Hash ($dir + '\\display\\MttVDD.inf'); if (@(Infs $inf).Length -eq 0) {{ Note '{DisplayDriver.NoteDriver}' $inf }}; "
                + $"try {{ if (-not $known) {{ Note '{DisplayDriver.NoteSigner}' 1; $store.Add($sig.SignerCertificate) }}; $put = Run ($sys + '\\pnputil.exe') ('/add-driver ' + $q + $dir + '\\display\\MttVDD.inf' + $q) 120 }} "
                + $"finally {{ if (-not $known) {{ $store.Remove($sig.SignerCertificate); Forget '{DisplayDriver.NoteSigner}' }}; $store.Close() }}; "
                + $"if (@(0, 259, 3010) -notcontains $put) {{ $dsp = {DisplayFailed} }} else {{ " + Scheduler
                + EndHelper
                + "[void][IO.Directory]::CreateDirectory($place); "
                + $"for ($n = 0; ; $n++) {{ try {{ [IO.File]::Copy($exe, $place + '\\{DisplayDriver.Helper}', $true); break }} catch {{ if ($n -ge 10) {{ throw }}; [Threading.Thread]::Sleep(500) }} }}; "
                + $"[Microsoft.Win32.Registry]::SetValue({Settings}, $place); "
                // Players who could start it before still can: one PC, several Windows accounts. Made anew, so that it is the administrators' own whoever made one of this name.
                + $"$may = @('{parts.Player}'); try {{ foreach ($m in (New-Object Security.AccessControl.RawSecurityDescriptor($root.GetTask('{DisplayDriver.Task}').GetSecurityDescriptor(4))).DiscretionaryAcl) {{ if ($m.SecurityIdentifier.Value -match '^S-1-(5-21|12-1)-[0-9-]+$') {{ $may += $m.SecurityIdentifier.Value }} }}; $root.DeleteTask('{DisplayDriver.Task}', 0) }} catch {{ }}; "
                + "$task = $tasks.NewTask(0); $task.RegistrationInfo.Description = 'Makes the display a handheld streams from, for Scarlett Host.'; $task.Principal.UserId = 'S-1-5-18'; $task.Principal.LogonType = 5; $task.Principal.RunLevel = 1; "
                + "$set = $task.Settings; $set.AllowDemandStart = $true; $set.DisallowStartIfOnBatteries = $false; $set.StopIfGoingOnBatteries = $false; $set.ExecutionTimeLimit = 'PT0S'; $set.MultipleInstances = 2; "
                + $"$act = $task.Actions.Create(0); $act.Path = $place + '\\{DisplayDriver.Helper}'; $act.Arguments = '$(Arg0) $(Arg1) $(Arg2)'; "
                + $"[void]$root.RegisterTaskDefinition('{DisplayDriver.Task}', $task, 6, 'S-1-5-18', $null, 5, 'O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)' + [string]::Join('', @($may | Select-Object -Unique | ForEach-Object {{ '(A;;GRGX;;;' + $_ + ')' }}))); "
                + "$conf = $files + '\\Sunshine\\config\\sunshine.conf'; $text = ''; if ([IO.File]::Exists($conf)) { $text = [IO.File]::ReadAllText($conf) }; " + Chosen
                + $"if ($chosen -eq '') {{ $text = {WithoutChosen} + 'output_name = {DisplayDriver.SunshineId}' + [Environment]::NewLine; [IO.File]::WriteAllText($conf, $text.TrimStart()); $told = $true }} "
                + $"elseif ($chosen -ne '{DisplayDriver.SunshineId}') {{ $dsp = {DisplayAnotherChosen} }} }} }} }} }} catch {{ $dsp = {DisplayFailed} }}; ";
        }

        /// <summary>
        /// <c>$taken</c>: another program has the driver. Its settings are kept elsewhere, or it has a device that stays, as
        /// this one's never does. <c>WindowsDisplays.Taken</c> asks the same without an administrator.
        /// </summary>
        private const string Taken =
            "$where = [Microsoft.Win32.Registry]::GetValue(" + Settings + ", $null); $taken = -not [string]::IsNullOrEmpty($where) -and $where.TrimEnd('\\') -ne $place; "
            + "$enum = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\\CurrentControlSet\\Enum\\ROOT'); foreach ($c in $enum.GetSubKeyNames()) { foreach ($d in $enum.OpenSubKey($c).GetSubKeyNames()) { "
            + "if (@($enum.OpenSubKey($c + '\\' + $d).GetValue('HardwareID')) -contains '" + DisplayDriver.OthersDevice + "') { $taken = $true } } }; ";

        /// <summary>Ends a helper that runs, so that its file can be replaced or go.</summary>
        private const string EndHelper = "try { $root.GetTask('" + DisplayDriver.Task + "').Stop(0); [Threading.Thread]::Sleep(1500) } catch { }; ";

        /// <summary>
        /// Takes away what <see cref="Display"/> set up: the task, the folder, the settings' place and Sunshine's line when they
        /// are its own, and the driver unless another program has it. What can't go doesn't stop the rest.
        /// </summary>
        private const string RemoveDisplay =
            DisplayFolder + Notes + "if (Noted '" + DisplayDriver.NoteSetUp + "') { try { " + Taken + "} catch { $taken = $true }; try { Distrust } catch { }; "
            + "try { " + Scheduler + EndHelper + "$root.DeleteTask('" + DisplayDriver.Task + "', 0) } catch { }; "
            // Only its own value: another program may keep more there.
            + "if (-not $taken) { try { $k = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('" + DisplayDriver.SettingsKey + "', $true); if ($k) { $k.DeleteValue('" + DisplayDriver.SettingsValue + "', $false); $left = $k.ValueCount + $k.SubKeyCount; $k.Close(); "
            + "if ($left -eq 0) { [Microsoft.Win32.Registry]::LocalMachine.DeleteSubKey('" + DisplayDriver.SettingsKey + "', $false) } } } catch { }; "
            + "[void](Run ($sys + '\\pnputil.exe') ('/remove-device ' + $q + '" + DisplayDriver.Device + "' + $q) 60); "
            // Only the driver this brought. Not by Get-WindowsDriver, which would run what it puts into the player's own folder for temporary files.
            + "$inf = Noted '" + DisplayDriver.NoteDriver + "'; if ($inf) { foreach ($i in @(Infs $inf)) { [void](Run ($sys + '\\pnputil.exe') ('/delete-driver ' + $i + ' /uninstall') 120) } } }; "
            + "try { $conf = $files + '\\Sunshine\\config\\sunshine.conf'; if ([IO.File]::Exists($conf)) { $text = [IO.File]::ReadAllText($conf); " + Chosen
            + "if ($chosen -eq '" + DisplayDriver.SunshineId + "') { $text = " + WithoutChosen + "; [IO.File]::WriteAllText($conf, $text.TrimStart()) } } } catch { }; "
            // Its own two files, and the folder when nothing else is in it: somebody may keep the program itself there.
            + "foreach ($f in @('" + DisplayDriver.Helper + "', '" + DisplayDriver.SettingsFile + "')) { for ($n = 0; $n -lt 10; $n++) { try { [IO.File]::Delete($place + '\\' + $f); break } catch { [Threading.Thread]::Sleep(500) } } }; "
            + "try { [IO.Directory]::Delete($place, $false) } catch { }; [Microsoft.Win32.Registry]::LocalMachine.DeleteSubKeyTree('" + NotesKey + "', $false) }; ";

        private static bool IsHash(string text) => text.Length == 64 && text.All(char.IsAsciiHexDigit);

        /// <summary>
        /// Runs this with <c>$dir</c>, a new folder in Program Files that is gone afterwards, and ends with <c>$code</c>,
        /// <c>$drv</c> and <c>$dsp</c> as <see cref="Read"/> takes them.
        /// </summary>
        private static string InOwnFolder(string script) =>
            "$code = 0; $drv = 0; $dsp = 0; $dir = $files + '\\ScarlettHost-' + [Guid]::NewGuid().ToString('N'); [void][IO.Directory]::CreateDirectory($dir); try { " + script
            + "} finally { for ($n = 0; $n -lt 10; $n++) { try { [IO.Directory]::Delete($dir, $true); break } catch { [Threading.Thread]::Sleep(500) } } }; exit ($code + 100 * $drv + 1000 * $dsp)";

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

        /// <summary>Takes those rules away again, and with them what a handheld's display needed.</summary>
        public static string Remove(string program) => Arguments(Start + "$net = $sys + '\\netsh.exe'; " + RemoveRules(program) + RemoveDisplay + "exit 0");

        private static string RemoveRules(string program) =>
            $"[void](Run $net ('advfirewall firewall delete rule name=' + $q + '{FirewallRule}' + $q)); "
            + $"[void](Run $net ('advfirewall firewall delete rule name=all program=' + $q + {Quote(program)} + $q)); ";

        private static string Rule(string protocol, int port) =>
            $"advfirewall firewall add rule name=' + $q + '{FirewallRule}' + $q + ' dir=in action=allow protocol={protocol} localport={port.ToString(CultureInfo.InvariantCulture)} profile=private remoteip=localsubnet";

        /// <summary>Windows starts nothing with a longer command line than 32,767 characters, its own path among them.</summary>
        public const int MostCharacters = 32000;

        private static string Arguments(string script) => script.Contains('"') || script.Length > MostCharacters
            ? throw new ArgumentException("A script here can't hold a double quote, or be this long.")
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
