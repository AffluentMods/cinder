using Cinder.Artifacts;

namespace Cinder.Reports;

/// <summary>
/// One named value in an exhibit. Both parts are plain text, usually straight out of evidence:
/// each export format writes them verbatim in its own way, so what the reader sees is what was
/// found and not a Markdown rendering of it.
/// </summary>
public sealed record ReportField(string Name, string Value);

/// <summary>A table of plain-text cells, such as the custody log.</summary>
public sealed record ReportTable(string Title, IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows);

/// <summary>
/// An exhibit attached to a report: usually one bookmark. <see cref="Description"/> is Markdown
/// the examiner wrote; anything from evidence belongs in <see cref="Fields"/>.
/// <see cref="CapturedUtc"/> is when the exhibit was recorded, not when the evidence was made
/// or acquired, and reports label it so.
/// </summary>
public sealed record Exhibit(
    string Id,                 // generated, e.g. "EX-0001"
    string Title,
    ExhibitKind Kind,
    string? Description,
    string? FilePath,          // when Kind = File or Image
    long? FileSize,
    string? Sha256,
    string? Examiner,
    DateTimeOffset CapturedUtc,
    IReadOnlyList<IArtifact>? Artifacts = null,
    IReadOnlyList<ReportField>? Fields = null);

public enum ExhibitKind { File, Image, Snippet, ArtifactSet, Hash, Note, Screenshot }

/// <summary>One section in a report: a heading, a Markdown body, then any tables and exhibits.</summary>
public sealed record ReportSection(
    string Title,
    string MarkdownBody,
    IReadOnlyList<Exhibit> Exhibits,
    IReadOnlyList<ReportTable>? Tables = null);

/// <summary>The report being built. Snapshotted to JSON for round-trip into the case file.</summary>
public sealed record Report(
    Guid Id,
    string CaseName,
    string Examiner,
    string Title,
    DateTimeOffset CreatedUtc,
    string TemplateId,
    IReadOnlyList<ReportSection> Sections,
    IReadOnlyDictionary<string, string>? Metadata = null);

public static class ReportTemplates
{
    /// <summary>The template's display name, or the id itself for one this build does not know.</summary>
    public static string NameOf(string id) => All.FirstOrDefault(t => t.Id == id)?.Name ?? id;

    public static IReadOnlyList<ReportTemplate> All { get; } =
    [
        new("expert-witness", "Expert Witness Report",
            "Court-ready format with declarations, qualifications, methodology, findings, and exhibits.",
            ["Declarations", "Qualifications", "Scope", "Methodology", "Findings", "Conclusions", "Exhibits"]),
        new("incident-response", "Incident Response Report",
            "DFIR engagement format with executive summary, timeline, root cause, and containment.",
            ["Executive Summary", "Engagement Timeline", "Root Cause", "Indicators of Compromise", "Containment", "Recommendations", "Appendix"]),
        new("internal-audit", "Internal Audit Report",
            "Lightweight format for internal investigations and policy violations.",
            ["Background", "Findings", "Evidence", "Conclusions", "Recommendations"]),
        new("plain", "Plain Markdown",
            "Free-form Markdown with no enforced structure. Useful for personal notes.",
            []),
    ];
}

public sealed record ReportTemplate(string Id, string Name, string Description, IReadOnlyList<string> DefaultSections);
