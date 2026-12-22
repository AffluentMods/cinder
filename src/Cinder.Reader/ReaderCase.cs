using System.Globalization;
using Cinder.App.Services;
using Cinder.Cases;
using Cinder.Core.Cases;
using Cinder.Core.Custody;

namespace Cinder.Reader;

/// <summary>What the custody check came to, in the words shown at the top of the window.</summary>
/// <param name="Good">True only when nothing wrong was found.</param>
/// <param name="Headline">The verdict in one line.</param>
/// <param name="Details">Every fault, unknown signature and limit, one per line.</param>
public sealed record ReaderVerdict(bool Good, string Headline, IReadOnlyList<string> Details);

/// <summary>One bookmark with whether it still matches the custody log.</summary>
public sealed record ReaderFinding(long Number, string Title, string Note, string Evidence, string Tool, string Examiner, string Added, string Log);

/// <summary>
/// A case opened for reading. The file is opened read-only and never migrated. An encrypted copy
/// is unpacked to a private temporary folder, which is deleted when this is disposed.
/// </summary>
public sealed class ReaderCase : IDisposable
{
    private readonly string? _unpacked;

    public required string Name { get; init; }
    public required string Examiner { get; init; }
    public required string Created { get; init; }
    public required ReaderVerdict Verdict { get; init; }
    public required IReadOnlyList<ReaderFinding> Findings { get; init; }
    public required IReadOnlyList<CustodyEntry> Log { get; init; }

    private ReaderCase(string? unpacked) => _unpacked = unpacked;

    /// <summary>True when the file is an encrypted copy, so a passphrase is needed. Goes by content, not by name.</summary>
    public static bool IsEncrypted(string path)
    {
        Span<byte> head = stackalloc byte[9];
        using var f = File.OpenRead(path);
        return f.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length && head.SequenceEqual("CDRBUNDLE"u8);
    }

    /// <param name="path">A case file or an encrypted copy.</param>
    /// <param name="passphrase">Needed for an encrypted copy, ignored otherwise.</param>
    /// <param name="keyPath">The examiner key of this computer, for tests; null for the usual place.</param>
    /// <param name="ct">Stops the work.</param>
    public static async Task<ReaderCase> OpenAsync(string path, string? passphrase, string? keyPath = null, CancellationToken ct = default)
    {
        string? folder = null;
        try
        {
            var casePath = path;
            if (IsEncrypted(path))
            {
                folder = Directory.CreateTempSubdirectory("cinder-reader-").FullName;
                await Task.Run(() => EncryptedBundle.UnpackAsync(path, folder, passphrase ?? "", ct), ct).ConfigureAwait(false);
                var cases = Directory.EnumerateFiles(folder, "*.cinder", SearchOption.AllDirectories).ToList();
                casePath = cases.Count switch
                {
                    1 => cases[0],
                    0 => throw new InvalidDataException("There is no case file in this encrypted copy."),
                    _ => throw new InvalidDataException($"This encrypted copy holds {cases.Count} case files. Unpack it with 'cinder-cli case unpack' and open them one at a time."),
                };
            }

            var store = CaseStore.OpenReadOnly(casePath);
            store.EnsureIsCase();
            var record = await new CaseService(store, new CustodyLog(store)).GetFirstAsync(ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("This file has no case in it.");
            var check = await new CustodySigner(store, keyPath).CheckAsync(record.Id, [], [], ct).ConfigureAwait(false);
            var log = await new CustodyLog(store).ListAsync(record.Id, ct).ConfigureAwait(false);
            var bookmarks = await new BookmarkStore(store).ListAsync(record.Id, ct).ConfigureAwait(false);

            return new ReaderCase(folder)
            {
                Name = record.Name,
                Examiner = record.Examiner,
                Created = Utc(record.CreatedUtc),
                Verdict = Judge(check),
                Log = log,
                Findings = [.. bookmarks.Select((b, i) => new ReaderFinding(
                    i + 1, b.Title, b.Note ?? "", b.EvidencePath ?? "", b.Tool, b.Examiner, Utc(b.CreatedUtc),
                    BookmarkCheck.Check(b, log) switch
                    {
                        BookmarkState.Matches => "matches the log",
                        BookmarkState.Changed => "CHANGED since it was logged",
                        BookmarkState.RowNotRecorded => "logged, contents not recorded",
                        _ => "not in the log",
                    }))],
            };
        }
        catch
        {
            Remove(folder);
            throw;
        }
    }

    internal static ReaderVerdict Judge(CustodyCheck check)
    {
        var details = new List<string>(check.Missing);
        foreach (var s in check.Attestations)
        {
            if (CustodyCheck.IsWrong(s))
            {
                details.Add($"The signature at entry {s.Attestation.Sequence} does not hold: {s.Reason}");
            }
            else if (s.SignedByUnknownKey)
            {
                details.Add($"Entry {s.Attestation.Sequence} is signed with a key this computer does not know: {s.Attestation.KeyFingerprint}. Ask the examiner to read you their key fingerprint; it must be the same.");
            }
        }
        if (check.Limits() is { Length: > 0 } limits)
        {
            details.Add(limits);
        }
        if (!check.Chain.Ok)
        {
            details.Insert(0, check.Chain.Reason ?? "The entries do not link up.");
            return new(false, check.Chain.FirstBrokenSequence is { } at
                ? $"The custody log has been altered. It breaks at entry {at:N0}."
                : "The custody log does not check out.", details);
        }
        return check.Failed
            ? new(false, "The entries link up, but something is missing or wrong.", details)
            : new(true, $"Log intact: all {check.Chain.EntriesChecked:N0} entries are present, in order and unaltered.", details);
    }

    private static string Utc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public void Dispose() => Remove(_unpacked);

    private static void Remove(string? folder)
    {
        if (folder is null)
        {
            return;
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine($"Could not remove {folder}: {ex.Message}");
        }
    }
}
