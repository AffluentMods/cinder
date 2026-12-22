using Cinder.App.Services;
using Cinder.Core.Custody;
using Cinder.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class MountTool
{
    [ObservableProperty] private string? _imagePath;

    /// <summary>Every drive or folder the image shows up as, one per line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMounted))]
    private string? _mountedAt;

    [ObservableProperty] private string? _statusLine;

    /// <summary>The mount this run made: what to detach, with what, and whose custody log it is in.</summary>
    private (IImageMounter Mounter, MountedImage Handle, CaseSession? Case)? _mount;

    public bool IsMounted => MountedAt is not null;

    /// <summary>Replaced in tests, which attach nothing.</summary>
    internal Func<IImageMounter> CreateMounter { get; init; } = () => ImageMounterFactory.ForCurrentPlatform();

    [RelayCommand]
    private async Task PickAndMountAsync(CancellationToken ct)
    {
        if (IsMounted)
        {
            StatusLine = "Unmount the current image first.";
            return;
        }
        var path = await ToolDialog.PickFileAsync("Pick the image to mount read-only");
        if (!string.IsNullOrEmpty(path))
        {
            await MountAsync(path, ct);
        }
    }

    internal async Task MountAsync(string path, CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        ImagePath = path;
        StatusLine = "Mounting.";
        try
        {
            var mounter = CreateMounter();
            // Not tied to the token here: a mount that succeeded must always come back with its handle.
            var handle = await Task.Run(() => mounter.MountReadOnlyAsync(path, ct), CancellationToken.None);
            _mount = (mounter, handle, custodyCase);
            MountedAt = string.Join(Environment.NewLine, handle.MountPoints);
            StatusLine = "Mounted read-only. Unmount it here before you close Cinder; it stays mounted otherwise.";
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.EvidenceMounted, new
            {
                Image = path,
                handle.MountPoints,
                ReadOnly = true,
            }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            StatusLine = "Stopped. Nothing is mounted.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not mount {Path.GetFileName(path)}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task UnmountAsync(CancellationToken ct)
    {
        if (_mount is not { } mount)
        {
            return;
        }
        StatusLine = "Unmounting.";
        try
        {
            await Task.Run(() => mount.Mounter.UnmountAsync(mount.Handle, ct), CancellationToken.None);
            _mount = null;
            MountedAt = null;
            StatusLine = "Unmounted.";
            // The case the image was mounted under, not the one that is open now: the two halves
            // of one event belong in the same chain of custody.
            await ActiveCaseContext.LogAsync(mount.Case, CustodyAction.EvidenceUnmounted, new
            {
                Image = mount.Handle.ImagePath,
                mount.Handle.MountPoints,
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not unmount {mount.Handle.MountPoint}: {ex.Message} Close any program that has files open on it and try again.";
        }
    }
}
