using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using Cinder.Reports;
using Dapper;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using UglyToad.PdfPig;
using Xunit;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Cinder.Core.Tests;

/// <summary>
/// What was bookmarked is what every export shows: no Markdown escapes in a PDF, no lines run
/// together in Word, nothing swallowed, nothing hidden.
/// </summary>
public sealed class ReportFidelityTests : IDisposable
{
    private const string AwkwardPath = @"C:\Users\a_b\[1] *x*.txt";
    private const string Url = "https://evil.example/a_b?c=*d*";
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-report-fidelity").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static ReportBuilder Report()
    {
        var report = new ReportBuilder("Case_1", "alice", "Report", "expert-witness");
        report.AddSection("Findings", "Seen **twice** in `a_b.txt`, by _name_:\n\n1. first\n2. second\n   - nested\n\n> quoted\n\n| a | b |\n|---|---|\n| 1 | 2\\|3 |\n\n### Detail\n\nCosts $5 and std::string::npos is $6.",
        [
            new Exhibit("EX-0001", "a_b.txt", ExhibitKind.ArtifactSet, null, AwkwardPath, 1234567, null, "bob", DateTimeOffset.UnixEpoch, Fields:
            [
                new ReportField("Path", AwkwardPath),
                new ReportField("Url", Url),
                new ReportField("Symbol", "std::string::npos ::hidden::"),
                new ReportField("Script", "line one\nline ``` two"),
            ]),
        ]);
        return report;
    }

    private async Task<string> ExportAsync(ReportBuilder report, ReportFormat format, string name)
    {
        var path = Path.Combine(_dir, name);
        await new ReportExporter().ExportAsync(report, format, path);
        return path;
    }

    private static string PdfText(string path)
    {
        using var pdf = PdfDocument.Open(path);
        return string.Concat(pdf.GetPages().SelectMany(p => p.Letters).Select(l => l.Value));
    }

    private static string NoSpace(string s) => Regex.Replace(s, @"\s", "");

    [Fact]
    public async Task Pdf_shows_evidence_values_exactly()
    {
        var text = NoSpace(PdfText(await ExportAsync(Report(), ReportFormat.PdfA, "r.pdf")));

        text.Should().Contain("Path:" + NoSpace(AwkwardPath)).And.Contain("Url:" + Url).And.Contain("std::string::npos::hidden::");
        text.Should().Contain("Seentwiceina_b.txt,byname:", "the examiner's own Markdown is rendered, not printed");
        text.Should().Contain("1.first").And.Contain("2.second").And.Contain("2|3").And.Contain("Costs$5andstd::string::nposis$6.");
        text.Should().Contain("lineoneline```two");
    }

    [Fact]
    public async Task Word_shows_evidence_values_exactly_and_one_field_per_paragraph()
    {
        using var doc = WordprocessingDocument.Open(await ExportAsync(Report(), ReportFormat.Docx, "r.docx"), false);
        var paragraphs = doc.MainDocumentPart!.Document!.Body!.Descendants<W.Paragraph>().Select(p => p.InnerText).ToList();

        paragraphs.Should().Contain("Path: " + AwkwardPath).And.Contain("Url: " + Url).And.Contain("Symbol: std::string::npos ::hidden::");
        paragraphs.Should().Contain("Seen twice in a_b.txt, by name:");
        var script = doc.MainDocumentPart.Document.Body.Descendants<W.Paragraph>().Single(p => p.InnerText.StartsWith("Script:", StringComparison.Ordinal));
        script.Descendants<W.Break>().Should().HaveCount(1, "a line break in the value is a line break in Word");
        script.Descendants<W.Text>().Should().OnlyContain(t => !t.Text.Contains('\n'));
    }

    [Fact]
    public async Task Word_document_is_valid_and_its_bullets_and_headings_are_real()
    {
        var path = await ExportAsync(Report(), ReportFormat.Docx, "valid.docx");
        using var doc = WordprocessingDocument.Open(path, false);

        new OpenXmlValidator().Validate(doc).Select(e => $"{e.Path?.XPath}: {e.Description}").Should().BeEmpty();
        doc.MainDocumentPart!.NumberingDefinitionsPart!.Numbering!.Elements<W.NumberingInstance>().Should().ContainSingle();
        doc.MainDocumentPart.StyleDefinitionsPart!.Styles!.Elements<W.Style>().Select(s => s.StyleId!.Value).Should().Contain("Heading1");
        var nested = doc.MainDocumentPart.Document!.Body!.Descendants<W.Paragraph>().Single(p => p.InnerText == "nested");
        nested.ParagraphProperties!.NumberingProperties!.NumberingLevelReference!.Val!.Value.Should().Be(1);
    }

    [Fact]
    public void Html_shows_evidence_values_exactly_and_links_none_of_them()
    {
        var html = Report().ToHtml();
        var text = WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", ""));

        text.Should().Contain("Path: " + AwkwardPath).And.Contain("Url: " + Url).And.Contain("std::string::npos ::hidden::");
        text.Should().Contain("Costs $5 and std::string::npos is $6.");
        text.ReplaceLineEndings("\n").Should().Contain("line one\nline ``` two");
        html.Should().NotContain("href=");
    }

    [Theory]
    [InlineData("invoice\u202Ecod.exe", "invoice[U+202E]cod.exe")]
    [InlineData("pay\u200Bpal.com", "pay[U+200B]pal.com")]
    [InlineData("a\u200Db", "a[U+200D]b")]
    [InlineData("a\0b", "a[U+0000]b")]
    [InlineData("\u0646\u0645\u06CC\u200C\u062E\u0648\u0627\u0647\u0645", "\u0646\u0645\u06CC\u200C\u062E\u0648\u0627\u0647\u0645")]
    [InlineData("\U0001F468\u200D\U0001F469", "\U0001F468\u200D\U0001F469")]
    public async Task Hidden_characters_are_written_out_in_every_format(string value, string shown)
    {
        ReportText.Visible(value).Should().Be(shown);
        var report = new ReportBuilder("c", "e", value);
        report.AddSection(value, "Body.", [new Exhibit("EX-0001", value, ExhibitKind.Note, null, value, null, null, "e", DateTimeOffset.UnixEpoch, Fields: [new ReportField("F", value)])]);

        var decoded = WebUtility.HtmlDecode(Regex.Replace(report.ToHtml(), "<[^>]+>", ""));
        decoded.Should().Contain("F: " + shown);
        using var doc = WordprocessingDocument.Open(await ExportAsync(report, ReportFormat.Docx, "h.docx"), false);
        doc.MainDocumentPart!.Document!.Body!.InnerText.Should().Contain("F: " + shown);
        if (value != shown)
        {
            decoded.Should().NotContain(value);
            doc.MainDocumentPart.Document.Body.InnerText.Should().NotContain(value);
            NoSpace(PdfText(await ExportAsync(report, ReportFormat.Pdf, "h.pdf"))).Should().Contain("F:" + shown);
        }
    }

    [Fact]
    public async Task Pdfs_made_at_the_same_time_keep_all_their_text()
    {
        // About one in twenty lost the text of its bold font.
        var texts = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 120), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (i, _) =>
        {
            var report = new ReportBuilder("c", "e", "t");
            report.AddSection("s", "Body.", [new Exhibit("EX-0001", "x", ExhibitKind.Note, null, "x", null, null, "e", DateTimeOffset.UnixEpoch, Fields: [new ReportField("Label", "value")])]);
            texts.Add(NoSpace(PdfText(await ExportAsync(report, ReportFormat.Pdf, $"p{i}.pdf"))));
        });

        texts.Should().HaveCount(120).And.OnlyContain(t => t.Contains("Label:value"));
    }

    [Fact]
    public async Task A_character_no_font_has_is_named_in_the_pdf()
    {
        var report = new ReportBuilder("c", "e", "t");
        report.AddSection("s", "Private \uE123 use.");
        PdfText(await ExportAsync(report, ReportFormat.PdfA, "glyph.pdf")).Should().Contain("[U+E123]");
    }

    [Theory]
    [InlineData("th-TH")]
    [InlineData("ar-SA")]
    [InlineData("fa-IR")]
    [InlineData("de-DE")]
    public void Dates_and_numbers_do_not_follow_the_computers_language(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var markdown = Report().ToMarkdown();
            markdown.Should().Contain("1970-01-01 00:00:00 UTC").And.Contain("1,234,567 bytes");
            markdown.Should().Contain("**Generated:** " + DateTime.UtcNow.ToString("yyyy-", CultureInfo.InvariantCulture));
            Report().ToHtml().Should().Contain("1,234,567 bytes");
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public async Task A_failed_export_leaves_the_earlier_file_alone()
    {
        var path = Path.Combine(_dir, "kept.pdf");
        await File.WriteAllTextAsync(path, "earlier report");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => new ReportExporter().ExportAsync(Report(), ReportFormat.PdfA, path, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await File.ReadAllTextAsync(path)).Should().Be("earlier report");
        Directory.GetFiles(_dir).Should().ContainSingle();
    }

    // ---- built from a case -----------------------------------------------------------------

    private async Task<(CaseStore Store, Guid Id, string Key)> NewCaseAsync()
    {
        var store = new CaseStore(Path.Combine(_dir, "case.cinder"));
        var log = new CustodyLog(store);
        var c = await new CaseService(store, log).CreateAsync("Acme", "alice", null);
        var bookmarks = new BookmarkStore(store);
        foreach (var title in new[] { "first", "second" })
        {
            var row = "{\"User\":\"bob\",\"Path\":\"C:\\\\a_b\"}";
            var b = await bookmarks.AddAsync(c.Id, "alice", "evtx", @"E:\Security.evtx", title, "odd *hour*", row);
            await log.AppendAsync(c.Id, "alice", CustodyAction.Annotation, System.Text.Json.JsonSerializer.Serialize(
                new { Kind = "bookmark", BookmarkId = b.Id, b.Title, b.Note, RowSha256 = BookmarkStore.RowSha256(row) }));
        }
        return (store, c.Id, Path.Combine(_dir, "key", "k.p8"));
    }

    private static string Build(CaseReport data)
    {
        var report = new ReportBuilder(data.Case.Name, data.Case.Examiner, "t");
        data.AddExhibits(report);
        data.AddCoverage(report);
        data.AddCustody(report);
        return report.ToMarkdown();
    }

    [Fact]
    public async Task Exhibits_say_whether_they_still_match_the_log()
    {
        var (store, _, key) = await NewCaseAsync();
        var clean = Build(await CaseReport.ReadAsync(store, key));
        clean.Should().Contain("EX-0002: second").And.Contain(@"- **Path:** C:\\a\_b").And.Contain(@"- **Note:** odd \*hour\*");
        clean.Should().Contain("**Recorded:**").And.NotContain("Captured").And.NotContain("DOES NOT MATCH");

        using (var conn = store.Open())
        {
            conn.Execute("UPDATE bookmarks SET row_json = '{\"User\":\"carol\"}' WHERE id = 1;");
        }
        var changed = Build(await CaseReport.ReadAsync(store, key));
        changed.Should().Contain("DOES NOT MATCH the custody log").And.Contain("**1 exhibit below does not match the custody log**");
    }

    [Fact]
    public async Task Coverage_lists_every_run_that_left_something_out()
    {
        var (store, id, key) = await NewCaseAsync();
        var log = new CustodyLog(store);
        Build(await CaseReport.ReadAsync(store, key)).Should().Contain("records no tool runs");

        await log.AppendAsync(id, "alice", CustodyAction.ParserRan, """{"Tool":"lnk","Evidence":"E:\\links","Rows":3,"Truncated":false,"Coverage":null}""");
        Build(await CaseReport.ReadAsync(store, key)).Should().Contain("1 run").And.Contain("none of them recorded leaving anything out");

        var skips = new Cinder.Core.Evidence.ScanCompleteness();
        skips.Add(Cinder.Core.Evidence.ScanGapKind.UnreadFolder, @"E:\private", "access denied", 2);
        skips.Add(Cinder.Core.Evidence.ScanGapKind.LinkNotFollowed, @"E:\loop", "link");
        await log.AppendAsync(id, "alice", CustodyAction.ParserRan, System.Text.Json.JsonSerializer.Serialize(
            new { Tool = "gallery", Evidence = @"E:\", Rows = 10, Truncated = true, Coverage = skips.ToDetail() }));
        await log.AppendAsync(id, "alice", CustodyAction.ParserRan, """{"Tool":"evtx","Evidence":"E:\\a.evtx","Rows":50000,"Truncated":true}""");
        await log.AppendAsync(id, "alice", CustodyAction.EvidenceImaged, """{"Source":"E:","Complete":false,"Error":"device gone"}""");

        var markdown = Build(await CaseReport.ReadAsync(store, key));
        markdown.Should().Contain("4 runs against evidence. 3 did not cover all of it");
        markdown.Should().Contain("2 folders could not be opened").And.Contain("access denied").And.NotContain("E:\\\\loop: link");
        markdown.Should().Contain("cut short at 50,000 rows").And.Contain("The image was not finished: device gone");
    }

    [Fact]
    public async Task Custody_section_has_the_verdict_its_limits_hashes_and_the_log()
    {
        var (store, id, key) = await NewCaseAsync();
        var log = new CustodyLog(store);
        await log.AppendAsync(id, "alice", CustodyAction.EvidenceHashed, """{"Image":"E:\\disk.e01","ComputedSha256":"abc123","Verdict":"verified"}""");
        await new CustodySigner(store, key).SignTipAsync(id, "alice");

        var good = Build(await CaseReport.ReadAsync(store, key));
        good.Should().Contain("all of them check out").And.Contain("Signed through entry 4 of 5").And.Contain("SHA-256 abc123").And.Contain("| Holds |");
        good.Should().Contain("| 5 |").And.Contain(CustodyAction.CustodySigned);

        using (var conn = store.Open())
        {
            conn.Execute("UPDATE custody_entries SET examiner = 'mallory' WHERE sequence = 2; DELETE FROM custody_attestations;");
        }
        var bad = Build(await CaseReport.ReadAsync(store, key));
        bad.Should().Contain("DOES NOT CHECK OUT").And.Contain("breaks at entry 2").And.Contain("**MISSING:**").And.NotContain("all of them check out");
    }

    [Fact]
    public async Task Bookmarks_that_cannot_be_read_stop_the_report()
    {
        var (store, _, key) = await NewCaseAsync();
        using (var conn = store.Open())
        {
            conn.Execute("DROP TABLE bookmarks;");
        }
        var act = () => CaseReport.ReadAsync(store, key);
        await act.Should().ThrowAsync<SqliteException>();
    }
}
