using System.Security.Cryptography;
using Cinder.Core.Evidence;
using DiscUtils;
using DiscUtils.Ext;
using DiscUtils.Fat;
using DiscUtils.Iso9660;
using DiscUtils.Ntfs;

namespace Cinder.Filesystems;

// CA1416: DiscUtils annotates NtfsFileSystem and its Internals MFT API as Windows-only. The
// annotation is earned by the *write* path - formatting and creating files go through
// System.Security.Principal.SecurityIdentifier, which throws on Linux - but this walker only
// reads, and the read path is pure managed parsing of on-disk structures with no OS
// dependency. DiscUtilsWalkerTests runs against a checked-in NTFS image on Linux in CI, which
// is what makes suppressing the analyzer here a verified decision rather than a hopeful one.
// Nothing in this file may call a DiscUtils NTFS write API.
#pragma warning disable CA1416

/// <summary>A hash-set answer for one file, kept free of any dependency on the search project.</summary>
public sealed record HashVerdict(string Verdict, string SetName, string? Label);

/// <summary>
/// Tunables for a walk. <c>SkipEntries</c> and <c>SkipDeletedEntries</c> are how a caller reads
/// past the two limits: walk again with them raised by the limits, and the listing continues
/// where the previous one stopped (the order of a walk over the same image never changes).
/// </summary>
public sealed record WalkOptions(
    int MaxEntries = 25_000,
    int MaxDeletedEntries = 10_000,
    bool HashFiles = false,
    long HashSizeLimitBytes = 64L * 1024 * 1024,
    long HashTotalLimitBytes = 8L * 1024 * 1024 * 1024,
    Func<string, string, HashVerdict?>? Lookup = null,
    int MaxDepth = 128,
    int MaxPathLength = 4096,
    int SkipEntries = 0,
    int SkipDeletedEntries = 0);

/// <summary>What a walk produced, with the truncation flags a caller must surface.</summary>
public sealed class WalkResult
{
    public List<FileEntry> Entries { get; } = new();

    /// <summary>Folders, records and volumes the walk could not read. Limits are in the flags below.</summary>
    public ScanCompleteness Completeness { get; } = new();

    /// <summary>True when more live entries follow the last one listed (read on with <c>SkipEntries</c>).</summary>
    public bool MoreEntries { get; set; }

    internal long LiveSeen { get; set; }
    internal long LiveListed { get; set; }
    internal long DeletedSeen { get; set; }
    internal long DeletedListed { get; set; }

    public bool Truncated { get; set; }
    public bool DeletedTruncated { get; set; }

    /// <summary>
    /// True when at least one directory was listed but not descended into because it sat at
    /// <see cref="WalkOptions.MaxDepth"/> or its path exceeded <see cref="WalkOptions.MaxPathLength"/>.
    /// <see cref="Truncated"/> is set as well, so a caller that only checks that flag still
    /// tells the user the listing is incomplete.
    /// </summary>
    public bool DepthTruncated { get; set; }
    public long HashedFiles { get; set; }
    public long HashedBytes { get; set; }
    public long HashSkipped { get; set; }
    public List<string> Detected { get; } = new();
    public string? DeletedRecoveryError { get; set; }
}

/// <summary>
/// Filesystem enumeration over DiscUtils: NTFS / FAT / ext2-4 / ISO 9660, either a single
/// volume or a whole disk walked partition by partition. Hidden and system files are listed like
/// any other. Produces typed <see cref="FileEntry"/> records with optional MD5 + SHA-1 per file
/// and a hash-set verdict. On NTFS, times and sizes come from each file's own MFT record rather
/// than the copy in its folder's index, alternate data streams are listed beside their file, and
/// the names and folders of deleted files are recovered from records that are no longer in use.
/// Only NTFS's own metafiles ($MFT, $LogFile, $Extend) are left out.
/// </summary>
public static partial class DiscUtilsWalker
{
    /// <summary>
    /// <see cref="FileEntry.Extras"/> key that says how an entry's timestamps relate to UTC.
    /// Absent means they are UTC instants, as the field names say.
    /// </summary>
    public const string TimeBasisKey = "time_basis";

    /// <summary>
    /// <see cref="TimeBasisKey"/> value for FAT: the volume records local wall-clock time and
    /// no zone. The entry's timestamp fields carry that wall-clock reading unchanged (offset
    /// +00:00 is a placeholder, not a claim); converting it to an instant needs the zone of
    /// the machine that wrote the volume, which the evidence does not record.
    /// </summary>
    public const string TimeBasisLocalUnknownZone = "local-unknown-zone";

    /// <summary><see cref="FileEntry.Extras"/> key on an alternate data stream: the stream's own name.</summary>
    public const string StreamKey = "ads";

    /// <summary><see cref="FileEntry.Extras"/> key set when <see cref="FileEntry.Size"/> is not known (and holds 0).</summary>
    public const string SizeUnknownKey = "size_unknown";

    /// <summary>
    /// <see cref="FileEntry.Extras"/> keys for the times in an NTFS $FILE_NAME attribute. Windows
    /// writes those itself, so a file whose main times were set by a program still shows here
    /// when its name was really created.
    /// </summary>
    public const string FileNameCreatedKey = "fn_created", FileNameModifiedKey = "fn_modified",
        FileNameChangedKey = "fn_changed", FileNameAccessedKey = "fn_accessed";

    /// <summary>What the path of a deleted entry starts with, after the partition label.</summary>
    public const string DeletedPrefix = "[deleted]";

    /// <summary><see cref="FileEntry.Extras"/> key set on a directory that was listed but not walked.</summary>
    public const string NotDescendedKey = "not_descended";

    public static WalkResult Walk(Stream image, WalkOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        var o = options ?? new WalkOptions();
        var r = new WalkResult();

        EvidenceVolumes.Visit(image, (s, label) => TryVolume(s, label, r, o, ct), r.Completeness, ct: ct);
        return r;
    }

    /// <summary>Walks a virtual disk, partitioned or not.</summary>
    public static WalkResult WalkDisk(VirtualDisk disk, WalkOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(disk);
        return Walk(disk.Content, options, ct);
    }

    /// <summary>
    /// Lists one volume. False when it is none of the file systems read here. Once it is
    /// recognised the answer is true whatever happens next: a volume that breaks half way is a
    /// damaged NTFS volume, not "something other than NTFS".
    /// </summary>
    private static bool TryVolume(Stream s, string prefix, WalkResult r, WalkOptions o, CancellationToken ct)
    {
        if (Detects(s, CDReader.Detect))
        {
            return List("ISO 9660", "iso9660", () => new CDReader(s, joliet: true), fs => WalkFileSystem(fs, prefix, r, o, ct));
        }
        if (Detects(s, NtfsFileSystem.Detect))
        {
            return List("NTFS", "ntfs", () => OpenNtfs(s), fs =>
            {
                WalkFileSystem(fs, prefix, r, o, ct);
                WalkDeletedMft(fs, prefix, r, o, ct);
            });
        }
        if (Detects(s, FatFileSystem.Detect))
        {
            // FAT stores local wall-clock time with no zone. DiscUtils' default converter
            // "fixes" that by assuming the zone of the machine doing the reading, so the same
            // image produced different timestamps on different examiners' workstations. The
            // identity converter hands back what is on disk; the entries are marked so nobody
            // mistakes it for UTC.
            return List("FAT", "fat", () => new FatFileSystem(s, DiscUtils.Streams.Ownership.None, static (time, _) => time),
                fs => WalkFileSystem(fs, prefix, r, o, ct, TimeBasisLocalUnknownZone));
        }
        // ExtFileSystem has no Detect helper, so look for the superblock magic.
        if (EvidenceVolumes.At(s, 1080, [0x53, 0xEF]))
        {
            return List("ext", "ext", () => new ExtFileSystem(s), fs => WalkFileSystem(fs, prefix, r, o, ct));
        }
        return false;

        bool List<T>(string name, string id, Func<T> open, Action<T> walk) where T : DiscFileSystem
        {
            try
            {
                s.Position = 0;
                using var fs = open();
                r.Detected.Add(id);
                walk(fs);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                r.Completeness.Add(ScanGapKind.UnreadVolume, prefix.Length > 0 ? prefix : "the volume",
                    $"its {name} file system is damaged: {ex.Message}");
            }
            return true;
        }
    }

    private static bool Detects(Stream s, Func<Stream, bool> detect)
    {
        try
        {
            s.Position = 0;
            return detect(s);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;   // too short, or not even close to this format
        }
    }

    /// <summary>
    /// Breadth-first walk of the live directory tree. Bounded three ways, because the tree is
    /// whatever the image says it is: by entry count, by depth and by path length. A directory
    /// whose entry points back at one of its ancestors is an endless tree, and without the
    /// last two it is walked until the entry budget runs out with every path longer than the
    /// one before.
    /// </summary>
    internal static void WalkFileSystem(DiscFileSystem fs, string prefix, WalkResult r, WalkOptions o, CancellationToken ct, string? timeBasis = null)
    {
        var ntfs = fs as NtfsFileSystem;
        var mft = ntfs?.GetMasterFileTable();
        var queue = new Queue<(DiscDirectoryInfo Dir, int Depth, Dictionary<string, string>? Extras)>();
        queue.Enqueue((fs.Root, 0, null));

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth, dirExtras) = queue.Dequeue();

            // GetDirectories()/GetFiles() return typed infos; GetFileSystemInfos() returns the
            // base type, which would make `is DiscFileInfo` false for every entry and silently
            // zero every size, skip every hash and never descend a subdirectory.
            DiscDirectoryInfo[] subdirs;
            DiscFileInfo[] files;
            try
            {
                subdirs = [.. dir.GetDirectories()];
                files = [.. dir.GetFiles()];
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The folder is in the listing already; say on its row and in the banner that
                // what it holds is not.
                dirExtras?[NotDescendedKey] = "the folder could not be read: " + ex.Message;
                r.Completeness.Add(ScanGapKind.UnreadFolder, prefix + PathOf(dir), ex.Message);
                continue;
            }

            foreach (var d in subdirs)
            {
                ct.ThrowIfCancellationRequested();
                if (!ListLive(d, isDir: true, out var extras))
                {
                    return;
                }
                var stop = depth + 1 >= o.MaxDepth ? $"depth limit ({o.MaxDepth}) reached"
                    : SafeFullNameLength(d) > o.MaxPathLength ? $"path longer than {o.MaxPathLength} characters"
                    : null;
                if (stop is null)
                {
                    queue.Enqueue((d, depth + 1, extras));
                    continue;
                }
                extras?[NotDescendedKey] = stop;
                r.DepthTruncated = true;
                r.Truncated = true;
            }

            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                if (!ListLive(f, isDir: false, out _))
                {
                    return;
                }
            }
        }

        // Adds an entry and its alternate data streams. False when the page is full. The extras
        // are null when the entry belongs to an earlier page and was only counted.
        bool ListLive(DiscFileSystemInfo e, bool isDir, out Dictionary<string, string>? extras)
        {
            extras = null;
            var slot = Take();
            if (slot == Slot.Full)
            {
                return false;
            }

            // On NTFS the streams have to be known even for an entry of an earlier page, or the
            // count that decides where this page starts would be off.
            var facts = ntfs is null ? null : NtfsFacts.Read(ntfs, mft!, PathOf(e), isDir, r.Completeness, prefix);
            if (slot == Slot.Listed)
            {
                extras = facts?.Extras(isDir) ?? AttributesOf(e, timeBasis);
                var size = isDir ? 0 : facts?.Size ?? SafeLength((DiscFileInfo)e);
                if (!isDir && o.HashFiles)
                {
                    HashFile(((DiscFileInfo)e).OpenRead, size, extras, r, o, ct);
                }
                var entry = LiveEntry(e, prefix, isDir, size, extras, facts?.HasTimes ?? false);
                r.Entries.Add(facts?.Apply(entry) ?? entry);
            }
            if (facts is null)
            {
                return true;
            }

            foreach (var (name, length) in facts.Streams)
            {
                slot = Take();
                if (slot == Slot.Full)
                {
                    return false;
                }
                if (slot == Slot.Skipped)
                {
                    continue;
                }
                var x = facts.Extras(isDir: false);
                x[StreamKey] = name;
                if (o.HashFiles)
                {
                    HashFile(() => OpenStream(ntfs!, PathOf(e), name), length, x, r, o, ct);
                }
                var entry = LiveEntry(e, prefix, isDir: false, length, x, facts.HasTimes);
                r.Entries.Add(facts.Apply(entry) with { Path = entry.Path + ":" + name, Name = entry.Name + ":" + name });
            }
            return true;
        }

        Slot Take()
        {
            if (r.LiveListed >= o.MaxEntries)
            {
                r.Truncated = true;
                r.MoreEntries = true;
                return Slot.Full;
            }
            if (r.LiveSeen++ < o.SkipEntries)
            {
                return Slot.Skipped;
            }
            r.LiveListed++;
            return Slot.Listed;
        }
    }

    /// <summary>
    /// The path from the volume's root, always with the leading backslash and never a trailing
    /// one. DiscUtils writes files as <c>Users\a.txt</c> and folders as <c>Users\</c>.
    /// </summary>
    private static string PathOf(DiscFileSystemInfo e) => @"\" + e.FullName.Trim('\\');

    private enum Slot { Listed, Skipped, Full }

    private static int SafeFullNameLength(DiscFileSystemInfo e)
    {
        try { return e.FullName.Length; } catch { return int.MaxValue; }
    }

    private static Dictionary<string, string> AttributesOf(DiscFileSystemInfo e, string? timeBasis)
    {
        var extras = new Dictionary<string, string>(StringComparer.Ordinal);
        try { extras["attributes"] = e.Attributes.ToString(); } catch { }
        if (timeBasis is not null)
        {
            extras[TimeBasisKey] = timeBasis;
        }
        return extras;
    }

    /// <summary>
    /// The entry as the folder index describes it. With <paramref name="hasFacts"/> the MFT
    /// record supplies the times and number, so they are not looked up twice.
    /// </summary>
    private static FileEntry LiveEntry(DiscFileSystemInfo e, string prefix, bool isDir, long size, Dictionary<string, string> extras, bool hasFacts)
        => new(
            Inode: hasFacts ? 0 : RecordNumberOf(e),
            Path: prefix + PathOf(e),
            Name: e.Name,
            Size: size,
            IsDirectory: isDir,
            IsDeleted: false,
            CreatedUtc: hasFacts ? null : SafeUtc(() => e.CreationTimeUtc),
            ModifiedUtc: hasFacts ? null : SafeUtc(() => e.LastWriteTimeUtc),
            AccessedUtc: hasFacts ? null : SafeUtc(() => e.LastAccessTimeUtc),
            MetadataChangedUtc: null,
            Owner: null,
            Group: null,
            UnixMode: null,
            Extras: extras);

    /// <summary>
    /// The inode number on ext. FAT and ISO 9660 have no such number, and 0 is returned for
    /// them; on NTFS the record number comes with the rest of the MFT record.
    /// </summary>
    private static long RecordNumberOf(DiscFileSystemInfo e)
    {
        try
        {
            return e.FileSystem is IUnixFileSystem unix ? unix.GetUnixFileInfo(e.FullName).Inode : 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A damaged entry must not stop the listing; it simply has no number.
            return 0;
        }
    }

    /// <summary>
    /// MD5 + SHA-1 in one read, with the size and total-bytes caps applied first. The verdict
    /// callback (typically a hash-set lookup) is consulted with both digests.
    /// </summary>
    private static void HashFile(Func<Stream> open, long size, Dictionary<string, string> extras, WalkResult r, WalkOptions o, CancellationToken ct)
    {
        if (size > o.HashSizeLimitBytes)
        {
            extras["hash_skipped"] = $"over size limit ({o.HashSizeLimitBytes:N0} bytes)";
            r.HashSkipped++;
            return;
        }
        if (r.HashedBytes + size > o.HashTotalLimitBytes)
        {
            extras["hash_skipped"] = "hashing budget for this walk exhausted";
            r.HashSkipped++;
            return;
        }

        try
        {
            using var s = open();
            var outcome = HashStream(s, o.HashSizeLimitBytes, o.HashTotalLimitBytes - r.HashedBytes, ct,
                out var md5Hex, out var sha1Hex, out var bytesRead);

            // Bytes read count against the walk's budget whether or not a digest came out of
            // them; otherwise a volume full of files that lie about their size is read in
            // full, one "skipped" file at a time.
            r.HashedBytes += bytesRead;

            switch (outcome)
            {
                case HashOutcome.OverSizeLimit:
                    extras["hash_skipped"] = $"over size limit ({o.HashSizeLimitBytes:N0} bytes): the data is longer than the {size:N0} bytes the directory entry records";
                    r.HashSkipped++;
                    return;
                case HashOutcome.OverTotalBudget:
                    extras["hash_skipped"] = "hashing budget for this walk exhausted";
                    r.HashSkipped++;
                    return;
            }

            extras["md5"] = md5Hex;
            extras["sha1"] = sha1Hex;
            r.HashedFiles++;

            if (o.Lookup is not null)
            {
                var v = o.Lookup(sha1Hex, md5Hex);
                extras["verdict"] = v?.Verdict ?? "Unknown";
                if (v is not null)
                {
                    extras["hash_set"] = v.SetName;
                    if (!string.IsNullOrEmpty(v.Label)) extras["hash_label"] = v.Label;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            extras["hash_skipped"] = "unreadable: " + ex.Message;
            r.HashSkipped++;
        }
    }

    internal enum HashOutcome { Hashed, OverSizeLimit, OverTotalBudget }

    /// <summary>
    /// Hashes <paramref name="s"/> to its end, enforcing both caps on the bytes actually read.
    /// The size a directory entry reports is evidence, not a promise: on NTFS it comes from
    /// the index entry while the data comes from the file record, and nothing forces the two
    /// to agree. Checking the reported size alone let a file that claims ten bytes and holds a
    /// terabyte of sparse data be read to the end, with no way to cancel.
    /// </summary>
    internal static HashOutcome HashStream(Stream s, long sizeLimit, long budgetRemaining, CancellationToken ct,
        out string md5Hex, out string sha1Hex, out long bytesRead)
    {
        md5Hex = "";
        sha1Hex = "";
        bytesRead = 0;

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = new byte[1 << 16];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var n = s.Read(buffer, 0, buffer.Length);
            if (n <= 0) break;
            bytesRead += n;
            if (bytesRead > sizeLimit)
            {
                return HashOutcome.OverSizeLimit;
            }
            if (bytesRead > budgetRemaining)
            {
                return HashOutcome.OverTotalBudget;
            }
            md5.AppendData(buffer, 0, n);
            sha1.AppendData(buffer, 0, n);
        }

        md5Hex = Convert.ToHexStringLower(md5.GetHashAndReset());
        sha1Hex = Convert.ToHexStringLower(sha1.GetHashAndReset());
        return HashOutcome.Hashed;
    }

    private static long SafeLength(DiscFileInfo fi)
    {
        try { return fi.Length; } catch { return 0; }
    }

    private static DateTimeOffset? SafeUtc(Func<DateTime> get)
    {
        try { return AsUtc(get()); } catch { return null; }
    }

    /// <summary>
    /// Wraps a timestamp DiscUtils returned from a <c>*Utc</c> accessor without moving it.
    /// Only a value that is explicitly <see cref="DateTimeKind.Local"/> is converted. An
    /// <see cref="DateTimeKind.Unspecified"/> value is already the reading the caller wants
    /// (ext returns UTC that way; FAT, through the identity converter, the on-disk wall
    /// clock) - calling <c>ToUniversalTime()</c> on it would subtract this workstation's zone
    /// offset and make the result depend on where the examiner sits.
    /// </summary>
    internal static DateTimeOffset? AsUtc(DateTime d)
    {
        if (d == default || d.Year < 1601) return null;
        try
        {
            var utc = d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : d;
            return new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
        }
        catch { return null; }
    }
}

#pragma warning restore CA1416
