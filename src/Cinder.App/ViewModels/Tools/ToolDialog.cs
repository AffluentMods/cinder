using Avalonia.Platform.Storage;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// Shared dialog helper.
// =====================================================================================

internal static class ToolDialog
{
    /// <param name="title">The dialog's heading.</param>
    /// <param name="typeName">What the file filter is called.</param>
    /// <param name="pattern">One file pattern, or several separated by semicolons.</param>
    public static async Task<string?> PickFileAsync(string title, string? typeName = null, string? pattern = null)
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return null;
        var opts = new FilePickerOpenOptions { Title = title, AllowMultiple = false };
        if (typeName is not null && pattern is not null)
        {
            opts.FileTypeFilter = [new FilePickerFileType(typeName) { Patterns = pattern.Split(';') }];
        }
        var picked = await owner.StorageProvider.OpenFilePickerAsync(opts);
        return picked.FirstOrDefault()?.TryGetLocalPath();
    }

    public static async Task<string?> SaveFileAsync(string title, string suggestedName, string defaultExtension)
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return null;
        var picked = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = defaultExtension,
        });
        return picked?.TryGetLocalPath();
    }
}
