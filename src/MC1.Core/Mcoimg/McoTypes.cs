namespace MC1.Core.Mcoimg;

/// <summary>An MCOimg stream that can't be shown: a newer format, or damaged data.</summary>
public sealed class McoImageException(bool unsupported) : Exception(unsupported ? "Unsupported MCOimg format" : "Damaged MCOimg data")
{
    public bool IsUnsupported { get; } = unsupported;
    internal static McoImageException Damaged() => new(false);
    internal static McoImageException Unsupported() => new(true);
}

/// <summary>A completely decoded picture, or why there is none. Damaged streams never show a partial picture.</summary>
public abstract record McoImageContent
{
    private McoImageContent() { }
    public sealed record Raster(McoRaster Image) : McoImageContent;
    public sealed record Document(McoDocument Value) : McoImageContent;
    public sealed record Unsupported : McoImageContent;
    public sealed record Damaged : McoImageContent;

    /// <summary>Pixel size of the picture (0×0 when there is none).</summary>
    public (int Width, int Height) Size => this switch
    {
        Raster r => (r.Image.Width, r.Image.Height),
        Document d => (d.Value.Width, d.Value.Height),
        _ => (0, 0),
    };

    public bool IsPicture => this is Raster or Document;
}

/// <summary>
/// A pixel image. Dynamic palette profiles (9–15) use references into the 512-colour table; fixed profiles use indexes
/// into their own palette.
/// </summary>
public sealed record McoRaster(int Width, int Height, int Profile, int[] Pixels, int? TransparentColor = null)
{
    public bool Equals(McoRaster? o) => o is not null && Width == o.Width && Height == o.Height && Profile == o.Profile
        && TransparentColor == o.TransparentColor && Pixels.AsSpan().SequenceEqual(o.Pixels);
    public override int GetHashCode() => HashCode.Combine(Width, Height, Profile, Pixels.Length);
}

public readonly record struct McoPoint(int X, int Y)
{
    public McoPoint Moved(int x, int y) => new(X + x, Y + y);
}

public readonly record struct McoStyle(int? FillColor, int? StrokeColor, int StrokeWidth);

/// <summary>A drawing (version 4): shapes, text and pixel images on a canvas.</summary>
public sealed record McoDocument(int Width, int Height, int Profile, int? BackgroundColor, IReadOnlyList<McoFigure> Figures,
    string? TargetName, uint? ReplyTimestamp);

public abstract record McoFigure
{
    private McoFigure() { }
    public sealed record Dot(McoPoint Point, McoStyle Look) : McoFigure;
    public sealed record Line(McoPoint Start, McoPoint End, McoStyle Look) : McoFigure;
    public sealed record Rectangle(McoPoint First, McoPoint Second, McoPoint Third, McoStyle Look) : McoFigure;
    public sealed record Ellipse(McoPoint First, McoPoint Second, McoPoint Third, McoStyle Look) : McoFigure;
    public sealed record Path(IReadOnlyList<McoPoint> Points, bool Closed, McoStyle Look) : McoFigure;
    public sealed record Wave(McoPoint Start, McoPoint End, int Depth, bool Closed, McoStyle Look) : McoFigure;
    public sealed record Text(McoPoint Origin, int? Width, int Alignment, int FontSize, string Value, McoStyle Look) : McoFigure;
    public sealed record Group(IReadOnlyList<McoFigure> Figures, McoStyle Look) : McoFigure;
    public sealed record Pixels(McoPoint Origin, McoRaster Image) : McoFigure;

    public McoStyle Style => this switch
    {
        Dot f => f.Look, Line f => f.Look, Rectangle f => f.Look, Ellipse f => f.Look, Path f => f.Look,
        Wave f => f.Look, Text f => f.Look, Group f => f.Look,
        _ => new McoStyle(null, null, 1),
    };

    internal McoFigure Translated(int x, int y, McoStyle next) => this switch
    {
        Dot f => new Dot(f.Point.Moved(x, y), next),
        Line f => new Line(f.Start.Moved(x, y), f.End.Moved(x, y), next),
        Rectangle f => new Rectangle(f.First.Moved(x, y), f.Second.Moved(x, y), f.Third.Moved(x, y), next),
        Ellipse f => new Ellipse(f.First.Moved(x, y), f.Second.Moved(x, y), f.Third.Moved(x, y), next),
        Path f => new Path(f.Points.Select(p => p.Moved(x, y)).ToArray(), f.Closed, next),
        Wave f => new Wave(f.Start.Moved(x, y), f.End.Moved(x, y), f.Depth, f.Closed, next),
        Text f => f with { Origin = f.Origin.Moved(x, y), Look = next },
        Group f => new Group(f.Figures.Select(c => c.Translated(x, y, f.Look == next ? c.Style : next)).ToArray(), next),
        Pixels f => f with { Origin = f.Origin.Moved(x, y) },
        _ => throw McoImageException.Damaged(),
    };

    internal readonly record struct Cost(int Figures, int TextFigures, int TextUnits);

    /// <summary>What drawing this figure costs, with groups counted in full (bounds repeats before anything is allocated).</summary>
    internal Cost ExpandedCost(int maxFigures, int maxTextFigures, int maxTextUnits)
    {
        if (maxFigures < 1) throw McoImageException.Unsupported();
        switch (this)
        {
            case Text t:
                if (maxTextFigures < 1 || t.Value.Length > maxTextUnits) throw McoImageException.Unsupported();
                return new Cost(1, 1, t.Value.Length);
            case Group g:
                int figures = 0, texts = 0, units = 0;
                foreach (var f in g.Figures)
                {
                    var c = f.ExpandedCost(maxFigures - figures, maxTextFigures - texts, maxTextUnits - units);
                    figures += c.Figures;
                    texts += c.TextFigures;
                    units += c.TextUnits;
                }
                return new Cost(figures, texts, units);
            default:
                return new Cost(1, 0, 0);
        }
    }
}

public static partial class McoPalette
{
    public const int ProfileCount = 16;
    public const int FirstDynamicProfile = 9;
    internal const int Dynamic512Profile = 15;
    private static readonly int[] FixedBlack = [1, 3, 2, 2, 3, 7, 15, 31, 7];
    private static readonly int[][] References = BuildReferences();

    private static int[][] BuildReferences()
    {
        var all = new int[ProfileCount][];
        for (var p = 0; p < ProfileCount; p++)
            all[p] = p >= FirstDynamicProfile ? DynamicReferences[p - FirstDynamicProfile] : Enumerable.Range(0, Fixed[p].Length).ToArray();
        return all;
    }

    internal static int[] ProfileReferences(int profile) => profile is >= 0 and < ProfileCount ? References[profile] : [];

    public static int Count(int profile) => ProfileReferences(profile).Length;

    /// <summary>The colour ("0xRRGGBB") of a reference in a profile.</summary>
    public static uint Color(int reference, int profile)
    {
        var table = profile >= FirstDynamicProfile ? Global512 : profile >= 0 && profile < Fixed.Length ? Fixed[profile] : [];
        return reference >= 0 && reference < table.Length ? table[reference] : 0;
    }

    public static int White(int profile) => 0;
    public static int Black(int profile) => profile is < 0 or >= ProfileCount ? 0 : profile >= FirstDynamicProfile ? 63 : FixedBlack[profile];

    internal static int FromStored(int value, int profile)
    {
        var refs = ProfileReferences(profile);
        return value >= 0 && value < refs.Length ? refs[value] : throw McoImageException.Damaged();
    }

    internal static int ToStored(int reference, int profile)
    {
        var i = Array.IndexOf(ProfileReferences(profile), reference);
        return i >= 0 ? i : throw McoImageException.Damaged();
    }

    internal static int Bits(int profile) => McoBitReader.Width(Count(profile) - 1);
}
