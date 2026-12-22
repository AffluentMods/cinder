using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using Cinder.App.ViewModels;

namespace Cinder.App.Views;

public partial class MainWindow : Window
{
    private const double DefaultRailWidth = 232;
    private const double DefaultInspectorWidth = 300;

    private double _railWidth = DefaultRailWidth;
    private double _inspectorWidth = DefaultInspectorWidth;
    private MainWindowViewModel? _vm;
    private bool _mcpStopped;
    private readonly Services.WindowLayoutStore _layoutStore = new();

    /// <summary>Set by the screenshot harness so a dev run never overwrites the examiner's layout.</summary>
    public bool PersistLayout { get; set; } = true;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        AddHandler(KeyDownEvent, OnPreviewKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        var title = this.FindControl<Border>("TitleBar")!;
        title.PointerPressed += OnTitlePointerPressed;
        title.DoubleTapped += (_, e) =>
        {
            if (IsEmptyTitleArea(e.Source))
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            }
        };

        Opened += (_, _) => RestoreLayout();
        Closing += async (_, e) =>
        {
            if (_mcpStopped || _vm is null)
            {
                return;
            }
            SaveLayout();
            _mcpStopped = true;
            if (!_vm.McpHost.IsRunning)
            {
                return;
            }
            // The process ends as soon as the window has closed, which used to leave the session
            // file with its access token behind. Hold the window until the server has stopped.
            e.Cancel = true;
            Hide();
            try
            {
                await _vm.McpHost.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "The MCP server did not stop cleanly");
            }
            Close();
        };

        // Leave room for the OS caption buttons drawn over the extended title area.
        var grid = this.FindControl<Grid>("TitleGrid")!;
        if (OperatingSystem.IsWindows())
        {
            grid.Margin = new Thickness(14, 0, 140, 0);
        }
        else if (OperatingSystem.IsMacOS())
        {
            grid.Margin = new Thickness(80, 0, 8, 0);
        }
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.FocusFindRequested -= OnFocusFindRequested;
            _vm.Workspace.PropertyChanged -= OnWorkspacePropertyChanged;
        }
        _vm = DataContext as MainWindowViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.FocusFindRequested += OnFocusFindRequested;
            _vm.Workspace.PropertyChanged += OnWorkspacePropertyChanged;
            ApplyPaneLayout();
        }
    }

    private void OnWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModels.Tools.WorkspaceViewModel.SelectedTool))
        {
            RevealSelectedToolInRail();
        }
    }

    /// <summary>
    /// Scrolls the rail to the selected tool. A tool opened from the command palette, the
    /// rail filter or another tool is often in a group below the fold; without this the rail
    /// showed nothing highlighted and gave no clue which tool was on screen.
    /// </summary>
    private void RevealSelectedToolInRail()
    {
        // Background priority: the group expands (and its buttons are created) in response
        // to the same selection change, so wait for that layout pass.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_vm?.Workspace.SelectedTool is not { } tool || this.FindControl<Control>("Rail") is not { } rail)
            {
                return;
            }
            var button = rail.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => ReferenceEquals(b.CommandParameter, tool) && b.IsEffectivelyVisible);
            button?.BringIntoView();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>
    /// Hex Viewer shortcuts, live only while the Hex Viewer is the tool on screen, plus Ctrl+F,
    /// which goes to whatever "find" means in the current tool. Runs in the bubble phase, so a
    /// focused text box or grid that handles the key (Ctrl+C to copy its own text) wins.
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || _vm is null || _vm.Palette.IsOpen || _vm.IsHelpOpen)
        {
            return;
        }
        var ctrl = e.KeyModifiers == KeyModifiers.Control;
        var hex = _vm.Workspace.IsHexSelected;

        if (ctrl && e.Key == Key.F)
        {
            if (hex)
            {
                _vm.FocusFindCommand.Execute(null);
            }
            else
            {
                FocusToolSearchBox();
            }
            e.Handled = true;
            return;
        }
        if (!hex)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.F3 when e.KeyModifiers == KeyModifiers.None:
                _vm.Hex.FindNextCommand.Execute(null);
                break;
            case Key.F3 when e.KeyModifiers == KeyModifiers.Shift:
                _vm.Hex.FindPreviousCommand.Execute(null);
                break;
            case Key.G when ctrl:
                _vm.OpenGotoCommand.Execute(null);
                break;
            case Key.D when ctrl:
                _vm.Hex.AddBookmarkCommand.Execute(null);
                break;
            case Key.C when ctrl:
                _vm.Hex.CopySelectionAsHexCommand.Execute(null);
                break;
            case Key.W when ctrl:
                _vm.CloseBufferCommand.Execute(_vm.Hex);
                break;
            case Key.Left when e.KeyModifiers == KeyModifiers.Alt:
                _vm.Hex.NavigateBackCommand.Execute(null);
                break;
            case Key.Right when e.KeyModifiers == KeyModifiers.Alt:
                _vm.Hex.NavigateForwardCommand.Execute(null);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    /// <summary>Ctrl+F outside the Hex Viewer: put the caret in the current tool's filter or search box.</summary>
    private void FocusToolSearchBox()
    {
        if (this.FindControl<Control>("ToolArea") is not { } area)
        {
            return;
        }
        var box = area.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(t => t.IsEffectivelyVisible && t.IsEffectivelyEnabled && !t.IsReadOnly && !t.AcceptsReturn);
        if (box is not null)
        {
            box.Focus();
            box.SelectAll();
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.IsRailOpen) or nameof(MainWindowViewModel.ShowInspector))
        {
            ApplyPaneLayout();
        }
    }

    /// <summary>
    /// Collapses or restores the rail and inspector columns, remembering whatever width the
    /// user last dragged them to. Done here rather than by binding because a GridSplitter drag
    /// replaces a bound column width with a local value.
    /// </summary>
    private void ApplyPaneLayout()
    {
        if (_vm is null || this.FindControl<Grid>("BodyGrid") is not { } body)
        {
            return;
        }
        var cols = body.ColumnDefinitions;

        if (cols[0].Width.Value > 0)
        {
            _railWidth = cols[0].Width.Value;
        }
        if (cols[4].Width.Value > 0)
        {
            _inspectorWidth = cols[4].Width.Value;
        }

        cols[0].Width = _vm.IsRailOpen ? new GridLength(_railWidth) : new GridLength(0);
        cols[1].Width = _vm.IsRailOpen ? new GridLength(4) : new GridLength(0);
        cols[3].Width = _vm.ShowInspector ? new GridLength(4) : new GridLength(0);
        cols[4].Width = _vm.ShowInspector ? new GridLength(_inspectorWidth) : new GridLength(0);

        this.FindControl<Control>("Rail")!.IsVisible = _vm.IsRailOpen;
        this.FindControl<Control>("RailSplitter")!.IsVisible = _vm.IsRailOpen;
        this.FindControl<Control>("Inspector")!.IsVisible = _vm.ShowInspector;
        this.FindControl<Control>("InspectorSplitter")!.IsVisible = _vm.ShowInspector;
    }

    private void RestoreLayout()
    {
        if (!PersistLayout || _layoutStore.Load() is not { } l || _vm is null)
        {
            return;
        }
        _railWidth = Math.Clamp(l.RailWidth, 160, 480);
        _inspectorWidth = Math.Clamp(l.InspectorWidth, 240, 560);

        // Only restore a position that is still on a connected screen.
        var onScreen = Screens.All.Any(sc => sc.WorkingArea.Contains(new PixelPoint((int)l.X + 40, (int)l.Y + 20)));
        if (onScreen)
        {
            Position = new PixelPoint((int)l.X, (int)l.Y);
        }
        Width = l.Width;
        Height = l.Height;
        if (l.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
        if (this.FindControl<Grid>("BodyGrid") is { } body)
        {
            body.ColumnDefinitions[0].Width = new GridLength(_railWidth);
            body.ColumnDefinitions[4].Width = new GridLength(_inspectorWidth);
        }
        _vm.IsRailOpen = l.RailOpen;
        _vm.IsInspectorOpen = l.InspectorOpen;
        _vm.Workspace.RestoreExpandedSections(l.ExpandedSections);
        _vm.Workspace.RestorePins(l.PinnedTools);
        ApplyPaneLayout();
    }

    private void SaveLayout()
    {
        if (!PersistLayout || _vm is null)
        {
            return;
        }
        if (this.FindControl<Grid>("BodyGrid") is { } body)
        {
            if (body.ColumnDefinitions[0].Width.Value > 0) _railWidth = body.ColumnDefinitions[0].Width.Value;
            if (body.ColumnDefinitions[4].Width.Value > 0) _inspectorWidth = body.ColumnDefinitions[4].Width.Value;
        }
        var maximized = WindowState == WindowState.Maximized;
        _layoutStore.Save(new Services.WindowLayout(
            Position.X, Position.Y,
            maximized ? Math.Max(Width, 1080) : Width,
            maximized ? Math.Max(Height, 640) : Height,
            maximized, _railWidth, _inspectorWidth, _vm.IsRailOpen, _vm.IsInspectorOpen,
            _vm.Workspace.ExpandedSections.ToArray(),
            _vm.Workspace.PinnedTools.Select(t => t.Kind).ToArray()));
    }

    private void OnTogglePinClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ViewModels.Tools.ToolViewModel tool)
        {
            _vm?.Workspace.TogglePinCommand.Execute(tool);
        }
    }

    private void OnTitlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1 && IsEmptyTitleArea(e.Source))
        {
            BeginMoveDrag(e);
        }
    }

    /// <summary>True when the pointer is on the bar itself or plain text, not on a button.</summary>
    private static bool IsEmptyTitleArea(object? source) =>
        source is Visual v && v.FindAncestorOfType<Button>(includeSelf: true) is null;

    /// <summary>
    /// "/" focuses the rail filter (unless you're typing somewhere), Esc clears it. Tunnelling so
    /// the rail gets it before any tool view does.
    /// </summary>
    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        var box = this.FindControl<TextBox>("RailFilterBox");
        var focused = FocusManager?.GetFocusedElement();
        if (e.Key == Key.Oem2 && e.KeyModifiers == KeyModifiers.None && focused is not TextBox && box is not null)
        {
            if (_vm is not null && !_vm.IsRailOpen)
            {
                _vm.IsRailOpen = true;
            }
            box.Focus();
            box.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && ReferenceEquals(focused, box) && _vm is not null)
        {
            _vm.Workspace.RailFilter = null;
            Focus();
            e.Handled = true;
        }
    }

    private void OnFocusFindRequested(object? sender, EventArgs e)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var find = this.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "FindBox" && t.IsEffectivelyVisible);
            find?.Focus();
            find?.SelectAll();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }
}
