namespace Cinder.Core.Custody;

/// <summary>
/// One row in the chain-of-custody log. The chain is append-only and tamper-evident:
/// each entry's hash covers the case id, the entry before it and all of its own fields.
/// </summary>
public sealed record CustodyEntry(
    long Id,
    Guid CaseId,
    long Sequence,
    DateTimeOffset TimestampUtc,
    string Examiner,
    string Action,
    string DetailsJson,
    string PrevHash,
    string EntryHash)
{
    /// <summary>
    /// How <see cref="EntryHash"/> was computed. 1 is the original formula, which leaves out the
    /// case id; 2 includes it. See <see cref="CustodyLog"/>.
    /// </summary>
    public int HashVersion { get; init; } = 1;

    /// <summary>
    /// False when the stored time could not be read, in which case <see cref="TimestampUtc"/> is
    /// a placeholder and must not be shown as a date.
    /// </summary>
    public bool TimestampReadable { get; init; } = true;
}
