using System.Security.Cryptography;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.Core.Tests;

/// <summary>What a rewriter can remove from a case file, and whether the check says so.</summary>
public sealed class CustodyCheckTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-check").FullName;
    private readonly CaseStore _store;
    private readonly CustodyLog _log;
    private readonly CustodySigner _signer;

    public CustodyCheckTests()
    {
        _store = new CaseStore(Path.Combine(_dir, "case.cinder"));
        _log = new CustodyLog(_store);
        _signer = new CustodySigner(_store, Path.Combine(_dir, "key", "examiner.p8"), Path.Combine(_dir, "record", "tips.jsonl"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>A verifier on another computer: it trusts the signer's key but has none of its records.</summary>
    private CustodySigner Colleague()
    {
        var other = new CustodySigner(_store, Path.Combine(_dir, "colleague", "key.p8"));
        Directory.CreateDirectory(other.TrustedKeysDirectory);
        File.Copy(_signer.KeyPath + ".pub", Path.Combine(other.TrustedKeysDirectory, "signer.pub"), overwrite: true);
        return other;
    }

    private async Task<Guid> SignedCaseAsync()
    {
        var c = await new CaseService(_store, _log).CreateAsync("case", "alice", null);
        await _log.AppendAsync(c.Id, "alice", CustodyAction.ParserRan, "{}");
        await _signer.SignTipAsync(c.Id, "alice");          // signs 2, logs 3
        await _log.AppendAsync(c.Id, "alice", CustodyAction.ParserRan, "{}");
        return c.Id;
    }

    private void Execute(string sql)
    {
        using var conn = _store.Open();
        conn.Execute(sql).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Signing_is_logged_and_a_clean_case_passes_with_its_limits_stated()
    {
        var id = await SignedCaseAsync();

        (await _log.ListAsync(id)).Select(e => e.Action).Should().Equal(
            CustodyAction.CaseCreated, CustodyAction.ParserRan, CustodyAction.CustodySigned, CustodyAction.ParserRan);
        var check = await _signer.CheckAsync(id);

        check.Failed.Should().BeFalse(string.Join("; ", check.Missing));
        check.SignedThrough.Should().Be(2);
        check.UnsignedEntries.Should().Be(2);
        check.Limits().Should().Contain("Signed through entry 2 of 4").And.Contain("would not show");
    }

    [Fact]
    public async Task An_unsigned_case_passes_but_says_a_cut_end_would_not_show()
    {
        var c = await new CaseService(_store, _log).CreateAsync("case", "alice", null);
        var check = await _signer.CheckAsync(c.Id);
        check.Failed.Should().BeFalse();
        check.Limits().Should().Contain("entries removed from the end");
        File.Exists(_signer.KeyPath).Should().BeFalse("checking must never make a key");
    }

    [Fact]
    public async Task A_deleted_signature_is_missed_because_the_log_mentions_it()
    {
        var id = await SignedCaseAsync();
        Execute("DELETE FROM custody_attestations;");

        var check = await Colleague().CheckAsync(id);

        check.Failed.Should().BeTrue();
        check.Missing.Should().ContainSingle().Which.Should().Contain("no longer in the file");
    }

    [Fact]
    public async Task Entries_cut_from_the_end_are_missed_when_the_signature_stays()
    {
        var id = await SignedCaseAsync();
        Execute("DELETE FROM custody_entries WHERE sequence > 2;");
        (await _log.VerifyAsync(id)).Ok.Should().BeTrue("a shorter chain is still a valid chain, which is the problem");

        var check = await Colleague().CheckAsync(id);

        check.Failed.Should().BeTrue();
        check.Missing.Should().ContainSingle().Which.Should().Contain("removed from the end");
    }

    [Theory]
    [InlineData(1)]   // cut back to before the signed entry
    [InlineData(2)]   // cut back to exactly the signed entry
    public async Task Removing_the_entries_and_the_signature_is_caught_on_the_computer_that_signed(int keep)
    {
        var id = await SignedCaseAsync();
        Execute($"DELETE FROM custody_entries WHERE sequence > {keep};");
        Execute("DELETE FROM custody_attestations;");

        (await Colleague().CheckAsync(id)).Failed.Should().BeFalse("nothing in the file shows it");
        var check = await _signer.CheckAsync(id);

        check.Failed.Should().BeTrue();
        check.Missing.Should().ContainSingle().Which.Should().Contain("This computer signed entry 2");
    }

    [Fact]
    public async Task A_kept_copy_of_the_signature_catches_a_cut_log_anywhere()
    {
        var id = await SignedCaseAsync();
        var kept = CustodySigner.ExportAttestation((await _signer.ListAsync(id)).Single());
        var colleague = Colleague();
        var good = await colleague.CheckAsync(id, supplied: [CustodySigner.ParseAttestation(kept)]);
        good.Failed.Should().BeFalse();
        good.Supplied.Should().ContainSingle().Which.Ok.Should().BeTrue();

        Execute("DELETE FROM custody_entries WHERE sequence > 1;");
        Execute("DELETE FROM custody_attestations;");
        var bad = await colleague.CheckAsync(id, supplied: [CustodySigner.ParseAttestation(kept)]);

        bad.Failed.Should().BeTrue();
        bad.Supplied.Single().Reason.Should().Contain("entries were removed after signing");
    }

    [Fact]
    public async Task A_kept_signature_that_was_edited_or_is_for_another_case_fails()
    {
        var id = await SignedCaseAsync();
        var kept = CustodySigner.ExportAttestation((await _signer.ListAsync(id)).Single());

        var edited = CustodySigner.ParseAttestation(kept.Replace("\"sequence\": 2", "\"sequence\": 1", StringComparison.Ordinal));
        edited.PayloadVersion.Should().Be(0);
        var other = CustodySigner.ParseAttestation(kept);

        (await _signer.CheckAsync(id, supplied: [edited])).Failed.Should().BeTrue();
        var elsewhere = await _signer.CheckAsync(Guid.NewGuid(), supplied: [other]);
        elsewhere.Supplied.Single().Reason.Should().Contain("another case");
        ((Action)(() => CustodySigner.ParseAttestation("{\"format\":\"something else\"}"))).Should().Throw<InvalidDataException>();
        ((Action)(() => CustodySigner.ParseAttestation("not json"))).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task A_broken_log_is_not_signed_and_an_edit_before_the_signature_breaks_it()
    {
        var id = await SignedCaseAsync();
        Execute("UPDATE custody_entries SET details_json = '{\"x\":1}' WHERE sequence = 1;");

        var sign = () => _signer.SignTipAsync(id, "alice");
        (await sign.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*broken at entry 1*not signed*");
        (await _signer.ListAsync(id)).Should().ContainSingle("the refused signature must not be stored");

        // Entry 2, the one that was signed, still has the hash that was signed.
        var v = (await _signer.VerifyAsync(id)).Single();
        v.SignatureValid.Should().BeTrue();
        v.ChainMatches.Should().BeFalse();
        v.Ok.Should().BeFalse();
        v.Reason.Should().Contain("broken at entry 1");
    }

    [Fact]
    public async Task A_damaged_or_locked_record_is_reported_rather_than_ignored()
    {
        var id = await SignedCaseAsync();
        var record = Path.Combine(_dir, "record", "tips.jsonl");
        await File.AppendAllTextAsync(record, "{\"format\":\"cinder-cust\n");

        (await _signer.CheckAsync(id)).Missing.Should().ContainSingle().Which.Should().Contain("cannot be read");

        using (new FileStream(record, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            (await _signer.CheckAsync(id)).Missing.Should().ContainSingle().Which.Should().Contain("could not be read");
            var signed = await _signer.SignTipAsync(id, "alice");
            signed.RecordError.Should().NotBeNullOrEmpty("the signature is made, and the examiner is told it was not recorded");
        }
    }

    [Fact]
    public async Task A_case_from_before_signing_is_checked_without_being_changed()
    {
        // Schema version 1, made by hand: no attestations table, no hash_version column.
        var path = Path.Combine(_dir, "old.cinder");
        var id = Guid.NewGuid();
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            conn.Open();
            conn.Execute("""
                CREATE TABLE schema_migrations (name TEXT PRIMARY KEY, applied_utc TEXT NOT NULL);
                CREATE TABLE cases (id TEXT PRIMARY KEY, name TEXT NOT NULL, examiner TEXT NOT NULL, description TEXT NULL, created_utc TEXT NOT NULL, schema_version INTEGER NOT NULL);
                CREATE TABLE custody_entries (id INTEGER PRIMARY KEY AUTOINCREMENT, case_id TEXT NOT NULL, sequence INTEGER NOT NULL, timestamp_utc TEXT NOT NULL, examiner TEXT NOT NULL, action TEXT NOT NULL, details_json TEXT NOT NULL, prev_hash TEXT NOT NULL, entry_hash TEXT NOT NULL UNIQUE);
                INSERT INTO schema_migrations VALUES ('0001_initial_schema.sql', '2026-01-01T00:00:00Z');
                """);
            var when = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var hash = CustodyLog.ComputeEntryHash(1, id, new string('0', 64), 1, when, "bob", "case.created", "{}");
            conn.Execute("INSERT INTO cases VALUES (@Id, 'old', 'bob', NULL, '2026-01-01T00:00:00Z', 1);", new { Id = id.ToString("D") });
            conn.Execute("INSERT INTO custody_entries VALUES (1, @Id, 1, @When, 'bob', 'case.created', '{}', @Prev, @Hash);",
                new { Id = id.ToString("D"), When = when.ToString("O"), Prev = new string('0', 64), Hash = hash });
        }
        var before = SHA256.HashData(File.ReadAllBytes(path));

        var check = await new CustodySigner(CaseStore.OpenReadOnly(path), _signer.KeyPath).CheckAsync(id);

        check.Chain.Should().Be(new CustodyVerificationResult(true, 1, null, null));
        check.Attestations.Should().BeEmpty();
        SHA256.HashData(File.ReadAllBytes(path)).Should().Equal(before);
    }

    [Fact]
    public async Task A_bookmark_is_compared_with_what_the_log_recorded()
    {
        var id = await SignedCaseAsync();
        var store = new BookmarkStore(_store);
        var logged = await store.AddAsync(id, "alice", "evtx", @"C:\e.evtx", "Logon", "odd hour", "{\"User\":\"bob\"}");
        await _log.AppendAsync(id, "alice", CustodyAction.Annotation, System.Text.Json.JsonSerializer.Serialize(new
        {
            Kind = "bookmark",
            BookmarkId = logged.Id,
            Tool = "evtx",
            Evidence = logged.EvidencePath,
            logged.Title,
            logged.Note,
            RowSha256 = BookmarkStore.RowSha256(logged.RowJson),
        }));
        var old = await store.AddAsync(id, "alice", "evtx", null, "Old", null, "{}");
        await _log.AppendAsync(id, "alice", CustodyAction.Annotation, $$"""{"Kind":"bookmark","BookmarkId":{{old.Id}},"Title":"Old","Note":null}""");
        var planted = await store.AddAsync(id, "alice", "evtx", null, "Planted", null, "{}");
        var entries = await _log.ListAsync(id);

        BookmarkCheck.Check(logged, entries).Should().Be(BookmarkState.Matches);
        BookmarkCheck.Check(logged with { RowJson = "{\"User\":\"carol\"}" }, entries).Should().Be(BookmarkState.Changed);
        BookmarkCheck.Check(logged with { Note = "nothing odd" }, entries).Should().Be(BookmarkState.Changed);
        BookmarkCheck.Check(old, entries).Should().Be(BookmarkState.RowNotRecorded);
        BookmarkCheck.Check(planted, entries).Should().Be(BookmarkState.NotLogged);
    }

    [Fact]
    public async Task An_unreadable_bookmark_is_an_error_that_names_it()
    {
        var id = await SignedCaseAsync();
        var store = new BookmarkStore(_store);
        await store.AddAsync(id, "alice", "evtx", null, "t", null, "{}");
        Execute("UPDATE bookmarks SET created_utc = 'soon';");
        var list = () => store.ListAsync(id);
        (await list.Should().ThrowAsync<InvalidDataException>()).WithMessage("Bookmark #1*");
    }
}
