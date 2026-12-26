using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScarlettHost
{
    /// <summary>
    /// Sets up Sunshine, which streams this PC's picture to Moonlight on the handheld. Not installed: the pinned release is
    /// downloaded, checked, and installed with one administrator approval (<see cref="ElevatedScripts.InstallSunshine"/>),
    /// with an API login Scarlett Host makes and keeps. Already installed (by the player): they sign in once with the login
    /// they gave Sunshine, so Scarlett Host can pair handhelds with it.
    /// </summary>
    internal static class SunshineSetup
    {
        public enum Result { Ready, Declined, Failed }

        private static bool IsArm => RuntimeInformation.OSArchitecture == Architecture.Arm64;

        public static async Task<Result> RunAsync(HostState state, WindowsPc pc, string folder, Action<string> say, Action<string> log)
        {
            using (var existing = pc.Sunshine())
                if (existing != null && await existing.SignedInAsync(CancellationToken.None) == true) return Result.Ready;
            if (WindowsPc.SunshinePath() != null) return AskForLogin(state, log);

            var msi = Path.Combine(folder, $"Sunshine-{Guid.NewGuid():N}.msi");
            try
            {
                say("Downloading Sunshine…");
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15), MaxResponseContentBufferSize = SunshineRelease.MaxBytes };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("ScarlettHost/1.0");
                var bytes = await http.GetByteArrayAsync(SunshineRelease.InstallerUrl(IsArm));
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(SunshineRelease.Sha256(IsArm), StringComparison.OrdinalIgnoreCase))
                {
                    log("Sunshine's download isn't the release Scarlett Host expects: not installed");
                    return Result.Failed;
                }
                await File.WriteAllBytesAsync(msi, bytes);

                // On the command line for a moment, where other programs could see it: replaced as soon as Sunshine answers.
                var first = SunshineRelease.NewPassword();
                say("Installing Sunshine (approve the administrator prompt)…");
                if (await ElevatedAsync(ElevatedScripts.InstallSunshine(msi, SunshineRelease.Sha256(IsArm), SunshineRelease.User, first)) is not { } exit)
                {
                    log("Sunshine: administrator approval declined");
                    return Result.Declined;
                }
                if (exit != 0) log($"Sunshine: the installation ended with {exit}");
                if (exit is not (0 or ElevatedScripts.ServiceExit)) return Result.Failed;

                // Its service takes a moment to answer.
                for (int i = 0; i < 30; i++)
                {
                    if (await TakeLoginAsync(state, SunshineRelease.User, first) == true)
                    {
                        var next = SunshineRelease.NewPassword();
                        using (var sunshine = pc.Sunshine()!)
                            if (!await sunshine.SetPasswordAsync(SunshineRelease.User, first, next, CancellationToken.None))
                            {
                                log("Sunshine is installed, but didn't take its lasting password");
                                return Result.Failed;
                            }
                        state.SetSunshineLogin(SunshineRelease.User, next, state.Config.SunshineCertificate!);
                        log($"Sunshine {SunshineRelease.Version} is installed and set up");
                        return Result.Ready;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1.5));
                }
                log("Sunshine is installed, but its API doesn't answer");
                return Result.Failed;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                log($"Sunshine: {ex.GetType().Name}");
                return Result.Failed;
            }
            finally
            {
                try { File.Delete(msi); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        /// <summary>
        /// Tries a login on the Sunshine of this PC and keeps it, with the certificate Sunshine showed, when it is right.
        /// Null: Sunshine doesn't answer.
        /// </summary>
        public static async Task<bool?> TakeLoginAsync(HostState state, string user, string password)
        {
            string? certificate = null;
            using var client = new SunshineClient(SunshineClient.Local(null, seen => certificate = seen), user, password, WindowsPc.SunshineApi);
            var signedIn = await client.SignedInAsync(CancellationToken.None);
            if (signedIn == true && certificate != null) state.SetSunshineLogin(user, password, certificate);
            return signedIn;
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

        /// <summary>Sunshine installed by the player: their login for its web interface, checked against Sunshine before it is kept.</summary>
        private static Result AskForLogin(HostState state, Action<string> log)
        {
            using var form = new LoginForm();
            while (form.ShowDialog() == DialogResult.OK)
            {
                // Off the window thread: waiting on it here would block the reply the check needs.
                switch (Task.Run(() => TakeLoginAsync(state, form.User, form.Password)).GetAwaiter().GetResult())
                {
                    case true:
                        log("Sunshine: signed in with the player's login");
                        return Result.Ready;
                    case false:
                        MessageBox.Show("Sunshine didn't accept that login. Use the one you sign in to Sunshine's web page with.", "Scarlett Host",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        break;
                    default:
                        MessageBox.Show("Sunshine doesn't answer. Check that it is running, then try again.", "Scarlett Host", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        break;
                }
            }
            return Result.Declined;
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
                AcceptButton = ok;
                Controls.Add(layout);
                ResumeLayout(performLayout: false);
                PerformLayout();
            }
        }
    }
}
