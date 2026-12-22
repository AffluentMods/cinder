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
    private HashSetService? _service;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDatabase))]
    private string? _databasePath;

    [ObservableProperty] private string _query = "";
    [ObservableProperty] private string _algorithm = "sha1";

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

    public HashSetsTool()
    {
        // Reopen the database the examiner picked last time, so lookups and the Filesystem
        // walk's verdicts work without re-picking after every launch.
        try
        {
            var saved = new SettingsStore().Load().HashSetDatabase;
            if (!string.IsNullOrEmpty(saved) && File.Exists(saved))
            {
                _service = new HashSetService(saved);
                DatabasePath = saved;
                StatusLine = "Hash set open.";
            }
        }
        catch { /* first launch or unreadable settings — pick manually */ }
    }

    [RelayCommand]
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
    [RelayCommand]
    private async Task NewDatabaseAsync(CancellationToken ct)
    {
        var path = await ToolDialog.SaveFileAsync("Create a hash set", "hashsets.db", "db");
        if (!string.IsNullOrEmpty(path)) OpenDatabase(path, created: true);
        _ = ct;
    }

    private void OpenDatabase(string path, bool created)
    {
        try
        {
            _service?.Dispose();
            _service = new HashSetService(path);
            DatabasePath = path;
            VerdictLine = null;
            StatusLine = created
                ? "Empty hash set created. Import a list to fill it."
                : "Hash set open.";

            // Remember it: the Filesystem tool reads this to hand out Known / Unknown verdicts.
            var store = new SettingsStore();
            store.Save(store.Load() with { HashSetDatabase = path });
        }
        catch (Exception ex)
        {
            _service = null;
            DatabasePath = null;
            StatusLine = $"Could not open {path}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ImportNsrlAsync(CancellationToken ct)
    {
        if (_service is null)
        {
            StatusLine = "Open or create a hash set first.";
            return;
        }
        var path = await ToolDialog.PickFileAsync("Pick the NSRL minimal list (NSRLFile.txt or .csv)", "NSRL list", "*.txt;*.csv");
        if (string.IsNullOrEmpty(path)) return;
        StatusLine = "Importing… this can take several minutes for the full NSRL list.";
        try
        {
            var n = await Task.Run(() => _service.ImportNsrlMinimalCsv(path, $"NSRL_{DateTime.UtcNow:yyyyMMdd}"), ct);
            StatusLine = $"Imported {n:N0} hashes from {System.IO.Path.GetFileName(path)}.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Import failed: {ex.Message}";
        }
    }

    [RelayCommand]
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
