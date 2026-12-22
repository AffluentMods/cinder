using Cinder.App.Services;
using Cinder.Cloud;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class CloudPullTool
{
    /// <summary>Where the sign-in result would arrive. Nothing listens there yet.</summary>
    internal const string RedirectAddress = "http://127.0.0.1:48127/oauth/callback";

    // Shared, and never used for a request by this screen: the connectors need one to exist.
    private static readonly HttpClient Http = new();

    private readonly SettingsStore _settings;

    [ObservableProperty] private string _provider = "google-drive";
    [ObservableProperty] private string? _statusLine;
    [ObservableProperty] private string? _authorizeUrl;
    [ObservableProperty] private string? _redirectUri;
    [ObservableProperty] private string? _instructions;
    public IReadOnlyList<string> Providers { get; } = ["google-drive", "onedrive", "dropbox"];

    public CloudPullTool() : this(SettingsStore.OpenDefault())
    {
    }

    internal CloudPullTool(SettingsStore settings)
    {
        _settings = settings;
        RefreshAuthorizeUrl();
    }

    internal static ICloudConnector CreateConnector(string provider, string clientId) => provider switch
    {
        "google-drive" => new GoogleDriveConnector(Http) { ClientId = clientId },
        "onedrive" => new OneDriveConnector(Http) { ClientId = clientId },
        "dropbox" => new DropboxConnector(Http) { ClientId = clientId },
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unknown cloud provider."),
    };

    partial void OnProviderChanged(string value) => RefreshAuthorizeUrl();

    /// <summary>
    /// Asks the provider's connector for its sign-in link, so that the link shown here has the
    /// scopes, the one-time <c>state</c> and the PKCE challenge the connector will use.
    /// </summary>
    private void RefreshAuthorizeUrl()
    {
        var settings = _settings.Load();
        var clientId = settings.CloudClientIds.GetValueOrDefault(Provider, "");
        if (string.IsNullOrEmpty(clientId))
        {
            AuthorizeUrl = null;
            RedirectUri = null;
            Instructions = "No sign-in application is configured for this provider yet. Create one in your own Google, Microsoft or Dropbox developer console and enter its client ID in Settings (docs/cloud-setup.md walks through it). Cinder does not ship a shared one, so that every cloud request is attributable to the examiner who made it.";
            return;
        }

        RedirectUri = RedirectAddress;
        // Builds a string only: the task has always finished when it is returned.
        AuthorizeUrl = CreateConnector(Provider, clientId)
            .BeginAuthAsync(RedirectAddress, CancellationToken.None).GetAwaiter().GetResult().AbsoluteUri;
        Instructions = "The sign-in link below is valid: opening it in a browser shows the provider's consent page for read-only access. That is as far as this build goes. It cannot yet receive the sign-in result or download files.";
        StatusLine = null;
    }

    [RelayCommand]
    private void CopyAuthorizeUrl()
    {
        if (string.IsNullOrEmpty(AuthorizeUrl))
        {
            StatusLine = "There is no sign-in link yet: enter the provider's client ID in Settings first.";
            return;
        }
        try
        {
            var top = (Avalonia.Application.Current?.ApplicationLifetime
                as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            top?.Clipboard?.SetTextAsync(AuthorizeUrl);
            StatusLine = "Sign-in link copied.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not copy the link: {ex.Message}";
        }
    }

    [RelayCommand]
    private void Connect()
    {
        // Legacy command kept for the old button label; routes through Refresh.
        RefreshAuthorizeUrl();
    }
}
