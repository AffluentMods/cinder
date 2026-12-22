using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cinder.Core.Cases;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Cinder.Core.Custody;

/// <summary>
/// SQLite-backed chain-of-custody log. Each appended entry is hashed against its predecessor,
/// with fields joined by U+001F (ASCII Unit Separator):
/// <list type="bullet">
/// <item>Version 2, written since schema 5: SHA-256 of <c>"cinder-custody-entry/2", case_id,
/// prev_hash, sequence, timestamp, examiner, action, details</c>.</item>
/// <item>Version 1: the same without the tag and the case id. Still verified, never written.
/// Once a log has a version 2 entry, a later version 1 entry is a break.</item>
/// </list>
/// The first entry's prev_hash is 64 zero hex characters.
///
/// <para><b>What the chain proves.</b> <see cref="VerifyAsync(Guid, CancellationToken)"/> detects an
/// edited, reordered, spliced or removed entry, except entries removed from the end: what is left is
/// a shorter chain with nothing wrong in it. It also cannot resist a deliberate rewrite, because the
/// hash is unkeyed and lives in the same file as the data. Both need an anchor outside the
/// file, which is what <see cref="CustodySigner"/> adds. See the custody section of SECURITY.md.</para>
/// </summary>
public sealed class CustodyLog : ICustodyLog
{
    private const string GenesisPrevHash = "0000000000000000000000000000000000000000000000000000000000000000";
    private const char Separator = '';

    private const int LatestHashVersion = 2;
    private const string HashV2Tag = "cinder-custody-entry/2";

    private readonly CaseStore _store;
    private readonly TimeProvider _clock;

    public CustodyLog(CaseStore store, TimeProvider? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<CustodyEntry> AppendAsync(
        Guid caseId,
        string examiner,
        string action,
        string detailsJson,
        CancellationToken ct = default)
    {
        // Cheap when the case is current, and an entry written into an older schema would have
        // nowhere to record how it was hashed.
        _store.Migrate();
        await using var conn = _store.Open();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        var entry = await AppendAsync(conn, tx, caseId, examiner, action, detailsJson, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return entry;
    }

    public async Task<CustodyEntry> AppendAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Guid caseId,
        string examiner,
        string action,
        string detailsJson,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conn);
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentException.ThrowIfNullOrWhiteSpace(examiner);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        detailsJson = string.IsNullOrEmpty(detailsJson) ? "{}" : detailsJson;

        // SECURITY: the chain hash uses U+001F as a field separator. If any field were allowed
        // to contain U+001F, an attacker could craft two semantically different entries that
        // hash to the same value (separator injection), defeating the chain's one real
        // guarantee - that an existing entry cannot be altered undetected. We reject the
        // separator, and the other C0 controls that have no business in these fields, up front.
        if (ContainsSeparatorOrControl(examiner))
        {
            throw new ArgumentException("Examiner contains forbidden control characters.", nameof(examiner));
        }
        if (ContainsSeparatorOrControl(action))
        {
            throw new ArgumentException("Action contains forbidden control characters.", nameof(action));
        }
        if (detailsJson.Contains(Separator))
        {
            throw new ArgumentException("DetailsJson contains the chain-hash separator (U+001F).", nameof(detailsJson));
        }

        var tip = await GetTipAsync(conn, tx, caseId, ct).ConfigureAwait(false);
        var sequence = (tip?.Sequence ?? 0) + 1;
        var prevHash = tip?.EntryHash ?? GenesisPrevHash;
        var timestamp = _clock.GetUtcNow();
        var entryHash = ComputeEntryHash(LatestHashVersion, caseId, prevHash, sequence, timestamp, examiner, action, detailsJson);

        const string insert = """
            INSERT INTO custody_entries
                (case_id, sequence, timestamp_utc, examiner, action, details_json, prev_hash, entry_hash, hash_version)
            VALUES
                (@CaseId, @Sequence, @TimestampUtc, @Examiner, @Action, @DetailsJson, @PrevHash, @EntryHash, @HashVersion)
            RETURNING id;
            """;

        var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition(
            insert,
            new
            {
                CaseId = caseId.ToString("D"),
                Sequence = sequence,
                TimestampUtc = timestamp.ToString("O", CultureInfo.InvariantCulture),
                Examiner = examiner,
                Action = action,
                DetailsJson = detailsJson,
                PrevHash = prevHash,
                EntryHash = entryHash,
                HashVersion = LatestHashVersion,
            },
            transaction: tx,
            cancellationToken: ct)).ConfigureAwait(false);

        return new CustodyEntry(id, caseId, sequence, timestamp, examiner, action, detailsJson, prevHash, entryHash)
        {
            HashVersion = LatestHashVersion,
        };
    }

    public async Task<IReadOnlyList<CustodyEntry>> ListAsync(Guid caseId, CancellationToken ct = default)
    {
        await using var conn = _store.Open();
        // A case that was only opened to look at may predate the column and must not gain it.
        var versionColumn = CaseStore.HasColumn(conn, "custody_entries", "hash_version") ? "hash_version" : "1";
        var sql = $"""
            SELECT id            AS Id,
                   sequence      AS Sequence,
                   timestamp_utc AS TimestampUtc,
                   examiner      AS Examiner,
                   action        AS Action,
                   details_json  AS DetailsJson,
                   prev_hash     AS PrevHash,
                   entry_hash    AS EntryHash,
                   {versionColumn} AS HashVersion
            FROM custody_entries
            WHERE case_id = @CaseId
            ORDER BY sequence ASC;
            """;

        var rows = await conn.QueryAsync<CustodyRow>(new CommandDefinition(
            sql,
            new { CaseId = caseId.ToString("D") },
            cancellationToken: ct)).ConfigureAwait(false);

        return [.. rows.Select(r => r.ToEntry(caseId))];
    }

    public async Task<CustodyVerificationResult> VerifyAsync(Guid caseId, CancellationToken ct = default)
    {
        var entries = await ListAsync(caseId, ct).ConfigureAwait(false);
        var result = VerifyChain(entries, ct);
        return result.Ok && await DescribeCaseMismatchAsync(caseId, entries[0], ct).ConfigureAwait(false) is { } mismatch
            ? new CustodyVerificationResult(false, 0, 1, mismatch)
            : result;
    }

    internal static CustodyVerificationResult VerifyChain(IReadOnlyList<CustodyEntry> entries, CancellationToken ct)
    {
        if (entries.Count == 0)
        {
            return new CustodyVerificationResult(false, 0, null,
                "The log has no custody entries. Every case is created with one, so they have been removed.");
        }

        var prev = GenesisPrevHash;
        var version = 1;
        long expectedSeq = 1;
        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();

            var fault =
                e.Sequence != expectedSeq ? "Sequence gap or duplicate."
                : !string.Equals(e.PrevHash, prev, StringComparison.Ordinal) ? "Prev-hash mismatch."
                : !e.TimestampReadable ? "The entry's time cannot be read, so it was changed after it was written."
                : e.HashVersion is < 1 or > LatestHashVersion ? $"The entry uses hash version {e.HashVersion}, which this version of Cinder does not know."
                : e.HashVersion < version ? "The entry uses an older hash than the entry before it, which Cinder never writes."
                : !string.Equals(Rehash(e), e.EntryHash, StringComparison.Ordinal) ? "Entry-hash mismatch (tampering)."
                : null;
            if (fault is not null)
            {
                return new CustodyVerificationResult(false, expectedSeq - 1, e.Sequence, fault);
            }

            prev = e.EntryHash;
            version = e.HashVersion;
            expectedSeq++;
        }
        return new CustodyVerificationResult(true, entries.Count, null, null);
    }

    /// <summary>
    /// The case's name, examiner and the rest sit in a plain table no hash covers, but the
    /// first log entry repeats them. Null when they agree, or when there is nothing to compare.
    /// </summary>
    private async Task<string?> DescribeCaseMismatchAsync(Guid caseId, CustodyEntry first, CancellationToken ct)
    {
        if (first.Action != CustodyAction.CaseCreated)
        {
            return null;
        }
        await using var conn = _store.Open();
        var row = await conn.QueryFirstOrDefaultAsync<CaseFields?>(new CommandDefinition(
            "SELECT name AS Name, examiner AS Examiner, description AS Description, created_utc AS CreatedUtc FROM cases WHERE id = @Id;",
            new { Id = caseId.ToString("D") },
            cancellationToken: ct)).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        JsonElement details;
        try
        {
            using var doc = JsonDocument.Parse(first.DetailsJson);
            details = doc.RootElement.Clone();
        }
        catch (JsonException) { return null; }
        if (details.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var (property, label, stored) in new[]
        {
            ("Name", "name", row.Name),
            ("Examiner", "examiner", row.Examiner),
            ("Description", "description", row.Description),
            ("CreatedUtc", "creation time", row.CreatedUtc),
        })
        {
            if (details.TryGetProperty(property, out var logged)
                && logged.ValueKind is JsonValueKind.String or JsonValueKind.Null
                && !string.Equals(logged.GetString() ?? "", stored ?? "", StringComparison.Ordinal))
            {
                return $"The case {label} was changed outside Cinder: the log says \"{logged.GetString()}\", the case record says \"{stored}\".";
            }
        }
        return null;
    }

    private static async Task<TipRow?> GetTipAsync(
        SqliteConnection conn,
        IDbTransaction tx,
        Guid caseId,
        CancellationToken ct)
    {
        const string sql = """
            SELECT sequence AS Sequence, entry_hash AS EntryHash
            FROM custody_entries
            WHERE case_id = @CaseId
            ORDER BY sequence DESC
            LIMIT 1;
            """;

        return await conn.QueryFirstOrDefaultAsync<TipRow?>(new CommandDefinition(
            sql,
            new { CaseId = caseId.ToString("D") },
            transaction: tx,
            cancellationToken: ct)).ConfigureAwait(false);
    }

    private static string Rehash(CustodyEntry e) =>
        ComputeEntryHash(e.HashVersion, e.CaseId, e.PrevHash, e.Sequence, e.TimestampUtc, e.Examiner, e.Action, e.DetailsJson);

    internal static string ComputeEntryHash(
        int version,
        Guid caseId,
        string prevHash,
        long sequence,
        DateTimeOffset timestamp,
        string examiner,
        string action,
        string detailsJson)
    {
        var payload = new StringBuilder(192 + detailsJson.Length);
        if (version >= 2)
        {
            payload.Append(HashV2Tag).Append(Separator).Append(caseId.ToString("D")).Append(Separator);
        }
        payload
            .Append(prevHash).Append(Separator)
            .Append(sequence.ToString(CultureInfo.InvariantCulture)).Append(Separator)
            .Append(timestamp.ToString("O", CultureInfo.InvariantCulture)).Append(Separator)
            .Append(examiner).Append(Separator)
            .Append(action).Append(Separator)
            .Append(detailsJson);

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(payload.ToString()));
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// Returns true if the input contains the chain-hash separator (U+001F) or any other C0
    /// control character below U+0020 except plain space / tab / newline / carriage return.
    /// Used to keep examiner / action strings clean of bytes that could collide field bounds.
    /// </summary>
    private static bool ContainsSeparatorOrControl(string s)
    {
        foreach (var c in s)
        {
            if (c == Separator)
            {
                return true;
            }
            if (c < 0x20 && c != '\t' && c != '\n' && c != '\r')
            {
                return true;
            }
        }
        return false;
    }

    private sealed class TipRow
    {
        public long Sequence { get; set; }
        public string EntryHash { get; set; } = "";
    }

    private sealed class CaseFields
    {
        public string? Name { get; set; }
        public string? Examiner { get; set; }
        public string? Description { get; set; }
        public string? CreatedUtc { get; set; }
    }

    private sealed class CustodyRow
    {
        public long Id { get; set; }
        public long Sequence { get; set; }
        public string TimestampUtc { get; set; } = "";
        public string Examiner { get; set; } = "";
        public string Action { get; set; } = "";
        public string DetailsJson { get; set; } = "";
        public string PrevHash { get; set; } = "";
        public string EntryHash { get; set; } = "";
        public long HashVersion { get; set; } = 1;

        public CustodyEntry ToEntry(Guid caseId)
        {
            var readable = DateTimeOffset.TryParse(TimestampUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp);
            return new CustodyEntry(Id, caseId, Sequence, timestamp, Examiner, Action, DetailsJson, PrevHash, EntryHash)
            {
                HashVersion = HashVersion is >= 0 and <= int.MaxValue ? (int)HashVersion : -1,
                TimestampReadable = readable,
            };
        }
    }
}
