using System.Globalization;
using MC1.Core.Models;
using MeshCore;

namespace MC1.Core.Services;

public enum RxRouteFilter { All, Flood, Direct }

public enum RxDecryptFilter { All, Decrypted, Failed }

/// <summary>Which packets the RX log shows. Kept in the settings.</summary>
public sealed class RxLogFilterSettings
{
    public RxRouteFilter Route { get; set; }
    public RxDecryptFilter Decrypt { get; set; }
    /// <summary>Packet types that are hidden (<see cref="PayloadType"/> values).</summary>
    public List<int> HiddenTypes { get; set; } = [];
    /// <summary>One row per packet, however many copies of it were heard.</summary>
    public bool GroupDuplicates { get; set; }

    public bool HidesPackets() => Route != RxRouteFilter.All || Decrypt != RxDecryptFilter.All || HiddenTypes.Count > 0;

    public bool Matches(RxLogRecord r)
    {
        if (HiddenTypes.Contains((int)r.Payload)) return false;
        if (Route != RxRouteFilter.All && r.Route.IsFlood() != (Route == RxRouteFilter.Flood)) return false;
        return Decrypt switch
        {
            RxDecryptFilter.Decrypted => r.Decrypt == DecryptStatus.Success,
            RxDecryptFilter.Failed => r.Decrypt is not (DecryptStatus.Success or DecryptStatus.NotApplicable or DecryptStatus.Pending),
            _ => true,
        };
    }
}

/// <summary>
/// Searches the RX log: message text, channel, sender and packet type by their words; packets by their hash; and nodes by name
/// or the start of their key ("A1", "a1b2") anywhere in the path, as sender or as recipient.
/// </summary>
public sealed class RxLogSearch
{
    private readonly string _text;
    private readonly byte[]? _hex;
    private readonly int _nibble = -1;
    private readonly HashSet<string> _named = [];

    public RxLogSearch(string text, IEnumerable<ContactRecord> contacts)
    {
        _text = text.Trim();
        if (_text.Length == 0) return;
        if (_text.All(char.IsAsciiHexDigit))
        {
            _hex = Convert.FromHexString(_text[..(_text.Length / 2 * 2)]);
            if (_text.Length % 2 == 1) _nibble = int.Parse(_text[^1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }
        foreach (var c in contacts)
            if (Contains(c.DisplayName) && c.PublicKey.Length >= 4)
                for (var n = 1; n <= 4; n++) _named.Add(Convert.ToHexString(c.PublicKey, 0, n));
    }

    public bool IsEmpty => _text.Length == 0;

    private bool Contains(string? s) => s is not null && CultureInfo.InvariantCulture.CompareInfo.IndexOf(s, _text, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    public bool Matches(RxLogRecord r)
    {
        if (IsEmpty) return true;
        if (r.PacketHash.StartsWith(_text, StringComparison.OrdinalIgnoreCase)) return true;
        if (Contains(r.DecodedText) || Contains(r.ChannelName) || Contains(r.FromContactName) || Contains(r.Payload.DisplayName())) return true;
        return (_hex is not null || _named.Count > 0) && Nodes(r).Any(IsNode);
    }

    private bool IsNode(byte[] key)
    {
        if (_hex is not null && key.Length >= _hex.Length + (_nibble >= 0 ? 1 : 0) && key.AsSpan(0, _hex.Length).SequenceEqual(_hex)
            && (_nibble < 0 || key[_hex.Length] >> 4 == _nibble)) return true;
        return _named.Contains(Convert.ToHexString(key, 0, Math.Min(4, key.Length)));
    }

    /// <summary>The name in an advert packet; null when it has none.</summary>
    public static string? AdvertName(RxLogRecord r)
    {
        var p = r.PacketPayload;
        // Key, time and signature come first; then flags saying which fields follow.
        if (r.Payload != PayloadType.Advert || p.Length <= 101 || (p[100] & 0x80) == 0) return null;
        var at = 101 + ((p[100] & 0x10) != 0 ? 8 : 0) + ((p[100] & 0x20) != 0 ? 2 : 0) + ((p[100] & 0x40) != 0 ? 2 : 0);
        if (at >= p.Length) return null;
        var name = System.Text.Encoding.UTF8.GetString(p, at, p.Length - at).TrimEnd('\0').Trim();
        return name.Length == 0 ? null : name;
    }

    /// <summary>The nodes a packet names: its path, and who sent it to whom.</summary>
    public static IEnumerable<byte[]> Nodes(RxLogRecord r)
    {
        // A trace carries signal values where other packets have their path.
        if (r.Payload != PayloadType.Trace)
        {
            var size = Math.Max(1, r.HashSize);
            for (var i = 0; i + size <= r.PathNodes.Length; i += size) yield return r.PathNodes[i..(i + size)];
        }
        var p = r.PacketPayload;
        switch (r.Payload)
        {
            case PayloadType.Request or PayloadType.Response or PayloadType.TextMessage or PayloadType.Path when p.Length >= 2:
                yield return [p[1]];
                yield return [p[0]];
                break;
            case PayloadType.Advert when p.Length >= 32: yield return p[..32]; break;
            case PayloadType.AnonRequest when p.Length >= 33:
                yield return p[1..33];
                yield return [p[0]];
                break;
        }
    }
}
