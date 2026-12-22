namespace Cinder.Core.Custody;

/// <summary>
/// Everything that can be said about a case's custody log: the chain, the signatures in the
/// file, the signatures the caller kept outside it, and, one sentence each, the signatures,
/// timestamps or entries that ought to be there and are not.
/// </summary>
public sealed record CustodyCheck(
    CustodyVerificationResult Chain,
    IReadOnlyList<AttestationVerification> Attestations,
    IReadOnlyList<AttestationVerification> Supplied,
    IReadOnlyList<string> Missing)
{
    /// <summary>
    /// Something is wrong: a broken chain, a signature that does not hold, or one that is gone.
    /// A signature by an unknown key is not counted here, because it proves nothing either way.
    /// </summary>
    public bool Failed =>
        !Chain.Ok
        || Missing.Count > 0
        || Attestations.Any(IsWrong)
        || Supplied.Any(IsWrong);

    /// <summary>The last entry covered by a signature that holds and whose key is trusted; 0 when there is none.</summary>
    public long SignedThrough =>
        Chain.Ok ? Attestations.Concat(Supplied).Where(a => a.Ok).Select(a => a.Attestation.Sequence).DefaultIfEmpty(0).Max() : 0;

    /// <summary>
    /// Entries nothing outside the file vouches for. If someone removed entries after these,
    /// or rewrote these, the file alone could not show it.
    /// </summary>
    public long UnsignedEntries => Math.Max(0, Chain.EntriesChecked - SignedThrough);

    /// <summary>True for a signature that is provably wrong, as opposed to one by a key nobody has vouched for.</summary>
    public static bool IsWrong(AttestationVerification a)
    {
        ArgumentNullException.ThrowIfNull(a);
        return !a.SignatureValid || !a.ChainMatches || a.Timestamp is { SignatureValid: false };
    }

    /// <summary>
    /// What a check with no faults does not show, in one sentence, so that a clean chain is
    /// never presented as proof that nothing was cut from its end. Empty for a broken chain.
    /// </summary>
    public string Limits()
    {
        if (!Chain.Ok)
        {
            return "";
        }
        return SignedThrough == 0
            ? "Nothing outside this file vouches for it: entries removed from the end, or a log rewritten from scratch, would not show."
            : $"Signed through entry {SignedThrough:N0} of {Chain.EntriesChecked:N0}. Entries removed or rewritten after entry {SignedThrough:N0} would not show.";
    }
}
