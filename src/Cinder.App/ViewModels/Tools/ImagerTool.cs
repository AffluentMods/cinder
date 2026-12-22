using Cinder.App.Services;
using Cinder.Core.Custody;
using Cinder.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// ACQUIRE — Imager / Verify / Mount / Convert / VSS / RAM / Carver / Cloud
// =====================================================================================

public sealed partial class ImagerTool
{
    [ObservableProperty] private string? _source;
    [ObservableProperty] private string? _output;
    [ObservableProperty] private string _format = "Raw";
    [ObservableProperty] private string? _statusLine;
    [ObservableProperty] private long _bytesRead;

    /// <summary>Off by default: an existing image (or the remains of a failed run) is never replaced silently.</summary>
    [ObservableProperty] private bool _overwrite;

    /// <summary>Names as examiners write them, the same list the Convert tool shows.</summary>
    public IReadOnlyList<string> Formats { get; } = ["Raw", "E01", "AFF4", "VHD", "VHDX"];

    private ImageFormat SelectedFormat => Format switch
    {
        "E01" => ImageFormat.Ewf,
        "AFF4" => ImageFormat.Aff4,
        "VHD" => ImageFormat.Vhd,
        "VHDX" => ImageFormat.Vhdx,
        _ => ImageFormat.Raw,
    };

    [RelayCommand]
    private async Task PickSourceAsync(CancellationToken ct)
    {
        var path = await ToolDialog.PickFileAsync("Pick a source disk image / file");
        if (!string.IsNullOrEmpty(path)) Source = path;
    }

    [RelayCommand]
    private async Task PickOutputAsync(CancellationToken ct)
    {
        var ext = Format switch { "E01" => ".E01", "AFF4" => ".aff4", "VHD" => ".vhd", "VHDX" => ".vhdx", _ => ".dd" };
        var path = await ToolDialog.SaveFileAsync("Output image", $"image{ext}", ext.TrimStart('.'));
        if (!string.IsNullOrEmpty(path)) Output = path;
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task StartAsync(CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        if (string.IsNullOrEmpty(Source) || string.IsNullOrEmpty(Output))
        {
            StatusLine = "Choose what to image and where to save the image.";
            return;
        }
        var fmt = SelectedFormat;
        BytesRead = 0;
        try
        {
            var progress = new Progress<ImageJobProgress>(p => BytesRead = p.BytesRead);
            // In-process for every format: file, block device (\\.\PhysicalDriveN, /dev/sdX)
            // or a container decoded on the fly. Hash-on-read, retry then sector-level
            // fallback on read errors, a JSON acquisition log; raw / VHD / VHDX get a .sha256
            // companion the Verify tool reads, E01 and AFF4 carry their digests inside.
            StatusLine = InProcessImager.IsDevicePath(Source)
                ? "Imaging device — this needs Administrator / root and a write-blocker on the source…"
                : "Imaging…";
            var job = new ImageJob(Source, Output, fmt,
                ExaminerName: Environment.UserName,
                CaseNumber: ActiveCaseContext.Current?.Name,
                Description: EvidenceOpener.IsEwf(Source) ? "Decoded from EWF" : EvidenceOpener.IsAff4(Source) ? "Decoded from AFF4" : null,
                Overwrite: Overwrite);
            var result = await new InProcessImager().ImageAsync(job, progress, ct);

            var lines = new List<string>
            {
                $"Image complete: {result.BytesWritten:N0} bytes written to {Output}",
                $"MD5      {result.Md5}",
                $"SHA-256  {result.Sha256}",
            };
            if (result.PaddingBytes > 0)
            {
                lines.Add($"The source is not a whole number of sectors, so {result.PaddingBytes:N0} zero bytes were added to fill the last one. The hashes above cover the image as stored, padding included; the acquisition log also records the hashes of the source bytes alone.");
            }
            if (result.BadSectors > 0)
            {
                lines.Add($"WARNING: {result.BadSectors:N0} sector{(result.BadSectors == 1 ? "" : "s")} could not be read and {(result.BadSectors == 1 ? "was" : "were")} filled with zeros. Their offsets are in the .log.json beside the image"
                    + (fmt == ImageFormat.Ewf ? " and in the E01's own error list." : "."));
            }
            if (result.SourceDamagedChunks > 0)
            {
                lines.Add($"WARNING: the source container had {result.SourceDamagedChunks:N0} damaged chunk{(result.SourceDamagedChunks == 1 ? "" : "s")}; those regions are zeros in this image, and the hashes above describe the image, not the original media.");
            }
            StatusLine = string.Join(Environment.NewLine, lines);
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.EvidenceImaged, new
            {
                Source,
                Output,
                Format = fmt.ToString(),
                result.BytesWritten,
                result.PaddingBytes,
                result.Md5,
                result.Sha1,
                result.Sha256,
                result.BadSectors,
                result.SourceDamagedChunks,
                ElapsedSeconds = result.Elapsed.TotalSeconds,
            }, CancellationToken.None);
        }
        catch (OutputExistsException ex)
        {
            // Nothing was created or changed. An image is never replaced unless asked.
            StatusLine = "Not started: there is already a file where the image would go ("
                + string.Join(", ", ex.ExistingPaths.Select(p => System.IO.Path.GetFileName(p)))
                + "). A name ending in .partial is what is left of an earlier run that failed. "
                + "Choose another output name, or tick \"Replace an existing image\" if you are sure it is not needed.";
        }
        catch (OperationCanceledException)
        {
            StatusLine = "Stopped. The unfinished image was deleted; nothing was left at the output path.";
        }
        catch (AcquisitionAbortedException ex)
        {
            // The source kept failing. What was read is kept, clearly named as incomplete.
            StatusLine = $"Imaging stopped: {ex.Message}{Environment.NewLine}"
                + $"{ex.BytesAcquired:N0} bytes were acquired before it stopped. They are kept as an INCOMPLETE image: "
                + string.Join(", ", ex.PartialPaths)
                + ". The log beside it is marked incomplete. Do not treat it as a full image.";
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.EvidenceImaged, new
            {
                Source,
                Output,
                Format = fmt.ToString(),
                Complete = false,
                ex.BytesAcquired,
                Partial = ex.PartialPaths,
                Error = ex.Message,
            }, CancellationToken.None);
        }
        catch (UnauthorizedAccessException ex)
        {
            StatusLine = $"Access denied: {ex.Message} Imaging a disk needs Cinder to be started as Administrator (Windows) or root (Linux).";
        }
        catch (Exception ex)
        {
            StatusLine = $"Imaging failed: {ex.Message}{Environment.NewLine}Anything written so far is at {Output}.partial and is not a complete image.";
        }
    }
}
