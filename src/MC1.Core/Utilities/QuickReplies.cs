using System.Globalization;
using System.Text;

namespace MC1.Core.Utilities;

public enum QuickReplyToken
{
    Path, Sender, Hops, Snr, Rssi, LastHop, LastHopName, FirstHop, FirstHopName, MsgTime, Arrivals,
    Time, Utc, Date, Battery, Voltage, Region, Grid, Coords, Altitude,
}

public enum HopSeparator { Comma, Arrow, Space }

/// <summary>A reply or message to insert with one click. <see cref="Text"/> holds variables like <c>{path}</c>.</summary>
public sealed class QuickReply
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    /// <summary>False: a reply to a message (it can use that message's path and signal). True: usable any time.</summary>
    public bool IsMessage { get; set; }
    public string Text { get; set; } = "";
}

public sealed class QuickReplySettings
{
    public List<QuickReply> Items { get; set; } = Defaults();
    public HopSeparator Separator { get; set; } = HopSeparator.Comma;
    public bool UppercaseHex { get; set; } = true;
    /// <summary>What a path without hops is called: "0-hop" instead of "direct".</summary>
    public bool ZeroHopAsNumber { get; set; }

    public static List<QuickReply> Defaults() =>
    [
        new() { Id = "a1e0b4c2-1001-4d8e-9a11-000000000001", Text = "ack, {path}" },
        new() { Id = "a1e0b4c2-1002-4d8e-9a11-000000000002", Text = "ack. {hops}, {snr}" },
        new() { Id = "a1e0b4c2-1003-4d8e-9a11-000000000003", Text = "{sender} heard via {lastHop}" },
        new() { Id = "a1e0b4c2-1004-4d8e-9a11-000000000004", IsMessage = true, Text = "test" },
    ];
}

/// <summary>What the variables stand for. Values that aren't known stay null.</summary>
public sealed record QuickReplyContext
{
    /// <summary>The message replied to; without one, only the general variables work.</summary>
    public bool HasMessage { get; init; }
    public string? Sender { get; init; }
    /// <summary>The repeaters it came through, as hex (null: not known, empty: heard directly).</summary>
    public IReadOnlyList<string>? Hops { get; init; }
    /// <summary>How many repeaters, also when it isn't known which.</summary>
    public int? HopCount { get; init; }
    public string? FirstHopName { get; init; }
    public string? LastHopName { get; init; }
    public double? Snr { get; init; }
    public int? Rssi { get; init; }
    public DateTimeOffset? ReceivedAt { get; init; }
    public int? Arrivals { get; init; }
    public int? BatteryPercent { get; init; }
    public double? BatteryVolts { get; init; }
    public string? Region { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public double? AltitudeMeters { get; init; }
    public bool Metric { get; init; } = true;
    public DateTimeOffset Now { get; init; } = DateTimeOffset.Now;
}

public static class QuickReplyText
{
    private static readonly Dictionary<string, QuickReplyToken> ByName =
        Enum.GetValues<QuickReplyToken>().ToDictionary(t => t.ToString(), t => t, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<QuickReplyToken> TokensFor(bool isMessage) =>
        Enum.GetValues<QuickReplyToken>().Where(t => !isMessage || !NeedsMessage(t)).ToList();

    public static bool NeedsMessage(QuickReplyToken t) => t <= QuickReplyToken.Arrivals;

    /// <summary>"{lastHop}", as typed in a template.</summary>
    public static string Placeholder(QuickReplyToken t)
    {
        var n = t.ToString();
        return "{" + char.ToLowerInvariant(n[0]) + n[1..] + "}";
    }

    public static string Name(QuickReplyToken t) => t switch
    {
        QuickReplyToken.Path => L.T("Path"),
        QuickReplyToken.Sender => L.T("Sender"),
        QuickReplyToken.Hops => L.T("Hops"),
        QuickReplyToken.Snr => L.T("SNR"),
        QuickReplyToken.Rssi => L.T("RSSI"),
        QuickReplyToken.LastHop => L.T("Last hop"),
        QuickReplyToken.LastHopName => L.T("Last hop name"),
        QuickReplyToken.FirstHop => L.T("First hop"),
        QuickReplyToken.FirstHopName => L.T("First hop name"),
        QuickReplyToken.MsgTime => L.T("Message time"),
        QuickReplyToken.Arrivals => L.T("Arrivals"),
        QuickReplyToken.Time => L.T("Time"),
        QuickReplyToken.Utc => L.T("UTC"),
        QuickReplyToken.Date => L.T("Date"),
        QuickReplyToken.Battery => L.T("Battery"),
        QuickReplyToken.Voltage => L.T("Voltage"),
        QuickReplyToken.Region => L.T("Region"),
        QuickReplyToken.Grid => L.T("Grid"),
        QuickReplyToken.Coords => L.T("Coordinates"),
        _ => L.T("Altitude"),
    };

    /// <summary>The template's parts: plain text, or a variable.</summary>
    public static IReadOnlyList<(string? Text, QuickReplyToken? Token)> Parse(string template)
    {
        var parts = new List<(string?, QuickReplyToken?)>();
        var plain = new StringBuilder();
        for (var i = 0; i < template.Length;)
        {
            if (template[i] == '{' && template.IndexOf('}', i) is > 0 and var end && ByName.TryGetValue(template[(i + 1)..end], out var token))
            {
                if (plain.Length > 0) { parts.Add((plain.ToString(), null)); plain.Clear(); }
                parts.Add((null, token));
                i = end + 1;
            }
            else plain.Append(template[i++]);
        }
        if (plain.Length > 0) parts.Add((plain.ToString(), null));
        return parts;
    }

    public static IReadOnlySet<QuickReplyToken> Tokens(string template) => Parse(template).Where(p => p.Token is not null).Select(p => p.Token!.Value).ToHashSet();

    /// <summary>The finished text; null when a variable has no value (<paramref name="missing"/> says which).</summary>
    public static string? Resolve(string template, QuickReplyContext context, QuickReplySettings format, out QuickReplyToken? missing)
    {
        missing = null;
        var sb = new StringBuilder();
        foreach (var (text, token) in Parse(template))
        {
            if (text is not null) { sb.Append(text); continue; }
            if (Value(token!.Value, context, format) is not { } value) { missing = token; return null; }
            sb.Append(value);
        }
        var result = sb.ToString().Trim();
        return result.Length == 0 ? null : result;
    }

    private static string? Value(QuickReplyToken token, QuickReplyContext c, QuickReplySettings f)
    {
        if (NeedsMessage(token) && !c.HasMessage) return null;
        var inv = CultureInfo.InvariantCulture;
        string Hex(string hop) => f.UppercaseHex ? hop.ToUpperInvariant() : hop.ToLowerInvariant();
        string? Named(string? name, string? hop) => hop is null ? null : string.IsNullOrWhiteSpace(name) ? Hex(hop) : name.Trim();
        string Clock(DateTimeOffset t) => t.ToString("HH:mm", inv);
        switch (token)
        {
            case QuickReplyToken.Path:
                return c.Hops is null ? null : c.Hops.Count == 0 ? (f.ZeroHopAsNumber ? "0-hop" : "direct")
                    : string.Join(f.Separator switch { HopSeparator.Arrow => " → ", HopSeparator.Space => " ", _ => "," }, c.Hops.Select(Hex));
            // Sent over the mesh, so always in English.
            case QuickReplyToken.Hops: return (c.Hops?.Count ?? c.HopCount) switch { null => null, 1 => "1 hop", var h => $"{h} hops" };
            case QuickReplyToken.FirstHop: return c.Hops?.FirstOrDefault() is { } first ? Hex(first) : null;
            case QuickReplyToken.LastHop: return c.Hops?.LastOrDefault() is { } last ? Hex(last) : null;
            case QuickReplyToken.FirstHopName: return Named(c.FirstHopName, c.Hops?.FirstOrDefault());
            case QuickReplyToken.LastHopName: return Named(c.LastHopName, c.Hops?.LastOrDefault());
            case QuickReplyToken.Sender: return string.IsNullOrWhiteSpace(c.Sender) ? null : MentionUtilities.CreateMention(c.Sender.Trim());
            case QuickReplyToken.Snr:
                if (c.Snr is not { } snr) return null;
                var rounded = Math.Round(snr, 1, MidpointRounding.AwayFromZero);
                return (rounded > 0 ? "+" : "") + (rounded == 0 ? 0 : rounded).ToString("0.0", inv) + " dB";
            case QuickReplyToken.Rssi: return c.Rssi is { } rssi ? $"{rssi.ToString(inv)} dBm" : null;
            case QuickReplyToken.MsgTime: return c.ReceivedAt is { } at ? Clock(at.ToOffset(c.Now.Offset)) : null;
            case QuickReplyToken.Arrivals: return c.Arrivals is > 0 and var n ? n.ToString(inv) : null;
            case QuickReplyToken.Time: return Clock(c.Now);
            case QuickReplyToken.Utc: return Clock(c.Now.ToUniversalTime()) + "Z";
            case QuickReplyToken.Date: return c.Now.ToString("yyyy-MM-dd", inv);
            case QuickReplyToken.Battery: return c.BatteryPercent is { } percent ? $"{percent}%" : null;
            case QuickReplyToken.Voltage: return c.BatteryVolts is { } volts ? volts.ToString("0.00", inv) + "V" : null;
            case QuickReplyToken.Region: return string.IsNullOrWhiteSpace(c.Region) ? null : c.Region.Trim();
            case QuickReplyToken.Grid: return c is { Latitude: { } la, Longitude: { } lo } ? MaidenheadLocator.Encode(la, lo) : null;
            case QuickReplyToken.Coords:
                return c is { Latitude: { } lat, Longitude: { } lon } && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180
                    ? string.Create(inv, $"{lat:0.000000}, {lon:0.000000}") : null;
            case QuickReplyToken.Altitude:
                return c.AltitudeMeters is not { } m || !double.IsFinite(m) ? null
                    : c.Metric ? $"{Math.Round(m, MidpointRounding.AwayFromZero).ToString("0", inv)} m" : $"{Math.Round(m / 0.3048, MidpointRounding.AwayFromZero).ToString("0", inv)} ft";
            default: return null;
        }
    }

    /// <summary>Why a quick message can't be used now.</summary>
    public static string Unavailable(QuickReplyToken? missing, bool connected) => missing switch
    {
        QuickReplyToken.Battery or QuickReplyToken.Voltage => connected ? L.T("Battery level unavailable") : L.T("Connect a radio to use this message"),
        QuickReplyToken.Region => L.T("No active region"),
        QuickReplyToken.Grid or QuickReplyToken.Coords => L.T("Location unavailable"),
        QuickReplyToken.Altitude => L.T("Altitude unavailable"),
        { } t when NeedsMessage(t) => L.T("Only available when replying to a message"),
        _ => "",
    };
}
