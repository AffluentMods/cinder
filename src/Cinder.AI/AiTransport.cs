using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Cinder.AI;

/// <summary>
/// The HTTP part every provider shares: send, turn a refusal into a sentence, and read the reply
/// line by line with a limit on silence rather than on the whole answer. A long answer from a
/// slow local model is fine for as long as it keeps coming.
/// </summary>
internal sealed class AiTransport(HttpClient http, string serviceName)
{
    private const int MaxErrorChars = 600;

    /// <summary>
    /// Sends the request and yields the response's non-empty lines. Works for server-sent
    /// events, newline-delimited JSON, and a plain JSON body from a server that ignored
    /// <c>stream: true</c>.
    /// </summary>
    public async IAsyncEnumerable<string> StreamLinesAsync(
        HttpRequestMessage request, TimeSpan idleTimeout, [EnumeratorCancellation] CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(idleTimeout);
        using var response = await GuardAsync(
            () => http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token), idleTimeout, ct).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, idle.Token).ConfigureAwait(false);

        await using var stream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (true)
        {
            idle.CancelAfter(idleTimeout);
            var line = await GuardAsync(() => reader.ReadLineAsync(idle.Token).AsTask(), idleTimeout, ct).ConfigureAwait(false);
            if (line is null)
            {
                yield break;
            }
            if (line.Length > 0)
            {
                yield return line;
            }
        }
    }

    /// <summary>Sends the request and parses the whole JSON body.</summary>
    public async Task<JsonDocument> GetJsonAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        using var response = await GuardAsync(() => http.SendAsync(request, limit.Token), timeout, ct).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, limit.Token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new AiProviderException($"{serviceName} answered with something that is not JSON. Check the address.", null, ex);
        }
    }

    /// <summary>
    /// Tells the three ways a request can end early apart. The examiner pressing Stop stays a
    /// cancellation; silence and a dead connection are failures and say so.
    /// </summary>
    private async Task<T> GuardAsync<T>(Func<Task<T>> work, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new AiProviderException(
                $"{serviceName} sent nothing for {timeout.TotalSeconds:N0} seconds, so Cinder stopped waiting. " +
                "A local model can need that long to load; try again, or raise the wait in Settings.", null, ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new AiProviderException($"Could not reach {serviceName}: {(ex.InnerException ?? ex).Message}", null, ex);
        }
    }

    private async Task ThrowIfFailedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        string body;
        try
        {
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            body = "";
        }
        var status = (int)response.StatusCode;
        var hint = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => " Check the API key in Settings.",
            HttpStatusCode.NotFound => " Check the address and the model name in Settings.",
            HttpStatusCode.TooManyRequests => " The service is limiting requests; wait a little and try again.",
            HttpStatusCode.RequestEntityTooLarge => " The conversation is too long; start a new one.",
            _ => "",
        };
        var reason = ExtractError(body);
        throw new AiProviderException(
            $"{serviceName} refused the request ({status}{(reason.Length > 0 ? ": " + reason : "")}).{hint}", status);
    }

    /// <summary>The human part of an error body. Every service here nests it a little differently.</summary>
    internal static string ExtractError(string body)
    {
        var text = body.Trim();
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                root = root[0];
            }
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var error))
                {
                    text = error.ValueKind == JsonValueKind.String ? error.GetString()!
                        : error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var m) ? m.ToString()
                        : error.ToString();
                }
                else if (root.TryGetProperty("message", out var message) || root.TryGetProperty("detail", out message))
                {
                    text = message.ToString();
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: a proxy's HTML page, or plain text. HTML helps nobody.
            if (text.StartsWith('<'))
            {
                return "";
            }
        }
        text = text.ReplaceLineEndings(" ").Trim().TrimEnd('.');
        return text.Length <= MaxErrorChars ? text : text[..MaxErrorChars] + "...";
    }

    /// <summary>The payload of a server-sent event line, or null for a line that carries none.</summary>
    public static string? EventData(string line) =>
        line.StartsWith("data:", StringComparison.Ordinal) ? line[5..].TrimStart() : null;

    /// <summary>A tool's schema or arguments as JSON, or <paramref name="fallback"/> when it is not an object.</summary>
    public static JsonElement ObjectOr(string? json, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return doc.RootElement.Clone();
                }
            }
            catch (JsonException)
            {
                // Models do write broken JSON. The registry has already told it so.
            }
        }
        using var empty = JsonDocument.Parse(fallback);
        return empty.RootElement.Clone();
    }

    public const string EmptySchema = """{"type":"object","properties":{}}""";
}
