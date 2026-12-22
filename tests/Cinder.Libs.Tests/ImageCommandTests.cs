using Cinder.Cli;
using Cinder.Imaging;
using FluentAssertions;
using Xunit;

namespace Cinder.Libs.Tests;

/// <summary><c>cinder image</c>: what it prints and, above all, the exit code a script relies on.</summary>
public sealed class ImageCommandTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-cli-image").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string At(string name) => Path.Combine(_dir, name);

    private string Source(int bytes = 1 << 20)
    {
        var data = new byte[bytes];
        new Random(11).NextBytes(data);
        File.WriteAllBytes(At("source.bin"), data);
        return At("source.bin");
    }

    private static Task<(int Exit, string Out, string Err)> Run(params string[] args) =>
        RunWith(() => throw new InvalidOperationException("a test must not list drives"), default, args);

    private static async Task<(int Exit, string Out, string Err)> RunWith(Func<IReadOnlyList<BlockDevice>> drives, CancellationToken ct, params string[] args)
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        var exit = await Program.RunAsync(["image", .. args], new CliContext(TextReader.Null, o, e, ct) { ListDrives = drives });
        return (exit, o.ToString(), e.ToString());
    }

    [Theory]
    [InlineData("out.dd", "raw")]
    [InlineData("out.E01", "ewf")]
    [InlineData("out.aff4", "aff4")]
    [InlineData("out.vhdx", "vhdx")]
    public async Task Imaging_and_verifying_in_the_format_the_name_stands_for(string name, string container)
    {
        var (exit, text, err) = await Run(Source(), "--to", At(name));
        exit.Should().Be(ImageCommand.ExitOk, err);
        text.Should().StartWith("Image complete:").And.Contain("sha256").And.Contain("Output check: passed.");
        (await EvidenceVerifier.VerifyAsync(At(name))).Container.Should().Be(container);

        (exit, text, _) = await Run("verify", At(name));
        exit.Should().Be(ImageCommand.ExitOk);
        text.Should().StartWith("Verified:");
    }

    [Fact]
    public async Task Verify_tells_changed_from_unknown()
    {
        var source = Source();
        (await Run("verify", source)).Exit.Should().Be(ImageCommand.ExitFailed, "there is nothing to compare with, which is not a pass");
        File.WriteAllText(source + ".sha256", new string('a', 64));
        var (exit, text, _) = await Run("verify", source);
        exit.Should().Be(ImageCommand.ExitReservations);
        text.Should().StartWith("VERIFICATION FAILED");
        (await Run("verify", At("missing.dd"))).Exit.Should().Be(ImageCommand.ExitFailed);
    }

    [Fact]
    public async Task Converting_checks_both_ends()
    {
        await Run(Source(), "--to", At("a.E01"), "--no-verify");
        var (exit, text, err) = await Run("convert", At("a.E01"), "--to", At("b.dd"));
        exit.Should().Be(ImageCommand.ExitOk, err);
        text.Should().StartWith("Converted:").And.Contain("Source check: passed").And.Contain("Output check: passed");
        File.ReadAllBytes(At("b.dd")).Should().Equal(File.ReadAllBytes(At("source.bin")));
    }

    [Fact]
    public async Task A_damaged_source_is_not_a_clean_exit()
    {
        await Run(Source(), "--to", At("a.E01"), "--no-verify");
        using (var f = new FileStream(At("a.E01"), FileMode.Open)) { f.Position = 500_000; f.Write(new byte[64]); }
        (await Run("verify", At("a.E01"))).Exit.Should().Be(ImageCommand.ExitReservations);
        foreach (var args in new[] { new[] { At("a.E01"), "--to", At("b.dd") }, ["convert", At("a.E01"), "--to", At("c.dd")] })
        {
            var (exit, text, _) = await Run(args);
            exit.Should().Be(ImageCommand.ExitReservations);
            text.Should().Contain("WARNING").And.Contain("damaged chunk");
        }
    }

    [Fact]
    public async Task Nothing_is_replaced_unless_asked_and_the_source_never()
    {
        var source = Source();
        File.WriteAllText(At("old.dd"), "an earlier image");
        var (exit, _, err) = await Run(source, "--to", At("old.dd"));
        exit.Should().Be(ImageCommand.ExitFailed);
        err.Should().Contain("--overwrite");
        File.ReadAllText(At("old.dd")).Should().Be("an earlier image");
        (await Run(source, "--to", At("old.dd"), "--overwrite")).Exit.Should().Be(ImageCommand.ExitOk);

        var before = File.ReadAllBytes(source);
        (await Run(source, "--to", source, "--overwrite")).Exit.Should().Be(ImageCommand.ExitFailed);
        File.ReadAllBytes(source).Should().Equal(before);
    }

    [Theory]
    [InlineData("--no-verfy")]
    [InlineData("--format", "zip")]
    [InlineData("--format", "raw")]
    [InlineData("--retries", "-1")]
    [InlineData("--compression", "11")]
    [InlineData("--to", "again.dd")]
    [InlineData("--case")]
    [InlineData("stray")]
    public async Task A_mistake_on_the_command_line_stops_it_before_anything_is_written(params string[] extra)
    {
        var (exit, text, err) = await Run([Source(), "--to", At("out.E01"), .. extra]);
        exit.Should().Be(Program.ExitUsage);
        text.Should().BeEmpty();
        err.Should().StartWith("cinder: ").And.Contain("--help");
        Directory.GetFiles(_dir).Should().ContainSingle("only the source is there");
    }

    [Fact]
    public async Task Stopping_reports_that_there_is_no_image()
    {
        var (exit, _, err) = await RunWith(() => [], new CancellationToken(true), Source(), "--to", At("out.dd"));
        exit.Should().Be(ImageCommand.ExitFailed);
        err.Should().StartWith("Stopped.");
        File.Exists(At("out.dd")).Should().BeFalse();
    }

    [Fact]
    public async Task Drives_are_listed_with_model_and_serial()
    {
        var (exit, text, _) = await RunWith(() =>
            [new BlockDevice("/dev/sdb", "Old Disk", "WD-42", 512, 512, 512, "USB", true, true), new BlockDevice("/dev/sda", null, null, null, null, null, null, null, null, IsSystemDisk: true)], default, "list");
        exit.Should().Be(ImageCommand.ExitOk);
        text.Should().Contain("/dev/sdb  512 bytes  Old Disk  serial WD-42  USB  read-only").And.Contain("SYSTEM DISK");
    }

    [Fact]
    public async Task Help_and_no_arguments()
    {
        (await Run("--help")).Out.Should().Contain("--keep-partial");
        var (exit, _, err) = await Run();
        exit.Should().Be(Program.ExitUsage);
        err.Should().Contain("usage:");
    }
}
