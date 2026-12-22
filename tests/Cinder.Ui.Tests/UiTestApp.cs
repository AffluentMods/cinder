using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Cinder.App.Services;
using Cinder.App.ViewModels;
using Cinder.App.Views;
using Cinder.Ui.Tests;

[assembly: AvaloniaTestApplication(typeof(UiTestApp))]

namespace Cinder.Ui.Tests;

public static class UiTestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Cinder.App.App>()
        .UseSkia()
        .WithInterFont()
        // Real drawing: text has to measure as it does on screen, or a clipping test proves nothing.
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    /// <summary>The examiner's own settings are never opened from a test.</summary>
    [ModuleInitializer]
    internal static void UseThrowawaySettings()
    {
        var path = Path.Combine(Path.GetTempPath(), "cinder-ui-tests-" + Guid.NewGuid().ToString("N"), "settings.json");
        SettingsStore.OpenDefault = () => new SettingsStore(path);
    }

    /// <summary>The main window with every command registered, not reading or writing the saved window layout.</summary>
    public static (MainWindow Window, MainWindowViewModel Vm) Open(double width, double height)
    {
        var registry = new CommandRegistry();
        var vm = new MainWindowViewModel(registry);
        CommandRegistration.RegisterBuiltIns(registry, vm);
        CommandRegistration.RegisterNavigation(registry, vm);
        var window = new MainWindow { DataContext = vm, PersistLayout = false, Width = width, Height = height };
        window.Show();
        return (window, vm);
    }
}
