namespace Cinder.AI;

/// <summary>
/// Cinder's BYOM (bring-your-own-model) AI provider contract. Concrete adapters (Ollama,
/// LM Studio, Anthropic, OpenAI-compatible) implement text completion, streaming, and
/// structured tool calling.
/// </summary>
public interface IAiProvider
{
    string Id { get; }
    string DisplayName { get; }
    AiProviderCapabilities Capabilities { get; }

    Task<bool> HealthCheckAsync(CancellationToken ct);
    Task<string> CompleteAsync(AiPrompt prompt, CancellationToken ct);
    IAsyncEnumerable<string> StreamCompletionAsync(AiPrompt prompt, CancellationToken ct);

    /// <summary>
    /// Runs a single turn that may return assistant text, tool calls, or both.
    /// Providers that do not override this fall back to plain text via <see cref="CompleteAsync"/>.
    /// </summary>
    async Task<AiTurnResult> CompleteTurnAsync(AiPrompt prompt, CancellationToken ct)
    {
        var text = await CompleteAsync(prompt, ct).ConfigureAwait(false);
        return new AiTurnResult(text, Array.Empty<AiToolCall>(), "stop");
    }
}

public sealed record AiProviderCapabilities(
    bool SupportsStreaming,
    bool SupportsToolCalling,
    bool SupportsVision,
    int MaxContextTokens,
    bool LocalOnly);

public sealed record AiPrompt(
    string SystemMessage,
    IReadOnlyList<AiMessage> Messages,
    AiPromptOptions Options,
    IReadOnlyList<AiToolDefinition>? Tools = null);

public sealed record AiMessage(
    string Role,
    string Content,
    IReadOnlyList<AiToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null);

public sealed record AiPromptOptions(int MaxTokens = 1024, double Temperature = 0.2);

/// <summary>JSON-Schema tool definition exposed to the model or over MCP.</summary>
public sealed record AiToolDefinition(
    string Name,
    string Description,
    string ParametersJsonSchema,
    bool RequiresApproval = false,
    bool IsReadOnly = true);

/// <summary>A tool invocation requested by the model.</summary>
public sealed record AiToolCall(
    string Id,
    string Name,
    string ArgumentsJson);

/// <summary>Outcome of one model turn: optional assistant text and zero or more tool calls.</summary>
public sealed record AiTurnResult(
    string Text,
    IReadOnlyList<AiToolCall> ToolCalls,
    string? FinishReason = null)
{
    public bool HasToolCalls => ToolCalls.Count > 0;
}
