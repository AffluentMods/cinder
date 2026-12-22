using System.IO.Compression;
using Cinder.Cases;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.Core.Tests;

/// <summary>What a bundle must not lose, and what opening one must not destroy.</summary>
public sealed class EncryptedBundleSafetyTests : IDisposable
{
    private const string Passphrase = "correct horse battery staple";
    private readonly string _root = Directory.CreateTempSubdirectory("cinder-bundle-safety").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string At(params string[] parts) => Path.Combine([_root, .. parts]);

    private async Task<string> SourceAsync(params (string Name, string Text)[] files)
    {
        var dir = At("src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        foreach (var (name, text) in files)
        {
            await File.WriteAllTextAsync(Path.Combine(dir, name), text);
        }
        return dir;
    }

    [Fact]
    public async Task A_case_open_in_another_connection_is_packed_whole_and_still_verifies()
    {
        var path = At("open.cinder");
        var store = new CaseStore(path);
        var log = new CustodyLog(store);
        var c = await new CaseService(store, log).CreateAsync("Open", "Ada", null);
        using var stillOpen = store.Open();

        await EncryptedBundle.PackCaseAsync(path, At("open.cinderpack"), Passphrase);
        await EncryptedBundle.UnpackAsync(At("open.cinderpack"), At("out"), Passphrase);

        var copy = CaseStore.OpenReadOnly(At("out", "open.cinder"));
        (await new CustodyLog(copy).VerifyAsync(c.Id)).Ok.Should().BeTrue();
        (await File.ReadAllBytesAsync(At("out", "open.cinder"))).Should().Equal(await ReadSharedAsync(path));
        await log.AppendAsync(c.Id, "Ada", CustodyAction.Annotation, "{}");
    }

    [Fact]
    public async Task A_folder_holding_an_open_case_can_be_packed()
    {
        var dir = await SourceAsync(("notes.txt", "n"));
        var store = new CaseStore(Path.Combine(dir, "c.cinder"));
        await new CaseService(store, new CustodyLog(store)).CreateAsync("Open", "Ada", null);
        using var stillOpen = store.Open();

        await EncryptedBundle.PackAsync(dir, At("dir.cinderpack"), Passphrase);
        await EncryptedBundle.UnpackAsync(At("dir.cinderpack"), At("dir-out"), Passphrase);

        CaseStore.Inspect(At("dir-out", "c.cinder")).Should().Be(CaseFileState.Current);
    }

    [Fact]
    public async Task Only_a_case_file_can_be_packed_as_a_case()
    {
        await File.WriteAllTextAsync(At("notes.cinder"), "not a case");
        var act = () => EncryptedBundle.PackCaseAsync(At("notes.cinder"), At("x.cinderpack"), Passphrase);
        await act.Should().ThrowAsync<CaseFileException>();
        File.Exists(At("x.cinderpack")).Should().BeFalse();
    }

    [Fact]
    public async Task A_bundle_never_replaces_the_case_it_is_made_from()
    {
        var path = At("self.cinder");
        var store = new CaseStore(path);
        await new CaseService(store, new CustodyLog(store)).CreateAsync("Self", "Ada", null);
        var act = () => EncryptedBundle.PackCaseAsync(path, path, Passphrase);
        await act.Should().ThrowAsync<ArgumentException>();
        CaseStore.Inspect(path).Should().Be(CaseFileState.Current);
    }

    [Fact]
    public async Task Unpacking_over_existing_files_changes_nothing()
    {
        var bundle = At("b.cinderpack");
        await EncryptedBundle.PackAsync(await SourceAsync(("a.txt", "new a"), ("b.txt", "new b")), bundle, Passphrase);
        Directory.CreateDirectory(At("busy"));
        await File.WriteAllTextAsync(At("busy", "b.txt"), "mine");

        var act = () => EncryptedBundle.UnpackAsync(bundle, At("busy"), Passphrase);

        await act.Should().ThrowAsync<IOException>().WithMessage("*already exists*");
        (await File.ReadAllTextAsync(At("busy", "b.txt"))).Should().Be("mine");
        File.Exists(At("busy", "a.txt")).Should().BeFalse("nothing is written unless everything can be");
    }

    [Fact]
    public async Task A_failure_part_way_leaves_no_files_behind()
    {
        var zip = At("damaged.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "first.txt", "second.txt" })
            {
                using var w = new StreamWriter(archive.CreateEntry(name).Open());
                for (var i = 0; i < 5000; i++) w.Write(name + i);
            }
        }
        var bytes = await File.ReadAllBytesAsync(zip);
        // Damage the second entry's compressed data: its second name in the file is the directory's.
        var at = bytes.AsSpan().IndexOf("second.txt"u8) + "second.txt".Length;
        bytes.AsSpan(at, 200).Fill(0xFF);
        await File.WriteAllBytesAsync(zip, bytes);
        await EncryptedBundle.EncryptZipAsync(zip, At("damaged.cinderpack"), Passphrase);

        var act = () => EncryptedBundle.UnpackAsync(At("damaged.cinderpack"), At("half"), Passphrase);

        await act.Should().ThrowAsync<InvalidDataException>();
        Directory.GetFiles(At("half")).Should().BeEmpty();
    }

    [Fact]
    public async Task File_times_survive_exactly()
    {
        var dir = await SourceAsync(("a.txt", "a"), ("old.txt", "o"));
        var time = new DateTime(2021, 7, 4, 3, 2, 1, DateTimeKind.Utc).AddTicks(1234567);
        var old = new DateTime(1975, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(dir, "a.txt"), time);
        File.SetLastWriteTimeUtc(Path.Combine(dir, "old.txt"), old);

        await EncryptedBundle.PackAsync(dir, At("t.cinderpack"), Passphrase);
        await EncryptedBundle.UnpackAsync(At("t.cinderpack"), At("t"), Passphrase);

        File.GetLastWriteTimeUtc(At("t", "a.txt")).Should().Be(time);
        File.GetLastWriteTimeUtc(At("t", "old.txt")).Should().Be(old);
    }

    [Fact]
    public async Task More_than_could_be_opened_again_is_refused_when_packing()
    {
        var dir = await SourceAsync(("a.txt", "12345"), ("b.txt", "67890"));
        var act = () => EncryptedBundle.PackWithChunkSizeAsync(dir, At("big.cinderpack"), Passphrase, 1024, maxBytes: 9);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*could not be opened again*");
        Directory.GetFiles(_root).Should().BeEmpty("no partial bundle either");
        await EncryptedBundle.PackWithChunkSizeAsync(dir, At("fits.cinderpack"), Passphrase, 1024, maxBytes: 10);
    }

    [Fact]
    public async Task Names_that_would_not_come_out_are_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows cannot hold such names on disk, so meet them in a bundle made elsewhere.
            using (var archive = ZipFile.Open(At("case.zip"), ZipArchiveMode.Create))
            {
                foreach (var name in new[] { "Notes.txt", "notes.txt" })
                {
                    using var w = new StreamWriter(archive.CreateEntry(name).Open());
                    w.Write(name);
                }
            }
            await EncryptedBundle.EncryptZipAsync(At("case.zip"), At("case.cinderpack"), Passphrase);
            var unpack = () => EncryptedBundle.UnpackAsync(At("case.cinderpack"), At("case"), Passphrase);
            await unpack.Should().ThrowAsync<InvalidDataException>().WithMessage("*two files*");
            Directory.GetFiles(At("case")).Should().BeEmpty();
            return;
        }
        foreach (var names in new[] { new[] { "a:b.txt" }, ["Notes.txt", "notes.txt"], ["a\\b.txt"] })
        {
            var dir = await SourceAsync(names.Select(n => (n, "x")).ToArray());
            var pack = () => EncryptedBundle.PackAsync(dir, At("n.cinderpack"), Passphrase);
            await pack.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Rename*");
        }
    }

    [Fact]
    public async Task A_link_is_refused_instead_of_packing_what_it_points_to()
    {
        var dir = await SourceAsync(("a.txt", "a"));
        await File.WriteAllTextAsync(At("outside.txt"), "outside");
        try
        {
            File.CreateSymbolicLink(Path.Combine(dir, "link.txt"), At("outside.txt"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // Windows without the right to make links
        }
        var act = () => EncryptedBundle.PackAsync(dir, At("l.cinderpack"), Passphrase);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*link*");
    }

    private static async Task<byte[]> ReadSharedAsync(string path)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = new byte[fs.Length];
        await fs.ReadExactlyAsync(bytes);
        return bytes;
    }
}
