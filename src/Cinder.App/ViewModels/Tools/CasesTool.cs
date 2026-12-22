using System.Collections.ObjectModel;
using System.Security.Cryptography;
using Cinder.App.Services;
using Cinder.Cases;
using Cinder.Core.Custody;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// CASES - workspace recents + create + open.
// =====================================================================================

public sealed partial class CasesTool
{
    private readonly DashboardTool? _dashboard;

    /// <summary>
    /// The same recent-case list Home shows. This tool used to keep its own list in a separate
    /// file and its own idea of the "active case", so creating or opening a case here said
    /// "Active case: X" while the title bar, the custody log and every tool still had no case.
    /// It now drives the shell's real open / create paths and only reflects their state.
    /// </summary>
    public ObservableCollection<RecentCaseRow> Recents { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveCase), nameof(ShowEmpty))]
    private string? _activeCaseName;

    [ObservableProperty] private string? _activeCasePath;
    [ObservableProperty] private string? _activeCaseExaminer;
    [ObservableProperty] private string? _statusLine;

    public bool HasActiveCase => ActiveCaseName is not null;

    /// <summary>Nothing open and nothing to go back to: show the "what is a case" explanation.</summary>
    public bool ShowEmpty => !HasActiveCase && Recents.Count == 0;

    public CasesTool() : this(null)
    {
    }

    public CasesTool(DashboardTool? dashboard)
    {
        _dashboard = dashboard;
        Recents = dashboard?.RecentCases ?? new ObservableCollection<RecentCaseRow>();
        Recents.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowEmpty));
        ActiveCaseContext.Changed += OnActiveCaseChanged;
        OnActiveCaseChanged(ActiveCaseContext.Current);
    }

    private void OnActiveCaseChanged(Cinder.App.ViewModels.CaseSession? session)
    {
        ActiveCaseName = session?.Name;
        ActiveCasePath = session?.Path;
        ActiveCaseExaminer = session?.Examiner;
    }

    [RelayCommand]
    private async Task CreateAsync(CancellationToken ct)
    {
        if (AppNavigator.CreateCase is { } create)
        {
            await create();
        }
        _ = ct;
    }

    [RelayCommand]
    private async Task OpenAsync(CancellationToken ct)
    {
        if (AppNavigator.OpenCase is { } open)
        {
            await open();
        }
        _ = ct;
    }

    [RelayCommand]
    private async Task OpenRecentAsync(RecentCaseRow? row)
    {
        if (row?.Path is not { Length: > 0 } path)
        {
            return;
        }
        if (!File.Exists(path))
        {
            StatusLine = $"{path} is no longer there. It may have been moved, renamed or be on a drive that is not connected.";
            return;
        }
        StatusLine = null;
        if (AppNavigator.OpenCaseAtPath is { } open)
        {
            await open(path);
        }
    }

    [RelayCommand]
    private void CloseActive() => AppNavigator.CloseActiveCase?.Invoke();

    // ---- encrypted copies --------------------------------------------------------------------

    /// <summary>A bundle travels by mail and cloud drive, where anyone may try passphrases for as long as they like.</summary>
    internal const int MinPassphraseLength = 12;

    [ObservableProperty] private string _passphrase = "";
    [ObservableProperty] private string _passphraseAgain = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;

    public bool IsIdle => !IsBusy;

    [RelayCommand]
    private async Task PackAsync(CancellationToken ct)
    {
        var session = ActiveCaseContext.Current;
        if (session?.Path is null)
        {
            StatusLine = "Open the case you want to copy first.";
            return;
        }
        if (CheckNewPassphrase() is { } problem)
        {
            StatusLine = problem;
            return;
        }
        var path = await ToolDialog.SaveFileAsync("Save an encrypted copy of the case",
            System.IO.Path.GetFileNameWithoutExtension(session.Path) + ".cinderbundle", "cinderbundle");
        if (!string.IsNullOrEmpty(path))
        {
            await PackToAsync(session, path, ct);
        }
    }

    private string? CheckNewPassphrase() =>
        Passphrase.Length < MinPassphraseLength ? $"Choose a passphrase of at least {MinPassphraseLength} characters. A few unrelated words work well."
        : Passphrase != PassphraseAgain ? "The two passphrases are not the same."
        : null;

    internal async Task PackToAsync(CaseSession session, string bundlePath, CancellationToken ct)
    {
        if (CheckNewPassphrase() is { } problem)
        {
            StatusLine = problem;
            return;
        }
        IsBusy = true;
        StatusLine = "Encrypting…";
        try
        {
            await EncryptedBundle.PackCaseAsync(session.Path!, bundlePath, Passphrase, ct);
            string sha256;
            await using (var file = File.OpenRead(bundlePath))
            {
                sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
            }
            var recorded = await ActiveCaseContext.LogAsync(session, CustodyAction.CasePacked, new { Path = bundlePath, Sha256 = sha256 }, ct);
            ClearPassphrase();
            StatusLine = $"Encrypted copy saved to {bundlePath}. Send the passphrase by another route than the file; nobody can recover it."
                + (recorded ? "" : " The copy could NOT be recorded in the custody log.");
        }
        catch (OperationCanceledException)
        {
            StatusLine = "Stopped. No copy was made.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not make the encrypted copy: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UnpackAsync(CancellationToken ct)
    {
        if (Passphrase.Length == 0)
        {
            StatusLine = "Type the passphrase of the encrypted copy first.";
            return;
        }
        var bundle = await ToolDialog.PickFileAsync("Open an encrypted copy", "Encrypted case", "*.cinderbundle");
        if (string.IsNullOrEmpty(bundle))
        {
            return;
        }
        if (await UnpackBesideAsync(bundle, ct) is { } casePath && AppNavigator.OpenCaseAtPath is { } open)
        {
            await open(casePath);
        }
    }

    /// <summary>
    /// Unpacks into a new folder beside the bundle and returns the case file, or null when it
    /// failed or when there is not exactly one case inside.
    /// </summary>
    internal async Task<string?> UnpackBesideAsync(string bundlePath, CancellationToken ct)
    {
        IsBusy = true;
        StatusLine = "Decrypting…";
        try
        {
            var folder = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(bundlePath))!,
                System.IO.Path.GetFileNameWithoutExtension(bundlePath));
            await EncryptedBundle.UnpackAsync(bundlePath, folder, Passphrase, ct);
            ClearPassphrase();
            var cases = Directory.GetFiles(folder, "*.cinder", SearchOption.AllDirectories);
            StatusLine = $"Unpacked to {folder}. The files there are not encrypted.";
            return cases.Length == 1 ? cases[0] : null;
        }
        catch (OperationCanceledException)
        {
            StatusLine = "Stopped. Nothing was unpacked.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not open the encrypted copy: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
        return null;
    }

    private void ClearPassphrase()
    {
        Passphrase = "";
        PassphraseAgain = "";
    }
}
