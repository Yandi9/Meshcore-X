using Avalonia.Controls;
using MC1.Windows.ViewModels;

namespace MC1.Windows.Views;

public partial class PixelPaintView : UserControl
{
    public PixelPaintView()
    {
        InitializeComponent();
        Canvas.Drawn += () => (DataContext as PixelPaintViewModel)?.Refresh();
    }
}
