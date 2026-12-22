using Cinder.App.Services;
using Cinder.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// HASH SETS — NSRL bulk import + manual lookup.
// =====================================================================================

public sealed partial class HashSetsTool
{
    private readonly SettingsStore _settings;
    private HashSetService? _service;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDatabase))]
    private string? _databasePath;

    [ObservableProperty] private string _query = "";
    [ObservableProperty] private string _algorithm = "sha1";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PickDatabaseCommand), nameof(NewDatabaseCommand), nameof(LookupCommand))]
    private bool _isImporting;

    private bool IsIdle => !IsImporting;

    public bool HasDatabase => !string.IsNullOrEmpty(DatabasePath);

    /// <summary>Hex digits a digest of each algorithm has, to catch a paste of the wrong thing.</summary>
    private static readonly Dictionary<string, int> DigestHexLength = new(StringComparer.OrdinalIgnoreCase)
    {
        ["md5"] = 32,
        ["sha1"] = 40,
        ["sha256"] = 64,
        ["blake3"] = 64,
    };
    [ObservableProperty] private string? _verdictLine;
    [ObservableProperty] private string? _statusLine;

    public IReadOnlyList<string> Algorithms { get; } = ["md5", "sha1", "sha256", "blake3"];

    public HashSetsTool() : this(null)
    {
    }

    /// <param name="settings">Where the choice of database is remembered; null for the user's own settings.</param>
    internal HashSetsTool(SettingsStore? settings)
    {
        _settings = settings ?? SettingsStore.OpenDefault();

        // Reopen the database the examiner picked last time, so lookups and the Filesystem
        // walk's verdicts work without re-picking after every launch.
        string? saved = null;
        try
        {
            saved = _settings.Load().HashSetDatabase;
            if (!string.IsNullOrEmpty(saved))
            {
                _service = HashSetService.Open(saved);
                DatabasePath = saved;
                StatusLine = "Hash set open.";
            }
        }
        catch (Exception ex)
        {
            StatusLine = saved is null ? null : $"Could not open the hash set used last time ({saved}): {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task PickDatabaseAsync(CancellationToken ct)
    {
        var path = await ToolDialog.PickFileAsync("Open a hash set", "Hash-set database", "*.db");
        if (!string.IsNullOrEmpty(path)) OpenDatabase(path, created: false);
        _ = ct;
    }

    /// <summary>
    /// Creating needs a save dialog: an open dialog only lists files that already exist, so the
    /// old single "Open / create" button could never create anything.
    /// </summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task NewDatabaseAsync(CancellationToken ct)
    {
        var path = await ToolDialog.SaveFileAsync("Create a hash set", "hashsets.db", "db");
        if (!string.IsNullOrEmpty(path)) OpenDatabase(path, created: true);
        _ = ct;
    }

    internal void OpenDatabase(string path, bool created)
    {
        if (IsImporting)
        {
            return;
        }
        try
        {
            var opened = created ? HashSetService.Create(path) : HashSetService.Open(path);
            _service?.Dispose();
            _service = opened;
        }
        catch (Exception ex)
        {
            // The hash set that was open stays open.
            StatusLine = $"Could not {(created ? "create" : "open")} {path}: {ex.Message}";
            return;
        }
        DatabasePath = path;
        VerdictLine = null;
        StatusLine = created
            ? "Empty hash set created. Import a list to fill it."
            : "Hash set open.";
        try
        {
            // Remember it: the Filesystem tool reads this to hand out Known / Unknown verdicts.
            _settings.Save(_settings.Load() with { HashSetDatabase = path });
        }
        catch (Exception ex)
        {
            StatusLine += $" It could not be saved as your choice, so the Filesystem tool will not use it: {ex.Message}";
        }
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ImportNsrlAsync(CancellationToken ct)
    {
        if (_service is null)
        {
            StatusLine = "Open or create a hash set first.";
            return;
        }
        var path = await ToolDialog.PickFileAsync("Pick the NSRL list (NSRLFile.txt or .csv)", "NSRL list", "*.txt;*.csv");
        if (string.IsNullOrEmpty(path)) return;
        await ImportAsync(path, ct);
    }

    internal async Task ImportAsync(string path, CancellationToken ct)
    {
        if (_service is not { } service || IsImporting)
        {
            return;
        }
        IsImporting = true;
        StatusLine = "Importing… this can take several minutes for the full NSRL list.";
        var progress = new Progress<long>(n =>
        {
            if (IsImporting) StatusLine = $"Importing… {n:N0} lines";
        });
        string outcome;
        try
        {
            var r = await Task.Run(() => service.ImportNsrlCsv(path, $"NSRL_{DateTime.UtcNow:yyyyMMdd}", progress, ct), ct);
            outcome = $"Added {r.Added:N0} hash{(r.Added == 1 ? "" : "es")} from {System.IO.Path.GetFileName(path)}."
                + (r.AlreadyPresent > 0 ? $" {r.AlreadyPresent:N0} were already in the hash set." : "")
                + (r.Rejected > 0 ? $" {r.Rejected:N0} line{(r.Rejected == 1 ? " was" : "s were")} left out, the first being {r.FirstRejected}." : "");
        }
        catch (OperationCanceledException)
        {
            outcome = "Stopped. Nothing from the list was added.";
        }
        catch (Exception ex)
        {
            outcome = $"Nothing was imported from {System.IO.Path.GetFileName(path)}: {ex.Message}";
        }
        IsImporting = false;
        StatusLine = outcome;
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void Lookup()
    {
        if (_service is null)
        {
            StatusLine = "Open or create a hash set first.";
            return;
        }
        var digest = Query.Trim().ToLowerInvariant();
        if (digest.Length == 0)
        {
            return;
        }
        if (!digest.All(Uri.IsHexDigit))
        {
            VerdictLine = "That is not a hash: a hash contains only the characters 0-9 and a-f.";
            return;
        }
        if (DigestHexLength.TryGetValue(Algorithm, out var expected) && digest.Length != expected)
        {
            VerdictLine = $"A {Algorithm.ToUpperInvariant()} hash is {expected} characters; this one is {digest.Length}. Check the algorithm, or that the whole hash was pasted.";
            return;
        }
        try
        {
            var match = _service.Lookup(Algorithm, digest);
            VerdictLine = match is null
                ? "Not in this hash set. That does not make the file suspicious, only unlisted."
                : $"Match: {match.Verdict}\nList: {match.SetName}\n{match.Label}".TrimEnd();
        }
        catch (Exception ex)
        {
            VerdictLine = $"Lookup failed: {ex.Message}";
        }
    }
}
