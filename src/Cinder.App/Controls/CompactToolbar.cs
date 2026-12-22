using Avalonia;
using Avalonia.Controls;

namespace Cinder.App.Controls;

/// <summary>
/// <c>c:CompactToolbar.Below="720"</c> on a toolbar: while the toolbar is narrower than that it
/// carries the class <c>compact</c>, and the styles drop the words from every button that also
/// has an icon. At the smallest window size Bookmark and Export used to run off the right edge,
/// where they could not be seen or clicked; now everything stays on screen and the tooltip and
/// accessible name still say what each button does.
/// </summary>
public static class CompactToolbar
{
    public static readonly AttachedProperty<double> BelowProperty =
        AvaloniaProperty.RegisterAttached<Border, double>("Below", typeof(CompactToolbar));

    public static double GetBelow(Border toolbar) => toolbar.GetValue(BelowProperty);
    public static void SetBelow(Border toolbar, double value) => toolbar.SetValue(BelowProperty, value);

    static CompactToolbar()
    {
        Visual.BoundsProperty.Changed.AddClassHandler<Border>((b, _) => Update(b));
        BelowProperty.Changed.AddClassHandler<Border>((b, _) => Update(b));
    }

    private static void Update(Border toolbar)
    {
        var below = GetBelow(toolbar);
        if (below > 0 && toolbar.Bounds.Width > 0)
        {
            toolbar.Classes.Set("compact", toolbar.Bounds.Width < below);
        }
    }
}
