using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cinder.App.Controls;
using Cinder.App.ViewModels.Tools;
using FluentAssertions;
using Xunit;

namespace Cinder.Ui.Tests;

public sealed class LayoutTests
{
    /// <summary>The smallest window the app allows, with the assistant dock open: the tightest a toolbar gets.</summary>
    [AvaloniaFact]
    public void Nothing_in_a_toolbar_runs_off_the_edge_at_the_smallest_window_size()
    {
        var (window, vm) = UiTestApp.Open(1080, 640);
        vm.ShowAiDockCommand.Execute(null);
        // The hex toolbar only shows with a file open.
        var file = Path.Combine(Path.GetTempPath(), "cinder-ui-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(file, new byte[4096]);
        vm.OpenFileInNewBuffer(file);
        var problems = new List<string>();
        var toolbars = 0;

        foreach (var tool in vm.Workspace.Sections.SelectMany(s => s.Tools))
        {
            vm.Workspace.SelectedTool = tool;
            Fill(tool);
            Dispatcher.UIThread.RunJobs();
            foreach (var bar in window.GetVisualDescendants().OfType<Border>()
                         .Where(b => b.Classes.Contains("toolbar") && b.IsEffectivelyVisible))
            {
                toolbars++;
                foreach (var button in bar.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
                {
                    var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), bar)!.Value.X;
                    if (right > bar.Bounds.Width + 0.5)
                    {
                        problems.Add($"{tool.Id}: '{AutomationProperties.GetName(button) ?? button.Content}' ends at {right:0} of {bar.Bounds.Width:0}");
                    }
                }
            }
        }

        window.Close();
        vm.CloseBufferCommand.Execute(vm.Hex);
        File.Delete(file);
        toolbars.Should().BeGreaterThan(20, "the test has to have looked at real toolbars");
        string.Join("\n", problems).Should().BeEmpty();
    }

    [AvaloniaFact]
    public void Every_button_and_field_has_a_name_a_screen_reader_can_say()
    {
        var (window, vm) = UiTestApp.Open(1440, 900);
        var nameless = new SortedSet<string>();
        var looked = 0;

        foreach (var tool in vm.Workspace.Sections.SelectMany(s => s.Tools))
        {
            vm.Workspace.SelectedTool = tool;
            Fill(tool);
            Dispatcher.UIThread.RunJobs();
            foreach (var control in window.GetVisualDescendants().OfType<Control>()
                         .Where(c => c is Button or TextBox or ComboBox && c.IsEffectivelyVisible && c.TemplatedParent is null))
            {
                looked++;
                if (string.IsNullOrWhiteSpace(ControlAutomationPeer.CreatePeerForElement(control).GetName()))
                {
                    nameless.Add($"{tool.Id}: {control.GetType().Name} '{control.Name}' [{string.Join(' ', control.Classes)}]");
                }
            }
        }

        window.Close();
        looked.Should().BeGreaterThan(200);
        string.Join("\n", nameless).Should().BeEmpty();
    }

    [AvaloniaFact]
    public void Grid_values_line_up_with_their_headers_and_sizes_are_grouped()
    {
        var grid = new DataGrid { IsReadOnly = true, Width = 600, Height = 200 };
        AutoColumns.SetFromFirstItem(grid, true);
        grid.ItemsSource = new object[] { new { Name = "pagefile.sys", Size = 4294967296L, RecordId = 4624 } };
        var window = new Window { Content = grid, Width = 600, Height = 200 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var header = window.GetVisualDescendants().OfType<DataGridColumnHeader>().First(h => h.Content as string == "Name");
        var headerText = header.GetVisualDescendants().OfType<TextBlock>().First();
        var cellTexts = window.GetVisualDescendants().OfType<DataGridCell>()
            .SelectMany(c => c.GetVisualDescendants().OfType<TextBlock>()).ToList();
        var name = cellTexts.Single(t => t.Text == "pagefile.sys");

        name.TranslatePoint(default, window)!.Value.X.Should()
            .BeApproximately(headerText.TranslatePoint(default, window)!.Value.X, 1.0);
        cellTexts.Select(t => t.Text).Should().Contain(4294967296L.ToString("N0")).And.Contain("4624", "an event ID is a name, not an amount");
        window.Close();
    }

    [AvaloniaFact]
    public void Hidden_columns_stay_hidden_for_the_next_grid_of_the_same_rows()
    {
        var rows = new object[] { new { HiddenColumnProbe = 1, Other = "x" } };
        DataGrid Make()
        {
            var g = new DataGrid();
            AutoColumns.SetFromFirstItem(g, true);
            g.ItemsSource = rows;
            return g;
        }

        var first = Make();
        AutoColumns.SetVisible(first, first.Columns[0], false);

        Make().Columns.Select(c => c.IsVisible).Should().Equal(false, true);

        AutoColumns.SetVisible(first, first.Columns[0], true);
        Make().Columns.Should().OnlyContain(c => c.IsVisible);
    }

    [AvaloniaTheory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public void Text_colours_reach_4_5_to_1_on_the_surfaces_they_sit_on(string theme)
    {
        var variant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        Color C(string key) => Application.Current!.TryGetResource(key, variant, out var v) && v is Color c
            ? c
            : throw new InvalidOperationException(key);
        var bad = new List<string>();
        void Check(string text, string surface)
        {
            var ratio = Contrast(C(text), C(surface));
            if (ratio < 4.5)
            {
                bad.Add($"{text} on {surface}: {ratio:0.00}");
            }
        }

        string[] surfaces = ["CinderSurface0Color", "CinderSurface1Color", "CinderSurface2Color", "CinderSurface3Color"];
        foreach (var surface in surfaces)
        {
            Check("CinderForegroundColor", surface);
            Check("CinderForegroundMutedColor", surface);
            Check("CinderForegroundDisabledColor", surface);
        }
        foreach (var status in new[] { "CinderOkColor", "CinderWarnColor", "CinderDangerColor", "CinderInfoColor", "CinderAccentColor" })
        {
            foreach (var surface in surfaces.Take(3))
            {
                Check(status, surface);
            }
        }
        Check("CinderOnAccentColor", "CinderAccentColor");
        Check("CinderWarnColor", "CinderWarnSoftColor");
        bad.Should().BeEmpty();
    }

    [AvaloniaTheory]
    [InlineData("Dark", 0xFF7A1B)]
    [InlineData("Light", 0xB34B00)]
    public void The_primary_button_is_the_brand_colour(string theme, int rgb)
    {
        Application.Current!.TryGetResource("AccentButtonBackground", theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light, out var brush);
        ((ISolidColorBrush)brush!).Color.Should().Be(Color.FromUInt32(0xFF000000u | (uint)rgb));
    }

    /// <summary>Puts a parser tool in its loaded state, which is when its toolbar is fullest.</summary>
    private static void Fill(ToolViewModel tool)
    {
        if (tool is SidecarToolViewModel parser && parser.Rows.Count == 0)
        {
            parser.EvidencePath = Path.Combine(Path.GetTempPath(), "a-long-evidence-file-name-from-the-field.E01");
            parser.Rows.Add(new { Name = "row", Size = 1L });
        }
    }

    private static double Contrast(Color a, Color b)
    {
        static double Channel(byte v)
        {
            var c = v / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        var (hi, lo) = (Math.Max(Luminance(a), Luminance(b)), Math.Min(Luminance(a), Luminance(b)));
        return (hi + 0.05) / (lo + 0.05);
    }
}
