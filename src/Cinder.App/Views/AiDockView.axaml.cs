using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Cinder.App.Views;

public partial class AiDockView : UserControl
{
    public AiDockView()
    {
        InitializeComponent();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);
}
