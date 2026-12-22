namespace Cinder.AI;

/// <summary>
/// Cinder's bring-your-own-model contract. Concrete adapters (Ollama, LM Studio, Anthropic,
/// OpenAI-compatible) turn the same prompt into their own request shape.
/// </summary>
public interface IAiProvider
{
    string Id { get; }
    string DisplayName { get; }
    string Model { get; }
    AiProviderCapabilities Capabilities { get; }

    /// <summary>
    /// Asks the server which models it offers. Doubles as the connection test: it needs a working
    /// address and key, costs nothing, and throws <see cref="AiProviderException"/> with the
    /// server's own reason when either is wrong.
    /// </summary>
    Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct);

    /// <summary>
    /// Runs one turn. Text is handed to <paramref name="onText"/> as it arrives, with or without
    /// tools on offer; the result holds the whole text, any tool calls and why the model stopped.
    /// </summary>
    Task<AiTurnResult> RunTurnAsync(AiPrompt prompt, Action<string>? onText, CancellationToken ct);
}

public sealed record AiProviderCapabilities(bool SupportsToolCalling, bool LocalOnly);

public sealed record AiPrompt(
    string SystemMessage,
    IReadOnlyList<AiMessage> Messages,
    AiPromptOptions Options,
    IReadOnlyList<AiToolDefinition>? Tools = null);

/// <remarks>
/// <para><c>Role</c>: "user", "assistant" or "tool".</para>
/// <para><c>IsError</c>: For a tool result: the call failed, was refused by the examiner or was stopped.</para>
/// <para><c>ProviderContent</c>:
/// For an assistant turn: the provider's own content blocks as JSON, to be sent back unchanged.
/// Anthropic signs its thinking blocks and refuses a tool result whose turn comes back without
/// them. Only the provider that wrote them reads them; the others use the plain fields.
/// </para>
/// </remarks>
public sealed record AiMessage(
    string Role,
    string Content,
    IReadOnlyList<AiToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null,
    bool IsError = false,
    string? ProviderContent = null);

/// <param name="MaxTokens">Ceiling for one reply, thinking included. Only sent where the service needs one.</param>
/// <param name="ContextTokens">Context window to ask a local Ollama server for; its own default silently drops the start of a long conversation.</param>
/// <param name="IdleTimeout">How long the server may stay silent. Not a limit on the whole reply.</param>
public sealed record AiPromptOptions(int MaxTokens = 16_000, int ContextTokens = 16_384, TimeSpan? IdleTimeout = null)
{
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(5);

    public TimeSpan EffectiveIdleTimeout => IdleTimeout is { } t && t > TimeSpan.Zero ? t : DefaultIdleTimeout;
}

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

/// <summary>Why the model stopped, in terms every provider can be mapped to.</summary>
public enum AiStopReason
{
    /// <summary>It finished.</summary>
    Done,

    /// <summary>It wants tools run and their results sent back.</summary>
    ToolCalls,

    /// <summary>It hit the reply limit or the context window: the text is cut off, and a tool call in it may be too.</summary>
    Length,

    /// <summary>The service declined to answer.</summary>
    Refused,
}

/// <summary>Outcome of one model turn.</summary>
/// <remarks>
/// <para><c>Notice</c>: Something the examiner should know about how the reply came about, if anything.</para>
/// </remarks>
public sealed record AiTurnResult(
    string Text,
    IReadOnlyList<AiToolCall> ToolCalls,
    AiStopReason StopReason,
    string? ProviderContent = null,
    string? Notice = null)
{
    /// <summary>True when there are tool calls that are safe to run: a cut-off or declined turn has none.</summary>
    public bool HasToolCalls => ToolCalls.Count > 0 && StopReason == AiStopReason.ToolCalls;
}

public static class AiProviderExtensions
{
    /// <summary>One question, one answer, as plain text.</summary>
    public static async Task<string> CompleteAsync(this IAiProvider provider, AiPrompt prompt, CancellationToken ct) =>
        (await provider.RunTurnAsync(prompt, null, ct).ConfigureAwait(false)).Text;
}

/// <summary>The service answered with an error, or did not answer. The message is written for the examiner.</summary>
public sealed class AiProviderException(string message, int? statusCode = null, Exception? inner = null) : Exception(message, inner)
{
    public int? StatusCode { get; } = statusCode;
}
