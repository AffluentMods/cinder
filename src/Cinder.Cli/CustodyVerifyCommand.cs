using Cinder.Core.Cases;
using Cinder.Core.Custody;
using Microsoft.Data.Sqlite;

namespace Cinder.Cli;

/// <summary>
/// <c>cinder custody verify &lt;case-path&gt;</c> — walks the chain-of-custody log of every case
/// in a case file and reports, per case, whether the hash chain is intact.
///
/// <para>The exit code is the contract, because this verb is what a script or a CI job gates
/// on: <see cref="ExitOk"/> only when every case was read and every chain verified;
/// <see cref="ExitBroken"/> when any chain is broken, naming the case and the sequence number
/// where it breaks; <see cref="ExitUnreadable"/> when the file is missing, is not a Cinder case
/// database, or holds nothing to verify. A file that could not be checked is never reported as
/// good.</para>
///
/// <para>What a pass means is bounded by what the chain can prove (see
/// <see cref="CustodyLog"/>), so the signatures in the file are checked too, along with any
/// the caller kept elsewhere (<c>--attestation</c>), and the output says how far the log is
/// vouched for. <c>--require-signature</c> makes an unsigned log a failure.</para>
/// </summary>
public static class CustodyVerifyCommand
{
    public const int ExitOk = 0;
    public const int ExitBroken = 1;
    public const int ExitUnreadable = 2;

    private const string Usage = """
        usage: cinder custody verify <case-path> [--attestation <file>]... [--trust <key>]... [--require-signature]
          --attestation        a signature exported earlier, which the log must still match
          --trust              a colleague's .pub file or SHA256: fingerprint to accept
          --require-signature  fail unless a trusted signature covers each case
        exit 0 = nothing wrong found, 1 = broken, 2 = could not be checked
        """;

    /// <summary>The whole verb, from the arguments after <c>custody</c>.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, string? keyPath = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        CommandArgs a;
        string path;
        try
        {
            if (args.FirstOrDefault() != "verify")
            {
                throw new UsageException("expected 'custody verify'");
            }
            a = new CommandArgs(args[1..], ["--attestation", "--trust"], ["--require-signature"]);
            path = a.ExactPaths(1, "one case path")[0];
        }
        catch (UsageException ex)
        {
            // Not 1: a script must not mistake a typing error for a broken log.
            error.WriteLine($"cinder: {ex.Message}");
            error.WriteLine(Usage);
            return ExitUnreadable;
        }

        var supplied = new List<CustodyAttestation>();
        var trusted = new List<string>();
        try
        {
            foreach (var file in a.Values("--attestation"))
            {
                supplied.Add(CustodySigner.ParseAttestation(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)));
            }
            foreach (var key in a.Values("--trust"))
            {
                trusted.Add(File.Exists(key) ? await File.ReadAllTextAsync(key, ct).ConfigureAwait(false) : key);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            error.WriteLine($"cinder: {ex.Message}");
            return ExitUnreadable;
        }
        return await RunAsync(path, output, error, keyPath, trusted, supplied, a.Has("--require-signature"), ct).ConfigureAwait(false);
    }

    public static Task<int> RunAsync(string casePath, TextWriter output, TextWriter error, CancellationToken ct = default) =>
        RunAsync(casePath, output, error, null, [], [], false, ct);

    private static async Task<int> RunAsync(string casePath, TextWriter output, TextWriter error, string? keyPath,
        IReadOnlyList<string> trusted, IReadOnlyList<CustodyAttestation> supplied, bool requireSignature, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (string.IsNullOrWhiteSpace(casePath) || !File.Exists(casePath))
        {
            // Checked first and explicitly: opening a missing path through CaseStore would
            // create an empty database and then "verify" it.
            error.WriteLine($"cinder: case file not found: {casePath}");
            return ExitUnreadable;
        }

        List<(string Id, string Name)> cases;
        HashSet<string> idsWithEntries;
        try
        {
            (cases, idsWithEntries) = ReadCaseIds(casePath);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidCastException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"cinder: not a readable Cinder case file: {casePath} ({ex.Message})");
            return ExitUnreadable;
        }

        // Custody entries whose case record is gone are still verified — and reported, since a
        // chain without its case is itself a finding.
        var known = cases.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var orphans = idsWithEntries.Where(id => !known.Contains(id)).OrderBy(id => id, StringComparer.Ordinal).ToList();

        if (cases.Count == 0 && orphans.Count == 0)
        {
            error.WriteLine($"cinder: {casePath} contains no cases; nothing was verified.");
            return ExitUnreadable;
        }

        var stray = supplied.FirstOrDefault(s => !known.Contains(s.CaseId.ToString("D")) && !orphans.Contains(s.CaseId.ToString("D")));
        if (stray is not null)
        {
            error.WriteLine($"cinder: the supplied signature is for case {stray.CaseId:D}, which is not in {casePath}. Nothing was verified.");
            return ExitUnreadable;
        }

        var signer = new CustodySigner(CaseStore.OpenReadOnly(casePath), keyPath);
        var broken = 0;
        var entriesTotal = 0L;

        foreach (var (id, name) in cases.Concat(orphans.Select(id => (Id: id, Name: "(no case record)"))))
        {
            ct.ThrowIfCancellationRequested();
            var label = $"{Printable(id)}  \"{Printable(name)}\"";
            var isOrphan = !known.Contains(id);

            if (!Guid.TryParse(id, out var caseId) || !string.Equals(caseId.ToString("D"), id, StringComparison.Ordinal))
            {
                output.WriteLine($"BROKEN  {label}  case id is not a canonical GUID; its custody entries cannot be addressed.");
                broken++;
                continue;
            }

            CustodyCheck check;
            try
            {
                check = await signer.CheckAsync(caseId, trusted, supplied.Where(s => s.CaseId == caseId), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                output.WriteLine($"BROKEN  {label}  custody entries could not be read: {ex.Message}");
                broken++;
                continue;
            }

            var result = check.Chain;
            entriesTotal += result.EntriesChecked;
            var signatures = check.Attestations.Concat(check.Supplied).ToList();
            var problems = check.Missing
                .Concat(signatures.Where(CustodyCheck.IsWrong).Select(s => $"the signature at entry {s.Attestation.Sequence} does not hold: {s.Reason}"))
                .ToList();
            if (result.Ok && requireSignature && check.SignedThrough == 0)
            {
                problems.Add("no trusted signature covers this log, and one is required.");
            }

            if (!result.Ok && result.FirstBrokenSequence is null)
            {
                output.WriteLine($"BROKEN  {label}  {result.Reason}");
                broken++;
            }
            else if (!result.Ok)
            {
                output.WriteLine(
                    $"BROKEN  {label}  chain breaks at sequence {result.FirstBrokenSequence}: {result.Reason} " +
                    $"({result.EntriesChecked} entr{(result.EntriesChecked == 1 ? "y" : "ies")} verified before the break)");
                broken++;
            }
            else if (isOrphan)
            {
                output.WriteLine($"BROKEN  {label}  {result.EntriesChecked} chained custody entries but the case record is missing.");
                broken++;
            }
            else if (problems.Count > 0)
            {
                output.WriteLine($"BROKEN  {label}  the chain holds, but:");
                broken++;
            }
            else
            {
                output.WriteLine($"OK      {label}  {result.EntriesChecked} entr{(result.EntriesChecked == 1 ? "y" : "ies")}");
            }

            foreach (var problem in problems)
            {
                output.WriteLine($"        {Printable(problem)}");
            }
            foreach (var s in signatures.Where(s => s.SignedByUnknownKey && !CustodyCheck.IsWrong(s)))
            {
                output.WriteLine($"        note: entry {s.Attestation.Sequence} is signed with a key this computer does not know ({Printable(s.Attestation.KeyFingerprint)}), which proves nothing until you confirm it.");
            }
            if (check.Limits() is { Length: > 0 } limits)
            {
                output.WriteLine($"        {limits}");
            }
        }

        var total = cases.Count + orphans.Count;
        if (broken > 0)
        {
            error.WriteLine($"cinder: custody verification FAILED for {broken} of {total} case{(total == 1 ? "" : "s")} in {casePath}.");
            return ExitBroken;
        }

        output.WriteLine($"Custody chain intact: {total} case{(total == 1 ? "" : "s")}, {entriesTotal} entr{(entriesTotal == 1 ? "y" : "ies")}.");
        return ExitOk;
    }

    /// <summary>Case names and ids come out of the file being judged; keep them to one printable line.</summary>
    private static string Printable(string s) =>
        string.Concat(s.Select(c => char.IsControl(c) ? '?' : c));

    /// <summary>
    /// Lists the cases and the case ids that have custody entries, over a read-only,
    /// unpooled connection so that a file which is not a case database is rejected without
    /// being written to or held open.
    /// </summary>
    private static (List<(string Id, string Name)> Cases, HashSet<string> IdsWithEntries) ReadCaseIds(string casePath)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = casePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString();

        using var conn = new SqliteConnection(connectionString);
        conn.Open();

        var cases = new List<(string, string)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, name FROM cases ORDER BY created_utc, id;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                cases.Add((r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1)));
            }
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT DISTINCT case_id FROM custody_entries;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ids.Add(r.GetString(0));
            }
        }
        return (cases, ids);
    }
}
