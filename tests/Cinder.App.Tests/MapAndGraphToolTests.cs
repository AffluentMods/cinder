using System.Xml.Linq;
using Cinder.App.Services;
using Cinder.Core.Custody;
using Cinder.Core.Evidence;
using Cinder.App.ViewModels.Tools;
using FluentAssertions;
using Xunit;

namespace Cinder.App.Tests;

[Collection(ActiveCaseCollection.Name)]
public sealed class MapAndGraphToolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cinder-map-" + Guid.NewGuid().ToString("N"));

    public MapAndGraphToolTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        ActiveCaseContext.Set(null);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Kml_writes_longitude_before_latitude_and_escapes_evidence_text()
    {
        var path = Path.Combine(_dir, "out.kml");
        var when = new DateTimeOffset(2024, 3, 5, 14, 7, 9, TimeSpan.Zero);
        MapTool.WriteKml(path,
        [
            new MapRow(51.5007, -0.1246, when, "2024-03-05 14:07:09 UTC", "GPS fix", "IMG <1> & \"two\".jpg", "photo EXIF"),
            new MapRow(-33.8568, 151.2153, null, "2023-01-01 10:00:00 (no time zone)", "camera clock", "", "photo EXIF"),
        ]);

        // Parsing at all proves the label was escaped: a raw "<1>" would be a malformed document.
        var doc = XDocument.Load(path);
        XNamespace k = "http://www.opengis.net/kml/2.2";
        var marks = doc.Descendants(k + "Placemark").ToList();
        marks.Should().HaveCount(2);

        marks[0].Element(k + "name")!.Value.Should().Be("IMG <1> & \"two\".jpg");
        marks[0].Descendants(k + "coordinates").Single().Value.Should().Be("-0.1246,51.5007,0", "KML order is longitude,latitude");
        marks[0].Descendants(k + "when").Single().Value.Should().Be("2024-03-05T14:07:09Z");

        // A camera-clock time has no zone, so it must not be exported as a UTC instant.
        marks[1].Descendants(k + "when").Should().BeEmpty();
        marks[1].Element(k + "description")!.Value.Should().Contain("camera clock");
        marks[1].Element(k + "name")!.Value.Should().Be("photo EXIF", "an unlabelled point falls back to its source");
    }

    [Theory]
    [InlineData("alice@example.com", "alice@example.com")]
    [InlineData("  Alice Example <alice@example.com> ", "alice@example.com")]
    [InlineData("\"Example, Alice\" <alice@example.com>", "alice@example.com")]
    [InlineData("\"alice@example.com\"", "alice@example.com")]
    [InlineData("Bob <b<ob> <bob@example.com>", "bob@example.com")]
    public void Address_is_extracted_from_both_header_forms(string header, string expected) =>
        GraphTool.ExtractAddress(header).Should().Be(expected);

    [Fact]
    public void A_manual_map_point_outside_the_globe_is_refused()
    {
        var tool = new MapTool { Latitude = 123, Longitude = 10 };
        tool.AddPointCommand.Execute(null);
        tool.Points.Should().BeEmpty();
        tool.StatusLine.Should().Contain("latitude");

        tool.Latitude = 48.8584;
        tool.Longitude = 2.2945;
        tool.Label = "Tower";
        tool.AddPointCommand.Execute(null);
        tool.Points.Should().ContainSingle();
        tool.Points[0].Timestamp.Should().BeNull("a hand-entered point has no event time; 'now' would look like one");
    }

    [Fact]
    public void A_manual_graph_link_has_no_invented_timestamp_and_the_person_filter_narrows_messages()
    {
        var tool = new GraphTool { From = "a@x.test", To = "b@x.test" };
        tool.AddEdgeCommand.Execute(null);
        tool.From = "c@x.test";
        tool.To = "b@x.test";
        tool.AddEdgeCommand.Execute(null);

        tool.Edges.Should().HaveCount(2);
        tool.Edges.Should().OnlyContain(e => e.SentUtc == "");
        tool.Nodes[0].Identity.Should().Be("b@x.test", "the most connected person is listed first");

        tool.SelectedNode = tool.Nodes.Single(n => n.Identity == "a@x.test");
        tool.Edges.Should().ContainSingle().Which.From.Should().Be("a@x.test");

        tool.ShowAllCommand.Execute(null);
        tool.Edges.Should().HaveCount(2);
    }

    // ---------------------------------------------------------------- adding folders

    /// <summary>A minimal TIFF whose only content is a GPS position in whole degrees.</summary>
    private static byte[] PhotoAt(uint latitude, uint longitude)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        void Entry(ushort tag, ushort type, uint count, uint value)
        {
            w.Write(tag); w.Write(type); w.Write(count); w.Write(value);
        }
        w.Write("II*\0"u8); w.Write(8u);
        w.Write((ushort)1); Entry(0x8825, 4, 1, 26); w.Write(0u);          // IFD0 at 8, 18 bytes
        w.Write((ushort)4);                                               // GPS IFD at 26, 54 bytes
        Entry(1, 2, 2, 'N'); Entry(2, 5, 3, 80);
        Entry(3, 2, 2, 'E'); Entry(4, 5, 3, 104);
        w.Write(0u);
        foreach (var degrees in new[] { latitude, longitude })
        {
            w.Write(degrees); w.Write(1u); w.Write(0u); w.Write(1u); w.Write(0u); w.Write(1u);
        }
        return ms.ToArray();
    }

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;

    [Fact]
    public async Task Photos_are_added_once_and_the_ones_that_could_not_be_read_are_named_Async()
    {
        var folder = Folder("photos");
        File.WriteAllBytes(Path.Combine(folder, "a.tif"), PhotoAt(51, 7));
        File.WriteAllBytes(Path.Combine(folder, "hidden.tif"), PhotoAt(48, 2));
        if (OperatingSystem.IsWindows()) File.SetAttributes(Path.Combine(folder, "hidden.tif"), FileAttributes.Hidden | FileAttributes.System);
        File.WriteAllBytes(Path.Combine(folder, "zero.tif"), PhotoAt(0, 0));
        File.WriteAllText(Path.Combine(folder, "broken.jpg"), "not a picture");
        var tool = new MapTool();

        await tool.IngestPathAsync(folder, CancellationToken.None);
        tool.Points.Select(p => (p.Latitude, p.Longitude)).Should().BeEquivalentTo([(51.0, 7.0), (48.0, 2.0)]);
        tool.Points.Should().OnlyContain(p => File.Exists(p.File));
        tool.Coverage.Examples.Should().ContainSingle(g => g.Kind == ScanGapKind.UnreadFile && g.What.EndsWith("broken.jpg"));
        tool.CoverageNotice.Should().Contain("1 file could not be read");
        tool.StatusLine.Should().Contain("position 0, 0");

        await tool.IngestPathAsync(folder, CancellationToken.None);
        tool.Points.Should().HaveCount(2, "the same photos are not a second set of evidence");
        tool.StatusLine.Should().Contain("2 were already in the list");
    }

    [Fact]
    public async Task Photos_past_the_limit_are_stated_and_the_next_run_takes_them_up_Async()
    {
        var folder = Folder("many");
        foreach (var n in new uint[] { 1, 2, 3 }) File.WriteAllBytes(Path.Combine(folder, $"{n}.tif"), PhotoAt(n, n));
        var tool = new MapTool();

        await tool.IngestPathAsync(folder, CancellationToken.None, maxPoints: 2);
        tool.Points.Should().HaveCount(2);
        tool.Coverage.Count(ScanGapKind.LimitReached).Should().Be(1);

        await tool.IngestPathAsync(folder, CancellationToken.None, maxPoints: 2);
        tool.Points.Should().HaveCount(3);
    }

    private static string Message(string from, string to, string date) =>
        $"From x@y Mon Jan  1 10:00:00 2024\nFrom: {from}\nTo: {to}\nSubject: s\nDate: {date}\n\nbody\n\n";

    [Theory]
    [InlineData("\"Example, Alice\" <alice@x.test>, bob@x.test", "\"Example, Alice\" <alice@x.test>|bob@x.test")]
    [InlineData("Team: a@x.test, b@x.test;, c@x.test", "a@x.test|b@x.test|c@x.test")]
    [InlineData("undisclosed-recipients:;", "")]
    [InlineData("a@x.test (Bob, Jr), b@x.test", "a@x.test|b@x.test")]
    [InlineData("\"say \\\"hi, there\\\"\" <a@x.test>, b@x.test", "\"say \\\"hi, there\\\"\" <a@x.test>|b@x.test")]
    [InlineData("\"never closed <a@x.test>, b@x.test", "\"never closed <a@x.test>|b@x.test")]
    [InlineData("root@[IPv6:2001:db8::1], b@x.test", "root@[IPv6:2001:db8::1]|b@x.test")]
    public void A_recipient_list_is_split_between_people_not_inside_a_name(string header, string expected) =>
        string.Join("|", GraphTool.SplitAddresses(header)).Should().Be(expected);

    [Fact]
    public async Task Mail_is_counted_once_with_its_dates_and_named_recipients_Async()
    {
        var folder = Folder("mail");
        File.WriteAllText(Path.Combine(folder, "m.mbox"),
            Message("alice@x.test", "\"Example, Bob\" <bob@x.test>, carol@x.test", "Mon, 1 Jan 2024 10:00:00 EST") +
            Message("bob@x.test", "alice@x.test", "Mon, 1 Jan 2024 11:00:00 +0000 (UTC)"));
        File.WriteAllText(Path.Combine(folder, "n.eml"),
            "From: carol@x.test\r\nTo: \"Example, Alice\" <alice@x.test>\r\nDate: Mon, 1 Jan 2024 12:00:00 +0000\r\nSubject: s\r\n\r\nbody");
        var tool = new GraphTool();

        await tool.IngestPathAsync(folder, CancellationToken.None);
        string[] expected =
        [
            "alice@x.test>bob@x.test 2024-01-01 15:00:00", "alice@x.test>carol@x.test 2024-01-01 15:00:00",
            "bob@x.test>alice@x.test 2024-01-01 11:00:00", "carol@x.test>alice@x.test 2024-01-01 12:00:00",
        ];
        tool.Edges.Select(e => $"{e.From}>{e.To} {e.SentUtc}").Should().BeEquivalentTo(expected);

        await tool.IngestPathAsync(folder, CancellationToken.None);
        tool.Edges.Should().HaveCount(4, "adding the same mail again must not double every count");
        tool.StatusLine.Should().Contain("3 messages were already in the graph");
    }

    [Fact]
    public async Task One_mailbox_larger_than_the_limit_says_so_and_can_be_continued_Async()
    {
        var folder = Folder("big");
        File.WriteAllText(Path.Combine(folder, "m.mbox"),
            string.Concat(Enumerable.Range(0, 5).Select(i => Message("a@x.test", $"p{i}@x.test", "Mon, 1 Jan 2024 10:00:00 +0000"))));
        var tool = new GraphTool();

        await tool.IngestPathAsync(folder, CancellationToken.None, maxLinks: 3);
        tool.Edges.Should().HaveCount(3);
        tool.CoverageNotice.Should().Contain("stopped at 3 links");

        await tool.IngestPathAsync(folder, CancellationToken.None, maxLinks: 3);
        tool.Edges.Should().HaveCount(5);
    }

    [Fact]
    public async Task A_list_started_in_one_case_is_not_added_to_from_another_and_exports_go_to_its_own_Async()
    {
        var folder = Folder("photos");
        File.WriteAllBytes(Path.Combine(folder, "a.tif"), PhotoAt(51, 7));
        var alpha = await TestCases.NewAsync(_dir, "alpha");
        var bravo = await TestCases.NewAsync(_dir, "bravo");
        ActiveCaseContext.Set(alpha);
        var map = new MapTool();
        await map.IngestPathAsync(folder, CancellationToken.None);

        ActiveCaseContext.Set(bravo);
        map.CaseNotice.Should().Contain("alpha");
        await map.IngestPathAsync(folder, CancellationToken.None);
        map.StatusLine.Should().Contain("belongs to the case \"alpha\"");
        map.Latitude = 1;
        map.AddPointCommand.Execute(null);
        map.Points.Should().ContainSingle();

        await map.ExportKmlAsync(Path.Combine(_dir, "o.kml"), map.Points, map.ExportSource(), map.ResultCase);
        (await TestCases.DetailsAsync(alpha, CustodyAction.ParserRan)).Should().ContainSingle()
            .Which.GetProperty("Evidence").GetString().Should().Be(folder);
        (await TestCases.DetailsAsync(alpha, CustodyAction.DataExported)).Should().ContainSingle();
        (await TestCases.DetailsAsync(bravo, CustodyAction.DataExported)).Should().BeEmpty();
        (await TestCases.DetailsAsync(bravo, CustodyAction.ParserRan)).Should().BeEmpty();

        map.ClearCommand.Execute(null);
        await map.IngestPathAsync(folder, CancellationToken.None);
        map.Points.Should().ContainSingle();
        (await TestCases.DetailsAsync(bravo, CustodyAction.ParserRan)).Should().ContainSingle();
    }
}
