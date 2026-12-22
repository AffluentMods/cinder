using System.Collections.Concurrent;
using System.Text.Json;

namespace Cinder.AI.Mcp;

/// <summary>
/// Newline-delimited JSON-RPC over a pair of text streams. Requests run side by side, so a
/// ping is answered and a cancellation is heard while an approval card is still waiting for the
/// examiner. Used by the headless server and by the proxy to a running window.
/// </summary>
public static class JsonRpcStdioLoop
{
    /// <summary>
    /// Reads until end of input or cancellation, handing each line to <paramref name="handle"/>
    /// and writing back whatever it returns. Requests still running at end of input are allowed
    /// to finish: a client that pipes its requests in and closes the pipe still gets its answers.
    /// </summary>
    public static async Task RunAsync(
        TextReader input, TextWriter output, Func<string, CancellationToken, Task<string?>> handle, CancellationToken ct)
    {
        using var writeLock = new SemaphoreSlim(1, 1);
        var running = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
        var tasks = new List<Task>();
        while (!ct.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }
            var (id, cancels) = Peek(line);
            if (cancels is not null)
            {
                if (running.TryGetValue(cancels, out var target))
                {
                    try { await target.CancelAsync().ConfigureAwait(false); }
                    catch (ObjectDisposedException) { /* it finished in the meantime */ }
                }
                continue;
            }
            tasks.RemoveAll(t => t.IsCompleted);
            tasks.Add(HandleOneAsync(line, id));
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);

        async Task HandleOneAsync(string line, string? id)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tracked = id is not null && running.TryAdd(id, cts);
            try
            {
                // Off the reading loop, or a handler that works before its first await blocks it.
                var reply = await Task.Run(() => handle(line, cts.Token), CancellationToken.None).ConfigureAwait(false);
                if (reply is null || cts.IsCancellationRequested)
                {
                    return;   // the protocol wants no answer to a cancelled request
                }
                await writeLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await output.WriteLineAsync(reply.AsMemory(), ct).ConfigureAwait(false);
                    await output.FlushAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    writeLock.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // Withdrawn by the client, or the process is stopping.
            }
            finally
            {
                if (tracked)
                {
                    running.TryRemove(id!, out _);
                }
            }
        }
    }

    /// <summary>The request's id, and the id it cancels when it is a cancellation.</summary>
    internal static (string? Id, string? Cancels) Peek(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }
            if (root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String
                && m.GetString() == "notifications/cancelled"
                && root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
                && p.TryGetProperty("requestId", out var target))
            {
                return (null, target.GetRawText());
            }
            return (root.TryGetProperty("id", out var id) ? id.GetRawText() : null, null);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }
}
