using Avalonia.Controls;

namespace MC1.Windows.Views;

public partial class ContactsView : UserControl
{
    public ContactsView()
    {
        InitializeComponent();
        // Narrower list when the window is small (e.g. snapped to half the screen).
        Split.SizeChanged += (_, e) => Split.ColumnDefinitions[0].Width = new GridLength(e.NewSize.Width < 820 ? 290 : 360);
    }

    private void WatchlistHeader_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is ViewModels.ContactsViewModel vm) vm.IsWatchlistOpen = !vm.IsWatchlistOpen;
    }
}
