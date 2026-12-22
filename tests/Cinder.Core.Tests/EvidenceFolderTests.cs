using Cinder.Core.Evidence;
using FluentAssertions;
using Xunit;

namespace Cinder.Core.Tests;

public sealed class EvidenceFolderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-walk-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string NewFile(params string[] parts)
    {
        var path = Path.Combine([_dir, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    [Fact]
    public void Hidden_and_system_files_and_folders_are_walked()
    {
        var visible = NewFile("seen.txt");
        var hidden = NewFile("AppData", "inner", "hidden.txt");
        var dot = NewFile(".config", "dot.txt");
        File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);
        new DirectoryInfo(Path.Combine(_dir, "AppData")).Attributes |= FileAttributes.Hidden;
        var done = new ScanCompleteness();

        EvidenceFolder.Files(_dir, done).Should().BeEquivalentTo([visible, hidden, dot]);
        done.IsComplete.Should().BeTrue();
        done.HasNotes.Should().BeFalse();
    }

    [Fact]
    public void A_folder_that_cannot_be_opened_is_recorded_and_the_walk_carries_on()
    {
        var tree = new Dictionary<string, EvidenceFolder.Entry[]>
        {
            ["root"] = [new("root/a", false, false), new("root/locked", true, false), new("root/open", true, false)],
            ["root/open"] = [new("root/open/b", false, false)],
        };
        var done = new ScanCompleteness();

        EvidenceFolder.Files("root", done, default,
                dir => tree.TryGetValue(dir, out var e) ? e : throw new UnauthorizedAccessException("denied"))
            .Should().Equal("root/a", "root/open/b");

        done.IsComplete.Should().BeFalse();
        done.Count(ScanGapKind.UnreadFolder).Should().Be(1);
        done.Examples.Should().ContainSingle().Which.What.Should().Be("root/locked");
    }

    [Fact]
    public void A_root_that_cannot_be_opened_is_an_error_not_an_empty_result()
    {
        var act = () => EvidenceFolder.Files(Path.Combine(_dir, "gone"), new ScanCompleteness()).ToList();

        act.Should().Throw<DirectoryNotFoundException>();
    }

    [Fact]
    public void Links_are_not_followed_and_are_noted_without_making_the_scan_incomplete()
    {
        var inside = NewFile("evidence", "a.txt");
        NewFile("outside", "examiners-own-file.txt");
        var link = Path.Combine(_dir, "evidence", "link");
        if (OperatingSystem.IsWindows())
        {
            // A junction needs no privilege, unlike a symbolic link.
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "cmd.exe", $"/c mklink /J \"{link}\" \"{Path.Combine(_dir, "outside")}\"")
            { CreateNoWindow = true })!;
            p.WaitForExit();
            p.ExitCode.Should().Be(0);
        }
        else
        {
            Directory.CreateSymbolicLink(link, Path.Combine(_dir, "outside"));
        }
        var done = new ScanCompleteness();

        EvidenceFolder.Files(Path.Combine(_dir, "evidence"), done).Should().Equal(inside);
        done.Count(ScanGapKind.LinkNotFollowed).Should().Be(1);
        done.IsComplete.Should().BeTrue();
        done.Describe().Should().Be("1 link or junction was not followed.");
        Directory.Delete(link);
    }

    [Fact]
    public void Counts_stay_exact_when_the_named_examples_are_capped()
    {
        var done = new ScanCompleteness();
        for (var i = 0; i < 1000; i++)
        {
            done.Add(ScanGapKind.UnreadFile, $"f{i}", "locked");
        }
        var total = new ScanCompleteness();
        total.Add(ScanGapKind.LimitReached, "Timeline", "stopped at 2,000,000 events");
        total.Merge(done);

        total.Count(ScanGapKind.UnreadFile).Should().Be(1000);
        total.Examples.Count(e => e.Kind == ScanGapKind.UnreadFile).Should().Be(ScanCompleteness.MaxExamples);
        total.Describe().Should().Be("1,000 files could not be read. Timeline: stopped at 2,000,000 events.");
    }
}
