using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using MC1.Core.Maps;
using MC1.Windows.Services;
using MeshCore;

namespace MC1.Windows.Controls;

/// <summary>Draws packets on their way over a <see cref="MapControl"/>: streaks, pulses at each hop, and fading lines behind them.</summary>
public sealed class LiveMapOverlay : Control
{
    private static readonly long Origin = Stopwatch.GetTimestamp();
    /// <summary>Seconds, the clock of all animations.</summary>
    public static double Now => Stopwatch.GetElapsedTime(Origin).TotalSeconds;

    private readonly DispatcherTimer _slow;
    private MapControl? _map;
    private bool _frameAsked;
    private double _soundsThrough = Now;

    public LiveMapOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        // Lines fade slowly: a few frames a second are plenty while nothing moves.
        _slow = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        _slow.Tick += (_, _) => { if (Animations is { IsBusy: false, HasTrails: true }) InvalidateVisual(); };
    }

    public LiveMapAnimations? Animations { get; set; }
    /// <summary>A packet picked from the list: its ways, drawn whole and steady.</summary>
    public IReadOnlyList<LiveRoute> Highlighted { get; private set; } = [];
    public PayloadType HighlightedType { get; private set; }

    /// <summary>Raised before each frame, so a replay can feed what comes next.</summary>
    public event Action<double>? Frame;
    /// <summary>Hops and arrivals reached since the last frame, with the number of packets on their way.</summary>
    public event Action<IReadOnlyList<LiveMapAnimations.Crossing>, int, double>? Crossed;
    /// <summary>Something runs that needs a frame although nothing moves (a replay between packets).</summary>
    public bool KeepRunning { get; set; }

    public void Attach(MapControl map)
    {
        _map = map;
        map.ViewChanged += InvalidateVisual;
    }

    public void Highlight(IReadOnlyList<LiveRoute> routes, PayloadType type)
    {
        (Highlighted, HighlightedType) = (routes, type);
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _slow.Start();
        _soundsThrough = Now;
        Wake();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _slow.Stop();
        _frameAsked = false;
    }

    /// <summary>Something was scheduled: draw until it's over.</summary>
    public void Wake()
    {
        if (_frameAsked || TopLevel.GetTopLevel(this) is not { } top || (Animations is not { IsBusy: true } && !KeepRunning)) { InvalidateVisual(); return; }
        _frameAsked = true;
        top.RequestAnimationFrame(_ =>
        {
            _frameAsked = false;
            if (TopLevel.GetTopLevel(this) is null) return;
            Step(Now);
            Wake();
        });
    }

    /// <summary>One frame at a given time (also used to draw stills).</summary>
    public void Step(double now)
    {
        Frame?.Invoke(now);
        if (Animations is { } a)
        {
            var crossings = a.CrossingsBetween(_soundsThrough, now).ToList();
            if (crossings.Count > 0) Crossed?.Invoke(crossings, a.Active.Count(x => x.Start <= now && now < x.Start + x.Travel), now);
            _soundsThrough = Math.Max(_soundsThrough, now);
            a.Prune(now);
        }
        InvalidateVisual();
    }

    /// <summary>Draws as of this time instead of now (stills).</summary>
    public double? FrozenNow { get; set; }

    // MARK: Drawing

    public override void Render(DrawingContext ctx)
    {
        if (_map is not { } map || Animations is not { } animations) return;
        var now = FrozenNow ?? Now;
        var dark = PacketLook.IsDark || map.LayerId is "Dark" or "Satellite";
        Point P(GeoPoint g)
        {
            var p = map.ToScreen(g.Lat, g.Lon);
            // The copy of the world nearest to the view.
            var world = MapMath.TileSize * Math.Pow(2, map.Zoom);
            return new Point(p.X + Math.Round((Bounds.Width / 2 - p.X) / world) * world, p.Y);
        }

        if (Highlighted.Count > 0)
        {
            var color = PacketLook.Color(HighlightedType, dark);
            foreach (var route in Highlighted) DrawRoute(ctx, route, color, 1, 3, P);
            foreach (var route in Highlighted) DrawStops(ctx, route, color, P);
        }
        else
        {
            foreach (var t in animations.Trails(now).Reverse()) DrawRoute(ctx, t.Route, PacketLook.Color(t.Type, dark), 0.12 + 0.55 * t.Opacity(now), 2, P);
        }
        foreach (var a in animations.Active)
        {
            if (now < a.Start) continue;
            var color = PacketLook.Color(a.Type, dark);
            if (a.Travel > 0 && now < a.Start + a.Travel) DrawStreak(ctx, a, color, now, P);
            foreach (var c in a.Crossings)
                if (now >= c.Time && now - c.Time < LiveMapAnimations.PulseSeconds) DrawPulse(ctx, P(c.At), color, now - c.Time, c);
        }
    }

    private static void DrawRoute(DrawingContext ctx, LiveRoute route, Color color, double opacity, double width, Func<GeoPoint, Point> at)
    {
        foreach (var s in route.Segments)
        {
            var faint = s.Leg == RouteLeg.Ahead ? 0.5 : 1;
            var dashed = s.IsUncertain || s.Leg == RouteLeg.Ahead;
            var (a, b) = (at(s.From), at(s.To));
            ctx.DrawLine(new Pen(new SolidColorBrush(Colors.White, 0.5 * opacity * faint), width + 2, null, PenLineCap.Round), a, b);
            ctx.DrawLine(new Pen(new SolidColorBrush(color, opacity * faint), width, dashed ? new DashStyle([2.5, 2.5], 0) : null, PenLineCap.Round), a, b);
        }
    }

    /// <summary>The stops of the picked packet: full for a certain place, an empty dashed ring for a guess.</summary>
    private static void DrawStops(DrawingContext ctx, LiveRoute route, Color color, Func<GeoPoint, Point> at)
    {
        var brush = new SolidColorBrush(color);
        if (route.Origin is { } origin) ctx.DrawEllipse(Brushes.White, new Pen(brush, 3), at(origin), 6, 6);
        foreach (var h in route.Hops)
        {
            if (h.Node?.Place is not { } place) continue;
            if (h.Confidence == HopConfidence.Exact && !h.IsAhead) ctx.DrawEllipse(brush, new Pen(Brushes.White, 1.5), at(place), 6, 6);
            else ctx.DrawEllipse(new SolidColorBrush(color, 0.45), new Pen(brush, 1.5, new DashStyle([2, 1.5], 0)), at(place), 6, 6);
        }
    }

    private static void DrawStreak(DrawingContext ctx, LiveMapAnimations.Animation a, Color color, double now, Func<GeoPoint, Point> at)
    {
        var time = (now - a.Start) / a.Travel;
        var total = a.Waypoints[^1].Meters;
        var head = StreakEasing.ProgressAt(time) * total;
        var tail = StreakEasing.ProgressAt(Math.Max(0, time - 0.14)) * total;
        if (total <= 0) return;
        var points = new List<Point> { Along(tail) };
        points.AddRange(a.Waypoints.Where(w => w.Meters > tail && w.Meters < head).Select(w => at(w.At)));
        points.Add(Along(head));
        var line = new StreamGeometry();
        using (var c = line.Open())
        {
            c.BeginFigure(points[0], false);
            foreach (var p in points.Skip(1)) c.LineTo(p);
            c.EndFigure(false);
        }
        void Stroke(double width, double opacity) => ctx.DrawGeometry(null, new Pen(new SolidColorBrush(color, opacity), width, null, PenLineCap.Round, PenLineJoin.Round), line);
        Stroke(12, 0.18);
        Stroke(7, 0.32);
        Stroke(3.5, 1);
        ctx.DrawEllipse(Brushes.White, null, points[^1], 2.2, 2.2);

        Point Along(double meters)
        {
            for (var i = 1; i < a.Waypoints.Count; i++)
            {
                var (from, to) = (a.Waypoints[i - 1], a.Waypoints[i]);
                if (meters > to.Meters && i < a.Waypoints.Count - 1) continue;
                var k = to.Meters > from.Meters ? Math.Clamp((meters - from.Meters) / (to.Meters - from.Meters), 0, 1) : 1;
                var (p, q) = (at(from.At), at(to.At));
                return new Point(p.X + (q.X - p.X) * k, p.Y + (q.Y - p.Y) * k);
            }
            return at(a.Waypoints[^1].At);
        }
    }

    private static void DrawPulse(DrawingContext ctx, Point p, Color color, double age, LiveMapAnimations.Crossing c)
    {
        const double pin = 6;
        double EaseOut(double t) => 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 3);
        void Ring(double from, double to, double seconds, double delay, double opacity)
        {
            var t = (age - delay) / seconds;
            if (t is < 0 or >= 1) return;
            var r = pin * (from + (to - from) * EaseOut(t));
            ctx.DrawEllipse(null, new Pen(new SolidColorBrush(color, opacity * (1 - t)), 2, c.IsUncertain ? new DashStyle([2, 2], 0) : null), p, r, r);
        }
        var halo = Math.Clamp(age / 0.8, 0, 1);
        if (halo < 1) { var r = pin * (0.6 + 1.8 * EaseOut(halo)); ctx.DrawEllipse(new SolidColorBrush(color, 0.35 * (1 - halo)), null, p, r, r); }
        Ring(0.7, 3.6, 1.1, 0, 0.9);
        // This radio's arrival rings twice.
        if (c.Hop is null) Ring(0.7, 3.6, 1.1, 0.14, 0.45);
        var fade = 1 - Math.Clamp((age - 0.5) / (LiveMapAnimations.PulseSeconds - 0.5), 0, 1);
        var grow = age < 0.12 ? 1 + 0.45 * age / 0.12 : 1.45 - 0.45 * EaseOut((age - 0.12) / 0.5);
        ctx.DrawEllipse(new SolidColorBrush(color, (c.IsUncertain ? 0.5 : 1) * fade), new Pen(new SolidColorBrush(Colors.White, fade), 1.5), p, pin * grow, pin * grow);
    }
}
