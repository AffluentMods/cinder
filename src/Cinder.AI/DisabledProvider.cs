namespace Cinder.AI;

/// <summary>The default provider: does nothing, returns nothing. Cinder ships with this
/// active so the app is fully usable without configuring any AI backend.</summary>
public sealed class DisabledProvider : IAiProvider
{
    public string Id => "disabled";
    public string DisplayName => "AI assist disabled";
    public string Model => "";
    public AiProviderCapabilities Capabilities { get; } = new(SupportsToolCalling: false, LocalOnly: true);

    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);

    public Task<AiTurnResult> RunTurnAsync(AiPrompt prompt, Action<string>? onText, CancellationToken ct) =>
        Task.FromResult(new AiTurnResult("", [], AiStopReason.Done));
}
