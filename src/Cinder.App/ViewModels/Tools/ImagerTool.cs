using System.Collections.ObjectModel;
using Cinder.App.Services;
using Cinder.Core.Custody;
using Cinder.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// ACQUIRE: Imager / Verify / Mount / Convert / VSS / RAM / Carver / Cloud
// =====================================================================================

public sealed partial class ImagerTool
{
    /// <summary>What <see cref="StartCommand"/> is given to carry on with an unfinished image.</summary>
    public const string Continue = "continue";

    [ObservableProperty] private string? _source;
    [ObservableProperty] private string? _output;
    [ObservableProperty] private string _format = "Raw";
    [ObservableProperty] private string? _statusLine;

    /// <summary>Off by default: an existing image (or the remains of a failed run) is never replaced silently.</summary>
    [ObservableProperty] private bool _overwrite;

    /// <summary>On by default: an image that was never read back is not known to be readable.</summary>
    [ObservableProperty] private bool _verifyAfter = true;

    /// <summary>Off by default: stopping leaves nothing behind.</summary>
    [ObservableProperty] private bool _keepWhenStopped;

    /// <summary>Unreadable megabytes in a row that end the job. 0 never does.</summary>
    [ObservableProperty] private decimal? _stopAfterUnreadableMiB = 64;

    /// <summary>An unfinished raw image and its map are at the output path.</summary>
    [ObservableProperty] private bool _canContinue;

    [ObservableProperty] private string? _progressText;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private bool _progressUnknown = true;

    /// <summary>Names as examiners write them, the same list the Convert tool shows.</summary>
    public IReadOnlyList<string> Formats { get; } = ToolImaging.Formats;

    // ---- choosing a drive ---------------------------------------------------------------------

    /// <summary>The disks of this computer, once they have been listed.</summary>
    public ObservableCollection<DriveRow> Drives { get; } = [];

    [ObservableProperty] private DriveRow? _selectedDrive;

    /// <summary>What to know about the chosen drive before imaging it, or why none could be listed.</summary>
    [ObservableProperty] private string? _driveNote;

    /// <summary>Asks the system for its disks. Replaced in tests, which must not look at real ones.</summary>
    internal Func<IReadOnlyList<BlockDevice>> ListDrives { get; init; } = BlockDevices.List;

    [RelayCommand]
    private async Task RefreshDrivesAsync(CancellationToken ct)
    {
        SelectedDrive = null;
        Drives.Clear();
        DriveNote = "Asking the system for its drives.";
        try
        {
            foreach (var d in await Task.Run(ListDrives, ct))
            {
                Drives.Add(new DriveRow(d));
            }
            DriveNote = Drives.Count == 0
                ? "No drives were found. Type the device name above."
                : "Compare the serial number with the label of the drive before you choose.";
        }
        catch (Exception ex)
        {
            DriveNote = $"The drives could not be listed: {ex.Message} Type the device name above.";
        }
    }

    partial void OnSelectedDriveChanged(DriveRow? value)
    {
        if (value is null)
        {
            return;
        }
        Source = value.Device.Path;
        DriveNote = value.Device.IsSystemDisk
            ? "WARNING: this is the disk this computer runs from. It changes while it is read, so its image will not be consistent."
            : value.Device.ReadOnly == true
                ? "The system reports this drive as read-only. That alone does not prove that a write-blocker is in place."
                : "This drive is not write-protected. Attach evidence through a hardware write-blocker.";
    }

    // ---- where the image goes -----------------------------------------------------------------

    partial void OnFormatChanged(string value)
    {
        Output = ToolImaging.FitExtension(Output, value);
        LookForUnfinished();
    }

    partial void OnOutputChanged(string? value) => LookForUnfinished();

    private void LookForUnfinished() =>
        CanContinue = Format == "Raw" && !string.IsNullOrWhiteSpace(Output) && InProcessImager.CanResume(Output);

    [RelayCommand]
    private async Task PickSourceAsync(CancellationToken ct)
    {
        var path = await ToolDialog.PickFileAsync("Pick a source disk image / file");
        if (!string.IsNullOrEmpty(path)) Source = path;
    }

    [RelayCommand]
    private async Task PickOutputAsync(CancellationToken ct)
    {
        var ext = ToolImaging.FormatOf(Format).DefaultExtension();
        var path = await ToolDialog.SaveFileAsync("Output image", $"image{ext}", ext.TrimStart('.'));
        if (!string.IsNullOrEmpty(path)) Output = path;
    }

    // ---- imaging ------------------------------------------------------------------------------

    /// <param name="mode"><see cref="Continue"/> to carry on with an unfinished image, anything else to start.</param>
    /// <param name="ct">Cancelled by the Stop button.</param>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task StartAsync(string? mode, CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        if (string.IsNullOrWhiteSpace(Source) || string.IsNullOrWhiteSpace(Output))
        {
            StatusLine = "Choose what to image and where to save the image.";
            return;
        }
        const string HowToContinue = "Choose \"Continue the unfinished image\" to read what is missing.";
        // The fields can be edited while the job runs; the result and the custody entry are about these.
        var (source, output, fmt) = (Source, Output, ToolImaging.FormatOf(Format));
        var resume = mode == Continue;
        var started = DateTime.UtcNow;
        (ProgressText, ProgressPercent, ProgressUnknown) = (null, 0, true);
        try
        {
            var progress = new Progress<ImageJobProgress>(ShowProgress);
            StatusLine = InProcessImager.IsDevicePath(source)
                ? "Imaging the device. This needs Administrator / root, and a write-blocker on the source."
                : resume ? "Continuing the unfinished image." : "Imaging.";
            var job = new ImageJob(source, output, fmt,
                ExaminerName: Environment.UserName,
                CaseNumber: custodyCase?.Name,
                Overwrite: Overwrite,
                AbortAfterUnreadableMiB: StopAfterUnreadableMiB is { } limit ? (int)limit : null,
                VerifyAfter: VerifyAfter,
                KeepPartialOnStop: KeepWhenStopped,
                Resume: resume);
            // Opening a large container or a sleeping disk takes seconds: not on the UI thread.
            var result = await Task.Run(() =>
            {
                var described = EvidenceOpener.IsEwf(source) ? "Decoded from EWF" : EvidenceOpener.IsAff4(source) ? "Decoded from AFF4" : null;
                return new InProcessImager().ImageAsync(job with { Description = described }, progress, ct);
            }, ct);

            var lines = new List<string>
            {
                $"Image complete: {result.BytesWritten:N0} bytes written to {output}",
                $"MD5      {result.Md5}",
                $"SHA-256  {result.Sha256}",
            };
            if (ImagingText.Check(result.OutputCheck) is { } check)
            {
                lines.Add(check);
            }
            lines.AddRange(ImagingText.Notes(result, fmt));
            StatusLine = string.Join(Environment.NewLine, lines);
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.EvidenceImaged, new
            {
                Source = source,
                Output = output,
                Format = fmt.ToString(),
                Continued = resume,
                result.BytesWritten,
                result.SourceLength,
                result.PaddingBytes,
                result.Md5,
                result.Sha1,
                result.Sha256,
                result.BadSectors,
                result.SourceDamagedChunks,
                OutputCheck = result.OutputCheck?.Status.ToString(),
                ElapsedSeconds = result.Elapsed.TotalSeconds,
            }, CancellationToken.None);
        }
        catch (OperationCanceledException ex)
        {
            StatusLine = ImagingText.Stopped(output, HowToContinue);
            if (ImagingText.LeftUnfinishedImage(ex, output, started))
            {
                await LogUnfinishedAsync("Stopped by the examiner.");
            }
        }
        catch (Exception ex)
        {
            StatusLine = ImagingText.Failure(ex, output, "tick \"Replace an existing image\"", HowToContinue);
            if (ImagingText.LeftUnfinishedImage(ex, output, started))
            {
                await LogUnfinishedAsync(ex.Message);
            }
        }
        finally
        {
            LookForUnfinished();
        }

        Task LogUnfinishedAsync(string why) => ActiveCaseContext.LogAsync(custodyCase, CustodyAction.EvidenceImaged, new
        {
            Source = source,
            Output = output,
            Format = fmt.ToString(),
            Complete = false,
            Partial = output + InProcessImager.PartialSuffix,
            Error = why,
        }, CancellationToken.None);
    }

    private void ShowProgress(ImageJobProgress p)
    {
        ProgressText = ImagingText.Progress(p);
        ProgressUnknown = ImagingText.Percent(p) is null;
        ProgressPercent = ImagingText.Percent(p) ?? 0;
    }
}

/// <summary>A drive as the picker shows it: enough to match it with the label on the drive.</summary>
public sealed record DriveRow(BlockDevice Device)
{
    public string Title => string.Join("  ",
        Device.Path,
        string.IsNullOrWhiteSpace(Device.Model) ? "unknown model" : Device.Model,
        Device.SizeBytes is { } size ? $"{size / 1_000_000_000.0:0.#} GB" : "no size (no medium?)");

    public string Detail => string.Join("  ", new[]
    {
        "Serial " + (string.IsNullOrWhiteSpace(Device.Serial) ? "not reported" : Device.Serial),
        Device.Bus,
        Device.IsSystemDisk ? "THIS COMPUTER'S SYSTEM DISK" : null,
        Device.ReadOnly == true ? "read-only" : null,
    }.Where(s => !string.IsNullOrEmpty(s)));
}

/// <summary>What the Imager and Convert screens share about image formats.</summary>
internal static class ToolImaging
{
    public static IReadOnlyList<string> Formats { get; } = ["Raw", "E01", "AFF4", "VHD", "VHDX"];

    public static ImageFormat FormatOf(string name) => name switch
    {
        "E01" => ImageFormat.Ewf,
        "AFF4" => ImageFormat.Aff4,
        "VHD" => ImageFormat.Vhd,
        "VHDX" => ImageFormat.Vhdx,
        _ => ImageFormat.Raw,
    };

    /// <summary>
    /// The output name with the extension of the format now chosen, when it had that of another
    /// format. A raw image called .E01 is refused by every tool that is given it later. A name
    /// with an extension of the examiner's own is left alone.
    /// </summary>
    public static string? FitExtension(string? output, string format)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return output;
        }
        ImageFormat? kind = Path.GetExtension(output).ToLowerInvariant() switch
        {
            ".dd" or ".raw" or ".img" => ImageFormat.Raw,
            ".e01" => ImageFormat.Ewf,
            ".aff4" or ".af4" => ImageFormat.Aff4,
            ".vhd" => ImageFormat.Vhd,
            ".vhdx" => ImageFormat.Vhdx,
            _ => null,
        };
        var wanted = FormatOf(format);
        return kind is null || kind == wanted ? output : Path.ChangeExtension(output, wanted.DefaultExtension());
    }
}
