using System.Collections.ObjectModel;
using Cinder.App.Services;
using Cinder.Core.Evidence;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// YARA: scan one file with the rules in the editor, through the managed matcher in YaraLite.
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
        var path = await ToolDialog.PickFileAsync("Pick a YARA rules file", "YARA rules", "*.yar;*.yara");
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
        var path = await ToolDialog.PickFileAsync("Pick a file to scan");
        if (string.IsNullOrEmpty(path)) return;
        await ScanFileAsync(path, ct);
    }

    /// <summary>Scans <paramref name="path"/> with the rules in the editor, as the command does after the file picker.</summary>
    internal async Task ScanFileAsync(string path, CancellationToken ct, int maxHits = MaxHits)
    {
        // The run belongs to the case it started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        ScanTarget = path;
        Hits.Clear();
        RuleSummary.Clear();
        ReleaseResults();
        SetCoverage(null);
        IsScanning = true;
        StatusLine = "Scanning…";
        var source = Rules;
        var found = new List<YaraHitRow>();
        IReadOnlyList<YaraLiteRule> rules = [];
        var capped = false;
        var scan = new YaraLiteScanInfo();
        object Detail() => new { Rules = rules.Count, Matches = found.Count, StoppedEarly = capped, SourceDamagedChunks = scan.DamagedChunks };
        try
        {
            // Parsing, compiling and the scan itself all run off the UI thread: a large image
            // otherwise freezes the window for the length of the scan.
            var ruleset = await Task.Run(() => YaraLiteRuleset.Compile(YaraLiteParser.Parse(source)), ct);
            // The rules as compiled, not as written: compiling can find more reasons to skip one.
            rules = ruleset.Rules;
            if (rules.Count == 0)
            {
                StatusLine = "No rules found in the editor. A rule starts with: rule name { strings: … condition: … }";
                return;
            }
            var running = true;
            var progress = new Progress<int>(n =>
            {
                if (running)
                {
                    StatusLine = $"Scanning… {n:N0} matches so far";
                }
            });
            try
            {
                capped = await Task.Run(async () =>
                {
                    await foreach (var hit in ruleset.ScanAsync(path, scan, ct).ConfigureAwait(false))
                    {
                        if (found.Count >= maxHits)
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
            }
            finally
            {
                running = false;
            }

            var name = System.IO.Path.GetFileName(path);
            var coverage = CoverageOf(path, rules, scan, capped, maxHits);
            ShowResults(found, rules, scan, finished: !capped);
            TieResultsTo(custodyCase);
            SetCoverage(coverage);
            var matched = RuleSummary.Count(r => r.Hits > 0);
            StatusLine = capped
                ? $"Stopped at the first {maxHits:N0} matches in {name}; the file was not scanned to the end. Tighten the rules and scan again."
                : found.Count == 0
                    ? scan.UnmetGlobalRules.Count > 0
                        ? $"No matches in {name}: the global rule {scan.UnmetGlobalRules[0]} did not match, and no other rule may report without it."
                        : $"No matches in {name} for {rules.Count:N0} rule{(rules.Count == 1 ? "" : "s")}."
                    : $"{found.Count:N0} match{(found.Count == 1 ? "" : "es")} from {matched:N0} rule{(matched == 1 ? "" : "s")} in {name}.";
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, path, "completed", rows: found.Count,
                truncated: !coverage.IsComplete, detail: Detail(), coverage: coverage);
        }
        catch (OperationCanceledException)
        {
            ShowResults(found, rules, scan, finished: false);
            TieResultsTo(custodyCase);
            var coverage = CoverageOf(path, rules, scan, capped: false, maxHits);
            coverage.Add(ScanGapKind.LimitReached, System.IO.Path.GetFileName(path), "the scan was stopped before the end of the file");
            SetCoverage(coverage);
            StatusLine = $"Stopped. {found.Count:N0} matches found before stopping; the file was not scanned to the end.";
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, path, "stopped", rows: found.Count, truncated: true, detail: Detail(), coverage: coverage);
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not scan {System.IO.Path.GetFileName(path)}: {ex.Message}";
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, path, "failed", rows: 0, reason: ex.Message, detail: Detail());
        }
        finally
        {
            IsScanning = false;
        }
    }

    private void ShowResults(List<YaraHitRow> found, IReadOnlyList<YaraLiteRule> rules, YaraLiteScanInfo scan, bool finished)
    {
        foreach (var row in found)
        {
            Hits.Add(row);
        }
        var perRule = found.GroupBy(h => h.Rule).ToDictionary(g => g.Key, g => g.Count());
        foreach (var r in rules)
        {
            var hits = perRule.GetValueOrDefault(r.Name);
            var (status, note) =
                r.SkipReason is not null ? ("skipped", r.SkipReason)
                : hits > 0 ? ("matched", "")
                // A scan that did not get to the end has not finished looking.
                : !finished ? ("not finished", "")
                : r.IsPrivate ? ("not reported", "A private rule is evaluated but its matches are never listed.")
                : scan.UnmetGlobalRules.Contains(r.Name) ? ("no match", "This is a global rule, so no other rule reports without it.")
                : scan.UnmetGlobalRules.Count > 0 ? ("not reported", $"The global rule {scan.UnmetGlobalRules[0]} did not match, so this rule may not report.")
                : ("no match", "");
            RuleSummary.Add(new RuleSummaryRow(r.Name, status, hits, note));
        }
    }

    private static ScanCompleteness CoverageOf(
        string path, IReadOnlyList<YaraLiteRule> rules, YaraLiteScanInfo scan, bool capped, int maxHits)
    {
        var coverage = new ScanCompleteness();
        var name = System.IO.Path.GetFileName(path);
        if (scan.DamagedChunks > 0)
        {
            coverage.Add(ScanGapKind.Damaged, path, "part of this image could not be decoded and was read as zeros, so a match there could have been missed", scan.DamagedChunks);
        }
        if (capped)
        {
            coverage.Add(ScanGapKind.LimitReached, name, $"the scan stopped at the first {maxHits:N0} matches");
        }
        foreach (var r in rules.Where(r => r.SkipReason is not null))
        {
            coverage.Add(ScanGapKind.LimitReached, $"Rule {r.Name} was not run", r.SkipReason!);
        }
        return coverage;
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
        if (Cinder.Imaging.EvidenceOpener.IsEwf(ScanTarget) || Cinder.Imaging.EvidenceOpener.IsAff4(ScanTarget)
            || Cinder.Imaging.EvidenceOpener.VirtualDiskKind(ScanTarget) is not null)
        {
            StatusLine = "That offset is inside the disk image, and the Hex Viewer shows the image file itself, so there is no matching place to jump to.";
            return;
        }
        AppNavigator.OpenInHex?.Invoke(ScanTarget, hit.Offset);
    }

    [RelayCommand]
    private async Task ExportAsync(string format, CancellationToken ct)
    {
        var rows = Hits.Select(h => (object)new { h.Rule, String = h.Identifier, Offset = h.OffsetHex, h.Matched, File = ScanTarget ?? "" }).ToList();
        if (await ToolExport.SaveRowsAsync(Id, "yara-matches", format, rows, ct,
                new ToolExport.Source(Title, ScanTarget, CoverageNotice, Coverage), ExportCase) is { } status) StatusLine = status;
    }
}

public sealed record YaraHitRow(string Rule, string Identifier, string OffsetHex, string Matched, long Offset = 0);

public sealed record RuleSummaryRow(string Name, string Status, int Hits, string Note);
