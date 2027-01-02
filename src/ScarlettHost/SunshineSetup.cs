using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScarlettHost
{
    /// <summary>
    /// Sets up Sunshine, which streams this PC's picture to Moonlight on the handheld. Not installed: the pinned release is
    /// downloaded, checked, and installed with one administrator approval (<see cref="ElevatedScripts.InstallSunshine"/>),
    /// with an API login Scarlett Host makes and keeps, and with the controller driver (ViGEmBus) when this PC has none. Already installed (by the player): they sign in once with the login
    /// they gave Sunshine, so Scarlett Host can pair handhelds with it.
    /// </summary>
    internal static class SunshineSetup
    {
        /// <summary>
        /// How setting it up went; with neither, the player closed the sign-in. <paramref name="Driver"/> is why the controller
        /// driver isn't here though it was to be, and <paramref name="Display"/> why a handheld can't have a display of its own; neither
        /// stops the rest.
        /// </summary>
        public sealed record Outcome(bool Ready, string? Why = null, string? Driver = null, string? Display = null);

        /// <summary>How long Sunshine gets to answer once it is installed: it looks for controllers and encoders first.</summary>
        private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(100);

        private static bool IsArm => RuntimeInformation.OSArchitecture == Architecture.Arm64;

        public static async Task<Outcome> RunAsync(HostState state, WindowsPc pc, string folder, IWin32Window? owner, Action<string> say, Action<string> log, bool onlyFinish = false)
        {
            using (var existing = pc.Sunshine())
                if (state.SunshineReady && existing != null && await existing.SignedInAsync(CancellationToken.None) == true) return new(true);
            if (WindowsPc.SunshinePath() != null)
            {
                // It was installed before but didn't answer in time.
                if (state.FirstLogin() is { } waiting)
                {
                    var finished = await FinishAsync(state, waiting, say, log);
                    // Asked for a login only when Sunshine has another one: one that doesn't answer won't take that either.
                    if (finished.Ready || onlyFinish || state.FirstLogin() != null) return finished;
                }
                return await AskForLoginAsync(state, pc, owner, say, log);
            }

            string msi = Path.Combine(folder, $"Sunshine-{Guid.NewGuid():N}.msi"), driver = Path.Combine(folder, $"ViGEmBus-{Guid.NewGuid():N}.exe");
            using var parts = new DisplayFiles(folder);
            try
            {
                say("Downloading Sunshine…");
                using var http = Web();
                var bytes = await Download.ReadAsync(http, SunshineRelease.InstallerUrl(IsArm), SunshineRelease.MaxBytes, percent => say($"Downloading Sunshine… {percent} %"), CancellationToken.None);
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(SunshineRelease.Sha256(IsArm), StringComparison.OrdinalIgnoreCase))
                {
                    log("Sunshine's download isn't the release Scarlett Host expects: not installed");
                    return new(false, NotGenuine);
                }
                await File.WriteAllBytesAsync(msi, bytes);
                bool wanted = !pc.ControllerReady && !WindowsPc.DriverInstalled;
                var driverWhy = wanted ? await DownloadDriverAsync(http, driver, say, log) : null;
                bool both = wanted && driverWhy == null;

                bool screen = WindowsDisplays.Look() == DisplaySetUp.NotInstalled;
                var displayWhy = screen ? await parts.GetAsync(http, say, log) : null;
                var display = screen && displayWhy == null ? parts.Parts : null;

                // On a command line, which other programs can see and Windows may note in its event log: it isn't taken for the
                // login, and is replaced as soon as Sunshine answers (at the next start, if it doesn't in time).
                var first = SunshineRelease.NewPassword();
                say($"Installing Sunshine{(both && display != null ? " and the two drivers" : both ? " and the controller driver (ViGEmBus)" : display != null ? " and the display driver" : "")}… Windows asks for your approval first.");
                if (await ElevatedAsync(ElevatedScripts.InstallSunshine(msi, SunshineRelease.Sha256(IsArm), SunshineRelease.User, first, both ? driver : null, display)) is not { } ended)
                {
                    log("Sunshine: administrator approval declined");
                    return new(false, "Sunshine wasn't installed: Windows' question for approval was declined.");
                }
                var (exit, driverExit, displayExit) = ElevatedScripts.Read(ended);
                if (exit != 0) log($"Sunshine: the installation ended with {exit}");
                if (exit is not (0 or ElevatedScripts.ServiceExit))
                    return new(false, exit switch
                    {
                        ElevatedScripts.HashExit => NotGenuine,
                        ElevatedScripts.LoginExit => "Sunshine is installed, but couldn't be given a login. Choose Sign in, then “I don't know the login”.",
                        _ => "Sunshine's installer failed. Restart this PC, then try again.",
                    });

                if (both) driverWhy = DriverWhy(driverExit, log);
                if (display != null) displayWhy = DisplayWhy(displayExit, log);
                state.SetFirstLogin(first);
                return await FinishAsync(state, first, say, log) with { Driver = driverWhy, Display = displayWhy };
            }
            catch (InvalidDataException) { return new(false, NotGenuine); }
            catch (HttpRequestException ex)
            {
                log($"Sunshine: {ex.GetType().Name} {ex.HttpRequestError}");
                return new(false, "Sunshine couldn't be downloaded. Check this PC's internet connection, then try again.");
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                log($"Sunshine: {ex.GetType().Name}");
                return new(false, $"Sunshine couldn't be set up ({ex.Message.TrimEnd('.')}). Try again.");
            }
            finally
            {
                Delete(msi);
                Delete(driver);
            }
        }

        /// <summary>
        /// Installs the controller driver for a Sunshine that is here already, after one administrator approval. Why it didn't
        /// work, or null when it did.
        /// </summary>
        public static async Task<string?> InstallDriverAsync(string folder, Action<string> say, Action<string> log)
        {
            var driver = Path.Combine(folder, $"ViGEmBus-{Guid.NewGuid():N}.exe");
            using var parts = new DisplayFiles(folder);
            try
            {
                using var http = Web();
                if (await DownloadDriverAsync(http, driver, say, log) is { } why) return why;
                say("Installing the controller driver (ViGEmBus)… Windows asks for your approval first.");
                if (await ElevatedAsync(ElevatedScripts.InstallDriver(driver)) is { } exit) return DriverWhy(ElevatedScripts.Read(exit) is (0, var its, _) ? its : ElevatedScripts.DriverFailed, log);
                log("the controller driver: administrator approval declined");
                return "The controller driver wasn't installed: Windows' question for approval was declined.";
            }
            finally { Delete(driver); }
        }

        /// <summary>Downloads the controller driver's installer to this file and checks it. Why it isn't there, or null.</summary>
        private static async Task<string?> DownloadDriverAsync(HttpClient http, string file, Action<string> say, Action<string> log)
        {
            say("Downloading the controller driver…");
            try
            {
                var bytes = await Download.ReadAsync(http, ControllerDriver.InstallerUrl, ControllerDriver.MaxBytes, percent => say($"Downloading the controller driver… {percent} %"), CancellationToken.None);
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(ControllerDriver.Sha256, StringComparison.OrdinalIgnoreCase)) return DriverWhy(ElevatedScripts.DriverNotGenuine, log);
                await File.WriteAllBytesAsync(file, bytes);
                return null;
            }
            catch (InvalidDataException) { return DriverWhy(ElevatedScripts.DriverNotGenuine, log); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                log($"the controller driver: {ex.GetType().Name}");
                return "The controller driver couldn't be downloaded. Check this PC's internet connection, then try again.";
            }
        }

        private static string? DriverWhy(int exit, Action<string> log)
        {
            log(exit == 0 ? "the controller driver is installed" : $"the controller driver: ended with {exit}");
            return exit switch
            {
                0 => null, ElevatedScripts.DriverNotGenuine => "What was downloaded isn't the controller driver Scarlett Host expects, so it wasn't installed.",
                _ => "The controller driver's installer failed. Restart this PC, then try again.",
            };
        }

        /// <summary>
        /// Installs what a handheld's display needs for a Sunshine that is here already, after one administrator approval. Why it
        /// didn't work, or null when it did.
        /// </summary>
        public static async Task<string?> InstallDisplayAsync(string folder, Action<string> say, Action<string> log)
        {
            using var parts = new DisplayFiles(folder);
            using var http = Web();
            if (await parts.GetAsync(http, say, log) is { } why) return why;
            say("Installing the display driver… Windows asks for your approval first.");
            if (await ElevatedAsync(ElevatedScripts.InstallDisplay(parts.Parts!)) is not { } exit)
            {
                log("the display driver: administrator approval declined");
                return "The display driver wasn't installed: Windows' question for approval was declined.";
            }
            var (sunshine, _, its) = ElevatedScripts.Read(exit);
            if (sunshine == ElevatedScripts.ServiceExit) log("Sunshine didn't start again");
            return DisplayWhy(sunshine is 0 or ElevatedScripts.ServiceExit ? its : ElevatedScripts.DisplayFailed, log);
        }

        private static string? DisplayWhy(int exit, Action<string> log)
        {
            log(exit == 0 ? "what a handheld's display needs is installed" : $"the display driver: ended with {exit}");
            return exit switch
            {
                // Its line in the window says so as long as that is so.
                0 or ElevatedScripts.DisplayTaken or ElevatedScripts.DisplayAnotherChosen => null,
                ElevatedScripts.DisplayNotGenuine => "What was downloaded isn't the display driver Scarlett Host expects, so it wasn't installed.",
                _ => "The display driver couldn't be installed. Restart this PC, then try again.",
            };
        }

        /// <summary>The display driver's download and the helper from inside this program, as files for the script, which checks both again. They are gone afterwards.</summary>
        private sealed class DisplayFiles(string folder) : IDisposable
        {
            private readonly string _driver = Path.Combine(folder, $"Display-{Guid.NewGuid():N}.zip"), _helper = Path.Combine(folder, $"Display-{Guid.NewGuid():N}.exe");

            public ElevatedScripts.DisplayParts? Parts { get; private set; }

            /// <summary>Why it couldn't be had, or null.</summary>
            public async Task<string?> GetAsync(HttpClient http, Action<string> say, Action<string> log)
            {
                say("Downloading the display driver…");
                try
                {
                    var bytes = await Download.ReadAsync(http, DisplayDriver.DownloadUrl(IsArm), DisplayDriver.MaxBytes, percent => say($"Downloading the display driver… {percent} %"), CancellationToken.None);
                    if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(DisplayDriver.Sha256(IsArm), StringComparison.OrdinalIgnoreCase)) return DisplayWhy(ElevatedScripts.DisplayNotGenuine, log);
                    if (WindowsDisplays.Helper() is not { } helper || WindowsIdentity.GetCurrent().User is not { } player) return DisplayWhy(ElevatedScripts.DisplayFailed, log);
                    await File.WriteAllBytesAsync(_driver, bytes);
                    await File.WriteAllBytesAsync(_helper, helper);
                    Parts = new(_driver, DisplayDriver.Sha256(IsArm), _helper, Convert.ToHexString(SHA256.HashData(helper)), player.Value);
                    return null;
                }
                catch (InvalidDataException) { return DisplayWhy(ElevatedScripts.DisplayNotGenuine, log); }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException)
                {
                    log($"the display driver: {ex.GetType().Name}");
                    return "The display driver couldn't be downloaded. Check this PC's internet connection, then try again.";
                }
            }

            public void Dispose()
            {
                Delete(_driver);
                Delete(_helper);
            }
        }

        /// <summary>For the downloads, which have limits of their own.</summary>
        private static HttpClient Web()
        {
            var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ScarlettHost/1.0");
            return http;
        }

        private static void Delete(string file)
        {
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        /// <summary>Sunshine was given a first login: waits until it answers, and swaps that for the lasting one.</summary>
        private static async Task<Outcome> FinishAsync(HostState state, string first, Action<string> say, Action<string> log)
        {
            say("Waiting for Sunshine to start. That can take a minute…");
            for (var waited = Stopwatch.StartNew(); waited.Elapsed < AnswerLimit; await Task.Delay(TimeSpan.FromSeconds(1.5)))
            {
                var (signedIn, certificate) = await TryLoginAsync(SunshineRelease.User, first);
                if (signedIn == null) continue;
                if (signedIn == false || certificate == null)
                {
                    state.SetFirstLogin(null);
                    log("Sunshine has another login than it was given here");
                    return new(false, "Sunshine has another login than Scarlett Host gave it. Sign in with that one.");
                }
                var next = SunshineRelease.NewPassword();
                using (var sunshine = new SunshineClient(SunshineClient.Local(certificate), SunshineRelease.User, first, WindowsPc.SunshineApi))
                {
                    bool took = false;
                    try { took = await sunshine.SetPasswordAsync(SunshineRelease.User, first, next, CancellationToken.None); }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
                    {
                        // Whether it took it, only trying it tells.
                        log($"Sunshine's lasting password: {ex.GetType().Name}");
                        using var again = new SunshineClient(SunshineClient.Local(certificate), SunshineRelease.User, next, WindowsPc.SunshineApi);
                        took = await again.SignedInAsync(CancellationToken.None) == true;
                    }
                    if (!took)
                    {
                        log("Sunshine didn't take its lasting password");
                        return new(false, "Sunshine didn't take its lasting password. Try again.");
                    }
                }
                state.SetSunshineLogin(SunshineRelease.User, next, certificate);
                state.SetFirstLogin(null);
                log("Sunshine is set up");
                return new(true);
            }
            log("Sunshine is installed, but its API doesn't answer");
            return new(false, "Sunshine is installed, but doesn't answer yet. Try again in a minute, or restart this PC first.");
        }

        private const string NotGenuine = "What was downloaded isn't the Sunshine release Scarlett Host expects, so it wasn't installed.";

        /// <summary>
        /// Tries a login on the Sunshine of this PC and keeps it, with the certificate Sunshine showed, when it is right.
        /// Null: Sunshine doesn't answer.
        /// </summary>
        public static async Task<bool?> TakeLoginAsync(HostState state, string user, string password)
        {
            var (signedIn, certificate) = await TryLoginAsync(user, password);
            if (signedIn == true && certificate != null) state.SetSunshineLogin(user, password, certificate);
            return signedIn;
        }

        private static async Task<(bool? SignedIn, string? Certificate)> TryLoginAsync(string user, string password)
        {
            string? certificate = null;
            using var client = new SunshineClient(SunshineClient.Local(null, seen => certificate = seen), user, password, WindowsPc.SunshineApi);
            return (await client.SignedInAsync(CancellationToken.None), certificate);
        }

        /// <summary>Runs one of <see cref="ElevatedScripts"/> after Windows' own administrator prompt; its exit code, or null when that was declined.</summary>
        public static async Task<int?> ElevatedAsync(string arguments)
        {
            var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            try
            {
                using var process = Process.Start(new ProcessStartInfo(powershell, arguments) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
                if (process == null) return null;
                await process.WaitForExitAsync();
                return process.ExitCode;
            }
            catch (Win32Exception) { return null; }
        }

        /// <summary>
        /// Sunshine installed by the player: their login for its web interface, checked against Sunshine before it is kept. Who
        /// doesn't know it can have Scarlett Host give Sunshine a new one (administrator approval).
        /// </summary>
        private static async Task<Outcome> AskForLoginAsync(HostState state, WindowsPc pc, IWin32Window? owner, Action<string> say, Action<string> log)
        {
            say("Waiting for you to sign in to Sunshine…");
            using var form = new LoginForm();
            while (form.ShowDialog(owner) is var answer && answer != DialogResult.Cancel)
            {
                if (answer == DialogResult.Retry)
                {
                    if (MessageBox.Show(owner, "Give Sunshine a new login? Scarlett Host makes one and keeps it. The old one stops working on Sunshine's web page; paired devices stay paired.\n\nWindows asks for your approval.",
                        "Scarlett Host", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) continue;
                    var first = SunshineRelease.NewPassword();
                    var exit = await ElevatedAsync(ElevatedScripts.NewSunshineLogin(SunshineRelease.User, first));
                    log($"Sunshine: a new login: {(exit == null ? "approval declined" : $"ended with {exit}")}");
                    if (exit == null) continue;
                    if (exit is not (0 or ElevatedScripts.ServiceExit)) return new(false, "Sunshine couldn't be given a new login. Uninstall it in Windows' Settings → Apps, then set it up here again.");
                    state.SetFirstLogin(first);
                    return await FinishAsync(state, first, say, log);
                }
                // Off the window thread, which stays free meanwhile.
                switch (await Task.Run(() => TakeLoginAsync(state, form.User, form.Password)))
                {
                    case true:
                        log("Sunshine: signed in with the player's login");
                        return new(true);
                    case false:
                        MessageBox.Show(owner, "Sunshine didn't accept that login. Use the one you sign in to Sunshine's web page with.", "Scarlett Host", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        break;
                    default:
                        MessageBox.Show(owner, "Sunshine doesn't answer. It can take a minute after it starts: try again then.", "Scarlett Host", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        break;
                }
            }
            return new(false);
        }

        private sealed class LoginForm : Form
        {
            private readonly TextBox _user = new() { Width = 280 }, _password = new() { Width = 280, UseSystemPasswordChar = true };

            public string User => _user.Text.Trim();
            public string Password => _password.Text;

            public LoginForm()
            {
                Text = "Scarlett Host · Sign in to Sunshine";
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MaximizeBox = MinimizeBox = false;
                StartPosition = FormStartPosition.CenterScreen;
                SuspendLayout();
                AutoScaleDimensions = new SizeF(96, 96); // what the sizes here are for
                AutoScaleMode = AutoScaleMode.Dpi;
                AutoSize = true;
                AutoSizeMode = AutoSizeMode.GrowAndShrink;
                var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(16) };
                layout.Controls.Add(new Label { Text = "Sunshine is already on this PC. Sign in with its web page's login so\nScarlett Host can pair your handhelds with it.", AutoSize = true });
                layout.Controls.Add(new Label { Text = "Username", AutoSize = true, Margin = new Padding(0, 12, 0, 0) });
                layout.Controls.Add(_user);
                layout.Controls.Add(new Label { Text = "Password", AutoSize = true });
                layout.Controls.Add(_password);
                var ok = new Button { Text = "Sign in", DialogResult = DialogResult.OK, AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
                layout.Controls.Add(ok);
                var lost = new LinkLabel { Text = "I don't know the login", AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
                lost.LinkClicked += (_, _) => DialogResult = DialogResult.Retry;
                layout.Controls.Add(lost);
                AcceptButton = ok;
                Controls.Add(layout);
                ResumeLayout(performLayout: false);
                PerformLayout();
            }
        }
    }
}
