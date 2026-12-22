using Cinder.Search;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.Core.Tests;

public sealed class HashSetServiceTests : IDisposable
{
    private const string Sha1 = "0123456789abcdef0123456789abcdef01234567";
    private const string Md5 = "0123456789abcdef0123456789abcdef";
    private const string Header = "\"SHA-1\",\"MD5\",\"CRC32\",\"FileName\",\"FileSize\",\"ProductCode\",\"OpSystemCode\",\"SpecialCode\"";

    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-hashset").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Db => Path.Combine(_dir, "set.db");

    private string List(params string[] lines)
    {
        var path = Path.Combine(_dir, "list.txt");
        File.WriteAllLines(path, lines);
        return path;
    }

    private static string Row(string sha1, string md5, string name) => $"\"{sha1}\",\"{md5}\",\"00000000\",\"{name}\",1,2,\"3\",\"\"";

    [Fact]
    public void Imports_by_column_and_counts_hashes()
    {
        using var set = HashSetService.Create(Db);

        var first = set.ImportNsrlCsv(List(Header, Row(Sha1.ToUpperInvariant(), Md5.ToUpperInvariant(), "a, \"\"b\"\".dll")), "NSRL");
        var again = set.ImportNsrlCsv(Path.Combine(_dir, "list.txt"), "NSRL");

        first.Should().Be(new HashSetImportResult(Added: 2, AlreadyPresent: 0, Rejected: 0, FirstRejected: null));
        again.Should().Be(new HashSetImportResult(Added: 0, AlreadyPresent: 2, Rejected: 0, FirstRejected: null));
        set.Lookup("sha1", Sha1)!.Label.Should().Be("a, \"b\".dll");
        set.Lookup("md5", Md5)!.Verdict.Should().Be(HashSetVerdict.Known);
    }

    [Fact]
    public void Columns_in_another_order_are_still_the_right_hashes()
    {
        using var set = HashSetService.Create(Db);
        var sha256 = new string('a', 64);

        set.ImportNsrlCsv(List("sha256,md5,filename,sha1", $"{sha256},{Md5},x.exe,{Sha1}"), "s").Added.Should().Be(3);

        set.Lookup("sha1", Sha1)!.Label.Should().Be("x.exe");
        set.Lookup("md5", Md5).Should().NotBeNull();
        set.Lookup("sha256", sha256).Should().NotBeNull();
    }

    [Fact]
    public void A_list_without_named_columns_is_refused()
    {
        using var set = HashSetService.Create(Db);

        set.Invoking(s => s.ImportNsrlCsv(List(Row(Sha1, Md5, "a")), "s")).Should().Throw<HashSetFormatException>().WithMessage("*does not name*");
        set.Lookup("sha1", Sha1).Should().BeNull();
    }

    [Fact]
    public void Lines_without_a_valid_hash_are_left_out_and_counted()
    {
        using var set = HashSetService.Create(Db);

        var r = set.ImportNsrlCsv(List(Header, Row("not a hash", Md5, "a"), Row(Sha1, Md5, "b"), Row(Md5, Sha1, "swapped"), "\"open"), "s");

        r.Added.Should().Be(2);
        r.Rejected.Should().Be(3);
        r.FirstRejected.Should().StartWith("line 2").And.Contain("sha1");
        set.Lookup("sha1", "not a hash").Should().BeNull();
        set.Lookup("md5", Md5)!.Label.Should().Be("b");
    }

    [Fact]
    public void A_list_with_no_valid_hash_at_all_fails()
    {
        using var set = HashSetService.Create(Db);

        set.Invoking(s => s.ImportNsrlCsv(List(Header, Row("x", "y", "a")), "s")).Should().Throw<HashSetFormatException>();
        set.Invoking(s => s.ImportNsrlCsv(List(Header), "s")).Should().Throw<HashSetFormatException>();
    }

    [Fact]
    public void A_cancelled_import_adds_nothing()
    {
        using var set = HashSetService.Create(Db);
        using var cts = new CancellationTokenSource();
        var list = List([Header, .. Enumerable.Range(0, 20_000).Select(i => Row(i.ToString("x40"), i.ToString("x32"), "f"))]);

        set.Invoking(s => s.ImportNsrlCsv(list, "s", new Now(cts.Cancel), cts.Token)).Should().Throw<OperationCanceledException>();

        set.Lookup("sha1", 0.ToString("x40")).Should().BeNull();
        set.ImportNsrlCsv(list, "s").Added.Should().Be(40_000, "the hash set is still usable");
    }

    private sealed class Now(Action act) : IProgress<long>
    {
        public void Report(long value) => act();
    }

    [Fact]
    public void Another_programs_database_is_refused_and_not_changed()
    {
        var path = Path.Combine(_dir, "History.db");
        using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE urls(id INTEGER, url TEXT);";
            cmd.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(path);

        FluentActions.Invoking(() => HashSetService.Open(path)).Should().Throw<HashSetFormatException>();
        FluentActions.Invoking(() => HashSetService.Create(path)).Should().Throw<IOException>();

        File.ReadAllBytes(path).Should().Equal(before);
        Directory.GetFiles(_dir).Should().Equal(path);
    }

    [Fact]
    public void A_file_that_is_no_database_or_is_not_there_is_refused()
    {
        var path = Path.Combine(_dir, "x.db");
        File.WriteAllText(path, new string('x', 5000));

        FluentActions.Invoking(() => HashSetService.Open(path)).Should().Throw<HashSetFormatException>();
        FluentActions.Invoking(() => HashSetService.Open(Db)).Should().Throw<FileNotFoundException>();
        File.Exists(Db).Should().BeFalse();
    }
}
