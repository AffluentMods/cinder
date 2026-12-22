using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cinder.AI;

/// <summary>
/// Native Anthropic Messages API provider (<c>/v1/messages</c>), streaming, with
/// <c>tool_use</c> / <c>tool_result</c> blocks.
///
/// <para>Current models think before they answer and sign what they thought. The blocks have to
/// come back exactly as they were sent for as long as the conversation lasts, so each assistant
/// turn's content is kept verbatim in <see cref="AiMessage.ProviderContent"/> and replayed from
/// there. They also reject <c>temperature</c>, so none is sent.</para>
/// </summary>
public sealed class AnthropicProvider : IAiProvider
{
    public const string DefaultModel = "claude-opus-5-5";

    private const string AnthropicVersion = "2023-06-01";
    private const string FallbackBeta = "server-side-fallback-2026-07-01";

    /// <summary>
    /// Models whose safety checks can decline a request and that accept the server-side fallback.
    /// Forensic questions about malware are exactly what those checks trip over.
    /// </summary>
    private static readonly HashSet<string> FallbackModels = new(StringComparer.Ordinal)
    {
        "claude-opus-5", "claude-opus-5-5", "claude-sonnet-5-5", "claude-fable-5", "claude-fable-5-1", "claude-fable-5-2",
    };

    private readonly AiTransport _transport;
    private readonly Uri _endpoint;
    private readonly Func<string?> _apiKeyAccessor;

    public string Id => "anthropic";
    public string DisplayName => $"Anthropic: {Model}";
    public string Model { get; }
    public Uri Endpoint => _endpoint;
    public AiProviderCapabilities Capabilities { get; }

    public AnthropicProvider(HttpClient http, string model, Func<string?> apiKeyAccessor, Uri? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        _transport = new AiTransport(http, "Anthropic");
        _endpoint = AiEndpoint.Normalize(endpoint ?? new Uri("https://api.anthropic.com/v1/"));
        Model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
        _apiKeyAccessor = apiKeyAccessor ?? (() => null);
        Capabilities = new AiProviderCapabilities(SupportsToolCalling: true, LocalOnly: _endpoint.IsLoopback);
    }

    private bool UsesFallback =>
        FallbackModels.Contains(Model) && _endpoint.Host.Equals("api.anthropic.com", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct)
    {
        using var req = NewRequest(HttpMethod.Get, "models?limit=100");
        using var doc = await _transport.GetJsonAsync(req, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return OpenAiCompatibleProvider.ReadModelIds(doc.RootElement);
    }

    public async Task<AiTurnResult> RunTurnAsync(AiPrompt prompt, Action<string>? onText, CancellationToken ct)
    {
        using var req = NewRequest(HttpMethod.Post, "messages");
        if (UsesFallback)
        {
            req.Headers.TryAddWithoutValidation("anthropic-beta", FallbackBeta);
        }
        req.Content = JsonContent.Create(BuildBody(prompt));

        var reply = new Reply(Model);
        await foreach (var line in _transport.StreamLinesAsync(req, prompt.Options.EffectiveIdleTimeout, ct).ConfigureAwait(false))
        {
            if (AiTransport.EventData(line) is { Length: > 0 } data && JsonNode.Parse(data) is JsonObject ev)
            {
                reply.Apply(ev, onText);
            }
        }
        return reply.Finish();
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, new Uri(_endpoint, path));
        req.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        if (_apiKeyAccessor() is { Length: > 0 } key)
        {
            req.Headers.TryAddWithoutValidation("x-api-key", key);
        }
        return req;
    }

    private Dictionary<string, object?> BuildBody(AiPrompt prompt)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = Model,
            ["max_tokens"] = Math.Max(1024, prompt.Options.MaxTokens),
            ["messages"] = BuildMessages(prompt.Messages),
            ["stream"] = true,
            // The conversation only ever grows at the end, so everything before the last message
            // can be read from the cache instead of being charged in full on every tool step.
            ["cache_control"] = new { type = "ephemeral" },
        };
        if (!string.IsNullOrWhiteSpace(prompt.SystemMessage))
        {
            payload["system"] = prompt.SystemMessage;
        }
        if (prompt.Tools is { Count: > 0 })
        {
            payload["tools"] = prompt.Tools.Select(t => new
            {
                name = t.Name,
                description = t.Description,
                input_schema = AiTransport.ObjectOr(t.ParametersJsonSchema, AiTransport.EmptySchema),
            }).ToArray();
        }
        if (UsesFallback)
        {
            payload["fallbacks"] = "default";
        }
        return payload;
    }

    internal static JsonArray BuildMessages(IReadOnlyList<AiMessage> messages)
    {
        var result = new JsonArray();
        JsonArray? results = null;   // the open user message collecting this turn's tool results
        foreach (var m in messages)
        {
            if (m.Role == "tool")
            {
                // All results of one turn go back in one message. Split up, the model learns to
                // stop asking for several things at once.
                if (results is null)
                {
                    results = [];
                    result.Add(new JsonObject { ["role"] = "user", ["content"] = results });
                }
                var block = new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = m.ToolCallId,
                    ["content"] = m.Content,
                };
                if (m.IsError)
                {
                    block["is_error"] = true;
                }
                results.Add(block);
                continue;
            }
            results = null;

            if (m.Role != "assistant")
            {
                result.Add(new JsonObject { ["role"] = "user", ["content"] = m.Content });
                continue;
            }
            if (m.ProviderContent is not null && JsonNode.Parse(m.ProviderContent) is JsonArray { Count: > 0 } own)
            {
                result.Add(new JsonObject { ["role"] = "assistant", ["content"] = own });
                continue;
            }
            var blocks = new JsonArray();
            if (!string.IsNullOrWhiteSpace(m.Content))
            {
                blocks.Add(new JsonObject { ["type"] = "text", ["text"] = m.Content });
            }
            foreach (var call in m.ToolCalls ?? [])
            {
                blocks.Add(new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = call.Id,
                    ["name"] = call.Name,
                    ["input"] = JsonObject.Create(AiTransport.ObjectOr(call.ArgumentsJson, "{}")),
                });
            }
            if (blocks.Count > 0)   // an empty assistant message is rejected, and says nothing anyway
            {
                result.Add(new JsonObject { ["role"] = "assistant", ["content"] = blocks });
            }
        }
        return result;
    }

    /// <summary>Puts the event stream back together into the content blocks it was cut from.</summary>
    private sealed class Reply(string requestedModel)
    {
        private readonly SortedDictionary<int, JsonObject> _blocks = [];
        private readonly Dictionary<int, StringBuilder> _toolInput = [];
        private readonly StringBuilder _text = new();
        private string? _stopReason;
        private string? _refusalCategory;

        public void Apply(JsonObject ev, Action<string>? onText)
        {
            var index = (int?)ev["index"] ?? 0;
            switch ((string?)ev["type"])
            {
                case "content_block_start" when ev["content_block"] is JsonObject block:
                    _blocks[index] = (JsonObject)block.DeepClone();
                    if ((string?)block["type"] == "text" && _text.Length > 0)
                    {
                        Emit("\n\n", onText);
                    }
                    if ((string?)block["type"] == "text" && (string?)block["text"] is { Length: > 0 } opening)
                    {
                        Emit(opening, onText);
                    }
                    break;
                case "content_block_delta" when ev["delta"] is JsonObject delta && _blocks.TryGetValue(index, out var target):
                    switch ((string?)delta["type"])
                    {
                        case "text_delta":
                            Append(target, "text", (string?)delta["text"]);
                            Emit((string?)delta["text"] ?? "", onText);
                            break;
                        case "thinking_delta":
                            Append(target, "thinking", (string?)delta["thinking"]);
                            break;
                        case "signature_delta":
                            Append(target, "signature", (string?)delta["signature"]);
                            break;
                        case "input_json_delta":
                            if (!_toolInput.TryGetValue(index, out var json))
                            {
                                _toolInput[index] = json = new StringBuilder();
                            }
                            json.Append((string?)delta["partial_json"]);
                            break;
                    }
                    break;
                case "message_delta":
                    _stopReason = (string?)ev["delta"]?["stop_reason"] ?? _stopReason;
                    _refusalCategory = (string?)ev["delta"]?["stop_details"]?["category"] ?? _refusalCategory;
                    break;
                case "error":
                    throw new AiProviderException($"Anthropic stopped the reply: {(string?)ev["error"]?["message"] ?? "unknown error"}");
            }
        }

        private void Emit(string text, Action<string>? onText)
        {
            if (text.Length > 0)
            {
                _text.Append(text);
                onText?.Invoke(text);
            }
        }

        private static void Append(JsonObject block, string field, string? more) =>
            block[field] = ((string?)block[field] ?? "") + more;

        public AiTurnResult Finish()
        {
            if (_stopReason is null)
            {
                throw new AiProviderException("The connection to Anthropic ended before the reply was complete.");
            }

            var content = new JsonArray();
            var calls = new List<AiToolCall>();
            // After a fallback in the middle of a reply, the first model's thinking and tool calls
            // are void and must not be sent back; its text stands.
            var lastFallback = _blocks.Where(b => (string?)b.Value["type"] == "fallback").Select(b => (int?)b.Key).LastOrDefault();
            foreach (var (index, block) in _blocks)
            {
                var type = (string?)block["type"];
                if (index < lastFallback && type is not ("text" or "fallback"))
                {
                    continue;
                }
                if (type == "text" && string.IsNullOrWhiteSpace((string?)block["text"]))
                {
                    continue;
                }
                if (type == "tool_use")
                {
                    var raw = _toolInput.TryGetValue(index, out var json) && json.Length > 0
                        ? json.ToString()
                        : block["input"]?.ToJsonString() ?? "{}";
                    // The registry reports arguments that do not parse; the replayed block still
                    // has to hold an object.
                    block["input"] = JsonObject.Create(AiTransport.ObjectOr(raw, "{}"));
                    calls.Add(new AiToolCall((string?)block["id"] ?? "", (string?)block["name"] ?? "", raw));
                }
                content.Add(block.DeepClone());
            }

            var stop = _stopReason switch
            {
                "max_tokens" or "model_context_window_exceeded" => AiStopReason.Length,
                "refusal" => AiStopReason.Refused,
                _ => calls.Count > 0 ? AiStopReason.ToolCalls : AiStopReason.Done,
            };
            var notice = stop == AiStopReason.Refused
                ? "Anthropic's safety checks declined this request" +
                  (_refusalCategory is null ? "." : $" (category: {_refusalCategory}).") +
                  " Rephrase it, or use another model for this question."
                : lastFallback is not null
                    ? $"{requestedModel} declined part of this, so another Anthropic model answered."
                    : null;
            return new AiTurnResult(_text.ToString(), calls, stop, content.Count > 0 ? content.ToJsonString() : null, notice);
        }
    }
}
