using Cinder.App.Services;
using Cinder.Core.Custody;
using Cinder.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// VIRUSTOTAL: opt-in hash-only lookup.
// =====================================================================================

public sealed partial class VirusTotalTool
{
    private readonly HttpClient _http;

    public VirusTotalTool() : this(new HttpClient())
    {
    }

    /// <summary>For tests, which must never reach the real service.</summary>
    internal VirusTotalTool(HttpClient http) => _http = http;

    [ObservableProperty] private string? _apiKey;
    [ObservableProperty] private string _hash = "";
    [ObservableProperty] private string? _resultText;
    [ObservableProperty] private string? _statusLine;

    [RelayCommand]
    private async Task LookupAsync(CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        ResultText = null;
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            StatusLine = "Enter your VirusTotal API key first. You can create a free one at virustotal.com under your profile.";
            return;
        }
        var hash = Hash.Trim().ToLowerInvariant();
        // Only a well-formed digest may leave the machine: the value goes into the request
        // path, and anything else (a file name, a path) would disclose it to a third party.
        if (hash.Length is not (32 or 40 or 64) || !hash.All(Uri.IsHexDigit))
        {
            StatusLine = "Enter an MD5 (32 characters), SHA-1 (40) or SHA-256 (64) hash. Nothing was sent.";
            return;
        }
        StatusLine = "Asking VirusTotal…";
        // From here on the hash has left the machine, so whatever comes back the lookup is
        // recorded: which hash was disclosed is the fact that matters, not whether it was known.
        string outcome;
        string? reason = null;
        VirusTotalReport? report = null;
        try
        {
            var client = new VirusTotalClient(_http, () => ApiKey.Trim());
            report = await client.LookupAsync(hash, ct);
            if (report is null)
            {
                (outcome, StatusLine) = client.QuotaExceeded
                    ? ("quota used up", "VirusTotal refused the request: your API key has used up its quota. Try again later.")
                    : ("no record", "VirusTotal has no record of this hash. That means nobody has submitted the file, not that it is safe.");
            }
            else
            {
                ResultText = $"""
                    Hash            {report.Hash}
                    Flagged by      {report.Malicious} of {Engines(report)} engines as malicious, {report.Suspicious} as suspicious
                    Not flagged by  {report.Harmless + report.Undetected} engines
                    First seen      {report.FirstSubmissionUtc ?? "not given"}
                    Last analysed   {report.LastAnalysisUtc ?? "not given"}
                    """;
                (outcome, StatusLine) = ("found", "Lookup complete.");
            }
        }
        catch (OperationCanceledException)
        {
            (outcome, StatusLine) = ("cancelled", "Lookup cancelled. The hash may already have been sent.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            (outcome, StatusLine) = ("key rejected", "VirusTotal rejected the API key. Check that it was pasted in full.");
        }
        catch (Exception ex)
        {
            (outcome, reason) = ("failed", ex.Message);
            StatusLine = $"The lookup failed: {ex.Message}";
        }
        var recorded = await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.Annotation,
            new
            {
                Kind = "virustotal-lookup",
                Hash = hash,
                Outcome = outcome,
                Reason = reason,
                report?.Malicious,
                report?.Suspicious,
                Engines = report is null ? (int?)null : Engines(report),
            }, CancellationToken.None);
        if (recorded)
        {
            StatusLine += " The lookup is recorded in the custody log.";
        }
    }

    private static int Engines(VirusTotalReport r) => r.Malicious + r.Suspicious + r.Harmless + r.Undetected;
}
