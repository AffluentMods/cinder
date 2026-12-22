using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Cinder.Reader;

public partial class ReaderApp : Avalonia.Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new ReaderViewModel();
            desktop.MainWindow = new ReaderWindow { DataContext = vm };
            // The temporary copy of an encrypted case goes when the window does.
            desktop.Exit += (_, _) => vm.Dispose();
            if (desktop.Args is [var path, ..] && File.Exists(path))
            {
                _ = vm.OpenAsync(path);
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
