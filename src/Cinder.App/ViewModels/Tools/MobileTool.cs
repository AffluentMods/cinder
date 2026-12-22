using System.Globalization;
using System.Text;
using Cinder.Core.Evidence;
using Microsoft.Data.Sqlite;

namespace Cinder.App.ViewModels.Tools;

// ============================================================ MOBILE BACKUPS ========

public sealed partial class MobileTool
{
    private const int RowBudget = 50_000;

    public override bool AcceptsFolder => true;

    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    private static ParseResult Parse(string root, CancellationToken ct)
    {
        // Android adb backup: a single .ab file, detected by extension or by its first bytes.
        if (File.Exists(root))
        {
            if (Path.GetExtension(root).Equals(".ab", StringComparison.OrdinalIgnoreCase) || LooksLikeAdbBackup(root))
            {
                return ParseAdbBackup(root, ct);
            }
            throw new InvalidOperationException(
                "This file is not an Android backup (.ab). For an iPhone or iPad backup, pick the backup folder " +
                "that contains Manifest.db instead of a file inside it.");
        }

        var manifestPath = Path.Combine(root, "Manifest.db");
        if (!File.Exists(manifestPath))
        {
            throw new InvalidOperationException(
                "This folder has no Manifest.db, so it is not an iPhone or iPad backup folder. " +
                "Pick the folder named with the device identifier, inside the MobileSync Backup folder.");
        }

        var rows = new List<object>();
        bool truncated;
        try
        {
            // A private copy, so a running Finder or iTunes does not hold the file against us.
            using var staged = new StagedDatabase(manifestPath);
            using var conn = new SqliteConnection(staged.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            // Files: fileID (SHA-1 of domain-relativePath, also the stored file's name), domain,
            // relativePath, flags (1 file, 2 folder, 4 link).
            cmd.CommandText = """
                SELECT domain, relativePath, fileID, flags
                FROM Files
                ORDER BY domain, relativePath
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", RowBudget + 1);
            using var r = cmd.ExecuteReader();
            truncated = RowBudgets.Take(Records(r, ct), RowBudget, rows, rec => Row(
                rec.IsDBNull(0) ? "" : rec.GetString(0),
                (rec.IsDBNull(3) ? 0 : rec.GetInt64(3)) switch { 1 => "file", 2 => "folder", 4 => "link", var f => $"flags {f}" },
                rec.IsDBNull(1) ? "" : rec.GetString(1),
                "",
                null,
                rec.IsDBNull(2) ? "" : rec.GetString(2)));
        }
        catch (SqliteException ex)
        {
            throw new InvalidOperationException(
                $"Manifest.db could not be read: {ex.Message}. If the backup is encrypted, Manifest.db is encrypted too, " +
                "and Cinder cannot open encrypted iPhone backups yet.", ex);
        }
        return new ParseResult(rows, truncated);
    }

    private static IEnumerable<SqliteDataReader> Records(SqliteDataReader reader, CancellationToken ct)
    {
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            yield return reader;
        }
    }

    private static object Row(string domain, string kind, string path, string modified, long? sizeBytes, string backupFileId) => new
    {
        Domain = domain,
        Kind = kind,
        Path = path,
        Modified = modified,
        SizeBytes = sizeBytes,
        BackupFileId = backupFileId,
    };

    /// <summary>
    /// Magic check for Android adb-backup files. The format starts with the literal ASCII
    /// header "ANDROID BACKUP" on its own line.
    /// </summary>
    private static bool LooksLikeAdbBackup(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> head = stackalloc byte[14];
            return fs.ReadAtLeast(head, 14, throwOnEndOfStream: false) == 14 && head.SequenceEqual("ANDROID BACKUP"u8);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Lists an Android adb backup (.ab). The file's first 4 lines are a text header:
    ///   ANDROID BACKUP\n
    ///   &lt;version&gt;\n     (1, 2, 3, 4, or 5)
    ///   &lt;compression&gt;\n (0 = none, 1 = deflate)
    ///   &lt;encryption&gt;\n  ("none" or "AES-256")
    /// Followed by the payload - a TAR archive that, if compression=1, is a zlib stream.
    /// </summary>
    private static ParseResult ParseAdbBackup(string path, CancellationToken ct)
    {
        var rows = new List<object>();
        using var fs = File.OpenRead(path);
        // Read header (up to 256 bytes - generous; 4 short lines).
        var headerBytes = new byte[256];
        var n = fs.ReadAtLeast(headerBytes, headerBytes.Length, throwOnEndOfStream: false);
        var lines = Encoding.ASCII.GetString(headerBytes, 0, n).Split('\n');
        if (lines.Length < 5 || !lines[0].StartsWith("ANDROID BACKUP", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("This file does not start with a complete Android backup header, so it cannot be read as an .ab backup.");
        }
        var compression = lines[2].Trim();
        var encryption = lines[3].Trim();
        if (!string.Equals(encryption, "none", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"This Android backup is encrypted ({encryption}). Cinder cannot open encrypted backups yet.");
        }
        // The payload starts after the 4th newline.
        int payloadOffset = 0, newlines = 0;
        for (int i = 0; i < n; i++)
        {
            if (headerBytes[i] == (byte)'\n' && ++newlines == 4)
            {
                payloadOffset = i + 1;
                break;
            }
        }
        fs.Seek(payloadOffset, SeekOrigin.Begin);

        var truncated = false;
        Stream tarStream = fs;
        if (compression == "1")
        {
            tarStream = new System.IO.Compression.ZLibStream(fs, System.IO.Compression.CompressionMode.Decompress, leaveOpen: true);
        }
        var tracked = new TrackedStream(tarStream);
        try
        {
            using var tarReader = new System.Formats.Tar.TarReader(tracked, leaveOpen: true);
            while (tarReader.GetNextEntry() is { } entry)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.EntryType is System.Formats.Tar.TarEntryType.Directory) continue;
                if (rows.Count >= RowBudget)
                {
                    truncated = true;
                    break;
                }
                // Android tar layout: apps/<package>/…, shared/0/<paths>
                var key = entry.Name;
                rows.Add(Row(
                    AdbDomain(key),
                    entry.EntryType is System.Formats.Tar.TarEntryType.SymbolicLink ? "link" : "file",
                    key,
                    entry.ModificationTime.UtcDateTime.ToString("u", CultureInfo.InvariantCulture),
                    entry.Length,
                    ""));
            }
            // Android ends a backup with two empty blocks, which stop the reader before the end of
            // the data. Running into the end instead means the last part is not there.
            if (!truncated && tracked.HitEnd)
            {
                throw new EndOfStreamException("The file ends in the middle of the archive.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not InvalidOperationException)
        {
            if (rows.Count == 0)
            {
                throw new InvalidOperationException(
                    $"The backup's contents could not be listed: {ex.Message}. The file may be cut short or damaged.", ex);
            }
            var skips = new ScanCompleteness();
            skips.Add(ScanGapKind.Damaged, Path.GetFileName(path), $"the archive could not be read past entry {rows.Count:N0}: {ex.Message}");
            return new ParseResult(rows, Truncated: true, Completeness: skips,
                TruncationReason: $"Showing the {rows.Count:N0} files listed before the backup broke off ({ex.Message.TrimEnd('.')}). " +
                                  "It is cut short or damaged at that point, so later files, if there are any, are not shown.");
        }
        return new ParseResult(rows, truncated);
    }

    /// <summary>The app package (or "shared") an entry of an adb backup belongs to, from its path.</summary>
    internal static string AdbDomain(string entryPath)
    {
        const string Apps = "apps/";
        if (entryPath.StartsWith(Apps, StringComparison.Ordinal))
        {
            var slash = entryPath.IndexOf('/', Apps.Length);
            return slash > Apps.Length ? entryPath[Apps.Length..slash] : entryPath[Apps.Length..];
        }
        return entryPath.StartsWith("shared/", StringComparison.Ordinal) ? "shared" : "";
    }
}
