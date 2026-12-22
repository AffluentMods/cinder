using Cinder.App.Services;
using Cinder.App.ViewModels;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.App.Tests;

/// <summary>
/// The Chain of custody tool checking the case that is open: it must say "intact" for an
/// untouched log, name the entry when one has been altered, and say so when no case is open.
/// </summary>
[Collection(ActiveCaseCollection.Name)]
public sealed class CustodyToolFlowTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cinder-custody-" + Guid.NewGuid().ToString("N"));

    public CustodyToolFlowTests()
    {
        Directory.CreateDirectory(_dir);
        ActiveCaseContext.Set(null);
    }

    public void Dispose()
    {
        ActiveCaseContext.Set(null);
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // A case file still held open by a background write is not a test failure.
        }
    }

    /// <summary>With settings and an examiner key of its own, so no test reads or signs with the user's.</summary>
    private CustodyTool NewTool() => new(new SettingsStore(Path.Combine(_dir, "settings.json")), Path.Combine(_dir, "keys", "examiner.key"));

    private async Task<CaseSession> NewCaseAsync(int extraEntries)
    {
        var path = Path.Combine(_dir, "case.cinder");
        var store = new CaseStore(path);
        var log = new CustodyLog(store);
        var created = await new CaseService(store, log).CreateAsync("Demo", "examiner", null);
        for (var i = 0; i < extraEntries; i++)
        {
            await log.AppendAsync(created.Id, "examiner", CustodyAction.ParserRan, $$"""{"Tool":"registry","Rows":{{i}}}""");
        }
        return new CaseSession(created.Id, "Demo", "examiner", path, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task With_no_case_open_it_says_so_and_checks_nothing()
    {
        var tool = NewTool();
        tool.HasOpenCase.Should().BeFalse();

        await tool.VerifyOpenCaseCommand.ExecuteAsync(null);

        tool.StatusLine.Should().StartWith("No case is open.");
        tool.Verdict.Should().BeNull();
        tool.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task An_untouched_log_is_reported_intact_with_every_entry_listed()
    {
        var session = await NewCaseAsync(extraEntries: 3);
        var tool = NewTool();
        ActiveCaseContext.Set(session);
        tool.HasOpenCase.Should().BeTrue("the tool follows the active case");

        await tool.VerifyOpenCaseCommand.ExecuteAsync(null);

        tool.VerdictIsOk.Should().BeTrue();
        tool.VerdictIsBroken.Should().BeFalse();
        tool.Verdict.Should().StartWith("Log intact:");
        tool.Entries.Count.Should().BeGreaterThanOrEqualTo(4, "case creation plus the three appended entries");
        tool.CasePath.Should().Be(session.Path);
        tool.AttestationVerdict.Should().StartWith("Not signed yet.");
    }

    [Fact]
    public async Task An_altered_entry_is_reported_as_altered_and_named()
    {
        var session = await NewCaseAsync(extraEntries: 3);
        // Change what one entry says, the way someone editing the case file would.
        SqliteConnection.ClearAllPools();
        using (var conn = new SqliteConnection($"Data Source={session.Path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE custody_entries SET details_json = '{\"Tool\":\"registry\",\"Rows\":999}' WHERE sequence = 2;";
            cmd.ExecuteNonQuery().Should().Be(1);
        }
        var tool = NewTool();
        ActiveCaseContext.Set(session);

        await tool.VerifyOpenCaseCommand.ExecuteAsync(null);

        tool.VerdictIsBroken.Should().BeTrue();
        tool.VerdictIsOk.Should().BeFalse();
        tool.Verdict.Should().StartWith("Log altered: the chain breaks at entry 2");
    }

    [Fact]
    public async Task Signing_then_checking_reports_a_verified_signature()
    {
        var session = await NewCaseAsync(extraEntries: 1);
        var tool = NewTool();
        ActiveCaseContext.Set(session);
        await tool.VerifyOpenCaseCommand.ExecuteAsync(null);

        await tool.SignTipCommand.ExecuteAsync(null);

        tool.StatusLine.Should().StartWith("Signed: the log up to entry");
        tool.AttestationVerdict.Should().StartWith("1 signature verifies");
        tool.KeyFingerprint.Should().NotBeNullOrEmpty();
    }

    private static void Edit(string path, string sql)
    {
        SqliteConnection.ClearAllPools();
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task Checking_never_changes_the_file_even_when_its_schema_is_old()
    {
        var session = await NewCaseAsync(extraEntries: 1);
        // As a case from before report drafts existed would be.
        Edit(session.Path!, "DROP TABLE report_drafts; DELETE FROM schema_migrations WHERE name LIKE '0006%';");
        var before = await File.ReadAllBytesAsync(session.Path!);

        var tool = NewTool();
        await tool.VerifyFileAsync(session.Path!, CancellationToken.None);

        tool.VerdictIsOk.Should().BeTrue();
        (await File.ReadAllBytesAsync(session.Path!)).Should().Equal(before);
    }

    [Fact]
    public async Task A_file_that_is_not_a_case_is_refused_and_left_alone()
    {
        var path = Path.Combine(_dir, "History");
        Edit(path, "CREATE TABLE urls (id INTEGER);");
        var before = await File.ReadAllBytesAsync(path);

        var tool = NewTool();
        await tool.VerifyFileAsync(path, CancellationToken.None);

        tool.Verdict.Should().BeNull();
        tool.StatusLine.Should().Contain("not a Cinder case file");
        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
    }

    [Fact]
    public async Task Entries_cut_from_the_end_and_a_removed_signature_are_noticed_after_signing()
    {
        var session = await NewCaseAsync(extraEntries: 3);
        var tool = NewTool();
        await tool.VerifyFileAsync(session.Path!, CancellationToken.None);
        await tool.SignTipCommand.ExecuteAsync(null);
        tool.VerdictIsOk.Should().BeTrue();
        tool.Entries[^1].Action.Should().Be(CustodyAction.CustodySigned, "signing is itself recorded, and the list shows it");

        Edit(session.Path!, "DELETE FROM custody_attestations; DELETE FROM custody_entries WHERE sequence > 2;");
        await tool.VerifyFileAsync(session.Path!, CancellationToken.None);

        tool.VerdictIsBroken.Should().BeTrue("the chain that is left is whole, but it is not the one that was signed");
        tool.Verdict.Should().StartWith("Log altered or incomplete:").And.Contain("This computer signed entry 4");
    }

    [Fact]
    public async Task An_emptied_log_is_altered_and_not_merely_empty()
    {
        var session = await NewCaseAsync(extraEntries: 2);
        Edit(session.Path!, "DELETE FROM custody_entries;");
        var tool = NewTool();
        await tool.VerifyFileAsync(session.Path!, CancellationToken.None);
        tool.VerdictIsBroken.Should().BeTrue();
        tool.Verdict.Should().Contain("removed");
    }

    [Fact]
    public async Task A_signature_kept_outside_the_case_shows_a_rewrite_on_any_computer()
    {
        var session = await NewCaseAsync(extraEntries: 2);
        var tool = NewTool();
        await tool.VerifyFileAsync(session.Path!, CancellationToken.None);
        await tool.SignTipCommand.ExecuteAsync(null);
        var kept = Path.Combine(_dir, "kept.json");
        await File.WriteAllTextAsync(kept, CustodySigner.ExportAttestation(tool.Attestations[^1].Attestation));

        await tool.CompareWithAsync(kept, CancellationToken.None);
        tool.VerdictIsOk.Should().BeTrue();
        tool.SuppliedVerdict.Should().Contain("matches this log");

        // Another computer: no key, no record of its own.
        Edit(session.Path!, "DELETE FROM custody_attestations; DELETE FROM custody_entries WHERE sequence > 2;");
        var elsewhere = new CustodyTool(new SettingsStore(Path.Combine(_dir, "other.json")), Path.Combine(_dir, "other", "examiner.key"));
        await elsewhere.VerifyFileAsync(session.Path!, CancellationToken.None);
        elsewhere.VerdictIsOk.Should().BeTrue("nothing in the file shows the cut");
        await elsewhere.CompareWithAsync(kept, CancellationToken.None);
        elsewhere.VerdictIsBroken.Should().BeTrue();
        elsewhere.SuppliedVerdict.Should().Contain("does NOT match");
    }

    [Fact]
    public void Every_action_has_words()
    {
        foreach (var action in typeof(CustodyAction).GetFields().Select(f => (string)f.GetRawConstantValue()!))
        {
            CustodyText.Action(action).Should().NotBe(action).And.NotContain(".");
        }
        CustodyText.Time(new CustodyEntry(1, Guid.Empty, 1, default, "a", "b", "{}", "", "") { TimestampReadable = false }).Should().Be("unreadable");
    }
}
