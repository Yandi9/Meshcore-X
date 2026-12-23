namespace MC1.Core.Utilities;

public enum GridPrecision { Field = 2, Square = 4, Subsquare = 6 }

/// <summary>Maidenhead grid squares ("FN20xq"), the locators amateur radio operators use.</summary>
public static class MaidenheadLocator
{
    private const double Epsilon = 1e-11;

    /// <summary>The locator of a place; null for impossible coordinates.</summary>
    public static string? Encode(double latitude, double longitude, GridPrecision precision = GridPrecision.Subsquare)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude) || Math.Abs(latitude) > 90 || Math.Abs(longitude) > 180) return null;
        if (longitude == 180) longitude = -180;
        // Counted in subsquares: 5' of longitude, 2.5' of latitude.
        var x = Math.Clamp((int)Math.Floor((longitude + 180) * 12 + Epsilon), 0, 4319);
        var y = Math.Clamp((int)Math.Floor((latitude + 90) * 24 + Epsilon), 0, 4319);
        var name = $"{(char)('A' + x / 240)}{(char)('A' + y / 240)}";
        if (precision == GridPrecision.Field) return name;
        name += $"{x % 240 / 24}{y % 240 / 24}";
        return precision == GridPrecision.Square ? name : name + $"{(char)('a' + x % 24)}{(char)('a' + y % 24)}";
    }

    public static (double Latitude, double Longitude) CellSize(GridPrecision precision) => precision switch
    {
        GridPrecision.Field => (10, 20),
        GridPrecision.Square => (1, 2),
        _ => (2.5 / 60, 5.0 / 60),
    };
}
