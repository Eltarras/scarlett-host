using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ScarlettHost
{
    /// <summary>
    /// Has Sunshine forget the Moonlights of handhelds that were forgotten here: until then they could still stream. What
    /// can't be done now (Sunshine isn't running) stays noted and is tried again.
    /// </summary>
    public sealed class SunshineForgets(HostState state, Func<SunshineClient?> connect, Action<string> log)
    {
        private readonly SemaphoreSlim _one = new(1, 1);

        /// <summary>
        /// One at a time: it is asked for when a handheld is forgotten and when everything is removed, and that is the same
        /// moment. Two at once would each take what the other has already unpaired for Sunshine's refusal.
        /// </summary>
        public async Task RunAsync()
        {
            await _one.WaitAsync();
            try
            {
                foreach (var tag in state.EngineForgets)
                {
                    using var sunshine = connect();
                    if (sunshine == null) return;
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    if (!await sunshine.ForgetAsync(tag, cts.Token)) return;
                    state.EngineForgot(tag);
                    log("Sunshine forgot a handheld's Moonlight");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException) { }
            finally { _one.Release(); }
        }
    }
}
