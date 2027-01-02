using Scarlett.Services.Streaming;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ScarlettHost
{
    /// <summary>A monitor that is on: which one, where it is on the desktop, and its mode.</summary>
    public sealed record MonitorPlace(string Id, int X, int Y, int Width, int Height, int Rate, bool Main);

    /// <summary>Where the monitors go. They keep their sizes, rates and places to each other.</summary>
    public static class DisplayLayout
    {
        /// <summary>The PC's own monitors while the handheld's display is the main one: all of them to its right, as they were to each other.</summary>
        public static IReadOnlyList<MonitorPlace> Beside(IReadOnlyList<MonitorPlace> own, DisplayMode handheld)
        {
            if (own.Count == 0) return [];
            var first = own.OrderBy(m => m.X).ThenBy(m => Math.Abs((long)m.Y)).First();
            return own.Select(m => m with { X = m.X - first.X + handheld.Width, Y = m.Y - first.Y, Main = false }).ToArray();
        }

        /// <summary>
        /// What to set so that the monitors stand as before; null when they do. Also when other ones are on now: somebody
        /// plugged or unplugged one meanwhile, and how those stand is theirs and Windows'.
        /// </summary>
        public static IReadOnlyList<MonitorPlace>? PutBack(IReadOnlyList<MonitorPlace> before, IReadOnlyList<MonitorPlace> now) =>
            before.Count == 0 || before.Count(m => m.Main) != 1 || !before.Select(m => m.Id).ToHashSet().SetEquals(now.Select(m => m.Id)) || before.ToHashSet().SetEquals(now) ? null : before;
    }

    /// <summary>Whether this PC can make a display for a handheld.</summary>
    public enum DisplaySetUp
    {
        NotInstalled,
        /// <summary>Another program has the driver, which can serve only one: it isn't touched.</summary>
        Taken,
        /// <summary>Sunshine streams a display that somebody chose in its settings, which stays so.</summary>
        AnotherChosen,
        Ready,
    }

    /// <summary>A display that is there, for as long as its helper runs.</summary>
    public interface IMadeDisplay
    {
        /// <summary>The handheld was heard from: the helper ends by itself when it isn't told so for a while.</summary>
        void StillThere();

        /// <summary>Ends the helper, and with it the display.</summary>
        void TakeAway();

        /// <summary>Done when the helper has ended, however it did.</summary>
        Task Gone { get; }
    }

    /// <summary>What the handheld's display needs from Windows.</summary>
    public interface IDisplayPc
    {
        Task<DisplaySetUp> SetUpAsync();

        /// <summary>The PC's own monitors that are on, never the handheld's display.</summary>
        IReadOnlyList<MonitorPlace> Monitors();

        /// <summary>Makes the display; null when that didn't work. Whatever came of it then is gone.</summary>
        Task<IMadeDisplay?> MakeAsync(DisplayMode mode);

        /// <summary>Makes the handheld's display the main one, at this mode, with the others there. False when it isn't afterwards.</summary>
        bool MakeMain(DisplayMode mode, IReadOnlyList<MonitorPlace> others);

        /// <summary>False when Windows didn't take it.</summary>
        bool Arrange(IReadOnlyList<MonitorPlace> places);
    }

    /// <summary>
    /// The display a handheld has of its own while it streams: made before its game starts, the main one while it is there, and
    /// gone when the stream is over, when the handheld wasn't heard from for a minute, when somebody at this PC wants their
    /// screens back, or when the helper that holds it ends. Then the monitors stand as they did before. Whenever it can't be
    /// had, the normal screen is streamed, and the answer says why.
    /// </summary>
    public sealed class HandheldDisplay
    {
        /// <summary>One handheld has it at a time.</summary>
        public sealed record Holder(string Id, string Name);

        private sealed record Session(Holder For, DisplayMode Mode, IMadeDisplay Display)
        {
            public long HeardAt;
            /// <summary>The stream it is for: another one of the same handheld's can take it over.</summary>
            public volatile string Stream = "";
        }

        private static readonly TimeSpan GoneLimit = TimeSpan.FromSeconds(5), NoteLimit = TimeSpan.FromHours(12);
        private readonly IDisplayPc _pc;
        private readonly HostState _state;
        private readonly Action<string> _log;
        private readonly Func<long> _clock;
        private readonly TimeSpan _settle;
        private readonly SemaphoreSlim _one = new(1, 1);
        private volatile Session? _session;

        /// <summary>It came or went. From any thread.</summary>
        public event Action? Changed;

        public HandheldDisplay(IDisplayPc pc, HostState state, Action<string>? log = null, Func<long>? clock = null, TimeSpan? settle = null)
        {
            _pc = pc;
            _state = state;
            _log = log ?? (_ => { });
            _clock = clock ?? (() => Environment.TickCount64);
            // Windows needs a moment after a display went, and arranges the others by itself: looked at before that, they would seem out of place.
            _settle = settle ?? TimeSpan.FromMilliseconds(700);
        }

        /// <summary>Whose display is there; null when none is.</summary>
        public Holder? For => _session?.For;

        /// <summary>The last time one was wanted it couldn't be made, which the window says.</summary>
        public bool LastFailed { get; private set; }

        public bool HeldByAnother(string clientId) => _session is { } s && s.For.Id != clientId;

        /// <summary>Has a display ready for this handheld, or says which one is streamed instead (<see cref="StreamedDisplay"/>). It never throws.</summary>
        public async Task<string> BeginAsync(PairedClient client, DisplayMode mode, string stream = "")
        {
            await _one.WaitAsync();
            try
            {
                if (!_state.Config.OwnDisplay) return StreamedDisplay.Off;
                if (_session is { } there)
                {
                    if (there.For.Id == client.Id && there.Mode == mode && !there.Display.Gone.IsCompleted)
                    {
                        there.Stream = stream;
                        Hear(there);
                        return StreamedDisplay.Own;
                    }
                    await EndAsync(there, "another one is needed");
                }
                var setUp = await _pc.SetUpAsync();
                if (setUp != DisplaySetUp.Ready)
                {
                    _log($"no display for {client.Name}: {setUp switch { DisplaySetUp.Taken => "another program uses the display driver", DisplaySetUp.AnotherChosen => "Sunshine is set to another display", _ => "it isn't installed" }}; the normal screen is streamed");
                    return setUp == DisplaySetUp.NotInstalled ? StreamedDisplay.Missing : StreamedDisplay.Failed;
                }
                if (!mode.Sensible)
                {
                    _log($"no display for {client.Name}: its screen can't be {mode}; the normal screen is streamed");
                    return StreamedDisplay.Failed;
                }
                LastFailed = !await MakeAsync(client, mode, stream);
                if (LastFailed) Changed?.Invoke();
                return LastFailed ? StreamedDisplay.Failed : StreamedDisplay.Own;
            }
            catch (Exception ex)
            {
                LastFailed = true;
                _log($"no display for {client.Name}: {ex.GetType().Name}; the normal screen is streamed");
                return StreamedDisplay.Failed;
            }
            finally { _one.Release(); }
        }

        private async Task<bool> MakeAsync(PairedClient client, DisplayMode mode, string stream)
        {
            if (Waits) PutBack();
            // Still not as they were: how they were is what counts, not how they stand now.
            var before = _state.Config.MonitorsBefore ?? _pc.Monitors();
            // Kept first: from here on this program may end at any moment.
            Note(before.ToList());
            IMadeDisplay? made = null;
            bool main = false;
            try
            {
                made = await _pc.MakeAsync(mode);
                main = made != null && _pc.MakeMain(mode, DisplayLayout.Beside(before, mode));
            }
            finally
            {
                if (!main)
                {
                    _log($"no display for {client.Name} ({mode}): {(made == null ? "it didn't come" : "it couldn't be made the main one")}; the normal screen is streamed");
                    if (made != null) await TakeAwayAsync(made);
                    PutBack(again: made != null);
                }
            }
            if (!main) return false;
            var session = new Session(new Holder(client.Id, client.Name), mode, made!) { Stream = stream };
            Hear(session);
            _session = session;
            _log($"{client.Name} has a display of its own: {mode}, beside {before.Count} of this PC's");
            _ = made!.Gone.ContinueWith(_ => EndIfAsync(s => s == session, "its helper has ended"), TaskScheduler.Default);
            Changed?.Invoke();
            return true;
        }

        /// <summary>The handheld says that it still streams. False when the display isn't its own (any more).</summary>
        public bool Heard(string clientId, string stream = "")
        {
            if (_session is not { } s || s.For.Id != clientId || s.Stream != stream || s.Display.Gone.IsCompleted) return false;
            Hear(s);
            return true;
        }

        private void Hear(Session session)
        {
            Interlocked.Exchange(ref session.HeardAt, _clock());
            session.Display.StillThere();
        }

        /// <summary>
        /// This stream of the handheld's is over, or its game didn't start; any of them without a name. One that is being made
        /// right now is waited for, and goes too.
        /// </summary>
        public Task OverAsync(string clientId, string? stream = null) => EndIfAsync(s => s.For.Id == clientId && (stream == null || s.Stream == stream), "the stream is over", wait: true);

        /// <summary>Somebody at this PC wants their screens back, or this program ends. One that is being made right now is waited for, and goes too.</summary>
        public Task BringBackAsync(string why) => EndIfAsync(_ => true, why, wait: true);

        /// <summary>The monitors couldn't be put back yet (Windows doesn't let a program while the PC is locked): <see cref="TickAsync"/> tries again.</summary>
        public bool Waits => _session == null && _state.Config.MonitorsBefore != null;

        /// <summary>Called every few seconds while it is there, or while the monitors still have to go back: a handheld that wasn't heard from for a minute is gone.</summary>
        public async Task TickAsync()
        {
            if (Waits && _one.Wait(0))
                try
                {
                    if (!Waits) return;
                    if (DateTimeOffset.UtcNow - _state.Config.MonitorsNotedAt > NoteLimit) Note(null);
                    else PutBack();
                }
                catch (Exception ex) { _log($"the monitors: {ex.GetType().Name}"); }
                finally { _one.Release(); }
            await EndIfAsync(s => _clock() - Interlocked.Read(ref s.HeardAt) >= (long)HostProtocol.StreamWordLimit.TotalMilliseconds, "the handheld wasn't heard from for a minute");
        }

        /// <summary>At a start: puts the monitors back that the last run, which was cut short, had moved.</summary>
        public async Task TidyAsync()
        {
            await _one.WaitAsync();
            try
            {
                if (_session != null || _state.Config.MonitorsBefore == null) return;
                // From long ago: how they stand now is how somebody wants them.
                if (DateTimeOffset.UtcNow - _state.Config.MonitorsNotedAt > NoteLimit)
                {
                    Note(null);
                    return;
                }
                _log("Scarlett Host ended while a handheld had a display");
                await Task.Delay(_settle);
                PutBack();
                if (Waits) Changed?.Invoke();
            }
            catch (Exception ex) { _log($"the monitors: {ex.GetType().Name}"); }
            finally { _one.Release(); }
        }

        private async Task EndIfAsync(Func<Session, bool> which, string why, bool wait = false)
        {
            if (!wait && (_session is not { } seen || !which(seen))) return;
            await _one.WaitAsync();
            try
            {
                // Looked at again: it may have been heard from, or replaced, while this waited.
                if (_session is { } s && which(s)) await EndAsync(s, why);
            }
            catch (Exception ex) { _log($"the handheld's display: {ex.GetType().Name}"); }
            finally { _one.Release(); }
        }

        private async Task EndAsync(Session session, string why)
        {
            _session = null;
            await TakeAwayAsync(session.Display);
            PutBack();
            _log($"the display of {session.For.Name} is gone: {why}");
            Changed?.Invoke();
        }

        private async Task TakeAwayAsync(IMadeDisplay display)
        {
            display.TakeAway();
            if (await Task.WhenAny(display.Gone, Task.Delay(GoneLimit)) != display.Gone) _log("the display's helper is slow to end");
            await Task.Delay(_settle);
        }

        /// <summary>
        /// The note of how they stood goes only once they do. <paramref name="again"/>: also when they seem to, because places
        /// that Windows noted but didn't take would come later.
        /// </summary>
        private void PutBack(bool again = false)
        {
            if (_state.Config.MonitorsBefore is { } before)
            {
                var now = _pc.Monitors();
                var places = DisplayLayout.PutBack(before, now) ?? (again && before.ToHashSet().SetEquals(now) ? before : null);
                if (places is { Count: > 0 })
                {
                    bool done = _pc.Arrange(places);
                    if (!done && !_waited) _log("Windows doesn't let this PC's monitors be put back now: tried again until it does");
                    _waited = !done;
                    if (!done) return;
                    _log($"put this PC's {places.Count} monitors back");
                }
            }
            _waited = false;
            Note(null);
        }
        private bool _waited;

        private void Note(List<MonitorPlace>? monitors)
        {
            _state.Config.MonitorsBefore = monitors;
            _state.Config.MonitorsNotedAt = monitors == null ? default : DateTimeOffset.UtcNow;
            _state.Save();
        }
    }
}
