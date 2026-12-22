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

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken ct)
    {
        Snapshots.Clear();
        StatusLine = "Listing snapshots…";
        try
        {
            // Enumeration shells out to the OS snapshot tools; keep it off the UI thread.
            var found = await Task.Run(() => ShadowCopyService.ForCurrentPlatform().Enumerate().ToList(), ct);
            foreach (var s in found)
            {
                Snapshots.Add(s);
            }
            EmptyTitle = "No snapshots found";
            StatusLine = found.Count == 0
                ? "This computer has no snapshots, or Cinder is not running as Administrator / root."
                : $"{found.Count:N0} snapshot{(found.Count == 1 ? "" : "s")} found.";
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
            CreatedUtc = s.CreatedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            s.Notes,
        }).ToList();
        if (await ToolExport.SaveRowsAsync(Id, "snapshots", format, rows, ct) is { } status) StatusLine = status;
    }
}
