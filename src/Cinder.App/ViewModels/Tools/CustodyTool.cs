using System.Collections.ObjectModel;
using System.Globalization;
using Cinder.App.Services;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// CUSTODY — open .cinder file, walk + verify chain.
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

    public CustodyTool()
    {
        ActiveCaseContext.Changed += session => HasOpenCase = session?.Path is not null;
    }

    public ObservableCollection<CustodyEntry> Entries { get; } = new();

    /// <summary>Signed tip attestations found in the file, each with its verification result.</summary>
    public ObservableCollection<AttestationVerification> Attestations { get; } = new();

    [ObservableProperty] private string? _attestationVerdict;
    [ObservableProperty] private string? _keyFingerprint;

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
            var signer = new CustodySigner(new CaseStore(CasePath));
            var a = await signer.SignTipAsync(caseId, Environment.UserName, ct);
            KeyFingerprint = a.KeyFingerprint;
            StatusLine = $"Signed: the log up to entry {a.Sequence} is now covered by your key ({a.KeyFingerprint}). Export the signature and send it somewhere you cannot edit afterwards.";

            // Countersign with a Time-Stamp Authority when one is configured: the examiner
            // key says who, the TSA says no later than when, from a clock that is not ours.
            var tsaUrl = new SettingsStore().Load().TimestampAuthorityUrl;
            if (!string.IsNullOrWhiteSpace(tsaUrl))
            {
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                    var stamped = await signer.TimestampAsync(a.Id, new Uri(tsaUrl), http, ct);
                    StatusLine += $" Countersigned by the time-stamp service {tsaUrl} at {stamped.TsaTime:yyyy-MM-dd HH:mm:ss} UTC.";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    StatusLine += $" The time-stamp service {tsaUrl} could not be reached ({ex.Message}); the log is signed but carries no independent time.";
                }
            }
            await ReloadAttestationsAsync(signer, caseId, ct);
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

    private async Task ReloadAttestationsAsync(CustodySigner signer, Guid caseId, CancellationToken ct)
    {
        Attestations.Clear();
        foreach (var v in await signer.VerifyAsync(caseId, ct))
        {
            Attestations.Add(v);
        }
        if (Attestations.Count == 0)
        {
            AttestationVerdict = "Not signed yet. The log can detect an edit, but not a complete rewrite; signing it closes that gap.";
            return;
        }
        // Three different answers, never merged: a signature that is wrong, a signature that
        // is right but from a key nobody here vouches for, and a signature that holds.
        var broken = Attestations.Where(a => !a.Ok && !a.SignedByUnknownKey).ToList();
        var unknown = Attestations.Where(a => a.SignedByUnknownKey).ToList();
        var stamped = Attestations.Count(a => a.Timestamp is { SignatureValid: true });
        var untrustedTsa = Attestations.Count(a => a.Timestamp is { SignatureValid: true, ChainTrusted: false });
        if (broken.Count > 0)
        {
            AttestationVerdict = $"Signature for entry {broken[0].Attestation.Sequence} does NOT verify: {broken[0].Reason}";
            return;
        }
        if (unknown.Count > 0)
        {
            AttestationVerdict =
                $"{unknown.Count} signature{(unknown.Count == 1 ? " is" : "s are")} mathematically valid but made with a key this computer does not know "
                + $"({unknown[0].Attestation.KeyFingerprint}), so {(unknown.Count == 1 ? "it proves" : "they prove")} nothing yet: anyone able to edit the case file could have made {(unknown.Count == 1 ? "it" : "them")}. "
                + $"If that is a colleague's key, get their public key file (.pub) directly from them and put it in {signer.TrustedKeysDirectory}, then check again.";
            return;
        }
        var unbound = Attestations.Count(a => !a.ExaminerBound);
        AttestationVerdict =
            $"{Attestations.Count} signature{(Attestations.Count == 1 ? "" : "s")} verify; the latest covers the log up to entry {Attestations[^1].Attestation.Sequence}"
            + (stamped > 0 ? $"; {stamped} carry an independent RFC 3161 timestamp" : "")
            + (untrustedTsa > 0 ? $" ({untrustedTsa} from a time-stamp service this computer does not trust; check who issued it)" : "")
            + (unbound > 0 ? $". {unbound} older signature{(unbound == 1 ? " does" : "s do")} not cover the examiner name, so treat that name as a label." : ".");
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

    private async Task VerifyFileAsync(string path, CancellationToken ct)
    {
        CasePath = path;
        Entries.Clear();
        Attestations.Clear();
        AttestationVerdict = null;
        Verdict = null;
        VerdictOk = null;
        KeyFingerprint = null;
        _loadedCaseId = null;
        StatusLine = "Checking…";
        try
        {
            var store = new CaseStore(path);
            store.Migrate();
            var log = new CustodyLog(store);

            // A case file normally holds one case; verify every chain it contains.
            var caseIds = new List<Guid>();
            using (var conn = store.Open())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT DISTINCT case_id FROM custody_entries;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    caseIds.Add(Guid.Parse(r.GetString(0)));
                }
            }

            string? broken = null;
            long total = 0;
            foreach (var caseId in caseIds)
            {
                foreach (var e in await log.ListAsync(caseId, ct))
                {
                    Entries.Add(e);
                    total++;
                }
                var v = await log.VerifyAsync(caseId, ct);
                if (!v.Ok && broken is null)
                {
                    broken = $"Log altered: the chain breaks at entry {v.FirstBrokenSequence} ({v.Reason}). Entries from there on cannot be relied on.";
                }
                _loadedCaseId = caseId;
            }

            if (_loadedCaseId is { } last)
            {
                // Attestations catch what the chain cannot: a full rewrite that re-hashes
                // consistently. The public key travels inside each attestation.
                var signer = new CustodySigner(store);
                await ReloadAttestationsAsync(signer, last, ct);
                try { KeyFingerprint = File.Exists(signer.KeyPath) ? signer.KeyFingerprint() : null; } catch { KeyFingerprint = null; }
            }

            if (total == 0)
            {
                Verdict = "This case file has no log entries yet.";
                VerdictOk = null;
            }
            else
            {
                VerdictOk = broken is null;
                Verdict = broken ?? $"Log intact: all {total:N0} entries are present, in order and unaltered.";
            }
            StatusLine = caseIds.Count > 1
                ? $"{total:N0} entries across {caseIds.Count} cases in this file. Attestations are shown for the last case only."
                : null;
        }
        catch (OperationCanceledException)
        {
            StatusLine = "Stopped.";
        }
        catch (Exception ex)
        {
            Verdict = null;
            VerdictOk = null;
            StatusLine = $"Could not read {System.IO.Path.GetFileName(path)}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportAsync(string format, CancellationToken ct)
    {
        var rows = Entries.Select(e => (object)new
        {
            e.Sequence,
            TimestampUtc = e.TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            e.Examiner,
            e.Action,
            Details = e.DetailsJson,
            e.EntryHash,
        }).ToList();
        if (await ToolExport.SaveRowsAsync(Id, "custody-log", format, rows, ct) is { } status) StatusLine = status;
    }
}
