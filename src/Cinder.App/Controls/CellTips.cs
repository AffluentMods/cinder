using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Cinder.App.Controls;

/// <summary>
/// Shows the whole value of a grid cell when it is too long for its column. Values used to be cut
/// off with no sign that there was more; they now end in an ellipsis and the rest is one hover away.
/// </summary>
public static class CellTips
{
    private static bool _registered;

    public static void Register()
    {
        if (_registered)
        {
            return;
        }
        _registered = true;
        InputElement.PointerEnteredEvent.AddClassHandler<DataGridCell>((cell, _) => Update(cell), RoutingStrategies.Direct);
    }

    internal static void Update(DataGridCell cell)
    {
        var text = cell.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault();
        if (text is null)
        {
            return;
        }
        var cut = text.TextLayout.TextLines.Any(l => l.HasCollapsed);
        // Rows are recycled, so a tip left over from another value has to go.
        ToolTip.SetTip(cell, cut ? text.Text : null);
    }
}
