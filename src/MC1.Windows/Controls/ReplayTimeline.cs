using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using MC1.Core.Maps;

namespace MC1.Windows.Controls;

/// <summary>The replay's time line: packets per minute as bars, quiet times cut short. Drag to move in time.</summary>
public sealed class ReplayTimeline : Control
{
    public static readonly StyledProperty<LiveTimeline?> TimelineProperty = AvaloniaProperty.Register<ReplayTimeline, LiveTimeline?>(nameof(Timeline));
    /// <summary>The replayed time (Unix ms); null: live, at the end.</summary>
    public static readonly StyledProperty<long?> PlayheadProperty = AvaloniaProperty.Register<ReplayTimeline, long?>(nameof(Playhead));

    public LiveTimeline? Timeline { get => GetValue(TimelineProperty); set => SetValue(TimelineProperty, value); }
    public long? Playhead { get => GetValue(PlayheadProperty); set => SetValue(PlayheadProperty, value); }

    /// <summary>The user drags the playhead: started, moved to a time, let go.</summary>
    public event Action? ScrubStarted;
    public event Action<long>? Scrubbed;
    public event Action? ScrubEnded;

    static ReplayTimeline()
    {
        AffectsRender<ReplayTimeline>(TimelineProperty, PlayheadProperty);
        FocusableProperty.OverrideDefaultValue<ReplayTimeline>(true);
    }

    public ReplayTimeline() => Cursor = new Cursor(StandardCursorType.SizeWestEast);

    private const double Margins = 8;

    private double X(LiveTimeline t, double at) => Margins + at / Math.Max(1e-6, t.Length) * (Bounds.Width - 2 * Margins);

    public override void Render(DrawingContext ctx)
    {
        ctx.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        IBrush Get(string key, IBrush other) => this.TryFindResource(key, ActualThemeVariant, out var r) && r is IBrush b ? b : other;
        var (accent, soft) = (Get("App.Accent", Brushes.RoyalBlue), Get("App.TextTertiary", Brushes.Gray));
        var floor = Bounds.Height - 14;
        if (Timeline is not { IsEmpty: false } t) { ctx.DrawLine(new Pen(soft, 1), new Point(Margins, floor), new Point(Bounds.Width - Margins, floor)); return; }
        var most = Math.Max(1, t.Buckets.Max(b => b.Count));
        var now = Playhead is { } p ? t.PositionOf(p) : t.Length;
        foreach (var s in t.Spans) ctx.DrawLine(new Pen(soft, 1), new Point(X(t, s.At), floor + 0.5), new Point(X(t, s.At + s.Width), floor + 0.5));
        foreach (var g in t.Gaps) ctx.DrawLine(new Pen(soft, 1, new DashStyle([1, 3], 0)), new Point(X(t, g.At), floor + 0.5), new Point(X(t, g.At + g.Width), floor + 0.5));
        foreach (var b in t.Buckets)
        {
            var (x0, x1) = (X(t, b.At), X(t, b.At + b.Width));
            var h = Math.Max(3, (floor - 4) * Math.Sqrt(b.Count / (double)most));
            using (ctx.PushOpacity(b.At <= now ? 0.9 : 0.35)) ctx.DrawRectangle(accent, null, new Rect(x0, floor - h, Math.Max(1.5, x1 - x0 - 1), h), 1.5, 1.5);
        }
        // Times under it, where they have room.
        var right = double.NegativeInfinity;
        foreach (var s in t.Spans)
        {
            var text = new FormattedText(ViewModels.Formatters.Clock(DateTimeOffset.FromUnixTimeMilliseconds(s.Start)), System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 10, soft);
            var x = Math.Min(X(t, s.At), Bounds.Width - text.Width);
            if (x < right + 8) continue;
            ctx.DrawText(text, new Point(x, floor + 1));
            right = x + text.Width;
        }
        var head = X(t, now);
        ctx.DrawLine(new Pen(accent, 2), new Point(head, 2), new Point(head, floor + 3));
        ctx.DrawEllipse(accent, new Pen(Brushes.White, 1.5), new Point(head, 5), 5, 5);
    }

    private bool _dragging;

    private void Move(PointerEventArgs e)
    {
        if (Timeline is not { IsEmpty: false } t) return;
        var at = (e.GetPosition(this).X - Margins) / Math.Max(1, Bounds.Width - 2 * Margins) * t.Length;
        Scrubbed?.Invoke(t.TimeAt(Math.Clamp(at, 0, t.Length)));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || Timeline is not { IsEmpty: false }) return;
        _dragging = true;
        e.Pointer.Capture(this);
        ScrubStarted?.Invoke();
        Move(e);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging) Move(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        e.Pointer.Capture(null);
        End();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        End();
    }

    private void End()
    {
        if (!_dragging) return;
        _dragging = false;
        ScrubEnded?.Invoke();
    }
}
