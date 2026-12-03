using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cinder.AI;

/// <summary>
/// Native Anthropic Messages API provider (<c>/v1/messages</c>). Supports streaming SSE
/// and native <c>tool_use</c> / <c>tool_result</c> blocks.
/// </summary>
public sealed class AnthropicProvider : IAiProvider
{
    private const string AnthropicVersion = "2023-06-01";

    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly Func<string?> _apiKeyAccessor;

    public string Id => "anthropic";
    public string DisplayName { get; }
    public string Model { get; }
    public Uri Endpoint => _endpoint;
    public AiProviderCapabilities Capabilities { get; }

    public AnthropicProvider(
        HttpClient http,
        string model,
        Func<string?> apiKeyAccessor,
        Uri? endpoint = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _endpoint = AiEndpoint.Normalize(endpoint ?? new Uri("https://api.anthropic.com/v1/"));
        Model = string.IsNullOrWhiteSpace(model) ? "claude-sonnet-4-20250514" : model;
        DisplayName = $"Anthropic · {Model}";
        _apiKeyAccessor = apiKeyAccessor ?? (() => null);
        Capabilities = new AiProviderCapabilities(
            SupportsStreaming: true,
            SupportsToolCalling: true,
            SupportsVision: true,
            MaxContextTokens: 200_000,
            LocalOnly: _endpoint.IsLoopback);
    }

    public async Task<bool> HealthCheckAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(_endpoint, "models"));
            ApplyHeaders(req);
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
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_endpoint, "messages"));
        ApplyHeaders(req);
        req.Content = JsonContent.Create(BuildBody(prompt, stream: false));
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<MessagesResponse>(cancellationToken: ct).ConfigureAwait(false);

        var textParts = new List<string>();
        var calls = new List<AiToolCall>();
        if (body?.Content is { Count: > 0 })
        {
            foreach (var block in body.Content)
            {
                if (block.Type == "text" && !string.IsNullOrEmpty(block.Text))
                {
                    textParts.Add(block.Text);
                }
                else if (block.Type == "tool_use" && !string.IsNullOrEmpty(block.Name))
                {
                    var id = string.IsNullOrEmpty(block.Id) ? Guid.NewGuid().ToString("N")[..12] : block.Id;
                    var args = block.Input.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                        ? block.Input.GetRawText()
                        : "{}";
                    calls.Add(new AiToolCall(id, block.Name, args));
                }
            }
        }

        return new AiTurnResult(string.Join("\n", textParts), calls, body?.StopReason);
    }

    public async IAsyncEnumerable<string> StreamCompletionAsync(AiPrompt prompt, [EnumeratorCancellation] CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_endpoint, "messages"));
        ApplyHeaders(req);
        req.Content = JsonContent.Create(BuildBody(prompt, stream: true));
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (!line.StartsWith("data: ", StringComparison.Ordinal))
            {
                continue;
            }
            var payload = line[6..];
            if (string.IsNullOrWhiteSpace(payload) || payload == "[DONE]")
            {
                continue;
            }
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var typeProp)
                && typeProp.GetString() == "content_block_delta"
                && root.TryGetProperty("delta", out var delta)
                && delta.TryGetProperty("type", out var deltaType)
                && deltaType.GetString() == "text_delta"
                && delta.TryGetProperty("text", out var textProp))
            {
                var chunk = textProp.GetString();
                if (!string.IsNullOrEmpty(chunk))
                {
                    yield return chunk;
                }
            }
        }
    }

    private void ApplyHeaders(HttpRequestMessage req)
    {
        req.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        var key = _apiKeyAccessor();
        if (!string.IsNullOrEmpty(key))
        {
            req.Headers.TryAddWithoutValidation("x-api-key", key);
        }
    }

    private Dictionary<string, object?> BuildBody(AiPrompt prompt, bool stream)
    {
        var messages = new List<object>();
        foreach (var m in prompt.Messages)
        {
            if (m.Role == "tool" && !string.IsNullOrEmpty(m.ToolCallId))
            {
                messages.Add(new
                {
                    role = "user",
                    content = new object[]
                    {
                        new
                        {
                            type = "tool_result",
                            tool_use_id = m.ToolCallId,
                            content = m.Content,
                        },
                    },
                });
            }
            else if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
            {
                var blocks = new List<object>();
                if (!string.IsNullOrEmpty(m.Content))
                {
                    blocks.Add(new { type = "text", text = m.Content });
                }
                foreach (var tc in m.ToolCalls)
                {
                    blocks.Add(new
                    {
                        type = "tool_use",
                        id = tc.Id,
                        name = tc.Name,
                        input = ParseJsonOrEmpty(tc.ArgumentsJson),
                    });
                }
                messages.Add(new { role = "assistant", content = blocks });
            }
            else
            {
                messages.Add(new { role = m.Role == "assistant" ? "assistant" : "user", content = m.Content });
            }
        }

        var payload = new Dictionary<string, object?>
        {
            ["model"] = Model,
            ["max_tokens"] = Math.Max(256, prompt.Options.MaxTokens),
            ["temperature"] = prompt.Options.Temperature,
            ["messages"] = messages,
            ["stream"] = stream,
        };

        if (!string.IsNullOrWhiteSpace(prompt.SystemMessage))
        {
            payload["system"] = prompt.SystemMessage;
        }

        if (prompt.Tools is { Count: > 0 } && !stream)
        {
            payload["tools"] = prompt.Tools.Select(t => new
            {
                name = t.Name,
                description = t.Description,
                input_schema = ParseJsonOrEmpty(t.ParametersJsonSchema),
            }).ToArray();
        }

        return payload;
    }

    private static JsonElement ParseJsonOrEmpty(string json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? """{"type":"object","properties":{}}""" : json);
        return doc.RootElement.Clone();
    }

    private sealed record MessagesResponse(
        [property: JsonPropertyName("content")] List<ContentBlock>? Content,
        [property: JsonPropertyName("stop_reason")] string? StopReason);

    private sealed record ContentBlock(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("input")] JsonElement Input);
}
