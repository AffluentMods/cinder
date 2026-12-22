using Cinder.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// Settings — surfaced as a button that opens the existing dialog.
// =====================================================================================

public sealed partial class SettingsTool
{
    /// <summary>
    /// Where the settings page reads and writes. The screenshot harness points this at a
    /// throwaway file so a render never touches the examiner's own settings.
    /// </summary>
    public static Func<SettingsStore> StoreFactory { get; set; } = () => new SettingsStore();

    private SettingsFormViewModel? _form;

    /// <summary>Created on first use, so the file is not read until the page is opened.</summary>
    public SettingsFormViewModel Form
    {
        get => _form ??= new SettingsFormViewModel(StoreFactory());
        private set => SetProperty(ref _form, value);
    }
    [ObservableProperty] private string? _statusLine;

    [RelayCommand]
    private void Save()
    {
        Form.SaveCommand.Execute(null);
        // A failure is shown by the form itself (Form.SaveError), in place of this line.
        StatusLine = Form.HasSaveError ? null : "Settings saved. They apply from now on.";
    }

    /// <summary>Throws away unsaved edits by reading the file again.</summary>
    [RelayCommand]
    private void Reload()
    {
        Form = new SettingsFormViewModel(StoreFactory());
        StatusLine = Form.HasSaveError ? null : "Changes discarded. The fields show what is saved.";
    }
}
