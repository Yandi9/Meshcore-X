using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MC1.Core.Mcoimg;

namespace MC1.Windows.Controls;

/// <summary>Draws a one-packet picture (MCOimg): pixels stay square, shapes and text stay sharp at any size.</summary>
public sealed class PictureView : Control
{
    /// <summary>A picture's longest side in a chat bubble.</summary>
    public const double BubbleSide = 220;

    public static readonly StyledProperty<McoImageContent?> PictureProperty = AvaloniaProperty.Register<PictureView, McoImageContent?>(nameof(Picture));
    public static readonly StyledProperty<double> LongestSideProperty = AvaloniaProperty.Register<PictureView, double>(nameof(LongestSide), BubbleSide);

    public McoImageContent? Picture { get => GetValue(PictureProperty); set => SetValue(PictureProperty, value); }
    public double LongestSide { get => GetValue(LongestSideProperty); set => SetValue(LongestSideProperty, value); }

    static PictureView()
    {
        AffectsRender<PictureView>(PictureProperty);
        AffectsMeasure<PictureView>(PictureProperty, LongestSideProperty);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Picture is not { IsPicture: true } p) return default;
        var (w, h) = p.Size;
        var scale = Math.Min(LongestSide / Math.Max(w, h), Math.Min(availableSize.Width / w, availableSize.Height / h));
        return new Size(w * scale, h * scale);
    }

    public override void Render(DrawingContext ctx)
    {
        if (Picture is { IsPicture: true } p) PictureRenderer.Draw(ctx, p, new Rect(Bounds.Size));
    }
}

public static class PictureRenderer
{
    private const double Center = 0.5;

    public static void Draw(DrawingContext ctx, McoImageContent content, Rect area)
    {
        var (w, h) = content.Size;
        if (w <= 0 || h <= 0) return;
        var scale = Math.Min(area.Width / w, area.Height / h);
        var origin = new Vector(area.X + (area.Width - w * scale) / 2, area.Y + (area.Height - h * scale) / 2);
        using var move = ctx.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(origin));
        using var clip = ctx.PushClip(new Rect(0, 0, w, h));
        switch (content)
        {
            case McoImageContent.Raster r: DrawPixels(ctx, r.Image, 0, 0); break;
            case McoImageContent.Document d:
                if (d.Value.BackgroundColor is { } back) ctx.FillRectangle(Brush(back, d.Value.Profile), new Rect(0, 0, w, h));
                foreach (var f in d.Value.Figures) DrawFigure(ctx, f, d.Value.Profile, w, h);
                break;
        }
    }

    public static Color Color(int reference, int profile) => Avalonia.Media.Color.FromUInt32(0xFF000000 | McoPalette.Color(reference, profile));

    private static IBrush Brush(int reference, int profile) => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color(reference, profile));

    private static void DrawPixels(DrawingContext ctx, McoRaster image, int x, int y)
    {
        var bitmap = Bitmaps.GetValue(image, Create).Value;
        using (ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
            ctx.DrawImage(bitmap, new Rect(x, y, image.Width, image.Height));
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<McoRaster, KeptBitmap> Bitmaps = new();
    private sealed class KeptBitmap { public required WriteableBitmap Value { get; init; } }

    private static KeptBitmap Create(McoRaster image)
    {
        var bitmap = new WriteableBitmap(new PixelSize(image.Width, image.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var frame = bitmap.Lock();
        var row = new int[image.Width];
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                var reference = image.Pixels[y * image.Width + x];
                row[x] = reference == image.TransparentColor ? 0 : unchecked((int)(0xFF000000 | McoPalette.Color(reference, image.Profile)));
            }
            System.Runtime.InteropServices.Marshal.Copy(row, 0, frame.Address + y * frame.RowBytes, row.Length);
        }
        return new KeptBitmap { Value = bitmap };
    }

    private static Point P(McoPoint p) => new(p.X + Center, p.Y + Center);

    private static void DrawFigure(DrawingContext ctx, McoFigure figure, int profile, int canvasWidth, int canvasHeight)
    {
        switch (figure)
        {
            case McoFigure.Dot { Look.StrokeColor: { } color } d:
                ctx.DrawEllipse(Brush(color, profile), null, P(d.Point), d.Look.StrokeWidth / 2.0, d.Look.StrokeWidth / 2.0);
                break;
            case McoFigure.Line l:
                // Lines have no inside, whatever the current fill.
                Paint(ctx, Path([P(l.Start), P(l.End)], false), l.Look with { FillColor = null }, profile);
                break;
            case McoFigure.Rectangle r:
                var (a, b, c) = (P(r.First), P(r.Second), P(r.Third));
                Paint(ctx, Path([a, c, b, new Point(a.X + b.X - c.X, a.Y + b.Y - c.Y)], true), r.Look, profile);
                break;
            case McoFigure.Ellipse e: DrawEllipse(ctx, e, profile); break;
            case McoFigure.Path { Points.Count: > 0 } p: Paint(ctx, Path(p.Points.Select(P).ToList(), p.Closed), p.Look, profile); break;
            case McoFigure.Wave w: DrawWave(ctx, w, profile); break;
            case McoFigure.Text t: DrawText(ctx, t, profile, canvasWidth, canvasHeight); break;
            case McoFigure.Group g:
                foreach (var child in g.Figures) DrawFigure(ctx, child, profile, canvasWidth, canvasHeight);
                break;
            case McoFigure.Pixels p: DrawPixels(ctx, p.Image, p.Origin.X, p.Origin.Y); break;
        }
    }

    private static StreamGeometry Path(IReadOnlyList<Point> points, bool closed)
    {
        var g = new StreamGeometry();
        using var c = g.Open();
        c.SetFillRule(FillRule.NonZero);
        c.BeginFigure(points[0], true);
        foreach (var p in points.Skip(1)) c.LineTo(p);
        c.EndFigure(closed);
        return g;
    }

    private static Pen? PenFor(McoStyle look, int profile) => look.StrokeColor is { } color
        ? new Pen(Brush(color, profile), look.StrokeWidth, null, PenLineCap.Square, PenLineJoin.Miter, 4) : null;

    private static void Paint(DrawingContext ctx, Geometry shape, McoStyle look, int profile) =>
        ctx.DrawGeometry(look.FillColor is { } fill ? Brush(fill, profile) : null, PenFor(look, profile), shape);

    /// <summary>First and second are the ends of one axis; the third point gives the width across it.</summary>
    private static void DrawEllipse(DrawingContext ctx, McoFigure.Ellipse e, int profile)
    {
        var (a, b, c) = (P(e.First), P(e.Second), P(e.Third));
        var (dx, dy) = (b.X - a.X, b.Y - a.Y);
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length <= 0) return;
        var center = new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        var minor = Math.Abs((c.X - center.X) * -dy / length + (c.Y - center.Y) * dx / length);
        if (minor < Center) { Paint(ctx, Path([a, b], false), e.Look, profile); return; }
        var shape = new EllipseGeometry(new Rect(-length / 2, -minor, length, minor * 2));
        using (ctx.PushTransform(Matrix.CreateRotation(Math.Atan2(dy, dx)) * Matrix.CreateTranslation(center.X, center.Y))) Paint(ctx, shape, e.Look, profile);
    }

    private static void DrawWave(DrawingContext ctx, McoFigure.Wave w, int profile)
    {
        var (a, b) = (P(w.Start), P(w.End));
        var (dx, dy) = (b.X - a.X, b.Y - a.Y);
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length <= 0) return;
        var bend = new Point((a.X + b.X) / 2 - dy / length * w.Depth * 2, (a.Y + b.Y) / 2 + dx / length * w.Depth * 2);
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(a, true);
            c.QuadraticBezierTo(bend, b);
            c.EndFigure(w.Closed);
        }
        Paint(ctx, g, w.Look, profile);
    }

    private static void DrawText(DrawingContext ctx, McoFigure.Text t, int profile, int canvasWidth, int canvasHeight)
    {
        var at = P(t.Origin);
        if ((t.Look.FillColor is null && t.Look.StrokeColor is null) || at.Y >= canvasHeight) return;
        double width = t.Width ?? Math.Max(1, Math.Min(canvasWidth, canvasWidth - t.Origin.X));
        var lineHeight = t.FontSize * 1.2;
        FormattedText Shape(string s) => new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, t.FontSize,
            t.Look.StrokeColor is { } ink ? Brush(ink, profile) : Brushes.Transparent);
        var lines = new List<FormattedText?>();
        foreach (var paragraph in t.Value.Split('\n'))
        {
            var rest = paragraph;
            do
            {
                if (at.Y + lines.Count * lineHeight >= canvasHeight) break;
                if (rest.Length == 0) { lines.Add(null); break; }
                // As many characters as fit, at least one.
                var info = StringInfo.ParseCombiningCharacters(rest);
                var (low, high) = (1, info.Length);
                while (low < high)
                {
                    var middle = (low + high + 1) / 2;
                    if (Shape(rest[..(middle < info.Length ? info[middle] : rest.Length)]).WidthIncludingTrailingWhitespace <= width) low = middle; else high = middle - 1;
                }
                var end = low < info.Length ? info[low] : rest.Length;
                lines.Add(Shape(rest[..end]));
                rest = rest[end..];
            } while (rest.Length > 0);
        }
        if (t.Look.FillColor is { } fill) ctx.FillRectangle(Brush(fill, profile), new Rect(at.X, at.Y, width, lineHeight * lines.Count));
        if (t.Look.StrokeColor is null) return;
        for (var i = 0; i < lines.Count; i++)
            if (lines[i] is { } line)
                ctx.DrawText(line, new Point(at.X + (t.Alignment switch { 0 => 0, 1 => (width - line.Width) / 2, _ => width - line.Width }), at.Y + i * lineHeight));
    }
}
