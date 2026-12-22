using System.Globalization;
using Cinder.App.Services;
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
                using var staged = new StagedDatabase(db, skips);
                var badTimes = 0;
                truncated |= ReadVisits(staged, Math.Min(perDatabaseLimit, room), ct, visit =>
                {
                    if (visit.LastVisit is null && visit.RawTime != 0)
                    {
                        badTimes++;
                    }
                    rows.Add(new
                    {
                        Browser = browser,
                        Source = display,
                        LastVisited = visit.LastVisit?.ToString("u", CultureInfo.InvariantCulture) ?? "",
                        visit.Url,
                        visit.Title,
                        visit.VisitCount,
                    });
                });
                if (badTimes > 0)
                {
                    skips.Add(ScanGapKind.Damaged, display, "visit times that are out of range; those rows are shown without a time", badTimes);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add($"{display}: {ex.Message}");
                skips.Add(ScanGapKind.UnreadFile, db, ex.Message);
            }
        }

        if (rows.Count == 0 && failures.Count > 0)
        {
            throw new InvalidOperationException(
                failures.Count == 1
                    ? $"Could not read {failures[0]}"
                    : $"None of the {failures.Count} history databases could be read. First: {failures[0]}");
        }
        var note = failures.Count > 0
            ? $"{failures.Count:N0} of {databases.Count:N0} history databases could not be read ({failures[0]})."
            : null;
        return new ParseResult(rows, truncated, null, note, Completeness: skips);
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

    /// <summary>One address from a history database. <see cref="RawTime"/> is 0 when no visit is recorded.</summary>
    internal readonly record struct Visit(string Url, string Title, long? VisitCount, long RawTime, DateTimeOffset? LastVisit);

    /// <summary>
    /// Hands every address in a Chromium-family or Firefox database to <paramref name="found"/>,
    /// most recent first, up to <paramref name="limit"/>. Returns true when there are more. The
    /// layout is read from the database, not guessed from the file's name.
    /// </summary>
    internal static bool ReadVisits(StagedDatabase db, int limit, CancellationToken ct, Action<Visit> found)
    {
        using var conn = new SqliteConnection(db.ConnectionString);
        conn.Open();
        var chromium = HasColumn(conn, "urls", "last_visit_time");
        // Chromium: microseconds since 1601-01-01 UTC. Firefox: microseconds since the Unix epoch.
        var (table, time) = chromium ? ("urls", "last_visit_time") : ("moz_places", "last_visit_date");
        var count = HasColumn(conn, table, "visit_count") ? "visit_count" : "NULL";
        using var cmd = conn.CreateCommand();
        // One extra row is requested so "exactly the limit" and "more than the limit" can be told apart.
        cmd.CommandText = $"SELECT url, title, {count}, {time} FROM {table} ORDER BY {time} DESC LIMIT $limit;";
        cmd.Parameters.AddWithValue("$limit", (long)limit + 1);
        using var r = cmd.ExecuteReader();
        for (var read = 0; r.Read(); read++)
        {
            ct.ThrowIfCancellationRequested();
            if (read >= limit)
            {
                return true;
            }
            // A cell of the wrong type is a damaged cell; it must not end the read.
            var raw = r.GetValue(3) switch { long l => l, DBNull => 0L, _ => -1L };
            found(new Visit(
                Convert.ToString(r.GetValue(0), CultureInfo.InvariantCulture) ?? "",
                Convert.ToString(r.GetValue(1), CultureInfo.InvariantCulture) ?? "",
                r.GetValue(2) as long?,
                raw,
                raw <= 0 ? null : chromium ? TimelineIngester.FromWebKitMicroseconds(raw) : TimelineIngester.FromUnixMicroseconds(raw)));
        }
        return false;
    }

    private static bool HasColumn(SqliteConnection conn, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name = $column COLLATE NOCASE;";
        cmd.Parameters.AddWithValue("$table", table);
        cmd.Parameters.AddWithValue("$column", column);
        return cmd.ExecuteScalar() is long and > 0;
    }

    /// <summary>Chromium time (microseconds since 1601-01-01 UTC) as text, or "" when it is unset or out of range.</summary>
    internal static string ChromiumTimeToString(long ts) =>
        TimelineIngester.FromWebKitMicroseconds(ts)?.ToString("u", CultureInfo.InvariantCulture) ?? "";
}
