using Cinder.App.Services;
using Cinder.App.ViewModels;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using Cinder.Imaging;
using Cinder.Native;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.App.Tests;

/// <summary>
/// The Acquire screens over fakes: no disk is listed, nothing is mounted, and the snapshots of
/// this computer are not asked for.
/// </summary>
[Collection(ActiveCaseCollection.Name)]
public sealed class AcquireToolTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-acquire").FullName;

    public AcquireToolTests() => ActiveCaseContext.Set(null);

    public void Dispose()
    {
        ActiveCaseContext.Set(null);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string At(string name) => Path.Combine(_dir, name);

    private string Source(int bytes = 3 << 20)
    {
        var data = new byte[bytes];
        new Random(3).NextBytes(data);
        File.WriteAllBytes(At("source.bin"), data);
        return At("source.bin");
    }

    private async Task<(CaseSession Session, CaseStore Store)> CaseAsync(string name)
    {
        var path = At(name + ".cinder");
        var store = new CaseStore(path);
        var c = await new CaseService(store, new CustodyLog(store)).CreateAsync(name, "examiner", null);
        return (new CaseSession(c.Id, name, "examiner", path, DateTimeOffset.UtcNow), store);
    }

    private static async Task<List<CustodyEntry>> EntriesAsync((CaseSession Session, CaseStore Store) c) =>
        [.. await new CustodyLog(c.Store).ListAsync(c.Session.Id)];

    // ---- imager -----------------------------------------------------------------------------------

    [Fact]
    public async Task Drives_are_listed_with_what_identifies_them_and_fill_in_the_source()
    {
        var tool = new ImagerTool
        {
            ListDrives = () =>
            [
                new BlockDevice(@"\\.\PhysicalDrive0", "Fast SSD", "S1", 1_000_000_000_000, 512, 4096, "NVMe", false, false, IsSystemDisk: true),
                new BlockDevice(@"\\.\PhysicalDrive3", "Old Disk", "WD-42", 500_000_000_000, 512, 512, "USB", true, true),
                new BlockDevice(@"\\.\PhysicalDrive4", null, null, null, null, null, null, null, null),
            ],
        };
        tool.Drives.Should().BeEmpty("nothing is asked before the examiner asks");
        await tool.RefreshDrivesCommand.ExecuteAsync(null);

        tool.Drives.Should().HaveCount(3);
        tool.Drives[0].Detail.Should().Contain("SYSTEM DISK");
        tool.Drives[1].Title.Should().Contain("Old Disk").And.Contain("500 GB");
        tool.Drives[1].Detail.Should().Contain("WD-42").And.Contain("USB");
        tool.Drives[2].Detail.Should().Contain("not reported");

        tool.SelectedDrive = tool.Drives[1];
        tool.Source.Should().Be(@"\\.\PhysicalDrive3");
        tool.DriveNote.Should().Contain("does not prove");
        tool.SelectedDrive = tool.Drives[0];
        tool.DriveNote.Should().StartWith("WARNING");
    }

    [Fact]
    public async Task Drives_that_cannot_be_listed_leave_the_field_usable()
    {
        var tool = new ImagerTool { ListDrives = () => throw new IOException("no answer"), Source = "/dev/sdb" };
        await tool.RefreshDrivesCommand.ExecuteAsync(null);
        tool.DriveNote.Should().Contain("no answer").And.Contain("Type the device name");
        tool.Source.Should().Be("/dev/sdb");
    }

    [Fact]
    public void The_output_name_follows_the_format()
    {
        var tool = new ImagerTool { Output = At("image.dd"), Format = "E01" };
        tool.Output.Should().Be(At("image.E01"));
        tool.Format = "Raw";
        tool.Output.Should().Be(At("image.dd"));
        tool.Output = At("exhibit.bin");
        tool.Format = "AFF4";
        tool.Output.Should().Be(At("exhibit.bin"), "a name of the examiner's own is left alone");

        var convert = new ConvertTool { Output = At("out.dd"), Format = "VHDX" };
        convert.Output.Should().Be(At("out.vhdx"));
    }

    [Theory]
    [InlineData(true, "Output check: passed.")]
    [InlineData(false, null)]
    public async Task A_finished_image_is_read_back_when_asked(bool verify, string? expected)
    {
        var tool = new ImagerTool { Source = Source(), Output = At("image.E01"), Format = "E01", VerifyAfter = verify };
        await tool.StartCommand.ExecuteAsync(null);
        tool.StatusLine.Should().StartWith("Image complete:");
        if (expected is not null) tool.StatusLine.Should().Contain(expected);
        else tool.StatusLine.Should().NotContain("Output check");
    }

    [Fact]
    public async Task An_image_is_never_written_over_its_source()
    {
        var source = Source();
        var before = File.ReadAllBytes(source);
        var tool = new ImagerTool { Source = source, Output = source, Overwrite = true };
        await tool.StartCommand.ExecuteAsync(null);
        tool.StatusLine.Should().StartWith("Not started:").And.Contain("source");
        File.ReadAllBytes(source).Should().Equal(before);
    }

    [Fact]
    public async Task Refusals_say_why_without_program_terms()
    {
        var tool = new ImagerTool { Source = Source(), Format = "E01", Output = At("image.bin") };
        await tool.StartCommand.ExecuteAsync(null);
        tool.StatusLine.Should().StartWith("Not started:").And.Contain(".E01").And.NotContain("Parameter");

        File.WriteAllBytes(At("vm.vmdk"), [.. "KDMV"u8, .. new byte[4096]]);
        tool = new ImagerTool { Source = At("vm.vmdk"), Output = At("vm.dd") };
        await tool.StartCommand.ExecuteAsync(null);
        tool.StatusLine.Should().StartWith("Not started:").And.Contain("VMDK");
        File.Exists(At("vm.dd")).Should().BeFalse();

        tool = new ImagerTool { Source = At("missing.dd"), Output = At("x.dd") };
        await tool.StartCommand.ExecuteAsync(null);
        tool.StatusLine.Should().Contain("No image was made.").And.NotContain(".partial");
    }

    [Fact]
    public async Task An_unfinished_raw_image_can_be_continued()
    {
        var source = Source(4 << 20);
        var output = At("image.dd");
        await using (var dying = new DyingDisk(File.ReadAllBytes(source), goodBytes: 2 << 20))
        {
            var act = () => new InProcessImager { MaxConsecutiveFailedBlocks = 1 }
                .ImageStreamAsync(dying, new ImageJob(source, output, ImageFormat.Raw, ReadErrorRetries: 0));
            await act.Should().ThrowAsync<AcquisitionAbortedException>();
        }
        var c = await CaseAsync("resume");
        ActiveCaseContext.Set(c.Session);

        var tool = new ImagerTool { Source = source, Output = output };
        tool.CanContinue.Should().BeTrue();
        await tool.StartCommand.ExecuteAsync(null);
        tool.StatusLine.Should().StartWith("Not started:", "starting again never replaces what a dying disk gave");

        await tool.StartCommand.ExecuteAsync(ImagerTool.Continue);
        tool.StatusLine.Should().StartWith("Image complete:").And.NotContain("WARNING");
        tool.CanContinue.Should().BeFalse();
        File.ReadAllBytes(output).Should().Equal(File.ReadAllBytes(source));
        (await EntriesAsync(c)).Should().ContainSingle(e => e.Action == CustodyAction.EvidenceImaged)
            .Which.DetailsJson.Should().Contain("\"Continued\":true");
    }

    [Fact]
    public async Task The_remains_of_an_earlier_run_are_not_logged_as_the_work_of_this_one()
    {
        var c = await CaseAsync("remains");
        ActiveCaseContext.Set(c.Session);
        File.WriteAllText(At("image.dd.partial"), "from last week");
        File.SetLastWriteTimeUtc(At("image.dd.partial"), DateTime.UtcNow.AddDays(-7));

        var tool = new ImagerTool { Source = At("missing.dd"), Output = At("image.dd") };
        await tool.StartCommand.ExecuteAsync(null);

        tool.StatusLine.Should().StartWith("Failed:").And.Contain("There is an unfinished image");
        (await EntriesAsync(c)).Should().NotContain(e => e.Action == CustodyAction.EvidenceImaged);
    }

    // ---- verify ------------------------------------------------------------------------------------

    [Fact]
    public async Task Verify_keeps_its_verdict_and_logs_it()
    {
        var c = await CaseAsync("verify");
        ActiveCaseContext.Set(c.Session);
        var image = Source();
        var tool = new VerifyTool();
        await tool.VerifyAsync(image, CancellationToken.None);
        tool.StatusLine.Should().StartWith("Cannot be verified:");
        tool.ResultText.Should().Contain("Computed SHA-256");

        File.WriteAllText(image + ".sha256", new string('0', 64));
        await tool.VerifyAsync(image, CancellationToken.None);
        await Task.Delay(50);   // late progress reports must not replace the verdict
        tool.StatusLine.Should().StartWith("VERIFICATION FAILED:");
        (await EntriesAsync(c)).Last().DetailsJson.Should().Contain("\"Verdict\":\"failed\"");

        await tool.VerifyAsync(image, new CancellationToken(true));
        tool.StatusLine.Should().StartWith("Stopped").And.Contain("Nothing was verified");
        tool.ResultText.Should().BeNull();
    }

    // ---- convert -----------------------------------------------------------------------------------

    [Fact]
    public void A_conversion_whose_check_was_stopped_is_a_finished_file_that_is_unchecked()
    {
        var image = new ImageJobResult("out.dd", 512, "m", "s", "h", null, 0, TimeSpan.Zero, SourceLength: 512,
            OutputCheck: new OutputCheck(OutputCheckStatus.Stopped));
        var text = string.Join("\n", ConvertTool.Report(
            new ImageConverter.ConversionResult(image, "m", null, 0, null, true, SourceWarnings: ["a segment is missing"]), "out.dd", ImageFormat.Raw));
        text.Should().StartWith("Converted:").And.Contain("Output check: stopped").And.Contain("WARNING, source: a segment is missing").And.NotContain("deleted");
    }

    // ---- mount -------------------------------------------------------------------------------------

    [Fact]
    public async Task An_unmount_is_logged_to_the_case_the_image_was_mounted_under()
    {
        var first = await CaseAsync("first");
        var second = await CaseAsync("second");
        var mounter = new FakeMounter();
        var tool = new MountTool { CreateMounter = () => mounter };

        ActiveCaseContext.Set(first.Session);
        await tool.MountAsync("disk.vhdx", CancellationToken.None);
        tool.MountedAt.Should().Be(@"X:\" + Environment.NewLine + @"Y:\");

        ActiveCaseContext.Set(second.Session);
        mounter.Busy = true;
        await tool.UnmountCommand.ExecuteAsync(null);
        tool.StatusLine.Should().StartWith("Could not unmount");
        tool.IsMounted.Should().BeTrue("it still is");

        mounter.Busy = false;
        await tool.UnmountCommand.ExecuteAsync(null);
        tool.IsMounted.Should().BeFalse();
        (await EntriesAsync(first)).Select(e => e.Action).Should().EndWith([CustodyAction.EvidenceMounted, CustodyAction.EvidenceUnmounted]);
        (await EntriesAsync(second)).Should().NotContain(e => e.Action == CustodyAction.EvidenceUnmounted);
    }

    private sealed class FakeMounter : IImageMounter
    {
        public bool Busy { get; set; }

        public Task<MountedImage> MountReadOnlyAsync(string imagePath, CancellationToken ct = default) =>
            Task.FromResult(new MountedImage(imagePath, @"X:\", "fake", DateTimeOffset.UtcNow) { MountPoints = [@"X:\", @"Y:\"] });

        public Task UnmountAsync(MountedImage handle, CancellationToken ct = default) =>
            Busy ? throw new InvalidOperationException("in use.") : Task.CompletedTask;
    }

    // ---- snapshots ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_snapshot_list_says_when_it_may_be_incomplete()
    {
        var tool = new ShadowCopyTool { CreateEnumerator = () => new FakeSnapshots([], ["lvs failed."]) };
        await tool.RefreshCommand.ExecuteAsync(null);
        tool.StatusLine.Should().Contain("No snapshots were found").And.Contain("may be incomplete: lvs failed.");
        tool.EmptyTitle.Should().NotBe("No snapshots found");

        tool = new ShadowCopyTool { CreateEnumerator = () => new FakeSnapshots(null, []) };
        await tool.RefreshCommand.ExecuteAsync(null);
        tool.StatusLine.Should().Contain("Administrator");
        tool.EmptyTitle.Should().Be("Could not list snapshots");

        tool = new ShadowCopyTool { CreateEnumerator = () => new FakeSnapshots([new ShadowCopy("a", "C:\\", null, null, "dev")], []) };
        await tool.RefreshCommand.ExecuteAsync(null);
        tool.StatusLine.Should().Be("1 snapshot found.");
    }

    private sealed class FakeSnapshots(IReadOnlyList<ShadowCopy>? found, IReadOnlyList<string> problems) : IShadowCopyEnumerator
    {
        public IReadOnlyList<string> Problems => problems;
        public IReadOnlyList<ShadowCopy> Enumerate() => found ?? throw new UnauthorizedAccessException("Start Cinder as Administrator.");
    }

    /// <summary>A disk that stops answering after a number of bytes.</summary>
    private sealed class DyingDisk(byte[] data, long goodBytes) : MemoryStream(data, writable: false)
    {
        private readonly byte[] _data = data;

        public override int Read(Span<byte> buffer)
        {
            if (Position + buffer.Length > goodBytes)
            {
                throw new IOException("gone");
            }
            _data.AsSpan((int)Position, buffer.Length).CopyTo(buffer);
            Position += buffer.Length;
            return buffer.Length;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(Read(buffer.Span));
    }
}
