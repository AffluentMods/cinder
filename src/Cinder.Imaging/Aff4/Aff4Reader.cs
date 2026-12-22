using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Cinder.Imaging.Aff4;

/// <summary>
/// Reads AFF4 physical-image containers: the ZIP volume, its <c>information.turtle</c>, the
/// <c>Image → Map → ImageStream</c> object chain, and bevies in the standard (uint64 offset +
/// uint32 length) or pre-standard (uint32 offset list) index layout with zlib, snappy, LZ4 or
/// stored chunks. Covers what
/// Cinder, pyaff4, libaff4 and Evimetry write for disk images; logical (file-per-object)
/// containers are not in scope.
///
/// <para>The turtle parser is deliberately small - subjects, predicate lists, IRIs, prefixed
/// names, literals with datatypes - because that is all these files contain, and a full RDF
/// stack would be a large dependency for it. Everything read from the container is treated
/// as untrusted: sizes are bounded, offsets are range-checked, and a chunk that fails to
/// decode is zero-filled and recorded in <see cref="DamagedChunks"/> rather than aborting.</para>
///
/// <para>The standard's symbolic streams are reproduced byte for byte as pyaff4 and Evimetry
/// define them, because the recorded hashes cover them: a repeated byte for <c>Zero</c> and
/// <c>SymbolicStreamXX</c>, and the repeated text <c>UNREADABLEDATA</c> or <c>UNKNOWN</c> where
/// the acquisition could not read, or did not look at, the source. Where those are is in
/// <see cref="UnreadableRanges"/> and <see cref="UnknownRanges"/>.</para>
/// </summary>
public sealed partial class Aff4Reader : IDisposable
{
    private const int MaxChunkSize = 1 << 24;
    /// <summary>A bevy is chunkSize × chunksInSegment; 64 MiB by default, 256 MiB for the largest known writers.</summary>
    private const long MaxBevyBytes = 512L << 20;

    private readonly ZipArchive _zip;
    private readonly FileStream _file;
    private readonly List<(string S, string P, string O, bool Literal)> _triples = [];
    private readonly Dictionary<string, ImageStreamInfo> _streams = new(StringComparer.Ordinal);
    private readonly List<int> _damaged = [];
    private readonly int _minor;
    private readonly string _tool;

    internal Aff4Reader(FileStream file, ZipArchive zip)
    {
        _file = file;
        _zip = zip;

        VolumeUrn = ReadText("container.description")?.Trim() ?? zip.Comment?.Trim() ?? "";
        var version = ReadText("version.txt") ?? "";
        var m = Regex.Match(version, @"minor\s*=\s*(\d+)");
        _minor = m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ? minor : 0;
        var tool = Regex.Match(version, @"^tool\s*=\s*(.*?)\s*$", RegexOptions.Multiline);
        _tool = tool.Success ? tool.Groups[1].Value : "";

        var turtle = ReadText("information.turtle") ?? throw new InvalidDataException("AFF4: no information.turtle in the container.");
        ParseTurtle(turtle);

        // Images: anything typed aff4:Image (or DiskImage) with a dataStream; fall back to a
        // bare Map or ImageStream so a container without the Image object still opens.
        Images = _triples.Where(t => t.P == Aff4Type && t.O is Aff4Image or Aff4DiskImage or Aff4ContiguousImage)
            .Select(t => t.S).Distinct().Where(s => Get(s, "dataStream") is not null).ToList();
        if (Images.Count == 0)
        {
            Images = _triples.Where(t => t.P == Aff4Type && t.O == Aff4Map).Select(t => t.S).Distinct().ToList();
        }
        if (Images.Count == 0)
        {
            Images = _triples.Where(t => t.P == Aff4Type && t.O == Aff4ImageStream).Select(t => t.S).Distinct().ToList();
        }
        if (Images.Count == 0)
        {
            throw new InvalidDataException("AFF4: the container describes no image, map or image stream.");
        }
        ImageUrn = Images[0];
        Ranges = ResolveRanges(ImageUrn, out var size);
        Size = size;
        IsIncomplete = _triples.Any(t => t.S == ImageUrn && t.P == Aff4Writer.IncompleteMarker);

        // Bytes nothing in the container describes. A short tail is a rounding difference; a
        // long one is a made-up size, and reading it out would produce zeros without end.
        var described = Ranges.Count == 0 ? 0 : Ranges[^1].MapOffset + Ranges[^1].Length;
        if (Size < 0 || Implausible(Size, described))
        {
            throw new InvalidDataException(
                $"AFF4: the image declares a size of {Size:N0} bytes, but the container describes only the first {described:N0}.");
        }

        foreach (var (_, p, o, lit) in _triples.Where(t => t.S == ImageUrn))
        {
            if (!lit) continue;
            var (value, type) = SplitLiteral(o);
            if (p == Aff4 + "hash")
            {
                if (type == Aff4 + "MD5") RecordedMd5 = value.ToLowerInvariant();
                else if (type == Aff4 + "SHA1") RecordedSha1 = value.ToLowerInvariant();
                else if (type == Aff4 + "SHA256") RecordedSha256 = value.ToLowerInvariant();
            }
            else if (p.StartsWith(Aff4, StringComparison.Ordinal))
            {
                Metadata[p[Aff4.Length..]] = value;
            }
        }
    }

    public static bool IsAff4(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> magic = stackalloc byte[4];
            if (fs.Read(magic) < 4 || magic[0] != 'P' || magic[1] != 'K' || magic[2] != 3 || magic[3] != 4)
            {
                return false;
            }
            fs.Position = 0;
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: true);
            return zip.GetEntry("container.description") is not null || zip.GetEntry("information.turtle") is not null;
        }
        catch { return false; }
    }

    public static Aff4Reader Open(string path)
    {
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        try
        {
            var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: true);
            return new Aff4Reader(fs, zip);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public string VolumeUrn { get; }
    public string ImageUrn { get; }
    public IReadOnlyList<string> Images { get; }
    public long Size { get; }
    public string? RecordedMd5 { get; }
    public string? RecordedSha1 { get; }
    public string? RecordedSha256 { get; }
    public Dictionary<string, string> Metadata { get; } = new(StringComparer.Ordinal);
    public IReadOnlyList<int> DamagedChunks => _damaged;

    /// <summary>
    /// True when the container was closed after a failed acquisition (<see cref="Aff4Writer.FinishIncomplete"/>):
    /// it holds the start of the source and no digest.
    /// </summary>
    public bool IsIncomplete { get; }

    /// <summary>Ranges of the image the acquisition could not read. The media holds a repeated marker text there, not evidence.</summary>
    public IReadOnlyList<UnreadableRange> UnreadableRanges => RangesOf(SymbolKind.Unreadable);

    /// <summary>Ranges of the image the acquisition did not look at. The media holds a repeated marker text there, not evidence.</summary>
    public IReadOnlyList<UnreadableRange> UnknownRanges => RangesOf(SymbolKind.Unknown);

    private List<UnreadableRange> RangesOf(SymbolKind kind) =>
        [.. Ranges.Where(r => r.Symbol?.Kind == kind).Select(r => new UnreadableRange(r.MapOffset, r.Length))];
    internal IReadOnlyList<MapRange> Ranges { get; }

    public Stream OpenStream() => new Aff4Stream(this, ownsReader: false);
    internal Stream OpenOwningStream() => new Aff4Stream(this, ownsReader: true);

    public void Dispose()
    {
        _zip.Dispose();
        _file.Dispose();
    }

    // ---- object graph -------------------------------------------------------------------------

    /// <summary>One run of the image: stored in <see cref="Target"/>, or generated by <see cref="Symbol"/>.</summary>
    internal sealed record MapRange(long MapOffset, long Length, long TargetOffset, ImageStreamInfo? Target, Symbolic? Symbol = null);

    internal enum SymbolKind { Fill, Unknown, Unreadable }

    /// <summary>
    /// A stream that is defined rather than stored: a pattern repeated for ever. The text
    /// patterns start over at every mebibyte, as in the reference implementation.
    /// </summary>
    internal sealed record Symbolic(SymbolKind Kind, byte[] Pattern)
    {
        private const int Tile = 1 << 20;

        public void Fill(long offset, Span<byte> dest)
        {
            if (Pattern.Length == 1)
            {
                dest.Fill(Pattern[0]);
                return;
            }
            for (int i = 0; i < dest.Length; i++)
            {
                dest[i] = Pattern[(int)((offset + i) % Tile) % Pattern.Length];
            }
        }
    }

    /// <summary>
    /// The symbolic stream an address names, or null when it is an ordinary object. Only the
    /// addresses the standard and its predecessors define count: an object of the container whose
    /// name merely ends the same way holds real data.
    /// </summary>
    private static Symbolic? SymbolFor(string urn)
    {
        var m = SymbolicRegex().Match(urn);
        if (!m.Success)
        {
            return null;
        }
        if (m.Groups["byte"].Success)
        {
            return new Symbolic(SymbolKind.Fill, [Convert.ToByte(m.Groups["byte"].Value, 16)]);
        }
        return m.Groups["name"].Value switch
        {
            "Zero" => new Symbolic(SymbolKind.Fill, [0]),
            "UnknownData" => new Symbolic(SymbolKind.Unknown, Encoding.ASCII.GetBytes("UNKNOWN")),
            _ => new Symbolic(SymbolKind.Unreadable, Encoding.ASCII.GetBytes("UNREADABLEDATA")),
        };
    }

    [GeneratedRegex(@"^(?:http://aff4\.org/Schema#|http://afflib\.org/2009/aff4#|http://afflib\.org/2009#|aff4:)(?:(?<name>Zero|UnknownData|UnreadableData)|SymbolicStream(?<byte>[0-9A-Fa-f]{2}))$|^(?:http://afflib\.org/2012/SymbolicStream#|http://afflib\.org/2009#)(?<byte>[0-9A-Fa-f]{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex SymbolicRegex();

    /// <summary>
    /// Whether a declared length is far beyond what is there to back it. Twice the size plus a
    /// gibibyte leaves room for any honest rounding and still stops a container of a few
    /// kilobytes from announcing exabytes.
    /// </summary>
    private static bool Implausible(long declared, long actual) => declared - (1L << 30) > actual && (declared - (1L << 30)) / 2 > actual;

    internal sealed class ImageStreamInfo
    {
        public required string Urn { get; init; }
        public required int ChunkSize { get; init; }
        public required int ChunksPerSegment { get; init; }
        public required string Compression { get; init; }
        public required long Size { get; init; }

        /// <summary>
        /// True for a zlib stream written by Cinder's first AFF4 writer, which compressed every
        /// chunk and never stored one raw. For such a stream a chunk exactly one chunk-size long
        /// is still compressed data, where every other writer means "stored".
        /// </summary>
        public bool AlwaysCompressed { get; init; }
        public int LoadedBevy = -1;
        public byte[]? BevyData;
        public long[]? BevyOffsets;
        public int[]? BevyLengths;
    }

    private List<MapRange> ResolveRanges(string imageUrn, out long size)
    {
        var target = Get(imageUrn, "dataStream") ?? imageUrn;
        var types = _triples.Where(t => t.S == target && t.P == Aff4Type).Select(t => t.O).ToHashSet(StringComparer.Ordinal);
        size = ParseLong(Get(imageUrn, "size")) ?? ParseLong(Get(target, "size")) ?? 0;

        if (types.Contains(Aff4Map))
        {
            var ranges = ReadMap(target);
            if (size == 0 && ranges.Count > 0)
            {
                size = ranges[^1].MapOffset + ranges[^1].Length;
            }
            return ranges;
        }

        var stream = StreamInfo(target) ?? throw new InvalidDataException(
            $"AFF4: {target} is neither a map nor an image stream whose data is in this container.");
        if (size == 0) size = stream.Size;
        return [new MapRange(0, stream.Size, 0, stream)];
    }

    private List<MapRange> ReadMap(string mapUrn)
    {
        var idxBytes = ReadMember(mapUrn, "idx");
        var idx = idxBytes is null ? "" : Encoding.UTF8.GetString(idxBytes);
        var targets = idx.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()).ToList();
        var raw = ReadMember(mapUrn, "map")
            ?? throw new InvalidDataException("AFF4: map has no range data.");
        if (raw.Length % 28 != 0)
        {
            throw new InvalidDataException("AFF4: map range table has an unexpected size.");
        }

        var ranges = new List<MapRange>(raw.Length / 28);
        for (int i = 0; i + 28 <= raw.Length; i += 28)
        {
            var mapOffset = BitConverter.ToInt64(raw, i);
            var length = BitConverter.ToInt64(raw, i + 8);
            var targetOffset = BitConverter.ToInt64(raw, i + 16);
            var targetId = BitConverter.ToUInt32(raw, i + 24);
            if (mapOffset < 0 || length < 0 || targetOffset < 0 || mapOffset > long.MaxValue - length || targetOffset > long.MaxValue - length)
            {
                throw new InvalidDataException("AFF4: map range with offsets outside the possible range.");
            }
            // A range whose data cannot be located (a target id the idx does not list, or a
            // stream whose bevies are not in this container: another volume of a split image,
            // or member names this reader does not recognise) must not be served as zeros:
            // the whole image would then read "successfully" as empty media.
            ImageStreamInfo? target = null;
            Symbolic? symbol = null;
            if (length > 0)
            {
                if (targetId >= targets.Count)
                {
                    throw new InvalidDataException(
                        $"AFF4: map range at offset {mapOffset:N0} refers to target #{targetId}, but the map lists {targets.Count} target(s).");
                }
                var t = targets[(int)targetId];
                symbol = SymbolFor(t);
                if (symbol is null)
                {
                    target = StreamInfo(t) ?? throw new InvalidDataException(
                        $"AFF4: map range at offset {mapOffset:N0} is stored in {t}, whose data is not in this container " +
                        "(looked for its first bevy under every member naming this reader knows). " +
                        "Refusing to present the range as zeros.");
                    if (Implausible(targetOffset + length, target.Size))
                    {
                        throw new InvalidDataException(
                            $"AFF4: map range at offset {mapOffset:N0} reaches to byte {targetOffset + length:N0} of {t}, which is {target.Size:N0} bytes long.");
                    }
                }
            }
            ranges.Add(new MapRange(mapOffset, length, targetOffset, target, symbol));
        }
        ranges.Sort((a, b) => a.MapOffset.CompareTo(b.MapOffset));
        return ranges;
    }

    private ImageStreamInfo? StreamInfo(string urn)
    {
        if (_streams.TryGetValue(urn, out var cached))
        {
            return cached;
        }
        var chunkSize = (int)(ParseLong(Get(urn, "chunkSize")) ?? 32 * 1024);
        var perSegment = (int)(ParseLong(Get(urn, "chunksInSegment")) ?? 2048);
        if (chunkSize is < 512 or > MaxChunkSize || perSegment is < 1 or > 1 << 20)
        {
            throw new InvalidDataException($"AFF4: {urn} declares implausible chunk geometry ({chunkSize} × {perSegment}).");
        }
        var compression = Get(urn, "compressionMethod") ?? Aff4Writer.StoredCompression;
        var declaredSize = ParseLong(Get(urn, "size"));
        if (FindMember(urn, "00000000") is null && declaredSize != 0)
        {
            // Referenced but not stored here (a foreign container). A stream that does not say
            // how long it is gets no benefit of the doubt: only one declared empty may be empty.
            return null;
        }
        var bevyBytes = (long)chunkSize * perSegment;
        var size = declaredSize ?? CountBevies(urn, long.MaxValue) * bevyBytes;
        if (size < 0)
        {
            throw new InvalidDataException($"AFF4: {urn} declares a negative size.");
        }
        // Reading a stream whose size is made up would zero-fill one missing chunk after
        // another for years. A container that merely lost its last bevies still opens.
        var declaredBevies = (size + bevyBytes - 1) / bevyBytes;
        if (declaredBevies > 16)
        {
            var present = CountBevies(urn, declaredBevies);
            if ((declaredBevies - 16) / 2 > present)
            {
                throw new InvalidDataException(
                    $"AFF4: {urn} declares {size:N0} bytes, which is {declaredBevies:N0} segments, but the container holds {present:N0}.");
            }
        }
        var legacyCinder = compression == Aff4Writer.ZlibCompression && _tool == "Cinder" &&
            !_triples.Any(t => t.S == urn && t.P == Aff4Writer.StoredChunkMarker);
        var info = new ImageStreamInfo
        {
            Urn = urn,
            ChunkSize = chunkSize,
            ChunksPerSegment = perSegment,
            Compression = compression,
            Size = size,
            AlwaysCompressed = legacyCinder,
        };
        _streams[urn] = info;
        return info;
    }

    /// <summary>Data segments of a stream that are in the container, counted up to the first missing one.</summary>
    private long CountBevies(string urn, long limit)
    {
        long n = 0;
        while (n < limit && n <= int.MaxValue && FindMember(urn, n.ToString("D8", CultureInfo.InvariantCulture)) is not null)
        {
            n++;
        }
        return n;
    }

    // ---- chunk access -------------------------------------------------------------------------

    /// <summary>Copies bytes [offset, offset+count) of an image stream into <paramref name="dest"/>; zero-fills past its end.</summary>
    internal int ReadStream(ImageStreamInfo s, long offset, Span<byte> dest)
    {
        var done = 0;
        while (done < dest.Length)
        {
            var pos = offset + done;
            if (pos >= s.Size)
            {
                // The map points past the end of the stream it names. There is nothing to
                // read, so the bytes are zeros; they are not data, though, and are reported.
                RecordDamage(pos / s.ChunkSize);
                dest[done..].Clear();
                return dest.Length;
            }
            var chunkIndex = pos / s.ChunkSize;
            var within = (int)(pos % s.ChunkSize);
            var chunk = ReadChunk(s, chunkIndex);
            var n = Math.Min(dest.Length - done, chunk.Length - within);
            if (n <= 0)
            {
                dest[done..].Clear();
                return dest.Length;
            }
            chunk.AsSpan(within, n).CopyTo(dest[done..]);
            done += n;
        }
        return done;
    }

    private byte[] ReadChunk(ImageStreamInfo s, long chunkIndex)
    {
        var bevy = chunkIndex / s.ChunksPerSegment;
        var inBevy = (int)(chunkIndex % s.ChunksPerSegment);
        if (bevy > int.MaxValue)
        {
            return Damaged(chunkIndex, s.ChunkSize);
        }
        if (s.LoadedBevy != bevy)
        {
            LoadBevy(s, (int)bevy);
        }
        var expected = (int)Math.Min(s.ChunkSize, s.Size - chunkIndex * s.ChunkSize);
        if (expected <= 0)
        {
            return [];
        }
        if (s.BevyData is null || s.BevyOffsets is null || inBevy >= s.BevyOffsets.Length)
        {
            return Damaged(chunkIndex, expected);
        }

        var start = s.BevyOffsets[inBevy];
        var length = s.BevyLengths is not null
            ? s.BevyLengths[inBevy]
            : (int)((inBevy + 1 < s.BevyOffsets.Length ? s.BevyOffsets[inBevy + 1] : s.BevyData.Length) - start);
        if (start < 0 || length < 0 || start > s.BevyData.Length || length > s.BevyData.Length - start)
        {
            return Damaged(chunkIndex, expected);
        }
        var raw = s.BevyData.AsSpan((int)start, length);

        // A chunk stored at exactly the chunk size is raw: writers keep a chunk uncompressed
        // when compressing it does not help, and this length is how every reader tells. It is
        // tested before any decoder runs, because raw media can itself be a valid zlib, LZ4 or
        // snappy stream - a compressed file that starts on a chunk boundary is enough - and
        // decoding it would silently replace evidence with its decompressed form.
        if (length == s.ChunkSize && !s.AlwaysCompressed && !IsStoredCompression(s.Compression))
        {
            return raw[..expected].ToArray();
        }

        try
        {
            var outBuf = new byte[expected];
            var produced = s.Compression switch
            {
                Aff4Writer.StoredCompression or "http://aff4.org/Schema#NullCompressor" or "https://aff4.org/Schema#NullCompressor" => Copy(raw, outBuf),
                Aff4Writer.ZlibCompression or "http://www.ietf.org/rfc/rfc1950.txt" => Inflate(raw, outBuf),
                "https://code.google.com/p/snappy/" or "http://code.google.com/p/snappy/" => SnappyDecoder.Decode(raw, outBuf),
                "https://code.google.com/p/lz4/" or "http://code.google.com/p/lz4/" => Lz4Decoder.Decode(raw, outBuf),
                _ => throw new NotSupportedException($"AFF4: compression method {s.Compression} is not supported."),
            };
            if (produced < expected)
            {
                // A stored chunk may legitimately be exactly the raw bytes even under a
                // compressing stream (libaff4 does this for incompressible data).
                if (raw.Length == expected)
                {
                    raw.CopyTo(outBuf);
                    return outBuf;
                }
                RecordDamage(chunkIndex);
                outBuf.AsSpan(produced).Clear();
            }
            return outBuf;
        }
        catch (NotSupportedException) { throw; }
        catch (Exception)
        {
            if (raw.Length == expected)
            {
                return raw.ToArray();
            }
            return Damaged(chunkIndex, expected);
        }
    }

    private static bool IsStoredCompression(string method) =>
        method is Aff4Writer.StoredCompression or "http://aff4.org/Schema#NullCompressor" or "https://aff4.org/Schema#NullCompressor";

    private static int Copy(ReadOnlySpan<byte> raw, byte[] outBuf)
    {
        var n = Math.Min(raw.Length, outBuf.Length);
        raw[..n].CopyTo(outBuf);
        return n;
    }

    private static int Inflate(ReadOnlySpan<byte> raw, byte[] outBuf)
    {
        using var ms = new MemoryStream(raw.ToArray());
        using var z = new ZLibStream(ms, CompressionMode.Decompress);
        var filled = 0;
        while (filled < outBuf.Length)
        {
            var n = z.Read(outBuf, filled, outBuf.Length - filled);
            if (n <= 0) break;
            filled += n;
        }
        return filled;
    }

    private void LoadBevy(ImageStreamInfo s, int bevy)
    {
        // Marked as loaded only once it is: if the container cannot be read right now, the next
        // attempt has to try again instead of finding an "empty" bevy and serving zeros.
        s.LoadedBevy = -1;
        s.BevyData = null;
        s.BevyOffsets = null;
        s.BevyLengths = null;

        var name = bevy.ToString("D8", CultureInfo.InvariantCulture);
        var data = ReadMember(s.Urn, name, MaxBevyBytes);
        var index = ReadMember(s.Urn, name + ".index");
        s.LoadedBevy = bevy;
        if (data is null || index is null)
        {
            return;
        }
        s.BevyData = data;

        // Standard layout is { uint64 offset; uint32 length; } per chunk; pre-standard
        // (Evimetry / early pyaff4) is a uint32 offset list. Twelve is a multiple of four, so
        // the length alone cannot tell them apart - decode as standard and keep it only if
        // every entry lies inside the bevy in order, which a uint32 list never does.
        if (index.Length % 12 == 0 && index.Length > 0 && TryStandardIndex(index, data.Length, out var offsets, out var lengths))
        {
            s.BevyOffsets = offsets;
            s.BevyLengths = lengths;
        }
        else
        {
            var n = index.Length / 4;
            s.BevyOffsets = new long[n];
            for (int i = 0; i < n; i++)
            {
                s.BevyOffsets[i] = BitConverter.ToUInt32(index, i * 4);
            }
        }
    }

    private static bool TryStandardIndex(byte[] index, long bevyLength, out long[] offsets, out int[] lengths)
    {
        var n = index.Length / 12;
        offsets = new long[n];
        lengths = new int[n];
        long previous = -1;
        for (int i = 0; i < n; i++)
        {
            var off = BitConverter.ToInt64(index, i * 12);
            var len = BitConverter.ToInt32(index, i * 12 + 8);
            if (off < previous || len < 0 || off > bevyLength || len > bevyLength - off)
            {
                return false;
            }
            offsets[i] = off;
            lengths[i] = len;
            previous = off;
        }
        return true;
    }

    private byte[] Damaged(long chunkIndex, int length)
    {
        RecordDamage(chunkIndex);
        return new byte[length];
    }

    private void RecordDamage(long chunkIndex)
    {
        var index = (int)Math.Min(int.MaxValue, chunkIndex);
        if (_damaged.Count < 100_000 && (_damaged.Count == 0 || _damaged[^1] != index))
        {
            _damaged.Add(index);
        }
    }

    // ---- members ---------------------------------------------------------------------------

    /// <summary>
    /// The ZIP member holding <paramref name="segment"/> of object <paramref name="urn"/>, under
    /// whichever naming the writer used: the whole URN percent-encoded (v1.0), the URN verbatim
    /// (pyaff4 0.3x), only the scheme separator encoded with path slashes kept, or a path
    /// relative to the volume URN for objects named beneath it. Null when none exists.
    /// </summary>
    private string? FindMember(string urn, string segment)
    {
        const string Scheme = "aff4://";
        Span<string?> candidates =
        [
            Aff4Writer.MemberName(urn, segment),
            urn + "/" + segment,
            urn.StartsWith(Scheme, StringComparison.Ordinal) ? "aff4%3A%2F%2F" + urn[Scheme.Length..] + "/" + segment : null,
            VolumeUrn.Length > 0 && urn.StartsWith(VolumeUrn + "/", StringComparison.Ordinal) ? urn[(VolumeUrn.Length + 1)..] + "/" + segment : null,
        ];
        foreach (var name in candidates)
        {
            if (name is not null && _zip.GetEntry(name) is not null)
            {
                return name;
            }
        }
        return null;
    }

    private byte[]? ReadMember(string urn, string segment, long limit = 64L * 1024 * 1024) =>
        FindMember(urn, segment) is { } name ? ReadBytes(name, limit) : null;

    private string? ReadText(string name)
    {
        var b = ReadBytes(name, 64 * 1024 * 1024);
        return b is null ? null : Encoding.UTF8.GetString(b);
    }

    private byte[]? ReadBytes(string name, long limit = 64L * 1024 * 1024)
    {
        var entry = _zip.GetEntry(name);
        if (entry is null)
        {
            return null;
        }
        if (entry.Length > limit)
        {
            throw new InvalidDataException($"AFF4: member {name} is {entry.Length:N0} bytes, above the {limit:N0}-byte ceiling.");
        }
        using var s = entry.Open();
        var buf = new byte[entry.Length];
        var filled = 0;
        while (filled < buf.Length)
        {
            var n = s.Read(buf, filled, buf.Length - filled);
            if (n <= 0) break;
            filled += n;
        }
        return filled == buf.Length ? buf : buf[..filled];
    }

    // ---- turtle ------------------------------------------------------------------------------

    private const string Aff4 = "http://aff4.org/Schema#";
    private const string Aff4Type = "http://www.w3.org/1999/02/22-rdf-syntax-ns#type";
    private const string Aff4Image = Aff4 + "Image";
    private const string Aff4DiskImage = Aff4 + "DiskImage";
    private const string Aff4ContiguousImage = Aff4 + "ContiguousImage";
    private const string Aff4Map = Aff4 + "Map";
    private const string Aff4ImageStream = Aff4 + "ImageStream";

    private string? Get(string subject, string aff4Predicate)
    {
        var p = Aff4 + aff4Predicate;
        foreach (var t in _triples)
        {
            if (t.S == subject && t.P == p)
            {
                return t.Literal ? SplitLiteral(t.O).Value : t.O;
            }
        }
        return null;
    }

    private static (string Value, string? Type) SplitLiteral(string o)
    {
        var i = o.IndexOf("^^", StringComparison.Ordinal);
        return i < 0 ? (o, null) : (o[..i], o[(i + 2)..]);
    }

    private static long? ParseLong(string? s) =>
        s is not null && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private void ParseTurtle(string text)
    {
        var prefixes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["rdf"] = "http://www.w3.org/1999/02/22-rdf-syntax-ns#",
            ["xsd"] = "http://www.w3.org/2001/XMLSchema#",
            ["aff4"] = Aff4,
        };
        var tokens = Tokenize(text);
        var i = 0;
        while (i < tokens.Count)
        {
            var t = tokens[i];
            if (t.Kind == Tok.Word && (t.Text == "@prefix" || t.Text.Equals("PREFIX", StringComparison.OrdinalIgnoreCase)))
            {
                if (i + 2 < tokens.Count)
                {
                    var name = tokens[i + 1].Text.TrimEnd(':');
                    prefixes[name] = tokens[i + 2].Text;
                }
                i += 3;
                if (i < tokens.Count && tokens[i].Kind == Tok.Dot) i++;
                continue;
            }
            if (t.Kind == Tok.Word && t.Text == "@base")
            {
                i += 2;
                if (i < tokens.Count && tokens[i].Kind == Tok.Dot) i++;
                continue;
            }

            // subject predicateObjectList .
            var subject = Expand(t, prefixes);
            i++;
            string? predicate = null;
            while (i < tokens.Count && tokens[i].Kind != Tok.Dot)
            {
                var tk = tokens[i];
                if (tk.Kind == Tok.Semi) { predicate = null; i++; continue; }
                if (tk.Kind == Tok.Comma) { i++; continue; }
                if (predicate is null)
                {
                    predicate = tk.Kind == Tok.Word && tk.Text == "a" ? Aff4Type : Expand(tk, prefixes);
                    i++;
                    continue;
                }
                if (tk.Kind == Tok.Literal)
                {
                    var value = tk.Text;
                    var type = tk.Datatype is null ? null : Expand(new Token(tk.Datatype.StartsWith('<') ? Tok.Iri : Tok.Word, tk.Datatype.Trim('<', '>')), prefixes);
                    _triples.Add((subject, predicate, type is null ? value : value + "^^" + type, true));
                }
                else if (tk.Kind == Tok.Number)
                {
                    _triples.Add((subject, predicate, tk.Text, true));
                }
                else
                {
                    _triples.Add((subject, predicate, Expand(tk, prefixes), false));
                }
                i++;
            }
            i++;   // the dot
        }
    }

    private static string Expand(Token t, Dictionary<string, string> prefixes)
    {
        if (t.Kind == Tok.Iri)
        {
            return t.Text;
        }
        var colon = t.Text.IndexOf(':');
        if (colon > 0 && prefixes.TryGetValue(t.Text[..colon], out var ns))
        {
            return ns + t.Text[(colon + 1)..];
        }
        return t.Text;
    }

    private enum Tok { Iri, Word, Literal, Number, Dot, Semi, Comma }

    private sealed record Token(Tok Kind, string Text, string? Datatype = null);

    private static List<Token> Tokenize(string s)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '#') { while (i < s.Length && s[i] != '\n') i++; continue; }
            if (c == '<')
            {
                var end = s.IndexOf('>', i + 1);
                if (end < 0) break;
                tokens.Add(new Token(Tok.Iri, s[(i + 1)..end]));
                i = end + 1;
                continue;
            }
            if (c == '"')
            {
                var sb = new StringBuilder();
                var j = i + 1;
                var triple = j + 1 < s.Length && s[j] == '"' && s[j + 1] == '"';
                if (triple) j += 2;
                while (j < s.Length)
                {
                    if (s[j] == '\\' && j + 1 < s.Length)
                    {
                        sb.Append(s[j + 1] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', var x => x });
                        j += 2;
                        continue;
                    }
                    if (s[j] == '"' && (!triple || (j + 2 < s.Length && s[j + 1] == '"' && s[j + 2] == '"')))
                    {
                        j += triple ? 3 : 1;
                        break;
                    }
                    sb.Append(s[j]);
                    j++;
                }
                string? datatype = null;
                if (j + 1 < s.Length && s[j] == '^' && s[j + 1] == '^')
                {
                    j += 2;
                    var start = j;
                    if (j < s.Length && s[j] == '<')
                    {
                        var end = s.IndexOf('>', j);
                        if (end < 0)
                        {
                            throw new InvalidDataException("AFF4: information.turtle has an unterminated datatype IRI.");
                        }
                        datatype = s[j..(end + 1)];
                        j = end + 1;
                    }
                    else
                    {
                        while (j < s.Length && !char.IsWhiteSpace(s[j]) && s[j] != ';' && s[j] != ',' && !(s[j] == '.' && (j + 1 >= s.Length || char.IsWhiteSpace(s[j + 1])))) j++;
                        datatype = s[start..j];
                    }
                }
                else if (j < s.Length && s[j] == '@')
                {
                    while (j < s.Length && !char.IsWhiteSpace(s[j]) && s[j] != ';' && s[j] != ',') j++;
                }
                tokens.Add(new Token(Tok.Literal, sb.ToString(), datatype));
                i = j;
                continue;
            }
            if (c == ';') { tokens.Add(new Token(Tok.Semi, ";")); i++; continue; }
            if (c == ',') { tokens.Add(new Token(Tok.Comma, ",")); i++; continue; }
            if (c == '.' && (i + 1 >= s.Length || char.IsWhiteSpace(s[i + 1])))
            {
                tokens.Add(new Token(Tok.Dot, "."));
                i++;
                continue;
            }
            var st = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != ';' && s[i] != ',' && !(s[i] == '.' && (i + 1 >= s.Length || char.IsWhiteSpace(s[i + 1])))) i++;
            var word = s[st..i];
            if (word.Length > 0 && (char.IsDigit(word[0]) || (word[0] == '-' && word.Length > 1)))
            {
                tokens.Add(new Token(Tok.Number, word));
            }
            else
            {
                tokens.Add(new Token(Tok.Word, word));
            }
        }
        return tokens;
    }

    // ---- stream -----------------------------------------------------------------------------

    private sealed class Aff4Stream(Aff4Reader reader, bool ownsReader) : Stream, IEvidenceDamageSource, IUnreadableRangeSource
    {
        private long _pos;

        public IReadOnlyList<int> DamagedChunks => reader.DamagedChunks;
        public IReadOnlyList<UnreadableRange> UnreadableRanges => reader.UnreadableRanges;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => reader.Size;
        public override long Position { get => _pos; set => _pos = value; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_pos >= reader.Size)
            {
                return 0;
            }
            var n = (int)Math.Min(buffer.Length, reader.Size - _pos);
            var dest = buffer[..n];
            var done = 0;
            while (done < n)
            {
                var pos = _pos + done;
                var r = FindRange(pos);
                if (r is null)
                {
                    // Gap in the map: zeros up to the next range.
                    var gap = (int)Math.Min(n - done, NextRangeStart(pos) - pos);
                    dest.Slice(done, gap).Clear();
                    done += gap;
                    continue;
                }
                var within = pos - r.MapOffset;
                var take = (int)Math.Min(n - done, r.Length - within);
                if (r.Symbol is not null)
                {
                    r.Symbol.Fill(r.TargetOffset + within, dest.Slice(done, take));
                }
                else if (r.Target is null)
                {
                    dest.Slice(done, take).Clear();
                }
                else
                {
                    reader.ReadStream(r.Target, r.TargetOffset + within, dest.Slice(done, take));
                }
                done += take;
            }
            _pos += done;
            return done;
        }

        private MapRange? FindRange(long pos)
        {
            var ranges = reader.Ranges;
            int lo = 0, hi = ranges.Count - 1;
            while (lo <= hi)
            {
                var mid = (lo + hi) / 2;
                var r = ranges[mid];
                if (pos < r.MapOffset) hi = mid - 1;
                else if (pos >= r.MapOffset + r.Length) lo = mid + 1;
                else return r;
            }
            return null;
        }

        /// <summary>Where the first range after <paramref name="pos"/> starts, or the end of the image.</summary>
        private long NextRangeStart(long pos)
        {
            var ranges = reader.Ranges;
            int lo = 0, hi = ranges.Count;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (ranges[mid].MapOffset > pos) hi = mid;
                else lo = mid + 1;
            }
            return lo < ranges.Count ? Math.Min(reader.Size, ranges[lo].MapOffset) : reader.Size;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            _pos = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _pos + offset,
                _ => reader.Size + offset,
            };
            return _pos;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && ownsReader)
            {
                reader.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>Snappy raw-block decoder (the format pyaff4 / libaff4 / Evimetry use per chunk).</summary>
internal static class SnappyDecoder
{
    public static int Decode(ReadOnlySpan<byte> src, byte[] dst)
    {
        var i = 0;
        // Preamble: varint uncompressed length.
        long declared = 0;
        var shift = 0;
        while (i < src.Length)
        {
            var b = src[i++];
            declared |= (long)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
            if (shift > 35) throw new InvalidDataException("snappy: bad length varint");
        }
        var o = 0;
        var limit = (int)Math.Min(dst.Length, declared);
        while (i < src.Length && o < limit)
        {
            var tag = src[i++];
            switch (tag & 3)
            {
                case 0:
                    {
                        var len = tag >> 2;
                        if (len >= 60)
                        {
                            var extra = len - 59;
                            if (i + extra > src.Length) throw new InvalidDataException("snappy: truncated literal length");
                            len = 0;
                            for (int k = 0; k < extra; k++) len |= src[i + k] << (8 * k);
                            i += extra;
                        }
                        len += 1;
                        if (i + len > src.Length || o + len > dst.Length) throw new InvalidDataException("snappy: literal overruns");
                        src.Slice(i, len).CopyTo(dst.AsSpan(o));
                        i += len;
                        o += len;
                        break;
                    }
                case 1:
                    {
                        var len = 4 + ((tag >> 2) & 7);
                        if (i >= src.Length) throw new InvalidDataException("snappy: truncated copy");
                        var offset = ((tag >> 5) << 8) | src[i++];
                        o = CopyBack(dst, o, offset, len);
                        break;
                    }
                case 2:
                    {
                        var len = 1 + (tag >> 2);
                        if (i + 2 > src.Length) throw new InvalidDataException("snappy: truncated copy");
                        var offset = src[i] | (src[i + 1] << 8);
                        i += 2;
                        o = CopyBack(dst, o, offset, len);
                        break;
                    }
                default:
                    {
                        var len = 1 + (tag >> 2);
                        if (i + 4 > src.Length) throw new InvalidDataException("snappy: truncated copy");
                        var offset = (int)BitConverter.ToUInt32(src.Slice(i, 4));
                        i += 4;
                        o = CopyBack(dst, o, offset, len);
                        break;
                    }
            }
        }
        return o;
    }

    private static int CopyBack(byte[] dst, int o, int offset, int len)
    {
        if (offset <= 0 || offset > o || o + len > dst.Length) throw new InvalidDataException("snappy: bad copy");
        for (int k = 0; k < len; k++)
        {
            dst[o + k] = dst[o - offset + k];
        }
        return o + len;
    }
}

/// <summary>LZ4 raw-block decoder (no frame header), as libaff4 stores chunks.</summary>
internal static class Lz4Decoder
{
    public static int Decode(ReadOnlySpan<byte> src, byte[] dst)
    {
        var i = 0;
        var o = 0;
        while (i < src.Length)
        {
            var token = src[i++];
            var literal = token >> 4;
            if (literal == 15)
            {
                byte b;
                do
                {
                    if (i >= src.Length) throw new InvalidDataException("lz4: truncated literal length");
                    b = src[i++];
                    literal += b;
                } while (b == 255);
            }
            if (i + literal > src.Length || o + literal > dst.Length) throw new InvalidDataException("lz4: literal overruns");
            src.Slice(i, literal).CopyTo(dst.AsSpan(o));
            i += literal;
            o += literal;
            if (i >= src.Length)
            {
                break;   // last sequence has no match
            }
            if (i + 2 > src.Length) throw new InvalidDataException("lz4: truncated offset");
            var offset = src[i] | (src[i + 1] << 8);
            i += 2;
            var match = (token & 0xF) + 4;
            if ((token & 0xF) == 15)
            {
                byte b;
                do
                {
                    if (i >= src.Length) throw new InvalidDataException("lz4: truncated match length");
                    b = src[i++];
                    match += b;
                } while (b == 255);
            }
            if (offset <= 0 || offset > o || o + match > dst.Length) throw new InvalidDataException("lz4: bad match");
            for (int k = 0; k < match; k++)
            {
                dst[o + k] = dst[o - offset + k];
            }
            o += match;
        }
        return o;
    }
}
