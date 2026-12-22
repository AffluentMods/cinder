using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;

namespace Cinder.Reader;

public partial class ReaderWindow : Window
{
    public ReaderWindow()
    {
        AvaloniaXamlLoader.Load(this);
        AddHandler(DragDrop.DropEvent, OnDropAsync);
    }

    private ReaderViewModel? Vm => DataContext as ReaderViewModel;

    private async void OnOpenClickAsync(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open a case",
            FileTypeFilter =
            [
                new FilePickerFileType("Cinder cases") { Patterns = ["*.cinder", "*.cinderbundle"] },
                FilePickerFileTypes.All,
            ],
        });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path && Vm is { } vm)
        {
            await vm.OpenAsync(path);
        }
    }

    private async void OnDropAsync(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles()?.FirstOrDefault()?.TryGetLocalPath() is { } path && Vm is { IsBusy: false } vm)
        {
            await vm.OpenAsync(path);
        }
    }
}
