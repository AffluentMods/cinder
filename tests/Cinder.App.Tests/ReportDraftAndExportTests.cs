using System.Security.Cryptography;
using System.Text.Json;
using Cinder.App.Services;
using Cinder.App.ViewModels;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using Cinder.Reports;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.App.Tests;

/// <summary>The report tool: whose text is on screen, what an export contains, and what stops one.</summary>
[Collection(ActiveCaseCollection.Name)]
public sealed class ReportDraftAndExportTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-report-tool").FullName;

    public ReportDraftAndExportTests() => ActiveCaseContext.Set(null);

    public void Dispose()
    {
        ActiveCaseContext.Set(null);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private async Task<CaseSession> NewCaseAsync(string name)
    {
        var path = Path.Combine(_dir, name + ".cinder");
        var store = new CaseStore(path);
        var c = await new CaseService(store, new CustodyLog(store)).CreateAsync(name, "Ada", null);
        await new BookmarkStore(store).AddAsync(c.Id, "Ada", "registry", @"E:\NTUSER.DAT", name + " finding", "note", """{"Key":"Run"}""");
        return new CaseSession(c.Id, name, "Ada", path, DateTimeOffset.UtcNow);
    }

    private static ReportsToolViewModel NewReports() => new(() => ActiveCaseContext.Current?.Name ?? "Untitled case");

    private static void Edit(CaseSession session, string sql)
    {
        SqliteConnection.ClearAllPools();
        using var conn = new SqliteConnection($"Data Source={session.Path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Each_case_keeps_its_own_text_and_it_survives_a_restart()
    {
        var a = await NewCaseAsync("alpha");
        var b = await NewCaseAsync("bravo");
        var reports = NewReports();
        reports.Sections[0].Body = "written with no case open";

        ActiveCaseContext.Set(a);
        reports.Sections[0].Body.Should().BeEmpty("text written outside a case never moves into one");
        reports.Title = "About alpha";
        reports.Sections[0].Body = "alpha text";
        reports.IncludeCustody = false;

        ActiveCaseContext.Set(b);
        reports.Title.Should().NotBe("About alpha");
        reports.Sections.Should().OnlyContain(s => s.Body.Length == 0);
        reports.IncludeCustody.Should().BeTrue();
        reports.PreviewMarkdown.Should().NotContain("alpha");
        reports.Sections[0].Body = "bravo text";

        ActiveCaseContext.Set(null);
        reports.Sections[0].Body.Should().Be("written with no case open");

        ActiveCaseContext.Set(a);
        var afterRestart = NewReports();
        afterRestart.Title.Should().Be("About alpha");
        afterRestart.Sections[0].Body.Should().Be("alpha text");
        afterRestart.IncludeCustody.Should().BeFalse();
    }

    [Fact]
    public async Task Text_that_cannot_be_read_is_not_written_over()
    {
        var a = await NewCaseAsync("alpha");
        new ReportDraftStore(new CaseStore(a.Path!)).Save(a.Id, new ReportDraft("t", "e", "plain", []));
        Edit(a, "UPDATE report_drafts SET draft_json = 'damaged';");

        ActiveCaseContext.Set(a);
        var reports = NewReports();
        reports.StatusLine.Should().Contain("cannot be read");
        reports.Title = "new";
        reports.SaveDraft();

        using var conn = CaseStore.OpenReadOnly(a.Path!).Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT draft_json FROM report_drafts;";
        cmd.ExecuteScalar().Should().Be("damaged");
    }

    [Fact]
    public async Task Saving_never_recreates_a_case_file_that_is_gone()
    {
        var a = await NewCaseAsync("alpha");
        ActiveCaseContext.Set(a);
        var reports = NewReports();
        await reports.SyncBookmarksAsync(CancellationToken.None);
        SqliteConnection.ClearAllPools();
        // Opening the case started a read in the background, which may still hold the file.
        for (var i = 0; ; i++)
        {
            try { File.Delete(a.Path!); break; }
            catch (IOException) when (i < 100) { await Task.Delay(50); }
        }
        reports.Title = "changed";
        reports.SaveDraft();
        File.Exists(a.Path!).Should().BeFalse();
        reports.StatusLine.Should().Contain("could not be saved");
    }

    [Fact]
    public async Task An_export_has_exhibits_coverage_and_custody_and_its_hash_is_logged()
    {
        var a = await NewCaseAsync("alpha");
        await new CustodyLog(new CaseStore(a.Path!)).AppendAsync(a.Id, "Ada", CustodyAction.ParserRan, """{"Tool":"evtx","Evidence":"E:/x","Rows":10,"Truncated":true}""");
        ActiveCaseContext.Set(a);
        var reports = NewReports();
        var path = Path.Combine(_dir, "report.md");

        await reports.ExportToAsync(a, reports.CurrentDraft(), ReportFormat.Markdown, path);

        reports.StatusLine.Should().Contain("Its SHA-256 is in the custody log.");
        var text = await File.ReadAllTextAsync(path);
        text.Should().Contain("alpha finding").And.Contain("What was not covered").And.Contain("cut short at 10 rows").And.Contain("Chain of custody");
        text.Split('\n').Count(l => l.TrimStart('#', ' ').Trim() == "Exhibits" && l.StartsWith('#')).Should().Be(1, "the template's empty heading gives way to the real one");
        var entry = (await new CustodyLog(CaseStore.OpenReadOnly(a.Path!)).ListAsync(a.Id))[^1];
        entry.Action.Should().Be(CustodyAction.ReportExported);
        JsonDocument.Parse(entry.DetailsJson).RootElement.GetProperty("Sha256").GetString()
            .Should().Be(Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path))));
    }

    [Fact]
    public async Task An_export_that_cannot_read_the_bookmarks_writes_nothing()
    {
        var a = await NewCaseAsync("alpha");
        ActiveCaseContext.Set(a);
        var reports = NewReports();
        Edit(a, "UPDATE bookmarks SET created_utc = 'yesterday';");
        var path = Path.Combine(_dir, "report.md");

        await reports.ExportToAsync(a, reports.CurrentDraft(), ReportFormat.Markdown, path);

        File.Exists(path).Should().BeFalse();
        reports.StatusLine.Should().StartWith("Nothing was exported.").And.Contain("Bookmark #1");
        await reports.SyncBookmarksAsync(CancellationToken.None);
        reports.BookmarkSummary.Should().StartWith("Could not read alpha");
    }

    [Fact]
    public async Task An_export_stays_with_the_case_it_was_started_in()
    {
        var a = await NewCaseAsync("alpha");
        var b = await NewCaseAsync("bravo");
        ActiveCaseContext.Set(a);
        var reports = NewReports();
        var draft = reports.CurrentDraft();
        ActiveCaseContext.Set(b);
        var path = Path.Combine(_dir, "report.md");

        await reports.ExportToAsync(a, draft, ReportFormat.Markdown, path);

        (await File.ReadAllTextAsync(path)).Should().Contain("alpha finding").And.NotContain("bravo");
        (await new CustodyLog(CaseStore.OpenReadOnly(b.Path!)).ListAsync(b.Id)).Should().NotContain(e => e.Action == CustodyAction.ReportExported);
    }

    private sealed class RowTool : SidecarToolViewModel
    {
        public override string Id => "row";
        public override string Title => "Row";
        public override string Icon => "";
        public override string Kind => "row";
        protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_bookmark_made_in_a_grid_is_logged_with_the_hash_of_its_row()
    {
        var a = await NewCaseAsync("alpha");
        ActiveCaseContext.Set(a);
        var tool = new RowTool { SelectedRow = new { Name = "calc.exe", Size = 5 } };

        await tool.BookmarkSelectedCommand.ExecuteAsync(null);
        tool.StatusLine.Should().StartWith("Bookmarked #2");

        var store = CaseStore.OpenReadOnly(a.Path!);
        var entries = await new CustodyLog(store).ListAsync(a.Id);
        var bookmark = (await new BookmarkStore(store).ListAsync(a.Id))[^1];
        BookmarkCheck.Check(bookmark, entries).Should().Be(BookmarkState.Matches,
            "bookmark {0} \"{1}\" against {2}", bookmark.Id, bookmark.Title, string.Join(" | ", entries.Select(e => e.DetailsJson)));
        BookmarkCheck.Check(bookmark with { RowJson = """{"Name":"other.exe","Size":"5"}""" }, entries).Should().Be(BookmarkState.Changed);
    }

    [Fact]
    public async Task A_case_can_be_handed_over_as_an_encrypted_copy()
    {
        var a = await NewCaseAsync("alpha");
        ActiveCaseContext.Set(a);
        var bundle = Path.Combine(_dir, "handover.cinderbundle");
        var tool = new CasesTool { Passphrase = "short", PassphraseAgain = "short" };
        await tool.PackToAsync(a, bundle, CancellationToken.None);
        File.Exists(bundle).Should().BeFalse();
        tool.StatusLine.Should().Contain("at least 12");

        tool.Passphrase = "four unrelated words here";
        tool.PassphraseAgain = "four unrelated words hero";
        await tool.PackToAsync(a, bundle, CancellationToken.None);
        tool.StatusLine.Should().Contain("not the same");

        tool.PassphraseAgain = tool.Passphrase;
        await tool.PackToAsync(a, bundle, CancellationToken.None);
        tool.StatusLine.Should().StartWith("Encrypted copy saved");
        tool.Passphrase.Should().BeEmpty();
        (await new CustodyLog(CaseStore.OpenReadOnly(a.Path!)).ListAsync(a.Id))[^1].Action.Should().Be(CustodyAction.CasePacked);

        tool.Passphrase = "four unrelated words here";
        var opened = await tool.UnpackBesideAsync(bundle, CancellationToken.None);
        opened.Should().Be(Path.Combine(_dir, "handover", "alpha.cinder"));
        CaseStore.Inspect(opened!).Should().Be(CaseFileState.Current);

        tool.Passphrase = "wrong wrong wrong";
        (await tool.UnpackBesideAsync(bundle, CancellationToken.None)).Should().BeNull();
        tool.StatusLine.Should().Contain("passphrase is wrong");
    }
}
