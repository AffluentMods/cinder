using System.Globalization;
using Cinder.Core.Evidence;
using Microsoft.Data.Sqlite;

namespace Cinder.App.ViewModels.Tools;

// ===================== Browser history =====================

public sealed partial class BrowserHistoryTool
{
    /// <summary>Most rows shown across every database found.</summary>
    internal const int RowBudget = 100_000;

    /// <summary>Most rows read from one history database.</summary>
    internal const int PerDatabaseLimit = 50_000;

    public override bool AcceptsFolder => true;

    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    /// <summary>
    /// Reads every history database under <paramref name="path"/> (or the one file given).
    /// The result is flagged truncated when any single database holds more URLs than
    /// <paramref name="perDatabaseLimit"/> or the total reaches <paramref name="budget"/>: either
    /// way the grid is a prefix, and must say so.
    /// </summary>
    internal static ParseResult Parse(string path, CancellationToken ct,
                                      int perDatabaseLimit = PerDatabaseLimit, int budget = RowBudget)
    {
        // Accept either a directory (browser profile, or the folder above several profiles) or a
        // History / places.sqlite file directly.
        var databases = new List<(string Path, string Display, string Browser)>();
        var skips = new ScanCompleteness();
        if (Directory.Exists(path))
        {
            // One walk for both names. A profile folder that cannot be opened is counted and
            // reported; it must not end the search or go unmentioned.
            foreach (var f in EvidenceFolder.Files(path, skips, ct))
            {
                var name = Path.GetFileName(f);
                if (name.Equals("History", StringComparison.OrdinalIgnoreCase))
                {
                    databases.Add((f, FolderScan.Display(path, f), GuessBrowser(f)));
                }
                else if (name.Equals("places.sqlite", StringComparison.OrdinalIgnoreCase))
                {
                    databases.Add((f, FolderScan.Display(path, f), "Firefox"));
                }
            }
            if (databases.Count == 0)
            {
                throw new InvalidOperationException(
                    "No browser history database was found in this folder or its subfolders. " +
                    "Chrome, Edge, Brave and Opera keep it in a file named History; Firefox uses places.sqlite." +
                    (FolderScan.SkippedNote((int)skips.Count(ScanGapKind.UnreadFolder)) is { } skipped ? " " + skipped : ""));
            }
        }
        else
        {
            var isFirefox = Path.GetFileName(path).Equals("places.sqlite", StringComparison.OrdinalIgnoreCase);
            // Keep the profile folder in the name: "Default\History" says more than "History".
            var parent = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(path)) ?? "");
            var display = string.IsNullOrEmpty(parent) ? Path.GetFileName(path) : Path.Combine(parent, Path.GetFileName(path));
            databases.Add((path, display, isFirefox ? "Firefox" : GuessBrowser(path)));
        }

        var rows = new List<object>();
        var truncated = false;
        var failures = new List<string>();
        foreach (var (db, display, browser) in databases)
        {
            ct.ThrowIfCancellationRequested();
            var room = budget - rows.Count;
            if (room <= 0)
            {
                truncated = true;
                break;
            }
            try
            {
                using var staged = new StagedDatabase(db);
                var limit = Math.Min(perDatabaseLimit, room);
                truncated |= browser == "Firefox"
                    ? ReadFirefox(staged, display, rows, limit, ct)
                    : ReadChromium(staged, browser, display, rows, limit, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add($"{display}: {ex.Message}");
            }
        }

        if (rows.Count == 0 && failures.Count > 0)
        {
            throw new InvalidOperationException(
                failures.Count == 1
                    ? $"Could not read {failures[0]}"
                    : $"None of the {failures.Count} history databases could be read. First: {failures[0]}");
        }
        var notes = new List<string>(2);
        if (failures.Count > 0)
        {
            notes.Add($"{failures.Count:N0} of {databases.Count:N0} history databases could not be read ({failures[0]}).");
        }
        if (FolderScan.SkippedNote((int)skips.Count(ScanGapKind.UnreadFolder)) is { } skippedNote)
        {
            notes.Add(skippedNote);
        }
        return new ParseResult(rows, truncated, null, notes.Count == 0 ? null : string.Join(" ", notes));
    }

    /// <summary>
    /// Names the browser from where its profile lives. Matches on either slash direction, so a
    /// profile copied out of a Linux or macOS image is recognised too.
    /// </summary>
    internal static string GuessBrowser(string path)
    {
        var p = path.Replace('\\', '/').ToLowerInvariant();
        if (p.Contains("/bravesoftware/") || p.Contains("/brave-browser")) return "Brave";
        if (p.Contains("/opera software/") || p.Contains("/opera stable") || p.Contains("/opera gx") || p.Contains("/com.operasoftware.opera") || p.Contains("/opera/")) return "Opera";
        if (p.Contains("/vivaldi/")) return "Vivaldi";
        if (p.Contains("/microsoft/edge") || p.Contains("/microsoft edge") || p.Contains("/microsoft-edge")) return "Edge";
        if (p.Contains("/google/chrome") || p.Contains("/google-chrome")) return "Chrome";
        if (p.Contains("/mozilla/firefox") || p.Contains("/.mozilla/") || p.Contains("/firefox/")) return "Firefox";
        if (p.Contains("/chromium/")) return "Chromium";
        return "Chromium-based (browser not identified)";
    }

    /// <summary>Returns true when the database holds more rows than <paramref name="limit"/>.</summary>
    private static bool ReadChromium(StagedDatabase db, string browser, string source, List<object> rows, int limit, CancellationToken ct)
    {
        using var conn = new SqliteConnection(db.ConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        // Chromium stores last_visit_time as microseconds since 1601-01-01 UTC. One extra row
        // is requested so "exactly the limit" and "more than the limit" can be told apart.
        cmd.CommandText = """
            SELECT url, title, visit_count, last_visit_time
            FROM urls
            ORDER BY last_visit_time DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit + 1);
        using var r = cmd.ExecuteReader();
        var read = 0;
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (read++ >= limit)
            {
                return true;
            }
            rows.Add(Row(browser, source,
                ChromiumTimeToString(r.IsDBNull(3) ? 0L : r.GetInt64(3)),
                r.IsDBNull(0) ? "" : r.GetString(0),
                r.IsDBNull(1) ? "" : r.GetString(1),
                r.IsDBNull(2) ? 0L : r.GetInt64(2)));
        }
        return false;
    }

    private static bool ReadFirefox(StagedDatabase db, string source, List<object> rows, int limit, CancellationToken ct)
    {
        using var conn = new SqliteConnection(db.ConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        // Firefox moz_places: last_visit_date is microseconds since the Unix epoch.
        cmd.CommandText = """
            SELECT url, title, visit_count, last_visit_date
            FROM moz_places
            ORDER BY last_visit_date DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit + 1);
        using var r = cmd.ExecuteReader();
        var read = 0;
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (read++ >= limit)
            {
                return true;
            }
            var lvd = r.IsDBNull(3) ? 0L : r.GetInt64(3);
            rows.Add(Row("Firefox", source,
                lvd > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(lvd / 1000).UtcDateTime.ToString("u", CultureInfo.InvariantCulture)
                    : "",
                r.IsDBNull(0) ? "" : r.GetString(0),
                r.IsDBNull(1) ? "" : r.GetString(1),
                r.IsDBNull(2) ? 0L : r.GetInt64(2)));
        }
        return false;
    }

    private static object Row(string browser, string source, string lastVisited, string url, string title, long visitCount) => new
    {
        Browser = browser,
        Source = source,
        LastVisited = lastVisited,
        Url = url,
        Title = title,
        VisitCount = visitCount,
    };

    /// <summary>Chromium time = µs since 1601-01-01 UTC.</summary>
    internal static string ChromiumTimeToString(long ts)
    {
        if (ts <= 0) return "";
        try
        {
            return DateTime.FromFileTimeUtc(checked(ts * 10)).ToString("u", CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
        {
            return "";
        }
    }
}
