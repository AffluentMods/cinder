namespace Cinder.App.ViewModels.Tools;

// ===================== Amcache (Amcache.hve) =====================

public sealed partial class AmcacheTool
{
    private const int RowBudget = 25_000;

    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    private static ParseResult Parse(string path, CancellationToken ct)
    {
        var opened = HiveReader.Load(path);
        return opened.Finish(Parse(opened.Hive, path, ct));
    }

    private static ParseResult Parse(global::Registry.RegistryHive hive, string path, CancellationToken ct)
    {
        if (hive.GetKey("Root") is null)
        {
            throw new InvalidOperationException(
                $"{Path.GetFileName(path)} has no Root key, so it is not an Amcache hive. " +
                "Amcache reads Windows\\AppCompat\\Programs\\Amcache.hve.");
        }

        var rows = new List<object>();
        // Windows 10 and 11: one key per file under Root\InventoryApplicationFile.
        if (hive.GetKey(@"Root\InventoryApplicationFile") is { } inventory)
        {
            foreach (var entry in inventory.SubKeys)
            {
                ct.ThrowIfCancellationRequested();
                if (rows.Count >= RowBudget) break;
                var name = HiveReader.Value(entry, "Name");
                rows.Add(Row(entry.KeyName,
                    name.Length > 0 ? name : HiveReader.Value(entry, "ProductName"),
                    HiveReader.Value(entry, "LowerCaseLongPath"),
                    Sha1FromFileId(HiveReader.Value(entry, "FileId")),
                    HiveReader.Value(entry, "Publisher"),
                    HiveReader.Value(entry, "ProgramId"),
                    HiveReader.Value(entry, "Version"),
                    HiveReader.Value(entry, "Size"),
                    HiveReader.LastWrite(entry)));
            }
            return ParseResult.WithBudget(rows, RowBudget);
        }

        // Windows 7 and 8: Root\File\<volume GUID>\<file reference>, values named by number.
        if (hive.GetKey(@"Root\File") is { } legacy)
        {
            foreach (var volume in legacy.SubKeys)
            {
                foreach (var entry in volume.SubKeys)
                {
                    ct.ThrowIfCancellationRequested();
                    if (rows.Count >= RowBudget) break;
                    var full = HiveReader.Value(entry, "15");
                    rows.Add(Row($@"{volume.KeyName}\{entry.KeyName}",
                        full.Length > 0 ? Path.GetFileName(full.Replace('\\', Path.DirectorySeparatorChar)) : HiveReader.Value(entry, "0"),
                        full,
                        Sha1FromFileId(HiveReader.Value(entry, "101")),
                        HiveReader.Value(entry, "1"),
                        HiveReader.Value(entry, "100"),
                        HiveReader.Value(entry, "5"),
                        HiveReader.Value(entry, "6"),
                        HiveReader.LastWrite(entry)));
                }
            }
            return ParseResult.WithBudget(rows, RowBudget);
        }

        return new ParseResult(rows, false, null,
            "This Amcache hive has neither an InventoryApplicationFile nor a File key: it records no files.");
    }

    /// <summary>
    /// Amcache stores a file's SHA-1 as "0000" followed by the 40 hex digits. Only that
    /// four-character prefix is removed. Trimming every leading zero would also eat zeros that
    /// belong to the hash, and one hash in sixteen starts with one.
    /// </summary>
    internal static string Sha1FromFileId(string? fileId)
    {
        var id = (fileId ?? "").Trim();
        return id.Length == 44 && id.StartsWith("0000", StringComparison.Ordinal) ? id[4..] : id;
    }

    private static object Row(string key, string name, string path, string sha1, string publisher, string programId,
                              string version, string size, string keyLastWrite) => new
                              {
                                  Key = key,
                                  Name = name,
                                  Path = path,
                                  Sha1 = sha1,
                                  Publisher = publisher,
                                  ProgramId = programId,
                                  Version = version,
                                  Size = size,
                                  KeyLastWrite = keyLastWrite,
                              };
}

// ===================== ShimCache (SYSTEM hive) =====================

/// <summary>One decoded AppCompatCache entry: the path, and the file's last-modified time when the entry carries one.</summary>
internal readonly record struct ShimEntry(string Path, DateTimeOffset? FileModifiedUtc);
