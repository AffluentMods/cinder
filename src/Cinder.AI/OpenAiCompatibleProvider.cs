using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cinder.AI;

/// <summary>
/// Generic OpenAI-compatible provider — works with vLLM, TGI, LocalAI, KoboldCpp, and any future
/// LLM gateway speaking the standard <c>/v1/chat/completions</c> shape. Streaming uses SSE.
///
/// Per <c>docs/plan.md §6</c>: Astryx, when it ships, will plug in here too — no Cinder code
/// changes required.
/// </summary>
public class OpenAiCompatibleProvider : IAiProvider
{
    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly Func<string?> _apiKeyAccessor;

    /// <summary>The API root every request is resolved against; always ends in '/'.</summary>
    public Uri Endpoint => _endpoint;

    public string Id { get; }
    public string DisplayName { get; }
    public AiProviderCapabilities Capabilities { get; }
    public string Model { get; }

    public OpenAiCompatibleProvider(HttpClient http, string id, string displayName, Uri endpoint, string model,
        Func<string?> apiKeyAccessor, AiProviderCapabilities? capabilities = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        ArgumentNullException.ThrowIfNull(endpoint);
        // The client is the caller's and may be shared or already in use: HttpClient.BaseAddress
        // throws once a request has been sent, so the endpoint lives here and every request
        // carries an absolute URI. Normalising it also keeps "https://host/v1" from losing its
        // "/v1" when "chat/completions" is resolved against it.
        _endpoint = AiEndpoint.Normalize(endpoint);
        Id = id;
        DisplayName = displayName;
        Model = model;
        _apiKeyAccessor = apiKeyAccessor ?? (() => null);
        Capabilities = capabilities ?? new AiProviderCapabilities(
            SupportsStreaming: true, SupportsToolCalling: true, SupportsVision: false,
            MaxContextTokens: 32_000, LocalOnly: _endpoint.IsLoopback);
    }

    public async Task<bool> HealthCheckAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(_endpoint, "models"));
            ApplyAuth(req);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string> CompleteAsync(AiPrompt prompt, CancellationToken ct)
    {
        var turn = await CompleteTurnAsync(prompt, ct).ConfigureAwait(false);
        return turn.Text;
    }

    public async Task<AiTurnResult> CompleteTurnAsync(AiPrompt prompt, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_endpoint, "chat/completions"));
        ApplyAuth(req);
        req.Content = JsonContent.Create(BuildBody(prompt, stream: false));
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<ChatResponse>(cancellationToken: ct).ConfigureAwait(false);
        var choice = body?.Choices?.FirstOrDefault();
        var text = choice?.Message?.Content ?? "";
        var calls = choice?.Message?.ToolCalls is { Count: > 0 } rawCalls
            ? rawCalls.Select(c => new AiToolCall(
                string.IsNullOrEmpty(c.Id) ? Guid.NewGuid().ToString("N")[..12] : c.Id,
                c.Function?.Name ?? "",
                string.IsNullOrEmpty(c.Function?.Arguments) ? "{}" : c.Function.Arguments)).ToArray()
            : Array.Empty<AiToolCall>();
        return new AiTurnResult(text, calls, choice?.FinishReason);
    }

    public async IAsyncEnumerable<string> StreamCompletionAsync(AiPrompt prompt, [EnumeratorCancellation] CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_endpoint, "chat/completions"));
        ApplyAuth(req);
        req.Content = JsonContent.Create(BuildBody(prompt, stream: true));
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        // CA2024 — read until ReadLineAsync returns null, the canonical async EOF signal.
        // Don't use reader.EndOfStream in an async path: it forces a synchronous read.
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(line) || !line.StartsWith("data: ", StringComparison.Ordinal))
            {
                continue;
            }
            var payload = line[6..];
            if (payload == "[DONE]")
            {
                yield break;
            }
            var chunk = JsonSerializer.Deserialize<ChatChunk>(payload);
            var delta = chunk?.Choices?.FirstOrDefault()?.Delta?.Content;
            if (!string.IsNullOrEmpty(delta))
            {
                yield return delta;
            }
        }
    }

    private void ApplyAuth(HttpRequestMessage req)
    {
        var key = _apiKeyAccessor();
        if (!string.IsNullOrEmpty(key))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
    }

    private Dictionary<string, object?> BuildBody(AiPrompt prompt, bool stream)
    {
        var msgs = new List<object>(prompt.Messages.Count + 1);
        if (!string.IsNullOrEmpty(prompt.SystemMessage))
        {
            msgs.Add(new { role = "system", content = prompt.SystemMessage });
        }
        foreach (var m in prompt.Messages)
        {
            if (m.Role == "tool" && !string.IsNullOrEmpty(m.ToolCallId))
            {
                msgs.Add(new { role = "tool", tool_call_id = m.ToolCallId, content = m.Content });
            }
            else if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
            {
                var toolCalls = m.ToolCalls.Select(tc => new
                {
                    id = tc.Id,
                    type = "function",
                    function = new { name = tc.Name, arguments = tc.ArgumentsJson },
                }).ToArray();
                msgs.Add(new
                {
                    role = "assistant",
                    content = string.IsNullOrEmpty(m.Content) ? null : m.Content,
                    tool_calls = toolCalls,
                });
            }
            else
            {
                msgs.Add(new { role = m.Role, content = m.Content });
            }
        }

        var payload = new Dictionary<string, object?>
        {
            ["model"] = Model,
            ["messages"] = msgs,
            ["temperature"] = prompt.Options.Temperature,
            ["max_tokens"] = prompt.Options.MaxTokens,
            ["stream"] = stream,
        };

        if (prompt.Tools is { Count: > 0 } && !stream)
        {
            payload["tools"] = prompt.Tools.Select(t => new
            {
                type = "function",
                function = new
                {
                    name = t.Name,
                    description = t.Description,
                    parameters = ParseSchema(t.ParametersJsonSchema),
                },
            }).ToArray();
            payload["tool_choice"] = "auto";
        }

        return payload;
    }

    private static JsonElement ParseSchema(string json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? """{"type":"object","properties":{}}""" : json);
        return doc.RootElement.Clone();
    }

    private sealed record ChatResponse([property: JsonPropertyName("choices")] List<Choice>? Choices);
    private sealed record Choice(
        [property: JsonPropertyName("message")] ChatMessage? Message,
        [property: JsonPropertyName("finish_reason")] string? FinishReason);
    private sealed record ChatMessage(
        [property: JsonPropertyName("role")] string? Role,
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("tool_calls")] List<RawToolCall>? ToolCalls);
    private sealed record RawToolCall(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("function")] RawToolFunction? Function);
    private sealed record RawToolFunction(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("arguments")] string? Arguments);
    private sealed record ChatChunk([property: JsonPropertyName("choices")] List<ChunkChoice>? Choices);
    private sealed record ChunkChoice([property: JsonPropertyName("delta")] ChunkDelta? Delta);
    private sealed record ChunkDelta([property: JsonPropertyName("content")] string? Content);
}
