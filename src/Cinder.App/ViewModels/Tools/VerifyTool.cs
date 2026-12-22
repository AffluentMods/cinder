using Cinder.App.Services;
using Cinder.Core.Custody;
using Cinder.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class VerifyTool
{
    [ObservableProperty] private string? _imagePath;
    [ObservableProperty] private string? _resultText;
    [ObservableProperty] private string? _statusLine;
    [ObservableProperty] private double _progressPercent;

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task PickAndRunAsync(CancellationToken ct)
    {
        var path = await ToolDialog.PickFileAsync("Pick the image to verify");
        if (!string.IsNullOrEmpty(path))
        {
            await VerifyAsync(path, ct);
        }
    }

    /// <summary>
    /// Re-hashes an image and compares the result with the hash recorded when it was made
    /// (<see cref="EvidenceVerifier"/>). The three outcomes are kept distinct on purpose:
    /// collapsing "nothing to compare with" into a boolean is how a tool ends up showing a
    /// failure for an image that merely has no recorded hash or, worse, a pass for one that was
    /// never checked.
    /// </summary>
    internal async Task VerifyAsync(string path, CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        ImagePath = path;
        ResultText = null;
        ProgressPercent = 0;
        StatusLine = "Verifying: reading the whole image again. Large images take a while.";
        var running = true;
        try
        {
            var progress = new Progress<ImageJobProgress>(p =>
            {
                // Reports are delivered later than they are made: one must not overwrite the verdict.
                if (running)
                {
                    StatusLine = ImagingText.Progress(p);
                    ProgressPercent = ImagingText.Percent(p) ?? 0;
                }
            });
            var r = await EvidenceVerifier.VerifyAsync(path, progress, ct);
            running = false;
            StatusLine = string.Join(Environment.NewLine, ImagingText.Verdict(r));
            ResultText = ImagingText.Details(r);
            // A verification is the custody event that matters most: record the digests and the
            // verdict, not just that the tool ran. Stopping now would lose a finished result.
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.EvidenceHashed, new
            {
                Image = path,
                r.Container,
                r.BytesRead,
                r.Md5,
                r.Sha1,
                r.Sha256,
                r.RecordedMd5,
                r.RecordedSha1,
                r.RecordedSha256,
                r.ReferenceSource,
                r.DamagedChunks,
                r.Warnings,
                Verdict = r.Verdict.ToString().ToLowerInvariant(),
            }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            running = false;
            StatusLine = "Stopped before the whole image was read. Nothing was verified.";
        }
        catch (Exception ex)
        {
            running = false;
            StatusLine = $"Could not verify {Path.GetFileName(path)}: {ex.Message}";
        }
    }
}
