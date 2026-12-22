using Microsoft.Data.Sqlite;

namespace Cinder.Core.Custody;

/// <summary>The append-only, hash-chained custody log. Every action on a case ends up here.</summary>
public interface ICustodyLog
{
    /// <summary>Append a new entry. Returns the persisted entry, including hashes and sequence.</summary>
    Task<CustodyEntry> AppendAsync(
        Guid caseId,
        string examiner,
        string action,
        string detailsJson,
        CancellationToken ct = default);

    /// <summary>
    /// Appends inside the caller's transaction, so the entry and the change it describes are
    /// both kept or both lost.
    /// </summary>
    Task<CustodyEntry> AppendAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Guid caseId,
        string examiner,
        string action,
        string detailsJson,
        CancellationToken ct = default);

    /// <summary>
    /// The entries in order. An entry whose time cannot be read is still returned, with
    /// <see cref="CustodyEntry.TimestampReadable"/> false.
    /// </summary>
    Task<IReadOnlyList<CustodyEntry>> ListAsync(Guid caseId, CancellationToken ct = default);

    /// <summary>
    /// Re-hashes every entry and confirms the chain is intact. A log with no entries fails:
    /// every case starts with one, so an empty log has been emptied. Entries cut from the end
    /// cannot be seen from the chain alone; <see cref="CustodySigner.CheckAsync"/> looks for those.
    /// </summary>
    Task<CustodyVerificationResult> VerifyAsync(Guid caseId, CancellationToken ct = default);
}

public sealed record CustodyVerificationResult(bool Ok, long EntriesChecked, long? FirstBrokenSequence, string? Reason);
