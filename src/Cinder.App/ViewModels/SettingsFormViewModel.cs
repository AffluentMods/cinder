using System.Collections.ObjectModel;
using Cinder.AI;
using Cinder.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels;

public sealed partial class SettingsFormViewModel : ViewModelBase
{
    private readonly SettingsStore _store;

    [ObservableProperty]
    private string _theme = "Dark";

    // Density, Vim mode, reduce-motion, update check, Python executable and parsers directory
    // are not on the dialog (nothing in the app reads them yet). They are still loaded and
    // written back, so saving from the dialog never strips them out of an existing file.
    [ObservableProperty]
    private string _density = "Comfortable";

    [ObservableProperty]
    private bool _vimModeInHex;

    [ObservableProperty]
    private bool _respectReduceMotion = true;

    [ObservableProperty]
    private bool _checkForUpdates = true;

    [ObservableProperty]
    private string? _pythonExecutable;

    [ObservableProperty]
    private string? _parsersDirectory;

    // AI assistant and MCP server
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AiProvider))]
    [NotifyPropertyChangedFor(nameof(IsOllama))]
    private string _aiProviderId = "disabled";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AiEndpointWarning))]
    private string? _aiEndpoint;

    [ObservableProperty] private string? _aiModel;
    [ObservableProperty] private string? _aiApiKey;
    [ObservableProperty] private string? _aiKeyNotice;
    [ObservableProperty] private string? _aiInstructions;
    [ObservableProperty] private int _aiIdleMinutes = 5;
    [ObservableProperty] private int _aiContextTokens = 16_384;
    [ObservableProperty] private bool _aiLocalOnly;
    [ObservableProperty] private string? _aiTestStatus;
    [ObservableProperty] private bool _mcpEnabled;
    [ObservableProperty] private int _mcpPort = 47821;

    /// <summary>Every provider's key as typed so far, so choosing another provider never carries one over.</summary>
    private readonly Dictionary<string, string?> _keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unreadableKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool _hydrating;

    /// <summary>What the server said it offers, after a successful test.</summary>
    public ObservableCollection<string> AiModels { get; } = new();

    public IReadOnlyList<AiProviderPreset> AiProviderOptions => AiProviderPresets.All;

    /// <summary>The chosen provider, for a list that shows names rather than ids.</summary>
    public AiProviderPreset? AiProvider
    {
        get => AiProviderPresets.Find(AiProviderId);
        set
        {
            if (value is not null)
            {
                AiProviderId = value.Id;
            }
        }
    }

    public bool IsOllama => AiProviderId == "ollama";
    public string? AiEndpointWarning => AiProviderPresets.EndpointWarning(AiEndpoint);
    public string McpClientConfigJson => McpHostService.BuildClientConfigSnippet();

    /// <summary>Picking from <see cref="AiModels"/> fills in the model name.</summary>
    public string? PickedAiModel
    {
        get => AiModels.Contains(AiModel ?? "") ? AiModel : null;
        set
        {
            if (value is not null)
            {
                AiModel = value;
            }
        }
    }

    partial void OnAiProviderIdChanged(string? oldValue, string newValue)
    {
        if (_hydrating)
        {
            return;
        }
        if (oldValue is not null)
        {
            _keys[oldValue] = AiApiKey;
        }
        var preset = AiProviderPresets.Find(newValue);
        AiEndpoint = preset.DefaultEndpoint;
        AiModel = preset.DefaultModel;
        ShowKeyFor(newValue);
        AiModels.Clear();
        AiTestStatus = null;
    }

    private void ShowKeyFor(string providerId)
    {
        AiApiKey = _keys.GetValueOrDefault(providerId);
        AiKeyNotice = _unreadableKeys.Contains(providerId)
            ? "A key is saved for this provider, but it was encrypted by another account or computer and cannot be read here. Type it again to replace it."
            : null;
    }

    /// <summary>Asks the server for its models: proves the address and the key without sending anything else.</summary>
    [RelayCommand]
    private async Task TestAiConnectionAsync(CancellationToken ct)
    {
        if (string.Equals(AiProviderId, "disabled", StringComparison.OrdinalIgnoreCase))
        {
            AiTestStatus = "Choose a provider first.";
            return;
        }
        if (!AiCopilotToolViewModel.TryParseEndpoint(AiEndpoint, out var uri, out var problem))
        {
            AiTestStatus = problem;
            return;
        }
        if (AiLocalOnly && !uri.IsLoopback)
        {
            AiTestStatus = "Blocked: \"Local models only\" is on and this address is not on this computer.";
            return;
        }
        var (id, key) = (AiProviderId, AiApiKey);
        AiTestStatus = "Testing...";
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var models = await AiProviderPresets.CreateProvider(http, id, uri, AiModel ?? "", () => key).ListModelsAsync(ct);
            if (id != AiProviderId)
            {
                return;   // another provider was chosen meanwhile; this answer is not about it
            }
            AiModels.Clear();
            foreach (var m in models.Order(StringComparer.OrdinalIgnoreCase))
            {
                AiModels.Add(m);
            }
            OnPropertyChanged(nameof(PickedAiModel));
            AiTestStatus = models.Count == 0 ? "Connected. The server lists no models."
                : models.Contains(AiModel ?? "", StringComparer.OrdinalIgnoreCase) ? $"Connected. {AiModel} is available."
                : $"Connected, but \"{AiModel}\" is not among the {models.Count} models it lists. Pick one below.";
        }
        catch (OperationCanceledException)
        {
            AiTestStatus = "Stopped.";
        }
        catch (Exception ex)
        {
            AiTestStatus = ex.Message;
        }
    }

    // Hash sets (NSRL) — shared by the Hash sets tool and the Filesystem walk.
    [ObservableProperty] private string? _hashSetDatabase;
    [ObservableProperty] private string? _timestampAuthorityUrl;
    [ObservableProperty] private bool _hashFilesOnEnumerate;
    [ObservableProperty] private int _hashSizeLimitMb = 64;

    // Cloud client_ids
    [ObservableProperty] private string? _googleDriveClientId;
    [ObservableProperty] private string? _oneDriveClientId;
    [ObservableProperty] private string? _dropboxAppKey;

    /// <summary>
    /// Why the last <see cref="SaveCommand"/> did not save, or — straight after opening — why
    /// the settings file could not be read. Null when there is nothing wrong. The view can
    /// bind this, and should keep the dialog open while it is set.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSaveError))]
    private string? _saveError;

    public bool HasSaveError => !string.IsNullOrEmpty(SaveError);

    /// <summary>The settings file these values are read from and saved to.</summary>
    public string SettingsPath => _store.Path;

    public IReadOnlyList<string> ThemeOptions { get; } = ["Dark", "Light", "System"];
    public IReadOnlyList<string> DensityOptions { get; } = ["Comfortable", "Compact"];

    public SettingsFormViewModel(SettingsStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        if (!_store.TryLoad(out var s, out var error))
        {
            // Shown as defaults, but Save will refuse to write them over the unreadable file.
            SaveError = $"The settings file could not be read ({error}). It will not be overwritten.";
        }
        _hydrating = true;
        Theme = s.Theme;
        Density = s.Density;
        VimModeInHex = s.VimModeInHex;
        RespectReduceMotion = s.RespectReduceMotion;
        CheckForUpdates = s.CheckForUpdates;
        PythonExecutable = s.PythonExecutable;
        ParsersDirectory = s.ParsersDirectory;
        AiProviderId = s.AiProvider.GetValueOrDefault("id", "disabled");
        AiEndpoint = s.AiProvider.GetValueOrDefault("endpoint");
        AiModel = s.AiProvider.GetValueOrDefault("model");
        foreach (var preset in AiProviderPresets.All)
        {
            _keys[preset.Id] = SettingsStore.GetApiKey(s, preset.Id);
            if (SettingsStore.HasUnreadableApiKey(s, preset.Id))
            {
                _unreadableKeys.Add(preset.Id);
            }
        }
        ShowKeyFor(AiProviderId);
        AiInstructions = s.AiInstructions;
        AiIdleMinutes = Math.Clamp(s.AiIdleMinutes, 1, 120);
        AiContextTokens = Math.Clamp(s.AiContextTokens, 2_048, 1_048_576);
        AiLocalOnly = s.AiLocalOnly;
        McpEnabled = s.McpEnabled;
        McpPort = Math.Clamp(s.McpPort, 1024, 65535);
        _hydrating = false;
        GoogleDriveClientId = s.CloudClientIds.GetValueOrDefault("google-drive");
        OneDriveClientId = s.CloudClientIds.GetValueOrDefault("onedrive");
        DropboxAppKey = s.CloudClientIds.GetValueOrDefault("dropbox");
        HashSetDatabase = s.HashSetDatabase;
        HashFilesOnEnumerate = s.HashFilesOnEnumerate;
        HashSizeLimitMb = s.HashSizeLimitMb;
        TimestampAuthorityUrl = s.TimestampAuthorityUrl;
    }

    /// <summary>
    /// Saves and applies the settings. Never throws: a failure (disk full, file locked, or a
    /// settings file that exists but cannot be read) is put in <see cref="SaveError"/> and
    /// shown in the shell's status bar, because the dialog that called this may close at once.
    /// </summary>
    [RelayCommand]
    private void Save()
    {
        try
        {
            // Start from what is on disk now, not from what was there when the dialog opened:
            // anything this dialog does not edit (enabled plug-ins, a hash-set database picked
            // in its own tool meanwhile, keys added by a newer build) is carried through.
            if (!_store.TryLoad(out var current, out var error))
            {
                throw new SettingsUnreadableException(_store.Path, error ?? "unknown error");
            }

            var ai = new Dictionary<string, string>(current.AiProvider, StringComparer.Ordinal);
            SetOrRemove(ai, "id", AiProviderId ?? "disabled");
            SetOrRemove(ai, "endpoint", AiEndpoint);
            SetOrRemove(ai, "model", AiModel);
            _keys[AiProviderId ?? "disabled"] = AiApiKey;
            foreach (var (provider, key) in _keys)
            {
                // An empty box over a key this account cannot read is not a request to delete it.
                if (!string.IsNullOrEmpty(key) || !SettingsStore.HasUnreadableApiKey(current, provider))
                {
                    SetOrRemove(ai, SettingsStore.ApiKeyFor(provider), key?.Trim());
                }
            }

            var cloud = new Dictionary<string, string>(current.CloudClientIds, StringComparer.Ordinal);
            SetOrRemove(cloud, "google-drive", GoogleDriveClientId);
            SetOrRemove(cloud, "onedrive", OneDriveClientId);
            SetOrRemove(cloud, "dropbox", DropboxAppKey);

            _store.Save(current with
            {
                Theme = Theme,
                Density = Density,
                VimModeInHex = VimModeInHex,
                RespectReduceMotion = RespectReduceMotion,
                CheckForUpdates = CheckForUpdates,
                PythonExecutable = PythonExecutable,
                ParsersDirectory = ParsersDirectory,
                AiProvider = ai,
                AiLocalOnly = AiLocalOnly,
                AiInstructions = string.IsNullOrWhiteSpace(AiInstructions) ? null : AiInstructions.Trim(),
                AiIdleMinutes = Math.Clamp(AiIdleMinutes, 1, 120),
                AiContextTokens = Math.Clamp(AiContextTokens, 2_048, 1_048_576),
                McpEnabled = McpEnabled,
                McpPort = Math.Clamp(McpPort, 1024, 65535),
                CloudClientIds = cloud,
                HashSetDatabase = string.IsNullOrWhiteSpace(HashSetDatabase) ? null : HashSetDatabase,
                HashFilesOnEnumerate = HashFilesOnEnumerate,
                HashSizeLimitMb = Math.Clamp(HashSizeLimitMb, 1, 4096),
                TimestampAuthorityUrl = string.IsNullOrWhiteSpace(TimestampAuthorityUrl) ? null : TimestampAuthorityUrl.Trim(),
            });

            SaveError = null;
            ThemeService.Apply(Theme);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Settings were not saved");
            SaveError = "Settings were not saved: " + ex.Message;
            ShellNotice.Error(SaveError);
        }
    }

    private static void SetOrRemove(Dictionary<string, string> map, string key, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            map.Remove(key);
        }
        else
        {
            map[key] = value;
        }
    }
}
