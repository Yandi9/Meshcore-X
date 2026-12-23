using MC1.Core.Models;
using MC1.Core.Utilities;
using MeshCore;

namespace MC1.Core.Maps;

public readonly record struct GeoPoint(double Lat, double Lon)
{
    public double DistanceTo(GeoPoint o)
    {
        const double r = Math.PI / 180;
        var a = Math.Pow(Math.Sin((o.Lat - Lat) * r / 2), 2) + Math.Cos(Lat * r) * Math.Cos(o.Lat * r) * Math.Pow(Math.Sin((o.Lon - Lon) * r / 2), 2);
        return 12_742_017.6 * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }
}

/// <summary>Known nodes by the start of their key, to turn a packet's path into places.</summary>
public sealed class LiveMapNodes
{
    public sealed record Node(byte[] PublicKey, string Name, GeoPoint? Place, long LastAdvert, bool IsRepeater, string? ContactId);

    private readonly Dictionary<string, List<Node>> _repeaters = new();
    private readonly Dictionary<string, List<Node>> _all = new();
    private readonly Dictionary<string, Node> _byKey = new();
    public static readonly LiveMapNodes Empty = new([], []);

    public LiveMapNodes(IEnumerable<ContactRecord> contacts, IEnumerable<DiscoveredNodeRecord> discovered)
    {
        foreach (var c in contacts) Add(new(c.PublicKey, c.DisplayName, c.HasLocation ? new(c.Latitude, c.Longitude) : null, c.LastAdvert, c.ContactType == ContactType.Repeater, c.Id));
        foreach (var d in discovered)
            Add(new(d.PublicKey, d.Name, d.Latitude != 0 || d.Longitude != 0 ? new(d.Latitude, d.Longitude) : null, d.LastAdvert, d.ContactType == ContactType.Repeater, null));
    }

    private void Add(Node n)
    {
        if (n.PublicKey.Length < 4 || !_byKey.TryAdd(Convert.ToHexString(n.PublicKey), n)) return;
        for (var length = 1; length <= 4; length++)
        {
            var key = Convert.ToHexString(n.PublicKey, 0, length);
            Bucket(_all, key).Add(n);
            if (n.IsRepeater) Bucket(_repeaters, key).Add(n);
        }
        static List<Node> Bucket(Dictionary<string, List<Node>> d, string key) => d.TryGetValue(key, out var l) ? l : d[key] = [];
    }

    public Node? ByKey(byte[] publicKey) => _byKey.GetValueOrDefault(Convert.ToHexString(publicKey));

    /// <summary>The nodes with a known place whose key starts like this, and whether only one node at all does.</summary>
    public (IReadOnlyList<Node> Placed, bool IsUnique) Repeaters(byte[] prefix) => Match(_repeaters, prefix);
    public (IReadOnlyList<Node> Placed, bool IsUnique) Nodes(byte[] prefix) => Match(_all, prefix);

    private static (IReadOnlyList<Node>, bool) Match(Dictionary<string, List<Node>> d, byte[] prefix)
    {
        if (prefix.Length == 0 || !d.TryGetValue(Convert.ToHexString(prefix, 0, Math.Min(4, prefix.Length)), out var all)) return ([], false);
        if (prefix.Length > 4) all = all.Where(n => n.PublicKey.StartsWith(prefix)).ToList();
        return (all.Where(n => n.Place is not null).ToList(), all.Count == 1);
    }

    /// <summary>The name when only one known node's key starts like this.</summary>
    public string? NameOf(byte[] prefix) => prefix.Length > 0 && _all.TryGetValue(Convert.ToHexString(prefix, 0, Math.Min(4, prefix.Length)), out var l) && l.Count == 1 ? l[0].Name : null;
}

/// <summary>How sure a hop's place is.</summary>
public enum HopConfidence { Exact, Ambiguous, Implausible, Unknown }

public enum RouteLeg { Travelled, Heard, Ahead }

public sealed record LiveHop(byte[] Hash, LiveMapNodes.Node? Node, HopConfidence Confidence, int Candidates, bool IsAhead);

/// <param name="IsUncertain">An end's place is a guess, or a hop between them has none.</param>
/// <param name="ToHop">The hop at its end (null: this radio).</param>
public sealed record LiveSegment(RouteLeg Leg, GeoPoint From, GeoPoint To, bool IsUncertain, int? FromHop, int? ToHop);

/// <summary>A packet's way across the map.</summary>
public sealed record LiveRoute(string? OriginName, GeoPoint? Origin, bool OriginIsGuess, IReadOnlyList<LiveHop> Hops, GeoPoint? Arrival, IReadOnlyList<LiveSegment> Segments)
{
    public string Signature { get; } = OriginName + "|" + string.Join(",", Hops.Select(h => Convert.ToHexString(h.Hash)));
}

/// <summary>
/// Places a packet's hops. A path names repeaters by the start of their keys only, so several may fit: the one nearest to its
/// neighbours on the path is taken and marked as a guess. (Port of MeshCore One's LiveMapRouteResolver.)
/// </summary>
public static class LiveRouteResolver
{
    /// <summary>A repeater this far from both of its neighbours can't be the right one.</summary>
    private const double ImplausibleMeters = 200_000;

    public static LiveRoute Resolve(RxLogRecord r, LiveMapNodes nodes, GeoPoint? radio)
    {
        if (r.Payload == PayloadType.Trace) return Trace(r, nodes, radio);
        // Other direct packets list the hops still to come, not where they've been.
        if (!r.Route.IsFlood() && r.Payload != PayloadType.Advert) return new(null, null, false, [], radio, []);

        string? originName = null;
        GeoPoint? origin = null;
        var guess = false;
        if (r.Payload == PayloadType.Advert && r.PacketPayload.Length >= 32 && nodes.ByKey(r.PacketPayload[..32]) is { Place: { } at } advertiser) (originName, origin) = (advertiser.Name, at);
        var hops = Place(PathHashes(r), nodes, origin, radio, ahead: false);
        if (origin is null && r.Payload == PayloadType.TextMessage && r.PacketPayload.Length >= 2)
        {
            var (placed, unique) = nodes.Nodes([r.PacketPayload[1]]);
            if (Pick(placed, hops.FirstOrDefault(h => h.Node is not null)?.Node?.Place) is { } sender) (originName, origin, guess) = (sender.Name, sender.Place, !unique);
        }
        var all = Enumerable.Range(0, hops.Count).ToList();
        var segments = Chain(origin, guess, hops, all, RouteLeg.Travelled);
        AddHeard(segments, origin, guess, hops, all, radio);
        return new(originName, origin, guess, hops, radio, segments);
    }

    /// <summary>A trace carries its whole route; its path counts the hops it has made.</summary>
    private static LiveRoute Trace(RxLogRecord r, LiveMapNodes nodes, GeoPoint? radio)
    {
        var targets = TraceTargets(r);
        var reached = Math.Min(PathEncoding.Decode((byte)r.PathLength)?.HopCount ?? 0, targets.Count);
        var done = Place(targets.Take(reached).ToList(), nodes, null, radio, ahead: false);
        var ahead = Place(targets.Skip(reached).ToList(), nodes, done.LastOrDefault()?.Node?.Place, null, ahead: true);
        List<LiveHop> hops = [.. done, .. ahead];
        var been = Enumerable.Range(0, reached).ToList();
        var segments = Chain(null, false, hops, been, RouteLeg.Travelled);
        AddHeard(segments, null, false, hops, been, radio);
        segments.AddRange(Chain(null, false, hops, Enumerable.Range(Math.Max(0, reached - 1), hops.Count - Math.Max(0, reached - 1)).ToList(), RouteLeg.Ahead));
        return new(null, null, false, hops, radio, segments);
    }

    public static IReadOnlyList<byte[]> TraceTargets(RxLogRecord r)
    {
        if (r.Payload != PayloadType.Trace || r.PacketPayload.Length <= 9) return [];
        var size = 1 << (r.PacketPayload[8] & 3);
        var hashes = r.PacketPayload[9..];
        return hashes.Length % size != 0 ? [] : hashes.Chunk(size).ToList();
    }

    public static IReadOnlyList<byte[]> PathHashes(RxLogRecord r)
    {
        var size = Math.Max(1, r.HashSize);
        return r.Payload == PayloadType.Trace ? TraceTargets(r) : r.PathNodes.Chunk(size).Where(h => h.Length == size).ToList();
    }

    private static List<LiveHop> Place(IReadOnlyList<byte[]> hashes, LiveMapNodes nodes, GeoPoint? before, GeoPoint? after, bool ahead)
    {
        var matches = hashes.Select(nodes.Repeaters).ToList();
        var chosen = matches.Select(m => m.Placed.Count == 1 ? m.Placed[0] : null).ToArray();
        var near = before;
        for (var i = 0; i < chosen.Length; i++)
        {
            if (chosen[i] is null && matches[i].Placed.Count > 1 && near is { } n) chosen[i] = Pick(matches[i].Placed, n);
            near = chosen[i]?.Place ?? near;
        }
        near = after;
        for (var i = chosen.Length - 1; i >= 0; i--)
        {
            if (chosen[i] is null && matches[i].Placed.Count > 1 && near is { } n) chosen[i] = Pick(matches[i].Placed, n);
            near = chosen[i]?.Place ?? near;
        }
        for (var i = 0; i < chosen.Length; i++) chosen[i] ??= Pick(matches[i].Placed, null);
        return hashes.Select((hash, i) =>
        {
            var confidence = HopConfidence.Unknown;
            if (chosen[i]?.Place is { } place)
            {
                var left = chosen[..i].LastOrDefault(c => c is not null)?.Place ?? before;
                var right = chosen[(i + 1)..].FirstOrDefault(c => c is not null)?.Place ?? after;
                confidence = left is { } l && right is { } r && place.DistanceTo(l) > ImplausibleMeters && place.DistanceTo(r) > ImplausibleMeters ? HopConfidence.Implausible
                    : matches[i].IsUnique ? HopConfidence.Exact : HopConfidence.Ambiguous;
            }
            return new LiveHop(hash, chosen[i], confidence, matches[i].Placed.Count, ahead);
        }).ToList();
    }

    /// <summary>The nearest one, or without a reference the one heard last.</summary>
    private static LiveMapNodes.Node? Pick(IReadOnlyList<LiveMapNodes.Node> nodes, GeoPoint? near) =>
        near is { } p ? nodes.MinBy(n => n.Place!.Value.DistanceTo(p)) : nodes.MaxBy(n => n.LastAdvert);

    private static List<(GeoPoint At, int? Hop, bool Uncertain, bool Gap)> Points(GeoPoint? origin, bool guess, List<LiveHop> hops, List<int> indices)
    {
        var points = new List<(GeoPoint At, int? Hop, bool Uncertain, bool Gap)>();
        if (origin is { } o) points.Add((o, null, guess, false));
        foreach (var i in indices)
            if (hops[i].Node?.Place is { } place) points.Add((place, i, hops[i].Confidence != HopConfidence.Exact, false));
            else if (points.Count > 0) points[^1] = points[^1] with { Gap = true };
        return points;
    }

    private static List<LiveSegment> Chain(GeoPoint? origin, bool guess, List<LiveHop> hops, List<int> indices, RouteLeg leg)
    {
        var p = Points(origin, guess, hops, indices);
        return p.Zip(p.Skip(1), (a, b) => new LiveSegment(leg, a.At, b.At, a.Uncertain || b.Uncertain || a.Gap, a.Hop, b.Hop)).ToList();
    }

    private static void AddHeard(List<LiveSegment> segments, GeoPoint? origin, bool guess, List<LiveHop> hops, List<int> indices, GeoPoint? radio)
    {
        if (radio is not { } r || Points(origin, guess, hops, indices) is not { Count: > 0 } p) return;
        segments.Add(new(RouteLeg.Heard, p[^1].At, r, p[^1].Uncertain || p[^1].Gap, p[^1].Hop, null));
    }
}

/// <summary>A packet and every copy of it that was heard, first one first.</summary>
public sealed record LivePacket(string Hash, IReadOnlyList<RxLogRecord> Arrivals)
{
    public RxLogRecord First => Arrivals[0];

    /// <param name="newestFirst">Received packets, newest first; the result is in the same order.</param>
    public static List<LivePacket> Group(IEnumerable<RxLogRecord> newestFirst) =>
        newestFirst.GroupBy(r => r.PacketHash).Select(g => new LivePacket(g.Key, g.Reverse().ToList())).ToList();
}

/// <summary>Moving packets, their pulses at each hop, and the lines they leave behind for a minute.</summary>
public sealed class LiveMapAnimations
{
    public const double PulseSeconds = 1.4;
    public const double TrailSeconds = 60;
    private const int MaxAnimations = 12;
    private const int MaxTrails = 40;
    private const double MetersPerSecond = 15_000;

    /// <param name="Hop">The hop reached (null: this radio).</param>
    public sealed record Crossing(double Time, GeoPoint At, int? Hop, bool IsUncertain, PayloadType Type, bool IsFirstCopy);

    public sealed record Animation(LiveRoute Route, PayloadType Type, double Start, double Travel, IReadOnlyList<(GeoPoint At, double Meters)> Waypoints, IReadOnlyList<Crossing> Crossings)
    {
        public double End => (Crossings.Count > 0 ? Crossings[^1].Time : Start + Travel) + PulseSeconds;
    }

    public sealed record Trail(LiveRoute Route, string PacketHash, PayloadType Type, double Seen)
    {
        public double Opacity(double now) => Math.Max(0, 1 - (now - Seen) / TrailSeconds);
    }

    private readonly List<Animation> _animations = [];
    private readonly Dictionary<string, Trail> _trails = new();
    private readonly Dictionary<string, double> _shown = new();

    public IReadOnlyList<Animation> Active => _animations;
    public bool IsBusy => _animations.Count > 0;
    public bool HasTrails => _trails.Count > 0;

    /// <summary>Starts a packet on its way. The same copy (packet and route) runs only once per <paramref name="pass"/> (a replay).</summary>
    public bool Schedule(LiveRoute route, string packetHash, PayloadType type, double at, double speed = 1, int pass = 0)
    {
        Prune(at);
        if (!_shown.TryAdd($"{pass}/{packetHash}/{route.Signature}", at)) return false;
        var first = _shown.TryAdd($"{pass}/{packetHash}", at);
        if (route.Segments.Count > 0) _trails[route.Signature] = new(route, packetHash, type, at);

        var travelled = route.Segments.Where(s => s.Leg != RouteLeg.Ahead).ToList();
        var points = new List<(GeoPoint At, double Meters)>();
        var hops = new List<int?>();
        if (travelled.Count > 0) { points.Add((travelled[0].From, 0)); hops.Add(travelled[0].FromHop); }
        foreach (var s in travelled) { points.Add((s.To, points[^1].Meters + s.From.DistanceTo(s.To))); hops.Add(s.ToHop); }
        var total = points.Count > 0 ? points[^1].Meters : 0;
        var travel = travelled.Count == 0 ? 0 : Math.Clamp(total / MetersPerSecond, 1.2, 4) / speed;
        var crossings = new List<Crossing>();
        for (var i = 0; i < points.Count; i++)
        {
            var isRadio = i == points.Count - 1 && travelled[^1].Leg == RouteLeg.Heard;
            if (hops[i] is null && !isRadio) continue; // where it started
            var progress = total > 0 ? points[i].Meters / total : points.Count > 1 ? i / (points.Count - 1.0) : 1;
            crossings.Add(new(at + travel * StreakEasing.TimeAt(progress), points[i].At, hops[i], hops[i] is { } h && route.Hops[h].Confidence != HopConfidence.Exact, type, first));
        }
        if (points.Count == 0 && route.Arrival is { } here) crossings.Add(new(at, here, null, false, type, first));
        _animations.Add(new(route, type, at, travel, points, crossings));
        if (_animations.Count > MaxAnimations) _animations.RemoveAt(0);
        return true;
    }

    public IEnumerable<Crossing> CrossingsBetween(double after, double through) => _animations.SelectMany(a => a.Crossings).Where(c => c.Time > after && c.Time <= through).OrderBy(c => c.Time);

    public IReadOnlyList<Trail> Trails(double now) => _trails.Values.Where(t => t.Seen <= now && t.Opacity(now) > 0).OrderByDescending(t => t.Seen).Take(MaxTrails).ToList();

    public void Prune(double now)
    {
        _animations.RemoveAll(a => a.End <= now);
        foreach (var k in _trails.Where(t => t.Value.Opacity(now) <= 0).Select(t => t.Key).ToList()) _trails.Remove(k);
        foreach (var k in _shown.Where(s => s.Value <= now - TrailSeconds).Select(s => s.Key).ToList()) _shown.Remove(k);
    }

    public void Clear() { _animations.Clear(); _trails.Clear(); _shown.Clear(); }
}

/// <summary>A packet's speed along its way: it starts gently and slows down at the end (cubic Bézier .45, 0, .25, 1).</summary>
public static class StreakEasing
{
    public static double ProgressAt(double time) => Bezier(0, 1, Solve(time, 0.45, 0.25));
    public static double TimeAt(double progress) => Bezier(0.45, 0.25, Solve(progress, 0, 1));

    private static double Bezier(double a, double b, double t) => 3 * (1 - t) * (1 - t) * t * a + 3 * (1 - t) * t * t * b + t * t * t;

    private static double Solve(double target, double a, double b)
    {
        target = Math.Clamp(target, 0, 1);
        var (low, high) = (0.0, 1.0);
        for (var i = 0; i < 40; i++)
        {
            var middle = (low + high) / 2;
            if (Bezier(a, b, middle) < target) low = middle; else high = middle;
        }
        return (low + high) / 2;
    }
}

/// <summary>
/// The replay's time line. Quiet times over 5 minutes are cut short, so an evening's traffic fits: <see cref="PositionOf"/> and
/// <see cref="TimeAt"/> convert between times (Unix ms) and minutes along the line.
/// </summary>
public sealed class LiveTimeline
{
    private const long GapMs = 5 * 60_000;
    private const double GapWidth = 1.33;

    public sealed record Span(long Start, long End, double At, double Width);
    public sealed record Bucket(double At, double Width, int Count);
    public sealed record Gap(long Start, long End, double At) { public double Width => GapWidth; }

    public LiveTimeline(IEnumerable<RxLogRecord> arrivals)
    {
        var newestFirst = arrivals.ToList();
        Packets = LivePacket.Group(newestFirst).OrderBy(p => p.First.ReceivedAt).ToList();
        var times = newestFirst.Select(r => r.ReceivedAt).Order().ToList();
        var (spans, gaps, at) = (new List<Span>(), new List<Gap>(), 0.0);
        for (var i = 0; i < times.Count;)
        {
            var j = i;
            while (j + 1 < times.Count && times[j + 1] - times[j] <= GapMs) j++;
            if (i > 0) { gaps.Add(new(times[i - 1], times[i], at)); at += GapWidth; }
            var width = Math.Max(1, (times[j] - times[i]) / 60_000.0);
            spans.Add(new(times[i], times[j], at, width));
            at += width;
            i = j + 1;
        }
        (Spans, Gaps, Length) = (spans, gaps, at);
        Buckets = times.GroupBy(t =>
        {
            var s = spans.Last(x => x.Start <= t);
            return (s.At, Slot: Math.Min(Math.Max(0, (int)Math.Ceiling(s.Width) - 1), (int)(s.At + s.Width - PositionOf(t))), End: s.At + s.Width);
        }).Select(g =>
        {
            var left = Math.Max(g.Key.At, g.Key.End - g.Key.Slot - 1);
            return new Bucket(left, g.Key.End - g.Key.Slot - left, g.Count());
        }).OrderBy(b => b.At).ToList();
    }

    /// <summary>Packets in the order they were first heard.</summary>
    public IReadOnlyList<LivePacket> Packets { get; }
    public IReadOnlyList<Span> Spans { get; }
    public IReadOnlyList<Gap> Gaps { get; }
    /// <summary>Packets per minute.</summary>
    public IReadOnlyList<Bucket> Buckets { get; }
    public double Length { get; }
    public bool IsEmpty => Spans.Count == 0;
    public long First => IsEmpty ? 0 : Spans[0].Start;
    public long Last => IsEmpty ? 0 : Spans[^1].End;

    public double PositionOf(long time)
    {
        if (IsEmpty) return 0;
        if (time <= First) return PositionIn(Spans[0], First);
        var i = Spans.Count - 1;
        while (Spans[i].Start > time) i--;
        var s = Spans[i];
        if (time <= s.End) return PositionIn(s, time);
        if (i + 1 == Spans.Count) return s.At + s.Width;
        return s.At + s.Width + GapWidth * (time - s.End) / (Spans[i + 1].Start - s.End);
    }

    // A span is drawn a minute wide at least, ending at its last packet.
    private static double PositionIn(Span s, long time) => s.At + s.Width - (s.End - time) / 60_000.0;

    public long TimeAt(double position)
    {
        if (IsEmpty) return 0;
        var i = Spans.Count - 1;
        while (i > 0 && Spans[i].At > position) i--;
        var s = Spans[i];
        if (position <= s.At + s.Width) return Math.Max(s.Start, s.End - (long)((s.At + s.Width - Math.Max(position, s.At)) * 60_000));
        if (i + 1 == Spans.Count) return s.End;
        return s.End + (long)((position - s.At - s.Width) / GapWidth * (Spans[i + 1].Start - s.End));
    }

    /// <summary>The packet heard last at this time.</summary>
    public LivePacket? PacketAt(long time) => Packets.LastOrDefault(p => p.First.ReceivedAt <= time);
}
