using Cinder.App.Services;
using Cinder.Core.Evidence;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// DOCUMENTS: pick + read text-ish files.
// =====================================================================================

public sealed partial class DocumentsTool
{
    [ObservableProperty] private string? _path;
    [ObservableProperty] private string? _content;
    [ObservableProperty] private string? _statusLine;
    [ObservableProperty] private bool _isLoading;

    [RelayCommand]
    private async Task PickAsync(CancellationToken ct)
    {
        var path = await ToolDialog.PickFileAsync("Pick a document");
        if (string.IsNullOrEmpty(path)) return;
        await OpenPathAsync(path, ct);
    }

    /// <summary>Reads <paramref name="path"/>, as the command does after the file picker.</summary>
    internal async Task OpenPathAsync(string path, CancellationToken ct)
    {
        // The read belongs to the case it started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        Path = path;
        IsLoading = true;
        StatusLine = "Extracting…";
        Content = null;
        ReleaseResults();
        SetCoverage(null);
        try
        {
            var result = await DocumentReader.ReadAsync(path, ct);
            TieResultsTo(custodyCase);
            var coverage = new ScanCompleteness();
            if (result.Success)
            {
                Content = string.IsNullOrEmpty(result.Text)
                    ? "(no extractable text in this document)"
                    : result.Text;
                StatusLine = result.Status;
                if (result.Truncated)
                {
                    coverage.Add(ScanGapKind.LimitReached, System.IO.Path.GetFileName(path), "holds more text than is shown here");
                    SetCoverage(coverage);
                }
            }
            else
            {
                // The explanation goes in the body, where the text would have been, so the
                // examiner sees why nothing came back.
                Content = result.Status;
                StatusLine = File.Exists(path) ? $"{new FileInfo(path).Length:N0} bytes · no preview" : "No preview";
            }
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, path, result.Success ? "completed" : "failed", rows: 0,
                truncated: result.Truncated, reason: result.Success ? null : result.Status,
                detail: new { Characters = result.Text.Length }, coverage: coverage);
        }
        catch (OperationCanceledException)
        {
            StatusLine = "Stopped.";
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, path, "stopped", rows: 0);
        }
        catch (Exception ex)
        {
            StatusLine = $"Failed: {ex.Message}";
            Content = null;
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, path, "failed", rows: 0, reason: ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }
}
