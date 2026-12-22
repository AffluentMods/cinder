using System.Collections.ObjectModel;
using Avalonia.Platform.Storage;
using Cinder.App.Services;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Evidence;
using Cinder.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels;

/// <summary>
/// Full-text search over a folder. The examiner indexes a folder once (the index lives in a
/// folder they choose) and then queries it; an index built earlier can be reopened.
/// </summary>
public sealed partial class SearchToolViewModel : ViewModelBase
{
    /// <summary>Results shown per query. Said out loud in the status line when it is reached.</summary>
    private const int MaxHits = 500;

    private CaseIndex? _index;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIndex), nameof(ShowReadyState))]
    private string? _indexPath;

    [ObservableProperty]
    private string _query = "";

    /// <summary>Read the query as Lucene syntax instead of as the words themselves.</summary>
    [ObservableProperty]
    private bool _advancedSyntax;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadyTitle), nameof(ReadyMessage))]
    private string? _statusLine;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowReadyState))]
    [NotifyCanExecuteChangedFor(nameof(PickIndexFolderCommand))]
    private bool _isIndexing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadyTitle), nameof(ReadyMessage))]
    private int _docCount;

    [ObservableProperty]
    private SearchHit? _selectedHit;

    /// <summary>The last query that ran, so the "no results" state can name it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadyTitle), nameof(ReadyMessage))]
    private string? _lastQuery;

    public ObservableCollection<SearchHit> Hits { get; } = new();

    public SearchToolViewModel()
    {
        Hits.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowReadyState));
    }

    public bool HasIndex => !string.IsNullOrEmpty(IndexPath);

    /// <summary>An index is open and there is nothing in the grid: say what to do, or that nothing matched.</summary>
    public bool ShowReadyState => HasIndex && Hits.Count == 0 && !IsIndexing;

    public string ReadyTitle => LastQuery is null
        ? DocCount == 0 ? "This index is empty" : "Ready to search"
        : "No results";

    public string ReadyMessage => LastQuery is null
        ? DocCount == 0
            ? "Use \"Index a folder…\" to add files to it."
            : $"{DocCount:N0} files indexed. Type what you are looking for above and press Enter."
        : $"Nothing in the index matches \"{LastQuery}\". Check the spelling, try fewer words, or index more folders."
            + (_index?.Coverage is { } gaps ? $"\n\nNot everything is in this index.\n{gaps}" : "");

    /// <summary>The index cannot be changed for another one while files are being added to it or it is being searched.</summary>
    private bool CanSwitchIndex => !IsIndexing && !RunCommand.IsRunning;

    [RelayCommand(CanExecute = nameof(CanSwitchIndex))]
    private async Task PickIndexFolderAsync(CancellationToken ct)
    {
        var path = await PickFolderAsync("Open an existing search index folder");
        if (string.IsNullOrEmpty(path)) return;
        if (!CaseIndex.Exists(path))
        {
            StatusLine = $"{path} does not contain a search index. Use \"Index a folder…\" to build one.";
            return;
        }
        OpenIndex(path);
        _ = ct;
    }

    internal bool OpenIndex(string path)
    {
        if (!CanSwitchIndex)
        {
            StatusLine = "Wait until the current work on this index has finished, or stop it, before opening another one.";
            return false;
        }
        try
        {
            var opened = new CaseIndex(path);
            _index?.Dispose();
            _index = opened;
            IndexPath = path;
            DocCount = _index.DocumentCount;
            LastQuery = null;
            Hits.Clear();
            StatusLine = $"Index open: {DocCount:N0} files."
                + (_index.Coverage is { } gaps ? " Not everything is in it. " + gaps.ReplaceLineEndings(" ") : "");
            return true;
        }
        catch (Exception ex)
        {
            // The index that was open stays open.
            StatusLine = $"Could not open the index at {path}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Index every file under a folder, see <see cref="FolderIndexer"/>. Indexing a folder again
    /// replaces its files rather than duplicating them.
    /// </summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task BuildIndexAsync(CancellationToken ct)
    {
        var sourcePath = await PickFolderAsync("Pick the folder to index");
        if (string.IsNullOrEmpty(sourcePath)) return;

        if (_index is null)
        {
            var indexFolder = await PickFolderAsync("Pick an empty folder to store the search index in");
            if (string.IsNullOrEmpty(indexFolder)) return;
            if (!CaseIndex.Exists(indexFolder) && Directory.EnumerateFileSystemEntries(indexFolder).Any())
            {
                StatusLine = $"{indexFolder} already has other files in it. Pick an empty folder for the index.";
                return;
            }
            if (IsInside(indexFolder, sourcePath))
            {
                StatusLine = IndexInsideSource;
                return;
            }
            if (!OpenIndex(indexFolder)) return;
        }
        await IndexFolderAsync(sourcePath, ct);
    }

    private const string IndexInsideSource = "Store the index outside the folder being indexed, or it would index itself.";

    /// <summary>Adds a folder to the open index.</summary>
    internal async Task IndexFolderAsync(string sourcePath, CancellationToken ct)
    {
        if (_index is not { } index || IndexPath is not { } indexPath || IsIndexing)
        {
            return;
        }
        if (IsInside(indexPath, sourcePath))
        {
            StatusLine = IndexInsideSource;
            return;
        }
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;

        IsIndexing = true;
        LastQuery = null;
        Hits.Clear();
        StatusLine = "Indexing…";
        var added = 0;
        var completeness = new ScanCompleteness();
        var progress = new Progress<int>(n =>
        {
            added = Math.Max(added, n);
            if (IsIndexing) StatusLine = $"Indexing… {n:N0} files";
        });
        string outcome;
        try
        {
            index.OpenForWrite();
            added = await Task.Run(() => FolderIndexer.RunAsync(sourcePath, index, completeness, progress, ct), ct);
            outcome = $"Indexed {added:N0} file{(added == 1 ? "" : "s")} from {sourcePath}."
                + (completeness.Describe() is { } gaps ? " " + gaps : "");
        }
        catch (OperationCanceledException)
        {
            outcome = "Stopped. The files indexed so far are searchable; the rest of the folder is not in the index.";
        }
        catch (Exception ex)
        {
            outcome = $"Indexing failed: {ex.Message} The files indexed before that are searchable; the rest are not.";
        }
        try
        {
            await Task.Run(index.Commit, CancellationToken.None);
            DocCount = index.DocumentCount;
        }
        catch (Exception ex)
        {
            outcome = $"Could not save the index: {ex.Message}";
        }
        IsIndexing = false;
        StatusLine = outcome;
        await ActiveCaseContext.LogAsync(custodyCase, Cinder.Core.Custody.CustodyAction.ParserRan,
            new { Tool = "search", Action = "index", Source = sourcePath, Index = indexPath, Files = added, Outcome = outcome, Coverage = completeness.ToDetail() },
            CancellationToken.None);
    }

    /// <summary>Closes the index, saving what was added.</summary>
    internal void Close()
    {
        if (CanSwitchIndex)
        {
            _index?.Dispose();
            _index = null;
            IndexPath = null;
        }
    }

    private static bool IsInside(string candidate, string parent)
    {
        var c = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate)) + Path.DirectorySeparatorChar;
        var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)) + Path.DirectorySeparatorChar;
        return c.StartsWith(p, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    [RelayCommand]
    private async Task RunAsync(CancellationToken ct)
    {
        if (_index is not { } index)
        {
            StatusLine = "Index a folder first, or open an index you built earlier.";
            return;
        }
        var query = Query.Trim();
        if (query.Length == 0)
        {
            return;
        }
        Hits.Clear();
        try
        {
            var syntax = AdvancedSyntax;
            var results = await Task.Run(() => index.Find(query, MaxHits, syntax, ct), ct);
            foreach (var h in results.Hits)
            {
                Hits.Add(h);
            }
            LastQuery = query;
            StatusLine = results.More
                ? $"Showing the best {MaxHits:N0} files for \"{query}\"; more files match. Add words to narrow it down."
                : $"{Hits.Count:N0} file{(Hits.Count == 1 ? "" : "s")} for \"{query}\".";
        }
        catch (FormatException ex)
        {
            LastQuery = null;
            StatusLine = $"That query could not be read: {ex.Message}";
        }
        catch (Exception ex)
        {
            LastQuery = null;
            StatusLine = $"Search failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenHit(SearchHit? hit)
    {
        hit ??= SelectedHit;
        if (hit?.Path is not { Length: > 0 } path)
        {
            return;
        }
        if (!File.Exists(path))
        {
            StatusLine = $"{path} is no longer at that location.";
            return;
        }
        AppNavigator.OpenInHex?.Invoke(path, null);
    }

    [RelayCommand]
    private async Task ExportAsync(string format, CancellationToken ct)
    {
        var rows = Hits.Select(h => (object)new
        {
            h.Score,
            File = h.Summary ?? "",
            Path = h.Path ?? "",
            Text = h.Snippet ?? "",
            ModifiedUtc = h.Timestamp?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) ?? "",
            Query = LastQuery ?? "",
        }).ToList();
        ScanCompleteness? completeness = null;
        if (_index?.Coverage is { } gaps)
        {
            completeness = new ScanCompleteness();
            foreach (var gap in gaps.Split('\n'))
            {
                completeness.Add(ScanGapKind.LimitReached, "Not in the index", gap);
            }
        }
        if (await ToolExport.SaveRowsAsync("search", "search-results", format, rows, ct, new ToolExport.Source("Search", Completeness: completeness)) is { } status) StatusLine = status;
    }

    private static async Task<string?> PickFolderAsync(string title)
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return null;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }
}
