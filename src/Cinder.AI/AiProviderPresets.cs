namespace Cinder.AI;

/// <summary>
/// Built-in provider presets so users can pick a service and get sensible defaults
/// without looking up base URLs or model names.
/// </summary>
public sealed record AiProviderPreset(
    string Id,
    string Label,
    string DefaultEndpoint,
    string DefaultModel,
    bool RequiresApiKey,
    bool IsLocalByDefault);

public static class AiProviderPresets
{
    public static IReadOnlyList<AiProviderPreset> All { get; } =
    [
        new("disabled", "Disabled", "", "", RequiresApiKey: false, IsLocalByDefault: true),
        new("ollama", "Ollama (Local)", "http://localhost:11434", "llama3.1", RequiresApiKey: false, IsLocalByDefault: true),
        new("lm-studio", "LM Studio (Local)", "http://localhost:1234/v1", "local-model", RequiresApiKey: false, IsLocalByDefault: true),
        new("anthropic", "Anthropic (Claude)", "https://api.anthropic.com/v1", AnthropicProvider.DefaultModel, RequiresApiKey: true, IsLocalByDefault: false),
        new("openai", "OpenAI", "https://api.openai.com/v1", "gpt-6.2-sol", RequiresApiKey: true, IsLocalByDefault: false),
        new("openrouter", "OpenRouter", "https://openrouter.ai/api/v1", "anthropic/claude-opus-5.5", RequiresApiKey: true, IsLocalByDefault: false),
        new("mistral", "Mistral", "https://api.mistral.ai/v1", "mistral-large-latest", RequiresApiKey: true, IsLocalByDefault: false),
        new("openai-compatible", "OpenAI-compatible", "http://localhost:8000/v1", "default", RequiresApiKey: false, IsLocalByDefault: true),
    ];

    public static AiProviderPreset Find(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    public static bool IsLoopbackEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return false;
        }
        return Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) && uri.IsLoopback;
    }

    /// <summary>
    /// What to warn about before sending evidence to this address, or null. Plain http to another
    /// machine puts the prompt, the evidence in it and the API key on the network unencrypted.
    /// </summary>
    public static string? EndpointWarning(string? endpoint) =>
        Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri) && !uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp
            ? $"http:// to {uri.Host} is not encrypted. Prompts, evidence and the API key can be read on the way there. Use https:// if the server supports it."
            : null;

    public static IAiProvider CreateProvider(
        HttpClient http,
        string providerId,
        Uri endpoint,
        string model,
        Func<string?> apiKeyAccessor) =>
        providerId.ToLowerInvariant() switch
        {
            "disabled" => new DisabledProvider(),
            "ollama" => new OllamaProvider(http, model, endpoint),
            "lm-studio" => new LmStudioProvider(http, model, endpoint),
            "anthropic" => new AnthropicProvider(http, model, apiKeyAccessor, endpoint),
            _ => new OpenAiCompatibleProvider(http, providerId, $"{Find(providerId).Label}: {model}", endpoint, model, apiKeyAccessor),
        };
}
