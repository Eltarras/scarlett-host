using Scarlett.Services.Streaming;
using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace SetupTest
{
    /// <summary>A handheld's side of the protocol, on this PC.</summary>
    internal sealed class Handheld(string name) : IDisposable
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{HostProtocol.ApiPort}"), Timeout = TimeSpan.FromSeconds(90) };
        private readonly string _id = HostProtocol.NewId();

        public string? Token { get; private set; }

        public void Dispose() => _http.Dispose();

        public async Task<bool> PairAsync(Func<string?> readPin)
        {
            using var asked = await _http.PostAsync("/v1/pair/start", Body(new PairStartRequest { ClientId = _id, ClientName = name }));
            if (!asked.IsSuccessStatusCode || readPin() is not { } pin) return false;
            var start = JsonSerializer.Deserialize<PairStartResponse>(await asked.Content.ReadAsStringAsync(), Json)!;
            using var exchange = HostProtocol.Exchange(pin, start.PairingId, start.HostId, _id);
            if (exchange.Finish(Convert.FromBase64String(start.HostShare), first: false) is not { } secret) return false;
            using var done = await _http.PostAsync("/v1/pair/finish",
                Body(new PairFinishRequest { PairingId = start.PairingId, ClientShare = Convert.ToBase64String(exchange.Share), Proof = HostProtocol.ClientProof(secret, start.PairingId) }));
            if (!done.IsSuccessStatusCode || JsonSerializer.Deserialize<PairFinishResponse>(await done.Content.ReadAsStringAsync(), Json)!.Proof != HostProtocol.HostProof(secret, start.PairingId)) return false;
            Token = HostProtocol.Token(secret, start.PairingId);
            return true;
        }

        /// <summary>A signed request's answer.</summary>
        public async Task<(int Status, string Text)> AskAsync(HttpMethod method, string path, object? body = null)
        {
            var bytes = body == null ? null : JsonSerializer.SerializeToUtf8Bytes(body, Json);
            long time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nonce = HostProtocol.NewNonce();
            using var request = new HttpRequestMessage(method, path);
            if (bytes != null) request.Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };
            request.Headers.Add(HostProtocol.ClientHeader, _id);
            request.Headers.Add(HostProtocol.TimeHeader, time.ToString());
            request.Headers.Add(HostProtocol.NonceHeader, nonce);
            request.Headers.Add(HostProtocol.SignatureHeader, HostProtocol.SignRequest(Token!, method.Method, path, time, nonce, bytes));
            using var response = await _http.SendAsync(request);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        private static StringContent Body(object what) => new(JsonSerializer.Serialize(what, Json), Encoding.UTF8, "application/json");
    }
}
