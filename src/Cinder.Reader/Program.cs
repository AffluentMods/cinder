using Avalonia;

namespace Cinder.Reader;

/// <summary>
/// Cinder Reader: opens a case someone sent you, as a plain case file or an encrypted copy,
/// checks its custody log and shows its findings. It never writes to the case and has no parsers.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<ReaderApp>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
