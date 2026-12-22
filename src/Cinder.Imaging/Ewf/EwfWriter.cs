using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Cinder.Imaging.Ewf;

/// <summary>
/// Writes Expert Witness (EnCase 6 layout) containers: <c>.E01</c>, <c>.E02</c>, … Bytes are
/// fed in through <see cref="Write(ReadOnlySpan{byte})"/>, cut into chunks, zlib-compressed
/// (or stored with an Adler-32 when compression would not help), and laid out as
/// <c>sectors</c> / <c>table</c> / <c>table2</c> runs that roll over to a new segment file
/// before the 2 GiB offset limit the 31-bit table entries impose.
///
/// <para>Segment 1 opens with two <c>header2</c> sections and a <c>header</c> (case metadata,
/// as EnCase writes them), then <c>volume</c>; every later segment opens with <c>data</c>.
/// The final segment closes with <c>digest</c>, <c>hash</c>, an <c>error2</c> section when
/// sectors were unreadable, and <c>done</c>. Media size need not be known up front: the
/// geometry sections are patched when <see cref="Finish"/> runs, so a device of unknown length
/// images correctly.</para>
///
/// <para>Every descriptor and every fixed-layout section carries the Adler-32 the format
/// requires, so libewf, FTK Imager and EnCase accept the output - not only Cinder's own
/// reader, which is more forgiving.</para>
/// </summary>
public sealed class EwfWriter : IDisposable
{
    public sealed record Options
    {
        public uint BytesPerSector { get; init; } = 512;
        public uint SectorsPerChunk { get; init; } = 64;                   // 32 KiB, the EnCase default
        public long MaxSegmentBytes { get; init; } = 1500L * 1024 * 1024;  // FTK Imager's default; must stay below 2 GiB
        public CompressionLevel Compression { get; init; } = CompressionLevel.Optimal;
        public bool Compress { get; init; } = true;
        public string? CaseNumber { get; init; }
        public string? EvidenceNumber { get; init; }
        public string? Examiner { get; init; }
        public string? Description { get; init; }
        public string? Notes { get; init; }
        public string? DeviceModel { get; init; }
        public string? DeviceSerial { get; init; }
        public string AcquisitionTool { get; init; } = "Cinder";
        /// <summary>0x00 removable, 0x01 fixed, 0x03 optical, 0x0E logical.</summary>
        public byte MediaType { get; init; } = 0x01;
        /// <summary>0x01 image file, 0x02 physical device (OR'd), 0x04 write-blocked.</summary>
        public byte MediaFlags { get; init; } = 0x02;

        /// <summary>
        /// Size of the media about to be written, when it is known. The writer checks it against
        /// what the format can hold before creating anything, instead of failing hours later, and
        /// uses larger chunks when the usual size would need more chunks than readers can index.
        /// </summary>
        public long? ExpectedMediaBytes { get; init; }

        /// <summary>Chunks compressed at the same time. 1 compresses on the calling thread.</summary>
        public int Parallelism { get; init; } = Math.Clamp(Environment.ProcessorCount, 1, 16);

        public DateTimeOffset AcquisitionTime { get; init; } = DateTimeOffset.UtcNow;

        /// <summary>
        /// When set (for example <c>".partial"</c>), every segment is written as
        /// <c>&lt;segment path&gt;&lt;suffix&gt;</c> and only renamed to its real name once
        /// <see cref="Finish"/> has completed. A writer that is cancelled, fails or is disposed
        /// early then never leaves a file at a segment path, where it would be taken for part of
        /// a finished image. Null (the default) writes straight to the segment paths.
        /// </summary>
        public string? PartialSuffix { get; init; }

        /// <summary>
        /// False (the default): the writer refuses to start, with
        /// <see cref="OutputExistsException"/>, if any file already sits at any segment name of
        /// the target chain (<c>.E01</c> to <c>.ZZZ</c>) or at its partial-suffixed name. An
        /// existing image is never replaced by accident, and a new, shorter image can never be
        /// left with the tail of an older one behind it.
        ///
        /// <para>True: existing segments are replaced, and when the image is finished any
        /// higher-numbered segments still following it - the rest of the image that was
        /// overwritten - are deleted and listed in <see cref="RemovedStaleSegments"/>, so that
        /// no reader can stitch them onto the new image.</para>
        /// </summary>
        public bool Overwrite { get; init; }
    }

    private const int SegmentHeaderLength = 13;
    private const int SectionHeaderLength = 76;
    private const int MaxTableEntries = 16375;              // EnCase 6 ceiling per table section
    private const long OffsetCeiling = 0x7FFF_FFFFL;        // table entries are 31-bit

    /// <summary>Segments up to <c>.EZZ</c>, which every tool names the same way.</summary>
    internal const int CommonSegmentLimit = 99 + 26 * 26;

    /// <summary>
    /// Segments up to <c>.ZZZ</c>: after <c>.EZZ</c> the first letter moves on to F, as EnCase and
    /// libewf name them. The 16-bit segment number in each header has room for all of them.
    /// </summary>
    internal const int MaxSegments = 99 + 22 * 26 * 26;

    /// <summary>Media handed to the compressing threads at a time.</summary>
    private const int BatchBytes = 4 * 1024 * 1024;

    private const long MinSegmentBytes = 4L * 1024 * 1024;
    internal const long MaxSegmentSizeBytes = 2000L * 1024 * 1024;

    private readonly string _firstPath;
    private readonly Options _o;
    private readonly int _chunkSize;
    private readonly byte[] _pending;
    private int _pendingLength;
    private readonly List<string> _segmentPaths = [];
    private readonly List<(string Path, long Offset)> _geometrySections = [];
    private readonly List<(long FirstSector, long Count)> _badRanges = [];

    private FileStream? _seg;
    private int _segmentNumber;
    private long _sectorsDescriptorOffset = -1;
    private readonly List<uint> _tableEntries = [];
    private long _chunkCount;
    private long _bytesWritten;
    private bool _finished;

    public EwfWriter(string firstSegmentPath, Options? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(firstSegmentPath);
        _o = options ?? new Options();
        if (_o.BytesPerSector is 0 or > (1 << 20))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "bytes per sector must be 1..1 MiB");
        }
        if (_o.SectorsPerChunk is 0 or > (1 << 16))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "sectors per chunk must be 1..65536");
        }
        if (_o.MaxSegmentBytes is < MinSegmentBytes or > MaxSegmentSizeBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "segment size must be between 4 MiB and 2000 MiB: table offsets are 31-bit");
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(_o.Parallelism, 1, nameof(options));
        if (!IsFirstSegmentName(firstSegmentPath))
        {
            throw new ArgumentException(
                $"EWF: '{Path.GetFileName(firstSegmentPath)}' is not a usable name for an E01 image. The name must end in .E01: " +
                "the later segments are named from it (.E02, .E03, ...) and no reader finds them otherwise.", nameof(firstSegmentPath));
        }
        if (_o.ExpectedMediaBytes is { } expected)
        {
            _o = _o with { SectorsPerChunk = ChooseSectorsPerChunk(expected, _o.BytesPerSector, _o.SectorsPerChunk) };
            var needed = SegmentsNeeded(expected, _o.BytesPerSector * _o.SectorsPerChunk, _o.MaxSegmentBytes);
            if (needed > MaxSegments)
            {
                throw new NotSupportedException(
                    $"EWF: {expected:N0} bytes would need up to {needed:N0} segments of {_o.MaxSegmentBytes / (1024 * 1024):N0} MiB and the format has names for {MaxSegments:N0}. " +
                    "Nothing was written. Use a larger segment size, or write a raw or AFF4 image.");
            }
        }
        _firstPath = Path.GetFullPath(firstSegmentPath);
        _chunkSize = checked((int)(_o.BytesPerSector * _o.SectorsPerChunk));
        _pending = new byte[_chunkSize];
        Directory.CreateDirectory(Path.GetDirectoryName(_firstPath)!);
        if (!_o.Overwrite)
        {
            RefuseIfChainExists();
        }
        OpenSegment();
    }

    /// <summary>True for a name whose extension is a letter followed by 01 (<c>.E01</c>), which the segment names derive from.</summary>
    public static bool IsFirstSegmentName(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Length == 4 && char.IsAsciiLetter(ext[1]) && ext[2] == '0' && ext[3] == '1';
    }

    /// <summary>
    /// The most segments an image of <paramref name="mediaBytes"/> can take: nothing compresses,
    /// and every chunk carries its checksum and its entries in both tables.
    /// </summary>
    internal static long SegmentsNeeded(long mediaBytes, long chunkSize, long segmentBytes)
    {
        var chunks = (mediaBytes + chunkSize - 1) / chunkSize;
        var perChunk = chunkSize + 4 + 2 * 4;
        // Per segment: header metadata, geometry, the slack kept for trailing sections, and a
        // table header plus three descriptors for every run of MaxTableEntries chunks.
        var runs = segmentBytes / (chunkSize * MaxTableEntries) + 2;
        var usable = segmentBytes - 16 * 1024 - runs * (3 * SectionHeaderLength + 2 * 28) - perChunk;
        var chunksPerSegment = Math.Max(1, usable / perChunk);
        return (chunks + chunksPerSegment - 1) / chunksPerSegment;
    }

    /// <summary>Doubles the chunk size until the chunk count fits a 31-bit index. Only media above 64 TiB is affected.</summary>
    internal static uint ChooseSectorsPerChunk(long mediaBytes, uint bytesPerSector, uint sectorsPerChunk)
    {
        while (mediaBytes / ((long)bytesPerSector * sectorsPerChunk) >= int.MaxValue && sectorsPerChunk < 32768)
        {
            sectorsPerChunk *= 2;
        }
        return sectorsPerChunk;
    }

    /// <summary>
    /// The segment size to use for media of a known size: the one asked for, unless that would
    /// take the chain past <c>.EZZ</c>, where some tools stop looking. Then the smallest size
    /// that avoids it, up to the 2000 MiB the format allows.
    /// </summary>
    internal static long ChooseSegmentBytes(long? mediaBytes, long requested)
    {
        if (mediaBytes is not { } media || SegmentsNeeded(media, 32 * 1024, requested) <= CommonSegmentLimit)
        {
            return requested;
        }
        const long Step = 100L * 1024 * 1024;
        for (var size = requested / Step * Step + Step; size < MaxSegmentSizeBytes; size += Step)
        {
            if (SegmentsNeeded(media, 32 * 1024, size) <= CommonSegmentLimit)
            {
                return size;
            }
        }
        return MaxSegmentSizeBytes;
    }

    /// <summary>
    /// The segment files of the finished container. With <see cref="Options.PartialSuffix"/>
    /// set these names only exist on disk after <see cref="Finish"/>; until then the data is in
    /// <see cref="WorkingPaths"/>.
    /// </summary>
    public IReadOnlyList<string> SegmentPaths => _segmentPaths;

    /// <summary>The files actually being written: the segment paths plus the partial suffix, if any.</summary>
    public IReadOnlyList<string> WorkingPaths => [.. _segmentPaths.Select(WorkPath)];

    /// <summary>
    /// Bad sectors reported through <see cref="AddBadSectors"/> that the <c>error2</c> section
    /// could not hold: its sector numbers are 32-bit, so a sector at or beyond 2^32 (2 TiB at
    /// 512 bytes per sector) has no representation. They are left out rather than recorded at
    /// a wrong location. Valid after <see cref="Finish"/>.
    /// </summary>
    public long BadSectorsNotRecorded { get; private set; }

    private string WorkPath(string segmentPath) =>
        string.IsNullOrEmpty(_o.PartialSuffix) ? segmentPath : segmentPath + _o.PartialSuffix;

    public long BytesWritten => _bytesWritten;
    public long ChunkCount => _chunkCount;
    public int ChunkSize => _chunkSize;

    /// <summary>Appends media bytes. Any amount; chunking is internal.</summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_seg is null, this);
        if (_finished)
        {
            throw new InvalidOperationException("The container has been finished.");
        }
        while (data.Length > 0)
        {
            // Whole chunks straight from the caller's buffer are compressed side by side and
            // written in order.
            var whole = Math.Min(data.Length, Math.Max(BatchBytes, _chunkSize)) / _chunkSize;
            if (_pendingLength == 0 && whole > 1 && _o.Parallelism > 1 && Compresses)
            {
                var batch = data[..(whole * _chunkSize)];
                EmitChunks(batch);
                _bytesWritten += batch.Length;
                data = data[batch.Length..];
                continue;
            }

            var take = Math.Min(_chunkSize - _pendingLength, data.Length);
            data[..take].CopyTo(_pending.AsSpan(_pendingLength));
            _pendingLength += take;
            _bytesWritten += take;
            data = data[take..];
            if (_pendingLength == _chunkSize)
            {
                EmitChunk(_pending.AsSpan(0, _pendingLength));
                _pendingLength = 0;
            }
        }
    }

    /// <summary>Records a run of sectors that could not be read (they were zero-filled in the data).</summary>
    public void AddBadSectors(long firstSector, long count)
    {
        if (count <= 0)
        {
            return;
        }
        if (_badRanges.Count > 0 && _badRanges[^1].FirstSector + _badRanges[^1].Count == firstSector)
        {
            _badRanges[^1] = (_badRanges[^1].FirstSector, _badRanges[^1].Count + count);
        }
        else
        {
            _badRanges.Add((firstSector, count));
        }
    }

    /// <summary>
    /// Flushes the last chunk, closes the open table, writes the digest / hash / error / done
    /// sections and patches the geometry recorded at the start of every segment. The digests are
    /// the caller's - the writer does not hash, so the values the container records are the ones
    /// the imager computed over what it read.
    ///
    /// <para>The format stores whole sectors. If the bytes written do not end on a sector
    /// boundary the last sector is zero-padded here, and a digest taken over the unpadded bytes
    /// will then not match the stored media in any verifier. Callers with such a source must
    /// write the padding themselves and hash it, as <see cref="InProcessImager"/> does.</para>
    /// </summary>
    public void Finish(byte[]? md5, byte[]? sha1) => Close(md5, sha1, takeFinalNames: true);

    /// <summary>
    /// Closes the container as it stands, for an acquisition that failed part way: tables,
    /// geometry and the list of bad sectors are written, so what was acquired can be opened and
    /// read, but no digest is recorded and the segments keep their partial names. Without this
    /// the chunks of the last run would have no table and could not be found by any reader.
    /// </summary>
    public void FinishIncomplete() => Close(null, null, takeFinalNames: false);

    private void Close(byte[]? md5, byte[]? sha1, bool takeFinalNames)
    {
        ObjectDisposedException.ThrowIf(_seg is null, this);
        if (_finished)
        {
            return;
        }
        _finished = true;

        if (_pendingLength > 0)
        {
            // The format is sector-granular: a trailing partial sector is zero-padded and the
            // padding is reported through BytesWritten staying at the true count.
            var padded = (int)(((_pendingLength + _o.BytesPerSector - 1) / _o.BytesPerSector) * _o.BytesPerSector);
            _pending.AsSpan(_pendingLength, padded - _pendingLength).Clear();
            EmitChunk(_pending.AsSpan(0, padded));
            _pendingLength = 0;
        }
        CloseSectorsRun();

        // Trailing sections must not straddle the segment limit either.
        if (_seg!.Position + 4096 > _o.MaxSegmentBytes)
        {
            RollSegment();
        }

        // A digest that was not computed is not written at all. A zero-filled field would be
        // read back as a recorded hash of 00…00 and fail every verification. `digest` exists to
        // carry the SHA-1 (its MD5 field stays zero when there is none, which readers treat as
        // absent); `hash` carries the MD5.
        if (sha1 is not null)
        {
            var digest = new byte[80];
            (md5 ?? new byte[16]).AsSpan(0, 16).CopyTo(digest);
            sha1.AsSpan(0, 20).CopyTo(digest.AsSpan(16));
            WriteChecksum(digest, 76);
            WriteSection("digest", digest);
        }

        if (md5 is not null)
        {
            var hash = new byte[36];
            md5.AsSpan(0, 16).CopyTo(hash);
            WriteChecksum(hash, 32);
            WriteSection("hash", hash);
        }

        var errors = RepresentableBadRanges(out var notRecorded);
        BadSectorsNotRecorded = notRecorded;
        if (errors.Count > 0)
        {
            WriteSection("error2", BuildErrorSection(errors));
        }

        WriteTerminator("done");
        _seg.Flush();
        _seg.Dispose();
        _seg = null;

        PatchGeometry();
        if (!takeFinalNames)
        {
            return;
        }

        // Only now, with every segment stored, do they take their real names.
        if (!string.IsNullOrEmpty(_o.PartialSuffix))
        {
            foreach (var path in _segmentPaths)
            {
                File.Move(WorkPath(path), path, overwrite: _o.Overwrite);
            }
        }

        if (_o.Overwrite)
        {
            RemoveStaleTail();
        }
    }

    /// <summary>
    /// Segments of an earlier image that followed the last segment of this one and were deleted
    /// when it finished. Only ever non-empty with <see cref="Options.Overwrite"/> set.
    /// </summary>
    public IReadOnlyList<string> RemovedStaleSegments => _removedStale;

    private readonly List<string> _removedStale = [];

    /// <summary>Every existing file at a segment name of the target chain, or at its partial name.</summary>
    private void RefuseIfChainExists()
    {
        var existing = ExistingChain(_firstPath, _o.PartialSuffix);
        if (existing.Count > 0)
        {
            throw new OutputExistsException(
                $"EWF: {existing.Count} file(s) already exist at segment names of {_firstPath} (first: {existing[0]}). " +
                "Nothing was written. Choose another name, move the existing image away, or ask for it to be overwritten.",
                existing);
        }
    }

    /// <summary>
    /// Every file that exists at a segment name of the chain starting at
    /// <paramref name="firstSegmentPath"/>, or at such a name plus <paramref name="suffix"/>, in
    /// segment order. The folder is listed once rather than probed for each of the thousands of
    /// possible names, which matters on a network share.
    /// </summary>
    internal static IReadOnlyList<string> ExistingChain(string firstSegmentPath, string? suffix)
    {
        var first = Path.GetFullPath(firstSegmentPath);
        var folder = Path.GetDirectoryName(first)!;
        if (!Directory.Exists(folder))
        {
            return [];
        }
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var stem = Path.GetFileNameWithoutExtension(first) + ".";
        var found = new List<(int Number, bool Work, string Path)>();
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            var name = Path.GetFileName(file);
            if (!name.StartsWith(stem, comparison))
            {
                continue;
            }
            var ext = name[stem.Length..];
            var work = !string.IsNullOrEmpty(suffix) && ext.EndsWith(suffix, comparison);
            if (work)
            {
                ext = ext[..^suffix!.Length];
            }
            if (SegmentNumber(Path.GetExtension(first), ext) is not { } number)
            {
                continue;
            }
            var path = SegmentPath(first, number);
            if (string.Equals(Path.GetExtension(path), "." + ext, comparison))
            {
                found.Add((number, work, work ? path + suffix : path));
            }
        }
        return [.. found.OrderBy(f => f.Number).ThenBy(f => f.Work).Select(f => f.Path)];
    }

    /// <summary>The segment number an extension (without its dot) stands for in the chain that starts with <paramref name="firstExtension"/>, or null.</summary>
    private static int? SegmentNumber(string firstExtension, string ext)
    {
        if (ext.Length != 3 || firstExtension.Length != 4)
        {
            return null;
        }
        if (char.IsAsciiDigit(ext[1]) && char.IsAsciiDigit(ext[2]))
        {
            var n = (ext[1] - '0') * 10 + (ext[2] - '0');
            return char.ToUpperInvariant(ext[0]) == char.ToUpperInvariant(firstExtension[1]) && n >= 1 ? n : null;
        }
        if (!char.IsAsciiLetter(ext[0]) || !char.IsAsciiLetter(ext[1]) || !char.IsAsciiLetter(ext[2]))
        {
            return null;
        }
        var lead = char.ToUpperInvariant(ext[0]) - char.ToUpperInvariant(firstExtension[1]);
        if (lead < 0)
        {
            return null;
        }
        var number = 100 + lead * 26 * 26 + (char.ToUpperInvariant(ext[1]) - 'A') * 26 + (char.ToUpperInvariant(ext[2]) - 'A');
        return number <= LastSegmentFor(firstExtension[1]) ? number : null;
    }

    /// <summary>The last segment number that has a name for a chain whose extensions start with this letter.</summary>
    internal static int LastSegmentFor(char letter) => 99 + ('Z' - char.ToUpperInvariant(letter) + 1) * 26 * 26;

    /// <summary>
    /// Deletes the run of segment files that directly follows this image's last segment. They
    /// belonged to the image the caller asked to overwrite; left in place they would be found
    /// by name and read as part of this one. The run stops at the first missing name, so files
    /// beyond a gap, which no reader would attach to this chain, are not touched.
    /// </summary>
    private void RemoveStaleTail()
    {
        for (int n = _segmentNumber + 1; n <= LastSegment; n++)
        {
            var path = SegmentPath(_firstPath, n);
            var work = WorkPath(path);
            var found = false;
            foreach (var candidate in work == path ? new[] { path } : new[] { path, work })
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                    _removedStale.Add(candidate);
                    found = true;
                }
            }
            if (!found)
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        _seg?.Dispose();
        _seg = null;
    }

    // ---- chunks ------------------------------------------------------------------------

    private bool Compresses => _o.Compress && _o.Compression != CompressionLevel.NoCompression;

    /// <summary>Encodes several whole chunks at once and writes them in order.</summary>
    private void EmitChunks(ReadOnlySpan<byte> plain)
    {
        // A span cannot cross threads, so the batch is copied; that costs nothing next to zlib.
        var buffer = plain.ToArray();
        var encoded = new (byte[] Payload, bool Compressed)[buffer.Length / _chunkSize];
        Parallel.For(0, encoded.Length, new ParallelOptions { MaxDegreeOfParallelism = _o.Parallelism },
            i => encoded[i] = Encode(buffer.AsSpan(i * _chunkSize, _chunkSize)));
        foreach (var (payload, compressed) in encoded)
        {
            AppendChunk(payload, compressed);
        }
    }

    private void EmitChunk(ReadOnlySpan<byte> plain)
    {
        var (payload, compressed) = Encode(plain);
        AppendChunk(payload, compressed);
    }

    /// <summary>A chunk as it is stored: zlib when that is smaller, otherwise raw with its Adler-32. Safe on any thread.</summary>
    private (byte[] Payload, bool Compressed) Encode(ReadOnlySpan<byte> plain)
    {
        if (Compresses)
        {
            var packed = Deflate(plain, _o.Compression);
            if (packed.Length < plain.Length + 4)
            {
                return (packed, true);
            }
        }
        return (Stored(plain), false);
    }

    private void AppendChunk(byte[] payload, bool compressed)
    {
        // Roll over when this chunk would push the segment past its limit, or the table is full.
        if (_sectorsDescriptorOffset >= 0 &&
            (_seg!.Position + payload.Length + 4096 > _o.MaxSegmentBytes || _tableEntries.Count >= MaxTableEntries))
        {
            CloseSectorsRun();
            if (_seg!.Position + payload.Length + 4096 > _o.MaxSegmentBytes)
            {
                RollSegment();
            }
        }
        if (_sectorsDescriptorOffset < 0)
        {
            OpenSectorsRun();
        }

        var offset = _seg!.Position;
        if (offset > OffsetCeiling)
        {
            throw new InvalidOperationException("EWF: chunk offset exceeds the 31-bit table limit; lower the segment size.");
        }
        _seg.Write(payload);
        _tableEntries.Add((uint)offset | (compressed ? 0x8000_0000u : 0u));
        _chunkCount++;
    }

    private static byte[] Deflate(ReadOnlySpan<byte> input, CompressionLevel level)
    {
        using var ms = new MemoryStream(input.Length / 2 + 64);
        using (var z = new ZLibStream(ms, level, leaveOpen: true))
        {
            z.Write(input);
        }
        return ms.ToArray();
    }

    /// <summary>An uncompressed chunk is the data followed by its Adler-32.</summary>
    private static byte[] Stored(ReadOnlySpan<byte> plain)
    {
        var buf = new byte[plain.Length + 4];
        plain.CopyTo(buf);
        BitConverter.TryWriteBytes(buf.AsSpan(plain.Length), Adler32(plain));
        return buf;
    }

    // ---- sections ------------------------------------------------------------------------

    private void OpenSectorsRun()
    {
        _sectorsDescriptorOffset = _seg!.Position;
        // Placeholder descriptor; size and next are patched when the run closes.
        _seg.Write(new byte[SectionHeaderLength]);
        _tableEntries.Clear();
    }

    private void CloseSectorsRun()
    {
        if (_sectorsDescriptorOffset < 0)
        {
            return;
        }
        var end = _seg!.Position;
        var size = end - _sectorsDescriptorOffset;
        _seg.Position = _sectorsDescriptorOffset;
        _seg.Write(Descriptor("sectors", next: end, size: size));
        _seg.Position = end;
        _sectorsDescriptorOffset = -1;

        var table = BuildTable();
        WriteSection("table", table);
        WriteSection("table2", table);
        _tableEntries.Clear();
    }

    private byte[] BuildTable()
    {
        // header: entry count (4), padding (4), base offset (8), padding (4), checksum (4)
        var n = _tableEntries.Count;
        var t = new byte[24 + n * 4 + 4];
        BitConverter.TryWriteBytes(t.AsSpan(0), (uint)n);
        BitConverter.TryWriteBytes(t.AsSpan(8), 0UL);
        WriteChecksum(t, 20);
        for (int i = 0; i < n; i++)
        {
            BitConverter.TryWriteBytes(t.AsSpan(24 + i * 4), _tableEntries[i]);
        }
        BitConverter.TryWriteBytes(t.AsSpan(24 + n * 4), Adler32(t.AsSpan(24, n * 4)));
        return t;
    }

    /// <summary>
    /// The bad ranges an <c>error2</c> section can express. Both of its fields are 32-bit, so a
    /// range is cut at sector 2^32 and whatever lies beyond is counted in
    /// <paramref name="notRecorded"/> instead of being clamped onto sector 0xFFFFFFFF, which
    /// would point an examiner at the wrong place on the disk.
    /// </summary>
    private List<(uint FirstSector, uint Count)> RepresentableBadRanges(out long notRecorded)
    {
        const long Limit = 1L << 32;
        notRecorded = 0;
        var result = new List<(uint, uint)>(_badRanges.Count);
        foreach (var (first, count) in _badRanges)
        {
            if (first < 0 || first >= Limit)
            {
                notRecorded += count;
                continue;
            }
            var fits = Math.Min(count, Math.Min(Limit - first, uint.MaxValue));
            notRecorded += count - fits;
            result.Add(((uint)first, (uint)fits));
        }
        return result;
    }

    private static byte[] BuildErrorSection(List<(uint FirstSector, uint Count)> ranges)
    {
        // header: entry count (4), unknown (512), checksum (4); entries: first sector (4), count (4); checksum (4)
        var n = ranges.Count;
        var e = new byte[520 + n * 8 + 4];
        BitConverter.TryWriteBytes(e.AsSpan(0), (uint)n);
        WriteChecksum(e, 516);
        for (int i = 0; i < n; i++)
        {
            BitConverter.TryWriteBytes(e.AsSpan(520 + i * 8), ranges[i].FirstSector);
            BitConverter.TryWriteBytes(e.AsSpan(524 + i * 8), ranges[i].Count);
        }
        BitConverter.TryWriteBytes(e.AsSpan(520 + n * 8), Adler32(e.AsSpan(520, n * 8)));
        return e;
    }

    private byte[] BuildGeometry()
    {
        var sectorCount = (ulong)((_bytesWritten + _o.BytesPerSector - 1) / _o.BytesPerSector);
        var v = new byte[1052];
        v[0] = _o.MediaType;
        BitConverter.TryWriteBytes(v.AsSpan(4), (uint)Math.Min(uint.MaxValue, (ulong)_chunkCount));
        BitConverter.TryWriteBytes(v.AsSpan(8), _o.SectorsPerChunk);
        BitConverter.TryWriteBytes(v.AsSpan(12), _o.BytesPerSector);
        BitConverter.TryWriteBytes(v.AsSpan(16), sectorCount);
        // CHS geometry is informational; EnCase fills a plausible 255/63 decomposition.
        var cylinders = sectorCount / (255UL * 63UL);
        BitConverter.TryWriteBytes(v.AsSpan(24), (uint)Math.Min(uint.MaxValue, cylinders));
        BitConverter.TryWriteBytes(v.AsSpan(28), 255u);
        BitConverter.TryWriteBytes(v.AsSpan(32), 63u);
        v[36] = _o.MediaFlags;
        v[52] = _o.Compress && _o.Compression != CompressionLevel.NoCompression
            ? (byte)(_o.Compression == CompressionLevel.SmallestSize ? 2 : 1)
            : (byte)0;
        BitConverter.TryWriteBytes(v.AsSpan(56), 1u);   // error granularity: sectors
        _setIdentifier.CopyTo(v.AsSpan(64));
        WriteChecksum(v, 1048);
        return v;
    }

    private readonly byte[] _setIdentifier = Guid.NewGuid().ToByteArray();

    private void WriteSection(string type, ReadOnlySpan<byte> data)
    {
        var start = _seg!.Position;
        var size = SectionHeaderLength + data.Length;
        _seg.Write(Descriptor(type, next: start + size, size: size));
        _seg.Write(data);
    }

    private void WriteTerminator(string type)
    {
        var start = _seg!.Position;
        _seg.Write(Descriptor(type, next: start, size: SectionHeaderLength));
    }

    private static byte[] Descriptor(string type, long next, long size)
    {
        var d = new byte[SectionHeaderLength];
        Encoding.ASCII.GetBytes(type).CopyTo(d, 0);
        BitConverter.TryWriteBytes(d.AsSpan(16), next);
        BitConverter.TryWriteBytes(d.AsSpan(24), size);
        WriteChecksum(d, 72);
        return d;
    }

    // ---- segments ------------------------------------------------------------------------

    private void OpenSegment()
    {
        _segmentNumber++;
        if (_segmentNumber > LastSegment)
        {
            _segmentNumber--;
            throw new InvalidOperationException($"EWF: the image needs more than the {LastSegment:N0} segments the format has names for. Use a larger segment size.");
        }
        var path = SegmentPath(_firstPath, _segmentNumber);
        _seg = new FileStream(WorkPath(path), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20);
        _segmentPaths.Add(path);

        var header = new byte[SegmentHeaderLength];
        new byte[] { 0x45, 0x56, 0x46, 0x09, 0x0D, 0x0A, 0xFF, 0x00 }.CopyTo(header, 0);
        header[8] = 0x01;
        BitConverter.TryWriteBytes(header.AsSpan(9), (ushort)_segmentNumber);
        _seg.Write(header);

        if (_segmentNumber == 1)
        {
            var h2 = Deflate(Header2(), CompressionLevel.Optimal);
            WriteSection("header2", h2);
            WriteSection("header2", h2);
            WriteSection("header", Deflate(Header(), CompressionLevel.Optimal));
            _geometrySections.Add((path, _seg.Position));
            WriteSection("volume", BuildGeometry());
        }
        else
        {
            _geometrySections.Add((path, _seg.Position));
            WriteSection("data", BuildGeometry());
        }
    }

    private int LastSegment => LastSegmentFor(Path.GetExtension(_firstPath)[1]);

    private void RollSegment()
    {
        CloseSectorsRun();
        WriteTerminator("next");
        _seg!.Flush();
        _seg.Dispose();
        _seg = null;
        OpenSegment();
    }

    /// <summary>Re-writes every volume / data section with the final chunk and sector counts.</summary>
    private void PatchGeometry()
    {
        var geometry = BuildGeometry();
        foreach (var (path, offset) in _geometrySections)
        {
            using var f = new FileStream(WorkPath(path), FileMode.Open, FileAccess.Write, FileShare.None);
            f.Position = offset + SectionHeaderLength;
            f.Write(geometry);
            // Every segment passes through here once, after its last byte was written, so this
            // is where the whole chain reaches the medium.
            Durable.FlushToDisk(f);
        }
    }

    /// <summary>
    /// <c>.E01</c> to <c>.E99</c>, then <c>.EAA</c> to <c>.EZZ</c>, then <c>.FAA</c> and on to
    /// <c>.ZZZ</c>: the order EnCase and libewf use and the reader discovers.
    /// </summary>
    public static string SegmentPath(string firstSegmentPath, int number)
    {
        var ext = Path.GetExtension(firstSegmentPath);
        var letter = ext.Length >= 2 ? ext[1] : 'E';
        var stem = Path.Combine(Path.GetDirectoryName(firstSegmentPath) ?? ".", Path.GetFileNameWithoutExtension(firstSegmentPath));
        if (number == 1)
        {
            return firstSegmentPath;
        }
        if (number <= 99)
        {
            return stem + "." + letter + number.ToString("D2", CultureInfo.InvariantCulture);
        }
        var idx = number - 100;
        var a = char.IsAsciiLetterLower(letter) ? 'a' : 'A';
        return stem + "." + (char)(letter + idx / (26 * 26)) + (char)(a + idx / 26 % 26) + (char)(a + idx % 26);
    }

    // ---- metadata ------------------------------------------------------------------------

    private byte[] Header2()
    {
        // EnCase 6 header2: UTF-16LE with BOM. Tabs and newlines are structural, so they are
        // stripped from every value.
        var unix = _o.AcquisitionTime.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.Append("3\nmain\na\tc\tn\te\tt\tmd\tsn\tav\tov\tm\tu\tp\tdc\n");
        sb.Append(string.Join('\t',
            Clean(_o.Description), Clean(_o.CaseNumber), Clean(_o.EvidenceNumber), Clean(_o.Examiner), Clean(_o.Notes),
            Clean(_o.DeviceModel), Clean(_o.DeviceSerial), Clean(_o.AcquisitionTool), Clean(OsDescription()),
            unix, unix, "0", ""));
        sb.Append("\n\n");
        sb.Append("srce\n0\t1\np\tn\tid\tev\ttb\tlo\tpo\tah\tgu\taq\n0\t0\n\t\t\t\t\t-1\t-1\t\t\t\n\n");
        sb.Append("sub\n0\t1\np\tn\tid\tnu\tco\tgu\n0\t0\n\t\t\t\t1\t\n\n");
        var text = Encoding.Unicode.GetBytes(sb.ToString());
        var withBom = new byte[text.Length + 2];
        withBom[0] = 0xFF;
        withBom[1] = 0xFE;
        text.CopyTo(withBom, 2);
        return withBom;
    }

    private byte[] Header()
    {
        var t = _o.AcquisitionTime.ToUniversalTime();
        var stamp = string.Join(' ', t.Year, t.Month, t.Day, t.Hour, t.Minute, t.Second);
        var sb = new StringBuilder();
        sb.Append("1\nmain\nc\tn\ta\te\tt\tav\tov\tm\tu\tp\n");
        sb.Append(string.Join('\t',
            Clean(_o.CaseNumber), Clean(_o.EvidenceNumber), Clean(_o.Description), Clean(_o.Examiner), Clean(_o.Notes),
            Clean(_o.AcquisitionTool), Clean(OsDescription()), stamp, stamp, "0"));
        sb.Append("\n\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static string Clean(string? s) =>
        string.IsNullOrEmpty(s) ? "" : s.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');

    private static string OsDescription()
    {
        try
        {
            var d = System.Runtime.InteropServices.RuntimeInformation.OSDescription;
            return Encoding.ASCII.GetString(Encoding.ASCII.GetBytes(d));   // header is ASCII
        }
        catch { return "unknown"; }
    }

    // ---- checksums ------------------------------------------------------------------------

    private static void WriteChecksum(byte[] buffer, int at) =>
        BitConverter.TryWriteBytes(buffer.AsSpan(at), Adler32(buffer.AsSpan(0, at)));

    /// <summary>Adler-32 as zlib defines it; the checksum EWF uses everywhere.</summary>
    public static uint Adler32(ReadOnlySpan<byte> data)
    {
        const uint Mod = 65521;
        uint a = 1, b = 0;
        while (data.Length > 0)
        {
            var n = Math.Min(data.Length, 5552);
            for (int i = 0; i < n; i++)
            {
                a += data[i];
                b += a;
            }
            a %= Mod;
            b %= Mod;
            data = data[n..];
        }
        return (b << 16) | a;
    }
}
