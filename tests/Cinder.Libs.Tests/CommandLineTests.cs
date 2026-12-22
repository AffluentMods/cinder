using Cinder.Cli;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.Libs.Tests;

/// <summary>
/// The command line as a script sees it: options in any order, plain errors instead of index
/// errors, and exit codes that never mix a typing mistake up with a result.
/// </summary>
public sealed class CommandLineTests : IDisposable
{
    private const string AbcSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-cli").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await Program.RunAsync(args, new CliContext(TextReader.Null, output, error, default));
        return (exit, output.ToString(), error.ToString());
    }

    private string Abc(string name = "abc.bin")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "abc");
        return path;
    }

    [Fact]
    public async Task Options_may_come_before_the_file()
    {
        var file = Abc();
        var (exit, output, _) = await RunAsync("hash", "--sha256", "--md5", file);
        exit.Should().Be(0);
        output.ToLowerInvariant().Should().Contain(AbcSha256).And.Contain("900150983cd24fb0d6963f7d28e17f72");
    }

    [Fact]
    public async Task Case_create_reads_its_options_wherever_they_are()
    {
        var path = Path.Combine(_dir, "new.cinder");
        var (exit, output, error) = await RunAsync("case", "create", "--name", "Op Test", path, "--examiner=Kim");
        error.Should().BeEmpty();
        exit.Should().Be(0);
        output.Should().Contain(path);
        File.Exists(path).Should().BeTrue();
        File.Exists("--name").Should().BeFalse("the option used to be taken as the file to create");
    }

    [Fact]
    public async Task Case_create_leaves_an_existing_file_alone()
    {
        var file = Abc();
        var (exit, _, error) = await RunAsync("case", "create", file, "--name", "N");
        exit.Should().Be(Program.ExitError);
        error.Should().Contain("already exists");
        (await File.ReadAllTextAsync(file)).Should().Be("abc");
    }

    [Fact]
    public async Task Case_migrate_does_not_create_a_missing_file()
    {
        var missing = Path.Combine(_dir, "missing.cinder");
        (await RunAsync("case", "migrate", missing)).Exit.Should().Be(Program.ExitError);
        File.Exists(missing).Should().BeFalse();
    }

    public static TheoryData<string[]> WrongCommandLines => new()
    {
        new[] { "hash" }, new[] { "hash", "--md5" }, new[] { "hash", "a", "b" }, new[] { "hash", "--md6", "a" },
        new[] { "case" }, new[] { "case", "create" }, new[] { "case", "create", "x", "--name" },
        new[] { "case", "create", "x", "--name", "--examiner", "E" }, new[] { "case", "migrate" },
        new[] { "sig" }, new[] { "sig", "identify" }, new[] { "custody" }, new[] { "custody", "verify" },
        new[] { "report", "build", "x" }, new[] { "case", "create", "x" }, new[] { "hash", "" }, new[] { "hash", "--md5", "a", "--case=x" }, new[] { "nonsense" }, new[] { "mcp", "--atach" },
    };

    [Theory]
    [MemberData(nameof(WrongCommandLines))]
    public async Task A_wrong_command_line_says_so_with_its_own_exit_code(string[] args)
    {
        var (exit, output, error) = await RunAsync(args);
        exit.Should().Be(Program.ExitUsage, "1 from custody verify means the chain is broken");
        output.Should().BeEmpty();
        error.Should().StartWith("cinder: ").And.NotContain("Index was outside");
    }

    [Fact]
    public void A_name_that_starts_with_a_dash_can_be_given_after_two_dashes()
    {
        var hash = Program.Commands.Single(c => c.Verb == "hash");
        CliArguments.Parse(hash, ["--md5", "--", "-odd.bin"])[0].Should().Be("-odd.bin");
    }

    [Fact]
    public async Task Every_command_is_in_the_help_and_nothing_else_is()
    {
        var (exit, output, _) = await RunAsync("--help");
        exit.Should().Be(0);
        foreach (var command in Program.Commands)
        {
            output.Should().Contain($"  {command.Verb} {command.Usage}");
            (await RunAsync([.. command.Verb.Split(' '), "--help"])).Exit.Should().Be(0);
        }
        output.Should().NotContain("docs/plan.md");
    }
}
