using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class RamCaptureTool
{
    [ObservableProperty] private string? _output;
    [ObservableProperty] private string? _statusLine;

    [RelayCommand]
    private async Task PickAndCaptureAsync(CancellationToken ct)
    {
        // Nothing is captured in this build, so do not ask where to save a dump that will not exist.
        StatusLine = "RAM capture is not available in this build. Capture with WinPmem (Windows) or LiME (Linux), then open the dump in the Memory tool.";
        await Task.CompletedTask;
        _ = ct;
    }
}
