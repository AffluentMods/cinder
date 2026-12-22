using System.Collections.ObjectModel;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// PLUGINS - load .dll from a folder.
// =====================================================================================

public sealed partial class PluginsTool
{
    private readonly Cinder.Plugins.PluginTrustStore _trust = Cinder.Plugins.PluginTrustStore.Default;

    public ObservableCollection<Cinder.Plugins.PluginLoadResult> Loaded { get; } = new();

    [ObservableProperty] private string? _folder;
    [ObservableProperty] private string? _statusLine;

    /// <summary>The master switch, stored in the examiner's profile. Off until they turn it on.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPickFolder))]
    private bool _pluginsEnabled;

    /// <summary>Plugins are on but the list is empty: ask for the folder.</summary>
    public bool ShowPickFolder => PluginsEnabled && Loaded.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTrustSelected), nameof(CanRevokeSelected))]
    private Cinder.Plugins.PluginLoadResult? _selected;

    public bool CanTrustSelected => Selected is { Status: "untrusted", Sha256: not null };
    public bool CanRevokeSelected => Selected is { Status: "loaded", Sha256: not null };

    public PluginsTool()
    {
        Loaded.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowPickFolder));
        try
        {
            PluginsEnabled = _trust.PluginsEnabled;
        }
        catch
        {
            PluginsEnabled = false;
        }
    }

    [RelayCommand]
    private void EnablePlugins()
    {
        try
        {
            _trust.SetPluginsEnabled(true);
            PluginsEnabled = true;
            StatusLine = "Plugins are on. Nothing runs until you trust a specific file.";
            Reload();
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not turn plugins on: {ex.Message}";
        }
    }

    [RelayCommand]
    private void DisablePlugins()
    {
        try
        {
            _trust.SetPluginsEnabled(false);
            PluginsEnabled = false;
            Loaded.Clear();
            StatusLine = "Plugins are off. Plugins already loaded stay in memory until Cinder is restarted.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not turn plugins off: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task PickFolderAsync(CancellationToken ct)
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Pick the folder that holds your plugins" });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;
        Folder = path;
        Reload();
        _ = ct;
    }

    /// <summary>
    /// Trusts the selected file by its SHA-256 and reloads. Trust is recorded in the examiner's
    /// profile, not in the plugin folder: anything able to drop a .dll into that folder could
    /// equally drop an "it is trusted" marker beside it.
    /// </summary>
    [RelayCommand]
    private void TrustSelected()
    {
        if (Selected is not { Status: "untrusted", Sha256: { } hash } row)
        {
            return;
        }
        try
        {
            _trust.Trust(hash, row.FileName);
            Reload();
            StatusLine = $"{row.FileName} is now trusted and was loaded. " + StatusLine;
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not trust {row.FileName}: {ex.Message}";
        }
    }

    [RelayCommand]
    private void RevokeSelected()
    {
        if (Selected is not { Sha256: { } hash } row)
        {
            return;
        }
        try
        {
            _trust.Revoke(hash);
            Reload();
            StatusLine = $"{row.FileName} is no longer trusted. It stays in memory until Cinder is restarted.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not remove trust from {row.FileName}: {ex.Message}";
        }
    }

    private void Reload()
    {
        Loaded.Clear();
        Selected = null;
        if (string.IsNullOrEmpty(Folder) || !PluginsEnabled)
        {
            return;
        }
        try
        {
            foreach (var p in new Cinder.Plugins.PluginLoader(_trust).LoadFromDirectory(Folder))
            {
                Loaded.Add(p);
            }
            var loaded = Loaded.Count(r => r.Status == "loaded");
            var untrusted = Loaded.Count(r => r.Status == "untrusted");
            var failed = Loaded.Count(r => r.Status == "failed");
            StatusLine = Loaded.Count == 0
                ? "No .dll files in that folder."
                : $"{loaded:N0} loaded, {untrusted:N0} not trusted, {failed:N0} failed."
                  + (untrusted > 0 ? " Select a file that is not trusted and choose Trust to load it." : "")
                  + (Cinder.Plugins.PluginLoader.HasLegacyTrustFiles(Folder)
                      ? " This folder has trust files from an older Cinder; they are ignored now, so trust each plugin again here."
                      : "");
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not read {Folder}: {ex.Message}";
        }
    }
}
