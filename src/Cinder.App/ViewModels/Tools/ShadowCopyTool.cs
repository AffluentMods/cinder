using System.Collections.ObjectModel;
using System.Globalization;
using Cinder.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class ShadowCopyTool
{
    [ObservableProperty] private string? _statusLine;

    /// <summary>"Nothing listed yet" and "listed, and there are none" are different answers.</summary>
    [ObservableProperty] private string _emptyTitle = "Snapshots on this computer";

    public ObservableCollection<Cinder.Native.ShadowCopy> Snapshots { get; } = new();

    /// <summary>Replaced in tests, which must not depend on this computer's snapshots.</summary>
    internal Func<Cinder.Native.IShadowCopyEnumerator> CreateEnumerator { get; init; } = ShadowCopyService.ForCurrentPlatform;

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken ct)
    {
        Snapshots.Clear();
        StatusLine = "Listing snapshots.";
        try
        {
            // Enumeration shells out to the OS snapshot tools; keep it off the UI thread.
            var (found, problems) = await Task.Run(() =>
            {
                var enumerator = CreateEnumerator();
                return (enumerator.Enumerate(), enumerator.Problems);
            }, ct);
            foreach (var s in found)
            {
                Snapshots.Add(s);
            }
            // A tool that failed may be hiding the snapshots it would have listed.
            EmptyTitle = problems.Count > 0 ? "Could not list all snapshots" : "No snapshots found";
            StatusLine = (found.Count == 0
                ? "No snapshots were found on this computer."
                : $"{found.Count:N0} snapshot{(found.Count == 1 ? "" : "s")} found.")
                + (problems.Count > 0 ? " The list may be incomplete: " + string.Join(" ", problems) : "");
        }
        catch (Exception ex)
        {
            EmptyTitle = "Could not list snapshots";
            StatusLine = $"Could not list snapshots: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportAsync(string format, CancellationToken ct)
    {
        var rows = Snapshots.Select(s => (object)new
        {
            Snapshot = s.Id,
            Volume = s.Origin,
            CreatedUtc = s.CreatedUtc?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            Device = s.DevicePath,
            s.Notes,
        }).ToList();
        if (await ToolExport.SaveRowsAsync(Id, "snapshots", format, rows, ct) is { } status) StatusLine = status;
    }
}
