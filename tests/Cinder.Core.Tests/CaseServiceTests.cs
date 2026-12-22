using Cinder.Core.Cases;
using Cinder.Core.Custody;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.Core.Tests;

public sealed class CaseServiceTests : IDisposable
{
    private readonly string _dbPath;
    private readonly CaseStore _store;

    public CaseServiceTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"cinder-cases-{Guid.NewGuid():N}.db");
        _store = new CaseStore(_dbPath);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    [Fact]
    public async Task Creating_a_case_persists_the_row_and_logs_genesis_custody_entry()
    {
        var custody = new CustodyLog(_store);
        var sut = new CaseService(_store, custody);

        var c = await sut.CreateAsync("Acme-2026-04", "alice", "Test description");

        var fetched = await sut.GetAsync(c.Id);
        fetched.Should().NotBeNull();
        fetched!.Name.Should().Be("Acme-2026-04");
        fetched.Examiner.Should().Be("alice");
        fetched.SchemaVersion.Should().Be(CaseStore.CurrentSchemaVersion);

        var entries = await custody.ListAsync(c.Id);
        entries.Should().ContainSingle()
            .Which.Action.Should().Be(CustodyAction.CaseCreated);
    }
    [Fact]
    public async Task A_second_case_cannot_be_put_into_the_same_file()
    {
        var sut = new CaseService(_store, new CustodyLog(_store));
        var first = await sut.CreateAsync("First", "alice", null);

        var act = () => sut.CreateAsync("Second", "bob", null);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*First*");
        (await sut.GetFirstAsync())!.Id.Should().Be(first.Id);
        using var conn = _store.Open();
        Dapper.SqlMapper.ExecuteScalar<long>(conn, "SELECT COUNT(*) FROM cases;").Should().Be(1);
    }

    [Fact]
    public async Task A_case_whose_first_entry_cannot_be_written_is_not_created()
    {
        // An examiner name with a control character passes the case table and fails the log.
        var sut = new CaseService(_store, new CustodyLog(_store));

        var act = () => sut.CreateAsync("Half made", "alice\u0001", null);

        await act.Should().ThrowAsync<ArgumentException>();
        using var conn = _store.Open();
        Dapper.SqlMapper.ExecuteScalar<long>(conn, "SELECT COUNT(*) FROM cases;").Should().Be(0);
    }

    [Theory]
    [InlineData("name = 'Other case'", "name")]
    [InlineData("examiner = 'mallory'", "examiner")]
    [InlineData("description = NULL", "description")]
    [InlineData("created_utc = '2020-01-01T00:00:00.0000000+00:00'", "creation time")]
    public async Task Editing_the_case_record_breaks_verification(string change, string field)
    {
        var log = new CustodyLog(_store);
        var c = await new CaseService(_store, log).CreateAsync("Acme", "alice", "Laptop");
        (await log.VerifyAsync(c.Id)).Ok.Should().BeTrue();
        using (var conn = _store.Open())
        {
            Dapper.SqlMapper.Execute(conn, $"UPDATE cases SET {change};");
        }

        var result = await log.VerifyAsync(c.Id);

        result.Ok.Should().BeFalse();
        result.Reason.Should().Contain($"The case {field} was changed");
    }
}
