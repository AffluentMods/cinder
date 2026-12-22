using System.Globalization;
using System.Text;
using Cinder.Core.Evidence;

namespace Cinder.App.ViewModels.Tools;

// ============================================================ RECYCLE BIN =========
// Windows $I metadata files. Format:
//   v1 (Vista / 7): version(8) | original size(8) | deletion FILETIME(8) | UTF-16 path[260 chars]
//   v2 (Win10+):    version(8) | original size(8) | deletion FILETIME(8) | path length in chars(4) | UTF-16 path
// The companion $R file (or directory) carries the deleted content.

public sealed partial class RecycleBinTool
{
    public override bool AcceptsFolder => true;

    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    private static ParseResult Parse(string path, CancellationToken ct)
    {
        var rows = new List<object>();
        if (File.Exists(path))
        {
            if (!Path.GetFileName(path).StartsWith("$I", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Recycle Bin reads the $I files that record each deletion. Pick a $I file, a $Recycle.Bin folder, or a user's folder inside it.");
            }
            rows.Add(ReadEntry(path, owner: ""));
            return new ParseResult(rows);
        }

        int files = 0, failed = 0;
        var coverage = new ScanCompleteness();
        var isBin = NamesABin(path);
        foreach (var f in EvidenceFolder.Files(path, coverage, ct))
        {
            var folder = Path.GetRelativePath(path, Path.GetDirectoryName(f) ?? path);
            var parts = folder.Split(Path.DirectorySeparatorChar);
            isBin |= parts.Any(p => p.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) || p.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase));
            // A deleted folder keeps its content under $R; a file in there with such a name is
            // something the user deleted, not a deletion record.
            if (!Path.GetFileName(f).StartsWith("$I", StringComparison.OrdinalIgnoreCase) ||
                parts.Any(p => p.StartsWith("$R", StringComparison.OrdinalIgnoreCase) && !p.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            files++;
            // One folder per user, named by the user's security identifier.
            var parent = Path.GetFileName(Path.GetDirectoryName(f)) ?? "";
            var owner = parent.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) ? parent : "";
            try
            {
                rows.Add(ReadEntry(f, owner));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                coverage.Add(ScanGapKind.UnreadFile, f, ex.Message);
                rows.Add(Row(owner, "", null, "", "", Path.GetFileName(f), $"Could not read: {ex.Message}"));
            }
        }
        if (files == 0 && !isBin)
        {
            throw new InvalidOperationException(
                "This is not a Recycle Bin folder: it holds no $I files and no user folders (S-1-...). That says nothing about what was deleted. " +
                "Pick the hidden folder $Recycle.Bin at the top of a volume, or a user's folder inside it.");
        }
        return new ParseResult(rows, Completeness: coverage,
            Note: files == 0 ? "No $I files in this Recycle Bin: nothing is recorded as deleted here." : FolderScan.Note(files, failed));
    }

    private static bool NamesABin(string path)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        return name.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) || name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>$I files are a few hundred bytes. Anything much larger with that name is something else.</summary>
    private const long MaxIFileBytes = 64 * 1024;

    /// <summary>Reads and decodes a $I file, refusing one too large to be a deletion record before loading it.</summary>
    internal static (string OriginalPath, long OriginalSize, DateTimeOffset? DeletedUtc) ReadIFile(string path)
    {
        var length = new FileInfo(path).Length;
        if (length > MaxIFileBytes)
        {
            throw new InvalidOperationException($"The file is {length:N0} bytes, which is too large to be a deletion record.");
        }
        return DecodeIFile(File.ReadAllBytes(path));
    }

    private static object ReadEntry(string iFile, string owner)
    {
        var (originalPath, originalSize, deleted) = ReadIFile(iFile);

        // The deleted content sits beside the $I file under the same name with $R.
        var rPath = Path.Combine(Path.GetDirectoryName(iFile) ?? "", "$R" + Path.GetFileName(iFile)[2..]);
        var content = File.Exists(rPath) ? string.Create(CultureInfo.InvariantCulture, $"file, {new FileInfo(rPath).Length:N0} bytes")
            : Directory.Exists(rPath) ? "folder"
            : "missing (the deleted content is not in this folder)";

        return Row(owner, originalPath, originalSize,
            deleted?.ToString("u", CultureInfo.InvariantCulture) ?? "", content, Path.GetFileName(iFile), "");
    }

    /// <summary>
    /// Decodes a $I file: where the item was deleted from, how big it was, and when. Throws
    /// when the file is too short to be a $I record.
    /// </summary>
    internal static (string OriginalPath, long OriginalSize, DateTimeOffset? DeletedUtc) DecodeIFile(byte[] data)
    {
        if (data.Length < 24)
        {
            throw new InvalidOperationException($"The $I file is only {data.Length} bytes; a deletion record is at least 24.");
        }
        var version = BitConverter.ToInt64(data, 0);
        var size = BitConverter.ToInt64(data, 8);
        var fileTime = BitConverter.ToInt64(data, 16);

        string path;
        if (version == 2)
        {
            if (data.Length < 28)
            {
                throw new InvalidOperationException("The $I file ends before its path length field.");
            }
            long byteCount = Math.Max(0, BitConverter.ToInt32(data, 24)) * 2L;
            byteCount = Math.Min(byteCount, data.Length - 28);
            path = Encoding.Unicode.GetString(data, 28, (int)byteCount);
        }
        else
        {
            // Version 1: a fixed 520-byte UTF-16 field starting at offset 24.
            path = Encoding.Unicode.GetString(data, 24, Math.Min(data.Length, 24 + 520) - 24);
        }
        var nul = path.IndexOf('\0');
        if (nul >= 0)
        {
            path = path[..nul];
        }

        // Not a valid FILETIME: the time is left blank rather than failing the row.
        var deleted = Cinder.App.Services.TimelineIngester.FromFileTime(fileTime);
        return (path, size, deleted);
    }

    private static object Row(string owner, string originalPath, long? originalSize, string deleted,
                              string content, string recordFile, string note) => new
                              {
                                  Owner = owner,
                                  OriginalPath = originalPath,
                                  OriginalSize = originalSize,
                                  Deleted = deleted,
                                  Content = content,
                                  RecordFile = recordFile,
                                  Note = note,
                              };
}
