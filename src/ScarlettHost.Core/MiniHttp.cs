using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ScarlettHost
{
    public sealed record HttpRequestData(string Method, string PathAndQuery, IReadOnlyDictionary<string, string> Headers, byte[] Body, IPAddress Remote)
    {
        public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
    }

    public sealed record HttpResponseData(int Status, byte[] Body, string ContentType = "application/json", string? Answer = null)
    {
        public static HttpResponseData Empty(int status) => new(status, Array.Empty<byte>());
    }

    /// <summary>
    /// A small HTTP/1.1 server on a TCP port: one request per connection, a body of at most <see cref="MaxBody"/> bytes,
    /// <see cref="ReadTime"/> to send it, and only so many connections at once, in all and for one address. An address that
    /// isn't on the local network is hung up on before a byte of it is read. Enough for the host's API, and unlike Windows'
    /// HttpListener it needs no URL reservation (administrator) to listen on the network.
    /// </summary>
    public sealed class MiniHttpServer : IDisposable
    {
        public const int MaxBody = 16 * 1024, MaxHeaders = 8 * 1024, MaxConnections = 32, MaxPerAddress = 8;
        public static readonly TimeSpan ReadTime = TimeSpan.FromSeconds(10), WriteTime = TimeSpan.FromSeconds(10);

        private readonly TcpListener _listener;
        private readonly Func<HttpRequestData, Task<HttpResponseData>> _handle;
        private readonly Func<IPAddress, bool> _takes;
        private readonly CancellationTokenSource _stop = new();
        private readonly Dictionary<IPAddress, int> _open = new();
        private int _all;

        /// <param name="takes">Which addresses are answered at all; the local network's (<see cref="HostNetwork.IsLocal"/>) when left out.</param>
        public MiniHttpServer(IPAddress address, int port, Func<HttpRequestData, Task<HttpResponseData>> handle, Func<IPAddress, bool>? takes = null)
        {
            _listener = new TcpListener(address, port);
            _handle = handle;
            _takes = takes ?? HostNetwork.IsLocal;
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public void Start()
        {
            _listener.Start();
            _ = Task.Run(AcceptLoop);
        }

        private async Task AcceptLoop()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch (Exception) when (_stop.IsCancellationRequested) { return; }
                catch (SocketException)
                {
                    // Out of sockets, or the network is going: not again and again without a breath.
                    await Task.Delay(100);
                    continue;
                }
                IPAddress? remote = null;
                try { remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address; }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { } // gone again already
                if (remote == null || !_takes(remote) || !Enter(remote))
                {
                    client.Dispose();
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    try { await Serve(client, remote); }
                    finally { Leave(remote); }
                });
            }
        }

        private bool Enter(IPAddress remote)
        {
            lock (_open)
            {
                int here = _open.GetValueOrDefault(remote);
                if (_all >= MaxConnections || here >= MaxPerAddress) return false;
                _open[remote] = here + 1;
                _all++;
                return true;
            }
        }

        private void Leave(IPAddress remote)
        {
            lock (_open)
            {
                _all--;
                if (--_open[remote] <= 0) _open.Remove(remote);
            }
        }

        private async Task Serve(TcpClient client, IPAddress remote)
        {
            using (client)
                try
                {
                    var stream = client.GetStream();
                    HttpRequestData? request;
                    using (var reading = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                    {
                        reading.CancelAfter(ReadTime);
                        request = await ReadAsync(stream, remote, reading.Token);
                    }
                    // Not under a time limit here: pairing Moonlight takes a while, and its answer still has to go out.
                    var response = request == null ? HttpResponseData.Empty(400) : await _handle(request);
                    using var writing = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    writing.CancelAfter(WriteTime);
                    await WriteAsync(stream, response, writing.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        /// <summary>Reads one request; null when it isn't one this server takes (too big, malformed, a header twice).</summary>
        public static async Task<HttpRequestData?> ReadAsync(Stream stream, IPAddress remote, CancellationToken ct)
        {
            var head = new byte[MaxHeaders];
            int n = 0;
            // The head ends at the first blank line.
            while (n < 4 || head[n - 4] != '\r' || head[n - 3] != '\n' || head[n - 2] != '\r' || head[n - 1] != '\n')
            {
                if (n == MaxHeaders || await stream.ReadAsync(head.AsMemory(n, 1), ct) == 0) return null;
                n++;
            }
            var lines = Encoding.ASCII.GetString(head, 0, n - 4).Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || !first[1].StartsWith('/')) return null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines[1..])
            {
                int colon = line.IndexOf(':');
                if (colon <= 0 || !headers.TryAdd(line[..colon].Trim(), line[(colon + 1)..].Trim())) return null;
            }
            int length = 0;
            if (headers.TryGetValue("Content-Length", out var cl)
                && (!int.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out length) || length > MaxBody)) return null;
            if (headers.ContainsKey("Transfer-Encoding")) return null;
            var body = new byte[length];
            for (int read = 0; read < length;)
            {
                int got = await stream.ReadAsync(body.AsMemory(read), ct);
                if (got == 0) return null;
                read += got;
            }
            return new HttpRequestData(first[0].ToUpperInvariant(), first[1], headers, body, remote);
        }

        private static async Task WriteAsync(Stream stream, HttpResponseData response, CancellationToken ct)
        {
            var reason = response.Status switch
            {
                200 => "OK", 204 => "No Content", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden",
                404 => "Not Found", 405 => "Method Not Allowed", 409 => "Conflict", 415 => "Unsupported Media Type",
                429 => "Too Many Requests", 503 => "Service Unavailable", _ => "Error",
            };
            var head = new StringBuilder($"HTTP/1.1 {response.Status} {reason}\r\n");
            // 204 has no body, and no word about one.
            if (response.Status != 204) head.Append($"Content-Type: {response.ContentType}\r\nContent-Length: {response.Body.Length}\r\n");
            if (response.Answer != null) head.Append($"{Scarlett.Services.Streaming.HostProtocol.AnswerHeader}: {response.Answer}\r\n");
            head.Append("Connection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), ct);
            if (response.Body.Length > 0) await stream.WriteAsync(response.Body, ct);
            await stream.FlushAsync(ct);
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}
