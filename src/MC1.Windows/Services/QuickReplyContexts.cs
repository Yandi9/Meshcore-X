using MC1.Core.Models;
using MC1.Core.Utilities;
using MC1.Windows.ViewModels;
using MeshCore;

namespace MC1.Windows.Services;

/// <summary>Fills in what the variables of quick replies stand for.</summary>
public static class QuickReplyContexts
{
    private static (double Lat, double Lon)? s_pcLocation;

    /// <summary>What any quick message can use: time, battery, region and place.</summary>
    public static QuickReplyContext General(ConversationViewModel chat)
    {
        var core = AppHost.Core;
        var self = core.SelfInfo;
        var place = s_pcLocation ?? (self is not null && (self.Latitude != 0 || self.Longitude != 0) ? (self.Latitude, self.Longitude) : null);
        return new QuickReplyContext
        {
            BatteryPercent = core.IsConnected ? core.BatteryPercent : null,
            BatteryVolts = core is { IsConnected: true, Battery: { Level: > 0 } b } ? b.Level / 1000.0 : null,
            Region = Region(core, chat.Channel),
            Latitude = place?.Item1,
            Longitude = place?.Item2,
            AltitudeMeters = s_pcLocation is null ? null : AppHost.PcAltitude,
            Metric = core.Settings.Current.UseMetricUnits,
        };
    }

    private static string? Region(MC1.Core.Services.MeshApp core, ChannelRecord? channel) => channel?.FloodScope switch
    {
        "all" => null,
        { } s when s.StartsWith("region:") => s[7..],
        _ => core.Channels.DeviceDefaultFloodScope,
    };

    /// <summary>A reply can also use who sent the message, its path and how well it was heard.</summary>
    public static QuickReplyContext For(MessageItemViewModel m)
    {
        var core = AppHost.Core;
        var c = General(m.Conversation) with { HasMessage = true, Sender = m.IsOutgoing ? null : m.SenderDisplay };
        if (m.Record is not { } r) return c with { ReceivedAt = m.RoomRecord is { } post ? DateTimeOffset.FromUnixTimeMilliseconds(post.CreatedAt) : null };
        IReadOnlyList<string>? hops = null;
        var path = r.PathLength != 0xFF ? PathEncoding.Decode((byte)r.PathLength) : null;
        if (path is { } p)
            hops = p.HopCount == 0 ? [] : r.PathNodes is { Length: > 0 } nodes ? PathEncoding.HopHexes(nodes, p.HashSize).ToList() : null;
        string? Name(string? hop) => hop is null ? null : core.Contacts.ResolveHopName(Convert.FromHexString(hop));
        return c with
        {
            Hops = hops,
            HopCount = path?.HopCount,
            FirstHopName = Name(hops?.FirstOrDefault()),
            LastHopName = Name(hops?.LastOrDefault()),
            Snr = r.Snr,
            Rssi = core.RxLog.RssiOf(r),
            ReceivedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.CreatedAt),
            Arrivals = r.ChannelIndex is null ? null : 1 + r.HeardRepeats,
            Region = r.RegionScope ?? c.Region,
        };
    }

    /// <summary>Asks Windows where this PC is, for {grid}, {coords} and {altitude}. True when it's news.</summary>
    public static async Task<bool> UpdateLocationAsync(IEnumerable<QuickReply> templates)
    {
        if (AppHost.GetPcLocation is not { } get) return false;
        if (!templates.Any(t => QuickReplyText.Tokens(t.Text).Overlaps([QuickReplyToken.Grid, QuickReplyToken.Coords, QuickReplyToken.Altitude]))) return false;
        try
        {
            if (await get().WaitAsync(TimeSpan.FromSeconds(12)) is not { } at || at == s_pcLocation) return false;
            s_pcLocation = at;
            return true;
        }
        catch { return false; }
    }
}
