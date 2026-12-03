using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cinder.AI;

/// <summary>
/// Ollama provider — auto-detects <c>localhost:11434</c>. Uses the native /api/chat endpoint
/// which streams JSON-per-line (not SSE).
/// </summary>
public sealed class OllamaProvider : IAiProvider
{
    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    public string Id => "ollama";
    public string DisplayName { get; }
    public string Model { get; }
    public AiProviderCapabilities Capabilities { get; }

    /// <summary>The API root every request is resolved against; always ends in '/'.</summary>
    public Uri Endpoint => _endpoint;

    public OllamaProvider(HttpClient http, string model = "llama3", Uri? endpoint = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        // The client is the caller's and may be shared or already in use: HttpClient.BaseAddress
        // throws once a request has been sent, so the endpoint lives here and every request
        // carries an absolute URI.
        _endpoint = AiEndpoint.Normalize(endpoint ?? new Uri("http://localhost:11434"));
        Model = model;
        DisplayName = $"Ollama · {model}";
        Capabilities = new AiProviderCapabilities(
            SupportsStreaming: true, SupportsToolCalling: true, SupportsVision: true,
            MaxContextTokens: 8_192, LocalOnly: _endpoint.IsLoopback);
    }

    public async Task<bool> HealthCheckAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(new Uri(_endpoint, "api/tags"), ct).ConfigureAwait(false);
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
        var body = BuildBody(prompt, stream: false);
        using var resp = await _http.PostAsJsonAsync(new Uri(_endpoint, "api/chat"), body, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var parsed = await resp.Content.ReadFromJsonAsync<ChatResponse>(cancellationToken: ct).ConfigureAwait(false);
        var text = parsed?.Message?.Content ?? "";
        var calls = parsed?.Message?.ToolCalls is { Count: > 0 } rawCalls
            ? rawCalls.Select((c, i) => new AiToolCall(
                $"ollama_{i}_{Guid.NewGuid().ToString("N")[..8]}",
                c.Function?.Name ?? "",
                c.Function?.Arguments.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                    ? c.Function.Arguments.GetRawText()
                    : "{}")).ToArray()
            : Array.Empty<AiToolCall>();
        return new AiTurnResult(text, calls, calls.Length > 0 ? "tool_calls" : "stop");
    }

    public async IAsyncEnumerable<string> StreamCompletionAsync(AiPrompt prompt, [EnumeratorCancellation] CancellationToken ct)
    {
        var body = BuildBody(prompt, stream: true);
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_endpoint, "api/chat")) { Content = JsonContent.Create(body) };
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        // CA2024 — read until ReadLineAsync returns null (async EOF). reader.EndOfStream
        // forces a synchronous read and defeats the purpose of streaming.
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }
            var chunk = JsonSerializer.Deserialize<ChatResponse>(line);
            var token = chunk?.Message?.Content;
            if (!string.IsNullOrEmpty(token))
            {
                yield return token;
            }
            if (chunk?.Done == true)
            {
                yield break;
            }
        }
    }

    private Dictionary<string, object?> BuildBody(AiPrompt prompt, bool stream)
    {
        var msgs = new List<object>();
        if (!string.IsNullOrEmpty(prompt.SystemMessage))
        {
            msgs.Add(new { role = "system", content = prompt.SystemMessage });
        }
        foreach (var m in prompt.Messages)
        {
            if (m.Role == "tool")
            {
                msgs.Add(new { role = "tool", content = m.Content });
            }
            else if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
            {
                msgs.Add(new
                {
                    role = "assistant",
                    content = m.Content,
                    tool_calls = m.ToolCalls.Select(tc => new
                    {
                        function = new
                        {
                            name = tc.Name,
                            arguments = ParseJsonOrEmpty(tc.ArgumentsJson),
                        },
                    }).ToArray(),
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
            ["stream"] = stream,
            ["options"] = new { temperature = prompt.Options.Temperature, num_predict = prompt.Options.MaxTokens },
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
                    parameters = ParseJsonOrEmpty(t.ParametersJsonSchema),
                },
            }).ToArray();
        }
        return payload;
    }

    private static JsonElement ParseJsonOrEmpty(string json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        return doc.RootElement.Clone();
    }

    private sealed record ChatResponse(
        [property: JsonPropertyName("message")] ChatMessage? Message,
        [property: JsonPropertyName("done")] bool Done);
    private sealed record ChatMessage(
        [property: JsonPropertyName("role")] string? Role,
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("tool_calls")] List<OllamaToolCall>? ToolCalls);
    private sealed record OllamaToolCall(
        [property: JsonPropertyName("function")] OllamaToolFunction? Function);
    private sealed record OllamaToolFunction(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("arguments")] JsonElement Arguments);
}
