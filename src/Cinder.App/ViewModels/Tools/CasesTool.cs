using System.Collections.ObjectModel;
using Cinder.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// CASES — workspace recents + create + open.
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
}
