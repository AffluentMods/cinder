using System.Buffers.Binary;
using System.Text;
using Cinder.App.Services;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Export;
using Cinder.Search;
using DiscUtils;
using DiscUtils.Partitions;
using FluentAssertions;
using Xunit;

namespace Cinder.App.Tests;

/// <summary>
/// The rows past a limit, and the partitions that could not be read: the two ways the NTFS tools
/// could show part of the evidence as if it were all of it.
/// </summary>
public sealed class NtfsJournalToolTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-journal-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static readonly DateTimeOffset T0 = new DateTimeOffset(2026, 4, 5, 6, 7, 8, TimeSpan.Zero).AddTicks(1234567);

    /// <summary>One USN_RECORD_V2 per number.</summary>
    private static byte[] Journal(int count)
    {
        var ms = new MemoryStream();
        for (var i = 0; i < count; i++)
        {
            var name = Encoding.Unicode.GetBytes($"f{i:D4}.txt");
            var r = new byte[(60 + name.Length + 7) & ~7];
            BinaryPrimitives.WriteInt32LittleEndian(r, r.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(4), 2);
            BinaryPrimitives.WriteInt64LittleEndian(r.AsSpan(8), 100 + i);
            BinaryPrimitives.WriteInt64LittleEndian(r.AsSpan(16), 5);
            BinaryPrimitives.WriteInt64LittleEndian(r.AsSpan(24), i);
            BinaryPrimitives.WriteInt64LittleEndian(r.AsSpan(32), T0.AddSeconds(i).ToFileTime());
            BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(40), 0x100);
            BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(56), (ushort)name.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(58), 60);
            name.CopyTo(r, 60);
            ms.Write(r);
        }
        return ms.ToArray();
    }

    private string WriteFile(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static List<string?> Column(SidecarToolViewModel tool, string name) =>
        tool.Rows.Select(r => TabularExporter.ToDictionary(r)[name]).ToList();

    [Fact]
    public async Task Rows_past_the_limit_are_reached_with_next_and_the_banner_says_which_are_shown()
    {
        var tool = new UsnJournalTool { PageRows = 4 };
        await tool.LoadEvidenceCommand.ExecuteAsync(WriteFile("$J", Journal(10)));

        Column(tool, "FileName").Should().Equal("f0000.txt", "f0001.txt", "f0002.txt", "f0003.txt");
        tool.IsTruncated.Should().BeTrue();
        tool.TruncationNotice.Should().Contain("Showing rows 1 to 4").And.Contain("Next rows");
        tool.Pager.PreviousCommand.CanExecute(null).Should().BeFalse();

        await tool.Pager.NextCommand.ExecuteAsync(null);
        await tool.Pager.NextCommand.ExecuteAsync(null);

        Column(tool, "FileName").Should().Equal("f0008.txt", "f0009.txt");
        tool.Pager.NextCommand.CanExecute(null).Should().BeFalse();
        tool.IsTruncated.Should().BeTrue("the last page is not the whole journal either");
        tool.TruncationNotice.Should().Contain("Showing rows 9 to 10");

        await tool.Pager.PreviousCommand.ExecuteAsync(null);
        Column(tool, "FileName")[0].Should().Be("f0004.txt");
    }

    [Fact]
    public async Task Another_file_starts_at_its_first_page_and_one_that_fits_has_no_banner()
    {
        var tool = new UsnJournalTool { PageRows = 4 };
        await tool.LoadEvidenceCommand.ExecuteAsync(WriteFile("$J", Journal(10)));
        await tool.Pager.NextCommand.ExecuteAsync(null);

        await tool.LoadEvidenceCommand.ExecuteAsync(WriteFile("other$J", Journal(4)));

        Column(tool, "FileName")[0].Should().Be("f0000.txt");
        tool.IsTruncated.Should().BeFalse("exactly a page of rows is all of them");
        tool.Pager.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task Times_keep_every_decimal()
    {
        var tool = new UsnJournalTool();
        await tool.LoadEvidenceCommand.ExecuteAsync(WriteFile("$J", Journal(1)));

        Column(tool, "Timestamp").Should().Equal("2026-04-05 06:07:08.1234567Z");
    }

    [Fact]
    public async Task Damage_in_a_journal_is_in_the_banner()
    {
        var tool = new UsnJournalTool();
        await tool.LoadEvidenceCommand.ExecuteAsync(WriteFile("$J", [.. Journal(2), .. Enumerable.Repeat((byte)0xEE, 64), .. Journal(1)]));

        tool.Rows.Should().HaveCount(3);
        tool.IsTruncated.Should().BeTrue();
        tool.TruncationNotice.Should().Contain("1 damaged part was skipped");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_encrypted_partition_is_named_instead_of_no_journal_was_found(bool logFile)
    {
        const int size = 4 << 20;
        var ms = new MemoryStream(new byte[size]);
        BiosPartitionTable.Initialize(ms, Geometry.FromCapacity(size)).CreatePrimaryBySector(2048, 6143, BiosPartitionTypes.Ntfs, false);
        ms.Position = (1 << 20) + 3;
        ms.Write("-FVE-FS-"u8);

        SidecarToolViewModel tool = logFile ? new LogFileTool() : new UsnJournalTool();
        await tool.LoadEvidenceCommand.ExecuteAsync(WriteFile("disk.dd", ms.ToArray()));

        tool.ErrorMessage.Should().Contain("[part 2,048]").And.Contain("BitLocker");
    }

    // ---------------------------------------------------------------- The timeline's own limit

    [Fact]
    public void A_journal_too_long_for_the_timeline_keeps_its_newest_records_and_counts_the_rest()
    {
        var timeline = new SuperTimeline();
        var stats = new IngestStats();

        TimelineIngester.IngestUsnJournal(timeline, WriteFile("$J", Journal(10)), stats, CancellationToken.None, cap: 3);
        timeline.Sort();

        timeline.Range(DateTimeOffset.MinValue, DateTimeOffset.MaxValue).Select(e => e.Timestamp)
            .Should().Equal(T0.AddSeconds(7), T0.AddSeconds(8), T0.AddSeconds(9));
        stats.Usn.Should().Be(3);
        stats.Skipped.Should().Be(7);
        stats.LastSkipReason.Should().Contain("newest 3");
    }
}
