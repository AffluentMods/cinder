using System.Buffers.Binary;

namespace Cinder.Carving;

/// <summary>
/// Built-in carving rules for the forensically common formats.
///
/// <para>A header pattern alone is weak evidence - "MZ" and "BM" each occur about once in
/// every 64 KiB of compressed data - and a fixed maximum length is no length at all. So every
/// rule here that can do better does: it checks the structure behind the pattern before
/// anything is read (<see cref="CarveSignature.Probe"/> returning
/// <see cref="CarveProbeResult.NotThisFormat"/> drops the hit), and it takes the object's size
/// from the format's own header or by walking its structure. Rules for formats with neither a
/// size nor a trailer are carved up to the next header of the same type or the carver's
/// unsized limit, whichever comes first.</para>
///
/// <para>No two rules share a header. ZIP-based documents (DOCX, XLSX, JAR …) carve as ZIP and
/// every compound file (DOC, XLS, MSG, MSI) as one OLE rule; the container is what the bytes
/// can prove, and carving each one twice only doubled the output.</para>
/// </summary>
public static class CarveSignatures
{
    private const long No = CarveProbeResult.NotThisFormat;
    private const long Unknown = CarveProbeResult.UnknownLength;
    private const long Damaged = CarveProbeResult.Damaged;

    private const long MiB = 1024 * 1024;
    private const long GiB = 1024 * MiB;

    public static IReadOnlyList<CarveSignature> Defaults { get; } =
    [
        // ---- images -------------------------------------------------------------------------
        new("JPEG", "jpg", [0xFF, 0xD8, 0xFF], [0xFF, 0xD9], 30 * MiB) { Probe = ProbeJpeg },
        new("PNG", "png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], null, 80 * MiB) { Probe = ProbePng },
        new("GIF", "gif", "GIF8"u8.ToArray(), null, 10 * MiB) { Probe = ProbeGif },
        new("BMP", "bmp", "BM"u8.ToArray(), null, 50 * MiB) { Probe = ProbeBmp },
        new("TIFF", "tiff", [0x49, 0x49, 0x2A, 0x00], null, 100 * MiB) { Probe = ProbeTiff },
        new("TIFF (big-endian)", "tiff", [0x4D, 0x4D, 0x00, 0x2A], null, 100 * MiB) { Probe = ProbeTiff },
        new("WebP", "webp", "WEBPVP8"u8.ToArray(), null, 50 * MiB) { HeaderOffset = 8, Probe = ProbeRiff },
        new("HEIC", "heic", "ftypheic"u8.ToArray(), null, 100 * MiB) { HeaderOffset = 4, Probe = ProbeIsoBmff },

        // ---- documents ----------------------------------------------------------------------
        new("PDF", "pdf", "%PDF-"u8.ToArray(), null, 100 * MiB) { Probe = ProbePdf },
        new("RTF", "rtf", "{\\rtf"u8.ToArray(), null, 50 * MiB) { Probe = ProbeRtf },
        new("OLE Compound (DOC/XLS/PPT/MSG/MSI)", "doc", [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1], null, 100 * MiB) { Probe = ProbeOle },

        // ---- archives -----------------------------------------------------------------------
        new("ZIP (incl. DOCX/XLSX/JAR/APK)", "zip", [0x50, 0x4B, 0x03, 0x04], null, 4 * GiB) { Probe = ProbeZip },
        new("RAR", "rar", [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07], null, GiB) { Probe = ProbeRar },
        new("7Z", "7z", [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C], null, GiB) { Probe = Probe7z },

        // ---- audio / video ------------------------------------------------------------------
        new("MP3", "mp3", "ID3"u8.ToArray(), null, 50 * MiB) { Probe = ProbeId3, Group = "mp3" },
        new("MP3 (no tag)", "mp3", [0xFF, 0xFB], null, 50 * MiB) { Probe = ProbeMp3Frames, Group = "mp3" },
        new("MP3 (no tag, checksummed)", "mp3", [0xFF, 0xFA], null, 50 * MiB) { Probe = ProbeMp3Frames, Group = "mp3" },
        new("MP3 (no tag, low sample rate)", "mp3", [0xFF, 0xF3], null, 50 * MiB) { Probe = ProbeMp3Frames, Group = "mp3" },
        new("MP4", "mp4", "ftyp"u8.ToArray(), null, 4 * GiB) { HeaderOffset = 4, Probe = ProbeMp4 },
        new("WAV", "wav", "WAVE"u8.ToArray(), null, 500 * MiB) { HeaderOffset = 8, Probe = ProbeRiff },
        new("AVI", "avi", "AVI LIST"u8.ToArray(), null, 16 * GiB) { HeaderOffset = 8, Probe = ProbeAvi },
        new("Matroska/WebM", "mkv", [0x1A, 0x45, 0xDF, 0xA3], null, 10 * GiB) { Probe = ProbeMatroska },

        // ---- executables --------------------------------------------------------------------
        new("EXE/DLL (PE)", "exe", "MZ"u8.ToArray(), null, 200 * MiB) { Probe = ProbePe },
        new("ELF", "elf", [0x7F, 0x45, 0x4C, 0x46], null, 200 * MiB) { Probe = ProbeElf },

        // ---- databases and Windows artifacts ------------------------------------------------
        new("SQLite", "sqlite", "SQLite format 3\0"u8.ToArray(), null, 10 * GiB) { Probe = ProbeSqlite },
        new("PST", "pst", "!BDN"u8.ToArray(), null, 50 * GiB) { Probe = ProbePst },
        new("Registry hive", "hive", "regf"u8.ToArray(), null, 500 * MiB) { Probe = ProbeRegf },
        new("LNK", "lnk",
            [0x4C, 0x00, 0x00, 0x00, 0x01, 0x14, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46],
            null, 64 * 1024),
        new("EVTX", "evtx", "ElfFile\0"u8.ToArray(), null, 500 * MiB) { Probe = ProbeEvtx },

        // ---- network captures ---------------------------------------------------------------
        new("PCAP", "pcap", [0xD4, 0xC3, 0xB2, 0xA1], null, 4 * GiB) { Probe = ProbePcap },
        new("PCAP (big-endian)", "pcap", [0xA1, 0xB2, 0xC3, 0xD4], null, 4 * GiB) { Probe = ProbePcap },
        new("PCAP (nanosecond)", "pcap", [0x4D, 0x3C, 0xB2, 0xA1], null, 4 * GiB) { Probe = ProbePcap },
        new("PCAP (nanosecond, big-endian)", "pcap", [0xA1, 0xB2, 0x3C, 0x4D], null, 4 * GiB) { Probe = ProbePcap },
        new("PCAPNG", "pcapng", [0x0A, 0x0D, 0x0D, 0x0A], null, 4 * GiB) { Probe = ProbePcapNg },
    ];

    // ---- little helpers ------------------------------------------------------------------------

    private static ushort U16(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt16LittleEndian(s[o..]);
    private static uint U32(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32LittleEndian(s[o..]);
    private static ulong U64(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64LittleEndian(s[o..]);
    private static ushort U16Be(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt16BigEndian(s[o..]);
    private static uint U32Be(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32BigEndian(s[o..]);
    private static ulong U64Be(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64BigEndian(s[o..]);

    /// <summary>A length field as a probe result: positive and representable, or "not this format".</summary>
    private static long AsLength(ulong value) => value is > 0 and <= long.MaxValue / 2 ? (long)value : No;

    private static bool IsFourCc(ReadOnlySpan<byte> t)
    {
        foreach (var b in t)
        {
            if (b is not ((>= 0x20 and <= 0x7E) or 0xA9))
            {
                return false;
            }
        }
        return true;
    }

    // ---- images ----------------------------------------------------------------------------------

    /// <summary>
    /// Walks the marker segments to the scan data and the scan data to the end-of-image
    /// marker. Searching for the first FF D9 instead stops at the end of the embedded EXIF
    /// thumbnail, which is itself a complete JPEG inside an APP1 segment.
    /// </summary>
    internal static long ProbeJpeg(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 4 || h[3] < 0xC0 || h[3] == 0xFF || h[3] is 0xD8 or 0xD9 || h[3] is >= 0xD0 and <= 0xD7)
        {
            return No;
        }

        var limit = src.Limit;
        Span<byte> b = stackalloc byte[2];
        byte[]? scratch = null;
        long pos = 2;
        long scan = -1;                     // where the first picture data starts
        for (int segments = 0; segments < 8192; segments++)
        {
            if (pos + 2 > limit || !src.TryRead(pos, b))
            {
                return DamagedJpeg(src, scan, pos);
            }
            if (b[0] != 0xFF)
            {
                return DamagedJpeg(src, scan, pos);
            }
            var marker = b[1];
            if (marker == 0xFF)
            {
                pos++;                      // fill byte before a marker
                continue;
            }
            if (marker == 0xD9)
            {
                return pos + 2;             // end of image
            }
            if (marker == 0x01 || marker is >= 0xD0 and <= 0xD7)
            {
                pos += 2;                   // stand-alone markers carry no length
                continue;
            }
            // 02..BF are not markers. A start-of-image is another file. Once picture data has
            // begun only tables, comments and further scans may follow; anything else is the
            // content of whatever overwrote the rest of this one.
            if (marker < 0xC0 || marker == 0xD8
                || (scan >= 0 && marker is not (0xC4 or 0xCC or (>= 0xDA and <= 0xDD) or (>= 0xE0 and <= 0xEF) or 0xFE)))
            {
                return DamagedJpeg(src, scan, pos);
            }
            if (pos + 4 > limit || !src.TryRead(pos + 2, b))
            {
                return DamagedJpeg(src, scan, pos);
            }
            var length = (b[0] << 8) | b[1];
            if (length < 2)
            {
                return DamagedJpeg(src, scan, pos);
            }
            pos += 2 + length;

            if (marker == 0xDA)
            {
                // Entropy-coded data: FF is always followed by 00 (stuffing) or a restart
                // marker, so the next FF xx that is neither is the next real marker.
                scratch ??= new byte[32 * 1024];
                scan = scan < 0 ? pos : scan;
                pos = NextJpegMarker(src, pos, limit, scratch);
                if (pos < 0)
                {
                    return DamagedJpeg(src, scan, limit);
                }
            }
        }
        return DamagedJpeg(src, scan, pos);
    }

    /// <summary>
    /// A JPEG whose picture data has begun can be shown down to where it breaks off, so that
    /// much is offered as a partial file. Data that runs into a wiped area ends where it starts.
    /// </summary>
    private static long DamagedJpeg(CarveSource src, long scan, long end)
    {
        const int smallest = 256;
        if (scan < 0 || end - scan < smallest)
        {
            return Damaged;
        }
        end = FirstZeroRun(src, scan, Math.Min(end, src.Limit));
        if (end - scan >= smallest)
        {
            src.SoundBytes = end;
        }
        return Damaged;
    }

    /// <summary>Where the first 4 KiB run of zeros in [from, to) starts, or <paramref name="to"/>.</summary>
    private static long FirstZeroRun(CarveSource src, long from, long to)
    {
        const int run = 4096;
        var block = new byte[32 * 1024];
        var pos = from;
        long zerosFrom = -1;
        while (pos < to)
        {
            var got = src.Read(pos, block.AsSpan(0, (int)Math.Min(block.Length, to - pos)));
            if (got <= 0)
            {
                return zerosFrom >= 0 ? zerosFrom : pos;
            }
            for (var i = 0; i < got; i++)
            {
                if (block[i] != 0)
                {
                    zerosFrom = -1;
                }
                else
                {
                    zerosFrom = zerosFrom < 0 ? pos + i : zerosFrom;
                    if (pos + i - zerosFrom + 1 >= run)
                    {
                        return zerosFrom;
                    }
                }
            }
            pos += got;
        }
        return to;
    }

    /// <summary>
    /// Walks the chunks from IHDR to IEND. Searching for the IEND bytes instead runs, when the
    /// end of this picture has been overwritten, to the end of the next one, and takes that
    /// picture with it. Every chunk carries a CRC: a mismatch in an otherwise whole chain means
    /// the length is right but the content is not, which the examiner is told.
    /// </summary>
    internal static long ProbePng(CarveSource src)
    {
        Span<byte> b = stackalloc byte[8];
        var limit = src.Limit;
        var block = new byte[32 * 1024];
        long pos = 8;
        long good = 0;                      // end of the last chunk whose CRC matched
        var hasPicture = false;
        var badChunks = 0;
        for (var chunks = 0; chunks < 1_000_000; chunks++)
        {
            if (pos + 12 > limit || !src.TryRead(pos, b))
            {
                break;
            }
            var length = U32Be(b, 0);
            var type = b.Slice(4, 4);
            var isHeader = type.SequenceEqual("IHDR"u8);
            if ((chunks == 0) != isHeader || (isHeader && length != 13) || !IsAsciiLetters(type) || pos + 12L + length > limit)
            {
                break;
            }

            var crc = new System.IO.Hashing.Crc32();
            crc.Append(type);
            var at = pos + 8;
            var end = at + length;
            while (at < end)
            {
                var got = src.Read(at, block.AsSpan(0, (int)Math.Min(block.Length, end - at)));
                if (got <= 0)
                {
                    break;
                }
                crc.Append(block.AsSpan(0, got));
                at += got;
            }
            if (at < end || !src.TryReadUInt32BigEndian(end, out var stored))
            {
                break;
            }
            pos = end + 4;
            if (stored == crc.GetCurrentHashAsUInt32())
            {
                good = pos;
            }
            else
            {
                badChunks++;
            }
            if (type.SequenceEqual("IEND"u8))
            {
                if (badChunks > 0)
                {
                    src.Remark = $"complete, but {badChunks} part{(badChunks == 1 ? "" : "s")} of it failed the checksum: some of the picture may be wrong";
                }
                return pos;
            }
            hasPicture |= type.SequenceEqual("IDAT"u8);
        }

        if (hasPicture)
        {
            src.SoundBytes = pos;
            src.SettledBytes = good;        // a chunk that fails its CRC may span the next file
        }
        return Damaged;
    }

    private static bool IsAsciiLetters(ReadOnlySpan<byte> s)
    {
        foreach (var b in s)
        {
            if (!char.IsAsciiLetter((char)b))
            {
                return false;
            }
        }
        return true;
    }

    private static long NextJpegMarker(CarveSource src, long pos, long limit, byte[] scratch)
    {
        while (pos < limit)
        {
            var want = (int)Math.Min(scratch.Length, limit - pos);
            var got = src.Read(pos, scratch.AsSpan(0, want));
            if (got <= 0)
            {
                return -1;
            }
            var block = scratch.AsSpan(0, got);
            var i = 0;
            var trailingFf = false;
            while (i < got)
            {
                var rel = block[i..].IndexOf((byte)0xFF);
                if (rel < 0)
                {
                    i = got;
                    break;
                }
                i += rel;
                if (i + 1 >= got)
                {
                    trailingFf = true;      // need the next block to see what follows
                    break;
                }
                var next = block[i + 1];
                if (next == 0x00 || next is >= 0xD0 and <= 0xD7)
                {
                    i += 2;
                    continue;
                }
                if (next == 0xFF)
                {
                    i++;
                    continue;
                }
                return pos + i;
            }

            if (trailingFf)
            {
                if (i == 0)
                {
                    return -1;              // a lone FF is all that is left
                }
                pos += i;
            }
            else
            {
                pos += got;
            }
        }
        return -1;
    }

    /// <summary>
    /// Walks the GIF block structure to the trailer byte. The bytes <c>00 3B</c> - a block
    /// terminator followed by the trailer - are what a GIF ends with, but the same two bytes
    /// turn up inside compressed image data about once in every 64 KiB, so cutting at their
    /// first occurrence truncates most images of any size. Image data is a chain of length-
    /// prefixed sub-blocks; following the lengths steps over it without looking inside.
    /// </summary>
    internal static long ProbeGif(CarveSource src)
    {
        var h = src.Head;
        // "GIF87a" or "GIF89a", then the 7-byte logical screen descriptor.
        if (h.Length < 13 || !(h[4] == 0x37 || h[4] == 0x39) || h[5] != 0x61)
        {
            return No;
        }

        long pos = 13;
        if ((h[10] & 0x80) != 0)
        {
            pos += 3L << ((h[10] & 7) + 1);         // global colour table
        }

        var limit = src.Limit;
        Span<byte> b = stackalloc byte[10];
        var images = 0;
        for (int blocks = 0; blocks < 1_000_000; blocks++)
        {
            if (pos >= limit || !src.TryRead(pos, b[..1]))
            {
                return Damaged;
            }
            switch (b[0])
            {
                case 0x3B:                          // trailer
                    return images > 0 ? pos + 1 : Damaged;

                case 0x21:                          // extension: introducer, label, sub-blocks
                    pos += 2;
                    break;

                case 0x2C:                          // image: 10-byte descriptor, optional local colour table, LZW code size, sub-blocks
                    if (!src.TryRead(pos, b))
                    {
                        return Damaged;
                    }
                    pos += 10;
                    if ((b[9] & 0x80) != 0)
                    {
                        pos += 3L << ((b[9] & 7) + 1);
                    }
                    pos += 1;
                    images++;
                    break;

                default:
                    return Damaged;                 // not a block: the stream is cut off or overwritten
            }

            // Sub-blocks: a length byte, that many bytes, repeated until a zero length.
            while (true)
            {
                if (pos >= limit || !src.TryRead(pos, b[..1]))
                {
                    return Damaged;
                }
                pos += 1 + b[0];
                if (b[0] == 0)
                {
                    break;
                }
            }
        }
        return Damaged;
    }

    private static long ProbeBmp(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 30)
        {
            return No;
        }
        var size = U32(h, 2);
        if (U16(h, 6) != 0 || U16(h, 8) != 0)
        {
            return No;                      // reserved fields
        }
        var pixelOffset = U32(h, 10);
        var dib = U32(h, 14);
        if (dib is not (12 or 40 or 52 or 56 or 64 or 108 or 124))
        {
            return No;
        }
        if (pixelOffset < 14 + dib || pixelOffset > size)
        {
            return No;
        }
        if (dib >= 40)
        {
            var width = BinaryPrimitives.ReadInt32LittleEndian(h[18..]);
            var height = BinaryPrimitives.ReadInt32LittleEndian(h[22..]);
            if (width is <= 0 or > 65535 || height == 0 || height is < -65535 or > 65535)
            {
                return No;
            }
            if (U16(h, 26) != 1 || U16(h, 28) is not (1 or 4 or 8 or 16 or 24 or 32))
            {
                return No;                  // planes, bits per pixel
            }
        }
        return size;
    }

    private static long ProbeTiff(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 8)
        {
            return No;
        }
        var big = h[0] == (byte)'M';        // "MM": big-endian, "II": little-endian
        var ifd = big ? U32Be(h, 4) : U32(h, 4);
        if (ifd < 8 || (ifd & 1) != 0)
        {
            return No;                      // IFDs start on a word boundary, after the header
        }
        Span<byte> b = stackalloc byte[2];
        if (!src.TryRead(ifd, b) || (big ? U16Be(b, 0) : U16(b, 0)) is 0 or > 4096)
        {
            return No;
        }
        return Unknown;                     // TIFF has no overall length field
    }

    /// <summary>
    /// AVI. The size field is 32 bits and many writers stop a RIFF chunk at 1 GiB, so a longer
    /// recording continues in further <c>RIFF size AVIX</c> chunks right after the first
    /// (OpenDML). They are part of the same file.
    /// </summary>
    internal static long ProbeAvi(CarveSource src)
    {
        var end = ProbeRiff(src);
        Span<byte> b = stackalloc byte[12];
        while (end > 0 && end + 12 <= src.Limit && src.TryRead(end, b)
            && b[..4].SequenceEqual("RIFF"u8) && b[8..].SequenceEqual("AVIX"u8) && U32(b, 4) >= 4)
        {
            var size = U32(b, 4);
            end += 8L + size + (size & 1);
        }
        return end;
    }

    /// <summary>RIFF: <c>"RIFF" size32 form</c>; the size counts everything after itself.</summary>
    private static long ProbeRiff(CarveSource src)
    {
        var h = src.Head;
        // The first chunk need not be the one everybody expects: a broadcast WAV opens with
        // "bext" or "JUNK" and only then "fmt ".
        if (h.Length < 16 || !h[..4].SequenceEqual("RIFF"u8) || !IsFourCc(h.Slice(12, 4)))
        {
            return No;
        }
        var size = U32(h, 4);
        if (size < 4)
        {
            return No;
        }
        return 8L + size + (size & 1);      // chunks are padded to an even length
    }

    // ---- ISO base media (MP4, MOV, HEIC) ------------------------------------------------------

    private static long ProbeMp4(CarveSource src)
    {
        var h = src.Head;
        // HEIC has its own rule; without this both would carve the same object.
        return h.Length >= 12 && h.Slice(8, 4).SequenceEqual("heic"u8) ? No : ProbeIsoBmff(src);
    }

    /// <summary>Sums the top-level boxes. Every box starts with its own size, so the file's length is their total.</summary>
    internal static long ProbeIsoBmff(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 16)
        {
            return No;
        }
        var first = U32Be(h, 0);
        if (first < 16 || first > 4096 || (first & 3) != 0 || !IsFourCc(h.Slice(8, 4)))
        {
            return No;                      // an ftyp box is small and lists 4-byte brands
        }

        Span<byte> b = stackalloc byte[16];
        long pos = 0;
        var boxes = 0;
        while (boxes < 1_000_000)
        {
            if (!src.TryRead(pos, b[..8]))
            {
                break;                      // end of input: the previous box was the last
            }
            ulong size = U32Be(b, 0);
            if (!IsTopLevelBox(b.Slice(4, 4)))
            {
                break;                      // not a box: the file ended at pos
            }
            if (size == 1)
            {
                if (!src.TryRead(pos, b))
                {
                    return Damaged;
                }
                size = U64Be(b, 8);
                if (size < 16)
                {
                    return Damaged;
                }
            }
            else if (size == 0)
            {
                // "Extends to the end of the file" - which carving cannot know.
                return boxes >= 1 ? Unknown : No;
            }
            else if (size < 8)
            {
                break;
            }
            if (size > long.MaxValue / 2)
            {
                return Damaged;
            }
            pos += (long)size;
            boxes++;
            if (pos > src.Limit)
            {
                return pos;                 // declared larger than this type may be; the carver reports it
            }
        }
        return boxes >= 2 ? pos : No;       // an ftyp box with nothing after it is not a media file
    }

    /// <summary>
    /// Box types that appear at the top level of an ISO-BMFF / QuickTime file. Any four
    /// printable bytes would pass for a box type about one time in fifty, and the "size"
    /// before them would then extend the object by up to 4 GiB of whatever follows it on disk.
    /// </summary>
    private static bool IsTopLevelBox(ReadOnlySpan<byte> type)
    {
        ReadOnlySpan<byte> known =
            "ftypmoovmdatfreeskipwidemoofmframetauuidpdinstypsidxssixprftemsgpnotudtajunkmeco"u8;
        for (int i = 0; i < known.Length; i += 4)
        {
            if (type.SequenceEqual(known.Slice(i, 4)))
            {
                return true;
            }
        }
        return false;
    }

    // ---- documents and archives ---------------------------------------------------------------

    /// <summary>
    /// Finds the end-of-file marker that ends the document, which is often not the first one.
    ///
    /// <para>A PDF saved incrementally keeps its old content and appends a new section - more
    /// objects, a cross-reference table, <c>startxref</c>, <c>%%EOF</c> - for every save; a
    /// linearised ("fast web view") PDF has an <c>%%EOF</c> after its first-page section, a few
    /// hundred bytes in; and a PDF attached inside another brings its own. Stopping at the
    /// first marker carves, respectively, an outdated revision, a stub, or half a file.</para>
    ///
    /// <para>Each <c>%%EOF</c> is preceded by <c>startxref N</c>, where N is the offset, from
    /// the start of the file, of that section's cross-reference data. A marker belongs to this
    /// document when the bytes at N - counted from this object's first byte - are in fact a
    /// cross-reference table or an object. The walk goes from marker to marker for as long as
    /// what follows still reads as PDF syntax, and the document ends at the last marker that
    /// belongs. The next file's <c>%PDF-</c> header, or anything that is not PDF, stops it.</para>
    /// </summary>
    internal static long ProbePdf(CarveSource src)
    {
        var h = src.Head;
        if (!(h.Length >= 8 && char.IsAsciiDigit((char)h[5]) && h[6] == (byte)'.' && char.IsAsciiDigit((char)h[7])))
        {
            return No;
        }

        var limit = src.Limit;
        long first = -1;        // end of the first marker: the answer if none can be verified
        long verified = -1;     // end of the last marker whose startxref points into this document
        long from = 8;
        for (int markers = 0; markers < 4096; markers++)
        {
            var at = src.IndexOf("%%EOF"u8, from, limit);
            if (at < 0)
            {
                break;
            }
            var end = at + 5;
            if (first < 0)
            {
                first = end;
            }
            if (PdfMarkerBelongs(src, at))
            {
                verified = end;
            }
            if (!PdfContinues(src, end))
            {
                break;
            }
            from = end;
        }

        if (first < 0)
        {
            return Damaged;     // a header and no end within the limit
        }
        if (verified < 0)
        {
            src.LengthIsUnverified = true;      // the marker may be the next document's
            return first;
        }
        return verified;
    }

    private static bool IsPdfWhitespace(byte c) => c is 0x00 or 0x09 or 0x0A or 0x0C or 0x0D or 0x20;

    /// <summary>True when the text at <paramref name="s"/> is "<c>N G obj</c>".</summary>
    private static bool IsPdfObjectHeader(ReadOnlySpan<byte> s)
    {
        var i = 0;
        var digits = 0;
        while (i < s.Length && char.IsAsciiDigit((char)s[i])) { i++; digits++; }
        if (digits is 0 or > 10 || i >= s.Length || s[i] != (byte)' ')
        {
            return false;
        }
        i++;
        digits = 0;
        while (i < s.Length && char.IsAsciiDigit((char)s[i])) { i++; digits++; }
        if (digits is 0 or > 5 || i >= s.Length || s[i] != (byte)' ')
        {
            return false;
        }
        return s[(i + 1)..].StartsWith("obj"u8);
    }

    /// <summary>
    /// The <c>%%EOF</c> at <paramref name="markerAt"/> is preceded by a <c>startxref</c> whose
    /// offset, taken from the start of this object, lands on cross-reference data.
    /// </summary>
    private static bool PdfMarkerBelongs(CarveSource src, long markerAt)
    {
        Span<byte> tail = stackalloc byte[48];
        var start = Math.Max(0, markerAt - tail.Length);
        tail = tail[..(int)(markerAt - start)];
        if (!src.TryRead(start, tail))
        {
            return false;
        }
        var keyword = tail.LastIndexOf("startxref"u8);
        if (keyword < 0)
        {
            return false;
        }

        var i = keyword + 9;
        while (i < tail.Length && IsPdfWhitespace(tail[i])) { i++; }
        long offset = 0;
        var digits = 0;
        while (i < tail.Length && char.IsAsciiDigit((char)tail[i]) && digits < 15)
        {
            offset = offset * 10 + (tail[i] - '0');
            i++;
            digits++;
        }
        if (digits == 0)
        {
            return false;
        }
        while (i < tail.Length && IsPdfWhitespace(tail[i])) { i++; }
        if (i != tail.Length || offset >= start + keyword)
        {
            return false;       // something else sits between the number and the marker, or it points past itself
        }

        Span<byte> target = stackalloc byte[24];
        var got = src.Read(offset, target);
        target = target[..got];
        return target.StartsWith("xref"u8) || IsPdfObjectHeader(target);
    }

    /// <summary>
    /// What follows an end-of-file marker still reads as the same PDF: an object, a
    /// cross-reference section, the tail of a stream the marker was inside of, or a comment
    /// that is not the header of another file.
    /// </summary>
    private static bool PdfContinues(CarveSource src, long pos)
    {
        Span<byte> next = stackalloc byte[40];
        var got = src.Read(pos, next);
        ReadOnlySpan<byte> s = next[..got];
        var skipped = 0;
        while (s.Length > 0 && IsPdfWhitespace(s[0]) && skipped < 8)
        {
            s = s[1..];
            skipped++;
        }
        if (s.Length == 0)
        {
            return false;
        }
        if (s[0] == (byte)'%')
        {
            return !s.StartsWith("%PDF-"u8) && !s.StartsWith("%%EOF"u8);
        }
        return IsPdfObjectHeader(s)
            || s.StartsWith("xref"u8)
            || s.StartsWith("startxref"u8)
            || s.StartsWith("trailer"u8)
            || s.StartsWith("endstream"u8)
            || s.StartsWith("endobj"u8);
    }

    /// <summary>An RTF document is one brace group; it ends where its first brace closes.</summary>
    private static long ProbeRtf(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 6 || h[5] != (byte)'1')
        {
            return No;
        }
        var limit = src.Limit;
        var scratch = new byte[32 * 1024];
        long pos = 0;
        var depth = 0;
        var escaped = false;
        while (pos < limit)
        {
            var got = src.Read(pos, scratch.AsSpan(0, (int)Math.Min(scratch.Length, limit - pos)));
            if (got <= 0)
            {
                break;
            }
            for (int i = 0; i < got; i++)
            {
                var c = scratch[i];
                if (escaped)
                {
                    escaped = false;        // \{ \} \\ are literal characters
                }
                else if (c == (byte)'\\')
                {
                    escaped = true;
                }
                else if (c == (byte)'{')
                {
                    depth++;
                }
                else if (c == (byte)'}' && --depth == 0)
                {
                    return pos + i + 1;
                }
            }
            pos += got;
        }
        return Damaged;
    }

    /// <summary>
    /// Compound File Binary. The FAT has one entry per sector, so the last used entry of the
    /// last FAT sector gives the file's size to within a sector.
    /// </summary>
    private static long ProbeOle(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 512 || h[0x1C] != 0xFE || h[0x1D] != 0xFF)
        {
            return No;                      // byte-order mark
        }
        var major = U16(h, 0x1A);
        var shift = U16(h, 0x1E);
        if (!((major == 3 && shift == 9) || (major == 4 && shift == 12)) || U16(h, 0x20) != 6)
        {
            return No;
        }
        var sector = 1 << shift;
        var fatSectors = U32(h, 0x2C);
        if (fatSectors is 0 or > 1_048_576)
        {
            return No;
        }
        var entriesPerSector = sector / 4;
        var sectors = (long)fatSectors * entriesPerSector;      // upper bound

        // The first 109 FAT sector locations are in the header; with more, the bound stands.
        if (fatSectors <= 109)
        {
            var lastFat = U32(h, 0x4C + 4 * ((int)fatSectors - 1));
            var fat = new byte[sector];
            if (lastFat < 0xFFFFFFFA && src.TryRead((lastFat + 1L) * sector, fat))
            {
                var lastUsed = -1;
                for (int i = entriesPerSector - 1; i >= 0; i--)
                {
                    if (U32(fat, i * 4) != 0xFFFFFFFF)
                    {
                        lastUsed = i;
                        break;
                    }
                }
                sectors = (long)(fatSectors - 1) * entriesPerSector + lastUsed + 1;
            }
        }
        return (sectors + 1) * sector;      // + the header sector
    }

    /// <summary>
    /// Walks the archive the way it was written: entry after entry, the central directory, the
    /// end record with its comment. Searching for the first end record instead stops inside an
    /// archive stored in the archive, and, when the end of this one was overwritten, runs to the
    /// end of the next one.
    /// </summary>
    internal static long ProbeZip(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 30)
        {
            return No;
        }
        if ((U16(h, 4) & 0xFF) > 63)
        {
            return No;                      // "version needed to extract"
        }
        if (U16(h, 8) is not (0 or 1 or 6 or 8 or 9 or 12 or 14 or 19 or 93 or 95 or 96 or 97 or 98 or 99))
        {
            return No;                      // compression method
        }
        if (U16(h, 26) is 0 or > 1024)
        {
            return No;                      // name length
        }

        var limit = src.Limit;
        Span<byte> b = stackalloc byte[46];
        long pos = 0;
        long directory = -1;
        long lastEntry = 0;
        var entries = 0;
        for (var records = 0; records < 10_000_000; records++)
        {
            if (pos + 4 > limit || !src.TryRead(pos, b[..4]))
            {
                break;
            }
            long next;
            switch (U32(b, 0))
            {
                case 0x04034B50 when directory < 0:             // an entry
                    next = ZipEntryEnd(src, pos, limit);
                    if (next >= 0 && next <= limit)
                    {
                        lastEntry = pos;
                        entries++;
                    }
                    break;

                case 0x08064B50 when directory < 0:             // archive extra data
                    next = src.TryReadUInt32LittleEndian(pos + 4, out var extra) ? pos + 8 + extra : -1;
                    break;

                case 0x02014B50:                                // the central directory
                    directory = directory < 0 ? pos : directory;
                    next = src.TryRead(pos, b) ? pos + 46 + U16(b, 28) + U16(b, 30) + U16(b, 32) : -1;
                    break;

                case 0x05054B50:                                // directory signature
                    next = src.TryReadUInt16LittleEndian(pos + 4, out var signature) ? pos + 6 + signature : -1;
                    break;

                case 0x06064B50:                                // zip64 end record
                    next = src.TryRead(pos, b[..12]) && U64(b, 4) < 1 << 20 ? pos + 12 + (long)U64(b, 4) : -1;
                    break;

                case 0x07064B50:                                // zip64 locator
                    next = pos + 20;
                    break;

                case 0x06054B50:                                // the end record, then the comment
                    if (!src.TryRead(pos, b[..22]))
                    {
                        next = -1;
                        break;
                    }
                    var recorded = U32(b, 16);
                    if (directory >= 0 && recorded != 0xFFFFFFFF && recorded != directory)
                    {
                        // Usual for a self-extracting archive; otherwise the first entries are gone.
                        src.Remark = "length from the archive's own records; its offsets count from another byte, so something was in front of it";
                    }
                    return pos + 22 + U16(b, 20);

                default:
                    next = directory < 0 ? ApkSigningBlockEnd(src, pos) : -1;
                    break;
            }
            if (next < 0 || next > limit)
            {
                break;
            }
            pos = next;
        }

        if (entries > 0)
        {
            // Archive tools recover whole entries without a directory. The last entry's size was
            // not confirmed by a record right after it, so another file may start inside it.
            src.SoundBytes = pos;
            src.SettledBytes = directory >= 0 ? pos : lastEntry + 1;
        }
        return Damaged;
    }

    /// <summary>Where the entry at <paramref name="pos"/> ends, or -1 when it cannot be told.</summary>
    private static long ZipEntryEnd(CarveSource src, long pos, long limit)
    {
        Span<byte> b = stackalloc byte[30];
        if (!src.TryRead(pos, b) || U16(b, 26) is 0 or > 4096)
        {
            return -1;
        }
        var nameLength = U16(b, 26);
        var extraLength = U16(b, 28);
        var data = pos + 30 + nameLength + extraLength;
        if ((U16(b, 6) & 8) != 0)
        {
            return StreamedZipEntryEnd(src, data, U16(b, 8) == 0, limit);
        }
        long size = U32(b, 18);
        if (size == 0xFFFFFFFF)
        {
            // Zip64: the real sizes are in extra field 1, uncompressed first.
            var extra = new byte[extraLength];
            if (!src.TryRead(pos + 30 + nameLength, extra))
            {
                return -1;
            }
            size = -1;
            for (var i = 0; i + 4 <= extra.Length; i += 4 + U16(extra, i + 2))
            {
                if (U16(extra, i) == 1 && i + 20 <= extra.Length && U64(extra, i + 12) < long.MaxValue / 2)
                {
                    size = (long)U64(extra, i + 12);
                    break;
                }
            }
            if (size < 0)
            {
                return -1;
            }
        }
        return data + size;
    }

    /// <summary>
    /// An entry written to a stream has its sizes after the data, in a descriptor with or
    /// without a signature. It ends where a descriptor states exactly the distance covered.
    /// </summary>
    private static long StreamedZipEntryEnd(CarveSource src, long data, bool stored, long limit)
    {
        const int before = 20;              // longest descriptor without a signature
        var block = new byte[64 * 1024];
        Span<byte> d = stackalloc byte[24];
        var pos = data;
        while (pos + 4 <= limit)
        {
            var got = src.Read(pos, block.AsSpan(0, (int)Math.Min(block.Length, limit - pos)));
            if (got < 4)
            {
                return -1;
            }
            var i = 0;
            while (i + 4 <= got)
            {
                var found = block.AsSpan(i, got - i).IndexOf("PK"u8);
                if (found < 0 || i + found + 4 > got)
                {
                    break;
                }
                i += found;
                var at = pos + i;
                switch (U32(block, i))
                {
                    case 0x08074B50:
                        var have = src.Read(at, d);
                        if (have >= 16 && at - data <= uint.MaxValue && U32(d, 8) == (uint)(at - data)
                            && (have < 18 || d.Slice(16, 2).SequenceEqual("PK"u8)))
                        {
                            return at + 16;
                        }
                        if (have == 24 && U64(d, 8) == (ulong)(at - data))
                        {
                            return at + 24;
                        }
                        break;

                    case 0x04034B50 or 0x02014B50:
                        var from = Math.Max(data, at - before);
                        var tail = d[..(int)(at - from)];
                        if (src.TryRead(from, tail)
                            && ((tail.Length >= 12 && U32(tail, tail.Length - 8) == at - 12 - data)
                                || (tail.Length >= 20 && U64(tail, tail.Length - 16) == (ulong)(at - 20 - data))))
                        {
                            return at;
                        }
                        if (!stored)
                        {
                            return -1;      // compressed data does not hold these by chance: another file starts here
                        }
                        break;
                }
                i += 2;
            }
            pos += got - 3;                 // so a signature across two blocks is seen
        }
        return -1;
    }

    /// <summary>Android puts a signing block between the last entry and the central directory.</summary>
    private static long ApkSigningBlockEnd(CarveSource src, long pos)
    {
        Span<byte> b = stackalloc byte[16];
        if (!src.TryRead(pos, b[..8]) || U64(b, 0) is < 24 or > 64UL << 20)
        {
            return -1;
        }
        var end = pos + 8 + (long)U64(b, 0);
        return src.TryRead(end - 16, b) && b.SequenceEqual("APK Sig Block 42"u8) ? end : -1;
    }

    private static long ProbeRar(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 8)
        {
            return No;
        }
        // "Rar!\x1A\x07\x00" (v1.5-4) or "Rar!\x1A\x07\x01\x00" (v5).
        return h[6] == 0x00 || (h[6] == 0x01 && h[7] == 0x00) ? Unknown : No;
    }

    private static long Probe7z(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 32 || h[6] != 0 || h[7] > 9)
        {
            return No;                      // format version 0.x
        }
        var nextHeaderOffset = U64(h, 12);
        var nextHeaderSize = U64(h, 20);
        if (nextHeaderOffset > long.MaxValue / 4 || nextHeaderSize > long.MaxValue / 4)
        {
            return No;
        }
        return 32 + (long)nextHeaderOffset + (long)nextHeaderSize;
    }

    // ---- audio / video ------------------------------------------------------------------------

    private static long ProbeId3(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 10)
        {
            return No;
        }
        // Version 2.2-2.4, no undefined flag bits, and a "syncsafe" size: four 7-bit bytes.
        if (h[3] is < 2 or > 4 || h[4] == 0xFF || (h[5] & 0x0F) != 0)
        {
            return No;
        }
        if ((h[6] | h[7] | h[8] | h[9]) >= 0x80)
        {
            return No;
        }

        // The tag states its own size; the sound follows, sometimes after some padding.
        long pos = 10 + ((h[6] << 21) | (h[7] << 14) | (h[8] << 7) | h[9]) + ((h[5] & 0x10) != 0 ? 10 : 0);
        Span<byte> b = stackalloc byte[1];
        for (var padding = 0; padding < 8192 && src.TryRead(pos, b) && b[0] == 0; padding++)
        {
            pos++;
        }
        var end = Mp3FramesEnd(src, pos, out var frames);
        return frames >= 2 ? end : Unknown;
    }

    /// <summary>
    /// An MP3 with no tag in front starts at its first frame. Two bytes are weak evidence, so a
    /// run of frames must follow, each starting exactly where the one before says it ends.
    /// </summary>
    private static long ProbeMp3Frames(CarveSource src)
    {
        const int enough = 32;              // under a second of sound
        var end = Mp3FramesEnd(src, 0, out var frames);
        return frames >= enough ? end : No;
    }

    private static ReadOnlySpan<short> Mp3BitratesV1 => [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static ReadOnlySpan<short> Mp3BitratesV2 => [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

    /// <summary>Follows layer III frames of one version and sample rate, then a trailing tag.</summary>
    private static long Mp3FramesEnd(CarveSource src, long pos, out int frames)
    {
        frames = 0;
        Span<byte> b = stackalloc byte[16];
        var kind = -1;
        while (pos + 4 <= src.Limit && src.TryRead(pos, b[..4]))
        {
            var version = (b[1] >> 3) & 3;  // 3: MPEG 1, 2: MPEG 2, 0: MPEG 2.5
            var bitrate = b[2] >> 4;
            var rate = (b[2] >> 2) & 3;
            if (b[0] != 0xFF || (b[1] & 0xE0) != 0xE0 || version == 1 || ((b[1] >> 1) & 3) != 1 || bitrate is 0 or 15 || rate == 3)
            {
                break;
            }
            if (kind >= 0 && kind != version * 4 + rate)
            {
                break;
            }
            kind = version * 4 + rate;
            var hertz = (rate switch { 0 => 44100, 1 => 48000, _ => 32000 }) >> (version switch { 3 => 0, 2 => 1, _ => 2 });
            var length = version == 3
                ? 144_000 * Mp3BitratesV1[bitrate] / hertz
                : 72_000 * Mp3BitratesV2[bitrate] / hertz;
            length += (b[2] >> 1) & 1;
            if (pos + length > src.Limit)
            {
                break;
            }
            pos += length;
            frames++;
        }
        if (frames > 0 && src.TryRead(pos, b) && b[..8].SequenceEqual("APETAGEX"u8) && U32(b, 12) < 16 * MiB)
        {
            pos += 32 + U32(b, 12);
        }
        if (frames > 0 && pos + 128 <= src.Limit && src.TryRead(pos, b[..3]) && b[..3].SequenceEqual("TAG"u8))
        {
            pos += 128;
        }
        return pos;
    }

    /// <summary>EBML header, then one Segment whose size (when declared) covers the rest of the file.</summary>
    private static long ProbeMatroska(CarveSource src)
    {
        Span<byte> b = stackalloc byte[12];
        if (!src.TryRead(4, b[..8]) || !TryReadVint(b[..8], out var vintLength, out var headerSize, out var unknown) || unknown || headerSize > 4096)
        {
            return No;
        }
        var segment = 4L + vintLength + (long)headerSize;
        if (!src.TryRead(segment, b) || !b[..4].SequenceEqual((ReadOnlySpan<byte>)[0x18, 0x53, 0x80, 0x67]))
        {
            return Unknown;                 // something other than a Segment follows; carve capped
        }
        if (!TryReadVint(b.Slice(4, 8), out vintLength, out var segmentSize, out unknown))
        {
            return Damaged;
        }
        if (unknown || segmentSize > long.MaxValue / 2)
        {
            return Unknown;                 // live-streamed files leave the size open
        }
        return segment + 4 + vintLength + (long)segmentSize;
    }

    private static bool TryReadVint(ReadOnlySpan<byte> s, out int length, out ulong value, out bool unknown)
    {
        length = 0;
        value = 0;
        unknown = false;
        if (s.Length == 0 || s[0] == 0)
        {
            return false;
        }
        length = System.Numerics.BitOperations.LeadingZeroCount((uint)s[0]) - 24 + 1;
        if (length > s.Length)
        {
            return false;
        }
        value = (ulong)(s[0] & (0xFF >> length));
        var allOnes = value == (ulong)(0xFF >> length);
        for (int i = 1; i < length; i++)
        {
            value = (value << 8) | s[i];
            allOnes &= s[i] == 0xFF;
        }
        unknown = allOnes;
        return true;
    }

    // ---- executables --------------------------------------------------------------------------

    /// <summary>
    /// PE image: DOS stub → "PE\0\0" → section table. The file ends after the last section's
    /// raw data, or after the certificate table when the image is signed.
    /// </summary>
    internal static long ProbePe(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 0x40)
        {
            return No;
        }
        var peOffset = U32(h, 0x3C);
        if (peOffset < 0x40 || peOffset > 0x10000)
        {
            return No;
        }
        Span<byte> coff = stackalloc byte[24];
        if (!src.TryRead(peOffset, coff) || !coff[..4].SequenceEqual("PE\0\0"u8))
        {
            return No;
        }
        var sections = U16(coff, 6);
        var optionalSize = U16(coff, 20);
        if (sections is 0 or > 96 || optionalSize is < 96 or > 4096)
        {
            return No;
        }

        var optional = new byte[optionalSize];
        if (!src.TryRead(peOffset + 24, optional))
        {
            return Damaged;
        }
        int directories;
        switch (U16(optional, 0))
        {
            case 0x10B: directories = 96; break;        // PE32
            case 0x20B: directories = 112; break;       // PE32+
            default: return No;
        }

        long end = U32(optional, 60);                   // SizeOfHeaders
        if (optionalSize >= directories + 5 * 8 && U32(optional, directories - 4) > 4)
        {
            // Directory 4 is the certificate table; unlike the others its address is a file offset.
            var certOffset = U32(optional, directories + 4 * 8);
            var certSize = U32(optional, directories + 4 * 8 + 4);
            if (certOffset != 0 && certSize != 0)
            {
                end = Math.Max(end, (long)certOffset + certSize);
            }
        }

        var table = new byte[sections * 40];
        if (!src.TryRead(peOffset + 24 + optionalSize, table))
        {
            return Damaged;
        }
        for (int i = 0; i < sections; i++)
        {
            var rawSize = U32(table, i * 40 + 16);
            var rawPointer = U32(table, i * 40 + 20);
            if (rawSize != 0 && rawPointer != 0)
            {
                end = Math.Max(end, (long)rawPointer + rawSize);
            }
        }
        return end > peOffset + 24 ? end : No;
    }

    private static long ProbeElf(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 0x34 || h[4] is not (1 or 2) || h[5] is not (1 or 2) || h[6] != 1)
        {
            return No;                      // class, data encoding, version
        }
        var is64 = h[4] == 2;
        var little = h[5] == 1;
        if (is64 && h.Length < 0x40)
        {
            return No;
        }

        ushort R16(ReadOnlySpan<byte> s, int o) => little ? U16(s, o) : U16Be(s, o);
        ulong R32(ReadOnlySpan<byte> s, int o) => little ? U32(s, o) : U32Be(s, o);
        ulong R64(ReadOnlySpan<byte> s, int o) => little ? U64(s, o) : U64Be(s, o);

        var type = R16(h, 0x10);
        if (type == 0 || (type > 4 && type < 0xFE00))
        {
            return No;
        }

        var programOffset = is64 ? R64(h, 0x20) : R32(h, 0x1C);
        var sectionOffset = is64 ? R64(h, 0x28) : R32(h, 0x20);
        var programEntry = R16(h, is64 ? 0x36 : 0x2A);
        var programCount = R16(h, is64 ? 0x38 : 0x2C);
        var sectionEntry = R16(h, is64 ? 0x3A : 0x2E);
        var sectionCount = R16(h, is64 ? 0x3C : 0x30);
        if (programOffset > long.MaxValue / 4 || sectionOffset > long.MaxValue / 4)
        {
            return No;
        }

        ulong end = 0;
        if (sectionOffset != 0 && sectionCount != 0)
        {
            end = Math.Max(end, sectionOffset + (ulong)sectionCount * sectionEntry);
        }
        if (programOffset != 0 && programCount != 0)
        {
            end = Math.Max(end, programOffset + (ulong)programCount * programEntry);
            if (programEntry == (is64 ? 56 : 32) && programCount <= 1024)
            {
                var table = new byte[programCount * programEntry];
                if (src.TryRead((long)programOffset, table))
                {
                    for (int i = 0; i < programCount; i++)
                    {
                        var e = table.AsSpan(i * programEntry, programEntry);
                        var offset = is64 ? R64(e, 8) : R32(e, 4);
                        var fileSize = is64 ? R64(e, 0x20) : R32(e, 16);
                        if (offset <= long.MaxValue / 4 && fileSize <= long.MaxValue / 4)
                        {
                            end = Math.Max(end, offset + fileSize);
                        }
                    }
                }
            }
        }
        return end > (ulong)(is64 ? 0x40 : 0x34) ? AsLength(end) : Unknown;
    }

    // ---- databases and Windows artifacts ------------------------------------------------------

    private static long ProbeSqlite(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 100)
        {
            return No;
        }
        int pageSize = U16Be(h, 16);
        if (pageSize == 1)
        {
            pageSize = 65536;
        }
        if (pageSize < 512 || (pageSize & (pageSize - 1)) != 0)
        {
            return No;
        }
        if (h[18] is not (1 or 2) || h[19] is not (1 or 2) || h[21] != 64 || h[22] != 32 || h[23] != 32)
        {
            return No;                      // file-format versions and the fixed payload fractions
        }
        var pages = U32Be(h, 28);
        // The in-header page count is only kept current by SQLite 3.7.0+, which marks it valid
        // by setting "version-valid-for" to the change counter.
        if (pages == 0 || U32Be(h, 24) != U32Be(h, 92))
        {
            return Unknown;
        }
        return (long)pageSize * pages;
    }

    private static long ProbePst(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 0xC0 || h[8] != 0x53 || h[9] != 0x4D)
        {
            return No;                      // wMagicClient "SM"
        }
        var version = U16(h, 10);
        ulong endOfFile;
        if (version is 14 or 15)
        {
            endOfFile = U32(h, 0xA8);       // ANSI: ibFileEof
        }
        else if (version >= 23)
        {
            endOfFile = U64(h, 0xB8);       // Unicode: ibFileEof
        }
        else
        {
            return No;
        }
        return endOfFile >= 0x200 ? AsLength(endOfFile) : No;
    }

    private static long ProbeRegf(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 0x200 || U32(h, 0x14) != 1)
        {
            return No;                      // major version
        }
        uint checksum = 0;
        for (int i = 0; i < 0x1FC; i += 4)
        {
            checksum ^= U32(h, i);
        }
        checksum = checksum switch { 0xFFFFFFFF => 0xFFFFFFFE, 0 => 1, _ => checksum };
        if (checksum != U32(h, 0x1FC))
        {
            return No;
        }
        var hiveBins = U32(h, 0x28);
        return hiveBins == 0 || (hiveBins & 0xFFF) != 0 ? Unknown : 4096L + hiveBins;
    }

    private static long ProbeEvtx(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 128 || U32(h, 0x20) != 128 || U16(h, 0x28) != 4096)
        {
            return No;                      // header size, header block size
        }
        long chunks = U16(h, 0x2A);
        if (chunks == 0 || (U32(h, 0x78) & 1) != 0)
        {
            // Bit 0: the log was not closed cleanly. The header may not have been written back
            // yet, so its count can be behind; the chunks say for themselves how many there are.
            Span<byte> magic = stackalloc byte[8];
            long found = 0;
            while (4096 + (found + 1) * 65536 <= src.Limit && src.TryRead(4096 + found * 65536, magic) && magic.SequenceEqual("ElfChnk\0"u8))
            {
                found++;
            }
            if (found > chunks)
            {
                src.Remark = $"the log was not closed cleanly: its header counts {chunks} chunk{(chunks == 1 ? "" : "s")}, {found} are there and were kept";
                chunks = found;
            }
        }
        return chunks == 0 ? Unknown : 4096L + chunks * 65536L;
    }

    // ---- network captures ---------------------------------------------------------------------

    /// <summary>Walks the packet records; the capture ends where they stop making sense.</summary>
    private static long ProbePcap(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 24)
        {
            return No;
        }
        // The first four bytes give the byte order of the whole file and the unit of the
        // second timestamp field: A1B2C3D4 is microseconds, A1B23C4D nanoseconds.
        var big = h[0] == 0xA1;
        var fractionLimit = h[big ? 3 : 0] == 0x4D ? 1_000_000_000u : 1_000_000u;
        uint R32(ReadOnlySpan<byte> s, int o) => big ? U32Be(s, o) : U32(s, o);
        if ((big ? U16Be(h, 4) : U16(h, 4)) != 2 || (big ? U16Be(h, 6) : U16(h, 6)) != 4)
        {
            return No;                      // version 2.4
        }
        var snapLength = R32(h, 16);
        if (snapLength is 0 or > 0x4000000 || (R32(h, 20) & 0x0FFFFFFF) > 1000)
        {
            return No;                      // link type
        }
        var maxPacket = Math.Max(snapLength, 65535u);

        Span<byte> record = stackalloc byte[16];
        long pos = 24;
        var packets = 0;
        while (packets < 50_000_000 && pos + 16 <= src.Limit && src.TryRead(pos, record))
        {
            var fraction = R32(record, 4);
            var captured = R32(record, 8);
            var original = R32(record, 12);
            if (fraction >= fractionLimit || captured > maxPacket || captured > original || original > 0x4000000)
            {
                break;
            }
            pos += 16 + captured;
            packets++;
        }
        return packets > 0 ? pos : No;
    }

    private static long ProbePcapNg(CarveSource src)
    {
        var h = src.Head;
        if (h.Length < 28 || U32(h, 8) != 0x1A2B3C4D || U16(h, 12) != 1)
        {
            return No;                      // little-endian byte-order magic, major version
        }

        Span<byte> b = stackalloc byte[8];
        Span<byte> trailer = stackalloc byte[4];
        long pos = 0;
        var blocks = 0;
        while (blocks < 50_000_000 && pos + 12 <= src.Limit && src.TryRead(pos, b))
        {
            var length = U32(b, 4);
            if (length < 12 || (length & 3) != 0 || length > 64 * MiB)
            {
                break;
            }
            // Every block repeats its length at the end.
            if (!src.TryRead(pos + length - 4, trailer) || U32(trailer, 0) != length)
            {
                break;
            }
            pos += length;
            blocks++;
        }
        return blocks > 0 ? pos : No;
    }
}
