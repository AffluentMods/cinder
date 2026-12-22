using System.Text.Json;
using Cinder.Cli;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.Libs.Tests;

public sealed class CaseAndReportCommandTests : IDisposable
{
    private const string Passphrase = "correct horse battery";
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-cli-case").FullName;
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string At(string name) => Path.Combine(_dir, name);
    private string Key => At("examiner.key");

    private Task<int> RunAsync(string[] args, string passphrase = Passphrase, string? key = null) =>
        Program.RunAsync(args, new CliContext(TextReader.Null, _out, _err, default) { ReadPassphrase = _ => passphrase, KeyPath = key ?? Key });
    private Task<int> CaseAsync(params string[] args) => RunAsync(["case", .. args]);
    private Task<int> ReportAsync(params string[] args) => RunAsync(["report", .. args]);
    private Task<int> CustodyAsync(params string[] args) => RunAsync(["custody", .. args]);

    private async Task<(string Path, Case Case, CaseStore Store)> NewCaseAsync()
    {
        var path = At("case.cinder");
        (await CaseAsync("create", path, "--name", "Demo", "--examiner", "Ada")).Should().Be(0, _err.ToString());
        var store = new CaseStore(path);
        return (path, (await new CaseService(store, new CustodyLog(store)).GetFirstAsync())!, store);
    }

    [Fact]
    public async Task Report_build_writes_the_case_and_not_a_placeholder()
    {
        var (path, c, store) = await NewCaseAsync();
        await new BookmarkStore(store).AddAsync(c.Id, "Ada", "registry", "E:/NTUSER.DAT", "Run key persistence", "suspicious", """{"Key":"Run"}""");
        new ReportDraftStore(store).Save(c.Id, new ReportDraft("My report", "Ada", "expert-witness",
            [new("Findings", "The key was added by hand."), new("Scope", "")]));

        (await ReportAsync("build", path, "--out", At("r.md"))).Should().Be(0, _err.ToString());

        var text = await File.ReadAllTextAsync(At("r.md"));
        text.Should().Contain("My report").And.Contain("The key was added by hand.").And.Contain("Run key persistence")
            .And.Contain("What was not covered").And.Contain("Chain of custody").And.Contain(c.Id.ToString("D")).And.NotContain("Scope");
        var last = (await new CustodyLog(store).ListAsync(c.Id))[^1];
        last.Action.Should().Be(CustodyAction.ReportExported);
        _out.ToString().Should().Contain(JsonDocument.Parse(last.DetailsJson).RootElement.GetProperty("Sha256").GetString());
    }

    [Theory]
    [InlineData("r.pdf")]
    [InlineData("r.docx")]
    [InlineData("r.html")]
    [InlineData("r.json")]
    public async Task Report_build_writes_every_format_and_no_log_leaves_the_case_alone(string name)
    {
        var (path, _, _) = await NewCaseAsync();
        SqliteConnection.ClearAllPools();
        var before = await File.ReadAllBytesAsync(path);
        (await ReportAsync("build", path, "--out", At(name), "--no-log")).Should().Be(0, _err.ToString());
        new FileInfo(At(name)).Length.Should().BeGreaterThan(100);
        (await File.ReadAllBytesAsync(path)).Should().Equal(before);
    }

    [Fact]
    public async Task Report_build_fails_loudly()
    {
        var (path, c, store) = await NewCaseAsync();
        (await ReportAsync("build", path, "--out", At("r.txt"))).Should().Be(Program.ExitUsage);
        (await ReportAsync("build", path, "--out", At("r.md"), "--template", "nope")).Should().Be(Program.ExitUsage);
        (await ReportAsync("build", path, "--out", At("r.md"), "--tilte", "x")).Should().Be(Program.ExitUsage);
        (await ReportAsync("build", path, "--out", path)).Should().Be(Program.ExitUsage);
        (await ReportAsync("build", At("missing.cinder"), "--out", At("r.md"))).Should().Be(2);
        File.Exists(At("missing.cinder")).Should().BeFalse();
        await File.WriteAllTextAsync(At("kept.md"), "mine");
        (await ReportAsync("build", path, "--out", At("kept.md"))).Should().Be(2);
        (await File.ReadAllTextAsync(At("kept.md"))).Should().Be("mine");

        await new BookmarkStore(store).AddAsync(c.Id, "Ada", "registry", null, "t", null, "{}");
        using (var conn = store.Open())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE bookmarks SET created_utc = 'x';";
            cmd.ExecuteNonQuery();
        }
        (await ReportAsync("build", path, "--out", At("r.md"))).Should().Be(2);
        File.Exists(At("r.md")).Should().BeFalse();
        _err.ToString().Should().Contain("Bookmark #1");
    }

    [Fact]
    public async Task Case_pack_and_unpack_round_trip_and_the_copy_is_logged()
    {
        var (path, c, store) = await NewCaseAsync();
        (await CaseAsync("pack", path, "--out", At("c.cinderbundle"))).Should().Be(0, _err.ToString());
        (await new CustodyLog(store).ListAsync(c.Id))[^1].Action.Should().Be(CustodyAction.CasePacked);
        (await CaseAsync("pack", path, "--out", At("c.cinderbundle"))).Should().Be(2, "an existing file needs --force");

        (await CaseAsync("unpack", At("c.cinderbundle"), "--out", At("opened"))).Should().Be(0, _err.ToString());
        CaseStore.Inspect(Path.Combine(At("opened"), "case.cinder")).Should().Be(CaseFileState.Current);
        (await CaseAsync("unpack", At("c.cinderbundle"), "--out", At("opened"))).Should().Be(2, "nothing is overwritten");

        (await RunAsync(["case", "pack", path, "--out", At("weak.cinderbundle")], "short")).Should().Be(2);
        (await RunAsync(["case", "unpack", At("c.cinderbundle"), "--out", At("no")], "wrong wrong wrong")).Should().Be(2);
        Directory.Exists(At("no")).Should().BeFalse();
    }

    [Fact]
    public async Task Case_verbs_do_not_create_files_from_mistakes()
    {
        (await CaseAsync("migrate", At("typo.cinder"))).Should().Be(2);
        File.Exists(At("typo.cinder")).Should().BeFalse();
        (await CaseAsync("create")).Should().Be(Program.ExitUsage);
        (await CaseAsync("create", At("x.cinder"))).Should().Be(Program.ExitUsage, "a case needs a name");
        (await CaseAsync()).Should().Be(Program.ExitUsage);
        Directory.GetFiles(_dir).Should().BeEmpty();
    }

    [Fact]
    public async Task Custody_verify_checks_signatures_and_not_only_the_chain()
    {
        var (path, c, store) = await NewCaseAsync();
        var log = new CustodyLog(store);
        await log.AppendAsync(c.Id, "Ada", CustodyAction.Annotation, "{}");

        (await CustodyAsync("verify", path)).Should().Be(0);
        _out.ToString().Should().Contain("Nothing outside this file vouches for it");
        (await CustodyAsync("verify", path, "--require-signature")).Should().Be(1);

        var signed = await new CustodySigner(store, Key).SignTipAsync(c.Id, "Ada");
        await File.WriteAllTextAsync(At("kept.json"), CustodySigner.ExportAttestation(signed));
        (await CustodyAsync("verify", path, "--require-signature", "--attestation", At("kept.json"))).Should().Be(0, _out.ToString());
        _out.ToString().Should().Contain("Signed through entry 2 of 3");

        // On another computer the key is unknown until it is confirmed.
        async Task<int> Elsewhere(params string[] args) => await RunAsync(["custody", "verify", path, .. args], key: At("other/examiner.key"));
        (await Elsewhere()).Should().Be(0);
        _out.ToString().Should().Contain("key this computer does not know");
        (await Elsewhere("--require-signature")).Should().Be(1);
        (await Elsewhere("--require-signature", "--trust", signed.KeyFingerprint)).Should().Be(0);

        // Cut the end off and remove the signature: the chain that is left is whole.
        using (var conn = store.Open())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM custody_attestations; DELETE FROM custody_entries WHERE sequence > 1;";
            cmd.ExecuteNonQuery();
        }
        (await CustodyAsync("verify", path)).Should().Be(1, "this computer remembers what it signed");
        (await Elsewhere()).Should().Be(0);
        (await Elsewhere("--attestation", At("kept.json"))).Should().Be(1, "the kept signature shows the cut anywhere");
    }

    [Fact]
    public async Task Custody_verify_refuses_what_it_does_not_understand()
    {
        var (path, _, _) = await NewCaseAsync();
        (await CustodyAsync("verify", path, "--requre-signature")).Should().Be(Program.ExitUsage, "a misspelt check must not pass");
        (await CustodyAsync("verify")).Should().Be(Program.ExitUsage);
        await File.WriteAllTextAsync(At("bad.json"), "{}");
        (await CustodyAsync("verify", path, "--attestation", At("bad.json"))).Should().Be(2);
    }
}
