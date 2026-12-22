using Cinder.App.Services;
using Cinder.Core.Custody;
using Cinder.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// VIRUSTOTAL — opt-in hash-only lookup.
// =====================================================================================

public sealed partial class VirusTotalTool
{
    private readonly HttpClient _http = new();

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
        try
        {
            var client = new VirusTotalClient(_http, () => ApiKey.Trim());
            var report = await client.LookupAsync(hash, ct);
            if (report is null)
            {
                StatusLine = client.QuotaExceeded
                    ? "VirusTotal refused the request: your API key has used up its quota. Try again later."
                    : "VirusTotal has no record of this hash. That means nobody has submitted the file, not that it is safe.";
            }
            else
            {
                var total = report.Malicious + report.Suspicious + report.Harmless + report.Undetected;
                ResultText = $"""
                    Hash            {report.Hash}
                    Flagged by      {report.Malicious} of {total} engines as malicious, {report.Suspicious} as suspicious
                    Not flagged by  {report.Harmless + report.Undetected} engines
                    First seen      {report.FirstSubmissionUtc:yyyy-MM-dd HH:mm:ss} UTC
                    Last analysed   {report.LastAnalysisUtc:yyyy-MM-dd HH:mm:ss} UTC
                    """;
                StatusLine = "Lookup complete. The query is recorded in the custody log when a case is open.";
                await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.Annotation,
                    new { Kind = "virustotal-lookup", Hash = hash, report.Malicious, report.Suspicious, Engines = total }, ct);
            }
        }
        catch (OperationCanceledException)
        {
            StatusLine = "Lookup cancelled.";
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            StatusLine = "VirusTotal rejected the API key. Check that it was pasted in full.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not reach VirusTotal: {ex.Message}";
        }
    }
}
