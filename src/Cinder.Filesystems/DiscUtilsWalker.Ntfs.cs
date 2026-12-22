using System.Buffers.Binary;
using System.Globalization;
using Cinder.Core.Evidence;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Ntfs.Internals;

namespace Cinder.Filesystems;

#pragma warning disable CA1416 // read-only NTFS access; see DiscUtilsWalker.cs

// The NTFS half of the walker: what a file's own MFT record says about it, and the files whose
// records are no longer in use.
public static partial class DiscUtilsWalker
{
    /// <summary>
    /// Opens NTFS for listing. DiscUtils hides hidden and system files unless told not to, which
    /// left out AppData, $Recycle.Bin, pagefile.sys and everything malware marks as hidden.
    /// </summary>
    internal static NtfsFileSystem OpenNtfs(Stream s)
    {
        var fs = new NtfsFileSystem(s);
        fs.NtfsOptions.HideHiddenFiles = false;
        fs.NtfsOptions.HideSystemFiles = false;
        return fs;
    }

    /// <summary>Opens a named stream. A folder can carry one too, which OpenFile refuses to open.</summary>
    private static Stream OpenStream(NtfsFileSystem fs, string path, string name)
    {
#pragma warning disable CS0618 // the suggested replacement does not open a stream on a folder
        return fs.OpenRawStream(path, AttributeType.Data, name, FileAccess.Read);
#pragma warning restore CS0618
    }

    /// <summary>What a live file's own MFT record says about it.</summary>
    private sealed class NtfsFacts
    {
        private long Record { get; init; }
        private int Sequence { get; init; }
        private StandardInformationAttribute? Standard { get; init; }
        private FileNameAttribute? Name { get; init; }

        public bool HasTimes => Standard is not null;

        /// <summary>Length of the unnamed $DATA, or null when the record itself does not hold it.</summary>
        public long? Size { get; private init; }

        public IReadOnlyList<(string Name, long Length)> Streams { get; private init; } = [];

        /// <summary>
        /// Reads the record <paramref name="path"/> points at. Null when it is damaged; the
        /// caller then falls back on the folder index, and the damage is on record.
        /// </summary>
        public static NtfsFacts? Read(NtfsFileSystem fs, MasterFileTable mft, string path, bool isDir, ScanCompleteness completeness, string prefix)
        {
            try
            {
                var reference = fs.GetFileId(path);
                var attributes = mft[reference & 0x0000_FFFF_FFFF_FFFF].Attributes;
                var streams = new List<(string, long)>();
                long? size = null;
                if (attributes.Any(a => a.AttributeType == AttributeType.AttributeList))
                {
                    // Some attributes live in other records; the file system API follows the list.
                    if (!isDir)
                    {
                        using var main = fs.OpenFile(path, FileMode.Open, FileAccess.Read);
                        size = main.Length;
                    }
                    foreach (var name in fs.GetAlternateDataStreams(path))
                    {
                        using var s = OpenStream(fs, path, name);
                        streams.Add((name, s.Length));
                    }
                }
                else
                {
                    var data = attributes.Where(a => a.AttributeType == AttributeType.Data).ToList();
                    streams.AddRange(data.Where(a => !string.IsNullOrEmpty(a.Name)).Select(a => (a.Name, a.ContentLength)));
                    size = data.FirstOrDefault(a => string.IsNullOrEmpty(a.Name))?.ContentLength;
                }
                return new NtfsFacts
                {
                    Record = reference & 0x0000_FFFF_FFFF_FFFF,
                    Sequence = (int)((reference >> 48) & 0xFFFF),
                    Standard = attributes.OfType<StandardInformationAttribute>().FirstOrDefault(),
                    Name = PickName(attributes.OfType<FileNameAttribute>(), path[(path.LastIndexOf('\\') + 1)..]),
                    Size = size,
                    Streams = streams,
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                completeness.Add(ScanGapKind.Damaged, prefix + path,
                    "its MFT record could not be read, so its times and size are the copy in the folder index and any alternate data streams are not listed: " + ex.Message);
                return null;
            }
        }

        public Dictionary<string, string> Extras(bool isDir)
        {
            var x = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["mft_sequence"] = Sequence.ToString(CultureInfo.InvariantCulture),
            };
            if (Standard is not null)
            {
                var a = (FileAttributes)((uint)Standard.FileAttributes & 0xFFFF) | (isDir ? FileAttributes.Directory : 0);
                x["attributes"] = (a == 0 ? FileAttributes.Normal : a).ToString();
            }
            AddNameTimes(x, Name);
            return x;
        }

        /// <summary>Replaces the folder index's copy of the times with $STANDARD_INFORMATION.</summary>
        public FileEntry Apply(FileEntry e) => Standard is null
            ? e with { Inode = Record }
            : e with
            {
                Inode = Record,
                CreatedUtc = AsUtc(Standard.CreationTime),
                ModifiedUtc = AsUtc(Standard.ModificationTime),
                AccessedUtc = AsUtc(Standard.LastAccessTime),
                MetadataChangedUtc = AsUtc(Standard.MasterFileTableChangedTime),
            };
    }

    private static void AddNameTimes(Dictionary<string, string> extras, FileNameAttribute? name)
    {
        if (name is null)
        {
            return;
        }
        Add(FileNameCreatedKey, name.CreationTime);
        Add(FileNameModifiedKey, name.ModificationTime);
        Add(FileNameChangedKey, name.MasterFileTableChangedTime);
        Add(FileNameAccessedKey, name.LastAccessTime);

        void Add(string key, DateTime t)
        {
            if (AsUtc(t) is { } utc)
            {
                extras[key] = utc.ToString("O", CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>
    /// The $FILE_NAME to show: the one that matches <paramref name="preferred"/>, otherwise any
    /// name that is not the 8.3 alias. Length says nothing about it: README~1.MD is longer than
    /// readme.md.
    /// </summary>
    private static FileNameAttribute? PickName(IEnumerable<FileNameAttribute> names, string? preferred = null)
    {
        FileNameAttribute? best = null;
        foreach (var n in names)
        {
            if (string.IsNullOrEmpty(n.FileName))
            {
                continue;
            }
            if (preferred is not null && string.Equals(n.FileName, preferred, StringComparison.OrdinalIgnoreCase))
            {
                return n;
            }
            if (best is null || (best.FileNameNamespace == NtfsNamespace.Dos && n.FileNameNamespace != NtfsNamespace.Dos))
            {
                best = n;
            }
        }
        return best;
    }

    /// <summary>
    /// Deleted files, from $MFT records no longer in use. Windows deletes a file by clearing one
    /// flag; $FILE_NAME, $STANDARD_INFORMATION and the length of $DATA survive until the record
    /// is reused, so name, folder, size and times are recoverable. Content is not: the clusters
    /// may already belong to another file, which is the carver's job.
    /// </summary>
    internal static void WalkDeletedMft(NtfsFileSystem fs, string prefix, WalkResult r, WalkOptions o, CancellationToken ct)
    {
        try
        {
            var mft = fs.GetMasterFileTable();
            var folders = new Dictionary<(long, int), string?>();
            using var raw = fs.OpenFile("$MFT", FileMode.Open, FileAccess.Read);
            var recordSize = RecordSize(raw);
            var count = raw.Length / recordSize;

            // One record at a time, by number. The library's own enumeration stops for good at
            // the first damaged record and takes every deleted file after it along.
            for (long i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                MasterFileTableEntry entry;
                List<GenericAttribute> attributes;
                try
                {
                    entry = mft[i];
                    if ((entry.Flags & MasterFileTableEntryFlags.InUse) != 0)
                    {
                        continue;
                    }
                    attributes = [.. entry.Attributes];
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A record the volume never used is all zeros. Every volume has some (16 to 23
                    // are kept in reserve), and calling them damage puts a warning on a healthy disk.
                    if (IsBlank(raw, i * recordSize, recordSize))
                    {
                        continue;
                    }
                    r.Completeness.Add(ScanGapKind.Damaged,
                        prefix + "MFT record " + i.ToString(CultureInfo.InvariantCulture),
                        ex is NullReferenceException ? "it does not start with FILE" : ex.Message);
                    continue;
                }

                // Every name that is not an 8.3 alias: a file with hard links had several.
                var names = attributes.OfType<FileNameAttribute>().Where(n => !string.IsNullOrEmpty(n.FileName)).ToList();
                if (names.Any(n => n.FileNameNamespace != NtfsNamespace.Dos))
                {
                    names.RemoveAll(n => n.FileNameNamespace == NtfsNamespace.Dos);
                }
                foreach (var name in names)
                {
                    var folder = FolderOf(mft, folders, name.ParentDirectory.RecordIndex, name.ParentDirectory.RecordSequenceNumber, 0);
                    if (!ListDeleted(r, o, prefix, i, entry, attributes, name, folder))
                    {
                        return;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The live listing is already in the result; a failure here must not discard it.
            r.DeletedRecoveryError = ex.Message;
            r.Completeness.Add(ScanGapKind.Damaged, prefix + "$MFT", "the deleted files could not all be listed: " + ex.Message);
        }
    }

    /// <summary>
    /// Bytes 0x1C to 0x1F of any record are its allocated size: 1,024 on nearly every volume,
    /// 4,096 on one formatted for 4K sectors.
    /// </summary>
    private static int RecordSize(Stream raw)
    {
        Span<byte> head = stackalloc byte[0x20];
        raw.ReadExactly(head);
        var recordSize = BinaryPrimitives.ReadUInt32LittleEndian(head[0x1C..]);
        return recordSize is >= 512 and <= 65536 ? (int)recordSize : 1024;
    }

    /// <summary>True when every byte of the record is zero. An unreadable record is not blank.</summary>
    private static bool IsBlank(Stream raw, long offset, int size)
    {
        try
        {
            var record = new byte[size];
            raw.Position = offset;
            raw.ReadExactly(record);
            return !record.AsSpan().ContainsAnyExcept((byte)0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Lists one deleted name and the file's alternate data streams. False when the page is full.</summary>
    private static bool ListDeleted(WalkResult r, WalkOptions o, string prefix, long index, MasterFileTableEntry entry,
        List<GenericAttribute> attributes, FileNameAttribute name, string? folder)
    {
        var isDir = (entry.Flags & MasterFileTableEntryFlags.IsDirectory) != 0;
        var si = attributes.OfType<StandardInformationAttribute>().FirstOrDefault();
        var data = attributes.Where(a => a.AttributeType == AttributeType.Data).ToList();
        return Add(null, data.FirstOrDefault(a => string.IsNullOrEmpty(a.Name))?.ContentLength)
            && data.Where(a => !string.IsNullOrEmpty(a.Name)).All(a => Add(a.Name, a.ContentLength));

        bool Add(string? stream, long? length)
        {
            if (r.DeletedListed >= o.MaxDeletedEntries)
            {
                r.DeletedTruncated = true;
                return false;
            }
            if (r.DeletedSeen++ < o.SkipDeletedEntries)
            {
                return true;
            }
            r.DeletedListed++;

            var extras = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["mft_index"] = index.ToString(CultureInfo.InvariantCulture),
                ["mft_sequence"] = entry.SequenceNumber.ToString(CultureInfo.InvariantCulture),
                ["note"] = "Deleted: MFT record not in use. Content may be overwritten, so carve to recover it." +
                           (folder is null ? " The folder it was in is no longer known." : ""),
            };
            if (stream is not null)
            {
                extras[StreamKey] = stream;
            }
            if (length is null && !isDir)
            {
                extras[SizeUnknownKey] = "true";
            }
            AddNameTimes(extras, name);
            var leaf = stream is null ? name.FileName : name.FileName + ":" + stream;
            r.Entries.Add(new FileEntry(
                Inode: index,
                Path: prefix + DeletedPrefix + (folder ?? @"\(unknown folder)") + @"\" + leaf,
                Name: leaf,
                Size: length ?? 0,
                IsDirectory: isDir && stream is null,
                IsDeleted: true,
                CreatedUtc: AsUtc(si?.CreationTime ?? name.CreationTime),
                ModifiedUtc: AsUtc(si?.ModificationTime ?? name.ModificationTime),
                AccessedUtc: AsUtc(si?.LastAccessTime ?? name.LastAccessTime),
                MetadataChangedUtc: AsUtc(si?.MasterFileTableChangedTime ?? name.MasterFileTableChangedTime),
                Owner: null,
                Group: null,
                UnixMode: null,
                Extras: extras));
            return true;
        }
    }

    /// <summary>
    /// The path of a folder from its MFT reference, "" for the root, or null when the record now
    /// belongs to something else. The sequence number decides: it goes up by one when a record
    /// is freed, so a deleted folder's is one more than the reference its children kept.
    /// </summary>
    private static string? FolderOf(MasterFileTable mft, Dictionary<(long, int), string?> known, long index, int sequence, int depth)
    {
        if (index == MasterFileTable.RootDirectoryIndex)
        {
            return "";
        }
        if (depth > 128)
        {
            return null;
        }
        if (known.TryGetValue((index, sequence), out var path))
        {
            return path;
        }
        known[(index, sequence)] = null;   // folders that contain each other end here
        try
        {
            var record = mft[index];
            var inUse = (record.Flags & MasterFileTableEntryFlags.InUse) != 0;
            var same = record.SequenceNumber == sequence || (!inUse && record.SequenceNumber == ((sequence + 1) & 0xFFFF));
            if (same
                && (record.Flags & MasterFileTableEntryFlags.IsDirectory) != 0
                && PickName(record.Attributes.OfType<FileNameAttribute>()) is { } name
                && FolderOf(mft, known, name.ParentDirectory.RecordIndex, name.ParentDirectory.RecordSequenceNumber, depth + 1) is { } parent)
            {
                path = parent + @"\" + name.FileName;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            path = null;   // a damaged folder record: the file is still listed, without its folder
        }
        known[(index, sequence)] = path;
        return path;
    }
}
