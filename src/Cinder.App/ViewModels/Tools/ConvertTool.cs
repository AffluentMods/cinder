using Cinder.App.Services;
using Cinder.Core.Custody;
using Cinder.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class ConvertTool
{
    [ObservableProperty] private string? _source;
    [ObservableProperty] private string? _output;
    [ObservableProperty] private string _format = "Raw";
    [ObservableProperty] private string? _statusLine;

    /// <summary>Off by default: an existing image (or the remains of a failed run) is never replaced silently.</summary>
    [ObservableProperty] private bool _overwrite;

    /// <summary>Every target is written in-process; the source can be raw, E01, AFF4, VHD or VHDX.</summary>
    public IReadOnlyList<string> Formats { get; } = ["Raw", "E01", "AFF4", "VHD", "VHDX"];

    [ObservableProperty] private long _bytesConverted;

    private ImageFormat TargetFormat => Format switch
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
        var p = await ToolDialog.PickFileAsync("Source image (raw, .E01 chain, .aff4, .vhd, .vhdx)");
        if (!string.IsNullOrEmpty(p)) Source = p;
    }

    [RelayCommand]
    private async Task PickOutputAsync(CancellationToken ct)
    {
        var ext = TargetFormat.DefaultExtension();
        var p = await ToolDialog.SaveFileAsync("Output", "out" + ext, ext.TrimStart('.'));
        if (!string.IsNullOrEmpty(p)) Output = p;
    }

    /// <summary>
    /// Reads the source through whichever reader understands it, writes the target through
    /// <see cref="InProcessImager"/> (hashing as it streams), then re-reads the finished output
    /// and checks it hashes back to the same digest. When the source was a container with a
    /// recorded acquisition hash, that is compared too — so the conversion is also a
    /// verification of both ends.
    /// </summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task RunAsync(CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        if (string.IsNullOrEmpty(Source) || string.IsNullOrEmpty(Output))
        {
            StatusLine = "Choose the image to convert and where to save the result.";
            return;
        }
        BytesConverted = 0;
        StatusLine = $"Converting to {Format}. The output is read back afterwards to check it.";
        try
        {
            var progress = new Progress<ImageJobProgress>(p => BytesConverted = p.BytesRead);
            var r = await ImageConverter.ConvertAsync(Source, Output, TargetFormat, Environment.UserName, progress: progress, ct: ct, overwrite: Overwrite);

            var lines = new List<string>
            {
                $"Converted: {r.Image.BytesWritten:N0} bytes written to {Output}",
                $"MD5      {r.Image.Md5}",
                $"SHA-256  {r.Image.Sha256}",
            };
            if (r.SourceDamagedChunks > 0)
            {
                // The flags are false in this case because the source itself was damaged,
                // not because the conversion went wrong: say which.
                lines.Add($"WARNING: the source had {r.SourceDamagedChunks:N0} damaged chunk{(r.SourceDamagedChunks == 1 ? "" : "s")}. Those regions are zeros in the output, so the output is a faithful copy of a damaged image, not of the original media.");
            }
            else
            {
                lines.Add(r.SourceMatchesRecorded switch
                {
                    true => "Source check: passed. The source matches the hash recorded when it was acquired.",
                    false => "Source check: FAILED. The source does not match the hash recorded when it was acquired; it has changed since acquisition.",
                    null => "Source check: not possible. The source carries no recorded hash to compare against.",
                });
            }
            lines.Add(r.OutputDamagedChunks > 0
                ? $"Output check: FAILED. {r.OutputDamagedChunks:N0} chunk{(r.OutputDamagedChunks == 1 ? "" : "s")} of the output could not be read back. Do not use this file."
                : r.SourceDamagedChunks > 0
                    ? "Output check: the output reads back exactly as written."
                    : r.MatchesRecorded switch
                    {
                        true => "Output check: passed. The output was read back and matches what was written.",
                        false => "Output check: FAILED. The output does not read back as written. Do not use this file.",
                        null => "Output check: not possible. The output could not be read back.",
                    });
            StatusLine = string.Join(Environment.NewLine, lines);
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.EvidenceImaged, new
            {
                Operation = "convert",
                Source,
                Output,
                Format = TargetFormat.ToString(),
                r.Image.BytesWritten,
                r.Image.Md5,
                r.Image.Sha1,
                r.Image.Sha256,
                r.Image.BadSectors,
                OutputVerified = r.MatchesRecorded,
                SourceRecordedMd5 = r.RecordedMd5,
                SourceRecordedSha1 = r.RecordedSha1,
                SourceVerified = r.SourceMatchesRecorded,
                r.SourceDamagedChunks,
                r.OutputDamagedChunks,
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
            StatusLine = "Stopped. The unfinished output was deleted.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Conversion failed: {ex.Message}{Environment.NewLine}Anything written so far is at {Output}.partial and is not a complete image.";
        }
    }
}
