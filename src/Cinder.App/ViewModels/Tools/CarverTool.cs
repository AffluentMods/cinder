using System.Collections.ObjectModel;
using Avalonia.Platform.Storage;
using Cinder.App.Services;
using Cinder.Core.Custody;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class CarverTool
{
    /// <summary>Files recovered per run. Reaching it is reported, never passed off as "that was all".</summary>
    private const int MaxHits = 10_000;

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
        var progress = new Progress<int>(n => StatusLine = $"Carving… {n:N0} files recovered so far");
        try
        {
            capped = await Task.Run(async () =>
            {
                Directory.CreateDirectory(output);
                var carver = new Cinder.Carving.FileCarver();
                await using var fs = Cinder.Imaging.EvidenceOpener.Open(source);
                var stoppedEarly = false;
                await foreach (var hit in carver.CarveAsync(fs, output, ct: ct).ConfigureAwait(false))
                {
                    if (found.Count >= MaxHits)
                    {
                        stoppedEarly = true;
                        break;
                    }
                    found.Add(hit);
                    if (found.Count % 50 == 0)
                    {
                        ((IProgress<int>)progress).Report(found.Count);
                    }
                }
                // A damaged E01 / AFF4 chunk reads as zeros: nothing can be carved from it.
                damagedChunks = fs is Cinder.Imaging.IEvidenceDamageSource d ? d.DamagedChunks.Count : 0;
                return stoppedEarly;
            }, ct);
            var saved = found.Count(h => h.OutputPath is not null);
            var rejected = found.Count - saved;
            StatusLine = capped
                ? $"Stopped at {MaxHits:N0} results; the source was not carved to the end."
                : found.Count == 0
                    ? "Nothing recovered: no known file headers were found in the source."
                    : $"Recovered {saved:N0} file{(saved == 1 ? "" : "s")} into {output}.";
            if (rejected > 0)
            {
                StatusLine += $" {rejected:N0} more looked like a file header but failed the structure check and {(rejected == 1 ? "was" : "were")} not saved; see the Note column.";
            }
            if (damagedChunks > 0)
            {
                StatusLine += $" WARNING: {damagedChunks:N0} damaged chunk{(damagedChunks == 1 ? "" : "s")} in the source image read as zeros, so files in those regions could not be recovered.";
            }
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.ParserRan,
                new { Tool = Id, Evidence = source, Output = output, Recovered = found.Count(h => h.OutputPath is not null), Recognised = found.Count, StoppedEarly = capped, SourceDamagedChunks = damagedChunks }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            StatusLine = $"Stopped. The {found.Count(h => h.OutputPath is not null):N0} files recovered so far are in {output}; the source was not carved to the end.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not carve {System.IO.Path.GetFileName(source)}: {ex.Message}";
        }
        foreach (var hit in found)
        {
            Hits.Add(hit);
        }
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
            Source = Source ?? "",
        }).ToList();
        if (await ToolExport.SaveRowsAsync(Id, "carved-files", format, rows, ct) is { } status) StatusLine = status;
    }
}
