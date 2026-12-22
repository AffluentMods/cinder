using Cinder.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// DOCUMENTS — pick + read text-ish files.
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
        Path = path;
        IsLoading = true;
        StatusLine = "Extracting…";
        Content = null;
        try
        {
            var result = await DocumentReader.ReadAsync(path, ct);
            if (result.Success)
            {
                Content = string.IsNullOrEmpty(result.Text)
                    ? "(no extractable text in this document)"
                    : result.Text;
                StatusLine = result.Status;
            }
            else
            {
                // Surface the friendly explanation as the body so the user sees why nothing
                // came back — and the status line stays clean.
                Content = result.Status;
                StatusLine = $"{new FileInfo(path).Length:N0} bytes · no preview";
            }
        }
        catch (Exception ex)
        {
            StatusLine = $"Failed: {ex.Message}";
            Content = null;
        }
        finally
        {
            IsLoading = false;
        }
    }
}
