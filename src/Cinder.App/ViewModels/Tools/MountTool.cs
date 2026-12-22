using Cinder.App.Services;
using Cinder.Core.Custody;
using Cinder.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class MountTool
{
    [ObservableProperty] private string? _imagePath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMounted))]
    private string? _mountedAt;

    [ObservableProperty] private string? _statusLine;

    private IImageMounter? _mounter;
    private MountedImage? _handle;

    public bool IsMounted => MountedAt is not null;

    /// <summary>
    /// The folder of helper scripts some mounters use. Beside the program when installed, a few
    /// levels up when run from the source tree; the old code only knew the source-tree layout,
    /// so an installed copy looked in a folder that did not exist.
    /// </summary>
    private static string ParsersDirectory()
    {
        var beside = System.IO.Path.Combine(AppContext.BaseDirectory, "parsers");
        return Directory.Exists(beside)
            ? beside
            : System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "parsers"));
    }

    [RelayCommand]
    private async Task PickAndMountAsync(CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        if (IsMounted)
        {
            StatusLine = "Unmount the current image first.";
            return;
        }
        var path = await ToolDialog.PickFileAsync("Pick the image to mount read-only");
        if (string.IsNullOrEmpty(path)) return;
        ImagePath = path;
        StatusLine = "Mounting…";
        try
        {
            _mounter = ImageMounterFactory.ForCurrentPlatform(ParsersDirectory());
            _handle = await _mounter.MountReadOnlyAsync(path, ct);
            MountedAt = _handle.MountPoint;
            StatusLine = "Mounted read-only. It stays mounted, even after Cinder closes, until you unmount it here.";
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.EvidenceMounted, new
            {
                Image = path,
                _handle.MountPoint,
                ReadOnly = true,
            }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            StatusLine = "Stopped.";
        }
        catch (Exception ex)
        {
            _handle = null;
            MountedAt = null;
            StatusLine = $"Could not mount {System.IO.Path.GetFileName(path)}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task UnmountAsync(CancellationToken ct)
    {
        var custodyCase = ActiveCaseContext.Current;
        if (_mounter is null || _handle is null)
        {
            return;
        }
        var handle = _handle;
        StatusLine = "Unmounting…";
        try
        {
            await _mounter.UnmountAsync(handle, ct);
            _handle = null;
            MountedAt = null;
            StatusLine = "Unmounted.";
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.EvidenceUnmounted, new
            {
                Image = ImagePath,
                handle.MountPoint,
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not unmount {handle.MountPoint}: {ex.Message} Close any program that has files open on it and try again.";
        }
    }
}
