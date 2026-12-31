using Scarlett.Services.Streaming;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;

namespace ScarlettHost
{
    public enum PairStart { Started, NotARequest, Busy, TooMany }

    public enum PairOutcome { Paired, WrongPin, Unknown }

    /// <summary>
    /// The host's half of pairing (<see cref="HostProtocol"/>): a handheld asks, the host makes a PIN and shows it
    /// (<see cref="PinShown"/>), and the handheld finishes with a proof that it was given the PIN.
    /// <para>
    /// Anyone on the network can ask, so asking is worth little: one pairing at a time, for <see cref="Lifetime"/>, with
    /// <see cref="Attempts"/> tries; an address and the network as a whole can only ask so often, and after
    /// <see cref="WrongLimit"/> wrong PINs no pairing starts until the hour is over or the player allows it again. Closing the
    /// PIN's window ends the pairing and keeps that address out for a while. So a PIN window can't be made to pop up without
    /// end, and guessing gets <see cref="WrongLimit"/> of a million PINs an hour.
    /// </para>
    /// </summary>
    public sealed class PairingManager
    {
        public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(3), Window = TimeSpan.FromMinutes(10), WrongWindow = TimeSpan.FromHours(1);
        public const int Attempts = 3, StartsPerAddress = 5, StartsInAll = 10, WrongLimit = 9;

        private sealed class Waiting
        {
            public required string Id, ClientId, ClientName;
            public required IPAddress From;
            public required PinExchange Exchange;
            public required DateTimeOffset Expires;
            public int Wrong;
        }

        private readonly HostState _state;
        private readonly Func<DateTimeOffset> _now;
        private readonly Func<string> _newPin;
        private readonly object _gate = new();
        private readonly List<(DateTimeOffset At, IPAddress From)> _starts = new();
        private readonly List<DateTimeOffset> _wrong = new();
        private readonly Dictionary<IPAddress, DateTimeOffset> _refused = new();
        private Waiting? _waiting;

        /// <summary>A PIN to show: the pairing it is for, the handheld's name, the PIN.</summary>
        public event Action<string, string, string>? PinShown;

        /// <summary>A pairing ended (paired, or given up): the PIN can go.</summary>
        public event Action<string>? PinDone;

        public PairingManager(HostState state, Func<DateTimeOffset>? now = null, Func<string>? newPin = null)
        {
            _state = state;
            _now = now ?? (() => DateTimeOffset.UtcNow);
            _newPin = newPin ?? HostProtocol.NewPin;
        }

        /// <summary>Starts a pairing, or says why not.</summary>
        public (PairStart Outcome, PairStartResponse? Answer) Start(PairStartRequest request, IPAddress from)
        {
            if (!HostProtocol.IsId(request.ClientId)) return (PairStart.NotARequest, null);
            from = Plain(from);
            string name = Clean(request.ClientName), pin, id = HostProtocol.NewId();
            string? replaced = null;
            PairStartResponse answer;
            lock (_gate)
            {
                var now = _now();
                EndIfOver(now);
                _starts.RemoveAll(s => s.At + Window <= now);
                if (TooManyWrong(now) || _refused.ContainsKey(from)
                    || _starts.Count >= StartsInAll || _starts.Count(s => s.From.Equals(from)) >= StartsPerAddress) return (PairStart.TooMany, null);
                // A handheld that starts again replaces its own pairing; another one waits until that is over.
                if (_waiting is { } old)
                {
                    if (old.ClientId != request.ClientId || !old.From.Equals(from)) return (PairStart.Busy, null);
                    replaced = old.Id;
                    old.Exchange.Dispose();
                }
                _starts.Add((now, from));
                pin = _newPin();
                var exchange = HostProtocol.Exchange(pin, id, _state.Config.HostId, request.ClientId);
                _waiting = new Waiting { Id = id, ClientId = request.ClientId, ClientName = name, From = from, Exchange = exchange, Expires = now + Lifetime };
                answer = new PairStartResponse { PairingId = id, HostId = _state.Config.HostId, HostShare = Convert.ToBase64String(exchange.Share) };
            }
            if (replaced != null) PinDone?.Invoke(replaced);
            PinShown?.Invoke(id, name, pin);
            return (PairStart.Started, answer);
        }

        /// <summary>
        /// Finishes a pairing: the handheld's proof checked against the PIN; when it matches, the host's proof back. A try
        /// counts before it is looked at, whatever it holds. Tries left: for the answer to a wrong PIN.
        /// </summary>
        public (PairOutcome Outcome, PairFinishResponse? Answer, int TriesLeft) Finish(PairFinishRequest request, IPAddress from)
        {
            string? ended = null;
            try
            {
                lock (_gate)
                {
                    var now = _now();
                    EndIfOver(now);
                    // The pairing's ID is a secret of whoever started it; its address has to be the same one too.
                    if (_waiting is not { } w || w.Id != request.PairingId || !w.From.Equals(Plain(from))) return (PairOutcome.Unknown, null, 0);
                    var secret = HostProtocol.FromBase64(request.ClientShare) is { } share ? w.Exchange.Finish(share, first: true) : null;
                    if (secret == null || !HostProtocol.Same(request.Proof ?? "", HostProtocol.ClientProof(secret, w.Id)))
                    {
                        _wrong.Add(now);
                        int left = TooManyWrong(now) ? 0 : Attempts - ++w.Wrong;
                        if (left <= 0) ended = End();
                        return (PairOutcome.WrongPin, null, Math.Max(0, left));
                    }
                    _state.Pair(w.ClientId, w.ClientName, HostProtocol.Token(secret, w.Id), now);
                    var proof = HostProtocol.HostProof(secret, w.Id);
                    CryptographicOperations.ZeroMemory(secret);
                    ended = End();
                    return (PairOutcome.Paired, new PairFinishResponse { Proof = proof }, 0);
                }
            }
            finally { if (ended != null) PinDone?.Invoke(ended); }
        }

        /// <summary>The player closed the PIN's window: the pairing is over, and its address can't start another for a while.</summary>
        public void Refuse(string pairingId)
        {
            lock (_gate)
            {
                if (_waiting?.Id != pairingId) return;
                _refused[_waiting.From] = _now() + Window;
                End();
            }
            PinDone?.Invoke(pairingId);
        }

        /// <summary>No pairing starts now: too many wrong PINs, one the player refused, or too many that were asked for.</summary>
        public bool Paused
        {
            get
            {
                lock (_gate)
                {
                    var now = _now();
                    EndIfOver(now);
                    _starts.RemoveAll(s => s.At + Window <= now);
                    return TooManyWrong(now) || _refused.Count > 0 || _starts.Count >= StartsInAll;
                }
            }
        }

        /// <summary>The player lets handhelds pair again.</summary>
        public void AllowAgain()
        {
            lock (_gate) { _wrong.Clear(); _refused.Clear(); _starts.Clear(); }
        }

        /// <summary>Ends a pairing that is over by the clock. The tray calls it now and then, so that its PIN goes too.</summary>
        public void Tidy()
        {
            string? ended;
            lock (_gate) ended = EndIfOver(_now(), tell: false);
            if (ended != null) PinDone?.Invoke(ended);
        }

        private string? EndIfOver(DateTimeOffset now, bool tell = true)
        {
            foreach (var address in _refused.Where(r => r.Value <= now).Select(r => r.Key).ToArray()) _refused.Remove(address);
            if (_waiting is not { } w || w.Expires > now) return null;
            var ended = End();
            // Its window closes on its own thread, so this can be said with the lock held.
            if (tell) PinDone?.Invoke(ended);
            return ended;
        }

        private string End()
        {
            var id = _waiting!.Id;
            _waiting.Exchange.Dispose();
            _waiting = null;
            return id;
        }

        private bool TooManyWrong(DateTimeOffset now)
        {
            _wrong.RemoveAll(w => w + WrongWindow <= now);
            return _wrong.Count >= WrongLimit;
        }

        private static IPAddress Plain(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

        /// <summary>A name from the network, as it is shown and logged: no control characters, nothing that turns the text around.</summary>
        internal static string Clean(string? name)
        {
            var clean = new string((name ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c)
                && CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
                .Take(40).ToArray()).Trim();
            return clean.Length == 0 ? "Handheld" : clean;
        }
    }

    public enum Signed
    {
        No,
        /// <summary>Signed by a paired handheld, but not from now: its clock is off, or it is an old request sent again.</summary>
        WrongTime,
        Yes,
    }

    /// <summary>
    /// Checks signed requests against the paired handhelds' tokens. One sent again is refused: those of the last minutes are
    /// remembered, and those from before this program started aren't taken at all, as it can't remember them. When it started
    /// is reckoned by how long it has run, not by what the clock said then: Windows may put a clock right that was hours ahead
    /// when it started (another system on the same PC leaves it so), and handhelds would be refused until those hours are over.
    /// </summary>
    public sealed class RequestGuard
    {
        private readonly HostState _state;
        private readonly Func<DateTimeOffset> _now;
        private readonly Func<TimeSpan> _running;
        private readonly Dictionary<string, TimeSpan> _seen = new();
        private readonly object _gate = new();

        /// <param name="running">How long this program has run, whatever happens to the clock.</param>
        public RequestGuard(HostState state, Func<DateTimeOffset>? now = null, Func<TimeSpan>? running = null)
        {
            _state = state;
            _now = now ?? (() => DateTimeOffset.UtcNow);
            var since = System.Diagnostics.Stopwatch.StartNew();
            _running = running ?? (() => since.Elapsed);
        }

        /// <summary>Who signed the request, with the token its answer is signed with; both null when nobody did.</summary>
        public (Signed Result, PairedClient? Client, string? Token) Check(HttpRequestData r)
        {
            string? id = r.Header(HostProtocol.ClientHeader), signature = r.Header(HostProtocol.SignatureHeader), nonce = r.Header(HostProtocol.NonceHeader);
            if (id == null || signature == null || nonce is not { Length: >= 8 and <= 64 }
                || !long.TryParse(r.Header(HostProtocol.TimeHeader), NumberStyles.None, CultureInfo.InvariantCulture, out long time)
                || _state.TokenOf(id) is not { } token
                || !HostProtocol.Same(HostProtocol.SignRequest(token, r.Method, r.PathAndQuery, time, nonce, r.Body), signature)) return (Signed.No, null, null);
            var client = _state.Clients.FirstOrDefault(c => c.Id == id);
            if (client == null) return (Signed.No, null, null);
            var now = _now();
            var running = _running();
            long seconds = now.ToUnixTimeSeconds(), started = (now - running).ToUnixTimeSeconds();
            if (time < started || time < seconds - HostProtocol.Skew.TotalSeconds || time > seconds + HostProtocol.Skew.TotalSeconds) return (Signed.WrongTime, client, token);
            lock (_gate)
            {
                foreach (var old in _seen.Where(s => s.Value < running).Select(s => s.Key).ToArray()) _seen.Remove(old);
                return _seen.TryAdd(signature, running + 2 * HostProtocol.Skew + TimeSpan.FromSeconds(1)) ? (Signed.Yes, client, token) : (Signed.No, null, null);
            }
        }
    }
}
