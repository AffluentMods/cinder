using System.Globalization;
using System.Text;
using Cinder.Core.Evidence;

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
        var coverage = new ScanCompleteness();
        StagedDatabase? staged = null;
        Microsoft.Database.Isam.IsamInstance? inst = null;
        try
        {
            // Work on a copy in a fresh folder so the database engine never writes beside the evidence.
            staged = new StagedDatabase(path, coverage, fileName: Path.GetFileName(path));
            var (stagingDir, stagedDb) = (staged.Folder, staged.Path);
            inst = new Microsoft.Database.Isam.IsamInstance(
                checkpointFileDirectoryPath: stagingDir,
                logfileDirectoryPath: stagingDir,
                temporaryDatabaseFileDirectoryPath: stagingDir,
                baseName: "edb",
                eventSource: "Cinder",
                readOnly: true,
                pageSize: PageSize(stagedDb));
            using var session = inst.CreateSession();
            session.AttachDatabase(stagedDb);
            using var db = session.OpenDatabase(stagedDb);

            // The ID → name map first (SruDbIdMapTable: IdType, IdIndex, IdBlob). IdBlob is a
            // UTF-16 string for application ids and a binary SID for user ids.
            var idMap = ReadSruDbIdMap(db, path, coverage, ct);

            truncated |= ReadTable(db, AppResourceTable, "application resource usage", path, rows, problems, coverage, ct, cur => new
            {
                Time = TryGetFiletime(cur, "TimeStamp"),
                Table = "app",
                User = ResolveId(cur, idMap, "UserId"),
                App = ResolveId(cur, idMap, "AppId"),
                // ForegroundCycleTime / BackgroundCycleTime are processor cycles, not a duration.
                Value = string.Create(CultureInfo.InvariantCulture,
                    $"foreground processor cycles {Amount(cur, "ForegroundCycleTime", "CpuForeground")} · " +
                    $"background processor cycles {Amount(cur, "BackgroundCycleTime", "CpuBackground")} · " +
                    $"bytes read {Amount(cur, "ForegroundBytesRead")} · bytes written {Amount(cur, "ForegroundBytesWritten")}"),
            });
            truncated |= ReadTable(db, NetworkDataTable, "network data usage", path, rows, problems, coverage, ct, cur => new
            {
                Time = TryGetFiletime(cur, "TimeStamp"),
                Table = "net",
                User = ResolveId(cur, idMap, "UserId"),
                App = ResolveId(cur, idMap, "AppId"),
                Value = string.Create(CultureInfo.InvariantCulture, $"bytes sent {Amount(cur, "BytesSent")} · bytes received {Amount(cur, "BytesRecvd")}"),
            });
            truncated |= ReadTable(db, EnergyEstTable, "energy estimate", path, rows, problems, coverage, ct, cur => new
            {
                Time = TryGetFiletime(cur, "TimeStamp"),
                Table = "energy",
                User = ResolveId(cur, idMap, "UserId"),
                App = ResolveId(cur, idMap, "AppId"),
                Value = string.Create(CultureInfo.InvariantCulture,
                    $"battery designed capacity {Amount(cur, "DesignedCapacity")} · full charge capacity {Amount(cur, "FullChargedCapacity")}"),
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
            // The engine lets go of the copy first, so the copy can be removed.
            try { inst?.Dispose(); } catch { }
            staged?.Dispose();
        }

        var note = problems.Count > 0
            ? $"Some tables could not be read completely: {string.Join("; ", problems)}"
            : rows.Count == 0 ? "This SRUM database has no rows in the application, network or energy tables." : null;
        return new ParseResult(rows, truncated, null, note, Completeness: coverage);
    }

    /// <summary>
    /// The page size written in the database's own header, which the engine has to be told
    /// before it opens the file. A value of 0 in the header means the original 4 KB.
    /// </summary>
    internal static int PageSize(string path)
    {
        const uint Signature = 0x89ABCDEF;
        using var fs = File.OpenRead(path);
        var header = new byte[240];
        if (fs.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length
            || BitConverter.ToUInt32(header, 4) != Signature)
        {
            throw new InvalidDataException("it is not a database of the kind Windows keeps SRUM in");
        }
        return BitConverter.ToInt32(header, 236) switch
        {
            0 => 4096,
            var size and (2048 or 4096 or 8192 or 16384 or 32768) => size,
            var size => throw new InvalidDataException($"its header gives a page size of {size:N0} bytes, which is not possible"),
        };
    }

    /// <summary>
    /// Reads one table into <paramref name="rows"/> under its own budget. Returns true when the
    /// table holds more rows than the budget. A table that fails part-way is reported in
    /// <paramref name="problems"/> rather than passed off as complete.
    /// </summary>
    private static bool ReadTable(Microsoft.Database.Isam.IsamDatabase db, string table, string label,
        string path, List<object> rows, List<string> problems, ScanCompleteness coverage, CancellationToken ct, Func<Microsoft.Database.Isam.Cursor, object> toRow)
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
                    // One malformed record must not end the table, and must not vanish either.
                    coverage.Add(ScanGapKind.Damaged, path, $"a record of the {label} table: {ex.Message}");
                    return null;
                }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            problems.Add($"{label}: {ex.Message}");
            coverage.Add(ScanGapKind.Damaged, path, $"the {label} table could not be read to its end: {ex.Message}");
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
    private static Dictionary<int, string> ReadSruDbIdMap(
        Microsoft.Database.Isam.IsamDatabase db, string path, ScanCompleteness coverage, CancellationToken ct)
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
                // The rows that point at this entry still show its number, as "id#…".
                coverage.Add(ScanGapKind.Damaged, path, $"an entry of the table that names applications and users: {ex.Message}");
            }
        }
        return map;
    }

    /// <summary>A column's value, or null when this version of the table has no such column.</summary>
    private static object? Value(Microsoft.Database.Isam.Cursor cur, string col)
    {
        if (!cur.TableDefinition.Columns.Contains(col))
        {
            return null;
        }
        try
        {
            return cur.Record[col];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Unreadable;   // the rest of the row is still worth showing
        }
    }

    /// <summary>Stands in for a value that is there and could not be read, which is not the same as one that is absent.</summary>
    internal const string Unreadable = "unreadable";

    private static int? TryGetInt(Microsoft.Database.Isam.Cursor cur, string col) =>
        ToNumber(Value(cur, col)) is { } n and >= int.MinValue and <= int.MaxValue ? (int)n : null;

    /// <summary>The first of <paramref name="columns"/> that has a value, or "not recorded": a missing amount is not zero.</summary>
    private static string Amount(Microsoft.Database.Isam.Cursor cur, params string[] columns)
    {
        foreach (var col in columns)
        {
            var value = Value(cur, col);
            if (ToNumber(value) is { } n)
            {
                return n.ToString("N0", CultureInfo.InvariantCulture);
            }
            if (ReferenceEquals(value, Unreadable))
            {
                return Unreadable;
            }
        }
        return NotRecorded;
    }

    /// <summary>What an amount reads when the database holds none.</summary>
    internal const string NotRecorded = "not recorded";

    /// <summary>
    /// A database value as a number, whichever integer width the table uses for it. The widths
    /// differ between Windows versions, and one that was not expected used to read as zero.
    /// </summary>
    internal static decimal? ToNumber(object? value) => value switch
    {
        long l => l,
        int i => i,
        uint ui => ui,
        ulong ul => ul,
        short s => s,
        ushort us => us,
        byte b => b,
        sbyte sb => sb,
        _ => null,
    };

    private static string TryGetFiletime(Microsoft.Database.Isam.Cursor cur, string col) => SrumTime(Value(cur, col));

    /// <summary>
    /// A SRUM time as text. The table stores UTC, and the database library hands it over with no
    /// zone attached; converting that "to UTC" would shift it by this workstation's own offset.
    /// </summary>
    internal static string SrumTime(object? value)
    {
        if (ReferenceEquals(value, Unreadable))
        {
            return Unreadable;
        }
        DateTime? utc = value switch
        {
            DateTime { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
            DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
            long ft => Cinder.App.Services.TimelineIngester.FromFileTime(ft)?.UtcDateTime,
            _ => null,
        };
        return utc?.ToString("u", CultureInfo.InvariantCulture) ?? "";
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
