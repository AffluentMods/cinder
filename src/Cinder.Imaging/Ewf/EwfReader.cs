using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Cinder.Imaging.Ewf;

/// <summary>
/// In-process reader for the EnCase / FTK EWF (Expert Witness Format) container.
///
/// Handles both single-segment .E01 captures and multi-segment chains
/// (.E01 to .E99, then .EAA to .EZZ, .FAA and on to .ZZZ: the EnCase segment-naming
/// convention). Each segment parses its own EVF magic + section chain (header2 /
/// volume / sectors / table / table2 / done). Only the place of each chunk table is kept;
/// its entries are read when a chunk it covers is needed, so the size of the image does not
/// decide how much memory opening it takes. Per-chunk on-demand decompression uses ZLib
/// (RFC 1950) via <see cref="ZLibStream"/>.
///
/// <para><b>Checksums.</b> The format puts an Adler-32 on every section descriptor, table,
/// digest and stored chunk, and writes each chunk table twice. All of them are checked: a chunk
/// whose checksum is wrong counts as damaged, a damaged table is replaced by its second copy,
/// and what was wrong is listed in <see cref="StructureWarnings"/>. A field left at zero means
/// the writer recorded no checksum there.</para>
///
/// <para><b>Hostile input.</b> Every length, count and offset in an EWF container is
/// attacker-controlled - the whole point of the tool is to open images of unknown
/// provenance. This parser therefore treats each of them as untrusted: section sizes are
/// bounded and checked against the file, the section chain is required to make forward
/// progress (so a cycle can't hang the parser), table entry counts must fit the section
/// that declares them, geometry is sanity-checked, and every decompression is bounded.
/// Malformed input yields <see cref="InvalidDataException"/>, never a hang or an OOM.</para>
///
/// <para><b>Damaged chunks.</b> A chunk that fails to decompress is zero-filled to its
/// declared length and recorded in <see cref="DamagedChunks"/> rather than shortening the
/// stream. Silently returning fewer bytes would present a truncated image to the hasher
/// and the carver as if it were complete; see <see cref="EwfStream"/>. A chunk that decodes but
/// does not match its own checksum is returned as it stands, because most of its bytes are
/// still evidence, and is recorded as damaged all the same.</para>
///
/// Reference: ASR Data's "Expert Witness Compression Format Specification v0.1.5"
/// and the libewf source.
/// </summary>
public sealed class EwfReader : IDisposable
{
    // E V F  \t  \r  \n  0xFF 0x00 - the eight-byte EVF magic prefix.
    public static ReadOnlySpan<byte> Magic => new byte[] { 0x45, 0x56, 0x46, 0x09, 0x0D, 0x0A, 0xFF, 0x00 };

    /// <summary>Bytes in a segment's file header: magic(8) + fields-start(1) + segment-number(2) + fields-end(2).</summary>
    private const int SegmentHeaderLength = 13;

    /// <summary>Bytes in a section descriptor: type(16) + next(8) + size(8) + padding(40) + checksum(4).</summary>
    private const int SectionHeaderLength = 76;

    /// <summary>
    /// Ceiling on a single section's data payload. Real header/volume/hash sections are a few
    /// hundred bytes; the largest legitimate table section is roughly 64K entries × 4 bytes.
    /// 64 MiB is far above anything a real acquisition produces and refuses a container that
    /// declares a section larger than memory.
    /// </summary>
    private const long MaxSectionDataBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Ceiling on chunks across the whole chain: chunk numbers are 32-bit throughout. At the
    /// usual 32 KiB chunk that is 64 TiB, and the writer uses larger chunks beyond it.
    /// </summary>
    private const long MaxTotalChunks = int.MaxValue;

    /// <summary>
    /// Table entries checked against the file size while opening. Past this the check happens
    /// when a table is first used, so that opening a very large image stays quick.
    /// </summary>
    private const long EagerEntryLimit = 1 << 22;

    /// <summary>Decoded tables kept in memory at a time.</summary>
    private const int CachedTables = 8;

    /// <summary>Structure warnings kept; a wholly corrupt image must not grow the list without limit.</summary>
    private const int MaxWarnings = 1000;

    /// <summary>Ceiling on the decompressed size of a header string. Bounds a zlib bomb.</summary>
    private const int MaxHeaderStringBytes = 8 * 1024 * 1024;

    /// <summary>Ceiling on section-chain hops per segment. Backstop against a pathological chain.</summary>
    private const int MaxSectionsPerSegment = 1 << 16;

    /// <summary>
    /// Header sections tried per segment before giving up on case metadata. Each attempt reads
    /// and inflates a payload of up to <see cref="MaxSectionDataBytes"/>, so a segment made of
    /// thousands of undecodable header sections must not get an attempt for each.
    /// </summary>
    private const int MaxHeaderAttempts = 8;

    /// <summary>Length of an E01 <c>volume</c> / <c>data</c> section payload.</summary>
    private const int GeometrySectionLength = 1052;

    /// <summary>Offset of the 16-byte set identifier within that payload.</summary>
    private const int SetIdentifierOffset = 64;

    /// <summary>Largest chunk geometry we will accept (sectors-per-chunk × bytes-per-sector).</summary>
    private const int MaxChunkSizeBytes = 64 * 1024 * 1024;

    private readonly List<Stream> _segments;
    private readonly bool _ownsStreams;
    private readonly List<int> _damagedChunks = [];
    private readonly List<string> _ignoredSegments = [];
    private readonly List<string> _warnings = [];
    private readonly List<ChunkTable> _tables = [];
    private readonly List<(ChunkTable Table, uint[] Entries)> _tableCache = [];
    private readonly List<(long FirstSector, long Count)> _recordedBadSectors = [];
    private long _chunkTotal;
    private long _entriesChecked;
    private byte[]? _setIdentifier;

    /// <summary>Where one chunk table sits. <see cref="Second"/> is the format's own backup copy (<c>table2</c>).</summary>
    private sealed class ChunkTable
    {
        public required int Segment { get; init; }
        public required long EntriesAt { get; init; }
        public required int Count { get; init; }
        public required long BaseOffset { get; init; }
        public required bool HasChecksum { get; init; }

        /// <summary>End of the chunk data this table describes; bounds its last chunk.</summary>
        public required long DataEnd { get; init; }
        public long FirstChunk { get; set; }
        public ChunkTable? Second { get; set; }
    }

    /// <summary>How a segment's section chain ended, or why the segment was not taken.</summary>
    private enum SegmentEnd { Continues, Done, Foreign }

    public string? CaseDescription { get; private set; }
    public string? AcquisitionDate { get; private set; }
    public uint BytesPerSector { get; private set; }
    public uint SectorsPerChunk { get; private set; }
    public ulong NumberOfChunks { get; private set; }
    public ulong NumberOfSectors { get; private set; }
    public long MediaSize => checked((long)(NumberOfSectors * BytesPerSector));
    public int ChunkSize => checked((int)(SectorsPerChunk * BytesPerSector));
    public string? RecordedMd5 { get; private set; }
    public string? RecordedSha1 { get; private set; }
    public int SegmentCount => _segments.Count;

    /// <summary>
    /// Segment files that sit where the chain's next segments would be but are not part of this
    /// image, each with the reason: the image had already ended (its last segment closed with
    /// <c>done</c>), the file's header carries the wrong segment number, or its set identifier
    /// is another acquisition's. They are left unread - typically the tail of an older, longer
    /// image that was written to the same base name. Empty for a clean chain.
    /// </summary>
    public IReadOnlyList<string> IgnoredSegments => _ignoredSegments;

    /// <summary>
    /// True when the last segment read closes the image with a <c>done</c> section. False means
    /// the chain stops at a segment that expected a successor: one or more segments are
    /// missing, and reads past the chunks that are present will fail.
    /// </summary>
    public bool EndsWithDone { get; private set; }

    /// <summary>
    /// Structural damage found so far that did not stop the image from opening: section
    /// descriptors, tables or digests whose checksum is wrong, and tables read from their second
    /// copy. Grows while the media is read, because tables are read on demand. Empty for a sound
    /// container.
    /// </summary>
    public IReadOnlyList<string> StructureWarnings => _warnings;

    /// <summary>
    /// Sectors the acquisition itself could not read (the <c>error2</c> section), as first
    /// sector and count. The media holds filler there, whatever the hashes say.
    /// </summary>
    public IReadOnlyList<(long FirstSector, long Count)> RecordedBadSectors => _recordedBadSectors;

    /// <summary>
    /// Chunks that failed to decompress and were zero-filled, or that do not match their own
    /// checksum, in the order they were first read. Populated lazily by <see cref="ReadChunk"/>; empty until the media is read.
    /// A non-empty list means the image is damaged and any hash over it will not match the
    /// acquisition hash.
    /// </summary>
    public IReadOnlyList<int> DamagedChunks => _damagedChunks;

    /// <summary>
    /// Chunks actually present in the chunk tables. This is the authority for what can be
    /// read; <see cref="NumberOfChunks"/> is only what the volume section claims, and a
    /// malformed container can disagree.
    /// </summary>
    internal int ChunkCount => (int)_chunkTotal;

    /// <summary>A chunk's physical offset within its segment and whether it is stored compressed.</summary>
    internal (long Offset, bool Compressed) ChunkLocation(int chunkIndex)
    {
        var (_, offset, compressed, _) = Locate(chunkIndex);
        return (offset, compressed);
    }

    /// <summary>
    /// Single-stream constructor (used by tests / smoke tools). Treats the stream as the
    /// only segment in the chain.
    /// </summary>
    public EwfReader(Stream stream, bool ownsStream = false)
        : this([stream], ownsStream)
    {
    }

    private EwfReader(List<Stream> segments, bool ownsStreams)
    {
        foreach (var s in segments)
        {
            if (!s.CanSeek)
            {
                throw new ArgumentException("EWF reader requires seekable streams for every segment.");
            }
        }
        _segments = segments;
        _ownsStreams = ownsStreams;
        ParseAllSegments();
    }

    /// <summary>
    /// Opens an EWF chain starting at the given .E01. Subsequent segments
    /// (.E02, .E03, …, .E99, .EAA, …) are discovered by walking siblings in
    /// the same directory.
    /// </summary>
    public static EwfReader Open(string firstSegmentPath)
    {
        var paths = DiscoverSegments(firstSegmentPath);
        var streams = new List<Stream>(paths.Count);
        try
        {
            foreach (var p in paths)
            {
                streams.Add(new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read));
            }
        }
        catch
        {
            foreach (var s in streams) { try { s.Dispose(); } catch { } }
            throw;
        }

        try
        {
            return new EwfReader(streams, ownsStreams: true);
        }
        catch
        {
            foreach (var s in streams) { try { s.Dispose(); } catch { } }
            throw;
        }
    }

    /// <summary>
    /// Gathers every sibling segment of <paramref name="firstSegmentPath"/> in EnCase naming
    /// order: <c>.E02</c> to <c>.E99</c>, then <c>.EAA</c> to <c>.EZZ</c>, <c>.FAA</c> and on to
    /// <c>.ZZZ</c>. The walk stops at the first gap: a chain with a hole is truncated rather than
    /// silently stitched across the missing segment, so the caller sees a short media size
    /// instead of misaligned data. A first segment that still carries the <c>.partial</c> name of
    /// an unfinished acquisition finds its siblings under theirs.
    /// </summary>
    public static IReadOnlyList<string> DiscoverSegments(string firstSegmentPath)
    {
        var first = Path.GetFullPath(firstSegmentPath);
        var suffix = first.EndsWith(InProcessImager.PartialSuffix, StringComparison.OrdinalIgnoreCase)
            ? first[^InProcessImager.PartialSuffix.Length..]
            : "";
        var named = first[..^suffix.Length];
        if (!EwfWriter.IsFirstSegmentName(named))
        {
            return [first];
        }

        var found = new List<string> { first };
        var stem = Path.Combine(Path.GetDirectoryName(named) ?? ".", Path.GetFileNameWithoutExtension(named));
        for (int n = 2; n <= EwfWriter.LastSegmentFor(Path.GetExtension(named)[1]); n++)
        {
            // Names differ only in case between tools, which matters on a case-sensitive disk.
            var ext = Path.GetExtension(EwfWriter.SegmentPath(named, n));
            string[] spellings = [ext, ext.ToUpperInvariant(), ext.ToLowerInvariant(), ext[..2] + ext[2..].ToUpperInvariant()];
            var match = spellings.Distinct().Select(e => stem + e + suffix).FirstOrDefault(File.Exists);
            if (match is null)
            {
                break;
            }
            found.Add(match);
        }
        return found;
    }

    private void ParseAllSegments()
    {
        // Segment files are found by name, and a name proves nothing: the files after the
        // real last segment may be left over from an earlier image. The chain therefore ends
        // where the format says it ends (`done`), and a file that identifies itself as some
        // other segment, or as part of another acquisition, is not stitched on.
        var accepted = 0;
        string? stopReason = null;
        for (int segIx = 0; segIx < _segments.Count; segIx++)
        {
            var end = ParseSegment(segIx, out var foreignReason);
            if (end == SegmentEnd.Foreign)
            {
                stopReason = foreignReason;
                break;
            }
            accepted++;
            if (end == SegmentEnd.Done)
            {
                EndsWithDone = true;
                stopReason = "the image ends at the segment before it";
                break;
            }
        }
        for (int i = accepted; i < _segments.Count; i++)
        {
            var name = (_segments[i] as FileStream)?.Name ?? $"segment #{i + 1}";
            _ignoredSegments.Add($"{name}: {(i == accepted ? stopReason : "it follows a segment that was not accepted")}");
            if (_ownsStreams)
            {
                try { _segments[i].Dispose(); } catch { }
            }
        }
        _segments.RemoveRange(accepted, _segments.Count - accepted);

        if (BytesPerSector == 0)
        {
            throw new InvalidDataException("EWF: no usable volume section found in any segment.");
        }
        if (_chunkTotal == 0)
        {
            throw new InvalidDataException("EWF: no table section found in any segment.");
        }
        if (NumberOfSectors == 0)
        {
            // An acquisition tool that died before its last step leaves the count at zero, with
            // all of the data in place. Reading that as an image of nothing would lose it.
            var last = ChunkCount - 1;
            NumberOfSectors = (ulong)((long)last * SectorsPerChunk + (MeasureChunk(last) + BytesPerSector - 1) / BytesPerSector);
            Warn($"the volume section gives a size of 0 sectors; the size was worked out from the {_chunkTotal:N0} chunks that are present");
        }
    }

    private void Warn(string text)
    {
        if (_warnings.Count < MaxWarnings && !_warnings.Contains(text))
        {
            _warnings.Add(text);
        }
    }

    /// <summary>
    /// Whether <paramref name="data"/> matches the Adler-32 recorded for it. A recorded value of
    /// zero means there is none: Adler-32 is never zero for real data.
    /// </summary>
    private static bool ChecksumOk(ReadOnlySpan<byte> data, uint recorded) =>
        recorded == 0 || EwfWriter.Adler32(data) == recorded;

    private SegmentEnd ParseSegment(int segIx, out string? foreignReason)
    {
        foreignReason = null;
        var file = _segments[segIx];
        var fileLength = file.Length;

        file.Position = 0;
        var header = ReadExact(file, SegmentHeaderLength);
        if (!header.AsSpan(0, 8).SequenceEqual(Magic))
        {
            throw new InvalidDataException(
                $"EWF: bad magic in segment #{segIx} (expected EVF prefix).");
        }

        // The header numbers the segment within its chain. A later file whose number is not
        // the one its position calls for is some other segment that happens to carry the name.
        var segmentNumber = BitConverter.ToUInt16(header, 9);
        if (segIx > 0 && segmentNumber != segIx + 1)
        {
            foreignReason = $"its header says it is segment {segmentNumber}, not segment {segIx + 1}";
            return SegmentEnd.Foreign;
        }

        // Nothing a segment contributes is kept until the whole segment has been accepted.
        var end = SegmentEnd.Continues;
        string? segMd5 = null, segSha1 = null, segCaseDescription = null;

        long pos = SegmentHeaderLength;
        var segTables = new List<ChunkTable>();
        var segBad = new List<(long, long)>();
        // A table that cannot be used, until it is known whether its second copy can.
        InvalidDataException? brokenTable = null;
        ChunkTable? previousTable = null;
        long sectorsEnd = 0;

        // The chain is required to move strictly forward. Without that a container whose
        // sections point at each other (or at themselves) would loop here forever.
        var hops = 0;
        var headerAttempts = 0;
        long segEntryTotal = 0;

        while (true)
        {
            if (++hops > MaxSectionsPerSegment)
            {
                throw new InvalidDataException(
                    $"EWF: segment #{segIx} exceeds {MaxSectionsPerSegment} sections - refusing to continue.");
            }
            if (pos < 0 || pos + SectionHeaderLength > fileLength)
            {
                throw new InvalidDataException(
                    $"EWF: segment #{segIx} section descriptor at offset {pos} lies outside the file.");
            }

            file.Position = pos;
            var hdr = ReadExact(file, SectionHeaderLength);
            var type = ReadCString(hdr.AsSpan(0, 16));
            var next = BitConverter.ToInt64(hdr, 16);
            var size = BitConverter.ToInt64(hdr, 24);
            if (!ChecksumOk(hdr.AsSpan(0, 72), BitConverter.ToUInt32(hdr, 72)))
            {
                Warn($"segment {segIx + 1}: the descriptor of section '{type}' at offset {pos:N0} does not match its checksum");
            }
            if (type != "table2" && brokenTable is not null)
            {
                throw brokenTable;
            }

            // `next` and `done` end a segment and carry no payload. They are recognised before
            // the size is looked at because EnCase writes their section size as 0 rather than
            // 76, and such a descriptor must not be mistaken for a malformed section.
            if (type is "done" or "next")
            {
                end = type == "done" ? SegmentEnd.Done : SegmentEnd.Continues;
                goto SegmentDone;
            }

            var dataStart = pos + SectionHeaderLength;
            var dataLen = ValidateSectionData(segIx, type, pos, size, dataStart, fileLength);

            // Only the bytes each section is known to need are read. Reading a whole declared
            // payload would let a chain of sections that all claim the rest of the file cost a
            // full-file read and allocation per section.
            switch (type)
            {
                case "header2":
                case "header":
                    if (CaseDescription is null && segCaseDescription is null && dataLen > 0 && headerAttempts < MaxHeaderAttempts)
                    {
                        headerAttempts++;
                        var raw = ReadAt(file, dataStart, (int)dataLen);
                        try { segCaseDescription = DecompressString(raw, type == "header2"); }
                        catch { /* tolerate a broken header - it is metadata, not evidence */ }
                    }
                    break;

                case "disk":
                case "volume":
                case "data":
                    // `data` opens every later segment with a copy of the volume section, set
                    // identifier included - the GUID one acquisition stamps on all its segments.
                    if (dataLen >= GeometrySectionLength)
                    {
                        var id = ReadAt(file, dataStart + SetIdentifierOffset, 16);
                        if (id.AsSpan().IndexOfAnyExcept((byte)0) >= 0)
                        {
                            if (_setIdentifier is null)
                            {
                                _setIdentifier = id;
                            }
                            else if (segIx > 0 && !id.AsSpan().SequenceEqual(_setIdentifier))
                            {
                                foreignReason = $"its set identifier {new Guid(id)} is not this image's {new Guid(_setIdentifier)}";
                                return SegmentEnd.Foreign;
                            }
                        }
                    }
                    if (type != "data" && BytesPerSector == 0 && dataLen >= 32)
                    {
                        ParseVolume(ReadAt(file, dataStart, 32), segIx);
                        if (dataLen >= GeometrySectionLength)
                        {
                            var whole = ReadAt(file, dataStart, GeometrySectionLength);
                            if (!ChecksumOk(whole.AsSpan(0, GeometrySectionLength - 4), BitConverter.ToUInt32(whole, GeometrySectionLength - 4)))
                            {
                                Warn("the volume section, which gives the size of the media, does not match its checksum");
                            }
                        }
                    }
                    break;

                case "sectors":
                    sectorsEnd = dataStart + dataLen;
                    break;

                case "table":
                    previousTable = null;
                    if (dataLen >= 24)
                    {
                        try
                        {
                            previousTable = ParseTable(file, dataStart, dataLen, segIx, sectorsEnd, segEntryTotal, fileLength);
                            segTables.Add(previousTable);
                            segEntryTotal += previousTable.Count;
                        }
                        catch (InvalidDataException ex)
                        {
                            brokenTable = ex;
                        }
                    }
                    break;

                case "table2":
                    if (dataLen >= 24)
                    {
                        try
                        {
                            // The copy does not count towards the segment's entries unless it
                            // stands in for the original.
                            var second = ParseTable(file, dataStart, dataLen, segIx, sectorsEnd,
                                segEntryTotal - (previousTable?.Count ?? 0), fileLength);
                            if (previousTable is null)
                            {
                                Warn($"segment {segIx + 1}: a chunk table is damaged and its second copy at offset {pos:N0} was used");
                                segTables.Add(second);
                                segEntryTotal += second.Count;
                            }
                            else if (previousTable.Count == second.Count)
                            {
                                previousTable.Second = second;
                            }
                            else
                            {
                                Warn($"segment {segIx + 1}: the two copies of the chunk table at offset {pos:N0} differ in length");
                            }
                            brokenTable = null;
                        }
                        catch (InvalidDataException) when (previousTable is not null)
                        {
                            Warn($"segment {segIx + 1}: the second copy of a chunk table at offset {pos:N0} is damaged; the first is in use");
                        }
                        previousTable = null;
                    }
                    break;

                case "error2":
                    if (dataLen >= 520)
                    {
                        ParseErrors(file, dataStart, dataLen, segIx, segBad);
                    }
                    break;

                case "hash":
                    if (dataLen >= 16)
                    {
                        var h = ReadAt(file, dataStart, (int)Math.Min(dataLen, 36));
                        if (h.Length == 36 && !ChecksumOk(h.AsSpan(0, 32), BitConverter.ToUInt32(h, 32)))
                        {
                            Warn("the section holding the recorded MD5 does not match its checksum and was not used");
                            break;
                        }
                        segMd5 ??= HexUnlessZero(h.AsSpan(0, 16));
                    }
                    break;

                case "digest":
                    if (dataLen >= 36)
                    {
                        var h = ReadAt(file, dataStart, (int)Math.Min(dataLen, 80));
                        if (h.Length == 80 && !ChecksumOk(h.AsSpan(0, 76), BitConverter.ToUInt32(h, 76)))
                        {
                            Warn("the section holding the recorded MD5 and SHA-1 does not match its checksum and was not used");
                            break;
                        }
                        segMd5 ??= HexUnlessZero(h.AsSpan(0, 16));
                        segSha1 ??= HexUnlessZero(h.AsSpan(16, 20));
                    }
                    break;
            }

            // A self-referential or zero `next` marks the end of the chain. Anything that
            // doesn't advance is a malformed chain, not a terminator.
            if (next == 0 || next == pos)
            {
                break;
            }
            if (next < pos)
            {
                throw new InvalidDataException(
                    $"EWF: segment #{segIx} section chain moves backwards ({pos} to {next}).");
            }
            pos = next;
        }

    SegmentDone:
        if (brokenTable is not null)
        {
            throw brokenTable;
        }
        CaseDescription ??= segCaseDescription;
        RecordedMd5 ??= segMd5;
        RecordedSha1 ??= segSha1;
        _recordedBadSectors.AddRange(segBad);

        foreach (var table in segTables)
        {
            table.FirstChunk = _chunkTotal;
            _chunkTotal += table.Count;
            _tables.Add(table);
            if (_entriesChecked >= EagerEntryLimit)
            {
                continue;
            }
            _entriesChecked += table.Count;
            foreach (var raw in LoadTable(table))
            {
                // Offsets become stream positions later; reject the ones that could not
                // possibly address data in this segment.
                var phys = (raw & 0x7FFF_FFFFL) + table.BaseOffset;
                if (phys < 0 || phys >= fileLength)
                {
                    throw new InvalidDataException(
                        $"EWF: segment #{segIx} chunk offset {phys} lies outside the file ({fileLength} bytes).");
                }
            }
        }
        return end;
    }

    /// <summary>
    /// A table's entries, from memory or from the file. Each copy carries a checksum over its
    /// entries; when the first copy fails its own, the second is used if it passes.
    /// </summary>
    private uint[] LoadTable(ChunkTable table)
    {
        for (int i = 0; i < _tableCache.Count; i++)
        {
            if (ReferenceEquals(_tableCache[i].Table, table))
            {
                var hit = _tableCache[i];
                if (i > 0)
                {
                    _tableCache.RemoveAt(i);
                    _tableCache.Insert(0, hit);
                }
                return hit.Entries;
            }
        }

        var entries = ReadEntries(table, out var ok);
        if (!ok)
        {
            var second = table.Second is null ? null : ReadEntries(table.Second, out ok);
            if (ok)
            {
                entries = second!;
                Warn($"segment {table.Segment + 1}: the chunk table at offset {table.EntriesAt:N0} does not match its checksum; its second copy was used");
            }
            else
            {
                Warn($"segment {table.Segment + 1}: the chunk table at offset {table.EntriesAt:N0} does not match its checksum and has no sound second copy; chunks may be misplaced");
            }
        }
        _tableCache.Insert(0, (table, entries));
        if (_tableCache.Count > CachedTables)
        {
            _tableCache.RemoveAt(_tableCache.Count - 1);
        }
        return entries;
    }

    private uint[] ReadEntries(ChunkTable table, out bool ok)
    {
        var length = checked(table.Count * 4);
        var raw = ReadAt(_segments[table.Segment], table.EntriesAt, length + (table.HasChecksum ? 4 : 0));
        ok = !table.HasChecksum || ChecksumOk(raw.AsSpan(0, length), BitConverter.ToUInt32(raw, length));
        var entries = new uint[table.Count];
        for (int i = 0; i < entries.Length; i++)
        {
            entries[i] = BitConverter.ToUInt32(raw, i * 4);
        }
        return entries;
    }

    /// <summary>Reads the list of sectors the acquisition could not read. It is a note about the evidence, so a broken one is reported, not fatal.</summary>
    private void ParseErrors(Stream file, long dataStart, long dataLen, int segIx, List<(long, long)> into)
    {
        var count = BitConverter.ToUInt32(ReadAt(file, dataStart, 4), 0);
        var needed = 520 + (long)count * 8;
        if (needed > dataLen)
        {
            Warn($"segment {segIx + 1}: the list of unreadable sectors declares {count:N0} entries, more than its section holds, and was not used");
            return;
        }
        var raw = ReadAt(file, dataStart + 520, checked((int)(count * 8L)));
        if (dataLen >= needed + 4 && !ChecksumOk(raw, BitConverter.ToUInt32(ReadAt(file, dataStart + needed, 4), 0)))
        {
            Warn($"segment {segIx + 1}: the list of unreadable sectors does not match its checksum");
        }
        for (int i = 0; i < count; i++)
        {
            into.Add((BitConverter.ToUInt32(raw, i * 8), BitConverter.ToUInt32(raw, i * 8 + 4)));
        }
    }

    /// <summary>
    /// Turns a section's declared <paramref name="size"/> into a payload length that is safe to
    /// allocate and read, or throws. Guards against negative sizes, int truncation, sizes that
    /// run past the end of the file, and sizes large enough to exhaust memory.
    /// </summary>
    private static long ValidateSectionData(int segIx, string type, long pos, long size, long dataStart, long fileLength)
    {
        if (size == 0)
        {
            // Some writers leave the size unset on a section that has no payload. Treat it as
            // empty; every consumer below requires a minimum payload before it reads anything.
            return 0;
        }
        if (size < SectionHeaderLength)
        {
            throw new InvalidDataException(
                $"EWF: segment #{segIx} section '{type}' at {pos} declares size {size}, below the {SectionHeaderLength}-byte header.");
        }

        var dataLen = size - SectionHeaderLength;

        // The ceiling protects sections whose payload is read into memory. A `sectors` section
        // holds the chunk data itself - hundreds of megabytes in any real acquisition - and is
        // never read as a whole (chunks are addressed through the table), so it is only
        // required to lie inside the file.
        if (IsMetadataSection(type) && dataLen > MaxSectionDataBytes)
        {
            throw new InvalidDataException(
                $"EWF: segment #{segIx} section '{type}' declares {dataLen:N0} bytes, above the {MaxSectionDataBytes:N0}-byte ceiling.");
        }
        if (dataLen > fileLength - dataStart)
        {
            throw new InvalidDataException(
                $"EWF: segment #{segIx} section '{type}' runs past the end of the file.");
        }
        return dataLen;
    }

    /// <summary>Sections the parser reads into memory, and therefore bounds.</summary>
    private static bool IsMetadataSection(string type) =>
        type is "header" or "header2" or "volume" or "disk" or "table" or "table2" or "hash" or "digest" or "error2";

    /// <summary>
    /// Hex of a recorded digest, or null when the field is all zero. Writers that compute only
    /// one of MD5 / SHA-1 leave the other field zero-filled; that is "not recorded", and
    /// reading it as a hash would fail verification of every such container.
    /// </summary>
    private static string? HexUnlessZero(ReadOnlySpan<byte> digest) =>
        digest.IndexOfAnyExcept((byte)0) < 0 ? null : Convert.ToHexStringLower(digest);

    private void ParseVolume(byte[] v, int segIx)
    {
        var chunkCount = BitConverter.ToUInt32(v, 4);
        var sectorsPerChunk = BitConverter.ToUInt32(v, 8);
        var bytesPerSector = BitConverter.ToUInt32(v, 12);
        // EnCase 5 and later store the sector count as 64 bits; earlier writers left the upper
        // half zero, so reading 64 is right for both and lets a > 2 TiB image size correctly.
        var sectorCount = BitConverter.ToUInt64(v, 16);

        // Geometry drives every subsequent allocation and offset computation, so it has to be
        // plausible before we adopt it. A zero or absurd value here would otherwise surface as
        // a divide-by-zero, an overflow, or a multi-gigabyte chunk buffer.
        if (bytesPerSector is 0 or > (1 << 20))
        {
            throw new InvalidDataException(
                $"EWF: segment #{segIx} declares implausible bytes-per-sector ({bytesPerSector}).");
        }
        if (sectorsPerChunk is 0 or > (1 << 20))
        {
            throw new InvalidDataException(
                $"EWF: segment #{segIx} declares implausible sectors-per-chunk ({sectorsPerChunk}).");
        }

        var chunkBytes = (long)sectorsPerChunk * bytesPerSector;
        if (chunkBytes > MaxChunkSizeBytes)
        {
            throw new InvalidDataException(
                $"EWF: segment #{segIx} declares a {chunkBytes:N0}-byte chunk, above the {MaxChunkSizeBytes:N0}-byte ceiling.");
        }

        if (sectorCount > (ulong)(long.MaxValue / bytesPerSector))
        {
            throw new InvalidDataException($"EWF: segment #{segIx} declares an overflowing media size.");
        }

        NumberOfChunks = chunkCount;
        SectorsPerChunk = sectorsPerChunk;
        BytesPerSector = bytesPerSector;
        NumberOfSectors = sectorCount;
    }

    /// <summary>
    /// Reads the head of one table section and returns where its entries are.
    ///
    /// <para>The limits are enforced here, before anything is allocated, because nothing in
    /// the section chain stops table sections from overlapping: a file a few megabytes long can
    /// declare thousands of tables that each claim the rest of the file. Every entry occupies
    /// four bytes of its segment, so the tables of one segment (<paramref name="segmentEntries"/>
    /// so far) can never legitimately hold more entries than a quarter of the segment's
    /// length.</para>
    /// </summary>
    private ChunkTable ParseTable(Stream file, long dataStart, long dataLen, int segIx, long sectorsEnd, long segmentEntries, long segmentLength)
    {
        var head = ReadAt(file, dataStart, 24);
        var entryCount = BitConverter.ToUInt32(head, 0);
        var tableBase = BitConverter.ToUInt64(head, 8);
        if (!ChecksumOk(head.AsSpan(0, 20), BitConverter.ToUInt32(head, 20)))
        {
            throw new InvalidDataException($"EWF: segment #{segIx} table header at offset {dataStart} does not match its checksum.");
        }

        // The declared entry count must fit the section that declared it. Without this check a
        // container claiming four billion entries either allocates 32 GB or walks off the end
        // of the section, the classic malformed-evidence crash.
        var needed = 24L + (long)entryCount * 4;
        if (needed > dataLen)
        {
            throw new InvalidDataException(
                $"EWF: segment #{segIx} table declares {entryCount:N0} entries needing {needed:N0} bytes, but the section holds {dataLen:N0}.");
        }
        if ((segmentEntries + entryCount) * 4 > segmentLength)
        {
            throw new InvalidDataException(
                $"EWF: segment #{segIx} tables declare {segmentEntries + entryCount:N0} entries between them, more than a {segmentLength:N0}-byte segment can hold. The table sections overlap.");
        }
        var total = _chunkTotal + segmentEntries + entryCount;
        if (total > MaxTotalChunks)
        {
            throw new InvalidDataException(
                $"EWF: segment #{segIx} table brings the chain to {total:N0} entries, above the {MaxTotalChunks:N0}-chunk ceiling.");
        }
        if (tableBase > long.MaxValue - 0x8000_0000UL)
        {
            throw new InvalidDataException($"EWF: segment #{segIx} table declares an out-of-range base offset.");
        }
        return new ChunkTable
        {
            Segment = segIx,
            EntriesAt = dataStart + 24,
            Count = (int)entryCount,
            BaseOffset = (long)tableBase,
            // Exactly entries plus checksum. The older SMART layout keeps chunk data behind the
            // entries instead, and has no checksum there to look at.
            HasChecksum = dataLen == needed + 4,
            DataEnd = sectorsEnd > 0 && sectorsEnd <= dataStart ? sectorsEnd : segmentLength,
        };
    }

    public Stream OpenStream() => new EwfStream(this);

    /// <summary>Finds a chunk: its table, its offset in the segment, how it is stored, and how many bytes it can occupy.</summary>
    private (ChunkTable Table, long Offset, bool Compressed, long Extent) Locate(int chunkIndex)
    {
        int lo = 0, hi = _tables.Count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (_tables[mid].FirstChunk <= chunkIndex)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }
        var table = _tables[lo];
        var entries = LoadTable(table);
        var index = (int)(chunkIndex - table.FirstChunk);
        var offset = (entries[index] & 0x7FFF_FFFFL) + table.BaseOffset;

        // The chunk ends where the next one of the same table starts, or with the chunk data.
        var end = offset < table.DataEnd ? table.DataEnd : _segments[table.Segment].Length;
        if (index + 1 < entries.Length)
        {
            var next = (entries[index + 1] & 0x7FFF_FFFFL) + table.BaseOffset;
            if (next > offset)
            {
                end = Math.Min(end, next);
            }
        }
        return (table, offset, (entries[index] & 0x8000_0000u) != 0, Math.Max(0, end - offset));
    }

    /// <summary>
    /// Decodes one chunk. Always returns exactly the chunk's logical length: a chunk that
    /// fails to decompress, or that is truncated on disk, is zero-filled and recorded in
    /// <see cref="DamagedChunks"/>. Returning a short buffer instead would make
    /// <see cref="EwfStream"/> report a premature end-of-stream, and a hash taken over that
    /// stream would cover only part of the image while looking like a complete read.
    /// </summary>
    internal byte[] ReadChunk(int chunkIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(chunkIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(chunkIndex, ChunkCount);

        var chunkBytes = LogicalChunkLength(chunkIndex);
        if (chunkBytes <= 0)
        {
            return [];
        }
        var (table, phys, compressed, extent) = Locate(chunkIndex);
        var file = _segments[table.Segment];
        if (phys < 0 || phys >= file.Length)
        {
            return Damaged(chunkIndex, chunkBytes);
        }

        var buf = new byte[chunkBytes];
        if (!compressed)
        {
            // A stored chunk is raw bytes followed by their Adler-32. A short read means the
            // segment is truncated.
            file.Position = phys;
            var filled = ReadUpTo(file, buf);
            if (filled < buf.Length)
            {
                Array.Clear(buf, filled, buf.Length - filled);
                RecordDamage(chunkIndex);
            }
            else if (extent >= chunkBytes + 4)
            {
                var recorded = new byte[4];
                if (ReadUpTo(file, recorded) < 4 || !ChecksumOk(buf, BitConverter.ToUInt32(recorded)))
                {
                    RecordDamage(chunkIndex);
                }
            }
            return buf;
        }

        try
        {
            if (Inflate(file, phys, extent, buf, out var sound) < buf.Length || !sound)
            {
                RecordDamage(chunkIndex);
            }
            return buf;
        }
        catch (InvalidDataException)
        {
            return Damaged(chunkIndex, chunkBytes);
        }
        catch (EndOfStreamException)
        {
            return Damaged(chunkIndex, chunkBytes);
        }
    }

    /// <summary>
    /// Inflates one chunk into <paramref name="buf"/> and returns how much it gave.
    /// <paramref name="sound"/> is false when the data came out in full but does not match the
    /// checksum at its end, which zlib only looks at once it is asked for more.
    /// </summary>
    private static int Inflate(Stream file, long offset, long extent, byte[] buf, out bool sound)
    {
        // Bound the deflate stream to this chunk's physical extent so a corrupt chunk
        // can't consume the following chunk's bytes as if they were its own.
        using var slice = new BoundedStream(file, offset, extent);
        using var zlib = new ZLibStream(slice, CompressionMode.Decompress, leaveOpen: true);
        var filled = 0;
        while (filled < buf.Length)
        {
            int r = zlib.Read(buf, filled, buf.Length - filled);
            if (r == 0)
            {
                break;
            }
            filled += r;
        }
        sound = true;
        if (filled == buf.Length)
        {
            try
            {
                zlib.ReadByte();
            }
            catch (InvalidDataException)
            {
                sound = false;
            }
        }
        return filled;
    }

    /// <summary>How many media bytes a chunk really holds, for an image that does not say how long it is.</summary>
    private int MeasureChunk(int chunkIndex)
    {
        var (table, phys, compressed, extent) = Locate(chunkIndex);
        if (!compressed)
        {
            return (int)Math.Clamp(extent - 4, 0, ChunkSize);
        }
        try
        {
            return Inflate(_segments[table.Segment], phys, extent, new byte[ChunkSize], out _);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return ChunkSize;
        }
    }

    /// <summary>Logical (decoded) length of a chunk: full chunk size except for a short final chunk.</summary>
    private int LogicalChunkLength(int chunkIndex)
    {
        var full = ChunkSize;
        if (chunkIndex != ChunkCount - 1)
        {
            return full;
        }
        long remaining = (long)NumberOfSectors - (long)chunkIndex * SectorsPerChunk;
        if (remaining <= 0)
        {
            return 0;
        }
        return (int)Math.Min(full, remaining * BytesPerSector);
    }

    private byte[] Damaged(int chunkIndex, int length)
    {
        RecordDamage(chunkIndex);
        return new byte[length];
    }

    private void RecordDamage(int chunkIndex)
    {
        // Bounded so a wholly corrupt image can't grow this list without limit.
        if (_damagedChunks.Count < 100_000 && (_damagedChunks.Count == 0 || _damagedChunks[^1] != chunkIndex))
        {
            _damagedChunks.Add(chunkIndex);
        }
    }

    /// <summary>
    /// Re-reads the entire decoded media and compares the result against the MD5 / SHA-1 the
    /// acquisition tool recorded inside the container.
    ///
    /// <para>This is the only thing that makes <see cref="RecordedMd5"/> and
    /// <see cref="RecordedSha1"/> mean anything. Those properties are the hashes the container
    /// <em>claims</em> about itself - an examiner reading them off a metadata panel is reading
    /// the suspect file's own assertion, not a verification. Call this to turn the claim into
    /// a finding.</para>
    /// </summary>
    public async Task<EwfVerificationResult> VerifyAsync(
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        using var md5 = MD5.Create();
        using var sha1 = SHA1.Create();

        await using var stream = OpenStream();
        var buffer = new byte[4 * 1024 * 1024];
        long total = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            md5.TransformBlock(buffer, 0, read, null, 0);
            sha1.TransformBlock(buffer, 0, read, null, 0);
            total += read;
            progress?.Report(total);
        }

        md5.TransformFinalBlock([], 0, 0);
        sha1.TransformFinalBlock([], 0, 0);

        var computedMd5 = Convert.ToHexStringLower(md5.Hash!);
        var computedSha1 = Convert.ToHexStringLower(sha1.Hash!);

        var md5Match = RecordedMd5 is not null
            ? string.Equals(RecordedMd5, computedMd5, StringComparison.OrdinalIgnoreCase)
            : (bool?)null;
        var sha1Match = RecordedSha1 is not null
            ? string.Equals(RecordedSha1, computedSha1, StringComparison.OrdinalIgnoreCase)
            : (bool?)null;

        return new EwfVerificationResult(
            BytesVerified: total,
            ExpectedMd5: RecordedMd5,
            ComputedMd5: computedMd5,
            ExpectedSha1: RecordedSha1,
            ComputedSha1: computedSha1,
            Md5Match: md5Match,
            Sha1Match: sha1Match,
            DamagedChunkCount: _damagedChunks.Count);
    }

    private static byte[] ReadExact(Stream s, int n)
    {
        var b = new byte[n];
        var filled = ReadUpTo(s, b);
        if (filled < n)
        {
            throw new EndOfStreamException();
        }
        return b;
    }

    /// <summary>Reads up to <c>b.Length</c> bytes, returning how many were actually available.</summary>
    private static int ReadUpTo(Stream s, byte[] b)
    {
        int filled = 0;
        while (filled < b.Length)
        {
            int r = s.Read(b, filled, b.Length - filled);
            if (r <= 0)
            {
                break;
            }
            filled += r;
        }
        return filled;
    }

    private static byte[] ReadAt(Stream s, long offset, int length)
    {
        var save = s.Position;
        try
        {
            s.Position = offset;
            return ReadExact(s, length);
        }
        finally
        {
            s.Position = save;
        }
    }

    private static string ReadCString(ReadOnlySpan<byte> buf)
    {
        int end = buf.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? buf : buf[..end]);
    }

    /// <summary>
    /// Inflates a header section. Output is capped at <see cref="MaxHeaderStringBytes"/>: the
    /// header is a few hundred bytes of case metadata in every real container, and an unbounded
    /// copy here would let a crafted zlib stream exhaust memory before any evidence is read.
    /// </summary>
    private static string DecompressString(byte[] zlibBytes, bool utf16)
    {
        using var ms = new MemoryStream(zlibBytes);
        using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
        using var raw = new MemoryStream();

        var buffer = new byte[64 * 1024];
        var total = 0;
        while (true)
        {
            var read = zlib.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                break;
            }
            total += read;
            if (total > MaxHeaderStringBytes)
            {
                throw new InvalidDataException("EWF: header section decompresses beyond its permitted size.");
            }
            raw.Write(buffer, 0, read);
        }

        var bytes = raw.ToArray();
        return utf16
            ? Encoding.Unicode.GetString(bytes).TrimEnd('\0')
            : Encoding.ASCII.GetString(bytes).TrimEnd('\0');
    }

    public void Dispose()
    {
        if (_ownsStreams)
        {
            foreach (var s in _segments) { try { s.Dispose(); } catch { } }
        }
    }

    /// <summary>
    /// Read-only view of a fixed byte range of an underlying seekable stream, so a decompressor
    /// handed a corrupt chunk cannot read past that chunk's physical extent.
    /// </summary>
    private sealed class BoundedStream(Stream inner, long start, long length) : Stream
    {
        private long _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = length - _offset;
            if (remaining <= 0)
            {
                return 0;
            }
            var want = (int)Math.Min(buffer.Length, remaining);
            inner.Position = start + _offset;
            var read = inner.Read(buffer[..want]);
            _offset += read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>Outcome of re-hashing an EWF container against the hashes recorded inside it.</summary>
/// <param name="BytesVerified">Total decoded bytes read.</param>
/// <param name="ExpectedMd5">MD5 recorded in the container, or null if it recorded none.</param>
/// <param name="ComputedMd5">MD5 actually computed over the decoded media.</param>
/// <param name="ExpectedSha1">SHA-1 recorded in the container, or null if it recorded none.</param>
/// <param name="ComputedSha1">SHA-1 actually computed over the decoded media.</param>
/// <param name="Md5Match">True/false when the container recorded an MD5; null when it did not.</param>
/// <param name="Sha1Match">True/false when the container recorded a SHA-1; null when it did not.</param>
/// <param name="DamagedChunkCount">Chunks that could not be decoded, or do not match their own checksum.</param>
public sealed record EwfVerificationResult(
    long BytesVerified,
    string? ExpectedMd5,
    string ComputedMd5,
    string? ExpectedSha1,
    string ComputedSha1,
    bool? Md5Match,
    bool? Sha1Match,
    int DamagedChunkCount)
{
    /// <summary>
    /// True only when the container recorded at least one hash and every hash it recorded
    /// matched. A container that records no hashes cannot be verified and returns false -
    /// "nothing to check" must never read as "checked and fine".
    /// </summary>
    public bool Verified =>
        DamagedChunkCount == 0 &&
        (Md5Match is not null || Sha1Match is not null) &&
        Md5Match is not false &&
        Sha1Match is not false;

    /// <summary>One-line summary suitable for a status badge or a report line.</summary>
    public string Summary()
    {
        if (Md5Match is null && Sha1Match is null)
        {
            return $"Unverifiable - container records no acquisition hash. Computed SHA-1 {ComputedSha1}.";
        }
        if (Verified)
        {
            var which = Sha1Match is not null ? "SHA-1" : "MD5";
            return $"Verified - {which} matches the acquisition hash over {BytesVerified:N0} bytes.";
        }

        var failed = new List<string>();
        if (Md5Match is false) failed.Add($"MD5 expected {ExpectedMd5}, got {ComputedMd5}");
        if (Sha1Match is false) failed.Add($"SHA-1 expected {ExpectedSha1}, got {ComputedSha1}");
        if (DamagedChunkCount > 0) failed.Add($"{DamagedChunkCount:N0} damaged chunk(s)");
        return "VERIFICATION FAILED - " + string.Join("; ", failed);
    }
}
