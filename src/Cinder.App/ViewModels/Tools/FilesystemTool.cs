using System.Globalization;
using Cinder.App.Services;
using Cinder.Core.Evidence;
using Cinder.Filesystems;
using Cinder.Imaging;
using Cinder.Imaging.Ewf;
using Cinder.Search;

namespace Cinder.App.ViewModels.Tools;

// ============================================================ FILESYSTEM ============

public sealed partial class FilesystemTool
{
    /// <summary>Live entries per page. Tests set a small one.</summary>
    internal int PageEntries { get; init; } = 100_000;

    /// <summary>Deleted entries per page.</summary>
    internal int PageDeleted { get; init; } = 50_000;

    /// <summary>Where the hashing settings come from. Tests hand in their own instead of the examiner's file.</summary>
    internal Func<CinderSettings> LoadSettings { get; init; } = () => SettingsStore.OpenDefault().Load();

    private RowPager? _pager;

    public override RowPager Pager => _pager ??= new RowPager(() => LoadEvidenceCommand.ExecuteAsync(EvidencePath));

    protected override async Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct)
    {
        var settings = LoadSettings();
        var page = Pager.Begin();
        var paging = new WalkOptions(MaxEntries: PageEntries, MaxDeletedEntries: PageDeleted,
            SkipEntries: page * PageEntries, SkipDeletedEntries: page * PageDeleted);
        var (rows, walk) = await Task.Run(() => Parse(evidencePath, settings, paging, ct), ct);
        ct.ThrowIfCancellationRequested();

        var more = walk.MoreEntries || walk.DeletedTruncated;
        Pager.Finish(page, more);
        var cut = !more && page == 0 ? null
            : $"Page {page + 1:N0} of this listing: up to {PageEntries:N0} entries and {PageDeleted:N0} deleted ones at a time. " +
              (more ? "This image holds more: use Next rows to go on. " : "Earlier entries are on the pages before. ") +
              "Export and bookmarks cover only the rows shown.";
        if (walk.DepthTruncated)
        {
            cut = $"{cut} Some folders were not opened because they are nested too deeply; each says so in its Note.".TrimStart();
        }
        return new ParseResult(rows, cut is not null, TruncationReason: cut, Completeness: walk.Completeness);
    }

    /// <summary>
    /// Opens the image (raw, E01 chain, AFF4, or VHD/VHDX container) and hands it to
    /// <see cref="DiscUtilsWalker"/>, which owns detection, enumeration, deleted-entry recovery
    /// and optional hashing. This method only maps <see cref="FileEntry"/> to grid rows.
    /// </summary>
    private static (List<object> Rows, WalkResult Walk) Parse(string path, CinderSettings settings, WalkOptions options, CancellationToken ct)
    {
        var cells = new List<FsCells>();
        var ext = Path.GetExtension(path).ToLowerInvariant();

        // Hash-set lookup is opt-in: it reads every file on the volume.
        HashSetService? hashSets = null;
        string? hashSetProblem = null;
        if (settings.HashFilesOnEnumerate)
        {
            if (!string.IsNullOrEmpty(settings.HashSetDatabase))
            {
                try
                {
                    hashSets = HashSetService.Open(settings.HashSetDatabase, readOnly: true);
                }
                catch (Exception ex)
                {
                    // The listing is still worth having, but "no verdict" must not read as "unknown file".
                    hashSetProblem = $"The hash set {settings.HashSetDatabase} could not be used, so files have a SHA-1 but no verdict: {ex.Message}";
                }
            }
            var hs = hashSets;
            options = options with
            {
                HashFiles = true,
                HashSizeLimitBytes = Math.Max(1, settings.HashSizeLimitMb) * 1024L * 1024L,
                Lookup = hs is null ? null : (sha1, md5) =>
                {
                    var m = hs.Lookup("sha1", sha1) ?? hs.Lookup("md5", md5);
                    return m is null ? null : new HashVerdict(m.Verdict.ToString(), m.SetName, m.Label);
                },
            };
        }

        try
        {
            WalkResult result;
            if (ext == ".e01" || EvidenceOpener.IsEwf(path))
            {
                // `using`: EwfReader holds one open FileStream per segment in the chain.
                using var ewf = EwfReader.Open(path);
                using var ewfStream = ewf.OpenStream();

                // The hashes below are what the container records about itself - an assertion
                // by whatever wrote the image, not a verification of it. Labelled so nobody
                // reads the row as a checked result; Image verify re-hashes and compares.
                cells.Add(NoteCells("[image details]",
                    $"E01 image of {ewf.MediaSize:N0} bytes ({ewf.NumberOfSectors:N0} sectors) in {ewf.SegmentCount} segment file{(ewf.SegmentCount == 1 ? "" : "s")}" +
                    (string.IsNullOrWhiteSpace(ewf.AcquisitionDate) ? ". " : $", acquired {ewf.AcquisitionDate}. ") +
                    $"Recorded in the image and NOT yet checked: MD5 {ewf.RecordedMd5 ?? "none"}, SHA-1 {ewf.RecordedSha1 ?? "none"}. " +
                    "Run Image verify to check them."));
                result = DiscUtilsWalker.Walk(ewfStream, options, ct);
            }
            else
            {
                using var stream = EvidenceOpener.OpenDisk(path);
                result = DiscUtilsWalker.Walk(stream, options, ct);
            }

            if (result.Entries.Count == 0)
            {
                var why = string.Join(" ", result.Completeness.Examples.Select(g => $"{g.What}: {g.Reason}."));
                throw new InvalidOperationException(why.Length > 0
                    ? $"Nothing in this file could be listed. {why}"
                    : "No NTFS, FAT, ext or ISO 9660 filesystem was found in this file. " +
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
            if (hashSetProblem is not null)
            {
                result.Completeness.Add(ScanGapKind.LimitReached, "Hash set", hashSetProblem);
            }
            if (options.HashFiles)
            {
                cells.Add(NoteCells("[hashing]",
                    $"Hashed {result.HashedFiles:N0} files ({result.HashedBytes:N0} bytes) and skipped {result.HashSkipped:N0}. " +
                    (hashSets is null
                        ? hashSetProblem ?? "No hash-set database is chosen in Settings, so files have a SHA-1 but no verdict."
                        : $"Verdicts come from {Path.GetFileName(settings.HashSetDatabase)}.")));
            }

            return (BuildRows(cells, options.HashFiles), result);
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
        string Verdict, string Sha1, string Modified, string Created, string Accessed, string Note,
        string Changed = "", string FnCreated = "", string FnModified = "");

    /// <summary>What the Kind column says for a row that is a remark about the image or the run, not an entry in it.</summary>
    internal const string KindNote = "Note";

    /// <summary>A row that carries a remark (image details, a hashing summary) rather than a file or folder.</summary>
    internal static FsCells NoteCells(string label, string note) =>
        new(null, "", label, KindNote, null, "", "", "", "", "", "", note);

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

        // Seven decimals only where the file system keeps them; ext and ISO 9660 as read here do not.
        var ntfs = x is not null && x.ContainsKey("mft_sequence");
        string Time(DateTimeOffset? t) => ntfs ? ExactTime.Utc(t) : Fmt(t, e.TimesAreLocalWallClock);
        string NameTime(string key) =>
            DateTimeOffset.TryParse(Get(key), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? ExactTime.Utc(t) : "";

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
            e.IsDirectory ? "Folder" : Get(DiscUtilsWalker.StreamKey).Length > 0 ? "Stream" : "File",
            // A folder has no size of its own; 0 would read as a measurement.
            e.IsDirectory || Get(DiscUtilsWalker.SizeUnknownKey).Length > 0 ? null : e.Size,
            e.IsDeleted ? "deleted" : "",
            verdict,
            Get("sha1"),
            Time(e.ModifiedUtc),
            Time(e.CreatedUtc),
            Time(e.AccessedUtc),
            string.Join(" · ", notes),
            Time(e.MetadataChangedUtc),
            NameTime(DiscUtilsWalker.FileNameCreatedKey),
            NameTime(DiscUtilsWalker.FileNameModifiedKey));
    }

    /// <summary>
    /// Turns cells into grid rows, leaving out the columns that would be empty on every row for
    /// a reason the examiner cannot see: Inode when the filesystem supplied none (FAT and
    /// ISO 9660 have no such number), Changed and the two $FILE_NAME times off NTFS, and
    /// Verdict and Sha1 when files were not hashed. Every row
    /// of one result has the same columns, the name first and the full path after the facts, which the grid and the export both rely on.
    /// </summary>
    internal static List<object> BuildRows(IReadOnlyList<FsCells> cells, bool hashed)
    {
        var withInode = cells.Any(c => c.Inode is not null);
        var ntfs = cells.Any(c => c.FnCreated.Length > 0 || c.Changed.Length > 0);
        Func<FsCells, object> shape = (withInode, ntfs, hashed) switch
        {
            (_, true, true) => c => new { c.Inode, c.Name, c.Kind, c.Size, c.Deleted, c.Verdict, c.Sha1, c.Modified, c.Path, c.Created, c.Accessed, c.Changed, c.FnCreated, c.FnModified, c.Note },
            (_, true, false) => c => new { c.Inode, c.Name, c.Kind, c.Size, c.Deleted, c.Modified, c.Path, c.Created, c.Accessed, c.Changed, c.FnCreated, c.FnModified, c.Note },
            (true, _, true) => c => new { c.Inode, c.Name, c.Kind, c.Size, c.Deleted, c.Verdict, c.Sha1, c.Modified, c.Path, c.Created, c.Accessed, c.Note },
            (true, _, false) => c => new { c.Inode, c.Name, c.Kind, c.Size, c.Deleted, c.Modified, c.Path, c.Created, c.Accessed, c.Note },
            (false, _, true) => c => new { c.Name, c.Kind, c.Size, c.Deleted, c.Verdict, c.Sha1, c.Modified, c.Path, c.Created, c.Accessed, c.Note },
            (false, _, false) => c => new { c.Name, c.Kind, c.Size, c.Deleted, c.Modified, c.Path, c.Created, c.Accessed, c.Note },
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
