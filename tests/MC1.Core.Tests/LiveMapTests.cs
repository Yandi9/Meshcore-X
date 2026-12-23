using MC1.Core.Maps;
using MC1.Core.Models;
using MeshCore;
using Xunit;

namespace MC1.Core.Tests;

public class LiveMapTests
{
    private static byte[] Key(params byte[] start) => [.. start, .. new byte[32 - start.Length]];
    private static ContactRecord Node(string name, byte[] key, double lat, double lon, ContactType type = ContactType.Repeater, long advert = 0) =>
        new() { Name = name, PublicKey = key, Latitude = lat, Longitude = lon, Type = (int)type, TypeRaw = (int)type, LastAdvert = advert };
    private static RxLogRecord Packet(byte[] path, PayloadType type = PayloadType.GroupText, RouteType route = RouteType.Flood, byte[]? payload = null, string hash = "H", long at = 0) =>
        new() { PathNodes = path, PathLength = path.Length, PayloadType = (int)type, RouteType = (int)route, PacketPayload = payload ?? [], PacketHash = hash, ReceivedAt = at };

    private static readonly GeoPoint Radio = new(-26.40, -120.10);
    private static readonly LiveMapNodes Nodes = new(
    [
        Node("Harbor", Key(0xA1), -26.37, -120.10), Node("Summit", Key(0xB2), -26.93, -120.10), Node("Summit twin", Key(0xB2, 1), -18.4, -106.1),
        Node("Berlin", Key(0xC3), 52.5, 13.4), Node("No place", Key(0xD4), 0, 0), Node("Ana", Key(0xE5), -27.2, -120.2, ContactType.Chat),
    ], []);

    [Fact]
    public void AFloodGoesFromHopToHopToTheRadio()
    {
        var r = LiveRouteResolver.Resolve(Packet([0xB2, 0xA1]), Nodes, Radio);
        Assert.Equal(["Summit", "Harbor"], r.Hops.Select(h => h.Node!.Name).ToArray()); // the twin is far away
        Assert.Equal([HopConfidence.Ambiguous, HopConfidence.Exact], r.Hops.Select(h => h.Confidence).ToArray());
        Assert.Equal([RouteLeg.Travelled, RouteLeg.Heard], r.Segments.Select(s => s.Leg).ToArray());
        Assert.Equal([true, false], r.Segments.Select(s => s.IsUncertain).ToArray());
        Assert.Equal(Radio, r.Segments[^1].To);
    }

    [Fact]
    public void GuessesAndGapsAreMarked()
    {
        var r = LiveRouteResolver.Resolve(Packet([0xA1, 0xC3]), Nodes, Radio);
        Assert.Equal(HopConfidence.Implausible, r.Hops[1].Confidence);
        r = LiveRouteResolver.Resolve(Packet([0xA1, 0xD4]), Nodes, Radio);
        Assert.Equal(HopConfidence.Unknown, r.Hops[1].Confidence);
        Assert.True(Assert.Single(r.Segments).IsUncertain);
        Assert.Empty(LiveRouteResolver.Resolve(Packet([0xA1], route: RouteType.Direct), Nodes, Radio).Hops); // still to come
        Assert.Empty(LiveRouteResolver.Resolve(Packet([0xA1]), LiveMapNodes.Empty, null).Segments);
    }

    [Fact]
    public void AdvertsAndDirectMessagesStartAtTheirSender()
    {
        var advert = LiveRouteResolver.Resolve(Packet([0xA1], PayloadType.Advert, payload: [.. Key(0xE5), 0]), Nodes, Radio);
        Assert.Equal(("Ana", 2), (advert.OriginName, advert.Segments.Count));
        var text = LiveRouteResolver.Resolve(Packet([], PayloadType.TextMessage, payload: [0x01, 0xB2]), Nodes, Radio);
        Assert.True(text.OriginIsGuess);
        Assert.Single(text.Segments);
    }

    [Fact]
    public void ATraceShowsWhatIsStillAhead()
    {
        var r = LiveRouteResolver.Resolve(Packet([1], PayloadType.Trace, RouteType.Direct, [0, 0, 0, 0, 0, 0, 0, 0, 0, 0xA1, 0xB2]), Nodes, Radio);
        Assert.Equal([false, true], r.Hops.Select(h => h.IsAhead).ToArray());
        Assert.Equal([RouteLeg.Heard, RouteLeg.Ahead], r.Segments.Select(s => s.Leg).ToArray());
    }

    [Fact]
    public void PacketsAnimateOncePerRoute()
    {
        var a = new LiveMapAnimations();
        var route = LiveRouteResolver.Resolve(Packet([0xB2, 0xA1]), Nodes, Radio);
        Assert.True(a.Schedule(route, "H", PayloadType.GroupText, 100));
        Assert.False(a.Schedule(route, "H", PayloadType.GroupText, 100.1));
        Assert.True(a.Schedule(route, "H", PayloadType.GroupText, 100.2, pass: 1));
        var one = a.Active[0];
        Assert.InRange(one.Travel, 1.2, 4.01);
        Assert.Equal([0, 1, null], one.Crossings.Select(c => c.Hop).ToArray());
        Assert.Equal((100, 100 + one.Travel), (Math.Round(one.Crossings[0].Time, 3), one.Crossings[^1].Time), EqualityComparer<(double, double)>.Create((x, y) => Math.Abs(x.Item1 - y.Item1) + Math.Abs(x.Item2 - y.Item2) < 1e-3));
        Assert.Single(a.Trails(110));
        Assert.Equal(0.5, a.Trails(130.2)[0].Opacity(130.2), 3);
        a.Prune(200);
        Assert.False(a.IsBusy || a.HasTrails);
        Assert.Equal(0.5, StreakEasing.ProgressAt(StreakEasing.TimeAt(0.5)), 6);
    }

    [Fact]
    public void TheTimelineSkipsQuietTimes()
    {
        const long m = 60_000;
        long[] times = [0, 1 * m, 3 * m, 63 * m, 64 * m];
        var line = new LiveTimeline(times.Reverse().Select((t, i) => Packet([], hash: "P" + i, at: t)));
        Assert.Equal((2, 1), (line.Spans.Count, line.Gaps.Count));
        Assert.InRange(line.Length, 5, 6);
        Assert.Equal(5, line.Buckets.Sum(b => b.Count));
        foreach (var t in times) Assert.InRange(line.TimeAt(line.PositionOf(t)), t - 2, t + 2);
        Assert.Equal(line.Length, line.PositionOf(64 * m), 6);
        Assert.Equal(3 * m, line.PacketAt(40 * m)!.First.ReceivedAt);
        Assert.True(new LiveTimeline([]).IsEmpty);
        Assert.Equal(0, new LiveTimeline([Packet([], at: 5)]).PositionOf(5) - 1, 6);
        var copies = LivePacket.Group([Packet([], hash: "A", at: 3), Packet([], hash: "B", at: 2), Packet([], hash: "A", at: 1)]);
        Assert.Equal((2, 2, 1L), (copies.Count, copies[0].Arrivals.Count, copies[0].First.ReceivedAt));
    }
}
