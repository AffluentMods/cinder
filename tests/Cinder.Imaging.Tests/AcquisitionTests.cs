using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Cinder.Imaging.Aff4;
using Cinder.Imaging.Ewf;
using FluentAssertions;
using Xunit;

namespace Cinder.Imaging.Tests;

/// <summary>
/// What an acquisition promises when something goes wrong: the evidence is never written to, an
/// image that is short is never called complete, and what was read before a failure can be used.
/// </summary>
public sealed class AcquisitionTests : IDisposable
{
    private const int MiB = 1024 * 1024;
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-acq").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string At(string name) => Path.Combine(_dir, name);
    private static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static JsonElement Log(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.Clone();
    }

    private static byte[] ReadAll(Stream s)
    {
        var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    // ---- the output is never the evidence ------------------------------------------------------

    [Theory]
    [InlineData(ImageFormat.Raw)]
    [InlineData(ImageFormat.Aff4)]
    [InlineData(ImageFormat.Vhdx)]
    public async Task An_image_is_never_written_over_its_own_source(ImageFormat format)
    {
        var data = EwfBuilder.Media(MiB);
        await File.WriteAllBytesAsync(At("evidence.dd"), data);

        var act = () => new InProcessImager().ImageAsync(new ImageJob(At("evidence.dd"), At("evidence.dd"), format, Overwrite: true));
        await act.Should().ThrowAsync<OutputIsSourceException>();

        (await File.ReadAllBytesAsync(At("evidence.dd"))).Should().Equal(data);
        Directory.GetFiles(_dir).Should().Equal(At("evidence.dd"));
    }

    [Fact]
    public async Task A_second_name_for_the_source_is_still_the_source()
    {
        var data = EwfBuilder.Media(MiB);
        await File.WriteAllBytesAsync(At("evidence.dd"), data);
        HardLink(At("other-name.dd"), At("evidence.dd"));

        var act = () => new InProcessImager().ImageAsync(new ImageJob(At("evidence.dd"), At("other-name.dd"), ImageFormat.Raw, Overwrite: true));
        await act.Should().ThrowAsync<OutputIsSourceException>();
        (await File.ReadAllBytesAsync(At("evidence.dd"))).Should().Equal(data);
    }

    [Fact]
    public async Task Converting_an_e01_over_one_of_its_own_segments_is_refused()
    {
        var media = EwfBuilder.Media(9 * MiB);
        using (var w = new EwfWriter(At("case.E01"), new EwfWriter.Options { Compress = false, MaxSegmentBytes = 4 * MiB }))
        {
            w.Write(media);
            w.Finish(MD5.HashData(media), null);
        }

        var ontoSegment = () => ImageConverter.ConvertAsync(At("case.E01"), At("case.E02"), ImageFormat.Raw, overwrite: true);
        await ontoSegment.Should().ThrowAsync<OutputIsSourceException>();
        var ontoItself = () => ImageConverter.ConvertAsync(At("case.E01"), At("case.E01"), ImageFormat.Ewf, overwrite: true);
        await ontoItself.Should().ThrowAsync<OutputIsSourceException>();

        using var r = EwfReader.Open(At("case.E01"));
        (await r.VerifyAsync()).Verified.Should().BeTrue();
    }

    [Theory]
    [InlineData(0, long.MaxValue, true)]             // the output is on a partition of the disk being imaged
    [InlineData(1 << 20, 1 << 20, true)]             // the partition itself is imaged
    [InlineData(64 << 20, 1 << 20, false)]           // another partition of the same disk
    public async Task An_image_of_a_device_is_not_written_onto_that_device(long start, long length, bool refused)
    {
        var layout = new FakeLayout([new DiskExtent("disk 9", start, length)], [new DiskExtent("disk 9", 1 << 20, 1 << 20)]);
        var imager = new InProcessImager { Layout = layout, Describe = _ => null };

        var act = () => imager.ImageStreamAsync(new MemoryStream(EwfBuilder.Media(MiB)),
            new ImageJob(@"\\.\PhysicalDrive9", At("disk.dd"), ImageFormat.Raw));
        if (refused)
        {
            await act.Should().ThrowAsync<OutputIsSourceException>();
            Directory.GetFileSystemEntries(_dir).Should().BeEmpty();
        }
        else
        {
            (await act()).OutputPlaceNote.Should().BeNull();
        }
    }

    [Fact]
    public async Task An_unknown_place_is_reported_not_passed_off_as_checked()
    {
        var imager = new InProcessImager { Layout = new FakeLayout(null, null), Describe = _ => null };
        var r = await imager.ImageStreamAsync(new MemoryStream(EwfBuilder.Media(MiB)),
            new ImageJob(@"\\.\PhysicalDrive9", At("disk.dd"), ImageFormat.Raw));

        r.OutputPlaceNote.Should().Contain("could not be checked");
        Log(At("disk.dd.log.json")).GetProperty("output_device_check").GetString().Should().Be(r.OutputPlaceNote);
    }

    [Fact]
    public async Task A_device_is_never_an_output()
    {
        await File.WriteAllBytesAsync(At("evidence.dd"), EwfBuilder.Media(4096));
        var act = () => new InProcessImager().ImageAsync(new ImageJob(At("evidence.dd"), @"\\.\PhysicalDrive9", ImageFormat.Raw, Overwrite: true));
        await act.Should().ThrowAsync<OutputIsSourceException>();
    }

    // ---- a source that ends early --------------------------------------------------------------

    [Theory]
    [InlineData(ImageFormat.Raw)]
    [InlineData(ImageFormat.Ewf)]
    [InlineData(ImageFormat.Aff4)]
    [InlineData(ImageFormat.Vhd)]
    [InlineData(ImageFormat.Vhdx)]
    public async Task A_source_that_ends_before_its_reported_size_is_incomplete_and_what_was_read_can_be_opened(ImageFormat format)
    {
        var data = EwfBuilder.CompressibleMedia(5 * MiB);
        var output = At("short" + format.DefaultExtension());

        var act = () => new InProcessImager().ImageStreamAsync(new EndsEarlyStream(data, 3 * MiB + 512), new ImageJob("pulled", output, format));
        var thrown = (await act.Should().ThrowAsync<AcquisitionAbortedException>()).Which;

        thrown.BytesAcquired.Should().Be(3 * MiB + 512);
        thrown.Message.Should().Contain("INCOMPLETE");
        File.Exists(output).Should().BeFalse();
        var log = Log(output + ".log.json");
        log.GetProperty("complete").GetBoolean().Should().BeFalse();
        log.GetProperty("source_length").GetInt64().Should().Be(5 * MiB);
        log.GetProperty("md5").ValueKind.Should().Be(JsonValueKind.Null, "an incomplete image has no digest to verify against");

        // The point of keeping it: another tool, or this one, can read what is there.
        await using var opened = EvidenceOpener.Open(output + ".partial");
        ReadAll(opened).AsSpan(0, 3 * MiB + 512).SequenceEqual(data.AsSpan(0, 3 * MiB + 512)).Should().BeTrue();
        if (format == ImageFormat.Aff4)
        {
            using var r = Aff4Reader.Open(output + ".partial");
            r.IsIncomplete.Should().BeTrue();
            r.RecordedMd5.Should().BeNull();
        }
    }

    [Fact]
    public async Task A_partial_e01_of_several_segments_opens_and_lists_its_bad_sectors()
    {
        var data = EwfBuilder.Media(12 * MiB);
        var output = At("dying.E01");
        var imager = new InProcessImager { MaxConsecutiveFailedBlocks = 2 };

        var act = () => imager.ImageStreamAsync(new BadBlocksStream(data, [3, 9, 10, 11]),
            new ImageJob("dying", output, ImageFormat.Ewf, CompressionLevel: 0, SegmentSizeMiB: 4, ReadErrorRetries: 0));
        var thrown = (await act.Should().ThrowAsync<AcquisitionAbortedException>()).Which;
        thrown.PartialPaths.Count.Should().BeGreaterThan(1);

        using var r = EwfReader.Open(output + ".partial");
        r.SegmentCount.Should().Be(thrown.PartialPaths.Count);
        r.EndsWithDone.Should().BeTrue();
        r.MediaSize.Should().Be(11 * MiB);
        r.RecordedMd5.Should().BeNull();
        r.RecordedBadSectors.Should().Equal((3L * 2048, 2048L), (9L * 2048, 4096L));
        using var s = r.OpenStream();
        ReadAll(s).AsSpan(4 * MiB, 5 * MiB).SequenceEqual(data.AsSpan(4 * MiB, 5 * MiB)).Should().BeTrue();
    }

    [Fact]
    public async Task A_source_of_unknown_size_is_marked_as_such()
    {
        var data = EwfBuilder.Media(2 * MiB);
        var r = await new InProcessImager().ImageStreamAsync(new UnknownLengthStream(new MemoryStream(data)), new ImageJob("pipe", At("pipe.dd"), ImageFormat.Raw));

        r.SourceLength.Should().BeNull("nobody can tell whether that was all of it");
        Log(At("pipe.dd.log.json")).GetProperty("source_length_known").GetBoolean().Should().BeFalse();
    }

    // ---- damage --------------------------------------------------------------------------------

    [Fact]
    public async Task A_read_the_system_reports_as_cancelled_is_a_read_error_and_not_a_stop()
    {
        // Windows completes the requests in flight on a failing device with "operation aborted".
        var data = EwfBuilder.Media(3 * MiB);
        const long bad = MiB + 4096;
        var r = await new InProcessImager().ImageStreamAsync(new CancelledReadStream(data, bad), new ImageJob("aborted-io", At("io.dd"), ImageFormat.Raw));

        r.BadSectors.Should().Be(1);
        r.BadRanges.Should().Equal(new UnreadableRange(bad, 512));
        new FileInfo(At("io.dd")).Length.Should().Be(data.Length);
    }

    [Fact]
    public async Task Every_bad_area_is_in_the_log_however_many_sectors_there_are()
    {
        var data = EwfBuilder.Media(10 * MiB);
        var r = await new InProcessImager().ImageStreamAsync(new BadBlocksStream(data, [1, 2, 3, 4, 5, 6, 8]), new ImageJob("worn", At("worn.dd"), ImageFormat.Raw, ReadErrorRetries: 0));

        r.BadSectors.Should().Be(7 * 2048);
        var log = Log(At("worn.dd.log.json"));
        log.GetProperty("bad_sector_list_truncated").GetBoolean().Should().BeTrue("the list of single sectors stays short");
        log.GetProperty("bad_ranges").EnumerateArray().Select(e => (e.GetProperty("offset").GetInt64(), e.GetProperty("length").GetInt64()))
            .Should().Equal((1L * MiB, 6L * MiB), (8L * MiB, 1L * MiB));
        r.BadRanges.Should().Equal(new UnreadableRange(MiB, 6 * MiB), new UnreadableRange(8 * MiB, MiB));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(4, false)]
    [InlineData(0, false)]
    public async Task The_job_sets_how_much_unreadable_data_in_a_row_ends_it(int limit, bool stops)
    {
        var imager = new InProcessImager { MaxConsecutiveFailedBlocks = 1 };
        var act = () => imager.ImageStreamAsync(new BadBlocksStream(EwfBuilder.Media(6 * MiB), [1, 2, 3]),
            new ImageJob("dead area", At("limit.dd"), ImageFormat.Raw, ReadErrorRetries: 0, AbortAfterUnreadableMiB: limit));
        if (stops)
        {
            await act.Should().ThrowAsync<AcquisitionAbortedException>();
        }
        else
        {
            (await act()).BadSectors.Should().Be(3 * 2048);
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task Never_stopping_does_not_apply_to_a_source_of_unknown_size()
    {
        var imager = new InProcessImager { MaxConsecutiveFailedBlocks = 2 };
        var act = () => imager.ImageStreamAsync(new UnknownLengthStream(new UnreadableFromStream(long.MaxValue, MiB)),
            new ImageJob("endless", At("endless.dd"), ImageFormat.Raw, ReadErrorRetries: 0, AbortAfterUnreadableMiB: 0));
        await act.Should().ThrowAsync<AcquisitionAbortedException>();
    }

    [Fact]
    public async Task What_the_source_image_could_not_read_stays_on_record_in_the_copy()
    {
        var media = EwfBuilder.Media(2 * MiB);
        Array.Clear(media, 100 * 512, 3 * 512);
        using (var w = new EwfWriter(At("first.E01")))
        {
            w.AddBadSectors(100, 3);
            w.Write(media);
            w.Finish(MD5.HashData(media), SHA1.HashData(media));
        }

        var r = await ImageConverter.ConvertAsync(At("first.E01"), At("second.E01"), ImageFormat.Ewf);

        r.Image.SourceUnreadableRanges.Should().Equal(new UnreadableRange(100 * 512, 3 * 512));
        r.Image.BadSectors.Should().Be(0, "this run read everything it was given");
        using var second = EwfReader.Open(At("second.E01"));
        second.RecordedBadSectors.Should().Equal((100L, 3L));
        Log(At("second.E01.log.json")).GetProperty("source_unreadable_ranges").GetArrayLength().Should().Be(1);
    }

    // ---- replacing an image --------------------------------------------------------------------

    [Fact]
    public async Task A_failed_replacement_leaves_the_old_image_and_its_record_alone()
    {
        var old = EwfBuilder.Media(MiB, seed: 1);
        await File.WriteAllBytesAsync(At("src.bin"), old);
        await new InProcessImager().ImageAsync(new ImageJob(At("src.bin"), At("image.dd"), ImageFormat.Raw));
        var record = await File.ReadAllTextAsync(At("image.dd.log.json"));

        var act = () => new InProcessImager().ImageStreamAsync(new EndsEarlyStream(EwfBuilder.Media(3 * MiB), MiB),
            new ImageJob("new", At("image.dd"), ImageFormat.Raw, Overwrite: true));
        await act.Should().ThrowAsync<AcquisitionAbortedException>();

        (await File.ReadAllBytesAsync(At("image.dd"))).Should().Equal(old);
        (await File.ReadAllTextAsync(At("image.dd.log.json"))).Should().Be(record, "it documents the image that is still there");
        Log(At("image.dd.partial.log.json")).GetProperty("complete").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_replaced_image_does_not_keep_the_digests_of_the_old_one()
    {
        await File.WriteAllBytesAsync(At("src.bin"), EwfBuilder.Media(MiB));
        await File.WriteAllBytesAsync(At("image.dd"), [1]);
        await File.WriteAllTextAsync(At("image.dd.md5"), "00000000000000000000000000000000  image.dd\n");

        await new InProcessImager().ImageAsync(new ImageJob(At("src.bin"), At("image.dd"), ImageFormat.Raw, Overwrite: true));

        File.Exists(At("image.dd.md5")).Should().BeFalse("it would fail every later verification of the new image");
        File.Exists(At("image.dd.sha256")).Should().BeTrue();
    }

    [Fact]
    public async Task The_record_of_an_earlier_acquisition_is_not_replaced_silently()
    {
        await File.WriteAllBytesAsync(At("src.bin"), EwfBuilder.Media(MiB));
        await File.WriteAllTextAsync(At("image.dd.log.json"), "record");

        var act = () => new InProcessImager().ImageAsync(new ImageJob(At("src.bin"), At("image.dd"), ImageFormat.Raw));
        (await act.Should().ThrowAsync<OutputExistsException>()).Which.ExistingPaths.Should().Equal(At("image.dd.log.json"));
        (await File.ReadAllTextAsync(At("image.dd.log.json"))).Should().Be("record");
    }

    // ---- limits known before the first byte ----------------------------------------------------

    [Theory]
    [InlineData("image.dd")]
    [InlineData("image")]
    [InlineData("image.E02")]
    public async Task An_e01_needs_a_name_its_segments_can_be_found_by(string name)
    {
        await File.WriteAllBytesAsync(At("src.bin"), EwfBuilder.Media(4096));
        var act = () => new InProcessImager().ImageAsync(new ImageJob(At("src.bin"), At(name), ImageFormat.Ewf));
        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*.E01*");
        File.Exists(At(name)).Should().BeFalse();
        File.Exists(At(name + ".partial")).Should().BeFalse();
    }

    [Fact]
    public async Task A_vhd_larger_than_windows_can_attach_is_refused_before_anything_is_written()
    {
        var act = () => new InProcessImager().ImageStreamAsync(new UnreadableFromStream(2041L << 30, long.MaxValue), new ImageJob("big", At("big.vhd"), ImageFormat.Vhd));
        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("*2,040 GiB*");
        Directory.GetFiles(_dir).Should().BeEmpty();
    }

    [Fact]
    public async Task An_image_the_program_cannot_read_is_not_imaged_as_if_it_were_a_disk()
    {
        await File.WriteAllBytesAsync(At("machine.vmdk"), [.. "KDMV"u8, .. EwfBuilder.Media(8192)]);
        var act = () => new InProcessImager().ImageAsync(new ImageJob(At("machine.vmdk"), At("out.dd"), ImageFormat.Raw));
        await act.Should().ThrowAsync<UnsupportedImageException>();
        File.Exists(At("out.dd")).Should().BeFalse();
    }

    // ---- stored before renamed ------------------------------------------------------------------

    [Theory]
    [InlineData(ImageFormat.Raw)]
    [InlineData(ImageFormat.Ewf)]
    [InlineData(ImageFormat.Aff4)]
    [InlineData(ImageFormat.Vhd)]
    [InlineData(ImageFormat.Vhdx)]
    public async Task Every_file_of_an_image_reaches_the_medium_before_it_gets_its_name(ImageFormat format)
    {
        await File.WriteAllBytesAsync(At("src.bin"), EwfBuilder.Media(9 * MiB));
        var output = At("image" + format.DefaultExtension());
        var flushed = new List<string>();
        var named = new List<string>();
        Durable.Observer.Value = path =>
        {
            lock (flushed)
            {
                flushed.Add(path);
                if (path.EndsWith(".partial", StringComparison.Ordinal) && File.Exists(path[..^".partial".Length]))
                {
                    named.Add(path);
                }
            }
        };
        try
        {
            await new InProcessImager().ImageAsync(new ImageJob(At("src.bin"), output, format, CompressionLevel: 0, SegmentSizeMiB: 4));
        }
        finally
        {
            Durable.Observer.Value = null;
        }

        named.Should().BeEmpty();
        var segments = Log(output + ".log.json").GetProperty("segments").EnumerateArray().Select(e => e.GetString() + ".partial");
        flushed.Should().Contain(segments);
        flushed.Should().Contain(output + ".log.json.tmp");
    }

    // ---- reading the image back ------------------------------------------------------------------

    [Theory]
    [InlineData(ImageFormat.Raw)]
    [InlineData(ImageFormat.Ewf)]
    [InlineData(ImageFormat.Aff4)]
    [InlineData(ImageFormat.Vhd)]
    [InlineData(ImageFormat.Vhdx)]
    public async Task An_image_is_read_back_when_asked(ImageFormat format)
    {
        await File.WriteAllBytesAsync(At("src.bin"), EwfBuilder.Media(3 * MiB + 100));
        var output = At("image" + format.DefaultExtension());
        var phases = new List<string>();

        var r = await new InProcessImager().ImageAsync(new ImageJob(At("src.bin"), output, format, VerifyAfter: true), new InlineProgress(p => phases.Add(p.Phase)));

        r.OutputCheck.Should().Be(new OutputCheck(OutputCheckStatus.Matched));
        phases.Should().Contain("verifying");
        Log(output + ".log.json").GetProperty("verification").GetProperty("status").GetString().Should().Be("matched");
    }

    [Fact]
    public async Task An_image_that_does_not_read_back_as_written_is_a_mismatch()
    {
        foreach (var format in new[] { ImageFormat.Raw, ImageFormat.Ewf, ImageFormat.Aff4 })
        {
            await File.WriteAllBytesAsync(At("src.bin"), EwfBuilder.Media(3 * MiB));
            var output = At("changed" + format.DefaultExtension());
            var written = await new InProcessImager().ImageAsync(new ImageJob(At("src.bin"), output, format, CompressionLevel: 0));
            using (var f = new FileStream(output, FileMode.Open, FileAccess.ReadWrite))
            {
                f.Position = MiB;
                var b = f.ReadByte();
                f.Position = MiB;
                f.WriteByte((byte)~b);
            }

            var check = await OutputVerifier.CheckAsync(output, format, written, null, CancellationToken.None);
            check.Status.Should().Be(OutputCheckStatus.Mismatch, format.ToString());
            check.Detail.Should().Contain(written.Sha256);
        }
    }

    [Fact]
    public async Task Stopping_while_the_image_is_read_back_keeps_the_finished_image_and_says_it_is_unchecked()
    {
        await File.WriteAllBytesAsync(At("src.bin"), EwfBuilder.Media(8 * MiB));
        using var cts = new CancellationTokenSource();
        var stop = new InlineProgress(p => { if (p.Phase == "verifying") cts.Cancel(); });

        var r = await ImageConverter.ConvertAsync(At("src.bin"), At("out.E01"), ImageFormat.Ewf, progress: stop, ct: cts.Token);

        r.MatchesRecorded.Should().BeNull("it was not checked to the end, which is neither a pass nor a failure");
        r.Image.OutputCheck!.Status.Should().Be(OutputCheckStatus.Stopped);
        using var e01 = EwfReader.Open(At("out.E01"));
        (await e01.VerifyAsync()).Verified.Should().BeTrue();
        Log(At("out.E01.log.json")).GetProperty("complete").GetBoolean().Should().BeTrue();
    }

    // ---- continuing an unfinished image -----------------------------------------------------------

    [Fact]
    public async Task A_stopped_image_that_was_kept_is_continued_to_the_same_result()
    {
        var data = EwfBuilder.Media(9 * MiB + 300);
        await File.WriteAllBytesAsync(At("src.bin"), data);
        var job = new ImageJob(At("src.bin"), At("image.dd"), ImageFormat.Raw, KeepPartialOnStop: true);
        using (var cts = new CancellationTokenSource())
        {
            var act = () => new InProcessImager().ImageAsync(job, new InlineProgress(p => { if (p.BytesRead >= 4 * MiB) cts.Cancel(); }), cts.Token);
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        InProcessImager.CanResume(At("image.dd")).Should().BeTrue();
        Log(At("image.dd.log.json")).GetProperty("complete").GetBoolean().Should().BeFalse();

        // Without being asked to continue, the job does not touch what is there.
        var fresh = () => new InProcessImager().ImageAsync(job);
        await fresh.Should().ThrowAsync<OutputExistsException>();

        await using var counted = new CountingStream(data);
        var r = await new InProcessImager().ImageStreamAsync(counted, job with { Resume = true });

        (await File.ReadAllBytesAsync(At("image.dd"))).Should().Equal(data);
        r.Sha256.Should().Be(Sha256(data));
        counted.BytesRead.Should().BeLessThan(8 * MiB, "what was already there is compared at both ends, not read again");
        InProcessImager.CanResume(At("image.dd")).Should().BeFalse();
        Directory.GetFiles(_dir).Select(Path.GetFileName).Should().BeEquivalentTo("src.bin", "image.dd", "image.dd.sha256", "image.dd.log.json");
        var log = Log(At("image.dd.log.json"));
        log.GetProperty("resumed").GetBoolean().Should().BeTrue();
        log.GetProperty("earlier_attempts").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Continuing_fills_in_what_failed_the_first_time()
    {
        var data = EwfBuilder.Media(8 * MiB);
        var imager = new InProcessImager { MaxConsecutiveFailedBlocks = 2 };
        var job = new ImageJob("disk", At("image.dd"), ImageFormat.Raw, ReadErrorRetries: 0);
        var first = () => imager.ImageStreamAsync(new BadBlocksStream(data, [1, 4, 5, 6, 7]), job);
        await first.Should().ThrowAsync<AcquisitionAbortedException>();

        var map = AcquisitionMap.Load(At("image.dd.map"));
        map.Ranges(AcquisitionMap.Bad).Should().Equal(new UnreadableRange(MiB, MiB));
        map.Ranges(AcquisitionMap.Untried).Should().Equal([new UnreadableRange(4 * MiB, 4 * MiB)], "a disk that dropped off proves nothing about those sectors");

        // Reconnected, with one block that is really bad.
        var r = await imager.ImageStreamAsync(new BadBlocksStream(data, [6]), job with { Resume = true });

        var expected = (byte[])data.Clone();
        Array.Clear(expected, 6 * MiB, MiB);
        (await File.ReadAllBytesAsync(At("image.dd"))).Should().Equal(expected);
        r.BadRanges.Should().Equal(new UnreadableRange(6 * MiB, MiB));
        r.Sha256.Should().Be(Sha256(expected));
    }

    [Fact]
    public async Task An_image_is_not_continued_from_another_source()
    {
        var data = EwfBuilder.Media(5 * MiB, seed: 1);
        var job = new ImageJob("disk", At("image.dd"), ImageFormat.Raw);
        var first = () => new InProcessImager().ImageStreamAsync(new EndsEarlyStream(data, 2 * MiB), job);
        await first.Should().ThrowAsync<AcquisitionAbortedException>();
        var before = await File.ReadAllBytesAsync(At("image.dd.partial"));
        var map = await File.ReadAllTextAsync(At("image.dd.map"));

        var sameSize = () => new InProcessImager().ImageStreamAsync(new MemoryStream(EwfBuilder.Media(5 * MiB, seed: 2)), job with { Resume = true });
        (await sameSize.Should().ThrowAsync<CannotResumeException>()).WithMessage("*another source*");
        var otherSize = () => new InProcessImager().ImageStreamAsync(new MemoryStream(EwfBuilder.Media(4 * MiB, seed: 1)), job with { Resume = true });
        (await otherSize.Should().ThrowAsync<CannotResumeException>()).WithMessage("*not the same source*");

        (await File.ReadAllBytesAsync(At("image.dd.partial"))).Should().Equal(before);
        (await File.ReadAllTextAsync(At("image.dd.map"))).Should().Be(map);
    }

    [Fact]
    public async Task A_disk_with_another_serial_number_is_not_the_same_disk()
    {
        var data = EwfBuilder.Media(4 * MiB);
        var layout = new FakeLayout([new DiskExtent("disk 9", 0, long.MaxValue)], [new DiskExtent("disk 1", 0, long.MaxValue)]);
        InProcessImager With(string serial) => new() { Layout = layout, Describe = p => new BlockDevice(p, "ACME 4", serial, data.Length, 512, 4096, "USB", true, true) };
        var job = new ImageJob(@"\\.\PhysicalDrive9", At("image.dd"), ImageFormat.Raw);

        var first = () => With("S-1").ImageStreamAsync(new EndsEarlyStream(data, 2 * MiB), job);
        await first.Should().ThrowAsync<AcquisitionAbortedException>();
        Log(At("image.dd.log.json")).GetProperty("source_device").GetProperty("serial").GetString().Should().Be("S-1");

        var other = () => With("S-2").ImageStreamAsync(new MemoryStream(data), job with { Resume = true });
        (await other.Should().ThrowAsync<CannotResumeException>()).WithMessage("*S-1*S-2*");
        (await With("S-1").ImageStreamAsync(new MemoryStream(data), job with { Resume = true })).Sha256.Should().Be(Sha256(data));
    }

    [Fact]
    public async Task Stopping_a_continued_image_never_deletes_it()
    {
        var data = EwfBuilder.Media(8 * MiB);
        var job = new ImageJob("disk", At("image.dd"), ImageFormat.Raw);
        var first = () => new InProcessImager().ImageStreamAsync(new EndsEarlyStream(data, 2 * MiB), job);
        await first.Should().ThrowAsync<AcquisitionAbortedException>();

        using var cts = new CancellationTokenSource();
        var second = () => new InProcessImager().ImageStreamAsync(new MemoryStream(data), job with { Resume = true },
            new InlineProgress(p => { if (p.BytesRead >= 5 * MiB) cts.Cancel(); }), cts.Token);
        await second.Should().ThrowAsync<OperationCanceledException>();

        var third = await new InProcessImager().ImageStreamAsync(new MemoryStream(data), job with { Resume = true });
        third.Sha256.Should().Be(Sha256(data));
        Log(At("image.dd.log.json")).GetProperty("earlier_attempts").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task A_crash_leaves_an_image_that_can_be_continued()
    {
        // The map is stored after the data it lists, but the file system can still lose the end
        // of the file: what the file no longer holds is read again.
        var data = EwfBuilder.Media(6 * MiB);
        var maps = new List<string>();
        var imager = new InProcessImager { CheckpointInterval = TimeSpan.Zero };
        var watch = new InlineProgress(p => { if (p.Phase == "reading" && File.Exists(At("a.dd.map"))) maps.Add(File.ReadAllText(At("a.dd.map"))); });
        await imager.ImageStreamAsync(new MemoryStream(data), new ImageJob("disk", At("a.dd"), ImageFormat.Raw), watch);
        var midway = maps.Select(AcquisitionMap.Parse).First(m => m.Ranges(AcquisitionMap.Done).Sum(r => r.Length) == 4 * MiB);

        await File.WriteAllBytesAsync(At("b.dd.partial"), data[..(3 * MiB + 100)]);
        midway.Save(At("b.dd.map"));
        var r = await imager.ImageStreamAsync(new MemoryStream(data), new ImageJob("disk", At("b.dd"), ImageFormat.Raw, Resume: true));

        r.Sha256.Should().Be(Sha256(data));
        (await File.ReadAllBytesAsync(At("b.dd"))).Should().Equal(data);
    }

    [Fact]
    public async Task Only_a_raw_image_with_its_map_can_be_continued()
    {
        await File.WriteAllBytesAsync(At("src.bin"), EwfBuilder.Media(4096));
        var ewf = () => new InProcessImager().ImageAsync(new ImageJob(At("src.bin"), At("x.E01"), ImageFormat.Ewf, Resume: true));
        await ewf.Should().ThrowAsync<NotSupportedException>();
        await File.WriteAllBytesAsync(At("x.dd.partial"), [1, 2, 3]);
        var noMap = () => new InProcessImager().ImageAsync(new ImageJob(At("src.bin"), At("x.dd"), ImageFormat.Raw, Resume: true));
        await noMap.Should().ThrowAsync<CannotResumeException>();
        (await File.ReadAllBytesAsync(At("x.dd.partial"))).Should().Equal(1, 2, 3);
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private static void HardLink(string link, string target)
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/H", link, target])
            : new ProcessStartInfo("ln", [target, link]);
        start.RedirectStandardOutput = true;
        using var p = Process.Start(start)!;
        p.WaitForExit();
        p.ExitCode.Should().Be(0);
    }
}

internal sealed class FakeLayout(IReadOnlyList<DiskExtent>? source, IReadOnlyList<DiskExtent>? output) : IDiskLayout
{
    public IReadOnlyList<DiskExtent>? OfDevice(string devicePath) => source;
    public IReadOnlyList<DiskExtent>? OfFile(string filePath) => output;
}

/// <summary>Base of the read-only fakes below.</summary>
internal abstract class FakeSource(long length) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get; set; }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public abstract override int Read(Span<byte> buffer);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Reports its full size and stops returning data before it, as a disk pulled from a dock can.</summary>
internal sealed class EndsEarlyStream(byte[] data, int end) : FakeSource(data.Length)
{
    public override int Read(Span<byte> buffer)
    {
        var n = (int)Math.Clamp(end - Position, 0, buffer.Length);
        data.AsSpan((int)Position, n).CopyTo(buffer);
        Position += n;
        return n;
    }
}

/// <summary>One sector whose reads end as cancelled, though nobody cancelled.</summary>
internal sealed class CancelledReadStream(byte[] data, long badSector) : FakeSource(data.Length)
{
    public override int Read(Span<byte> buffer)
    {
        var n = (int)Math.Min(buffer.Length, data.Length - Position);
        if (n > 0 && Position < badSector + 512 && Position + n > badSector)
        {
            throw new OperationCanceledException("The I/O operation has been aborted because of either a thread exit or an application request.");
        }
        data.AsSpan((int)Position, Math.Max(0, n)).CopyTo(buffer);
        Position += Math.Max(0, n);
        return Math.Max(0, n);
    }
}

/// <summary>Counts what is read from it.</summary>
internal sealed class CountingStream(byte[] data) : FakeSource(data.Length)
{
    public long BytesRead { get; private set; }

    public override int Read(Span<byte> buffer)
    {
        var n = (int)Math.Clamp(data.Length - Position, 0, buffer.Length);
        data.AsSpan((int)Position, n).CopyTo(buffer);
        Position += n;
        BytesRead += n;
        return n;
    }
}
