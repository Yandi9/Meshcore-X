namespace MC1.Core.Maps;

/// <param name="Inliers">The places to zoom to.</param>
/// <param name="Excluded">Places left out because they are far away from everything else.</param>
public sealed record MapFitResult(IReadOnlyList<(double Lat, double Lon)> Inliers, int Excluded);

/// <summary>
/// Chooses what a map zooms to: the biggest group of places, without single ones on another continent (a node with a wrong
/// position, say). Port of MeshCore One's MapCameraFit.
/// </summary>
public static class MapFit
{
    public const double MeshRadiusMeters = 2_000_000;
    /// <summary>For places heard directly: a radio doesn't reach further.</summary>
    public const double NeighborRadiusMeters = 500_000;
    private const double EarthRadius = 6_371_008.8;
    private const int ExactLimit = 500;

    /// <param name="anchor">Where the user or the radio is; what's near it comes first.</param>
    /// <param name="pinned">The anchor always stays in view, even when nothing else is near it.</param>
    public static MapFitResult? Fit(IEnumerable<(double Lat, double Lon)> places, (double Lat, double Lon)? anchor = null, bool pinned = false, double radius = MeshRadiusMeters)
    {
        var valid = places.Where(IsValid).ToList();
        if (anchor is { } a0 && !IsValid(a0)) anchor = null;
        if (valid.Count == 0) return anchor is { } only ? new([only], 0) : null;
        var vectors = valid.Select(Vector).ToList();
        var chord = 2 * Math.Sin(Math.Min(Math.PI, radius / EarthRadius) / 2);
        var limit = chord * chord;
        List<(double, double)> Near((double X, double Y, double Z) c) => valid.Where((_, i) => Distance(vectors[i], c) <= limit).ToList();

        if (anchor is { } a)
        {
            var near = Near(Vector(a));
            if (near.Count > 0 || pinned) return new([.. near, a], valid.Count - near.Count);
            if (Center(vectors, limit) is { } far) { var group = Near(far); return new(group, valid.Count - group.Count); }
            return new([a], valid.Count);
        }
        // Two places alone can't tell which one is wrong.
        if (valid.Count < 3 || Center(vectors, limit) is not { } center) return new(valid, 0);
        var inliers = Near(center);
        return new(inliers, valid.Count - inliers.Count);
    }

    /// <summary>The place with the most others around it (the closest ones, when equal); null when no two are near each other.</summary>
    private static (double X, double Y, double Z)? Center(List<(double X, double Y, double Z)> vectors, double limit)
    {
        var step = Math.Max(1, vectors.Count / (double)ExactLimit);
        (double, double, double)? best = null;
        var (bestCount, bestSum) = (0, double.MaxValue);
        for (var k = 0; (int)(k * step) < vectors.Count; k++)
        {
            var c = vectors[(int)(k * step)];
            var (count, sum) = (0, 0.0);
            foreach (var v in vectors)
                if (Distance(c, v) is var d && d <= limit) { count++; sum += d; }
            if (count > bestCount || (count == bestCount && sum < bestSum)) (best, bestCount, bestSum) = (c, count, sum);
        }
        return bestCount >= 2 ? best : null;
    }

    private static bool IsValid((double Lat, double Lon) p) => Math.Abs(p.Lat) <= 90 && Math.Abs(p.Lon) <= 180;

    private static (double X, double Y, double Z) Vector((double Lat, double Lon) p)
    {
        var (lat, lon) = (p.Lat * Math.PI / 180, p.Lon * Math.PI / 180);
        return (Math.Cos(lat) * Math.Cos(lon), Math.Cos(lat) * Math.Sin(lon), Math.Sin(lat));
    }

    private static double Distance((double X, double Y, double Z) a, (double X, double Y, double Z) b) =>
        (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z);
}
