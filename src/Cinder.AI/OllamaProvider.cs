using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cinder.AI;

/// <summary>
/// Ollama over its native <c>/api/chat</c> endpoint, which streams one JSON object per line. The
/// native endpoint is used because it is the only one that takes a context size: Ollama's own
/// default is small and it drops the start of a longer conversation without saying so.
/// </summary>
public sealed class OllamaProvider : IAiProvider
{
    private readonly AiTransport _transport;
    private readonly Uri _endpoint;

    public string Id => "ollama";
    public string DisplayName => $"Ollama: {Model}";
    public string Model { get; }
    public AiProviderCapabilities Capabilities { get; }

    /// <summary>The API root every request is resolved against; always ends in '/'.</summary>
    public Uri Endpoint => _endpoint;

    public OllamaProvider(HttpClient http, string model = "llama3.1", Uri? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        // The client is the caller's and may be shared or already in use: HttpClient.BaseAddress
        // throws once a request has been sent, so the endpoint lives here and every request
        // carries an absolute URI.
        _endpoint = AiEndpoint.Normalize(endpoint ?? new Uri("http://localhost:11434"));
        _transport = new AiTransport(http, $"Ollama at {_endpoint.Authority}");
        Model = model;
        Capabilities = new AiProviderCapabilities(SupportsToolCalling: true, LocalOnly: _endpoint.IsLoopback);
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(_endpoint, "api/tags"));
        using var doc = await _transport.GetJsonAsync(req, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return doc.RootElement.ValueKind == JsonValueKind.Object
               && doc.RootElement.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array
            ? [.. models.EnumerateArray().Select(m => m.TryGetProperty("name", out var n) ? n.GetString() : null).OfType<string>()]
            : [];
    }

    public async Task<AiTurnResult> RunTurnAsync(AiPrompt prompt, Action<string>? onText, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_endpoint, "api/chat")) { Content = JsonContent.Create(BuildBody(prompt)) };

        var text = new StringBuilder();
        var calls = new List<AiToolCall>();
        string? doneReason = null;
        var done = false;
        await foreach (var line in _transport.StreamLinesAsync(req, prompt.Options.EffectiveIdleTimeout, ct).ConfigureAwait(false))
        {
            JsonObject? chunk;
            try
            {
                chunk = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException ex)
            {
                throw new AiProviderException($"The server at {_endpoint.Authority} does not answer like Ollama. Check the address.", null, ex);
            }
            if (chunk?["error"] is not null)
            {
                throw new AiProviderException($"Ollama stopped the reply: {AiTransport.ExtractError(line)}");
            }
            if ((string?)chunk?["message"]?["content"] is { Length: > 0 } piece)
            {
                text.Append(piece);
                onText?.Invoke(piece);
            }
            foreach (var call in chunk?["message"]?["tool_calls"] as JsonArray ?? [])
            {
                if ((string?)call?["function"]?["name"] is { Length: > 0 } name)
                {
                    calls.Add(new AiToolCall(
                        $"ollama_{Guid.NewGuid().ToString("N")[..12]}", name,
                        call["function"]!["arguments"]?.ToJsonString() ?? "{}"));
                }
            }
            if ((bool?)chunk?["done"] == true)
            {
                done = true;
                doneReason = (string?)chunk["done_reason"];
                break;
            }
        }
        if (!done)
        {
            throw new AiProviderException("The connection to Ollama ended before the reply was complete.");
        }
        return new AiTurnResult(text.ToString(), calls,
            doneReason == "length" ? AiStopReason.Length : calls.Count > 0 ? AiStopReason.ToolCalls : AiStopReason.Done);
    }

    private Dictionary<string, object?> BuildBody(AiPrompt prompt)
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
                msgs.Add(new { role = "tool", tool_name = m.ToolName, content = m.Content });
            }
            else if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
            {
                msgs.Add(new
                {
                    role = "assistant",
                    content = m.Content,
                    tool_calls = m.ToolCalls.Select(tc => new
                    {
                        function = new { name = tc.Name, arguments = AiTransport.ObjectOr(tc.ArgumentsJson, "{}") },
                    }).ToArray(),
                });
            }
            else if (m.Role != "assistant" || !string.IsNullOrWhiteSpace(m.Content))
            {
                msgs.Add(new { role = m.Role, content = m.Content });
            }
        }
        var payload = new Dictionary<string, object?>
        {
            ["model"] = Model,
            ["messages"] = msgs,
            ["stream"] = true,
            ["options"] = new { temperature = 0.2, num_ctx = prompt.Options.ContextTokens },
        };
        if (prompt.Tools is { Count: > 0 })
        {
            payload["tools"] = OpenAiCompatibleProvider.BuildTools(prompt.Tools);
        }
        return payload;
    }
}
