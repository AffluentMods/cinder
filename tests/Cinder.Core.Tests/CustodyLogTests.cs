using Cinder.Core.Cases;
using Cinder.Core.Custody;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.Core.Tests;

public sealed class CustodyLogTests : IDisposable
{
    private readonly string _dbPath;
    private readonly CaseStore _store;
    private readonly Guid _caseId = Guid.NewGuid();

    public CustodyLogTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"cinder-custody-{Guid.NewGuid():N}.db");
        _store = new CaseStore(_dbPath);
        _store.Migrate();

        using var conn = _store.Open();
        conn.Execute(
            "INSERT INTO cases (id, name, examiner, description, created_utc, schema_version) " +
            "VALUES (@Id, 'Test case', 'examiner', null, @Created, 1);",
            new { Id = _caseId.ToString("D"), Created = DateTimeOffset.UtcNow.ToString("O") });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    [Fact]
    public async Task Genesis_entry_chains_from_zero_hash()
    {
        var log = new CustodyLog(_store);

        var entry = await log.AppendAsync(_caseId, "examiner", CustodyAction.CaseCreated, """{"k":"v"}""");

        entry.Sequence.Should().Be(1);
        entry.PrevHash.Should().Be(new string('0', 64));
        entry.EntryHash.Should().HaveLength(64);
        entry.EntryHash.Should().NotBe(entry.PrevHash);
    }

    [Fact]
    public async Task Each_entry_chains_to_previous()
    {
        var log = new CustodyLog(_store);

        var first = await log.AppendAsync(_caseId, "examiner", "a", "{}");
        var second = await log.AppendAsync(_caseId, "examiner", "b", "{}");
        var third = await log.AppendAsync(_caseId, "examiner", "c", "{}");

        second.Sequence.Should().Be(2);
        second.PrevHash.Should().Be(first.EntryHash);
        third.PrevHash.Should().Be(second.EntryHash);

        var entries = await log.ListAsync(_caseId);
        entries.Should().HaveCount(3);
    }

    [Fact]
    public async Task Verify_reports_ok_for_intact_chain()
    {
        var log = new CustodyLog(_store);
        await log.AppendAsync(_caseId, "examiner", "a", "{}");
        await log.AppendAsync(_caseId, "examiner", "b", "{}");
        await log.AppendAsync(_caseId, "examiner", "c", "{}");

        var verification = await log.VerifyAsync(_caseId);

        verification.Ok.Should().BeTrue();
        verification.EntriesChecked.Should().Be(3);
        verification.FirstBrokenSequence.Should().BeNull();
    }

    [Fact]
    public async Task Verify_detects_payload_tampering()
    {
        var log = new CustodyLog(_store);
        await log.AppendAsync(_caseId, "examiner", "a", "{}");
        await log.AppendAsync(_caseId, "examiner", "b", "{}");

        // Mutate the second entry's stored details_json after the fact.
        using (var conn = _store.Open())
        {
            conn.Execute(
                "UPDATE custody_entries SET details_json='{\"hacked\":true}' WHERE sequence=2 AND case_id=@CaseId;",
                new { CaseId = _caseId.ToString("D") });
        }

        var verification = await log.VerifyAsync(_caseId);

        verification.Ok.Should().BeFalse();
        verification.FirstBrokenSequence.Should().Be(2);
        verification.Reason.Should().Contain("Entry-hash mismatch");
    }

    [Fact]
    public async Task An_emptied_log_does_not_verify()
    {
        // This was Empty_log_verifies_ok, which was the bug: every case starts with an entry, so
        // a log with none has been emptied, and "intact" is the wrong word for it.
        var verification = await new CustodyLog(_store).VerifyAsync(_caseId);

        verification.Ok.Should().BeFalse();
        verification.EntriesChecked.Should().Be(0);
        verification.Reason.Should().Contain("removed");
    }

    [Fact]
    public async Task A_log_moved_to_another_case_no_longer_verifies()
    {
        var log = new CustodyLog(_store);
        await log.AppendAsync(_caseId, "examiner", "a", "{}");
        await log.AppendAsync(_caseId, "examiner", "b", "{}");
        var other = Guid.NewGuid();
        using (var conn = _store.Open())
        {
            conn.Execute("INSERT INTO cases SELECT @New, name, examiner, description, created_utc, schema_version FROM cases;"
                + "UPDATE custody_entries SET case_id = @New;", new { New = other.ToString("D") });
        }

        var verification = await log.VerifyAsync(other);

        verification.Ok.Should().BeFalse();
        verification.FirstBrokenSequence.Should().Be(1);
    }

    /// <summary>Writes an entry exactly as builds before hash version 2 did.</summary>
    private void InsertOldEntry(long sequence, string prev, string action, out string hash)
    {
        const string When = "2026-01-02T03:04:05.0000000+00:00";
        hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join('\u001F', prev, sequence.ToString(System.Globalization.CultureInfo.InvariantCulture), When, "examiner", action, "{}"))));
        using var conn = _store.Open();
        conn.Execute(
            "INSERT INTO custody_entries (case_id, sequence, timestamp_utc, examiner, action, details_json, prev_hash, entry_hash) "
            + "VALUES (@Case, @Sequence, @When, 'examiner', @Action, '{}', @Prev, @Hash);",
            new { Case = _caseId.ToString("D"), Sequence = sequence, When, Action = action, Prev = prev, Hash = hash });
    }

    [Fact]
    public async Task Entries_from_before_the_case_id_was_hashed_still_verify_and_can_be_continued()
    {
        InsertOldEntry(1, new string('0', 64), "a", out var first);
        InsertOldEntry(2, first, "b", out _);
        var log = new CustodyLog(_store);

        var next = await log.AppendAsync(_caseId, "examiner", "c", "{}");

        next.HashVersion.Should().Be(2);
        (await log.ListAsync(_caseId)).Select(e => e.HashVersion).Should().Equal(1, 1, 2);
        (await log.VerifyAsync(_caseId)).Should().Be(new CustodyVerificationResult(true, 3, null, null));
    }

    [Fact]
    public async Task An_old_style_entry_after_a_new_one_is_a_break()
    {
        var log = new CustodyLog(_store);
        var first = await log.AppendAsync(_caseId, "examiner", "a", "{}");
        InsertOldEntry(2, first.EntryHash, "b", out _);

        var verification = await log.VerifyAsync(_caseId);

        verification.Ok.Should().BeFalse();
        verification.FirstBrokenSequence.Should().Be(2);
        verification.Reason.Should().Contain("older hash");
    }

    [Fact]
    public async Task An_entry_whose_time_was_ruined_is_listed_and_named_as_the_break()
    {
        var log = new CustodyLog(_store);
        await log.AppendAsync(_caseId, "examiner", "a", "{}");
        await log.AppendAsync(_caseId, "examiner", "b", "{}");
        using (var conn = _store.Open())
        {
            conn.Execute("UPDATE custody_entries SET timestamp_utc = 'last tuesday' WHERE sequence = 2;");
        }

        (await log.ListAsync(_caseId)).Select(e => e.TimestampReadable).Should().Equal(true, false);
        var verification = await log.VerifyAsync(_caseId);
        verification.Ok.Should().BeFalse();
        verification.FirstBrokenSequence.Should().Be(2);
        verification.Reason.Should().Contain("time cannot be read");
    }
}
