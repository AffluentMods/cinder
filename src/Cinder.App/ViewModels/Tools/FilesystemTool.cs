using System.Globalization;
using Cinder.App.Services;
using Cinder.Filesystems;
using Cinder.Imaging;
using Cinder.Imaging.Ewf;
using Cinder.Search;
using DiscUtils;
using DiscUtils.Streams;

namespace Cinder.App.ViewModels.Tools;

// ============================================================ FILESYSTEM ============

public sealed partial class FilesystemTool
{
    protected override async Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct)
    {
        var settings = new SettingsStore().Load();
        var (rows, truncated) = await Task.Run(() => Parse(evidencePath, settings, ct), ct);
        return new ParseResult(rows, truncated);
    }

    /// <summary>
    /// Opens the image (raw, E01 chain, or VHD/VHDX container) and hands it to
    /// <see cref="DiscUtilsWalker"/>, which owns detection, enumeration, deleted-entry recovery
    /// and optional hashing. This method only maps <see cref="FileEntry"/> to grid rows.
    /// </summary>
    private static (List<object> Rows, bool Truncated) Parse(string path, CinderSettings settings, CancellationToken ct)
    {
        var cells = new List<FsCells>();
        var ext = Path.GetExtension(path).ToLowerInvariant();

        // Hash-set lookup is opt-in: it reads every file on the volume.
        HashSetService? hashSets = null;
        WalkOptions options;
        if (settings.HashFilesOnEnumerate)
        {
            if (!string.IsNullOrEmpty(settings.HashSetDatabase) && File.Exists(settings.HashSetDatabase))
            {
                hashSets = new HashSetService(settings.HashSetDatabase);
            }
            var hs = hashSets;
            options = new WalkOptions(
                HashFiles: true,
                HashSizeLimitBytes: Math.Max(1, settings.HashSizeLimitMb) * 1024L * 1024L,
                Lookup: hs is null ? null : (sha1, md5) =>
                {
                    var m = hs.Lookup("sha1", sha1) ?? hs.Lookup("md5", md5);
                    return m is null ? null : new HashVerdict(m.Verdict.ToString(), m.SetName, m.Label);
                });
        }
        else
        {
            options = new WalkOptions();
        }

        try
        {
            WalkResult result;
            if (ext == ".e01" || EvidenceOpener.IsEwf(path))
            {
                // `using`: EwfReader holds one open FileStream per segment in the chain.
                using var ewf = EwfReader.Open(path);
                using var ewfStream = ewf.OpenStream();

                // The hashes below are what the container records about itself — an assertion
                // by whatever wrote the image, not a verification of it. Labelled so nobody
                // reads the row as a checked result; Image verify re-hashes and compares.
                cells.Add(NoteCells("[image details]",
                    $"E01 image of {ewf.MediaSize:N0} bytes ({ewf.NumberOfSectors:N0} sectors) in {ewf.SegmentCount} segment file{(ewf.SegmentCount == 1 ? "" : "s")}" +
                    (string.IsNullOrWhiteSpace(ewf.AcquisitionDate) ? ". " : $", acquired {ewf.AcquisitionDate}. ") +
                    $"Recorded in the image and NOT yet checked: MD5 {ewf.RecordedMd5 ?? "none"}, SHA-1 {ewf.RecordedSha1 ?? "none"}. " +
                    "Run Image verify to check them."));
                result = DiscUtilsWalker.Walk(ewfStream, options, ct);
            }
            else if (ext is ".vhd" or ".vhdx")
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using VirtualDisk disk = ext == ".vhd"
                    ? new DiscUtils.Vhd.Disk(stream, Ownership.None)
                    : new DiscUtils.Vhdx.Disk(stream, Ownership.None);
                result = DiscUtilsWalker.WalkDisk(disk, options, ct);
            }
            else
            {
                using var stream = EvidenceOpener.Open(path);
                result = DiscUtilsWalker.Walk(stream, options, ct);
            }

            if (result.Entries.Count == 0)
            {
                throw new InvalidOperationException(
                    "No NTFS, FAT, ext or ISO 9660 filesystem was found in this file. " +
                    "Filesystem reads disk and partition images; other filesystems are not supported.");
            }

            foreach (var e in result.Entries)
            {
                cells.Add(ToCells(e, options.HashFiles));
            }

            if (result.DeletedRecoveryError is { } err)
            {
                cells.Add(NoteCells("[deleted entries]", $"Could not list deleted entries: {err}"));
            }
            if (result.DeletedTruncated)
            {
                cells.Add(NoteCells("[deleted entries]", "The list of deleted entries was cut short: the volume has more unused file records than Cinder lists."));
            }
            if (options.HashFiles)
            {
                cells.Add(NoteCells("[hashing]",
                    $"Hashed {result.HashedFiles:N0} files ({result.HashedBytes:N0} bytes) and skipped {result.HashSkipped:N0}. " +
                    (hashSets is null
                        ? "No hash-set database is chosen in Settings, so files have a SHA-1 but no verdict."
                        : $"Verdicts come from {Path.GetFileName(settings.HashSetDatabase)}.")));
            }

            return (BuildRows(cells, options.HashFiles), result.Truncated || result.DeletedTruncated);
        }
        finally
        {
            hashSets?.Dispose();
        }
    }

    /// <summary>
    /// Everything one row can show. A cell that is not known is null or empty, never a
    /// placeholder number: a column of zeros in an evidence table reads as data.
    /// </summary>
    internal readonly record struct FsCells(
        long? Inode, string Path, string Name, string Kind, long? Size, string Deleted,
        string Verdict, string Sha1, string Modified, string Created, string Accessed, string Note);

    /// <summary>What the Kind column says for a row that is a remark about the image or the run, not an entry in it.</summary>
    internal const string KindNote = "Note";

    /// <summary>A row that carries a remark (image details, a hashing summary) rather than a file or folder.</summary>
    internal static FsCells NoteCells(string label, string note) =>
        new(null, label, "", KindNote, null, "", "", "", "", "", "", note);

    /// <summary>
    /// The record number of an entry, when it is known: the MFT record number on NTFS, the inode
    /// number on ext. The walker reports 0 for a live entry it has no number for, and 0 is not
    /// shown as if it were one. A deleted NTFS entry always has its record number, because
    /// that is where it was found.
    /// </summary>
    internal static long? KnownInode(FileEntry e)
    {
        long? inode = e.Inode;
        if (inode is not { } n)
        {
            return null;
        }
        // Record 0 is real on NTFS (it is $MFT itself), so it is shown when the entry carries
        // the rest of an MFT reference; a bare 0 on a live entry means "not supplied".
        var hasReference = e.Extras is not null && e.Extras.ContainsKey("mft_sequence");
        return e.IsDeleted || n != 0 || hasReference ? n : null;
    }

    internal static FsCells ToCells(FileEntry e, bool hashed)
    {
        var x = e.Extras;
        string Get(string k) => x is not null && x.TryGetValue(k, out var v) ? v : "";

        var notes = new List<string>(4);
        if (hashed)
        {
            var set = Get("hash_set");
            if (set.Length > 0)
            {
                notes.Add($"{Get("verdict")} in {set}{(Get("hash_label").Length > 0 ? " (" + Get("hash_label") + ")" : "")}");
            }
            var skipped = Get("hash_skipped");
            if (skipped.Length > 0)
            {
                notes.Add($"hash skipped: {skipped}");
            }
        }
        if (Get(DiscUtilsWalker.NotDescendedKey) is { Length: > 0 } notDescended)
        {
            // The folder is listed but its contents are not. Without this the folder looks empty.
            notes.Add($"contents not listed: {notDescended}");
        }
        if (e.TimesAreLocalWallClock)
        {
            // FAT stores the device's clock with no zone. Printing it with "Z" would claim UTC.
            notes.Add("times are the device's local clock; time zone not recorded");
        }
        var own = e.IsDeleted ? Get("note") : Get("attributes");
        if (own.Length > 0)
        {
            notes.Add(own);
        }

        var verdict = e.IsDirectory || e.IsDeleted || !hashed
            ? ""
            : Get("verdict").Length > 0 ? Get("verdict") : (Get("sha1").Length > 0 ? "Unknown" : "");

        return new FsCells(
            KnownInode(e),
            e.Path,
            e.Name,
            e.IsDirectory ? "Folder" : "File",
            // A folder has no size of its own; 0 would read as a measurement.
            e.IsDirectory ? null : e.Size,
            e.IsDeleted ? "deleted" : "",
            verdict,
            Get("sha1"),
            Fmt(e.ModifiedUtc, e.TimesAreLocalWallClock),
            Fmt(e.CreatedUtc, e.TimesAreLocalWallClock),
            Fmt(e.AccessedUtc, e.TimesAreLocalWallClock),
            string.Join(" · ", notes));
    }

    /// <summary>
    /// Turns cells into grid rows, leaving out the columns that would be empty on every row for
    /// a reason the examiner cannot see: Inode when the filesystem supplied none (FAT and
    /// ISO 9660 have no such number), and Verdict and Sha1 when files were not hashed. Every row
    /// of one result has the same columns, which the grid and the export both rely on.
    /// </summary>
    internal static List<object> BuildRows(IReadOnlyList<FsCells> cells, bool hashed)
    {
        var withInode = cells.Any(c => c.Inode is not null);
        Func<FsCells, object> shape = (withInode, hashed) switch
        {
            (true, true) => c => new { c.Inode, c.Path, c.Name, c.Kind, c.Size, c.Deleted, c.Verdict, c.Sha1, c.Modified, c.Created, c.Accessed, c.Note },
            (true, false) => c => new { c.Inode, c.Path, c.Name, c.Kind, c.Size, c.Deleted, c.Modified, c.Created, c.Accessed, c.Note },
            (false, true) => c => new { c.Path, c.Name, c.Kind, c.Size, c.Deleted, c.Verdict, c.Sha1, c.Modified, c.Created, c.Accessed, c.Note },
            (false, false) => c => new { c.Path, c.Name, c.Kind, c.Size, c.Deleted, c.Modified, c.Created, c.Accessed, c.Note },
        };
        var rows = new List<object>(cells.Count);
        foreach (var c in cells)
        {
            rows.Add(shape(c));
        }
        return rows;
    }

    private static string Fmt(DateTimeOffset? t, bool localWallClock = false) =>
        t is not { } v ? ""
        : localWallClock ? v.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " (local)"
        : v.ToString("u", CultureInfo.InvariantCulture);
}
