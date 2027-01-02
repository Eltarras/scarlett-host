using Scarlett.Services.Streaming;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ScarlettHost
{
    /// <summary>
    /// The Sunshine release Scarlett Host installs (github.com/SunshineStream/Sunshine, GPL-3.0): a pinned version whose
    /// installer is checked against its hash. Sunshine is a separate program; Scarlett Host only installs, configures and
    /// talks to it.
    /// </summary>
    public static class SunshineRelease
    {
        public const string Version = "v2026.914.233613";

        public static string InstallerUrl(bool arm) =>
            $"https://github.com/SunshineStream/Sunshine/releases/download/{Version}/Sunshine-Windows-{(arm ? "ARM64" : "AMD64")}-installer.msi";

        /// <summary>As GitHub's API gives it for the release's file.</summary>
        public static string Sha256(bool arm) => arm
            ? "1e211404b924fcf421657c71e1aaa95cf1f76e172cacf8ff8430beacc0e30e4a"
            : "1d7fed8beecd5889dc7ff14cf9f42d6d38f37c3066c13c6c2a5f4e91847e0ccf";

        /// <summary>No installer of it is bigger: a download that goes on past this isn't one.</summary>
        public const long MaxBytes = 200L * 1024 * 1024;

        /// <summary>Its web interface and API, by this PC's own address (a name could be made to point elsewhere).</summary>
        public const string ApiBase = "https://127.0.0.1:47990";

        /// <summary>Where it answers Moonlight, and where its web page and API are. It has both once it is ready.</summary>
        public const int StreamPort = 47989, ApiPort = 47990;

        public const string ServiceName = "SunshineService", User = "scarletthost";

        /// <summary>A password for Sunshine's API: letters and digits only.</summary>
        public static string NewPassword()
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
            return string.Concat(Enumerable.Range(0, 28).Select(_ => chars[RandomNumberGenerator.GetInt32(chars.Length)]));
        }
    }

    /// <summary>A pairing Sunshine is waiting on: Moonlight asked, and the PIN hasn't been given yet.</summary>
    public sealed record SunshinePending(string Id, string Name, string Address);

    /// <summary>How giving Sunshine a Moonlight's PIN went.</summary>
    public enum EnginePairing
    {
        Paired,
        /// <summary>No Moonlight asked it to pair from that address in time: it never reached Sunshine.</summary>
        NobodyAsked,
        /// <summary>Several asked from there, and whose PIN it is can't be told.</summary>
        Several,
        /// <summary>Sunshine and Moonlight didn't finish: another PIN, or they lost each other.</summary>
        Refused,
    }

    /// <summary>
    /// Sunshine's API on this PC (Basic login). Pairing Moonlight: Moonlight starts pairing with a PIN it was given, which
    /// leaves a pairing waiting in Sunshine; the PIN is then given to that pairing, and Sunshine answers once Moonlight and
    /// it have finished (or failed).
    /// </summary>
    public sealed class SunshineClient : IDisposable
    {
        private readonly HttpClient _http;

        public SunshineClient(HttpMessageHandler handler, string user, string password, string baseUrl = SunshineRelease.ApiBase)
        {
            _http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(60), MaxResponseContentBufferSize = 1024 * 1024 };
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        }

        /// <summary>
        /// The connection to it. Its certificate is its own making, so no authority vouches for it: it has to be the one that
        /// was there when Sunshine was set up (<paramref name="certificate"/>, its SHA-256), or the login isn't sent. Null, as
        /// it is set up: any, and <paramref name="seen"/> is told which. No proxy and no redirect: it is on this PC.
        /// </summary>
        public static HttpMessageHandler Local(string? certificate, Action<string>? seen = null) => new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, shown, _, _) =>
            {
                if (shown == null) return false;
                var hash = Convert.ToHexString(SHA256.HashData(shown.RawData));
                seen?.Invoke(hash);
                return certificate == null || HostProtocol.Same(certificate, hash);
            },
        };

        public void Dispose() => _http.Dispose();

        /// <summary>Whether Sunshine takes this login; null when it doesn't answer (or isn't the Sunshine that was set up).</summary>
        public async Task<bool?> SignedInAsync(CancellationToken ct)
        {
            try
            {
                using var response = await _http.GetAsync("/api/pin", ct);
                return response.IsSuccessStatusCode;
            }
            catch (HttpRequestException) { return null; }
        }

        /// <summary>Gives its API another password. True when it took it.</summary>
        public async Task<bool> SetPasswordAsync(string user, string current, string next, CancellationToken ct) =>
            await PostAsync("/api/password", new()
            {
                ["currentUsername"] = user, ["currentPassword"] = current, ["newUsername"] = user, ["newPassword"] = next, ["confirmNewPassword"] = next,
            }, ct);

        public async Task<IReadOnlyList<SunshinePending>> PendingAsync(CancellationToken ct) =>
            await ListAsync("/api/pin", "pairings", p => Text(p, "id") is { Length: > 0 } id ? new SunshinePending(id, Text(p, "name") ?? "", Text(p, "address") ?? "") : null, ct);

        /// <summary>
        /// Gives the PIN to the pairing Moonlight started from <paramref name="from"/>, waiting up to <paramref name="wait"/>
        /// for it to show. Only to one from that very address, and only while it is the only one from there: the PIN is what
        /// lets whoever has it in. <see cref="EnginePairing.Paired"/> when Sunshine says pairing finished.
        /// </summary>
        public async Task<EnginePairing> PairAsync(IPAddress from, string pin, string name, TimeSpan wait, CancellationToken ct, TimeSpan? poll = null)
        {
            if (!HostProtocol.IsEnginePin(pin)) return EnginePairing.Refused;
            var until = DateTime.UtcNow + wait;
            while (true)
            {
                var here = (await PendingAsync(ct)).Where(p => SameAddress(p.Address, from)).ToArray();
                if (here.Length > 1) return EnginePairing.Several;
                if (here.Length == 1) return await PostAsync("/api/pin", new() { ["pairing_id"] = here[0].Id, ["pin"] = pin, ["name"] = name }, ct) ? EnginePairing.Paired : EnginePairing.Refused;
                if (DateTime.UtcNow >= until) return EnginePairing.NobodyAsked;
                await Task.Delay(poll ?? TimeSpan.FromMilliseconds(500), ct);
            }
        }

        /// <summary>Sunshine has its own virtual controller driver (Virtual HID Driver, a paid one), so it doesn't need ViGEmBus.</summary>
        public async Task<bool> HasOwnPadsAsync(CancellationToken ct)
        {
            using var response = await _http.GetAsync("/api/virtual-input/status", ct);
            if (!response.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("virtualhid", out var driver)
                && driver.ValueKind == JsonValueKind.Object && driver.TryGetProperty("installed", out var installed) && installed.ValueKind == JsonValueKind.True;
        }

        /// <summary>What Sunshine says about ViGEmBus, for the log.</summary>
        public async Task<string> SeesDriverAsync(CancellationToken ct)
        {
            using var response = await _http.GetAsync("/api/virtual-input/status", ct);
            if (!response.IsSuccessStatusCode) return "Sunshine doesn't say whether it sees the controller driver";
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("vigembus", out var driver) || driver.ValueKind != JsonValueKind.Object)
                return "Sunshine doesn't say whether it sees the controller driver";
            bool Is(string name) => driver.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            return !Is("installed") ? "Sunshine doesn't see the controller driver"
                : $"Sunshine sees the controller driver{(Text(driver, "version") is { Length: > 0 } version ? " " + version : "")}{(Is("version_compatible") ? "" : ", which is too old for it")}";
        }

        /// <summary>The display Sunshine is set to stream: empty when none was chosen, null when it doesn't say.</summary>
        public async Task<string?> OutputAsync(CancellationToken ct)
        {
            using var response = await _http.GetAsync("/api/config", ct);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.ValueKind == JsonValueKind.Object ? Text(doc.RootElement, "output_name") ?? "" : null;
        }

        /// <summary>Has Sunshine forget every Moonlight whose name holds this tag (<see cref="PairedClient.EngineTag"/>). True when none is left.</summary>
        public async Task<bool> ForgetAsync(string tag, CancellationToken ct)
        {
            var named = await ListAsync("/api/clients/list", "named_certs", c => Text(c, "name")?.EndsWith($"({tag})", StringComparison.Ordinal) == true ? Text(c, "uuid") : null, ct);
            bool all = true;
            foreach (var id in named) all &= await PostAsync("/api/clients/unpair", new() { ["uuid"] = id }, ct);
            return all;
        }

        private async Task<IReadOnlyList<T>> ListAsync<T>(string path, string property, Func<JsonElement, T?> read, CancellationToken ct) where T : class
        {
            using var response = await _http.GetAsync(path, ct);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(read).OfType<T>().ToArray() : [];
        }

        private async Task<bool> PostAsync(string path, Dictionary<string, string> body, CancellationToken ct)
        {
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(path, content, ct);
            if (!response.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            // Some of its versions write true, some "true".
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("status", out var status)
                && (status.ValueKind == JsonValueKind.True || (status.ValueKind == JsonValueKind.String && status.GetString() == "true"));
        }

        private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        /// <summary>Sunshine writes an address as it saw it ("192.168.1.20", "::ffff:192.168.1.20", "[fe80::1]:12345").</summary>
        public static bool SameAddress(string written, IPAddress address)
        {
            var text = written.Trim();
            if (text.StartsWith('[') && text.IndexOf(']') is int end and > 0) text = text[1..end];
            else if (text.Count(c => c == ':') == 1) text = text[..text.IndexOf(':')];
            if (!IPAddress.TryParse(text, out var parsed)) return false;
            static IPAddress Plain(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;
            return Plain(parsed).Equals(Plain(address));
        }
    }
}
