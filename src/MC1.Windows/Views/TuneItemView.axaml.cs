using Avalonia.Controls;
using MC1.Windows.ViewModels;

namespace MC1.Windows.Views;

public partial class TuneItemView : UserControl
{
    public TuneItemView()
    {
        InitializeComponent();
        Bars.Seek += at => (DataContext as TuneItemViewModel)?.Seek(at);
    }
}
