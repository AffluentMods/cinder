using System.Collections.ObjectModel;
using Cinder.App.Services;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// CUSTODY - open .cinder file, walk + verify chain.
// =====================================================================================

public sealed partial class CustodyTool
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCaseFile))]
    private string? _casePath;

    [ObservableProperty] private string? _verdict;

    /// <summary>True = chain intact, false = broken, null = nothing checked (or nothing to check).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VerdictIsOk), nameof(VerdictIsBroken))]
    private bool? _verdictOk;

    [ObservableProperty] private string? _statusLine;

    /// <summary>A case is open in the title bar, so "check the open case" has something to check.</summary>
    [ObservableProperty] private bool _hasOpenCase = ActiveCaseContext.Current?.Path is not null;

    public bool HasCaseFile => !string.IsNullOrEmpty(CasePath);
    public bool VerdictIsOk => VerdictOk == true;
    public bool VerdictIsBroken => VerdictOk == false;

    private readonly SettingsStore? _settings;
    private readonly string? _keyPath;

    public CustodyTool() : this(null, null)
    {
    }

    /// <summary>For tests: a settings file and an examiner key other than the user's own.</summary>
    internal CustodyTool(SettingsStore? settings, string? keyPath)
    {
        _settings = settings;
        _keyPath = keyPath;
        ActiveCaseContext.Changed += session => HasOpenCase = session?.Path is not null;
    }

    public ObservableCollection<CustodyEntry> Entries { get; } = new();

    /// <summary>Signed tip attestations found in the file, each with its verification result.</summary>
    public ObservableCollection<AttestationVerification> Attestations { get; } = new();

    [ObservableProperty] private string? _attestationVerdict;
    [ObservableProperty] private string? _keyFingerprint;

    /// <summary>What comparing the log with a signature kept outside the case showed. Null when none was compared.</summary>
    [ObservableProperty] private string? _suppliedVerdict;

    /// <summary>Signatures the examiner brought in to compare with, for the case file being checked.</summary>
    private readonly List<CustodyAttestation> _supplied = [];

    private Guid? _loadedCaseId;

    /// <summary>
    /// Signs the chain's current tip with the examiner key held in this user's profile. The
    /// chain alone is unkeyed and lives in the case file; the attestation is what makes a
    /// later rewrite detectable by anyone holding the file. Export it and send it somewhere
    /// you do not control to anchor it against yourself as well.
    /// </summary>
    [RelayCommand]
    private async Task SignTipAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(CasePath) || _loadedCaseId is not { } caseId)
        {
            StatusLine = "Open a case file here first.";
            return;
        }
        try
        {
            // The one thing this tool does that changes the file.
            var signer = new CustodySigner(new CaseStore(CasePath), _keyPath);
            var a = await signer.SignTipAsync(caseId, Environment.UserName, ct);
            var status = $"Signed: the log up to entry {a.Sequence} is now covered by your key ({a.KeyFingerprint}). Export the signature and send it somewhere you cannot edit afterwards.";

            // Countersign with a Time-Stamp Authority when one is configured: the examiner
            // key says who, the TSA says no later than when, from a clock that is not ours.
            var tsaUrl = (_settings ?? SettingsStore.OpenDefault()).Load().TimestampAuthorityUrl;
            if (!string.IsNullOrWhiteSpace(tsaUrl))
            {
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                    var stamped = await signer.TimestampAsync(a.Id, new Uri(tsaUrl), http, ct);
                    status += $" Countersigned by the time-stamp service {tsaUrl} at {stamped.TsaTime:yyyy-MM-dd HH:mm:ss} UTC.";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    status += $" The time-stamp service {tsaUrl} could not be reached ({ex.Message}); the log is signed but carries no independent time.";
                }
            }
            if (a.RecordError is { } recordError)
            {
                status += $" This computer could not note the signature in its own record ({recordError}), so it would not notice if the signature were removed.";
            }
            // Signing is itself an entry, so the list and the verdict have changed.
            await CheckAsync(CasePath, ct);
            StatusLine = status;
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not sign the log: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportAttestationAsync(CancellationToken ct)
    {
        var latest = Attestations.LastOrDefault()?.Attestation;
        if (latest is null)
        {
            StatusLine = "Nothing to export yet. Sign the log first.";
            return;
        }
        var path = await ToolDialog.SaveFileAsync("Export custody attestation", $"attestation-seq{latest.Sequence}.json", "json");
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            await File.WriteAllTextAsync(path, CustodySigner.ExportAttestation(latest), ct);
            StatusLine = $"Attestation written to {path}. Send it somewhere you cannot edit afterwards, such as an email or a ticket.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Export failed: {ex.Message}";
        }
    }

    /// <summary>Compares the log with a signature exported earlier and kept where nobody could change it.</summary>
    [RelayCommand]
    private async Task CompareAttestationAsync(CancellationToken ct)
    {
        var path = await ToolDialog.PickFileAsync("Open an exported signature", "Exported signature", "*.json");
        if (!string.IsNullOrEmpty(path))
        {
            await CompareWithAsync(path, ct);
        }
    }

    internal async Task CompareWithAsync(string attestationPath, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(CasePath))
        {
            StatusLine = "Open a case file here first.";
            return;
        }
        try
        {
            _supplied.Add(CustodySigner.ParseAttestation(await File.ReadAllTextAsync(attestationPath, ct)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            StatusLine = $"Could not read {System.IO.Path.GetFileName(attestationPath)}: {ex.Message}";
            return;
        }
        await CheckAsync(CasePath, ct);
    }

    private static string DescribeAttestations(IReadOnlyList<AttestationVerification> all, string trustedKeysDirectory)
    {
        if (all.Count == 0)
        {
            return "Not signed yet. The log can detect an edit, but not a complete rewrite or entries cut from its end; signing it closes that gap.";
        }
        // Three different answers, never merged: a signature that is wrong, a signature that
        // is right but from a key nobody here vouches for, and a signature that holds.
        var wrong = all.FirstOrDefault(CustodyCheck.IsWrong);
        if (wrong is not null)
        {
            return $"Signature for entry {wrong.Attestation.Sequence} does NOT verify: {wrong.Reason}";
        }
        var unknown = all.Where(a => a.SignedByUnknownKey).ToList();
        if (unknown.Count > 0)
        {
            return
                $"{unknown.Count} signature{(unknown.Count == 1 ? " is" : "s are")} mathematically valid but made with a key this computer does not know "
                + $"({unknown[0].Attestation.KeyFingerprint}), so {(unknown.Count == 1 ? "it proves" : "they prove")} nothing yet: anyone able to edit the case file could have made {(unknown.Count == 1 ? "it" : "them")}. "
                + $"If that is a colleague's key, get their public key file (.pub) directly from them and put it in {trustedKeysDirectory}, then check again.";
        }
        var stamped = all.Count(a => a.Timestamp is { SignatureValid: true });
        var untrustedTsa = all.Count(a => a.Timestamp is { SignatureValid: true, ChainTrusted: false });
        var unbound = all.Count(a => !a.ExaminerBound);
        return
            $"{all.Count} signature{(all.Count == 1 ? " verifies" : "s verify")}; the latest covers the log up to entry {all.Max(a => a.Attestation.Sequence)}"
            + (stamped > 0 ? $"; {stamped} carry an independent RFC 3161 timestamp" : "")
            + (untrustedTsa > 0 ? $" ({untrustedTsa} from a time-stamp service this computer does not trust; check who issued it)" : "")
            + (unbound > 0 ? $". {unbound} older signature{(unbound == 1 ? " does" : "s do")} not cover the examiner name, so treat that name as a label." : ".")
            + string.Concat(all.Select(a => a.ClockNote).OfType<string>().Select(note => " " + note));
    }

    private static string? DescribeSupplied(IReadOnlyList<AttestationVerification> supplied)
    {
        if (supplied.Count == 0)
        {
            return null;
        }
        return string.Join(" ", supplied.Select(s =>
            $"The signature you brought, for entry {s.Attestation.Sequence}, "
            + (s.Ok ? "matches this log: up to that entry it is what was signed."
                : CustodyCheck.IsWrong(s) ? $"does NOT match this log: {s.Reason}"
                : $"matches this log, but is made with a key this computer does not know ({s.Attestation.KeyFingerprint}).")));
    }

    [RelayCommand]
    private async Task PickAndVerifyAsync(CancellationToken ct)
    {
        var path = await ToolDialog.PickFileAsync("Open a case file to check", "Cinder case", "*.cinder");
        if (!string.IsNullOrEmpty(path))
        {
            await VerifyFileAsync(path, ct);
        }
    }

    /// <summary>Checks the case that is open in the title bar, without asking for the file again.</summary>
    [RelayCommand]
    private async Task VerifyOpenCaseAsync(CancellationToken ct)
    {
        if (ActiveCaseContext.Current?.Path is not { Length: > 0 } path)
        {
            StatusLine = "No case is open. Open one, or pick a case file to check.";
            return;
        }
        await VerifyFileAsync(path, ct);
    }

    /// <summary>Checks a file afresh: signatures brought in to compare with another file do not carry over.</summary>
    internal Task VerifyFileAsync(string path, CancellationToken ct)
    {
        _supplied.Clear();
        return CheckAsync(path, ct);
    }

    private async Task CheckAsync(string path, CancellationToken ct)
    {
        CasePath = path;
        Entries.Clear();
        Attestations.Clear();
        AttestationVerdict = null;
        SuppliedVerdict = null;
        Verdict = null;
        VerdictOk = null;
        KeyFingerprint = null;
        _loadedCaseId = null;
        StatusLine = "Checking…";
        try
        {
            // Read-only: the file may be someone else's evidence, and checking must not change it.
            var store = CaseStore.OpenReadOnly(path);
            store.EnsureIsCase();
            var log = new CustodyLog(store);
            var signer = new CustodySigner(store, _keyPath);

            // A case file normally holds one case; check every one it contains, including a
            // case whose log is gone and a log whose case is gone.
            var caseIds = new List<Guid>();
            using (var conn = store.Open())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id FROM cases UNION SELECT case_id FROM custody_entries;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    caseIds.Add(Guid.Parse(r.GetString(0)));
                }
            }
            if (caseIds.Count == 0)
            {
                StatusLine = "There is no case in this file, so nothing was checked.";
                return;
            }
            if (_supplied.FirstOrDefault(s => !caseIds.Contains(s.CaseId)) is { } stray)
            {
                _supplied.Remove(stray);
                SuppliedVerdict = $"The signature you brought is for another case ({stray.CaseId:D}), so it says nothing about this one.";
            }

            string? broken = null;
            string? limits = null;
            foreach (var caseId in caseIds)
            {
                foreach (var e in await log.ListAsync(caseId, ct))
                {
                    Entries.Add(e);
                }
                var check = await signer.CheckAsync(caseId, supplied: _supplied.Where(s => s.CaseId == caseId), ct: ct);
                broken ??= DescribeFault(check);
                limits = check.Limits();

                Attestations.Clear();
                foreach (var a in check.Attestations)
                {
                    Attestations.Add(a);
                }
                AttestationVerdict = DescribeAttestations(check.Attestations, signer.TrustedKeysDirectory);
                SuppliedVerdict = DescribeSupplied(check.Supplied) ?? SuppliedVerdict;
                _loadedCaseId = caseId;
            }
            try { KeyFingerprint = File.Exists(signer.KeyPath) ? signer.KeyFingerprint() : null; } catch { KeyFingerprint = null; }

            VerdictOk = broken is null;
            Verdict = broken ?? $"Log intact: all {Entries.Count:N0} entries are present, in order and unaltered. {limits}";
            StatusLine = caseIds.Count > 1
                ? $"{Entries.Count:N0} entries across {caseIds.Count} cases in this file. Signatures are shown for the last case only."
                : null;
        }
        catch (OperationCanceledException)
        {
            StatusLine = "Stopped.";
        }
        catch (Exception ex)
        {
            Entries.Clear();
            Verdict = null;
            VerdictOk = null;
            StatusLine = $"Could not read {System.IO.Path.GetFileName(path)}: {ex.Message}";
        }
    }

    /// <summary>What is wrong with the log, or null when nothing is.</summary>
    private static string? DescribeFault(CustodyCheck check)
    {
        if (!check.Chain.Ok)
        {
            return check.Chain.FirstBrokenSequence is { } at
                ? $"Log altered: the chain breaks at entry {at} ({check.Chain.Reason}). Entries from there on cannot be relied on."
                : $"Log altered: {check.Chain.Reason}";
        }
        if (check.Missing.Count > 0)
        {
            return "Log altered or incomplete: " + string.Join(" ", check.Missing);
        }
        return check.Attestations.Concat(check.Supplied).FirstOrDefault(CustodyCheck.IsWrong) is { } wrong
            ? $"Log altered: the entries agree with each other, but not with the signature made at entry {wrong.Attestation.Sequence}: {wrong.Reason}"
            : null;
    }

    [RelayCommand]
    private async Task ExportAsync(string format, CancellationToken ct)
    {
        var rows = Entries.Select(e => (object)new
        {
            e.Sequence,
            TimestampUtc = CustodyText.Time(e),
            e.Examiner,
            e.Action,
            Details = e.DetailsJson,
            e.EntryHash,
        }).ToList();
        if (await ToolExport.SaveRowsAsync(Id, "custody-log", format, rows, ct) is { } status) StatusLine = status;
    }
}
