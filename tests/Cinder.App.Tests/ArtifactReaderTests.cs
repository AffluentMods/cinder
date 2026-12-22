using System.Buffers.Binary;
using System.Text;
using Cinder.App.Services;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Evidence;
using Cinder.Core.Export;
using Cinder.Search;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.App.Tests;

/// <summary>Readers shared by the tools and the timeline: what they skip, cut or cannot place is said.</summary>
public sealed class ArtifactReaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-art-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static Task<ParseResult> LoadAsync(SidecarToolViewModel tool, string path) => Task.Run(async () =>
    {
        await tool.LoadEvidenceCommand.ExecuteAsync(path);
        return new ParseResult([.. tool.Rows], tool.IsTruncated, Completeness: tool.Completeness, Note: tool.ErrorMessage ?? tool.StatusLine);
    });

    // ------------------------------------------------------------------ shortcuts

    /// <summary>The smallest shell link: a header with no times set.</summary>
    private static byte[] Shortcut(DateTimeOffset? modified = null)
    {
        var b = new byte[80];
        BinaryPrimitives.WriteInt32LittleEndian(b, 0x4C);
        new Guid("00021401-0000-0000-C000-000000000046").TryWriteBytes(b.AsSpan(4));
        if (modified is { } m)
        {
            BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(44), m.ToFileTime());
        }
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(60), 1);
        return b;
    }

    [Fact]
    public async Task Unset_shortcut_times_are_not_events_in_1601_Async()
    {
        var when = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);
        File.WriteAllBytes(Path.Combine(_dir, "a.lnk"), Shortcut(when));
        var timeline = new SuperTimeline();

        var stats = await TimelineIngester.IngestAsync(timeline, _dir);

        stats.Errors.Should().Be(0, stats.LastError);
        timeline.Range(DateTimeOffset.MinValue, DateTimeOffset.MaxValue).Should().ContainSingle().Which.Timestamp.Should().Be(when);
    }

    // ------------------------------------------------------------------ walking

    [Fact]
    public async Task A_link_in_the_evidence_is_not_followed_out_of_it_Async()
    {
        var evidence = Directory.CreateDirectory(Path.Combine(_dir, "evidence")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "mine.eml"), "From: me@x.test\r\nDate: Tue, 3 Jun 2025 10:00:00 +0000\r\n\r\n");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(evidence, "link"), outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;   // this account may not create links
        }
        var timeline = new SuperTimeline();

        var stats = await TimelineIngester.IngestAsync(timeline, evidence);

        timeline.Count.Should().Be(0);
        stats.Completeness.Count(ScanGapKind.LinkNotFollowed).Should().Be(1);
    }

    [Fact]
    public async Task A_file_that_cannot_be_parsed_is_in_the_coverage_record_Async()
    {
        File.WriteAllText(Path.Combine(_dir, "bad.evtx"), "not an event log");
        var stats = await TimelineIngester.IngestAsync(new SuperTimeline(), _dir);
        stats.Errors.Should().Be(1);
        stats.Completeness.Count(ScanGapKind.UnreadFile).Should().Be(1);
    }

    // ------------------------------------------------------------------ browser history

    private string Places(params string[] times)
    {
        var path = Path.Combine(_dir, "places.sqlite");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE moz_places(id INTEGER PRIMARY KEY, url TEXT, title TEXT, visit_count INTEGER, last_visit_date INTEGER);" +
            string.Concat(times.Select((t, i) => $"INSERT INTO moz_places(url,title,visit_count,last_visit_date) VALUES('https://{i}.test/','t',1,{t});"));
        cmd.ExecuteNonQuery();
        return path;
    }

    [Fact]
    public void One_impossible_firefox_time_costs_that_time_and_not_the_rest_of_the_history()
    {
        var path = Places(long.MaxValue.ToString(), "'text'", "1748945400000000", "NULL");

        var result = BrowserHistoryTool.Parse(path, CancellationToken.None);

        result.Rows.Should().HaveCount(4);
        result.Rows.Select(r => TabularExporter.ToDictionary(r)["LastVisited"]).Should().ContainSingle(t => t != "").Which.Should().Be("2025-06-03 10:10:00Z");
        result.Completeness!.Count(ScanGapKind.Damaged).Should().Be(2);
    }

    [Fact]
    public void The_timeline_says_when_a_history_holds_more_than_it_read()
    {
        var path = Places("1748945400000000", "1748945500000000", "1748945600000000");
        var stats = new IngestStats();

        TimelineIngester.IngestBrowserHistory(new SuperTimeline(), path, stats, CancellationToken.None, _dir, limit: 2);

        stats.Browser.Should().Be(2);
        stats.Completeness.Describe().Should().Contain("holds more than 2 addresses");
    }

    [Fact]
    public void A_staged_copy_takes_the_logs_along_and_reports_one_it_cannot_read()
    {
        var db = Path.Combine(_dir, "History");
        File.WriteAllText(db, "db");
        File.WriteAllText(db + "-wal", "wal");
        File.WriteAllText(db + "-journal", "journal");
        var staging = Directory.CreateDirectory(Path.Combine(_dir, "staging")).FullName;
        var coverage = new ScanCompleteness();
        using (File.Open(db + "-wal", FileMode.Open, FileAccess.Read, FileShare.None))
        using (var staged = new StagedDatabase(db, coverage, staging))
        {
            File.ReadAllText(staged.Path + "-journal").Should().Be("journal");
            if (OperatingSystem.IsWindows())
            {
                File.Exists(staged.Path + "-wal").Should().BeFalse();
                coverage.Count(ScanGapKind.UnreadFile).Should().Be(1);
            }
        }
        Directory.EnumerateFileSystemEntries(staging).Should().BeEmpty();
    }

    // ------------------------------------------------------------------ recycle bin

    private static byte[] IFile(string original) =>
        [.. BitConverter.GetBytes(2L), .. BitConverter.GetBytes(5L), .. BitConverter.GetBytes(new DateTime(2025, 6, 3, 10, 0, 0, DateTimeKind.Utc).ToFileTimeUtc()),
         .. BitConverter.GetBytes(original.Length + 1), .. Encoding.Unicode.GetBytes(original + "\0")];

    [Fact]
    public async Task A_folder_that_is_not_a_recycle_bin_is_an_error_not_nothing_deleted_Async()
    {
        File.WriteAllText(Path.Combine(_dir, "readme.txt"), "x");
        var tool = new RecycleBinTool();
        await LoadAsync(tool, _dir);
        tool.ErrorMessage.Should().Contain("not a Recycle Bin");

        var bin = Directory.CreateDirectory(Path.Combine(_dir, "$Recycle.Bin", "S-1-5-21-1-2-3-1001")).Parent!.FullName;
        await LoadAsync(tool, bin);
        tool.ErrorMessage.Should().BeNull();
        tool.StatusLine.Should().Contain("nothing is recorded as deleted");
    }

    [Fact]
    public async Task Recycle_bin_records_are_found_from_above_and_an_oversized_one_is_refused_Async()
    {
        var user = Directory.CreateDirectory(Path.Combine(_dir, "C", "$Recycle.Bin", "S-1-5-21-1-2-3-1001")).FullName;
        File.WriteAllBytes(Path.Combine(user, "$IAAAAAA.txt"), IFile(@"C:\secret.txt"));
        File.WriteAllBytes(Path.Combine(user, "$IBBBBBB.txt"), new byte[70_000]);
        Directory.CreateDirectory(Path.Combine(user, "$RCCCCCC"));
        File.WriteAllBytes(Path.Combine(user, "$RCCCCCC", "$IDDDDDD.txt"), IFile(@"C:\inside a deleted folder.txt"));

        var tool = new RecycleBinTool();
        var result = await LoadAsync(tool, _dir);

        result.Rows.Should().HaveCount(2);
        var first = TabularExporter.ToDictionary(result.Rows[0]);
        first["OriginalPath"].Should().Be(@"C:\secret.txt");
        first["Owner"].Should().Be("S-1-5-21-1-2-3-1001");
        TabularExporter.ToDictionary(result.Rows[1])["Note"].Should().Contain("too large");
        result.Completeness!.Count(ScanGapKind.UnreadFile).Should().Be(1);
    }

    // ------------------------------------------------------------------ shimcache

    [Fact]
    public void A_damaged_shimcache_entry_reports_how_much_was_not_decoded()
    {
        static byte[] Entry(string path, int extra = 0)
        {
            var name = Encoding.Unicode.GetBytes(path);
            byte[] body = [.. BitConverter.GetBytes((ushort)name.Length), .. name, .. new byte[12]];
            return [.. "10ts"u8, .. new byte[4], .. BitConverter.GetBytes(body.Length + extra), .. body];
        }
        var header = new byte[0x34];
        header[0] = 0x34;
        var good = Entry(@"C:\a.exe");
        var bad = Entry(@"C:\b.exe", extra: 5000);

        ShimcacheTool.DecodeAppCompatCache([.. header, .. good, .. bad], 100, out var unread).Should().ContainSingle();
        unread.Should().Be(bad.Length);
        ShimcacheTool.DecodeAppCompatCache([.. header, .. good, .. new byte[64]], 100, out unread).Should().ContainSingle();
        unread.Should().Be(0, "zero padding is not a lost entry");
    }

    [Fact]
    public async Task Folder_tools_put_unparsed_files_in_the_coverage_record_Async()
    {
        File.WriteAllText(Path.Combine(_dir, "bad.lnk"), "x");
        File.WriteAllText(Path.Combine(_dir, "bad.pf"), "x");
        File.WriteAllText(Path.Combine(_dir, "bad.automaticDestinations-ms"), "x");
        foreach (var tool in new SidecarToolViewModel[] { new LnkTool(), new PrefetchTool(), new JumplistsTool() })
        {
            var result = await LoadAsync(tool, _dir);
            result.Completeness!.Count(ScanGapKind.UnreadFile).Should().Be(1, tool.Id);
            tool.IsTruncated.Should().BeTrue(tool.Id);
        }
    }
}
