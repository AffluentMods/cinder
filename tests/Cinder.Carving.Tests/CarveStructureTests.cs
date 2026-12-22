using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text;
using Cinder.Carving;
using FluentAssertions;
using Xunit;

namespace Cinder.Carving.Tests;

/// <summary>
/// Files whose end was overwritten, files inside files, and the variants of a format that a
/// single header pattern misses.
/// </summary>
public sealed class CarveStructureTests : IDisposable
{
    private const int TimeoutMs = 60_000;

    private readonly string _out = Directory.CreateTempSubdirectory("cinder-carve-structure").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_out, recursive: true); } catch { }
    }

    private async Task<List<CarveHit>> Carve(byte[] image, string? extension = null)
    {
        var rules = extension is null ? null : CarveSignatures.Defaults.Where(s => s.Extension == extension).ToList();
        var hits = new List<CarveHit>();
        await foreach (var h in new FileCarver(rules).CarveAsync(new MemoryStream(image), _out))
        {
            hits.Add(h);
        }
        return hits;
    }

    private static byte[] Image(int size, params (int At, byte[] Bytes)[] parts)
    {
        var image = new byte[size];
        foreach (var (at, bytes) in parts)
        {
            bytes.CopyTo(image, at);
        }
        return image;
    }

    private static async Task ShouldHold(CarveHit hit, int offset, byte[] content)
    {
        hit.Offset.Should().Be(offset);
        hit.Validated.Should().BeTrue(hit.Note);
        (await File.ReadAllBytesAsync(hit.OutputPath!)).Should().Equal(content);
    }

    // ---------------------------------------------------------------------------- PNG ----

    [Fact(Timeout = TimeoutMs)]
    public async Task A_png_whose_end_was_overwritten_does_not_swallow_the_next_one()
    {
        var damaged = Png(9000)[..4000];
        var whole = Png(3000);

        var hits = await Carve(Image(64 * 1024, (4096, damaged), (20_000, whole)), "png");

        hits.Should().HaveCount(2, "the footer after the damaged one belongs to the second picture");
        hits[0].Validated.Should().BeFalse();
        await ShouldHold(hits[1], 20_000, whole);
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task A_damaged_png_keeps_the_chunks_that_are_whole()
    {
        var png = Png(3000, 3000, 3000);
        var firstTwo = 8 + 25 + 2 * 3012;
        var hits = await Carve(Image(64 * 1024, (4096, png[..(firstTwo + 500)])), "png");

        // The zeros after the cut are no chunk, so everything up to the third data chunk is kept,
        // with that chunk's leading bytes, whose checksum fails.
        var hit = hits.Should().ContainSingle().Subject;
        hit.Validated.Should().BeFalse();
        hit.Note.Should().StartWith("partial");
        hit.OutputPath.Should().EndWith(".partial.png");
        (await File.ReadAllBytesAsync(hit.OutputPath!)).Should().StartWith(png[..firstTwo]);
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task A_png_with_one_bad_checksum_is_whole_but_says_so()
    {
        var png = Png(3000);
        png[500] ^= 0xFF;
        var hit = (await Carve(Image(32 * 1024, (4096, png)), "png")).Should().ContainSingle().Subject;

        await ShouldHold(hit, 4096, png);
        hit.Note.Should().Contain("failed the checksum");
    }

    // --------------------------------------------------------------------------- JPEG ----

    [Fact(Timeout = TimeoutMs)]
    public async Task A_jpeg_whose_end_was_overwritten_is_kept_in_part_and_the_next_one_whole()
    {
        var damaged = Jpeg(8000)[..3000];
        var whole = Jpeg(1000);
        // The next picture follows at once: its start-of-image is not a segment of this one.
        var hits = await Carve(Image(32 * 1024, (4096, damaged), (4096 + 3000, whole)), "jpg");

        hits.Should().HaveCount(2);
        hits[0].Validated.Should().BeFalse();
        hits[0].Note.Should().StartWith("partial");
        (await File.ReadAllBytesAsync(hits[0].OutputPath!)).Should().Equal(damaged);
        await ShouldHold(hits[1], 4096 + 3000, whole);
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task A_jpeg_that_runs_into_a_wiped_area_is_kept_up_to_it()
    {
        var damaged = Jpeg(8000)[..3000];
        var hit = (await Carve(Image(64 * 1024, (4096, damaged)), "jpg")).Should().ContainSingle().Subject;

        hit.Validated.Should().BeFalse();
        hit.Length.Should().Be(3000);
    }

    // ---------------------------------------------------------------------------- ZIP ----

    [Theory(Timeout = TimeoutMs)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_zip_stored_inside_a_zip_does_not_end_it(bool streamed)
    {
        var inner = Zip(streamed: false, CompressionLevel.SmallestSize, ("inner.txt", Text(500)));
        var outer = Zip(streamed, CompressionLevel.NoCompression, ("inner.zip", inner), ("after.bin", Text(4000)));

        var hits = await Carve(Image(64 * 1024, (8192, outer)), "zip");

        await ShouldHold(hits.Should().ContainSingle().Subject, 8192, outer);
    }

    [Theory(Timeout = TimeoutMs)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_zip_is_carved_with_its_comment(bool streamed)
    {
        var zip = Zip(streamed, CompressionLevel.SmallestSize, ("a.txt", Text(9000)), ("b.txt", Text(9000)));
        var comment = "Exported by the backup job"u8.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(zip.Length - 2), (ushort)comment.Length);
        byte[] commented = [.. zip, .. comment];

        var hits = await Carve(Image(64 * 1024, (8192, commented)), "zip");

        await ShouldHold(hits.Should().ContainSingle().Subject, 8192, commented);
    }

    [Theory(Timeout = TimeoutMs)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_zip_whose_end_was_overwritten_does_not_swallow_the_next_one(bool streamed)
    {
        var first = Zip(streamed, CompressionLevel.NoCompression, ("a.txt", Text(3000)), ("b.txt", Text(6000)));
        var damaged = first[..5000];        // the second entry breaks off
        var whole = Zip(streamed, CompressionLevel.SmallestSize, ("c.txt", Text(5000)));

        var hits = await Carve(Image(64 * 1024, (4096, damaged), (4096 + 5500, whole)), "zip");

        await ShouldHold(hits.Single(h => h.Validated), 4096 + 5500, whole);
        var partial = hits.First(h => !h.Validated);
        partial.Offset.Should().Be(4096);
        partial.OutputPath.Should().EndWith(".partial.zip");
        partial.Length.Should().BeGreaterThan(3000, "the first entry is whole");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task An_android_package_keeps_its_signing_block()
    {
        var zip = Zip(false, CompressionLevel.SmallestSize, ("classes.dex", Text(3000)));
        var directory = (int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(zip.Length - 6));
        var block = new byte[8 + 100 + 8 + 16];
        BinaryPrimitives.WriteUInt64LittleEndian(block, (ulong)block.Length - 8);
        BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(108), (ulong)block.Length - 8);
        "APK Sig Block 42"u8.CopyTo(block.AsSpan(116));
        byte[] apk = [.. zip[..directory], .. block, .. zip[directory..]];
        BinaryPrimitives.WriteUInt32LittleEndian(apk.AsSpan(apk.Length - 6), (uint)(directory + block.Length));

        await ShouldHold((await Carve(Image(32 * 1024, (4096, apk)), "zip")).Should().ContainSingle().Subject, 4096, apk);
    }

    // ------------------------------------------------------------------------- guesses ----

    [Fact(Timeout = TimeoutMs)]
    public async Task A_pdf_with_its_end_overwritten_does_not_hide_the_next_one()
    {
        var damaged = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj << /Type /Catalog >> endobj\n");
        var body = "%PDF-1.7\n1 0 obj << /Type /Catalog >> endobj\n";
        var whole = Encoding.ASCII.GetBytes(body + "xref\n0 1\n0000000000 65535 f \ntrailer << /Size 1 >>\nstartxref\n" + body.Length + "\n%%EOF");

        var hits = await Carve(Image(32 * 1024, (4096, damaged), (12_000, whole)), "pdf");

        await ShouldHold(hits.Single(h => h.Offset == 12_000), 12_000, whole);
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task A_footer_found_past_another_header_does_not_hide_that_header()
    {
        var rule = new CarveSignature("X", "x", "HEAD"u8.ToArray(), "TAIL"u8.ToArray(), 1 << 20);
        var image = Image(16 * 1024, (1000, "HEAD"u8.ToArray()), (5000, "HEADbodyTAIL"u8.ToArray()));
        var hits = new List<CarveHit>();
        await foreach (var h in new FileCarver([rule]).CarveAsync(new MemoryStream(image)))
        {
            hits.Add(h);
        }
        hits.Select(h => (h.Offset, h.Length)).Should().Contain((5000L, 12L));
    }

    // ------------------------------------------------------------------- format variants ----

    [Fact(Timeout = TimeoutMs)]
    public async Task A_dirty_event_log_is_sized_by_the_chunks_that_are_there()
    {
        var evtx = new byte[4096 + 3 * 65536];
        "ElfFile\0"u8.CopyTo(evtx);
        BinaryPrimitives.WriteUInt32LittleEndian(evtx.AsSpan(0x20), 128);
        BinaryPrimitives.WriteUInt16LittleEndian(evtx.AsSpan(0x28), 4096);
        BinaryPrimitives.WriteUInt16LittleEndian(evtx.AsSpan(0x2A), 1);     // written before chunks 2 and 3
        BinaryPrimitives.WriteUInt32LittleEndian(evtx.AsSpan(0x78), 1);     // dirty
        for (var i = 0; i < 3; i++)
        {
            "ElfChnk\0"u8.CopyTo(evtx.AsSpan(4096 + i * 65536));
        }

        var hit = (await Carve(Image(512 * 1024, (8192, evtx)), "evtx")).Should().ContainSingle().Subject;
        await ShouldHold(hit, 8192, evtx);
        hit.Note.Should().Contain("not closed cleanly");
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task An_avi_continued_in_further_riff_chunks_is_one_file()
    {
        byte[] avi = [.. Riff("AVI LIST", 5000), .. Riff("AVIXLIST", 3000), .. Riff("AVIXLIST", 1000)];
        var hits = await Carve(Image(32 * 1024, (4096, avi)));
        await ShouldHold(hits.Should().ContainSingle().Subject, 4096, avi);
    }

    [Theory(Timeout = TimeoutMs)]
    [InlineData("JUNK")]
    [InlineData("bext")]
    [InlineData("fmt ")]
    public async Task A_wav_is_found_whatever_its_first_chunk_is(string chunk)
    {
        var wav = Riff("WAVE" + chunk, 2000);
        await ShouldHold((await Carve(Image(16 * 1024, (4096, wav)))).Should().ContainSingle().Subject, 4096, wav);
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task A_big_endian_tiff_is_found()
    {
        byte[] tiff = [0x4D, 0x4D, 0x00, 0x2A, 0, 0, 0, 8, 0, 3, .. new byte[64]];
        var hit = (await Carve(Image(16 * 1024, (4096, tiff)))).Should().ContainSingle().Subject;
        hit.Extension.Should().Be("tiff");
        hit.Offset.Should().Be(4096);
    }

    [Theory(Timeout = TimeoutMs)]
    [InlineData(0xA1B2C3D4, true)]
    [InlineData(0xA1B23C4D, true)]
    [InlineData(0xA1B23C4D, false)]
    [InlineData(0xA1B2C3D4, false)]
    public async Task Every_pcap_byte_order_and_time_unit_is_found(uint magic, bool big)
    {
        var pcap = new byte[24 + 2 * (16 + 40)];
        void W32(int o, uint v) { if (big) BinaryPrimitives.WriteUInt32BigEndian(pcap.AsSpan(o), v); else BinaryPrimitives.WriteUInt32LittleEndian(pcap.AsSpan(o), v); }
        void W16(int o, ushort v) { if (big) BinaryPrimitives.WriteUInt16BigEndian(pcap.AsSpan(o), v); else BinaryPrimitives.WriteUInt16LittleEndian(pcap.AsSpan(o), v); }
        W32(0, magic);
        W16(4, 2);
        W16(6, 4);
        W32(16, 65535);
        W32(20, 1);
        for (var i = 0; i < 2; i++)
        {
            var o = 24 + i * 56;
            W32(o, 1_700_000_000);
            W32(o + 4, magic == 0xA1B23C4D ? 987_654_321u : 654_321u);
            W32(o + 8, 40);
            W32(o + 12, 40);
            pcap.AsSpan(o + 16, 40).Fill(0x45);
        }
        var image = Image(16 * 1024, (4096, pcap));
        image.AsSpan(4096 + pcap.Length, 256).Fill(0xEE);

        await ShouldHold((await Carve(image, "pcap")).Should().ContainSingle().Subject, 4096, pcap);
    }

    // ---------------------------------------------------------------------------- MP3 ----

    [Fact(Timeout = TimeoutMs)]
    public async Task An_mp3_without_a_tag_is_found_and_ends_after_its_last_frame()
    {
        byte[] mp3 = [.. Mp3Frames(40), .. "TAG"u8, .. new byte[125]];
        var image = Image(64 * 1024, (4096, mp3));
        image.AsSpan(4096 + mp3.Length, 500).Fill(0xEE);

        await ShouldHold((await Carve(image)).Should().ContainSingle("a frame inside it is not another file").Subject, 4096, mp3);
    }

    [Fact(Timeout = TimeoutMs)]
    public async Task An_mp3_with_a_tag_is_one_file_with_its_real_length()
    {
        byte[] mp3 = [.. "ID3"u8, 4, 0, 0, 0, 0, 1, 0, .. Text(128), .. Mp3Frames(40)];
        var image = Image(64 * 1024, (4096, mp3));
        image.AsSpan(4096 + mp3.Length, 500).Fill(0xEE);

        await ShouldHold((await Carve(image)).Should().ContainSingle().Subject, 4096, mp3);
    }

    // ------------------------------------------------------------------------ builders ----

    private static byte[] Text(int length)
    {
        var b = new byte[length];
        new Random(length).NextBytes(b);
        for (var i = 0; i < b.Length; i++)
        {
            b[i] = (byte)('a' + b[i] % 26);
        }
        return b;
    }

    private static byte[] Png(params int[] dataChunks)
    {
        var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Chunk("IHDR", [0, 0, 0, 64, 0, 0, 0, 64, 8, 2, 0, 0, 0]);
        foreach (var n in dataChunks)
        {
            Chunk("IDAT", Text(n));
        }
        Chunk("IEND", []);
        return ms.ToArray();

        void Chunk(string type, byte[] data)
        {
            Span<byte> n = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(n, (uint)data.Length);
            ms.Write(n);
            byte[] typed = [.. Encoding.ASCII.GetBytes(type), .. data];
            ms.Write(typed);
            BinaryPrimitives.WriteUInt32BigEndian(n, Crc32.HashToUInt32(typed));
            ms.Write(n);
        }
    }

    private static byte[] Jpeg(int scanBytes) =>
    [
        0xFF, 0xD8, 0xFF, 0xDB, 0x00, 0x04, 0x05, 0x06,
        0xFF, 0xDA, 0x00, 0x04, 0x01, 0x02, .. Text(scanBytes), 0xFF, 0xD9,
    ];

    private static byte[] Zip(bool streamed, CompressionLevel level, params (string Name, byte[] Content)[] files)
    {
        var ms = new MemoryStream();
        // ZipArchive writes descriptors after the data when it cannot seek back to the header.
        using (var archive = new ZipArchive(streamed ? new ForwardOnly(ms) : ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                using var entry = archive.CreateEntry(name, level).Open();
                entry.Write(content);
            }
        }
        return ms.ToArray();
    }

    private static byte[] Riff(string formAndChunk, int payload)
    {
        var b = new byte[20 + payload];
        "RIFF"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), (uint)(b.Length - 8));
        Encoding.ASCII.GetBytes(formAndChunk).CopyTo(b, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), (uint)payload);
        b.AsSpan(20).Fill(0x33);
        return b;
    }

    /// <summary>MPEG 1 layer III, 128 kbit/s, 44.1 kHz: 417 bytes a frame.</summary>
    private static byte[] Mp3Frames(int count)
    {
        var b = new byte[417 * count];
        for (var i = 0; i < count; i++)
        {
            b.AsSpan(i * 417, 417).Fill(0x55);
            new byte[] { 0xFF, 0xFB, 0x90, 0x00 }.CopyTo(b, i * 417);
        }
        return b;
    }

    private sealed class ForwardOnly(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}
