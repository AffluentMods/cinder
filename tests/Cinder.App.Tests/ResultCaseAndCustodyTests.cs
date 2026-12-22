using System.Text.Json;
using Cinder.App.Services;
using Cinder.App.ViewModels;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using Cinder.Core.Evidence;
using FluentAssertions;
using Xunit;

namespace Cinder.App.Tests;

/// <summary>
/// A result belongs to the case it was produced under, every run is recorded there however it
/// ended, and a copy of a case file is another case.
/// </summary>
[Collection(ActiveCaseCollection.Name)]
public sealed class ResultCaseAndCustodyTests : IDisposable
{
    private sealed class FakeTool : SidecarToolViewModel
    {
        public override string Id => "fake";
        public override string Title => "Fake";
        public override string Icon => "";
        public override string Kind => "fake";
        public TaskCompletionSource<ParseResult> Pending { get; private set; } = new();

        protected override string? CheckInput(string path) => null;

        protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct)
        {
            var tcs = Pending = new TaskCompletionSource<ParseResult>();
            ct.Register(() => tcs.TrySetCanceled(ct));
            return tcs.Task;
        }

        public Task Start(string path) => LoadEvidenceCommand.ExecuteAsync(path);

        public async Task FinishAsync(string path, params object[] rows)
        {
            var run = Start(path);
            Pending.SetResult(new ParseResult(rows));
            await run;
        }
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-case-").FullName;

    public void Dispose()
    {
        ActiveCaseContext.Set(null);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // A case file still held open by a background write is not a test failure.
        }
    }

    private async Task<CaseSession> NewCaseAsync(string name)
    {
        var path = Path.Combine(_dir, name + ".cinder");
        var store = new CaseStore(path);
        var c = await new CaseService(store, new CustodyLog(store)).CreateAsync(name, "examiner", null);
        return new CaseSession(c.Id, name, "examiner", path, DateTimeOffset.UtcNow);
    }

    private CaseSession CopyOf(CaseSession original)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var path = Path.Combine(_dir, "copy.cinder");
        File.Copy(original.Path!, path, overwrite: true);
        return original with { Path = path };
    }

    private static async Task<List<JsonElement>> RunsAsync(CaseSession session)
    {
        var entries = await new CustodyLog(new CaseStore(session.Path!)).ListAsync(session.Id);
        return [.. entries.Where(e => e.Action == CustodyAction.ParserRan).Select(e => JsonDocument.Parse(e.DetailsJson!).RootElement)];
    }

    private static async Task<int> BookmarksAsync(CaseSession session) =>
        (await new BookmarkStore(new CaseStore(session.Path!)).ListAsync(session.Id)).Count;

    [Fact]
    public async Task Stopped_failed_and_replaced_runs_are_recorded_with_their_own_evidence_Async()
    {
        var a = await NewCaseAsync("alpha");
        ActiveCaseContext.Set(a);
        var tool = new FakeTool();

        var stopped = tool.Start("stopped.dat");
        tool.LoadEvidenceCancelCommand.Execute(null);
        await stopped;

        var failed = tool.Start("failed.dat");
        tool.Pending.SetException(new InvalidOperationException("not a hive"));
        await failed;

        var replaced = tool.Start("replaced.dat");
        await tool.FinishAsync("kept.dat", new { A = 1 });
        await replaced;

        var runs = (await RunsAsync(a)).Select(r => (r.GetProperty("Evidence").GetString(), r.GetProperty("Outcome").GetString())).ToList();
        runs.Should().BeEquivalentTo([("stopped.dat", "stopped"), ("failed.dat", "failed"), ("replaced.dat", "superseded"), ("kept.dat", "completed")]);
        (await RunsAsync(a)).Single(r => r.GetProperty("Outcome").GetString() == "failed").GetProperty("Reason").GetString().Should().Be("not a hive");
    }

    [Fact]
    public async Task Results_from_one_case_cannot_be_bookmarked_into_another_and_the_tool_says_why_Async()
    {
        var a = await NewCaseAsync("alpha");
        var b = await NewCaseAsync("bravo");
        ActiveCaseContext.Set(a);
        var tool = new FakeTool();
        await tool.FinishAsync("a.dat", new { File = "x" });
        tool.CaseNotice.Should().BeNull();

        ActiveCaseContext.Set(b);
        tool.CaseNotice.Should().Contain("alpha").And.Contain("bravo");
        tool.SelectedRow = tool.Rows[0];
        await tool.BookmarkSelectedCommand.ExecuteAsync(null);
        (await BookmarksAsync(b)).Should().Be(0);
        tool.StatusLine.Should().StartWith("Not bookmarked");

        // Back in the first case the same row is fine.
        ActiveCaseContext.Set(a);
        tool.CaseNotice.Should().BeNull();
        await tool.BookmarkSelectedCommand.ExecuteAsync(null);
        (await BookmarksAsync(a)).Should().Be(1);
    }

    [Fact]
    public async Task A_copy_of_a_case_has_the_same_id_and_is_still_another_case_Async()
    {
        var original = await NewCaseAsync("alpha");
        var copy = CopyOf(original);
        original.IsSameCase(copy).Should().BeFalse();
        original.IsSameCase(original with { Path = Path.Combine(_dir, ".", "alpha.cinder") }).Should().BeTrue();

        ActiveCaseContext.Set(original);
        var tool = new FakeTool();
        await tool.FinishAsync("a.dat", new { File = "x" });
        ActiveCaseContext.Set(copy);
        tool.SelectedRow = tool.Rows[0];
        await tool.BookmarkSelectedCommand.ExecuteAsync(null);

        (await BookmarksAsync(copy)).Should().Be(0);
    }

    [Fact]
    public async Task Opening_a_copy_opens_it_beside_the_original_and_says_so_Async()
    {
        var original = await NewCaseAsync("alpha");
        var copy = CopyOf(original);
        // The decision the shell makes; the shell itself reads the examiner's settings, so it is not built here.
        MainWindowViewModel.MatchOpenCase([original], original.Id, original.Path).Should().Be((original, null));
        MainWindowViewModel.MatchOpenCase([original], copy.Id, copy.Path).Should().Be((null, original), "work must go to the file the examiner opened");
        MainWindowViewModel.MatchOpenCase([original, copy], copy.Id, copy.Path).Should().Be((copy, null));
        MainWindowViewModel.MatchOpenCase([original], Guid.NewGuid(), copy.Path).Should().Be((null, null));
        MainWindowViewModel.DescribeCopy(original).Should().Contain("copy of").And.Contain(original.Path!);

        var home = new DashboardTool();
        home.NoteCaseOpened(original.Id, original.Name, original.Examiner, original.Path);
        home.NoteCaseOpened(copy.Id, copy.Name, copy.Examiner, copy.Path);
        home.RecentCases.Select(r => r.Path).Should().Equal(copy.Path, original.Path);
    }

    [Fact]
    public async Task An_export_is_recorded_in_the_case_the_rows_came_from_with_its_coverage_Async()
    {
        var a = await NewCaseAsync("alpha");
        var b = await NewCaseAsync("bravo");
        ActiveCaseContext.Set(b);
        var gaps = new ScanCompleteness();
        gaps.Add(ScanGapKind.UnreadFile, "x.dat", "locked");
        var path = Path.Combine(_dir, "out.csv");

        var status = await ToolExport.WriteRowsAsync("fake", path, "csv", [new { A = 1 }], new ToolExport.Source("Fake", "E:\\evidence", Completeness: gaps), a);

        status.Should().Contain("alpha").And.Contain("out.csv.coverage.txt");
        File.ReadAllText(path + ".coverage.txt").Should().Contain("x.dat");
        var entry = (await new CustodyLog(new CaseStore(a.Path!)).ListAsync(a.Id)).Single(e => e.Action == CustodyAction.DataExported);
        entry.DetailsJson.Should().Contain("evidence").And.Contain("coverage.txt");
        (await new CustodyLog(new CaseStore(b.Path!)).ListAsync(b.Id)).Should().NotContain(e => e.Action == CustodyAction.DataExported);
    }

    [Fact]
    public async Task Each_case_has_its_own_timeline_and_an_ingest_stays_with_the_case_it_started_in_Async()
    {
        var a = await NewCaseAsync("alpha");
        var b = await NewCaseAsync("bravo");
        var mail = Directory.CreateDirectory(Path.Combine(_dir, "mail")).FullName;
        File.WriteAllText(Path.Combine(mail, "one.eml"), "From: a@x.test\r\nSubject: hi\r\nDate: Tue, 3 Jun 2025 10:00:00 +0000\r\n\r\n");
        File.WriteAllText(Path.Combine(mail, "undated.eml"), "From: a@x.test\r\nSubject: hi\r\n\r\n");

        ActiveCaseContext.Set(a);
        var vm = new TimelineToolViewModel();
        vm.TextFilter = "hi";
        var ingest = vm.IngestPathAsync(mail, CancellationToken.None);
        ActiveCaseContext.Set(b);
        await ingest;

        vm.Timeline.Count.Should().Be(0, "bravo is on screen and nothing was read into it");
        vm.TextFilter.Should().BeNull();
        ActiveCaseContext.Set(a);
        vm.Timeline.Count.Should().Be(1);
        vm.TextFilter.Should().Be("hi");
        vm.CoverageNotice.Should().Contain("1 record has no usable time");

        (await RunsAsync(a)).Should().ContainSingle(r => r.GetProperty("Tool").GetString() == "timeline.ingest");
        (await RunsAsync(b)).Should().BeEmpty();

        var file = Path.Combine(_dir, "t.jsonl");
        await vm.ExportToAsync(file, "jsonl");
        File.Exists(file).Should().BeTrue();
        File.ReadAllText(file + ".coverage.txt").Should().Contain("no usable time");
    }
}
