using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cinder.AI;

/// <summary>
/// Generic OpenAI-compatible provider: works with OpenAI, OpenRouter, Mistral, vLLM, TGI,
/// LocalAI, KoboldCpp and any other gateway speaking <c>/v1/chat/completions</c>.
/// </summary>
public class OpenAiCompatibleProvider : IAiProvider
{
    private readonly AiTransport _transport;
    private readonly Uri _endpoint;
    private readonly Func<string?> _apiKeyAccessor;
    private readonly string _serviceName;

    /// <summary>The API root every request is resolved against; always ends in '/'.</summary>
    public Uri Endpoint => _endpoint;

    public string Id { get; }
    public string DisplayName { get; }
    public string Model { get; }
    public AiProviderCapabilities Capabilities { get; }

    public OpenAiCompatibleProvider(HttpClient http, string id, string displayName, Uri endpoint, string model,
        Func<string?> apiKeyAccessor)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(endpoint);
        // The client is the caller's and may be shared or already in use: HttpClient.BaseAddress
        // throws once a request has been sent, so the endpoint lives here and every request
        // carries an absolute URI. Normalising it also keeps "https://host/v1" from losing its
        // "/v1" when "chat/completions" is resolved against it.
        _endpoint = AiEndpoint.Normalize(endpoint);
        Id = id;
        DisplayName = displayName;
        Model = model;
        _serviceName = AiProviderPresets.All.FirstOrDefault(p => p.Id == id && p.Id != "openai-compatible")?.Label
                       ?? $"The server at {_endpoint.Authority}";
        _transport = new AiTransport(http, _serviceName);
        _apiKeyAccessor = apiKeyAccessor ?? (() => null);
        Capabilities = new AiProviderCapabilities(SupportsToolCalling: true, LocalOnly: _endpoint.IsLoopback);
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct)
    {
        using var req = NewRequest(HttpMethod.Get, "models");
        using var doc = await _transport.GetJsonAsync(req, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return ReadModelIds(doc.RootElement);
    }

    /// <summary>The ids in a <c>{"data":[{"id":...}]}</c> model list, or none when the shape is another.</summary>
    internal static IReadOnlyList<string> ReadModelIds(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? [.. data.EnumerateArray()
                .Select(m => m.ValueKind == JsonValueKind.Object && m.TryGetProperty("id", out var id) ? id.GetString() : null)
                .OfType<string>()]
            : [];

    public async Task<AiTurnResult> RunTurnAsync(AiPrompt prompt, Action<string>? onText, CancellationToken ct)
    {
        using var req = NewRequest(HttpMethod.Post, "chat/completions");
        req.Content = JsonContent.Create(BuildBody(prompt));

        var reply = new Reply(_serviceName, onText);
        var plain = new StringBuilder();
        var sawEvent = false;
        await foreach (var line in _transport.StreamLinesAsync(req, prompt.Options.EffectiveIdleTimeout, ct).ConfigureAwait(false))
        {
            if (AiTransport.EventData(line) is not { } data)
            {
                if (!sawEvent && !line.StartsWith(':'))   // a colon starts a keep-alive comment
                {
                    plain.AppendLine(line);
                }
                continue;
            }
            sawEvent = true;
            if (data == "[DONE]")
            {
                reply.Finish ??= "stop";
                break;
            }
            reply.Apply(data, "delta");
        }
        if (!sawEvent && plain.Length > 0)
        {
            // The server ignored "stream": the whole reply is one JSON object.
            reply.Apply(plain.ToString(), "message");
            reply.Finish ??= "stop";
        }
        return reply.ToResult();
    }

    /// <summary>Collects a reply that arrives in pieces: text as it comes, tool calls by their index.</summary>
    private sealed class Reply(string serviceName, Action<string>? onText)
    {
        private readonly StringBuilder _text = new();
        private readonly SortedDictionary<int, PartialCall> _calls = [];

        public string? Finish { get; set; }

        public void Apply(string json, string messageField)
        {
            JsonObject? root;
            try
            {
                root = JsonNode.Parse(json) as JsonObject;
            }
            catch (JsonException ex)
            {
                throw new AiProviderException($"{serviceName} answered with something that is not a chat reply. Check the address.", null, ex);
            }
            if (root?["error"] is not null)
            {
                throw new AiProviderException($"{serviceName} stopped the reply: {AiTransport.ExtractError(json)}");
            }
            if (root?["choices"] is not JsonArray { Count: > 0 } choices || choices[0] is not JsonObject choice)
            {
                return;   // a usage-only event
            }
            Finish = (string?)choice["finish_reason"] ?? Finish;
            if (choice[messageField] is not JsonObject message)
            {
                return;
            }
            if (message["content"] is JsonValue value && value.TryGetValue<string>(out var piece) && piece.Length > 0)
            {
                _text.Append(piece);
                onText?.Invoke(piece);
            }
            if (message["tool_calls"] is not JsonArray toolCalls)
            {
                return;
            }
            for (var i = 0; i < toolCalls.Count; i++)
            {
                if (toolCalls[i] is not JsonObject part)
                {
                    continue;
                }
                var index = (int?)part["index"] ?? i;
                if (!_calls.TryGetValue(index, out var call))
                {
                    _calls[index] = call = new PartialCall();
                }
                if ((string?)part["id"] is { Length: > 0 } id)
                {
                    call.Id = id;
                }
                call.Name.Append((string?)part["function"]?["name"]);
                // Most servers stream the arguments as text; some hand over a finished object.
                var args = part["function"]?["arguments"];
                call.Arguments.Append(args is JsonValue v && v.TryGetValue<string>(out var s) ? s : args?.ToJsonString());
            }
        }

        public AiTurnResult ToResult()
        {
            if (Finish is null)
            {
                throw new AiProviderException($"{serviceName} ended the connection before the reply was complete.");
            }
            var calls = _calls.Values.Where(c => c.Name.Length > 0).Select(c => new AiToolCall(
                c.Id.Length > 0 ? c.Id : "call_" + Guid.NewGuid().ToString("N")[..12],
                c.Name.ToString(),
                c.Arguments.Length > 0 ? c.Arguments.ToString() : "{}")).ToArray();
            var stop = Finish switch
            {
                "length" => AiStopReason.Length,
                "content_filter" => AiStopReason.Refused,
                _ => calls.Length > 0 ? AiStopReason.ToolCalls : AiStopReason.Done,
            };
            return new AiTurnResult(_text.ToString(), calls, stop,
                Notice: stop == AiStopReason.Refused ? $"{serviceName} blocked this reply with its content filter." : null);
        }
    }

    private sealed class PartialCall
    {
        public string Id { get; set; } = "";
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, new Uri(_endpoint, path));
        if (_apiKeyAccessor() is { Length: > 0 } key)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        return req;
    }

    private Dictionary<string, object?> BuildBody(AiPrompt prompt)
    {
        var msgs = new List<object>(prompt.Messages.Count + 1);
        if (!string.IsNullOrEmpty(prompt.SystemMessage))
        {
            msgs.Add(new { role = "system", content = prompt.SystemMessage });
        }
        foreach (var m in prompt.Messages)
        {
            if (m.Role == "tool")
            {
                msgs.Add(new { role = "tool", tool_call_id = m.ToolCallId, content = m.Content });
            }
            else if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
            {
                msgs.Add(new
                {
                    role = "assistant",
                    content = string.IsNullOrEmpty(m.Content) ? null : m.Content,
                    tool_calls = m.ToolCalls.Select(tc => new
                    {
                        id = tc.Id,
                        type = "function",
                        function = new { name = tc.Name, arguments = AiTransport.ObjectOr(tc.ArgumentsJson, "{}").GetRawText() },
                    }).ToArray(),
                });
            }
            else if (m.Role != "assistant" || !string.IsNullOrWhiteSpace(m.Content))
            {
                msgs.Add(new { role = m.Role, content = m.Content });
            }
        }

        // No temperature and no max_tokens: OpenAI's current models reject the first and have
        // renamed the second, and every other server has a sensible limit of its own.
        var payload = new Dictionary<string, object?>
        {
            ["model"] = Model,
            ["messages"] = msgs,
            ["stream"] = true,
        };
        if (prompt.Tools is { Count: > 0 })
        {
            payload["tools"] = BuildTools(prompt.Tools);
        }
        return payload;
    }

    /// <summary>The function-tool list, which Ollama takes in the same shape.</summary>
    internal static object[] BuildTools(IReadOnlyList<AiToolDefinition> tools) =>
        [.. tools.Select(t => new
        {
            type = "function",
            function = new
            {
                name = t.Name,
                description = t.Description,
                parameters = AiTransport.ObjectOr(t.ParametersJsonSchema, AiTransport.EmptySchema),
            },
        })];
}
