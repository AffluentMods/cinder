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

    [ObservableProperty] private string? _progressText;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private bool _progressUnknown = true;

    /// <summary>Every target is written in-process; the source can be raw, E01, AFF4, VHD or VHDX.</summary>
    public IReadOnlyList<string> Formats { get; } = ToolImaging.Formats;

    partial void OnFormatChanged(string value) => Output = ToolImaging.FitExtension(Output, value);

    [RelayCommand]
    private async Task PickSourceAsync(CancellationToken ct)
    {
        var p = await ToolDialog.PickFileAsync("Source image (raw, .E01 chain, .aff4, .vhd, .vhdx)");
        if (!string.IsNullOrEmpty(p)) Source = p;
    }

    [RelayCommand]
    private async Task PickOutputAsync(CancellationToken ct)
    {
        var ext = ToolImaging.FormatOf(Format).DefaultExtension();
        var p = await ToolDialog.SaveFileAsync("Output", "out" + ext, ext.TrimStart('.'));
        if (!string.IsNullOrEmpty(p)) Output = p;
    }

    /// <summary>
    /// Reads the source through whichever reader understands it, writes the target through
    /// <see cref="InProcessImager"/> (hashing as it streams), then re-reads the finished output
    /// and checks it hashes back to the same digest. When the source was a container with a
    /// recorded acquisition hash, that is compared too, so the conversion is also a
    /// verification of both ends.
    /// </summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task RunAsync(CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        if (string.IsNullOrWhiteSpace(Source) || string.IsNullOrWhiteSpace(Output))
        {
            StatusLine = "Choose the image to convert and where to save the result.";
            return;
        }
        // The fields can be edited while the job runs; the result and the custody entry are about these.
        var (source, output, fmt, overwrite) = (Source, Output, ToolImaging.FormatOf(Format), Overwrite);
        (ProgressText, ProgressPercent, ProgressUnknown) = (null, 0, true);
        StatusLine = $"Converting to {Format}. The output is read back afterwards to check it.";
        try
        {
            var progress = new Progress<ImageJobProgress>(p =>
            {
                ProgressText = ImagingText.Progress(p);
                ProgressUnknown = ImagingText.Percent(p) is null;
                ProgressPercent = ImagingText.Percent(p) ?? 0;
            });
            var r = await Task.Run(() => ImageConverter.ConvertAsync(source, output, fmt, Environment.UserName,
                progress: progress, ct: ct, overwrite: overwrite), ct);

            StatusLine = string.Join(Environment.NewLine, Report(r, output, fmt));
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.EvidenceImaged, new
            {
                Operation = "convert",
                Source = source,
                Output = output,
                Format = fmt.ToString(),
                r.Image.BytesWritten,
                r.Image.Md5,
                r.Image.Sha1,
                r.Image.Sha256,
                r.Image.BadSectors,
                OutputVerified = r.MatchesRecorded,
                OutputCheck = r.Image.OutputCheck?.Status.ToString(),
                SourceRecordedMd5 = r.RecordedMd5,
                SourceRecordedSha1 = r.RecordedSha1,
                SourceVerified = r.SourceMatchesRecorded,
                r.SourceDamagedChunks,
                r.OutputDamagedChunks,
                r.SourceWarnings,
            }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            StatusLine = "Stopped. The unfinished output was deleted.";
        }
        catch (Exception ex)
        {
            StatusLine = ImagingText.Failure(ex, output, "tick \"Replace an existing image\"", "");
        }
    }

    internal static IReadOnlyList<string> Report(ImageConverter.ConversionResult r, string output, ImageFormat fmt) =>
    [
        $"Converted: {r.Image.BytesWritten:N0} bytes written to {output}",
        $"MD5      {r.Image.Md5}",
        $"SHA-256  {r.Image.Sha256}",
        .. ImagingText.Conversion(r, fmt),
    ];
}
