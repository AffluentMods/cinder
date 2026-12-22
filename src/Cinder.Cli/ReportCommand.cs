using System.Text.Json;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using Cinder.Reports;

namespace Cinder.Cli;

/// <summary>
/// <c>cinder report build</c>: the report the app would export for a case, from the text saved
/// in it plus its exhibits, coverage and custody sections.
/// </summary>
public static class ReportCommand
{
    private const string Usage = """
        usage: cinder report build <case-path> --out <file.pdf|.docx|.html|.md|.json>
                 [--template <id>] [--title <text>] [--examiner <name>]
                 [--no-exhibits] [--no-custody] [--no-log] [--force]
        --no-log leaves the case file untouched: the export is then not recorded in its custody log.
        """;

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, string? keyPath = null, CancellationToken ct = default)
    {
        try
        {
            if (args.FirstOrDefault() != "build")
            {
                throw new UsageException("expected 'report build'");
            }
            return await BuildAsync(args[1..], output, error, keyPath, ct).ConfigureAwait(false);
        }
        catch (UsageException ex)
        {
            error.WriteLine($"cinder: {ex.Message}");
            error.WriteLine(Usage);
            error.WriteLine("templates: " + string.Join(", ", ReportTemplates.All.Select(t => t.Id)));
            return 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error.WriteLine($"cinder: no report was written: {ex.Message}");
            return 2;
        }
    }

    private static async Task<int> BuildAsync(string[] args, TextWriter output, TextWriter error, string? keyPath, CancellationToken ct)
    {
        var a = new CommandArgs(args, ["--out", "--template", "--title", "--examiner"], ["--no-exhibits", "--no-custody", "--no-log", "--force"]);
        var casePath = a.ExactPaths(1, "one case path")[0];
        var outPath = Path.GetFullPath(a.Value("--out") ?? throw new UsageException("--out is needed"));
        var format = Path.GetExtension(outPath).ToLowerInvariant() switch
        {
            ".pdf" => ReportFormat.PdfA,
            ".docx" => ReportFormat.Docx,
            ".html" or ".htm" => ReportFormat.Html,
            ".md" => ReportFormat.Markdown,
            ".json" => ReportFormat.JsonPlaybook,
            var other => throw new UsageException($"cannot tell the format from '{other}'"),
        };
        var template = a.Value("--template");
        if (template is not null && ReportTemplates.All.All(t => t.Id != template))
        {
            throw new UsageException($"unknown template '{template}'");
        }
        if (string.Equals(outPath, Path.GetFullPath(casePath), StringComparison.OrdinalIgnoreCase))
        {
            throw new UsageException("the report cannot replace the case file");
        }
        if (File.Exists(outPath) && !a.Has("--force"))
        {
            throw new IOException($"{outPath} already exists. Use --force to replace it.");
        }

        var readOnly = CaseStore.OpenReadOnly(casePath);
        readOnly.EnsureIsCase();
        var report = await CaseReport.ReadAsync(readOnly, keyPath, ct).ConfigureAwait(false);
        var saved = new ReportDraftStore(readOnly).Load(report.Case.Id);
        // A heading with nothing under it is a prompt for someone writing; there is no one writing here.
        var sections = saved?.Sections.Where(s => !string.IsNullOrWhiteSpace(s.Body)).ToList() ?? [];
        var draft = new ReportDraft(
            a.Value("--title") ?? saved?.Title ?? $"Report on {report.Case.Name}",
            a.Value("--examiner") ?? saved?.Examiner ?? report.Case.Examiner,
            template ?? saved?.Template ?? "plain",
            sections,
            !a.Has("--no-exhibits"),
            !a.Has("--no-custody"));

        var written = await new ReportExporter().ExportAsync(CaseReportComposer.Compose(draft, report, report.Case.Name), format, outPath, ct).ConfigureAwait(false);
        output.WriteLine($"Wrote {written}: {sections.Count} written section{(sections.Count == 1 ? "" : "s")}, "
            + $"{(draft.IncludeBookmarks ? report.Bookmarks.Count : 0)} exhibit{(draft.IncludeBookmarks && report.Bookmarks.Count == 1 ? "" : "s")}.");
        if (report.Custody.Failed)
        {
            error.WriteLine("cinder: warning: the custody log of this case does not check out. Run 'cinder custody verify'.");
        }

        var details = JsonSerializer.SerializeToElement(await CaseReportComposer.DescribeExportAsync(draft, report, format, written, ct).ConfigureAwait(false));
        output.WriteLine($"sha256    {details.GetProperty("Sha256").GetString()}");
        if (!a.Has("--no-log"))
        {
            try
            {
                await new CustodyLog(new CaseStore(casePath)).AppendAsync(report.Case.Id, Environment.UserName, CustodyAction.ReportExported, details.GetRawText(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error.WriteLine($"cinder: the report was written, but the export could not be recorded in the custody log: {ex.Message}");
                return 2;
            }
        }
        return 0;
    }
}
