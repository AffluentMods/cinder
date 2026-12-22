using System.Globalization;
using System.Text;

namespace Cinder.App.ViewModels.Tools;

// ============================================================ SRUM ==================

public sealed partial class SrumTool
{
    /// <summary>Rows read from each SRUM table. Each table has its own budget.</summary>
    internal const int PerTableBudget = 25_000;

    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    // Well-known SRUM extension table GUIDs.
    private const string NetworkDataTable = "{973F5D5C-1D90-4944-BE8E-24B94231A174}";
    private const string AppResourceTable = "{D10CA2FE-6FCF-4F6D-848E-B2E99266FA89}";
    private const string EnergyEstTable = "{FEE4E14F-02A9-4550-B5CE-5FA2DA202E37}";

    /// <summary>
    /// SRUDB.dat is read with the database engine that ships with Windows. On Linux and macOS
    /// the library fails with a missing-DLL message; this says what is actually going on.
    /// </summary>
    internal const string NeedsWindows =
        "SRUM can only be read when Cinder runs on Windows, because SRUDB.dat is opened with the database engine built into Windows. " +
        "Copy the file to a Windows computer and open it there.";

    /// <summary>The message to show instead of parsing, or null when SRUM can be read here.</summary>
    internal static string? PlatformProblem(bool onWindows) => onWindows ? null : NeedsWindows;

    private static ParseResult Parse(string path, CancellationToken ct)
    {
        if (PlatformProblem(OperatingSystem.IsWindows()) is { } platform)
        {
            throw new PlatformNotSupportedException(platform);
        }
        var rows = new List<object>();
        var truncated = false;
        var problems = new List<string>();
        // Work on a copy in a fresh folder so the database engine never writes beside the evidence.
        var stagingDir = Path.Combine(Path.GetTempPath(), "cinder-srum-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        var stagedDb = Path.Combine(stagingDir, Path.GetFileName(path));
        Microsoft.Database.Isam.IsamInstance? inst = null;
        try
        {
            File.Copy(path, stagedDb, overwrite: true);
            File.SetAttributes(stagedDb, FileAttributes.Normal);
            inst = new Microsoft.Database.Isam.IsamInstance(
                checkpointFileDirectoryPath: stagingDir,
                logfileDirectoryPath: stagingDir,
                temporaryDatabaseFileDirectoryPath: stagingDir,
                baseName: "edb",
                eventSource: "Cinder",
                readOnly: true,
                pageSize: 0);
            using var session = inst.CreateSession();
            session.AttachDatabase(stagedDb);
            using var db = session.OpenDatabase(stagedDb);

            // The ID → name map first (SruDbIdMapTable: IdType, IdIndex, IdBlob). IdBlob is a
            // UTF-16 string for application ids and a binary SID for user ids.
            var idMap = ReadSruDbIdMap(db, ct);

            truncated |= ReadTable(db, AppResourceTable, "application resource usage", rows, problems, ct, cur => new
            {
                Time = TryGetFiletime(cur, "TimeStamp"),
                Table = "app",
                User = ResolveId(cur, idMap, "UserId"),
                App = ResolveId(cur, idMap, "AppId"),
                // ForegroundCycleTime / BackgroundCycleTime are processor cycles, not a duration.
                Value = string.Create(CultureInfo.InvariantCulture,
                    $"foreground processor cycles {TryGetLong(cur, "ForegroundCycleTime") ?? TryGetLong(cur, "CpuForeground") ?? 0:N0} · " +
                    $"background processor cycles {TryGetLong(cur, "BackgroundCycleTime") ?? TryGetLong(cur, "CpuBackground") ?? 0:N0} · " +
                    $"bytes read {TryGetLong(cur, "ForegroundBytesRead") ?? 0:N0} · bytes written {TryGetLong(cur, "ForegroundBytesWritten") ?? 0:N0}"),
            });
            truncated |= ReadTable(db, NetworkDataTable, "network data usage", rows, problems, ct, cur => new
            {
                Time = TryGetFiletime(cur, "TimeStamp"),
                Table = "net",
                User = ResolveId(cur, idMap, "UserId"),
                App = ResolveId(cur, idMap, "AppId"),
                Value = string.Create(CultureInfo.InvariantCulture, $"sent {TryGetLong(cur, "BytesSent") ?? 0:N0} bytes · received {TryGetLong(cur, "BytesRecvd") ?? 0:N0} bytes"),
            });
            truncated |= ReadTable(db, EnergyEstTable, "energy estimate", rows, problems, ct, cur => new
            {
                Time = TryGetFiletime(cur, "TimeStamp"),
                Table = "energy",
                User = ResolveId(cur, idMap, "UserId"),
                App = ResolveId(cur, idMap, "AppId"),
                Value = string.Create(CultureInfo.InvariantCulture,
                    $"battery designed capacity {TryGetLong(cur, "DesignedCapacity") ?? 0:N0} · full charge capacity {TryGetLong(cur, "FullChargedCapacity") ?? 0:N0}"),
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var hint = ex.Message.Contains("dirty", StringComparison.OrdinalIgnoreCase)
                ? " The database was copied from a running system without a clean shutdown. Repair a copy with esentutl /p, then open the repaired copy."
                : "";
            throw new InvalidOperationException($"{Path.GetFileName(path)} could not be opened as a SRUM database: {ex.Message.TrimEnd('.')}.{hint}", ex);
        }
        finally
        {
            try { inst?.Dispose(); } catch { }
            try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }

        var note = problems.Count > 0
            ? $"Some tables could not be read completely: {string.Join("; ", problems)}"
            : rows.Count == 0 ? "This SRUM database has no rows in the application, network or energy tables." : null;
        return new ParseResult(rows, truncated, null, note);
    }

    /// <summary>
    /// Reads one table into <paramref name="rows"/> under its own budget. Returns true when the
    /// table holds more rows than the budget. A table that fails part-way is reported in
    /// <paramref name="problems"/> rather than passed off as complete.
    /// </summary>
    private static bool ReadTable(Microsoft.Database.Isam.IsamDatabase db, string table, string label,
        List<object> rows, List<string> problems, CancellationToken ct, Func<Microsoft.Database.Isam.Cursor, object> toRow)
    {
        if (!db.Exists(table))
        {
            return false;
        }
        try
        {
            using var cur = db.OpenCursor(table);
            cur.MoveBeforeFirst();
            return RowBudgets.Take(Records(cur, ct), PerTableBudget, rows, c =>
            {
                try
                {
                    return toRow(c);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return null; // one malformed record must not end the table
                }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            problems.Add($"{label}: {ex.Message}");
            return false;
        }
    }

    private static IEnumerable<Microsoft.Database.Isam.Cursor> Records(Microsoft.Database.Isam.Cursor cur, CancellationToken ct)
    {
        while (cur.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            yield return cur;
        }
    }

    /// <summary>SruDbIdMapTable: maps small integer IDs to their string AppId or binary SID.</summary>
    private static Dictionary<int, string> ReadSruDbIdMap(Microsoft.Database.Isam.IsamDatabase db, CancellationToken ct)
    {
        var map = new Dictionary<int, string>();
        if (!db.Exists("SruDbIdMapTable"))
        {
            return map;
        }
        using var cur = db.OpenCursor("SruDbIdMapTable");
        cur.MoveBeforeFirst();
        while (cur.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var idType = TryGetInt(cur, "IdType");
                var idIndex = TryGetInt(cur, "IdIndex");
                var blob = cur.Record["IdBlob"] as byte[];
                if (idIndex is null || blob is null) continue;
                // Type 3 is a user SID; everything else is a UTF-16 application id.
                map[idIndex.Value] = idType is 3 ? TrySidString(blob) : Encoding.Unicode.GetString(blob).TrimEnd('\0');
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // malformed row — skip
            }
        }
        return map;
    }

    private static int? TryGetInt(Microsoft.Database.Isam.Cursor cur, string col)
    {
        try
        {
            return cur.Record[col] switch
            {
                int i => i,
                short s => s,
                byte b => b,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static long? TryGetLong(Microsoft.Database.Isam.Cursor cur, string col)
    {
        try
        {
            return cur.Record[col] switch
            {
                long l => l,
                int i => i,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static string TryGetFiletime(Microsoft.Database.Isam.Cursor cur, string col)
    {
        try
        {
            var v = cur.Record[col];
            if (v is DateTime dt) return dt.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture);
            if (v is long ft && ft > 0)
            {
                return DateTime.FromFileTimeUtc(ft).ToString("u", CultureInfo.InvariantCulture);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // unreadable or out-of-range value
        }
        return "";
    }

    private static string ResolveId(Microsoft.Database.Isam.Cursor cur,
        Dictionary<int, string> idMap, string column)
    {
        var idx = TryGetInt(cur, column);
        if (idx is null) return "";
        return idMap.GetValueOrDefault(idx.Value, $"id#{idx.Value}");
    }

    /// <summary>Format a binary SID as the canonical S-1-… string. Returns "" on malformed input.</summary>
    internal static string TrySidString(byte[] sid)
    {
        // SID layout: revision (1 byte) | subAuthCount (1) | authority (6 BE) | subAuths (4 each LE)
        if (sid.Length < 8) return "";
        int rev = sid[0];
        int count = sid[1];
        if (sid.Length < 8 + 4 * count) return "";
        long authority = ((long)sid[2] << 40) | ((long)sid[3] << 32) | ((long)sid[4] << 24) |
                         ((long)sid[5] << 16) | ((long)sid[6] << 8) | sid[7];
        var sb = new StringBuilder().Append("S-").Append(rev).Append('-').Append(authority);
        for (int i = 0; i < count; i++)
        {
            sb.Append('-').Append(BitConverter.ToUInt32(sid, 8 + 4 * i));
        }
        return sb.ToString();
    }
}
