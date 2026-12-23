using Avalonia.Controls;
using Avalonia.VisualTree;
using MC1.Windows.ViewModels;

namespace MC1.Windows.Views;

public partial class RxLogView : UserControl
{
    private RxLogViewModel? _vm;

    public RxLogView()
    {
        InitializeComponent();
        SideLayout.Arrange(Body, Side, 320);
        SideLayout.Arrange(Head, HeadButtons, null);
        Packets.SizeChanged += (_, e) =>
        {
            Packets.Classes.Set("slim", e.NewSize.Width < 400);
            ListHead.Classes.Set("slim", e.NewSize.Width < 400);
        };
        // The list tells whether it's at its start: only then do new packets move it.
        Packets.AddHandler(ScrollViewer.ScrollChangedEvent, (_, _) =>
        {
            if (Scroller is { } s) _vm?.SetAtTop(s.Offset.Y < 12);
        });
        DetachedFromVisualTree += (_, _) => _vm?.SetAtTop(true);
    }

    private ScrollViewer? Scroller => Packets.FindDescendantOfType<ScrollViewer>();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.ScrollToTopRequested -= ScrollToTop;
        _vm = DataContext as RxLogViewModel;
        if (_vm is not null) _vm.ScrollToTopRequested += ScrollToTop;
    }

    private void ScrollToTop() => Scroller?.ScrollToHome();
}
