using System.Security.Cryptography;
using System.Text.Json;
using Cinder.Cases;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using Cinder.Reader;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.Libs.Tests;

public sealed class ReaderTests : IDisposable
{
    private const string Pass = "correct horse battery staple";
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-reader-tests-").FullName;
    private string Case => Path.Combine(_dir, "demo.cinder");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private async Task MakeCaseAsync()
    {
        var store = new CaseStore(Case);
        var log = new CustodyLog(store);
        var c = await new CaseService(store, log).CreateAsync("WKS-014 removable media", "m.okafor", null);
        const string row = """{"Name":"invoice.lnk"}""";
        var bookmarks = new BookmarkStore(store);
        var bm = await bookmarks.AddAsync(c.Id, "m.okafor", "lnk", "E:\\invoice.lnk", "Shortcut to E:", "opened once", row);
        await log.AppendAsync(c.Id, "m.okafor", CustodyAction.Annotation, JsonSerializer.Serialize(new
        {
            Kind = "bookmark",
            BookmarkId = bm.Id,
            bm.Title,
            bm.Note,
            Evidence = bm.EvidencePath,
            RowSha256 = BookmarkStore.RowSha256(row),
        }));
        await bookmarks.AddAsync(c.Id, "m.okafor", "lnk", null, "Never logged", null, "{}");
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task A_case_file_is_read_without_changing_it()
    {
        await MakeCaseAsync();
        var before = SHA256.HashData(await File.ReadAllBytesAsync(Case));

        using var opened = await ReaderCase.OpenAsync(Case, null);

        opened.Name.Should().Be("WKS-014 removable media");
        opened.Verdict.Good.Should().BeTrue();
        opened.Verdict.Headline.Should().Be("Log intact: all 2 entries are present, in order and unaltered.");
        opened.Verdict.Details.Should().ContainSingle(d => d.StartsWith("Nothing outside this file vouches for it"));
        opened.Findings.Select(f => f.Log).Should().Equal("matches the log", "not in the log");
        SqliteConnection.ClearAllPools();
        SHA256.HashData(await File.ReadAllBytesAsync(Case)).Should().Equal(before);
        Directory.GetFiles(_dir).Should().ContainSingle("no journal or side file is left beside the case");
    }

    [Fact]
    public async Task An_altered_log_is_called_out()
    {
        await MakeCaseAsync();
        using (var conn = new SqliteConnection($"Data Source={Case};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE custody_entries SET details_json = '{}' WHERE sequence = 2;";
            cmd.ExecuteNonQuery();
        }

        using var opened = await ReaderCase.OpenAsync(Case, null);

        opened.Verdict.Good.Should().BeFalse();
        opened.Verdict.Headline.Should().Contain("altered").And.Contain("entry 2");
    }

    [Fact]
    public async Task An_encrypted_copy_asks_for_its_passphrase_and_leaves_nothing_behind()
    {
        await MakeCaseAsync();
        var bundle = Path.Combine(_dir, "demo.cinderbundle");
        await EncryptedBundle.PackCaseAsync(Case, bundle, Pass);
        var before = Leftovers();
        var vm = new ReaderViewModel();

        await vm.OpenAsync(bundle);
        vm.NeedsPassphrase.Should().BeTrue();
        vm.HasCase.Should().BeFalse();

        vm.Passphrase = "wrong";
        await vm.UnlockCommand.ExecuteAsync(null);
        vm.Error.Should().StartWith("That passphrase does not open this file.");
        vm.NeedsPassphrase.Should().BeTrue("the examiner can try again");

        vm.Passphrase = Pass;
        await vm.UnlockCommand.ExecuteAsync(null);
        vm.Error.Should().BeNull();
        vm.Case!.Findings.Should().HaveCount(2);
        vm.Passphrase.Should().BeEmpty();

        vm.Dispose();
        Leftovers().Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_file_that_is_not_a_case_is_refused_and_left_alone()
    {
        var file = Path.Combine(_dir, "notes.txt");
        await File.WriteAllTextAsync(file, "hello");
        var vm = new ReaderViewModel();

        await vm.OpenAsync(file);

        vm.HasCase.Should().BeFalse();
        vm.Error.Should().StartWith("This file could not be opened:");
        (await File.ReadAllTextAsync(file)).Should().Be("hello");
    }

    private static string[] Leftovers() =>
        [.. Directory.GetDirectories(Path.GetTempPath(), "cinder-reader-*").Where(d => !Path.GetFileName(d).StartsWith("cinder-reader-tests-", StringComparison.Ordinal))];
}
