using System.Text;
using Cinder.App.Services;
using Cinder.Core.Analysis;
using FluentAssertions;
using Xunit;

namespace Cinder.App.Tests;

public class IocScannerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cinder-ioc-" + Guid.NewGuid().ToString("N"));

    public IocScannerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Content_hits_are_found_whatever_the_case_length_or_encoding_of_the_indicator()
    {
        // Each of these was missed before: 9+ letters (no ASCII pattern was built at all),
        // more than 16 bytes (matched case-sensitively), and UTF-16 in a different case.
        File.WriteAllText(Path.Combine(_dir, "a.log"), "2025-01-01 process MIMIKATZ.EXE started");
        File.WriteAllText(Path.Combine(_dir, "b.log"), "dns query Update-Check.Malicious-Domain.Example answered");
        File.WriteAllBytes(Path.Combine(_dir, "c.bin"),
            [0, 1, 2, 3, .. Encoding.Unicode.GetBytes("C:\\Users\\Public\\BADTOOL-Loader.exe"), 9, 9]);

        var iocs = IocList.Parse("""
            mimikatz.exe
            update-check.malicious-domain.example
            badtool-loader.exe
            """);

        var (rows, stats) = await IocScanner.ScanAsync(iocs, _dir, progress: null, maxRows: 1000, CancellationToken.None);

        var content = rows.Where(r => r.Where == "content").ToList();
        content.Should().Contain(r => r.Indicator == "mimikatz.exe" && r.Location.EndsWith("a.log") && r.Context == "ASCII");
        content.Should().Contain(r => r.Indicator == "update-check.malicious-domain.example" && r.Location.EndsWith("b.log"));
        content.Should().Contain(r => r.Indicator == "badtool-loader.exe" && r.Location.EndsWith("c.bin") && r.Context == "UTF-16LE");
        stats.FilesScanned.Should().Be(3);
        stats.Errors.Should().Be(0);
    }

    [Fact]
    public async Task The_same_hash_listed_twice_does_not_abort_the_scan()
    {
        var file = Path.Combine(_dir, "sample.bin");
        File.WriteAllText(file, "hello");
        const string Sha256OfHello = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";
        var iocs = new[]
        {
            new Indicator(Sha256OfHello, IndicatorType.Sha256, 1),
            new Indicator(Sha256OfHello.ToUpperInvariant(), IndicatorType.Sha256, 2),
        };

        var (rows, _) = await IocScanner.ScanAsync(iocs, _dir, progress: null, maxRows: 100, CancellationToken.None);

        rows.Should().ContainSingle(r => r.Where == "hash").Which.Location.Should().Be(file);
    }

    private Task<(List<IocMatchRow> Rows, IocScanStats Stats)> ScanAsync(string iocs, IocScanner.Limits? limits = null) =>
        IocScanner.ScanCoreAsync(IocList.Parse(iocs), _dir, null, 1000, Cinder.Imaging.EvidenceOpener.Open, CancellationToken.None, limits);

    [Fact]
    public async Task Files_over_a_size_or_count_limit_are_stated_not_passed_over()
    {
        File.WriteAllText(Path.Combine(_dir, "a.txt"), "evil-domain.example " + new string('x', 200));
        File.WriteAllText(Path.Combine(_dir, "b.txt"), "small");
        File.WriteAllText(Path.Combine(_dir, "c.txt"), "small");
        const string Iocs = "evil-domain.example\n2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";

        var (rows, stats) = await ScanAsync(Iocs, new IocScanner.Limits(HashBytes: 100, ContentBytes: 100, Files: 2));

        rows.Should().BeEmpty();
        stats.Completeness.IsComplete.Should().BeFalse();
        var text = stats.Completeness.Describe();
        text.Should().Contain("not hashed").And.Contain("not searched for text").And.Contain("more than 2 files");

        (await ScanAsync(Iocs)).Stats.Completeness.IsComplete.Should().BeTrue();
    }

    [Fact]
    public async Task The_path_of_the_folder_that_was_picked_is_not_a_match()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "C", "Users", "Public"));
        File.WriteAllText(Path.Combine(_dir, "C", "Users", "Public", "tool.exe"), "x");
        File.WriteAllText(Path.Combine(_dir, "other.txt"), "x");

        // The scan folder's own name is not evidence.
        (await ScanAsync(Path.GetFileName(_dir))).Rows.Should().BeEmpty();

        // A full path in the list finds the file in a triage copy, whichever way the slashes lean.
        foreach (var listed in new[] { "C:\\Users\\Public\\tool.exe", "Users/Public/tool.exe" })
        {
            (await ScanAsync(listed)).Rows.Where(r => r.Where == "path").Should().ContainSingle(listed)
                .Which.Location.Should().EndWith("tool.exe");
        }
    }

    [Fact]
    public async Task What_the_timeline_part_could_not_read_reaches_the_result()
    {
        File.WriteAllText(Path.Combine(_dir, "Security.evtx"), "not an event log");
        var tool = new Cinder.App.ViewModels.Tools.IocMatchTool();
        var list = Path.Combine(Path.GetTempPath(), "cinder-ioc-list-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(list, "evil-domain.example");
        try
        {
            tool.TargetFolder = _dir;
            await tool.LoadEvidenceCommand.ExecuteAsync(list);
        }
        finally
        {
            File.Delete(list);
        }

        tool.ErrorMessage.Should().BeNull();
        tool.Completeness!.Count(Cinder.Core.Evidence.ScanGapKind.UnreadFile).Should().Be(1);
        tool.IsTruncated.Should().BeTrue();
        tool.StatusLine.Should().Contain("does not show the indicators are absent");
    }

    [Fact]
    public async Task A_file_that_cannot_be_opened_counts_once_however_many_ways_it_was_tried()
    {
        var path = Path.Combine(_dir, "locked.eml");
        File.WriteAllText(path, "Subject: x");
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        var (_, stats) = await ScanAsync("evil-domain.example\n2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824");

        stats.Errors.Should().Be(1);
        stats.Completeness.Count(Cinder.Core.Evidence.ScanGapKind.UnreadFile).Should().Be(1);
    }
}
