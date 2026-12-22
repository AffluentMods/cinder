using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Cinder.App.Controls;

/// <summary>
/// The toolbar "Columns" menu: tick the columns to show. The choice lasts for the session, per kind
/// of row (see <see cref="AutoColumns"/>). It changes the view only; Export always writes every column.
/// </summary>
public class ColumnsButton : Button
{
    public static readonly StyledProperty<DataGrid?> TargetProperty =
        AvaloniaProperty.Register<ColumnsButton, DataGrid?>(nameof(Target));

    protected override Type StyleKeyOverride => typeof(Button);

    public ColumnsButton()
    {
        Classes.Add("tb");
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children =
            {
                new CinderIcon { Data = Icons.Grid, Width = 14, Height = 14 },
                new TextBlock { Text = "Columns", VerticalAlignment = VerticalAlignment.Center },
            },
        };
        ToolTip.SetTip(this, "Choose which columns to show. Export always writes all of them.");
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        menu.Opening += (_, _) => Fill(menu);
        Flyout = menu;
    }

    /// <summary>The grid whose columns this menu shows and hides.</summary>
    public DataGrid? Target
    {
        get => GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    private void Fill(MenuFlyout menu)
    {
        menu.Items.Clear();
        if (Target is not { } grid)
        {
            return;
        }
        foreach (var column in grid.Columns.OrderBy(c => c.DisplayIndex))
        {
            var item = new MenuItem
            {
                Header = column.Header,
                ToggleType = MenuItemToggleType.CheckBox,
                StaysOpenOnClick = true,
            };
            item.Click += (_, _) =>
            {
                AutoColumns.SetVisible(grid, column, !column.IsVisible);
                Refresh(menu, grid);
            };
            menu.Items.Add(item);
        }
        Refresh(menu, grid);
    }

    private static void Refresh(MenuFlyout menu, DataGrid grid)
    {
        var columns = grid.Columns.OrderBy(c => c.DisplayIndex).ToList();
        var visible = columns.Count(c => c.IsVisible);
        for (var i = 0; i < menu.Items.Count && i < columns.Count; i++)
        {
            if (menu.Items[i] is MenuItem item)
            {
                item.IsChecked = columns[i].IsVisible;
                // The last visible column stays: a grid with none looks like a grid with no rows.
                item.IsEnabled = !columns[i].IsVisible || visible > 1;
            }
        }
    }
}
