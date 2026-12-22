using System.Globalization;
using System.Text.Json;
using Dapper;

namespace Cinder.Core.Cases;

/// <summary>One section of a report as the examiner wrote it.</summary>
public sealed record ReportDraftSection(string Title, string Body);

/// <summary>A report being written: the text and the choices, without anything read from the case.</summary>
public sealed record ReportDraft(
    string Title,
    string Examiner,
    string Template,
    IReadOnlyList<ReportDraftSection> Sections,
    bool IncludeBookmarks = true,
    bool IncludeCustody = true);

/// <summary>Keeps each case's report draft in that case's own file.</summary>
public sealed class ReportDraftStore
{
    private readonly CaseStore _store;

    public ReportDraftStore(CaseStore store) => _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>The case's draft, or null when none was saved.</summary>
    /// <exception cref="InvalidDataException">There is a draft, but it cannot be read.</exception>
    public ReportDraft? Load(Guid caseId)
    {
        using var conn = _store.Open();
        if (!CaseStore.HasColumn(conn, "report_drafts", "draft_json"))
        {
            return null;
        }
        var json = conn.QueryFirstOrDefault<string>(
            "SELECT draft_json FROM report_drafts WHERE case_id = @Id;", new { Id = caseId.ToString("D") });
        if (json is null)
        {
            return null;
        }
        try
        {
            if (JsonSerializer.Deserialize<ReportDraft>(json) is { Title: not null, Examiner: not null, Template: not null, Sections: not null } draft
                && draft.Sections.All(s => s is { Title: not null, Body: not null }))
            {
                return draft;
            }
        }
        catch (JsonException) { }
        throw new InvalidDataException("The report text saved in this case cannot be read.");
    }

    public void Save(Guid caseId, ReportDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        _store.Migrate();
        using var conn = _store.Open();
        conn.Execute(
            """
            INSERT INTO report_drafts (case_id, updated_utc, draft_json) VALUES (@Id, @Now, @Json)
            ON CONFLICT (case_id) DO UPDATE SET updated_utc = excluded.updated_utc, draft_json = excluded.draft_json;
            """,
            new { Id = caseId.ToString("D"), Now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), Json = JsonSerializer.Serialize(draft) });
    }
}
