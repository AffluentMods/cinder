using System.Globalization;
using System.Text;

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

        // $Recycle.Bin holds one folder per user, named by SID. Anything else is treated as a
        // folder that holds $I files directly.
        var bins = Directory.EnumerateDirectories(path, "S-1-*", FolderScan.TopLevel)
            .Select(d => (Owner: Path.GetFileName(d), Folder: d))
            .ToList();
        if (bins.Count == 0)
        {
            bins.Add((Owner: Path.GetFileName(path).StartsWith("S-1-", StringComparison.Ordinal) ? Path.GetFileName(path) : "", Folder: path));
        }

        int files = 0, failed = 0;
        foreach (var (owner, folder) in bins)
        {
            foreach (var f in Directory.EnumerateFiles(folder, "$I*", FolderScan.TopLevel))
            {
                ct.ThrowIfCancellationRequested();
                files++;
                try
                {
                    rows.Add(ReadEntry(f, owner));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    rows.Add(Row(owner, "", null, "", "", Path.GetFileName(f), $"Could not read: {ex.Message}"));
                }
            }
        }
        var note = files == 0
            ? "No $I files in this folder: nothing is recorded as deleted here."
            : FolderScan.Note(files, failed);
        return new ParseResult(rows, false, null, note);
    }

    private static object ReadEntry(string iFile, string owner)
    {
        var (originalPath, originalSize, deleted) = DecodeIFile(File.ReadAllBytes(iFile));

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

        DateTimeOffset? deleted = null;
        if (fileTime > 0)
        {
            try
            {
                deleted = DateTimeOffset.FromFileTime(fileTime).ToUniversalTime();
            }
            catch (ArgumentOutOfRangeException)
            {
                // Not a valid FILETIME: leave the time blank rather than fail the row.
            }
        }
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
