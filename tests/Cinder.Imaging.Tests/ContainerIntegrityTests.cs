using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Cinder.Imaging.Aff4;
using Cinder.Imaging.Ewf;
using FluentAssertions;
using Xunit;

namespace Cinder.Imaging.Tests;

/// <summary>Large, damaged, split and foreign containers: what the readers accept, refuse and report.</summary>
public sealed class ContainerIntegrityTests : IDisposable
{
    private const int MiB = 1024 * 1024;
    private const int Descriptor = 76;
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-cont").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string At(string name) => Path.Combine(_dir, name);

    private static byte[] ReadAll(Stream s)
    {
        var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    // ---- E01: size -------------------------------------------------------------------------------

    [Theory]
    [InlineData(1, ".E01")]
    [InlineData(99, ".E99")]
    [InlineData(100, ".EAA")]
    [InlineData(775, ".EZZ")]
    [InlineData(776, ".FAA")]
    [InlineData(14971, ".ZZZ")]
    public void Segment_names_go_on_past_EZZ(int number, string extension) =>
        Path.GetExtension(EwfWriter.SegmentPath("/x/image.E01", number)).Should().Be(extension);

    [Fact]
    public void The_reader_and_the_writer_find_every_segment_past_EZZ()
    {
        var expected = Enumerable.Range(1, 780).Select(n => EwfWriter.SegmentPath(At("big.E01"), n)).ToList();
        expected.ForEach(p => File.WriteAllBytes(p, []));

        EwfReader.DiscoverSegments(At("big.E01")).Should().Equal(expected);
        EwfWriter.ExistingChain(At("big.E01"), ".partial").Should().Equal(expected);
    }

    [Fact]
    public void Segments_grow_before_the_names_every_tool_knows_run_out()
    {
        const long TiB = 1L << 40;
        const long usual = 1500L * MiB;
        EwfWriter.ChooseSegmentBytes(TiB, usual).Should().Be(usual, "1 TiB fits as it is");
        EwfWriter.ChooseSegmentBytes(null, usual).Should().Be(usual);

        var raised = EwfWriter.ChooseSegmentBytes(TiB * 5 / 4, usual);
        raised.Should().BeGreaterThan(usual).And.BeLessThanOrEqualTo(EwfWriter.MaxSegmentSizeBytes);
        EwfWriter.SegmentsNeeded(TiB * 5 / 4, 32 * 1024, raised).Should().BeLessThanOrEqualTo(EwfWriter.CommonSegmentLimit);

        // Too large for .EZZ at any size: the longer names are used.
        EwfWriter.ChooseSegmentBytes(20 * TiB, usual).Should().Be(EwfWriter.MaxSegmentSizeBytes);
        EwfWriter.SegmentsNeeded(20 * TiB, 32 * 1024, EwfWriter.MaxSegmentSizeBytes).Should().BeInRange(EwfWriter.CommonSegmentLimit + 1, EwfWriter.MaxSegments);
    }

    [Fact]
    public void An_image_the_format_cannot_hold_is_refused_before_anything_is_written()
    {
        var act = () => new EwfWriter(At("huge.E01"), new EwfWriter.Options { ExpectedMediaBytes = 1L << 40, MaxSegmentBytes = 4 * MiB });
        act.Should().Throw<NotSupportedException>().WithMessage("*Nothing was written*");
        Directory.GetFiles(_dir).Should().BeEmpty();
    }

    [Fact]
    public void An_e01_of_more_than_two_tebibytes_opens_and_reads_at_its_far_end()
    {
        // 2^26 chunks of 32 KiB are 2 TiB. The tables share one block of entries, so the file is
        // large only in what it describes.
        const int perTable = 16375;
        const int tables = 4200;
        const int chunkSize = 32 * 1024;
        var file = new PiecedStream();
        var header = new MemoryStream();
        EwfBuilder.WriteSegmentHeader(header);
        file.Add(header.ToArray());

        var volume = new byte[1052];
        BitConverter.GetBytes((uint)(perTable * tables)).CopyTo(volume, 4);
        BitConverter.GetBytes(64u).CopyTo(volume, 8);
        BitConverter.GetBytes(512u).CopyTo(volume, 12);
        BitConverter.GetBytes((ulong)perTable * tables * 64).CopyTo(volume, 16);
        Section("volume", volume);

        var plain = EwfBuilder.CompressibleMedia(chunkSize);
        var chunkAt = file.Length + Descriptor;
        Section("sectors", EwfBuilder.Deflate(plain));

        var table = new byte[24 + perTable * 4 + 4];
        BitConverter.GetBytes((uint)perTable).CopyTo(table, 0);
        for (int i = 0; i < perTable; i++)
        {
            BitConverter.GetBytes((uint)chunkAt | 0x8000_0000u).CopyTo(table, 24 + i * 4);
        }
        BitConverter.GetBytes(EwfWriter.Adler32(table.AsSpan(24, perTable * 4))).CopyTo(table, 24 + perTable * 4);
        for (int t = 0; t < tables; t++)
        {
            Section("table", table);
        }
        Section("done", [], last: true);

        using var r = new EwfReader(file);
        r.MediaSize.Should().Be((long)perTable * tables * chunkSize).And.BeGreaterThan(2L << 40);
        using var s = r.OpenStream();
        s.Position = r.MediaSize - chunkSize - 10;
        ReadAll(s).Should().Equal([.. plain[^10..], .. plain]);

        void Section(string type, byte[] data, bool last = false)
        {
            var start = file.Length;
            var ms = new MemoryStream();
            EwfBuilder.WriteRawSection(ms, type, [], Descriptor + data.Length, last ? start : start + Descriptor + data.Length);
            file.Add(ms.ToArray());
            file.Add(data);
        }
    }

    [Fact]
    public void An_e01_whose_volume_says_zero_sectors_is_read_from_its_chunks()
    {
        var media = EwfBuilder.Media(5 * 4096 + 512);
        var bytes = EwfBuilder.Build(media, new EwfBuilder.Options { Compress = true });
        var volume = SectionAt(bytes, "volume");
        bytes.AsSpan(volume + Descriptor + 16, 8).Clear();

        using var r = new EwfReader(new MemoryStream(bytes));
        r.MediaSize.Should().Be(media.Length);
        using var s = r.OpenStream();
        ReadAll(s).Should().Equal(media);
        r.StructureWarnings.Should().ContainSingle(w => w.Contains("0 sectors"));
    }

    // ---- E01: checksums ----------------------------------------------------------------------------

    private byte[] WriteE01(byte[] media, bool compress = false)
    {
        using (var w = new EwfWriter(At("sum.E01"), new EwfWriter.Options { Compress = compress }))
        {
            w.Write(media);
            w.Finish(MD5.HashData(media), SHA1.HashData(media));
        }
        return File.ReadAllBytes(At("sum.E01"));
    }

    [Fact]
    public async Task A_changed_byte_in_a_stored_chunk_is_found_by_the_chunks_own_checksum()
    {
        var media = EwfBuilder.Media(4 * 32768);
        var bytes = WriteE01(media);
        // The digest is what a careful forger would also replace; the chunk still gives it away.
        bytes[SectionAt(bytes, "sectors") + Descriptor + 32768 + 4 + 100] ^= 1;

        using var r = new EwfReader(new MemoryStream(bytes));
        var v = await r.VerifyAsync();
        r.DamagedChunks.Should().Equal(1);
        v.DamagedChunkCount.Should().Be(1);
        v.Verified.Should().BeFalse();
    }

    [Fact]
    public void A_damaged_chunk_table_is_replaced_by_its_second_copy()
    {
        var media = EwfBuilder.Media(4 * 32768);
        var bytes = WriteE01(media);
        bytes[SectionAt(bytes, "table") + Descriptor + 24 + 4] ^= 0x10;   // where chunk 1 is said to be

        using var r = new EwfReader(new MemoryStream(bytes));
        using var s = r.OpenStream();
        ReadAll(s).Should().Equal(media);
        r.StructureWarnings.Should().ContainSingle(w => w.Contains("second copy was used"));
        r.DamagedChunks.Should().BeEmpty();
    }

    [Fact]
    public void A_recorded_hash_that_fails_its_checksum_is_not_used()
    {
        var bytes = WriteE01(EwfBuilder.Media(32768));
        bytes[SectionAt(bytes, "digest") + Descriptor] ^= 1;
        bytes[SectionAt(bytes, "hash") + Descriptor] ^= 1;

        using var r = new EwfReader(new MemoryStream(bytes));
        r.RecordedMd5.Should().BeNull();
        r.RecordedSha1.Should().BeNull();
        r.StructureWarnings.Should().HaveCount(2);
    }

    private static int SectionAt(byte[] container, string type)
    {
        for (long pos = 13; ;)
        {
            var name = Encoding.ASCII.GetString(container, (int)pos, 16).TrimEnd('\0');
            if (name == type)
            {
                return (int)pos;
            }
            var next = BitConverter.ToInt64(container, (int)pos + 16);
            next.Should().BeGreaterThan(pos, $"section {type} must exist");
            pos = next;
        }
    }

    [Theory]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.SmallestSize)]
    public void Compressing_on_several_threads_writes_the_same_chunks(CompressionLevel level)
    {
        byte[] media = [.. EwfBuilder.CompressibleMedia(3 * MiB), .. EwfBuilder.Media(2 * MiB), .. new byte[70_000]];
        var chunks = new List<byte[]>();
        foreach (var threads in new[] { 1, 8 })
        {
            var path = At($"threads{threads}.E01");
            using (var w = new EwfWriter(path, new EwfWriter.Options { Compression = level, Parallelism = threads, AcquisitionTime = DateTimeOffset.UnixEpoch }))
            {
                // Uneven pieces, so chunks straddle the calls.
                for (int at = 0; at < media.Length; at += 777_777)
                {
                    w.Write(media.AsSpan(at, Math.Min(777_777, media.Length - at)));
                }
                w.Finish(MD5.HashData(media), null);
            }
            var bytes = File.ReadAllBytes(path);
            chunks.Add(bytes[SectionAt(bytes, "sectors")..SectionAt(bytes, "hash")]);
            using var r = EwfReader.Open(path);
            using var s = r.OpenStream();
            ReadAll(s).AsSpan(0, media.Length).SequenceEqual(media).Should().BeTrue();
        }
        chunks[1].AsSpan().SequenceEqual(chunks[0]).Should().BeTrue();
    }

    // ---- AFF4 -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("http://aff4.org/Schema#Zero", 0)]
    [InlineData("http://aff4.org/Schema#SymbolicStreamFF", 0xFF)]
    [InlineData("http://aff4.org/Schema#SymbolicStream61", 0x61)]
    public void Aff4_areas_defined_as_one_byte_are_filled_with_it(string urn, int value)
    {
        Aff4Fixture.Write(At("fill.aff4"), 32768, 3 * MiB, [], streamUrn: urn, includeBevies: false);
        using var r = Aff4Reader.Open(At("fill.aff4"));
        using var s = r.OpenStream();
        ReadAll(s).Should().HaveCount(3 * MiB).And.OnlyContain(b => b == value);
        r.UnreadableRanges.Should().BeEmpty("the area was read; it held one value");
    }

    [Fact]
    public void Aff4_areas_the_acquisition_could_not_read_are_reported()
    {
        Aff4Fixture.Write(At("bad.aff4"), 32768, 2 * MiB, [], streamUrn: "http://aff4.org/Schema#UnreadableData", includeBevies: false);
        using var r = Aff4Reader.Open(At("bad.aff4"));
        r.UnreadableRanges.Should().Equal(new UnreadableRange(0, 2 * MiB));
        using var s = r.OpenStream();
        var bytes = ReadAll(s);
        Encoding.ASCII.GetString(bytes, 0, 28).Should().Be("UNREADABLEDATAUNREADABLEDATA");
        Encoding.ASCII.GetString(bytes, MiB, 14).Should().Be("UNREADABLEDATA", "the text starts over at every mebibyte");
    }

    [Fact]
    public void Aff4_data_that_is_missing_is_not_read_as_zeros()
    {
        Aff4Fixture.Write(At("gone.aff4"), 32768, MiB, [], includeBevies: false);
        var act = () =>
        {
            using var r = Aff4Reader.Open(At("gone.aff4"));
            using var s = r.OpenStream();
            return ReadAll(s);
        };
        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task Aff4_data_that_could_not_be_read_once_is_read_again()
    {
        var dir = Directory.CreateTempSubdirectory("cinder-aff4-once");
        try
        {
            var data = new byte[1 << 20];
            new Random(9).NextBytes(data);
            var source = Path.Combine(dir.FullName, "source.bin");
            var path = Path.Combine(dir.FullName, "image.aff4");
            File.WriteAllBytes(source, data);
            await new InProcessImager().ImageAsync(new ImageJob(source, path, ImageFormat.Aff4));

            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var flaky = new FailsOnce(File.ReadAllBytes(path));
            using var zip = new System.IO.Compression.ZipArchive(flaky, System.IO.Compression.ZipArchiveMode.Read);
            using var reader = new Cinder.Imaging.Aff4.Aff4Reader(file, zip);
            await using var stream = reader.OpenStream();
            var buffer = new byte[4096];

            flaky.Armed = true;
            var first = () => stream.Read(buffer, 0, buffer.Length);
            first.Should().Throw<IOException>("the failure is not hidden");

            stream.Position = 0;
            stream.ReadExactly(buffer);
            buffer.Should().Equal(data[..4096], "one failed read must not turn 64 MiB into zeros");
            reader.DamagedChunks.Should().BeEmpty();
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private sealed class FailsOnce(byte[] data) : MemoryStream(data, writable: false)
    {
        public bool Armed { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Armed)
            {
                Armed = false;
                throw new IOException("a read error that goes away");
            }
            return base.Read(buffer, offset, count);
        }
    }

    [Fact]
    public void Aff4_that_announces_an_impossible_size_is_refused()
    {
        Aff4Fixture.Write(At("liar.aff4"), 32768, long.MaxValue / 2, [EwfBuilder.Deflate(new byte[32768])]);
        var act = () => Aff4Reader.Open(At("liar.aff4"));
        act.Should().Throw<InvalidDataException>();
    }

    // ---- raw images in pieces, and images nothing here can read ----------------------------------------

    private byte[] WriteSplit(string stem, params int[] sizes)
    {
        var data = EwfBuilder.Media(sizes.Sum());
        var at = 0;
        for (int i = 0; i < sizes.Length; i++)
        {
            File.WriteAllBytes(At($"{stem}.{i + 1:D3}"), data[at..(at + sizes[i])]);
            at += sizes[i];
        }
        return data;
    }

    [Fact]
    public async Task A_split_raw_image_is_read_as_the_whole_disk()
    {
        var data = WriteSplit("disk", MiB, MiB, 300_000);
        await using (var s = EvidenceOpener.OpenDisk(At("disk.001")))
        {
            s.Length.Should().Be(data.Length);
            ReadAll(s).Should().Equal(data);
            s.Position = MiB - 5;
            var across = new byte[10];
            s.ReadExactly(across);
            across.Should().Equal(data[(MiB - 5)..(MiB + 5)]);
        }

        var r = await ImageConverter.ConvertAsync(At("disk.001"), At("joined.dd"), ImageFormat.Raw);
        r.Image.BytesWritten.Should().Be(data.Length);
        (await File.ReadAllBytesAsync(At("joined.dd"))).Should().Equal(data);
    }

    [Fact]
    public void A_later_piece_or_a_set_that_does_not_fit_is_refused()
    {
        WriteSplit("disk", MiB, MiB, 1000);
        var later = () => EvidenceOpener.OpenDisk(At("disk.002"));
        later.Should().Throw<InvalidDataException>().WithMessage("*disk.001*");

        WriteSplit("odd", MiB, 1000, MiB);
        var odd = () => EvidenceOpener.OpenDisk(At("odd.001"));
        odd.Should().Throw<InvalidDataException>().WithMessage("*odd.002*");
    }

    [Theory]
    [InlineData("disk.Ex01", "45564632 0D0A8100")]
    [InlineData("files.Lx01", "4C454632 0D0A8100")]
    [InlineData("files.L01", "4C564609 0D0AFF00")]
    [InlineData("disk.qcow2", "514649FB 00000003")]
    [InlineData("disk.vmdk", "4B444D56 01000000")]
    [InlineData("renamed.dd", "4B444D56 01000000")]
    public void Images_no_reader_exists_for_are_refused_as_disks(string name, string start)
    {
        File.WriteAllBytes(At(name), [.. Convert.FromHexString(start.Replace(" ", "")), .. EwfBuilder.Media(4096)]);
        var act = () => EvidenceOpener.OpenDisk(At(name));
        act.Should().Throw<UnsupportedImageException>();

        // Searching the file's own bytes stays possible.
        using var s = EvidenceOpener.Open(At(name));
        s.Length.Should().Be(4104);
    }

    [Theory]
    [InlineData("disk.E01")]
    [InlineData("disk.vhdx")]
    [InlineData("disk.aff4")]
    public void A_container_with_a_damaged_start_is_not_a_raw_image(string name)
    {
        File.WriteAllBytes(At(name), EwfBuilder.Media(8192));
        var act = () => EvidenceOpener.OpenDisk(At(name));
        act.Should().Throw<InvalidDataException>().WithMessage("*damaged*");
    }
}

/// <summary>A file put together from byte arrays that may be used more than once.</summary>
internal sealed class PiecedStream : Stream
{
    private readonly List<(long Start, byte[] Data)> _pieces = [];
    private long _length;

    public void Add(byte[] data)
    {
        if (data.Length > 0)
        {
            _pieces.Add((_length, data));
            _length += data.Length;
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get; set; }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (Position >= _length || count == 0)
        {
            return 0;
        }
        int lo = 0, hi = _pieces.Count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (_pieces[mid].Start <= Position) lo = mid; else hi = mid - 1;
        }
        var (start, data) = _pieces[lo];
        var from = (int)(Position - start);
        var n = Math.Min(count, data.Length - from);
        Array.Copy(data, from, buffer, offset, n);
        Position += n;
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => Position + offset,
        _ => _length + offset,
    };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
