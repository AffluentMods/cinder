using System.Globalization;
using System.IO.Compression;
using System.Text;
using Cinder.Core.Evidence;
using Cinder.Filesystems;
using DiscUtils;
using DiscUtils.Partitions;
using FluentAssertions;
using Xunit;

namespace Cinder.Core.Tests;

/// <summary>
/// The walker against the second NTFS image (see <c>tools/ntfs-fixture-gen</c>): hidden files,
/// alternate data streams, forged times, deleted folders, a damaged record and a folder that
/// cannot be read. Everything here was once left out of the listing without a word.
/// </summary>
public sealed class WalkerNtfsRecordTests
{
    private static byte[] Fixture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "ntfs-walker-fixture-2.img.gz");
        using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        using var image = new MemoryStream();
        gz.CopyTo(image);
        return image.ToArray();
    }

    private static WalkResult Walk(byte[]? raw = null, WalkOptions? options = null) =>
        DiscUtilsWalker.Walk(new MemoryStream(raw ?? Fixture()), options);

    [Fact]
    public void Hidden_and_system_files_and_what_is_inside_hidden_folders_are_listed()
    {
        var paths = Walk().Entries.Where(e => !e.IsDeleted).Select(e => e.Path).ToList();

        paths.Should().Contain([@"\pagefile.sys", @"\Users\bob\AppData", @"\Users\bob\AppData\settings.ini", @"\System Volume Information"]);
        paths.Should().OnlyHaveUniqueItems();
        paths.Should().NotContain(p => p.StartsWith(@"\$") || p.StartsWith(@"\."), "NTFS's own metafiles are not listed");
    }

    [Fact]
    public void Alternate_data_streams_are_rows_of_their_own_even_when_the_file_record_overflowed()
    {
        var entries = Walk().Entries;

        var payload = entries.Single(e => e.Name == "invoice.pdf:payload.exe");
        payload.Path.Should().Be(@"\invoice.pdf:payload.exe");
        payload.Size.Should().Be(777);
        payload.Extras![DiscUtilsWalker.StreamKey].Should().Be("payload.exe");
        payload.Inode.Should().Be(entries.Single(e => e.Name == "invoice.pdf").Inode);
        entries.Single(e => e.Name == "invoice.pdf").Size.Should().Be(5000);
        entries.Should().ContainSingle(e => e.Name == "invoice.pdf:Zone.Identifier");

        entries.Where(e => e.Name.StartsWith("many.txt:stream-number-")).Select(e => e.Size)
            .Should().BeEquivalentTo(Enumerable.Range(100, 20).Select(i => (long)i));
        entries.Single(e => e.Name == "many.txt").Size.Should().Be(10);
    }

    [Fact]
    public void Hashing_reads_the_stream_and_not_the_file_it_hangs_on()
    {
        var entries = Walk(options: new WalkOptions(HashFiles: true)).Entries;

        entries.Single(e => e.Name == "invoice.pdf:payload.exe").Extras!["md5"]
            .Should().Be(Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(new byte[777])));
    }

    [Fact]
    public void Times_come_from_the_file_record_with_the_file_name_times_beside_them()
    {
        // The record says 2001; the copy in the folder index still says when the file was made.
        var e = Walk().Entries.Single(x => x.Name == "stomped.txt");

        var forged = new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.Zero).AddTicks(1234567);
        e.CreatedUtc.Should().Be(forged, "every one of the 100 ns ticks is kept");
        e.ModifiedUtc.Should().Be(forged);
        e.MetadataChangedUtc.Should().NotBeNull().And.BeAfter(forged);
        DateTimeOffset.Parse(e.Extras![DiscUtilsWalker.FileNameCreatedKey], CultureInfo.InvariantCulture).Year.Should().BeGreaterThan(2020);
    }

    [Fact]
    public void A_deleted_file_is_shown_in_the_folder_it_was_in_even_when_that_was_deleted_too()
    {
        var budget = Walk().Entries.Single(e => e.Name == "budget.xlsx");

        budget.Path.Should().Be(@"[deleted]\Users\bob\plans\budget.xlsx");
        budget.Size.Should().Be(3000, "the length comes from $DATA; the one in $FILE_NAME is rarely kept up to date");
    }

    [Fact]
    public void A_deleted_file_goes_by_its_real_name_and_not_by_a_longer_short_name()
    {
        var names = Walk().Entries.Where(e => e.IsDeleted).Select(e => e.Name).ToList();

        names.Should().Contain("a b.c").And.NotContain("AB~1.C");
    }

    [Fact]
    public void A_folder_whose_record_was_reused_is_not_given_as_the_deleted_files_folder()
    {
        // Two more reuses of the record of "plans": it is some other folder now.
        var raw = Fixture();
        var at = RecordNamed(raw, "plans");
        raw[at + 0x10] += 2;

        var budget = Walk(raw).Entries.Single(e => e.Name == "budget.xlsx");

        budget.Path.Should().Be(@"[deleted]\(unknown folder)\budget.xlsx");
        budget.Extras!["note"].Should().Contain("no longer known");
    }

    [Fact]
    public void Records_the_volume_never_used_are_not_called_damaged()
    {
        // Records 16 to 23 of this healthy volume are all zeros, as on any volume.
        using var gz = new GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "fixtures", "ntfs-walker-fixture.img.gz")), CompressionMode.Decompress);
        using var image = new MemoryStream();
        gz.CopyTo(image);

        Walk(image.ToArray()).Completeness.Count(ScanGapKind.Damaged).Should().Be(0);
    }

    [Fact]
    public void A_damaged_record_costs_one_file_its_details_and_no_deleted_files()
    {
        // The enumeration this replaced stopped at the damaged record, so every deleted file
        // with a higher record number was lost.
        var r = Walk();

        r.DeletedRecoveryError.Should().BeNull();
        r.Entries.Count(e => e.IsDeleted).Should().Be(3);
        r.Entries.Single(e => e.Name == "broken.txt").Size.Should().Be(33, "the folder index still has it");
        r.Completeness.Count(ScanGapKind.Damaged).Should().BeGreaterThan(0);
        r.Completeness.Examples.Should().Contain(g => g.What.Contains("broken.txt"));
    }

    [Fact]
    public void A_folder_that_cannot_be_read_is_marked_on_its_row_and_recorded()
    {
        var raw = Fixture();
        var inner = Encoding.Unicode.GetBytes("inner30.dat");
        for (var i = 0; i + 4096 <= raw.Length; i += 4096)
        {
            if (raw.AsSpan(i, 4).SequenceEqual("INDX"u8) && raw.AsSpan(i, 4096).IndexOf(inner) >= 0)
            {
                raw[i] = (byte)'X';
            }
        }

        var r = Walk(raw);

        r.Entries.Single(e => e.Name == "crowded").Extras![DiscUtilsWalker.NotDescendedKey].Should().Contain("could not be read");
        r.Completeness.Examples.Where(g => g.Kind == ScanGapKind.UnreadFolder).Select(g => g.What).Should().Contain(@"\crowded");
        r.Entries.Should().Contain(e => e.Name == "settings.ini", "the other folders are still walked");
    }

    [Fact]
    public void Reading_on_past_a_limit_gives_every_entry_exactly_once()
    {
        var all = Walk().Entries.Select(e => e.Path).ToList();

        var paged = new List<string>();
        WalkResult page;
        var n = 0;
        do
        {
            page = Walk(options: new WalkOptions(MaxEntries: 7, MaxDeletedEntries: 2, SkipEntries: n * 7, SkipDeletedEntries: n * 2));
            paged.AddRange(page.Entries.Select(e => e.Path));
            n++;
        }
        while ((page.MoreEntries || page.DeletedTruncated) && n < 100);

        paged.Should().BeEquivalentTo(all);
        n.Should().BeInRange(10, 40);
    }

    // ---------------------------------------------------------------- Whole disks

    /// <summary>An MBR disk with the given volumes on it, one partition each.</summary>
    private static MemoryStream Disk(params byte[][] volumes)
    {
        const int gap = 1 << 20;
        var total = gap + volumes.Sum(v => v.Length + gap);
        var ms = new MemoryStream(new byte[total]);
        var table = BiosPartitionTable.Initialize(ms, Geometry.FromCapacity(total));
        long at = gap;
        foreach (var v in volumes)
        {
            table.CreatePrimaryBySector(at / 512, (at + v.Length) / 512 - 1, BiosPartitionTypes.Ntfs, false);
            ms.Position = at;
            ms.Write(v);
            at += v.Length + gap;
        }
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void A_partition_cinder_cannot_read_is_reported_and_the_others_are_still_listed()
    {
        var bitlocker = new byte[2 << 20];
        "-FVE-FS-"u8.CopyTo(bitlocker.AsSpan(3));
        var blank = new byte[2 << 20];

        var r = DiscUtilsWalker.Walk(Disk(bitlocker, blank, Fixture()));

        r.Entries.Should().Contain(e => e.Path.EndsWith(@"]\invoice.pdf") && e.Path.StartsWith("[part "));
        r.Completeness.Count(ScanGapKind.UnreadVolume).Should().Be(1, "a blank partition holds nothing to miss");
        r.Completeness.Describe().Should().Contain("1 volume could not be read");
        r.Completeness.Examples.Single(g => g.Kind == ScanGapKind.UnreadVolume).Reason.Should().Contain("BitLocker");
    }

    [Fact]
    public void A_partition_that_will_not_open_is_reported_and_does_not_stop_the_rest()
    {
        var completeness = new ScanCompleteness();
        var visited = new List<string>();

        EvidenceVolumes.VisitEach(
            [("[part 1]", () => throw new IOException("past the end of the image")), ("[part 2]", () => new MemoryStream(new byte[4096]))],
            (_, label) => { visited.Add(label); return true; },
            completeness, onlyNtfs: false, keepGoing: null, CancellationToken.None);

        visited.Should().Equal("[part 2]");
        completeness.Examples.Should().ContainSingle().Which.Should().Be(new ScanGap(ScanGapKind.UnreadVolume, "[part 1]", "past the end of the image"));
    }

    [Fact]
    public void A_recognised_volume_that_breaks_is_reported_as_damaged_and_not_as_absent()
    {
        var raw = Fixture();
        raw.AsSpan(512).Clear();   // the boot sector still says NTFS; nothing else does

        var r = Walk(raw);

        r.Entries.Should().BeEmpty();
        r.Completeness.Examples.Should().ContainSingle(g => g.Kind == ScanGapKind.UnreadVolume).Which.Reason.Should().StartWith("its NTFS file system is damaged");
    }

    [Fact]
    public void A_virtual_disk_without_a_partition_table_is_walked_as_one_volume()
    {
        var fixture = Fixture();
        var file = new MemoryStream();
        using (var vhd = DiscUtils.Vhd.Disk.InitializeDynamic(file, DiscUtils.Streams.Ownership.None, fixture.Length))
        {
            vhd.Content.Write(fixture, 0, fixture.Length);
        }
        file.Position = 0;
        using var disk = new DiscUtils.Vhd.Disk(file, DiscUtils.Streams.Ownership.None);
        disk.Partitions.Should().BeNull("this is the case that used to end in a null reference");

        DiscUtilsWalker.WalkDisk(disk).Entries.Should().Contain(e => e.Path == @"\invoice.pdf");
    }

    /// <summary>Offset of the MFT record whose $FILE_NAME is <paramref name="name"/>.</summary>
    private static int RecordNamed(byte[] raw, string name)
    {
        var needle = Encoding.Unicode.GetBytes(name);
        for (var i = 0; i + 1024 <= raw.Length; i += 1024)
        {
            if (raw.AsSpan(i, 4).SequenceEqual("FILE"u8))
            {
                var at = raw.AsSpan(i, 1024).IndexOf(needle);
                if (at > 2 && raw[i + at - 2] == name.Length)
                {
                    return i;
                }
            }
        }
        throw new InvalidOperationException($"no MFT record for {name}");
    }
}
