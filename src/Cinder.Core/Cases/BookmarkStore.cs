using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dapper;

namespace Cinder.Core.Cases;

/// <summary>A row an examiner flagged as a finding, with the note they wrote about it.</summary>
public sealed record Bookmark(
    long Id,
    Guid CaseId,
    DateTimeOffset CreatedUtc,
    string Examiner,
    string Tool,
    string? EvidencePath,
    string Title,
    string? Note,
    string RowJson);

/// <summary>
/// Case-wide bookmarks. Any tool can flag a row; the report builder consumes them as exhibits.
/// Rows are stored as the JSON the exporting tool would have written, so a bookmark survives
/// the tool's grid columns changing later.
/// </summary>
public sealed class BookmarkStore
{
    private readonly CaseStore _store;

    public BookmarkStore(CaseStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        // Idempotent; guarantees the bookmarks table exists for a case created before it did.
        // A read-only store cannot gain one, so ListAsync answers "none" for such a case.
        if (!_store.IsReadOnly)
        {
            _store.Migrate();
        }
    }

    public async Task<Bookmark> AddAsync(
        Guid caseId, string examiner, string tool, string? evidencePath, string title, string? note, string rowJson,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(examiner);
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(rowJson);

        var created = DateTimeOffset.UtcNow;
        await using var conn = _store.Open();
        // A transaction of its own: without one, a RETURNING statement commits as its reader
        // closes, where a case being read at that moment is an instant "database is locked"
        // instead of a short wait.
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition(
            """
            INSERT INTO bookmarks (case_id, created_utc, examiner, tool, evidence_path, title, note, row_json)
            VALUES (@CaseId, @CreatedUtc, @Examiner, @Tool, @EvidencePath, @Title, @Note, @RowJson)
            RETURNING id;
            """,
            new
            {
                CaseId = caseId.ToString("D"),
                CreatedUtc = created.ToString("O", CultureInfo.InvariantCulture),
                Examiner = examiner,
                Tool = tool,
                EvidencePath = evidencePath,
                Title = title,
                Note = note,
                RowJson = rowJson,
            },
            transaction: tx,
            cancellationToken: ct)).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        return new Bookmark(id, caseId, created, examiner, tool, evidencePath, title, note, rowJson);
    }

    public async Task<IReadOnlyList<Bookmark>> ListAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var conn = _store.Open();
        if (_store.IsReadOnly && conn.ExecuteScalar<long>(
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'bookmarks';") == 0)
        {
            return [];
        }
        var rows = await conn.QueryAsync<Row>(new CommandDefinition(
            """
            SELECT id AS Id, case_id AS CaseId, created_utc AS CreatedUtc, examiner AS Examiner,
                   tool AS Tool, evidence_path AS EvidencePath, title AS Title, note AS Note, row_json AS RowJson
            FROM bookmarks WHERE case_id = @CaseId ORDER BY created_utc ASC, id ASC;
            """,
            new { CaseId = caseId.ToString("D") },
            cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Select(r => r.ToBookmark())];
    }

    /// <summary>
    /// Deletes the bookmark with this row id, <b>whichever case it belongs to</b>. This overload
    /// is unscoped: ids are per-file auto-increment integers, so the same id exists in every
    /// case file that has bookmarks, and an id taken from a list loaded for one case will
    /// match a different bookmark if the store now points at another case's file. Prefer
    /// <see cref="DeleteAsync(Guid, long, CancellationToken)"/>, which also checks the case.
    /// </summary>
    /// <returns>True if a row was deleted.</returns>
    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var conn = _store.Open();
        var n = await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM bookmarks WHERE id = @Id;", new { Id = id }, cancellationToken: ct)).ConfigureAwait(false);
        return n > 0;
    }

    /// <summary>
    /// Deletes the bookmark with this row id only if it belongs to <paramref name="caseId"/>.
    /// A stale id from another case's list matches nothing and deletes nothing.
    /// </summary>
    /// <returns>True if a row was deleted; false if no bookmark with that id exists in that case.</returns>
    public async Task<bool> DeleteAsync(Guid caseId, long id, CancellationToken ct = default)
    {
        await using var conn = _store.Open();
        var n = await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM bookmarks WHERE id = @Id AND case_id = @CaseId;",
            new { Id = id, CaseId = caseId.ToString("D") },
            cancellationToken: ct)).ConfigureAwait(false);
        return n > 0;
    }

    /// <summary>
    /// SHA-256 of the stored row, for the log entry that records the bookmark. A report compares
    /// the two, so a row edited in the case file afterwards does not go to court as evidence.
    /// </summary>
    public static string RowSha256(string rowJson) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rowJson)));

    private sealed class Row
    {
        public long Id { get; set; }
        public string CaseId { get; set; } = "";
        public string CreatedUtc { get; set; } = "";
        public string Examiner { get; set; } = "";
        public string Tool { get; set; } = "";
        public string? EvidencePath { get; set; }
        public string Title { get; set; } = "";
        public string? Note { get; set; }
        public string RowJson { get; set; } = "";

        // An unreadable bookmark stops the list: leaving one out of a report unnoticed is worse.
        public Bookmark ToBookmark() => new(
            Id, Guid.Parse(CaseId),
            DateTimeOffset.TryParse(CreatedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var created)
                ? created
                : throw new InvalidDataException($"Bookmark #{Id} has a time that cannot be read (\"{CreatedUtc}\"), so it was changed outside Cinder."),
            Examiner, Tool, EvidencePath, Title, Note, RowJson);
    }
}
