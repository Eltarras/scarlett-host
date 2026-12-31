using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace ScarlettHost
{
    /// <summary>A download that says how far it is, stops at a size, and is given up when nothing comes any more.</summary>
    public static class Download
    {
        /// <exception cref="InvalidDataException">It is bigger than <paramref name="most"/>.</exception>
        /// <exception cref="IOException">Nothing came for <paramref name="stall"/>.</exception>
        public static async Task<byte[]> ReadAsync(HttpClient http, string url, long most, Action<int>? percent, CancellationToken ct, TimeSpan? stall = null)
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            long? total = response.Content.Headers.ContentLength;
            if (total > most) throw new InvalidDataException("the download is too large");
            await using var from = await response.Content.ReadAsStreamAsync(ct);
            using var to = new MemoryStream();
            var buffer = new byte[1 << 16];
            int said = -1;
            while (true)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(stall ?? TimeSpan.FromSeconds(30));
                int got;
                try { got = await from.ReadAsync(buffer, limit.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("the download stopped"); }
                if (got == 0) return to.ToArray();
                to.Write(buffer, 0, got);
                if (to.Length > most) throw new InvalidDataException("the download is too large");
                if (total is > 0 and var all && (int)(to.Length * 100 / all) is var now && now != said) percent?.Invoke(said = Math.Min(now, 100));
            }
        }
    }
}
