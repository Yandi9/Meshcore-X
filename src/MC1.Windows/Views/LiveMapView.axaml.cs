using Avalonia.Controls;
using MC1.Core.Maps;
using MC1.Windows.ViewModels;
using MeshCore;

namespace MC1.Windows.Views;

/// <summary>A side panel beside the main part, or below it when the window is narrow.</summary>
internal static class SideLayout
{
    private const double Narrow = 620;

    /// <param name="width">The side's width (null: what it needs).</param>
    public static void Arrange(Grid body, Control side, double? width)
    {
        bool? narrow = null;
        void Apply(double available)
        {
            var now = available > 0 && available < Narrow;
            if (narrow == now) return;
            narrow = now;
            body.ColumnDefinitions = new ColumnDefinitions(now ? "*" : "*," + (width?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "Auto"));
            body.RowDefinitions = new RowDefinitions(!now ? "*" : width is null ? "Auto,Auto" : "3*,2*");
            Grid.SetColumn(side, now ? 0 : 1);
            Grid.SetRow(side, now ? 1 : 0);
            side.Margin = now ? new Avalonia.Thickness(0, width is null ? 6 : 12, 0, 0) : new Avalonia.Thickness(12, 0, 0, 0);
        }
        Apply(0);
        body.SizeChanged += (_, e) => Apply(e.NewSize.Width);
    }
}

public partial class LiveMapView : UserControl
{
    private LiveMapViewModel? _vm;

    public LiveMapView()
    {
        InitializeComponent();
        Overlay.Attach(Map);
        SideLayout.Arrange(Body, Side, 300);
        SizeChanged += (_, e) => ModeLabel.IsVisible = e.NewSize.Width >= 620;
        Overlay.Frame += t => _vm?.OnFrame(t);
        Overlay.Crossed += (crossings, onTheirWay, now) => _vm?.OnCrossed(crossings, onTheirWay, now, PanOf);
        TimeLine.ScrubStarted += () => _vm?.BeginScrub();
        TimeLine.Scrubbed += t => _vm?.Scrub(t);
        TimeLine.ScrubEnded += () => _vm?.EndScrub();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.Animated -= Wake;
            _vm.Highlighted -= Highlight;
        }
        _vm = DataContext as LiveMapViewModel;
        Overlay.Animations = _vm?.Animations;
        if (_vm is null) return;
        _vm.Animated += Wake;
        _vm.Highlighted += Highlight;
        _vm.ViewportSize = () => (Map.Bounds.Width, Map.Bounds.Height);
    }

    private void Wake()
    {
        Overlay.KeepRunning = _vm is { IsReplay: true, IsPlaying: true };
        Overlay.Wake();
    }

    private void Highlight(IReadOnlyList<LiveRoute> routes, PayloadType type) => Overlay.Highlight(routes, type);

    /// <summary>Left or right of the middle of the map.</summary>
    private double PanOf(GeoPoint p) => (Map.ToScreen(p.Lat, p.Lon).X - Map.Bounds.Width / 2) / Math.Max(1, Map.Bounds.Width / 2);
}
