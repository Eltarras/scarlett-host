using System;
using System.Collections.Generic;
using System.Linq;

namespace ScarlettHost
{
    /// <summary>How a line of the window stands: done; the player's turn; something went wrong; being done; up to them.</summary>
    public enum CheckState { Good, ToDo, Problem, Busy, Optional }

    /// <summary>What a line's button does. The notification area's menu offers the same ones.</summary>
    public enum HostAction
    {
        None, SetUpStreaming, StartStreaming, AllowOnNetwork, NetworkSettings, InstallController, InstallDisplay, OwnDisplay, NoOwnDisplay, BringScreensBack,
        StartWithWindows, DontStartWithWindows,
    }

    /// <summary>One line of the window: what it is about, how it stands in plain words, and at most one button.</summary>
    public sealed record HostCheck(string Title, CheckState State, string Detail, HostAction Action = HostAction.None, string? Button = null);

    /// <summary>What is so on this PC right now, as the window's lines are made from it.</summary>
    public sealed record HostFacts
    {
        /// <summary>Why nothing is heard from the network (another program has the port); null while it listens.</summary>
        public string? ListenProblem { get; init; }

        public bool SunshineInstalled { get; init; }
        public bool SunshineSignedIn { get; init; }
        /// <summary>It answers, but not to the login Scarlett Host has: it was given another, or was set up again.</summary>
        public bool SunshineRefuses { get; init; }
        /// <summary>It was installed from here, but doesn't have its lasting login yet.</summary>
        public bool SunshineUnfinished { get; init; }
        /// <summary>It answers; and it is there but doesn't answer yet, which takes it up to a minute after it starts.</summary>
        public bool SunshineRuns { get; init; }
        public bool SunshineStarting { get; init; }
        /// <summary>What setting it up is doing now, and why it didn't work the last time.</summary>
        public string? StreamingBusy { get; init; }
        public string? StreamingProblem { get; init; }

        /// <summary>Windows Firewall lets handhelds in on private networks; null when it can't be read.</summary>
        public bool? Allowed { get; init; }
        public bool PublicNetwork { get; init; }
        public string? NetworkBusy { get; init; }
        public string? NetworkProblem { get; init; }

        public bool ControllerReady { get; init; }
        /// <summary>The driver's file is here, but it doesn't run.</summary>
        public bool ControllerWaits { get; init; }
        public string? ControllerBusy { get; init; }
        public string? ControllerProblem { get; init; }
        /// <summary>How this PC stands with a handheld's display; null in a build that can't set it up (it has no helper in it).</summary>
        public DisplaySetUp? Display { get; init; }
        /// <summary>The player wants handhelds to have one; the last one couldn't be made; and whose is there now.</summary>
        public bool DisplayOn { get; init; }
        public bool DisplayLastFailed { get; init; }
        public string? DisplayFor { get; init; }
        public string? DisplayBusy { get; init; }
        public string? DisplayProblem { get; init; }
        public bool StartsWithWindows { get; init; }
        public int Handhelds { get; init; }

        public bool StreamingReady => SunshineInstalled && SunshineSignedIn && SunshineRuns && !SunshineRefuses;

        /// <summary>The same for the log, in one line, so that whoever reads it later knows how this PC stood.</summary>
        public string ForTheLog() => string.Join("; ",
            "Sunshine " + (!SunshineInstalled ? "isn't installed" : !SunshineSignedIn ? "has no login here" : SunshineRuns && SunshineRefuses ? "doesn't take the login" : SunshineRuns ? "answers" : SunshineStarting ? "is starting" : "isn't running"),
            "firewall " + (Allowed switch { true => "lets handhelds in", false => "keeps handhelds out", null => "not read" }),
            PublicNetwork ? "public network" : "private network", ControllerReady ? "controller driver" : ControllerWaits ? "controller driver doesn't run" : "no controller driver",
            Display switch { null => "no display part", DisplaySetUp.Ready => DisplayOn ? "display for handhelds" : "display for handhelds off", DisplaySetUp.Taken => "display driver taken", DisplaySetUp.AnotherChosen => "Sunshine set to a display", _ => "no display driver" },
            $"{Handhelds} paired");
    }

    /// <summary>What the window says: a line for each thing streaming needs on this PC, and one sentence over them.</summary>
    public static class HostChecks
    {
        public static IReadOnlyList<HostCheck> For(HostFacts f) =>
            f.Display == null ? [Streaming(f), Network(f), Controller(f), Startup(f)] : [Streaming(f), Network(f), Controller(f), Display(f), Startup(f)];

        private static HostCheck Streaming(HostFacts f)
        {
            const string title = "Streaming";
            if (f.StreamingBusy != null) return new(title, CheckState.Busy, f.StreamingBusy);
            if (f.SunshineInstalled && f.SunshineUnfinished)
                return new(title, f.StreamingProblem != null ? CheckState.Problem : CheckState.ToDo,
                    f.StreamingProblem ?? "Sunshine is installed, but its set-up isn't finished.", HostAction.SetUpStreaming, "Finish");
            if (f.SunshineInstalled && !f.SunshineSignedIn)
                return new(title, f.StreamingProblem != null ? CheckState.Problem : CheckState.ToDo,
                    f.StreamingProblem ?? "Sunshine is on this PC already. Sign in to it once, so that handhelds can be paired with it.", HostAction.SetUpStreaming, "Sign in…");
            if (!f.SunshineInstalled)
                return new(title, f.StreamingProblem != null ? CheckState.Problem : CheckState.ToDo,
                    f.StreamingProblem ?? Needs(!f.ControllerReady && !f.ControllerWaits, f.Display == DisplaySetUp.NotInstalled),
                    HostAction.SetUpStreaming, f.StreamingProblem != null ? "Try again" : "Set up");
            if (!f.SunshineRuns && f.SunshineStarting) return new(title, CheckState.Busy, "Sunshine is starting. That can take a minute.");
            if (!f.SunshineRuns)
                return new(title, CheckState.Problem, f.StreamingProblem ?? "Sunshine is set up but isn't running.", HostAction.StartStreaming, "Start it");
            if (f.SunshineRefuses)
                return new(title, CheckState.Problem, "Sunshine doesn't take Scarlett Host's login any more. Until you sign in again, no new handheld can stream, and a forgotten one may still.", HostAction.SetUpStreaming, "Sign in…");
            return new(title, CheckState.Good, "Sunshine is set up and running.");
        }

        private static string Needs(bool controller, bool display)
        {
            const string sunshine = "Needs Sunshine, a free program that sends this PC's picture and sound";
            const string pads = "ViGEmBus, a driver that plays the handheld's controller to games", screen = "Virtual Display Driver, which gives the handheld a display of its own size";
            return (controller, display) switch
            {
                (false, false) => $"{sunshine}. It is downloaded, checked and installed.",
                (true, true) => $"{sunshine}; {pads}; and {screen}. All three are downloaded, checked and installed.",
                _ => $"{sunshine}, and {(controller ? pads : screen)}. Both are downloaded, checked and installed.",
            };
        }

        private static HostCheck Network(HostFacts f)
        {
            const string title = "Network";
            if (f.ListenProblem != null) return new(title, CheckState.Problem, f.ListenProblem);
            if (f.NetworkBusy != null) return new(title, CheckState.Busy, f.NetworkBusy);
            if (f.NetworkProblem != null) return new(title, CheckState.Problem, f.NetworkProblem, HostAction.AllowOnNetwork, "Try again");
            if (f.Allowed == false)
                return new(title, CheckState.ToDo, "Windows Firewall isn't set for handhelds yet. They are let in from your home network only.", HostAction.AllowOnNetwork, "Allow");
            if (f.PublicNetwork)
                return new(title, CheckState.ToDo, "Windows counts this network as public, which keeps handhelds out. If it is your home network, set it to private.",
                    HostAction.NetworkSettings, "Open settings");
            return f.Allowed == null
                ? new(title, CheckState.Optional, "Windows didn't say whether its firewall lets handhelds in.", HostAction.AllowOnNetwork, "Allow")
                : new(title, CheckState.Good, "Handhelds on your home network can reach this PC.");
        }

        private static HostCheck Controller(HostFacts f)
        {
            const string title = "Controller";
            if (f.ControllerBusy != null) return new(title, CheckState.Busy, f.ControllerBusy);
            if (f.ControllerReady) return new(title, CheckState.Good, "The controller driver is installed.");
            if (f.ControllerWaits)
                return new(title, CheckState.ToDo, "The controller driver is installed, but doesn't run yet. Restart this PC. If this stays, uninstall ViGEm Bus Driver in Windows' Settings → Apps, and install it here again.");
            // Not a step of its own: it comes with Sunshine.
            if (!f.SunshineInstalled) return new(title, CheckState.Optional, "The controller driver (ViGEmBus) is installed along with Sunshine. It is free and signed, but no longer developed.");
            return f.ControllerProblem != null ? new(title, CheckState.Problem, f.ControllerProblem, HostAction.InstallController, "Try again")
                : new(title, CheckState.ToDo, "Games on this PC need a driver, ViGEmBus, to see the handheld's controller. It is free and signed, but no longer developed. It is downloaded, checked and installed.",
                    HostAction.InstallController, "Install");
        }

        private static HostCheck Display(HostFacts f)
        {
            const string title = "Display";
            if (f.DisplayFor != null)
                return new(title, CheckState.Good, $"{f.DisplayFor} streams on a display of its own. It is the main one until the stream is over.", HostAction.BringScreensBack, "Bring my screens back");
            if (f.DisplayBusy != null) return new(title, CheckState.Busy, f.DisplayBusy);
            switch (f.Display)
            {
                case DisplaySetUp.Taken:
                    return new(title, CheckState.Optional, "Another program on this PC uses the display driver, which can serve only one. So handhelds stream your normal screen.");
                case DisplaySetUp.AnotherChosen:
                    return new(title, CheckState.Optional, "Sunshine is set to stream a display you chose (Output Name on its web page), so handhelds stream that one.");
                case DisplaySetUp.NotInstalled when !f.SunshineInstalled:
                    return new(title, CheckState.Optional, "A handheld gets a display of its own size while it streams. What that needs is installed along with Sunshine.");
                case DisplaySetUp.NotInstalled when f.DisplayProblem != null:
                    return new(title, CheckState.Problem, f.DisplayProblem, HostAction.InstallDisplay, "Try again");
                case DisplaySetUp.NotInstalled:
                    return new(title, CheckState.Optional, "Handhelds stream your normal screen. With Virtual Display Driver, each gets a display of its own size while it streams. It is free and signed. It is downloaded, checked and installed.",
                        HostAction.InstallDisplay, "Install");
            }
            if (!f.DisplayOn) return new(title, CheckState.Optional, "Off: handhelds stream your normal screen.", HostAction.OwnDisplay, "Turn on");
            return f.DisplayLastFailed
                ? new(title, CheckState.Problem, "The last handheld couldn't get a display of its own, so your normal screen was streamed. Restart this PC if that happens again; the log has more.", HostAction.NoOwnDisplay, "Turn off")
                : new(title, CheckState.Good, "A handheld gets a display of its own size while it streams. Afterwards your screens are as before.", HostAction.NoOwnDisplay, "Turn off");
        }

        private static HostCheck Startup(HostFacts f) => f.StartsWithWindows
            ? new("Start with Windows", CheckState.Good, "Scarlett Host starts quietly when you sign in.", HostAction.DontStartWithWindows, "Turn off")
            : new("Start with Windows", CheckState.Optional, "Off: handhelds find this PC only after you open Scarlett Host.", HostAction.StartWithWindows, "Turn on");

        /// <summary>The sentence over the lines: what is in the way, how much is left, or that it is ready.</summary>
        public static string Headline(HostFacts f)
        {
            if (f.ListenProblem != null) return "Handhelds can't reach this PC.";
            var checks = For(f);
            if (checks.Any(c => c.State == CheckState.Problem)) return "Something needs a look.";
            int left = checks.Count(c => c.State is CheckState.ToDo or CheckState.Busy);
            return left switch
            {
                1 => "Almost ready: one step left.",
                > 1 => $"Not ready yet: {left} steps left.",
                _ => f.Handhelds == 0 ? "Ready. Pair a handheld to start playing." : "Ready to stream.",
            };
        }
    }

    /// <summary>One of Windows Firewall's rules, as far as it matters here. Protocol and profiles are Windows' own numbers.</summary>
    public sealed record FirewallRule(string Name, string? Program, bool Allows, bool Enabled, bool Inbound, int Protocol, string? Ports, int Profiles)
    {
        public const int Tcp = 6, Udp = 17, Any = 256, Private = 2;

        /// <summary>
        /// Whether these rules let handhelds reach the API and the search, and nobody else: by the rules Scarlett Host adds.
        /// A rule from Windows' own question about <paramref name="program"/> isn't enough, whatever was answered: one that
        /// blocks wins over those, and one that allows lets in every address, maybe on public networks too. Allow replaces both.
        /// </summary>
        public static bool LetsHandheldsIn(IEnumerable<FirewallRule> rules, string program, int apiPort, int searchPort)
        {
            bool api = false, search = false;
            foreach (var rule in rules.Where(r => r.Enabled && r.Inbound))
            {
                if (rule.Name != ElevatedScripts.FirewallRule)
                {
                    if (string.Equals(rule.Program, program, StringComparison.OrdinalIgnoreCase)) return false;
                    continue;
                }
                if ((rule.Profiles & Private) == 0) continue;
                bool toApi = rule.Protocol is Tcp or Any && Covers(rule.Ports, apiPort), toSearch = rule.Protocol is Udp or Any && Covers(rule.Ports, searchPort);
                if (!rule.Allows && (toApi || toSearch)) return false;
                api |= toApi;
                search |= toSearch;
            }
            return api && search;
        }

        /// <summary>"*", "47631", "80,47000-48000".</summary>
        private static bool Covers(string? ports, int port) => string.IsNullOrEmpty(ports) || ports.Split(',').Any(part =>
        {
            var ends = part.Trim().Split('-');
            return ends[0] == "*" || (int.TryParse(ends[0], out int from) && int.TryParse(ends[^1], out int to) && port >= from && port <= to);
        });
    }
}
