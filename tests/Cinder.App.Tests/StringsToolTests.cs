using System.Text;
using Cinder.App.Services;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Custody;
using Cinder.Core.Evidence;
using Cinder.Imaging;
using FluentAssertions;
using Xunit;

namespace Cinder.App.Tests;

[Collection(ActiveCaseCollection.Name)]
public sealed class StringsToolTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-strings-").FullName;

    public void Dispose()
    {
        ActiveCaseContext.Set(null);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private static List<StringHit> Extract(params byte[] data) =>
        StringsTool.Extract(new MemoryStream(data), 4, CancellationToken.None).Hits;

    [Theory]
    [InlineData(new byte[] { 0 })]
    [InlineData(new byte[] { 0, 0 })]
    [InlineData(new byte[] { 0x41 })]          // a readable byte right before used to eat the first letter
    [InlineData(new byte[] { 0x41, 0x42 })]
    [InlineData(new byte[] { 0xFF, 0x41 })]
    [InlineData(new byte[] { })]
    public void Utf16_text_is_whole_and_at_its_own_offset_whatever_comes_before_it(byte[] before)
    {
        var hits = Extract([.. before, .. Encoding.Unicode.GetBytes("evil.exe"), 0xFF, 0xFF]);

        hits.Should().ContainSingle(h => h.Encoding == "UTF-16LE")
            .Which.Should().Be(new StringHit(before.Length, "UTF-16LE", "evil.exe"));
    }

    [Fact]
    public void A_run_longer_than_the_limit_is_shown_in_pieces_and_nothing_of_it_is_lost()
    {
        var found = StringsTool.Extract(new MemoryStream(Encoding.ASCII.GetBytes("\0" + new string('a', 205))), 6, CancellationToken.None, maxRun: 100);

        found.Hits.Select(h => (h.Offset, h.Value.Length)).Should().Equal((1, 100), (101, 100), (201, 5));
        found.Coverage("x.bin").Describe().Should().Contain("shown in pieces");
    }

    [Fact]
    public void Stopping_at_the_limit_and_damage_in_the_image_are_both_part_of_the_coverage()
    {
        var many = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("abcd\0", 30_000)));
        var found = StringsTool.Extract(new Damaged(many), 4, CancellationToken.None, maxStrings: 100);

        found.Stopped.Should().BeTrue();
        var coverage = found.Coverage("x.bin");
        coverage.Count(ScanGapKind.LimitReached).Should().Be(1);
        coverage.Count(ScanGapKind.Damaged).Should().Be(2);
    }

    private sealed class Damaged(byte[] data) : MemoryStream(data), IEvidenceDamageSource
    {
        public IReadOnlyList<int> DamagedChunks => [3, 4];
    }

    private async Task<StringsTool> ScanAsync(string content)
    {
        var path = Path.Combine(_dir, "a.bin");
        await File.WriteAllTextAsync(path, content);
        var tool = new StringsTool { Path = path };
        await tool.RunCommand.ExecuteAsync(null);
        return tool;
    }

    [Fact]
    public async Task Hide_gibberish_never_hides_what_the_examiner_searches_for_Async()
    {
        var tool = await ScanAsync("4111 1111 1111 1111\n203.0.113.77\nplain words here\n2024-05-01 10:00\n");
        tool.HideGibberish.Should().BeTrue();
        tool.Hits.Select(h => h.Value).Should().Equal("plain words here");
        tool.StatusLine.Should().Contain("3 that look like chance are hidden");

        tool.FilterMode = tool.FilterModes.Single(m => m.Id == "creditcard");
        await tool.FilterTask;
        tool.Hits.Select(h => h.Value).Should().Equal("4111 1111 1111 1111");

        tool.FilterMode = tool.FilterModes.Single(m => m.Id == "ipv4");
        await tool.FilterTask;
        tool.Hits.Select(h => h.Value).Should().Equal("203.0.113.77");

        tool.FilterMode = FilterModeOption.Substring;
        tool.Filter = "2024-";
        await tool.FilterTask;
        tool.Hits.Should().ContainSingle();

        tool.FilterMode = FilterModeOption.Regex;
        tool.Filter = @"^\d{4}-\d\d";
        await tool.FilterTask;
        tool.Hits.Should().ContainSingle();
    }

    [Fact]
    public void Strings_a_pattern_is_too_slow_for_are_counted_and_a_hopeless_pattern_is_given_up_on()
    {
        var all = Enumerable.Range(0, 100).Select(i => new StringHit(i, "ASCII", "text " + i)).ToList();
        static bool Slow(string _) => throw new System.Text.RegularExpressions.RegexMatchTimeoutException();

        var few = StringsTool.Apply(all.Take(3).ToList(), Slow, false, CancellationToken.None);
        few.TooSlow.Should().Be(3);
        StringsTool.Describe(few, 3, filtering: true).Should().Contain("may or may not match");

        var many = StringsTool.Apply(all, Slow, false, CancellationToken.None);
        many.TooSlow.Should().Be(StringsTool.MaxSlowStrings);
        many.Untested.Should().Be(100 - StringsTool.MaxSlowStrings);
        many.DescribeGap().Should().Contain("not tested");
    }

    [Fact]
    public async Task A_pattern_that_backtracks_without_end_is_answered_at_once_and_a_bad_one_is_named_Async()
    {
        var tool = await ScanAsync(string.Concat(Enumerable.Repeat(new string('a', 5_000) + "!\n", 20)));
        tool.FilterMode = FilterModeOption.Regex;
        tool.Filter = "^(a+)+$";
        await tool.FilterTask.WaitAsync(TimeSpan.FromSeconds(30));
        tool.StatusLine.Should().Be("0 of 20 strings match the filter.");

        tool.Filter = "(";
        tool.FilterError.Should().StartWith("Invalid regex");
        tool.Hits.Should().BeEmpty();
    }

    [Fact]
    public async Task Every_scan_is_recorded_in_the_case_it_ran_under_Async()
    {
        var session = await TestCases.NewAsync(_dir, "alpha");
        ActiveCaseContext.Set(session);
        var tool = await ScanAsync("plain words here\n");
        tool.ResultCase.Should().Be(session);

        tool.Path = Path.Combine(_dir, "missing.bin");
        await tool.RunCommand.ExecuteAsync(null);
        tool.StatusLine.Should().StartWith("Could not read missing.bin");

        var runs = await TestCases.DetailsAsync(session, CustodyAction.ParserRan);
        runs.Select(r => r.GetProperty("Outcome").GetString()).Should().Equal("completed", "failed");
        runs.Should().OnlyContain(r => r.GetProperty("Tool").GetString() == "strings");
    }
}
