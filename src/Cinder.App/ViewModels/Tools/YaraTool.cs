using System.Collections.ObjectModel;
using Cinder.App.Services;
using Cinder.Core.Custody;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// YARA — minimal scan (uses pure-managed CRC32 to demonstrate flow; real yara via sidecar).
// =====================================================================================

public sealed partial class YaraTool
{
    [ObservableProperty] private string _rules = """
rule example_strings {
    meta:
        author = "you"
        description = "Flag any file that contains the literal 'cinder' or the PE magic"
    strings:
        $a = "cinder" nocase
        $b = "malware"
        $mz = { 4D 5A }
    condition:
        any of them
}
""";

    [ObservableProperty] private string? _scanTarget;
    [ObservableProperty] private string? _statusLine;
    [ObservableProperty] private bool _isScanning;

    public ObservableCollection<YaraHitRow> Hits { get; } = new();
    public ObservableCollection<RuleSummaryRow> RuleSummary { get; } = new();

    [RelayCommand]
    private async Task LoadRulesFileAsync(CancellationToken ct)
    {
        var path = await ToolDialog.PickFileAsync("Pick a YARA rules file", "YARA rules", "*.yar");
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            Rules = await File.ReadAllTextAsync(path, ct);
            StatusLine = $"Rules loaded from {System.IO.Path.GetFileName(path)}.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not read {System.IO.Path.GetFileName(path)}: {ex.Message}";
        }
    }

    /// <summary>Matches kept per scan. Reaching it is reported, never passed off as "that was all".</summary>
    private const int MaxHits = 25_000;

    [ObservableProperty] private YaraHitRow? _selectedHit;

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task PickAndScanAsync(CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        var path = await ToolDialog.PickFileAsync("Pick a file to scan");
        if (string.IsNullOrEmpty(path)) return;
        ScanTarget = path;
        Hits.Clear();
        RuleSummary.Clear();
        IsScanning = true;
        StatusLine = "Scanning…";
        var found = new List<YaraHitRow>();
        var capped = false;
        var scan = new YaraLiteScanInfo();
        try
        {
            // Parsing, compiling and the scan itself all run off the UI thread: a large image
            // otherwise freezes the window for the length of the scan.
            var parsed = await Task.Run(() => YaraLiteParser.Parse(Rules), ct);
            if (parsed.Count == 0)
            {
                StatusLine = "No rules found in the editor. A rule starts with: rule name { strings: … condition: … }";
                return;
            }
            var progress = new Progress<int>(n => StatusLine = $"Scanning… {n:N0} matches so far");
            capped = await Task.Run(async () =>
            {
                var ruleset = YaraLiteRuleset.Compile(parsed);
                await foreach (var hit in ruleset.ScanAsync(path, scan, ct).ConfigureAwait(false))
                {
                    if (found.Count >= MaxHits)
                    {
                        return true;
                    }
                    found.Add(new YaraHitRow(hit.RuleName, hit.Identifier, $"0x{hit.Offset:X12}", hit.MatchedString, hit.Offset));
                    if (found.Count % 500 == 0)
                    {
                        ((IProgress<int>)progress).Report(found.Count);
                    }
                }
                return false;
            }, ct);

            foreach (var row in found)
            {
                Hits.Add(row);
            }
            var perRule = found.GroupBy(h => h.Rule).ToDictionary(g => g.Key, g => g.Count());
            foreach (var r in parsed)
            {
                var ruleHits = perRule.GetValueOrDefault(r.Name);
                RuleSummary.Add(new RuleSummaryRow(
                    Name: r.Name,
                    Status: r.SkipReason is not null ? "skipped"
                          : ruleHits > 0 ? "matched"
                          // A scan that stopped at the limit has not finished looking.
                          : capped ? "not finished"
                          : "no match",
                    Hits: ruleHits,
                    Note: r.SkipReason ?? (r.Strings.Count == 0 ? "This rule has no strings to search for." : "")));
            }
            var name = System.IO.Path.GetFileName(path);
            var skipped = RuleSummary.Count(r => r.Status == "skipped");
            StatusLine = capped
                ? $"Stopped at the first {MaxHits:N0} matches in {name}; the file was not scanned to the end. Tighten the rules and scan again."
                : found.Count == 0
                    ? $"No matches in {name} for {parsed.Count:N0} rule{(parsed.Count == 1 ? "" : "s")}."
                    : $"{found.Count:N0} match{(found.Count == 1 ? "" : "es")} from {perRule.Count:N0} rule{(perRule.Count == 1 ? "" : "s")} in {name}.";
            if (skipped > 0)
            {
                StatusLine += $" {skipped:N0} rule{(skipped == 1 ? " was" : "s were")} skipped; see the rule summary for why.";
            }
            if (scan.DamagedChunks > 0)
            {
                StatusLine += $" WARNING: {scan.DamagedChunks:N0} damaged chunk{(scan.DamagedChunks == 1 ? "" : "s")} in this image read as zeros, so a match there could have been missed.";
            }
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.ParserRan,
                new { Tool = Id, Evidence = path, Rules = parsed.Count, Matches = found.Count, StoppedEarly = capped, SourceDamagedChunks = scan.DamagedChunks }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            foreach (var row in found)
            {
                Hits.Add(row);
            }
            StatusLine = $"Stopped. {found.Count:N0} matches found before stopping; the file was not scanned to the end.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not scan {System.IO.Path.GetFileName(path)}: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
        }
    }

    /// <summary>Show the selected match in the Hex Viewer, at its offset.</summary>
    [RelayCommand]
    private void OpenHit(YaraHitRow? hit)
    {
        hit ??= SelectedHit;
        if (hit is null || string.IsNullOrEmpty(ScanTarget) || !File.Exists(ScanTarget))
        {
            return;
        }
        AppNavigator.OpenInHex?.Invoke(ScanTarget, hit.Offset);
    }

    [RelayCommand]
    private async Task ExportAsync(string format, CancellationToken ct)
    {
        var rows = Hits.Select(h => (object)new { h.Rule, String = h.Identifier, Offset = h.OffsetHex, h.Matched, File = ScanTarget ?? "" }).ToList();
        if (await ToolExport.SaveRowsAsync(Id, "yara-matches", format, rows, ct) is { } status) StatusLine = status;
    }
}

public sealed record YaraHitRow(string Rule, string Identifier, string OffsetHex, string Matched, long Offset = 0);

public sealed record RuleSummaryRow(string Name, string Status, int Hits, string Note);
