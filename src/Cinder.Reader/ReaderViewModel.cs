using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.Reader;

public sealed partial class ReaderViewModel : ObservableObject, IDisposable
{
    private readonly string? _keyPath;
    private string? _locked;

    public ReaderViewModel(string? keyPath = null) => _keyPath = keyPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCase))]
    private ReaderCase? _case;

    /// <summary>The encrypted file waiting for its passphrase.</summary>
    [ObservableProperty]
    private bool _needsPassphrase;

    [ObservableProperty]
    private string _passphrase = "";

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _fileName;

    public bool HasCase => Case is not null;

    public async Task OpenAsync(string path)
    {
        Error = null;
        Passphrase = "";
        FileName = Path.GetFileName(path);
        Show(null);
        try
        {
            if (ReaderCase.IsEncrypted(path))
            {
                _locked = path;
                NeedsPassphrase = true;
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = ex.Message;
            return;
        }
        NeedsPassphrase = false;
        await LoadAsync(path, null);
    }

    [RelayCommand]
    private async Task UnlockAsync()
    {
        if (_locked is not null && Passphrase.Length > 0)
        {
            await LoadAsync(_locked, Passphrase);
        }
    }

    private async Task LoadAsync(string path, string? passphrase)
    {
        IsBusy = true;
        Error = null;
        try
        {
            Show(await Task.Run(() => ReaderCase.OpenAsync(path, passphrase, _keyPath)));
            NeedsPassphrase = false;
            Passphrase = "";
        }
        catch (AuthenticationTagMismatchException)
        {
            Error = "That passphrase does not open this file. If you are sure of it, the file has been altered or damaged.";
        }
        catch (Exception ex)
        {
            Error = $"This file could not be opened: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Show(ReaderCase? next)
    {
        Case?.Dispose();
        Case = next;
    }

    public void Dispose() => Show(null);
}
