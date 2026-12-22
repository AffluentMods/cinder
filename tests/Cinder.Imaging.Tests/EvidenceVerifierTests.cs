using System.Security.Cryptography;
using FluentAssertions;
using Xunit;

namespace Cinder.Imaging.Tests;

/// <summary>Verifying: three outcomes that must never be mixed up, and the warnings that go with them.</summary>
public sealed class EvidenceVerifierTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-verify").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string At(string name) => Path.Combine(_dir, name);

    private string Raw(string name, int bytes = 300 * 1024)
    {
        var data = new byte[bytes];
        new Random(5).NextBytes(data);
        File.WriteAllBytes(At(name), data);
        return At(name);
    }

    private static string Sha256Of(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    [Theory]
    [InlineData(ImageFormat.Raw, "raw")]
    [InlineData(ImageFormat.Ewf, "ewf")]
    [InlineData(ImageFormat.Aff4, "aff4")]
    [InlineData(ImageFormat.Vhd, "vhd")]
    [InlineData(ImageFormat.Vhdx, "vhdx")]
    public async Task An_image_made_here_verifies(ImageFormat format, string container)
    {
        var source = Raw("source.bin", 2 << 20);
        var output = At("image" + format.DefaultExtension());
        await new InProcessImager().ImageAsync(new ImageJob(source, output, format));

        var r = await EvidenceVerifier.VerifyAsync(output);
        r.Verdict.Should().Be(ImageVerdict.Verified);
        r.Container.Should().Be(container);
        r.Sha256.Should().Be(Sha256Of(source));
        r.BytesRead.Should().Be(2 << 20);
        r.Warnings.Should().BeEmpty();
        ImagingText.Verdict(r).Should().ContainSingle().Which.Should().StartWith("Verified:");
    }

    [Fact]
    public async Task No_reference_is_neither_a_pass_nor_a_failure()
    {
        var r = await EvidenceVerifier.VerifyAsync(Raw("alone.dd"));
        r.Verdict.Should().Be(ImageVerdict.Unverifiable);
        ImagingText.Verdict(r)[0].Should().StartWith("Cannot be verified:");
    }

    [Theory]
    [InlineData("disk.dd.sha256", "{0}\n")]
    [InlineData("disk.sha256", "{0}  disk.dd\n")]
    [InlineData("SHA256SUMS", "0000000000000000000000000000000000000000000000000000000000000000  other\n{0} *disk.dd\n")]
    public async Task A_hash_beside_a_raw_image_is_the_reference(string file, string content)
    {
        var image = Raw("disk.dd");
        File.WriteAllText(At(file), string.Format(null, content, Sha256Of(image)));
        (await EvidenceVerifier.VerifyAsync(image)).Verdict.Should().Be(ImageVerdict.Verified);

        using (var f = File.OpenWrite(image)) { f.Position = 1000; f.WriteByte(1); f.WriteByte(2); }
        var changed = await EvidenceVerifier.VerifyAsync(image);
        changed.Verdict.Should().Be(ImageVerdict.Failed);
        changed.ReferenceSource.Should().Be(file);
        ImagingText.Verdict(changed)[0].Should().StartWith("VERIFICATION FAILED:");
    }

    [Fact]
    public async Task A_list_of_hashes_can_name_a_file_with_spaces()
    {
        var image = Raw("the suspect disk.dd");
        File.WriteAllText(At("SHA256SUMS"), $"{Sha256Of(image)}  the suspect disk.dd\n");
        (await EvidenceVerifier.VerifyAsync(image)).Verdict.Should().Be(ImageVerdict.Verified);
    }

    [Fact]
    public async Task A_hash_file_without_a_hash_is_mentioned()
    {
        var image = Raw("disk.dd");
        File.WriteAllText(At("disk.dd.sha256"), "");
        var r = await EvidenceVerifier.VerifyAsync(image);
        r.Verdict.Should().Be(ImageVerdict.Unverifiable);
        r.Warnings.Should().ContainSingle().Which.Should().Contain("disk.dd.sha256");
    }

    [Fact]
    public async Task A_split_raw_image_is_read_whole()
    {
        var whole = File.ReadAllBytes(Raw("whole.bin", 3 * 65536));
        File.Delete(At("whole.bin"));
        for (var i = 0; i < 3; i++)
        {
            File.WriteAllBytes(At($"disk.00{i + 1}"), whole[(i * 65536)..((i + 1) * 65536)]);
        }
        File.WriteAllText(At("disk.sha256"), Convert.ToHexStringLower(SHA256.HashData(whole)));
        var r = await EvidenceVerifier.VerifyAsync(At("disk.001"));
        r.Verdict.Should().Be(ImageVerdict.Verified);
        r.BytesRead.Should().Be(whole.Length);
        r.Description.Should().Contain("3 pieces");
    }

    [Fact]
    public async Task An_image_that_cannot_be_read_as_a_disk_is_refused()
    {
        File.WriteAllBytes(At("vm.vmdk"), [.. "KDMV"u8, .. new byte[4096]]);
        File.WriteAllText(At("vm.vmdk.sha256"), Sha256Of(At("vm.vmdk")));
        var act = () => EvidenceVerifier.VerifyAsync(At("vm.vmdk"));
        await act.Should().ThrowAsync<UnsupportedImageException>("a match over container bytes says nothing about the disk");
    }

    [Fact]
    public async Task Bad_areas_of_the_acquisition_are_reported_with_a_pass()
    {
        // The hashes match, and the image still holds filler where the drive could not be read.
        var data = File.ReadAllBytes(Raw("source.bin", 1 << 20));
        var output = At("bad.E01");
        await new InProcessImager().ImageStreamAsync(new OneBadSector(data, 4096 * 3), new ImageJob("fake", output, ImageFormat.Ewf, ReadErrorRetries: 0));
        var r = await EvidenceVerifier.VerifyAsync(output);
        r.Verdict.Should().Be(ImageVerdict.Verified);
        r.Warnings.Should().ContainSingle().Which.Should().Contain("could not read 1 area").And.Contain("512 bytes");
    }

    [Fact]
    public async Task Reading_happens_off_the_calling_thread()
    {
        var output = At("image.aff4");
        await new InProcessImager().ImageAsync(new ImageJob(Raw("source.bin", 1 << 20), output, ImageFormat.Aff4));
        var reported = new List<int>();
        Task<ImageVerification>? running = null;
        // A thread of its own, standing in for the UI thread: never reused by the thread pool.
        var ui = new Thread(() =>
        {
            running = EvidenceVerifier.VerifyAsync(output, new Recorder(reported));
            running.Wait();
        });
        ui.Start();
        ui.Join();
        (await running!).Verdict.Should().Be(ImageVerdict.Verified);
        reported.Should().NotBeEmpty().And.NotContain(ui.ManagedThreadId);
    }

    [Fact]
    public void Progress_says_how_far_how_fast_and_how_long()
    {
        ImagingText.Progress(new ImageJobProgress(250_000_000_000, 1_000_000_000_000, 100_000_000, 3, "reading"))
            .Should().EndWith("100 MB/s, about 2 h 5 min left, 3 unreadable sectors").And.Contain("25");
        ImagingText.Progress(new ImageJobProgress(1000, null, 0, 0, "reading")).Should().Be($"{1000:N0} bytes");
        ImagingText.Percent(new ImageJobProgress(1000, null, 0, 0, "reading")).Should().BeNull();
    }

    private sealed class Recorder(List<int> threads) : IProgress<ImageJobProgress>
    {
        public void Report(ImageJobProgress value) => threads.Add(Environment.CurrentManagedThreadId);
    }

    /// <summary>A disk on which one sector cannot be read.</summary>
    private sealed class OneBadSector(byte[] data, long bad) : MemoryStream(data, writable: false)
    {
        private readonly byte[] _data = data;

        public override int Read(Span<byte> buffer)
        {
            if (Position <= bad && Position + buffer.Length > bad)
            {
                throw new IOException("bad sector");
            }
            var n = (int)Math.Min(buffer.Length, _data.Length - Position);
            _data.AsSpan((int)Position, n).CopyTo(buffer);
            Position += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(Read(buffer.Span));
    }
}
