using Cinder.App.Services;
using Cinder.App.ViewModels;
using Cinder.App.ViewModels.Tools;
using FluentAssertions;
using Xunit;

namespace Cinder.App.Tests;

/// <summary>
/// The Imager, Convert and Carver tools driven the way their screens drive them: set the
/// fields, run the command, read the status. These cover the wording and the decisions the
/// tools add on top of the imaging library (refusing to overwrite, saying what was recovered).
/// </summary>
[Collection(ActiveCaseCollection.Name)]
public sealed class AcquisitionToolFlowTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cinder-acq-" + Guid.NewGuid().ToString("N"));

    public AcquisitionToolFlowTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            TestFolder.Delete(_dir);
        }
        catch (IOException)
        {
            // A handle released a moment late on Windows; a leftover temp folder is harmless.
        }
    }

    /// <summary>A source that is a whole number of sectors, so no padding note is expected.</summary>
    private string Source(int bytes = 256 * 1024, int seed = 7)
    {
        var data = new byte[bytes];
        new Random(seed).NextBytes(data);
        var path = Path.Combine(_dir, $"source-{seed}.bin");
        File.WriteAllBytes(path, data);
        return path;
    }

    [Theory]
    [InlineData("Raw", "out.dd")]
    [InlineData("E01", "out.E01")]
    [InlineData("AFF4", "out.aff4")]
    public async Task Imaging_a_file_completes_reports_hashes_and_leaves_no_partial_file(string format, string name)
    {
        var output = Path.Combine(_dir, name);
        var tool = new ImagerTool { Source = Source(), Output = output, Format = format };

        await tool.StartCommand.ExecuteAsync(null);

        tool.StatusLine.Should().StartWith("Image complete:");
        tool.StatusLine.Should().Contain("SHA-256").And.Contain("MD5");
        tool.StatusLine.Should().NotContain("WARNING");
        File.Exists(output).Should().BeTrue();
        Directory.GetFiles(_dir, "*.partial").Should().BeEmpty("a finished image is renamed into place");
    }

    [Fact]
    public async Task Imaging_refuses_to_replace_an_existing_image_unless_asked()
    {
        var output = Path.Combine(_dir, "evidence.dd");
        var first = new ImagerTool { Source = Source(seed: 1), Output = output, Format = "Raw" };
        await first.StartCommand.ExecuteAsync(null);
        var original = File.ReadAllBytes(output);

        var second = new ImagerTool { Source = Source(seed: 2), Output = output, Format = "Raw" };
        await second.StartCommand.ExecuteAsync(null);

        second.StatusLine.Should().StartWith("Not started:");
        second.StatusLine.Should().Contain("evidence.dd");
        File.ReadAllBytes(output).Should().Equal(original, "the existing image must be untouched");

        second.Overwrite = true;
        await second.StartCommand.ExecuteAsync(null);

        second.StatusLine.Should().StartWith("Image complete:");
        File.ReadAllBytes(output).Should().NotEqual(original);
    }

    [Fact]
    public async Task Imaging_a_source_that_is_not_whole_sectors_into_E01_says_padding_was_added()
    {
        var output = Path.Combine(_dir, "ragged.E01");
        var tool = new ImagerTool { Source = Source(bytes: 100_100), Output = output, Format = "E01" };

        await tool.StartCommand.ExecuteAsync(null);

        tool.StatusLine.Should().StartWith("Image complete:");
        tool.StatusLine.Should().Contain("zero bytes were added to fill the last one");
    }

    [Fact]
    public async Task Imaging_without_a_source_or_output_says_what_is_missing_and_does_nothing()
    {
        var tool = new ImagerTool();

        await tool.StartCommand.ExecuteAsync(null);

        tool.StatusLine.Should().Be("Choose what to image and where to save the image.");
    }

    [Fact]
    public async Task Converting_raw_to_E01_checks_the_output_and_says_the_source_had_no_recorded_hash()
    {
        var output = Path.Combine(_dir, "converted.E01");
        var tool = new ConvertTool { Source = Source(), Output = output, Format = "E01" };

        await tool.RunCommand.ExecuteAsync(null);

        tool.StatusLine.Should().StartWith("Converted:");
        tool.StatusLine.Should().Contain("Output check: passed.");
        tool.StatusLine.Should().Contain("Source check: not possible.", "a plain file carries no acquisition hash");
        File.Exists(output).Should().BeTrue();
    }

    [Fact]
    public async Task Converting_refuses_to_replace_an_existing_output()
    {
        var output = Path.Combine(_dir, "taken.dd");
        File.WriteAllText(output, "an earlier image");
        var tool = new ConvertTool { Source = Source(), Output = output, Format = "Raw" };

        await tool.RunCommand.ExecuteAsync(null);

        tool.StatusLine.Should().StartWith("Not started:");
        File.ReadAllText(output).Should().Be("an earlier image");
    }

    [Fact]
    public async Task Carving_recovers_an_embedded_png_and_counts_only_files_it_saved()
    {
        // A minimal valid PNG between runs of zeros. (Its IDAT chunk used to claim 13 bytes and
        // hold 10; the carver only looked for the end marker then, and called it valid.)
        byte[] png =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
            0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
            0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
            0x42, 0x60, 0x82,
        ];
        var image = new byte[64 * 1024];
        png.CopyTo(image, 4096);
        var source = Path.Combine(_dir, "disk.bin");
        File.WriteAllBytes(source, image);
        var outDir = Path.Combine(_dir, "carved");

        var tool = new CarverTool { Source = source, OutputDir = outDir };
        await tool.RunCommand.ExecuteAsync(null);

        tool.StatusLine.Should().StartWith("Recovered 1 file into");
        var hit = tool.Hits.Should().ContainSingle(h => h.OutputPath != null).Subject;
        hit.Offset.Should().Be(4096);
        hit.Extension.Should().Be("png");
        File.ReadAllBytes(hit.OutputPath!).Should().Equal(png);
    }

    [Fact]
    public async Task A_carve_that_fails_is_in_the_custody_log()
    {
        var casePath = Path.Combine(_dir, "carve.cinder");
        var store = new Cinder.Core.Cases.CaseStore(casePath);
        var log = new Cinder.Core.Custody.CustodyLog(store);
        var c = await new Cinder.Core.Cases.CaseService(store, log).CreateAsync("Carve", "Ada", null);
        ActiveCaseContext.Set(new CaseSession(c.Id, c.Name, "Ada", casePath, DateTimeOffset.UtcNow));
        try
        {
            // Named like an E01 but not one: refused as a disk instead of carved as raw bytes.
            var source = Path.Combine(_dir, "wrong.E01");
            File.WriteAllBytes(source, new byte[4096]);
            var tool = new CarverTool { Source = source, OutputDir = Path.Combine(_dir, "carved") };
            await tool.RunCommand.ExecuteAsync(null);

            tool.StatusLine.Should().StartWith("Could not carve wrong.E01");
            var last = (await log.ListAsync(c.Id))[^1];
            last.Action.Should().Be(Cinder.Core.Custody.CustodyAction.ParserRan);
            last.DetailsJson.Should().Contain("\"failed\"").And.Contain("wrong.E01");
        }
        finally
        {
            ActiveCaseContext.Set(null);
        }
    }

    /// <summary>A 1x1 BMP: 58 bytes, sized by its own header.</summary>
    private static byte[] Bmp(byte colour) =>
    [
        0x42, 0x4D, 58, 0, 0, 0, 0, 0, 0, 0, 54, 0, 0, 0, 40, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 24, 0,
        0, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, colour, colour, colour, 0,
    ];

    [Fact]
    public async Task Every_file_the_carver_wrote_is_in_its_list_when_the_limit_stops_it()
    {
        var image = new byte[64 * 1024];
        for (byte i = 0; i < 8; i++)
        {
            Bmp(i).CopyTo(image, 1024 * (i + 1));
        }
        var source = Path.Combine(_dir, "many.bin");
        File.WriteAllBytes(source, image);
        var outDir = Path.Combine(_dir, "limited");

        var tool = new CarverTool { Source = source, OutputDir = outDir, MaxHits = 3 };
        await tool.RunCommand.ExecuteAsync(null);

        tool.StatusLine.Should().Contain("not carved to the end");
        Directory.GetFiles(outDir).Should().BeEquivalentTo(tool.Hits.Select(h => h.OutputPath));
    }

    [Fact]
    public async Task Carving_free_space_leaves_out_files_that_are_still_there()
    {
        // A FAT floppy with two pictures, one of them deleted.
        var source = Path.Combine(_dir, "floppy.img");
        using (var file = File.Create(source))
        using (var fat = DiscUtils.Fat.FatFileSystem.FormatFloppy(file, DiscUtils.FloppyDiskType.HighDensity, "X"))
        {
            foreach (var (name, colour) in new[] { ("kept.bmp", (byte)1), ("gone.bmp", (byte)2) })
            {
                using var s = fat.OpenFile(name, FileMode.Create);
                s.Write(Bmp(colour));
            }
            fat.DeleteFile("gone.bmp");
        }

        var all = new CarverTool { Source = source, OutputDir = Path.Combine(_dir, "all") };
        await all.RunCommand.ExecuteAsync(null);
        all.Hits.Should().HaveCount(2);

        var free = new CarverTool { Source = source, OutputDir = Path.Combine(_dir, "free"), FreeSpaceOnly = true };
        await free.RunCommand.ExecuteAsync(null);

        var hit = free.Hits.Should().ContainSingle().Subject;
        File.ReadAllBytes(hit.OutputPath!)[54].Should().Be(2);
        free.StatusLine.Should().Contain("Only free space was searched");
    }

    [Fact]
    public async Task Carving_free_space_of_something_with_no_file_system_says_why_it_cannot()
    {
        var tool = new CarverTool { Source = Source(), OutputDir = Path.Combine(_dir, "none"), FreeSpaceOnly = true };
        await tool.RunCommand.ExecuteAsync(null);
        tool.StatusLine.Should().StartWith("Could not carve").And.Contain("no NTFS, FAT or ext file system");
    }

    [Fact]
    public async Task The_carve_step_of_a_workflow_reads_inside_an_E01_and_counts_only_saved_files()
    {
        // One whole picture and one whose header promises more than there is.
        var image = new byte[256 * 1024];
        Bmp(7).CopyTo(image, 4096);
        var cut = Bmp(8);
        cut[4] = 0x20;                          // now claims 2 MiB
        cut.CopyTo(image, 8192);
        var raw = Path.Combine(_dir, "disk.dd");
        File.WriteAllBytes(raw, image);
        var e01 = Path.Combine(_dir, "disk.E01");
        await new ImagerTool { Source = raw, Output = e01, Format = "E01" }.StartCommand.ExecuteAsync(null);

        var outDir = Path.Combine(_dir, "step");
        var node = new Cinder.Workflow.WorkflowNode { Id = "c", Kind = "carve" };
        node.Parameters["path"] = System.Text.Json.JsonSerializer.SerializeToElement(e01);
        node.Parameters["output"] = System.Text.Json.JsonSerializer.SerializeToElement(outDir);
        var rows = new List<WorkflowExecutionRow>();
        await WorkflowHandlers.BuildRunner(rows.Add).RunAsync(new Cinder.Workflow.Workflow { Nodes = [node] });

        Directory.GetFiles(outDir).Should().ContainSingle();
        rows.Should().ContainSingle().Which.Result.Should().StartWith("Recovered 1 file into").And.Contain("1 more looked like a file header");
    }

    [Fact]
    public async Task Carving_into_the_folder_that_holds_the_evidence_is_refused()
    {
        var source = Source();
        var tool = new CarverTool { Source = source, OutputDir = _dir };

        await tool.RunCommand.ExecuteAsync(null);

        tool.StatusLine.Should().Contain("should not be written next to the evidence");
        tool.Hits.Should().BeEmpty();
    }
}
