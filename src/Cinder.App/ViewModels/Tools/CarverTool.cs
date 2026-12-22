using System.Collections.ObjectModel;
using Avalonia.Platform.Storage;
using Cinder.App.Services;
using Cinder.Core.Custody;
using Cinder.Core.Evidence;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class CarverTool
{
    /// <summary>Results per run. Reaching it is reported, never passed off as "that was all".</summary>
    internal int MaxHits { get; init; } = 10_000;

    /// <summary>What the last run did not cover; written beside an export of its results.</summary>
    private ScanCompleteness? _completeness;

    /// <summary>What the listed results came from, and the case they were made in. The boxes may have changed since.</summary>
    private (string? Source, CaseSession? Case) _resultsOf;

    /// <summary>Carve only the space no file uses, so files still on the disk are not recovered again.</summary>
    [ObservableProperty] private bool _freeSpaceOnly;

    [ObservableProperty] private string? _source;
    [ObservableProperty] private string? _outputDir;
    [ObservableProperty] private string? _statusLine;
    [ObservableProperty] private Cinder.Carving.CarveHit? _selectedHit;

    public ObservableCollection<Cinder.Carving.CarveHit> Hits { get; } = new();

    [RelayCommand]
    private async Task PickSourceAsync(CancellationToken ct)
    {
        var p = await ToolDialog.PickFileAsync("Pick the image or file to carve");
        if (!string.IsNullOrEmpty(p)) Source = p;
        _ = ct;
    }

    [RelayCommand]
    private async Task PickOutputDirAsync(CancellationToken ct)
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Pick an empty folder for the recovered files" });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path)) OutputDir = path;
        _ = ct;
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task RunAsync(CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        var source = Source?.Trim();
        var output = OutputDir?.Trim();
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(output))
        {
            StatusLine = "Choose what to carve and a folder for the recovered files.";
            return;
        }
        // Recovered files must never land beside, or inside, the evidence they came from.
        var sourceDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(source));
        if (sourceDir is not null && string.Equals(
                System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(output)),
                System.IO.Path.TrimEndingDirectorySeparator(sourceDir),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            StatusLine = "Pick a different output folder: recovered files should not be written next to the evidence.";
            return;
        }

        Hits.Clear();
        StatusLine = "Carving…";
        var found = new List<Cinder.Carving.CarveHit>();
        var capped = false;
        var damagedChunks = 0;
        var freeOnly = FreeSpaceOnly;
        long freeBytes = 0;
        var completeness = new ScanCompleteness();
        _completeness = null;
        _resultsOf = (source, custodyCase);
        var progress = new Progress<int>(n => StatusLine = $"Carving… {n:N0} files recovered so far");
        try
        {
            capped = await Task.Run(async () =>
            {
                Directory.CreateDirectory(output);
                var carver = new Cinder.Carving.FileCarver();
                await using var fs = Cinder.Imaging.EvidenceOpener.OpenDisk(source);
                var stoppedEarly = false;
                IAsyncEnumerable<Cinder.Carving.CarveHit> hits;
                if (freeOnly)
                {
                    var free = Cinder.Filesystems.FreeSpaceMap.Read(fs, completeness, ct)
                        ?? throw new InvalidOperationException("no NTFS, FAT or ext file system was found in it, so there is no telling which space is free. Untick \"Free space only\" to carve all of it.");
                    freeBytes = free.Sum(r => r.Length);
                    hits = new Cinder.Carving.SlackUnallocCarver(carver).CarveRegionsAsync(
                        fs, free.Select(r => new Cinder.Carving.CarveRegion(r.Volume, r.Offset, r.Length)), output, ct);
                }
                else
                {
                    hits = carver.CarveAsync(fs, output, ct: ct);
                }
                await foreach (var hit in hits.ConfigureAwait(false))
                {
                    // A hit is on disk by the time it arrives here, so it is listed before the
                    // limit is looked at: the folder never holds a file the list does not.
                    found.Add(hit);
                    if (found.Count > MaxHits)
                    {
                        stoppedEarly = true;
                        break;
                    }
                    if (found.Count % 50 == 0)
                    {
                        ((IProgress<int>)progress).Report(found.Count);
                    }
                }
                // A damaged E01 / AFF4 chunk reads as zeros: nothing can be carved from it.
                damagedChunks = fs is Cinder.Imaging.IEvidenceDamageSource d ? d.DamagedChunks.Count : 0;
                return stoppedEarly;
            }, ct);
            var saved = found.Count(h => h.OutputPath is not null && h.Validated);
            var partial = found.Count(h => h.OutputPath is not null && !h.Validated);
            var rejected = found.Count - saved - partial;
            if (capped)
            {
                completeness.Add(ScanGapKind.LimitReached, "Carving", $"stopped at {found.Count:N0} results, so the source was not carved to the end");
            }
            if (damagedChunks > 0)
            {
                completeness.Add(ScanGapKind.Damaged, System.IO.Path.GetFileName(source), "chunks of the image read as zeros", damagedChunks);
            }
            _completeness = completeness;
            StatusLine = capped
                ? $"Stopped at {found.Count:N0} results; the source was not carved to the end. {saved:N0} file{(saved == 1 ? "" : "s")} recovered into {output}."
                : found.Count == 0
                    ? "Nothing recovered: no known file headers were found in the source."
                    : $"Recovered {saved:N0} file{(saved == 1 ? "" : "s")} into {output}.";
            if (freeOnly)
            {
                StatusLine += $" Only free space was searched ({HexViewModel.FormatSize(freeBytes)}).";
                if (completeness.Count(ScanGapKind.UnreadVolume) > 0)
                {
                    StatusLine += " WARNING: " + string.Join("; ", completeness.Examples.Where(g => g.Kind == ScanGapKind.UnreadVolume).Select(g => $"{g.What} was left out: {g.Reason}")) + ".";
                }
            }
            if (partial > 0)
            {
                StatusLine += $" {partial:N0} damaged file{(partial == 1 ? " was" : "s were")} saved in part (\".partial\" in the name).";
            }
            if (rejected > 0)
            {
                StatusLine += $" {rejected:N0} more looked like a file header but failed the structure check and {(rejected == 1 ? "was" : "were")} not saved; see the Note column.";
            }
            if (damagedChunks > 0)
            {
                StatusLine += $" WARNING: {damagedChunks:N0} damaged chunk{(damagedChunks == 1 ? "" : "s")} in the source image read as zeros, so files in those regions could not be recovered.";
            }
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.ParserRan,
                new { Tool = Id, Evidence = source, Output = output, Recovered = saved, SavedInPart = partial, Recognised = found.Count, FreeSpaceOnly = freeOnly, StoppedEarly = capped, SourceDamagedChunks = damagedChunks, Coverage = completeness.HasNotes ? completeness.ToDetail() : null }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            StatusLine = $"Stopped. The {found.Count(h => h.OutputPath is not null):N0} files recovered so far are in {output}; the source was not carved to the end.";
            completeness.Add(ScanGapKind.LimitReached, "Carving", "stopped by the examiner, so the source was not carved to the end");
            _completeness = completeness;
            await LogUnfinishedAsync("stopped", null);
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not carve {System.IO.Path.GetFileName(source)}: {ex.Message}";
            completeness.Add(ScanGapKind.Damaged, "Carving", $"ended by an error: {ex.Message}");
            _completeness = completeness;
            await LogUnfinishedAsync("failed", ex.Message);
        }
        foreach (var hit in found)
        {
            Hits.Add(hit);
        }

        // The files recovered so far are on the disk, so the case has to know of them.
        Task LogUnfinishedAsync(string outcome, string? reason) => ActiveCaseContext.LogRunAsync(
            custodyCase, Id, source, outcome, found.Count, truncated: true, reason: reason, detail: new { Output = output, FreeSpaceOnly = freeOnly }, coverage: completeness);
    }

    /// <summary>Open the selected recovered file in the Hex Viewer.</summary>
    [RelayCommand]
    private void OpenHit(Cinder.Carving.CarveHit? hit)
    {
        hit ??= SelectedHit;
        if (hit?.OutputPath is { Length: > 0 } path && File.Exists(path))
        {
            AppNavigator.OpenInHex?.Invoke(path, null);
        }
    }

    [RelayCommand]
    private async Task ExportAsync(string format, CancellationToken ct)
    {
        var rows = Hits.Select(h => (object)new
        {
            Type = h.Label,
            h.Extension,
            Offset = $"0x{h.Offset:X}",
            h.Length,
            h.Validated,
            File = h.OutputPath ?? "",
            Note = h.Note ?? "",
            Source = _resultsOf.Source ?? "",
        }).ToList();
        if (await ToolExport.SaveRowsAsync(Id, "carved-files", format, rows, ct, new ToolExport.Source(Title, _resultsOf.Source, Completeness: _completeness), _resultsOf.Case) is { } status) StatusLine = status;
    }
}
