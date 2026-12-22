using Cinder.App.Services;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Evidence;
using Cinder.Core.Export;
using Cinder.Search;
using FluentAssertions;
using Xunit;

namespace Cinder.App.Tests;

/// <summary>What an examiner sees of a Windows event log when no event maps are installed, and what is said about damage in it.</summary>
public sealed class EventLogTests : IDisposable
{
    private const string Sid = "S-1-5-21-1111111111-2222222222-3333333333-1001";
    private static readonly DateTimeOffset When = new(2025, 6, 3, 10, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-evtx-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Log(params SyntheticEvtx.Ev[] events)
    {
        var path = Path.Combine(_dir, "Security.evtx");
        File.WriteAllBytes(path, SyntheticEvtx.Build(events));
        return path;
    }

    private static SyntheticEvtx.Ev SignIn(long id, bool corrupt = false) => new(id, When.AddMinutes(id), "Microsoft-Windows-Security-Auditing", 4624,
        "Security", Sid, [("TargetUserName", "alice"), ("IpAddress", "203.0.113.7")], corrupt);

    [Fact]
    public void Every_event_shows_its_data_its_user_and_what_a_well_known_id_means()
    {
        var result = EventLogTool.Parse(Log(SignIn(1)), CancellationToken.None);

        var row = TabularExporter.ToDictionary(result.Rows.Should().ContainSingle().Subject);
        row["Data"].Should().Be("TargetUserName=alice; IpAddress=203.0.113.7");
        row["User"].Should().Be(Sid);
        row["Description"].Should().Be("An account signed in");
        result.Completeness!.HasNotes.Should().BeFalse();
    }

    [Fact]
    public void A_damaged_record_is_counted_and_the_others_are_still_listed()
    {
        var result = EventLogTool.Parse(Log(SignIn(1), SignIn(2, corrupt: true), SignIn(3)), CancellationToken.None);

        result.Rows.Should().HaveCount(2);
        result.Completeness!.Count(ScanGapKind.Damaged).Should().Be(1);
        result.Completeness.IsComplete.Should().BeFalse();
    }

    [Fact]
    public void A_damaged_section_of_the_log_is_counted()
    {
        var path = Log(SignIn(1));
        var second = new byte[65536];
        second.AsSpan().Fill(0xEE);
        File.WriteAllBytes(path, [.. File.ReadAllBytes(path), .. second]);

        var result = EventLogTool.Parse(path, CancellationToken.None);

        result.Rows.Should().ContainSingle();
        result.Completeness!.Count(ScanGapKind.Damaged).Should().Be(1);
    }

    [Fact]
    public void Exactly_the_row_limit_is_not_called_cut_short()
    {
        var path = Log(SignIn(1), SignIn(2));
        EventLogTool.Parse(path, CancellationToken.None, budget: 2).Truncated.Should().BeFalse();
        EventLogTool.Parse(path, CancellationToken.None, budget: 1).Truncated.Should().BeTrue();
    }

    [Theory]
    [InlineData("<EventData><Data Name=\"A\">1</Data><Data>loose</Data></EventData>", "A=1; loose")]
    [InlineData("<UserData><LogFileCleared><SubjectUserName>bob</SubjectUserName></LogFileCleared></UserData>", "SubjectUserName=bob")]
    [InlineData("<EventData><Data Name=\"Script\">line 1\r\nline 2</Data></EventData>", "Script=line 1\\nline 2")]
    [InlineData("not <xml", "not <xml")]
    [InlineData(null, "")]
    public void Event_data_is_flattened_without_losing_values(string? payload, string expected) =>
        EventLogText.Data(payload).Should().Be(expected);

    [Fact]
    public void An_id_means_nothing_without_its_provider()
    {
        EventLogText.Describe("Some-Other-Provider", 4624).Should().BeEmpty();
        EventLogText.Describe("service control manager", 7045).Should().Be("A service was installed");
    }

    [Fact]
    public async Task The_timeline_carries_the_event_data_and_reports_what_it_cut_and_what_was_damaged_Async()
    {
        Log(SignIn(1), SignIn(2, corrupt: true), new SyntheticEvtx.Ev(3, When, "Microsoft-Windows-PowerShell", 4104, "Microsoft-Windows-PowerShell/Operational", null,
            [("ScriptBlockText", new string('x', TimelineIngester.MaxEventData + 10))]));
        var timeline = new SuperTimeline();

        var stats = await TimelineIngester.IngestAsync(timeline, _dir);

        stats.Evtx.Should().Be(2);
        var events = timeline.Range(DateTimeOffset.MinValue, DateTimeOffset.MaxValue).ToList();
        events.Should().Contain(e => e.Summary.Contains("IpAddress=203.0.113.7") && e.User == Sid && e.Tags.Contains("T1078"));
        stats.Completeness.Count(ScanGapKind.Damaged).Should().Be(1);
        stats.Completeness.Count(ScanGapKind.LimitReached).Should().Be(1);
        stats.Completeness.Describe().Should().Contain("cut at 4,096 characters");
    }

    [Theory]
    [InlineData(@"SourceImage=C:\Windows\System32\lsass.exe; TargetImage=C:\Windows\explorer.exe", false)]
    [InlineData(@"SourceImage=C:\Temp\tool.exe; TargetImage=C:\Windows\System32\lsass.exe", true)]
    public void Only_a_process_that_opens_lsass_is_tagged_as_credential_dumping(string data, bool tagged) =>
        MitreTagger.Tag("evtx.sysmon", $"[Microsoft-Windows-Sysmon/Operational] Microsoft-Windows-Sysmon EventID=10 | {data}")
            .Contains("T1003.001").Should().Be(tagged);

    /// <summary>Map files still load with the pinned YAML library, so an examiner who adds them gets their descriptions.</summary>
    [Fact]
    public void Event_maps_still_load()
    {
        var maps = Directory.CreateDirectory(Path.Combine(_dir, "maps")).FullName;
        File.WriteAllText(Path.Combine(maps, "Test_Map-Provider_77.map"),
            "Author: test\nDescription: Mapped event\nEventId: 77\nChannel: MapChannel\nProvider: Map-Provider\nMaps:\n  -\n    Property: PayloadData1\n" +
            "    PropertyValue: \"%A%\"\n    Values:\n      -\n        Name: A\n        Value: \"/Event/EventData/Data[@Name=\\\"A\\\"]\"\n");
        evtx.EventLog.LoadMaps(maps);
        try
        {
            var path = Log(new SyntheticEvtx.Ev(1, When, "Map-Provider", 77, "MapChannel", null, [("A", "1")]));
            var row = TabularExporter.ToDictionary(EventLogTool.Parse(path, CancellationToken.None).Rows.Single());
            row["Description"].Should().Be("Mapped event");
            row["Data"].Should().Be("A=1");
        }
        finally
        {
            evtx.EventLog.EventLogMaps.Clear();
        }
    }
}
