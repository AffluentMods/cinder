using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

/// <summary>
/// Lets a tool that shows a limited number of rows at a time go on to the next ones. The tool
/// reads the evidence again and leaves out the rows of the pages before, so any page of a
/// journal of any size fits in memory.
/// </summary>
public sealed partial class RowPager(Func<Task> reload) : ObservableObject
{
    private int _requested;

    /// <summary>The page on screen, counted from 0.</summary>
    [ObservableProperty]
    private int _page;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    private bool _hasNext;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyCanExecuteChangedFor(nameof(PreviousCommand))]
    private bool _hasPrevious;

    /// <summary>True when the evidence holds more than the page on screen.</summary>
    public bool IsActive => HasNext || HasPrevious;

    [RelayCommand(CanExecute = nameof(HasNext))]
    private Task NextAsync() => GoAsync(Page + 1);

    [RelayCommand(CanExecute = nameof(HasPrevious))]
    private Task PreviousAsync() => GoAsync(Page - 1);

    private Task GoAsync(int page)
    {
        _requested = page;
        return reload();
    }

    /// <summary>
    /// Called when a run starts: the page it is to read. Asking uses the request up, so picking
    /// another file always starts at its first page.
    /// </summary>
    internal int Begin()
    {
        var page = _requested;
        _requested = 0;
        HasNext = HasPrevious = false;
        return page;
    }

    /// <summary>Called when a run has its rows.</summary>
    internal void Finish(int page, bool more)
    {
        Page = page;
        HasNext = more;
        HasPrevious = page > 0;
    }

    /// <summary>The banner sentence for a page, or null when the page is all there is.</summary>
    internal static string? Describe(int page, long first, long shown, bool more) =>
        page == 0 && !more ? null : string.Create(CultureInfo.InvariantCulture,
            $"Showing rows {first + 1:N0} to {first + shown:N0}. ") +
            (more ? "This evidence holds more: use Next rows to go on. " : "Earlier rows are on the pages before. ") +
            "Export and bookmarks cover only the rows shown.";
}
