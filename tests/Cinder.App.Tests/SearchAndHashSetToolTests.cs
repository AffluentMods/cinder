using System.IO.Compression;
using System.Text;
using Cinder.App.Services;
using Cinder.App.ViewModels;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Evidence;
using Cinder.Search;
using FluentAssertions;
using Xunit;

namespace Cinder.App.Tests;

public sealed class SearchAndHashSetToolTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-search-tool").FullName;
    private readonly string _evidence;
    private readonly string _index;

    public SearchAndHashSetToolTests()
    {
        _evidence = Directory.CreateDirectory(Path.Combine(_dir, "evidence")).FullName;
        _index = Path.Combine(_dir, "index");
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = default }))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Lucene can hold a handle briefly on Windows; a leftover temp folder is harmless.
        }
    }

    private string Put(string name, byte[] content)
    {
        var path = Path.Combine(_evidence, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    private string Put(string name, string content) => Put(name, Encoding.UTF8.GetBytes(content));

    private async Task<(CaseIndex Index, ScanCompleteness Completeness, int Added)> IndexAsync(long maxBytes = FolderIndexer.DefaultMaxBytes)
    {
        var index = new CaseIndex(_index);
        index.OpenForWrite();
        var completeness = new ScanCompleteness();
        var added = await FolderIndexer.RunAsync(_evidence, index, completeness, null, CancellationToken.None, maxBytes);
        index.Commit();
        return (index, completeness, added);
    }

    private static string[] Names(CaseIndex index, string query) => [.. index.Search(query).Select(h => h.Summary!).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task Hidden_files_and_files_without_text_are_in_the_index()
    {
        var hidden = Put(Path.Combine("AppData", ".hidden.txt"), "needle");
        File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);
        Put("empty.txt", "");
        Put("picture.raw", [0, 1, 2, 3]);

        var (index, completeness, added) = await IndexAsync();
        using (index)
        {
            added.Should().Be(3);
            Names(index, "needle").Should().Equal(".hidden.txt");
            Names(index, "empty.txt").Should().Equal("empty.txt");
            Names(index, "picture").Should().Equal("picture.raw");
            completeness.IsComplete.Should().BeTrue();
            index.Coverage.Should().BeNull();
        }
    }

    [Fact]
    public async Task Text_past_two_million_characters_and_utf16_in_binaries_are_found()
    {
        Put("big.log", string.Concat(Enumerable.Repeat("line of the log\r\n", 200_000)) + "needle at the end");
        Put("NTUSER.DAT", [0, 0, 0xFF, 1, .. Encoding.Unicode.GetBytes("Software\\needle"), 0, 0, 0xFF]);
        Put("utf16.txt", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("a needle in 東京")]);
        Put("old.txt", Encoding.Latin1.GetBytes("Müller has the needle"));
        Put("page.html", "<p>nee<b>dle</b> <a href=\"http://evil.com/x\">here</a></p>");

        var (index, completeness, _) = await IndexAsync();
        using (index)
        {
            Names(index, "needle").Should().Contain(["NTUSER.DAT", "big.log", "old.txt", "utf16.txt"]);
            Names(index, "müller").Should().Equal("old.txt");
            Names(index, "東京").Should().Equal("utf16.txt");
            Names(index, "evil.com").Should().Equal("page.html");
            completeness.IsComplete.Should().BeTrue();
        }
    }

    [Fact]
    public async Task What_is_not_in_the_index_is_said_now_and_when_it_is_opened_again()
    {
        Put("large.txt", new string('x', 2000) + " needle");
        Put("broken.docx", "this is not a zip archive");
        var locked = Put("locked.txt", "needle");

        // Elsewhere a lock does not keep other readers out; missing permission does.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(locked, UnixFileMode.None);
        using (OperatingSystem.IsWindows() ? new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            var (index, completeness, added) = await IndexAsync(maxBytes: 1000);
            using (index)
            {
                added.Should().Be(3);
                completeness.Count(ScanGapKind.LimitReached).Should().Be(1);
                completeness.Count(ScanGapKind.UnreadFile).Should().Be(2);
                Names(index, "needle").Should().BeEmpty();
                Names(index, "large.txt").Should().Equal("large.txt");
                Names(index, "locked").Should().Equal("locked.txt");
            }
        }

        using var again = new CaseIndex(_index);
        again.Coverage.Should().Contain("2 files could not be read").And.Contain("large.txt");
    }

    [Fact]
    public async Task A_document_longer_than_the_reader_takes_is_reported()
    {
        var path = Path.Combine(_evidence, "long.docx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var w = new StreamWriter(zip.CreateEntry("word/document.xml").Open()))
        {
            w.Write("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>needle ");
            w.Write(string.Concat(Enumerable.Repeat("word ", 500_000)));
            w.Write("</w:t></w:r></w:p></w:body></w:document>");
        }

        var (index, completeness, _) = await IndexAsync();
        using (index)
        {
            Names(index, "needle").Should().Equal("long.docx");
            completeness.Describe().Should().Contain("2,000,000 characters");
        }
    }

    [Fact]
    public async Task Indexing_again_replaces_a_file_that_has_lost_its_text()
    {
        Put("a.txt", "needle");
        (await IndexAsync()).Index.Dispose();
        Put("a.txt", "");

        var (index, _, _) = await IndexAsync();
        using (index)
        {
            Names(index, "needle").Should().BeEmpty();
            index.DocumentCount.Should().Be(1);
        }
    }

    [Fact]
    public async Task A_stopped_run_leaves_an_index_that_says_so()
    {
        Put("a.txt", "x");
        using (var index = new CaseIndex(_index))
        {
            index.OpenForWrite();
            await FluentActions.Awaiting(() => FolderIndexer.RunAsync(_evidence, index, new ScanCompleteness(), null, new CancellationToken(true)))
                .Should().ThrowAsync<OperationCanceledException>();
        }

        using var again = new CaseIndex(_index);
        again.Coverage.Should().Contain("did not finish");
    }

    [Fact]
    public async Task The_tool_indexes_searches_and_shows_the_text()
    {
        Put("note.txt", "Meet Alice at the harbour at nine.");
        var vm = new SearchToolViewModel();
        vm.OpenIndex(_index).Should().BeTrue();
        await vm.IndexFolderAsync(_evidence, CancellationToken.None);
        vm.DocCount.Should().Be(1);
        vm.StatusLine.Should().StartWith("Indexed 1 file from");

        vm.Query = "alice harbour";
        await vm.RunCommand.ExecuteAsync(null);
        vm.Hits.Should().ContainSingle().Which.Snippet.Should().Contain("Alice at the harbour");

        vm.Query = "text:";
        await vm.RunCommand.ExecuteAsync(null);
        vm.StatusLine.Should().Contain("0 files", "without the switch this is the word \"text\"");
        vm.AdvancedSyntax = true;
        await vm.RunCommand.ExecuteAsync(null);
        vm.StatusLine.Should().StartWith("That query could not be read");
        vm.LastQuery.Should().BeNull();
        vm.Close();
    }

    [Fact]
    public async Task The_index_cannot_be_changed_while_files_are_being_added()
    {
        for (var i = 0; i < 60; i++) Put($"{i}.txt", "x");
        var vm = new SearchToolViewModel();
        vm.OpenIndex(_index);

        var run = vm.IndexFolderAsync(_evidence, CancellationToken.None);
        vm.IsIndexing.Should().BeTrue();
        vm.PickIndexFolderCommand.CanExecute(null).Should().BeFalse();
        vm.OpenIndex(Path.Combine(_dir, "other")).Should().BeFalse();
        await run;

        vm.IndexPath.Should().Be(_index);
        vm.DocCount.Should().Be(60);
        vm.PickIndexFolderCommand.CanExecute(null).Should().BeTrue();
        vm.Close();
    }

    [Fact]
    public async Task No_results_says_when_part_of_the_folder_is_not_in_the_index()
    {
        Put("broken.docx", "no zip");
        var vm = new SearchToolViewModel();
        vm.OpenIndex(_index);
        await vm.IndexFolderAsync(_evidence, CancellationToken.None);
        vm.Query = "needle";
        await vm.RunCommand.ExecuteAsync(null);

        vm.ReadyMessage.Should().Contain("Not everything is in this index").And.Contain("1 file could not be read");
        vm.Close();
    }

    [Fact]
    public async Task An_index_inside_the_evidence_is_refused()
    {
        var vm = new SearchToolViewModel();
        vm.OpenIndex(Path.Combine(_evidence, "index"));
        await vm.IndexFolderAsync(_evidence, CancellationToken.None);

        vm.StatusLine.Should().Contain("outside the folder");
        vm.DocCount.Should().Be(0);
        vm.Close();
    }

    [Fact]
    public async Task Hash_set_tool_reports_hashes_remembers_the_choice_and_keeps_the_open_set_when_another_fails()
    {
        var settings = new SettingsStore(Path.Combine(_dir, "settings.json"));
        var db = Path.Combine(_dir, "set.db");
        var tool = new HashSetsTool(settings);
        tool.OpenDatabase(db, created: true);
        var list = Path.Combine(_dir, "list.txt");
        File.WriteAllLines(list, ["\"SHA-1\",\"MD5\",\"FileName\"", $"\"{new string('a', 40)}\",\"{new string('b', 32)}\",\"x\"", "\"bad\",\"\",\"y\""]);

        await tool.ImportAsync(list, CancellationToken.None);
        tool.StatusLine.Should().Contain("Added 2 hashes").And.Contain("1 line was left out").And.Contain("line 3");

        tool.OpenDatabase(list, created: false);
        tool.StatusLine.Should().StartWith("Could not open");
        tool.DatabasePath.Should().Be(db);
        tool.Query = new string('a', 40);
        tool.LookupCommand.Execute(null);
        tool.VerdictLine.Should().StartWith("Match: Known");

        new HashSetsTool(settings).DatabasePath.Should().Be(db);
    }

    [Fact]
    public async Task Filesystem_listing_says_when_the_chosen_hash_set_cannot_be_used()
    {
        var image = Path.Combine(_dir, "disk.img");
        using (var gz = new GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "fixtures", "ntfs-walker-fixture.img.gz")), CompressionMode.Decompress))
        using (var o = File.Create(image))
        {
            gz.CopyTo(o);
        }
        var notASet = Path.Combine(_dir, "evidence.db");
        File.WriteAllText(notASet, new string('x', 4096));
        var tool = new FilesystemTool { LoadSettings = () => new CinderSettings { HashFilesOnEnumerate = true, HashSetDatabase = notASet } };

        await tool.LoadEvidenceCommand.ExecuteAsync(image);

        tool.Rows.Should().NotBeEmpty();
        tool.Completeness!.Describe().Should().Contain("could not be used");
        File.ReadAllText(notASet).Should().Be(new string('x', 4096));
    }
}
