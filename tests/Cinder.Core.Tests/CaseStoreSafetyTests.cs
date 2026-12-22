using System.Security.Cryptography;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.Core.Tests;

/// <summary>A file offered as a case may be evidence. Looking at it must not change it.</summary>
public sealed class CaseStoreSafetyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-case-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private string Database(string name, string sql)
    {
        var path = Path.Combine(_dir, name);
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
        return path;
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public async Task Another_programs_database_is_refused_and_left_byte_for_byte_alone()
    {
        var path = Database("History", "CREATE TABLE urls (url TEXT); INSERT INTO urls VALUES ('https://example.com');");
        var before = Hash(path);
        var store = new CaseStore(path);

        var read = () => new CaseService(store, new CustodyLog(store)).GetFirstAsync();
        (await read.Should().ThrowAsync<CaseFileException>()).Which.State.Should().Be(CaseFileState.NotACase);
        store.Invoking(s => s.Migrate()).Should().Throw<CaseFileException>();
        store.Invoking(s => new BookmarkStore(s)).Should().Throw<CaseFileException>();

        SqliteConnection.ClearAllPools();
        Hash(path).Should().Be(before);
        Directory.GetFiles(_dir).Should().ContainSingle("no journal may be left beside evidence");
    }

    [Fact]
    public void A_file_that_is_not_a_database_is_not_a_case()
    {
        var path = Path.Combine(_dir, "photo.jpg");
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(4096));

        CaseStore.Inspect(path).Should().Be(CaseFileState.NotACase);
        CaseStore.Inspect(Path.Combine(_dir, "none")).Should().Be(CaseFileState.Empty);
        File.Exists(Path.Combine(_dir, "none")).Should().BeFalse();
    }

    [Fact]
    public async Task Reading_an_older_case_does_not_upgrade_it()
    {
        var path = Path.Combine(_dir, "old.cinder");
        var store = new CaseStore(path);
        var created = await new CaseService(store, new CustodyLog(store)).CreateAsync("Old", "bob", null);
        await using (var conn = store.Open())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE bookmarks; DELETE FROM schema_migrations WHERE name <> '0001_initial_schema.sql';";
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();
        var before = Hash(path);

        CaseStore.Inspect(path).Should().Be(CaseFileState.NeedsUpgrade);
        var ro = CaseStore.OpenReadOnly(path);
        (await new CaseService(ro, new CustodyLog(ro)).GetFirstAsync())!.Id.Should().Be(created.Id);
        (await new BookmarkStore(ro).ListAsync(created.Id)).Should().BeEmpty();
        ro.Invoking(s => s.Migrate()).Should().Throw<InvalidOperationException>();

        Hash(path).Should().Be(before);
    }

    [Fact]
    public async Task A_case_from_a_newer_version_is_refused_rather_than_guessed_at()
    {
        var path = Path.Combine(_dir, "new.cinder");
        var store = new CaseStore(path);
        await new CaseService(store, new CustodyLog(store)).CreateAsync("New", "bob", null);
        await using (var conn = store.Open())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO schema_migrations VALUES ('9999_from_the_future.sql', '2030-01-01T00:00:00Z');";
            await cmd.ExecuteNonQueryAsync();
        }

        store.Invoking(s => s.Migrate()).Should().Throw<CaseFileException>().Which.State.Should().Be(CaseFileState.Newer);
    }
}
