using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;

namespace Cinder.App.Controls;

/// <summary>
/// Gives every control a name a screen reader can say. Avalonia names a button after its content
/// only when the content is plain text, so an icon button, or one holding an icon beside a label,
/// was announced as "button" and nothing else. The name comes from what is already on screen: the
/// label inside the button, else its tooltip; for a field, the label above it, else its hint.
/// A name set in the view is left alone.
/// </summary>
public static class AccessibleNames
{
    private static bool _registered;

    public static void Register()
    {
        if (_registered)
        {
            return;
        }
        _registered = true;
        Control.LoadedEvent.AddClassHandler<Button>((b, _) => NameButton(b), RoutingStrategies.Direct);
        Control.LoadedEvent.AddClassHandler<TextBox>((t, _) => NameField(t, t.Watermark), RoutingStrategies.Direct);
        Control.LoadedEvent.AddClassHandler<ComboBox>((c, _) => NameField(c, c.PlaceholderText), RoutingStrategies.Direct);
        Control.LoadedEvent.AddClassHandler<NumericUpDown>((n, _) => NameField(n, n.Watermark), RoutingStrategies.Direct);
    }

    private static void NameButton(Button button)
    {
        if (!string.IsNullOrEmpty(AutomationProperties.GetName(button)) || button.Content is string)
        {
            return;
        }
        // Bound, not copied: some labels change ("Open case" becomes the name of the case).
        if (button.Content is ILogical content && FirstText(content) is { } label)
        {
            button.Bind(AutomationProperties.NameProperty, label.GetObservable(TextBlock.TextProperty));
        }
        else if (ToolTip.GetTip(button) is string tip)
        {
            AutomationProperties.SetName(button, tip);
        }
    }

    private static TextBlock? FirstText(ILogical content) =>
        content as TextBlock
        ?? content.GetLogicalDescendants().OfType<TextBlock>().FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Text));

    private static void NameField(Control field, string? hint)
    {
        if (!string.IsNullOrEmpty(AutomationProperties.GetName(field)) || AutomationProperties.GetLabeledBy(field) is not null)
        {
            return;
        }
        // The label sits just before the field in the same panel (possibly with a wrapper around the field).
        ILogical child = field;
        for (var depth = 0; depth < 2 && child.LogicalParent is { } parent; depth++, child = parent)
        {
            if (parent is Panel panel && child is Control c && panel.Children.IndexOf(c) is > 0 and var i
                && panel.Children[i - 1] is TextBlock { Text.Length: > 0 } label)
            {
                field.Bind(AutomationProperties.NameProperty, label.GetObservable(TextBlock.TextProperty));
                return;
            }
        }
        var name = !string.IsNullOrWhiteSpace(hint) ? hint : ToolTip.GetTip(field) as string;
        if (!string.IsNullOrWhiteSpace(name))
        {
            AutomationProperties.SetName(field, name);
        }
    }
}
