using System.Security.Cryptography;
using Cinder.Core.Cases;

namespace Cinder.Reports;

/// <summary>Puts the examiner's text and the case's own sections together, the same way for the app and the command line.</summary>
public static class CaseReportComposer
{
    /// <summary>
    /// The written sections, then exhibits, coverage and custody. <paramref name="report"/> is
    /// null when no case is open: the text is then all there is.
    /// </summary>
    public static ReportBuilder Compose(ReportDraft draft, CaseReport? report, string caseName)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var builder = new ReportBuilder(caseName, draft.Examiner, draft.Title, draft.Template);
        var exhibits = draft.IncludeBookmarks && report is { Bookmarks.Count: > 0 };
        foreach (var s in draft.Sections)
        {
            // Some templates have an "Exhibits" heading of their own. Left empty, it would
            // stand above the real one and read as "there are none".
            if (exhibits && string.IsNullOrWhiteSpace(s.Body) && string.Equals(s.Title.Trim(), "Exhibits", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            builder.AddSection(s.Title, s.Body);
        }
        if (report is not null)
        {
            if (exhibits)
            {
                report.AddExhibits(builder);
            }
            report.AddCoverage(builder);
            if (draft.IncludeCustody)
            {
                report.AddCustody(builder);
            }
        }
        return builder;
    }

    /// <summary>
    /// The custody details of an exported report, including the SHA-256 of the file as written,
    /// so that a report can later be shown to be the one that was exported.
    /// </summary>
    public static async Task<object> DescribeExportAsync(ReportDraft draft, CaseReport? report, ReportFormat format, string path, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        await using var file = File.OpenRead(path);
        var sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
        return new
        {
            draft.Title,
            Template = draft.Template,
            Format = format.ToString(),
            Path = path,
            Size = file.Length,
            Sha256 = sha256,
            Sections = draft.Sections.Select(s => s.Title).ToArray(),
            Exhibits = draft.IncludeBookmarks ? report?.Bookmarks.Count ?? 0 : 0,
            draft.IncludeCustody,
            draft.Examiner,
        };
    }
}
