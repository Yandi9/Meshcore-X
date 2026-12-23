namespace MC1.Core.Mcoimg;

/// <summary>
/// MCOimg text ("im3:…" pixel images, "im4:…" drawings) to pictures and back. Pictures fit in one packet; other apps that
/// don't know the format show the text.
/// </summary>
public static class McoCodec
{
    internal const byte V3Subtype = 0x13;
    internal const byte V4Subtype = 0x14;

    internal readonly record struct Prefix(string Trimmed, int Version, string Body);

    internal static Prefix? ParsePrefix(string? text)
    {
        if (text is null || text.Length < 5 || !text.Contains("im", StringComparison.Ordinal)) return null;
        var t = text.Trim();
        if (!t.StartsWith("im", StringComparison.Ordinal)) return null;
        var colon = t.IndexOf(':');
        if (colon is < 3 or > 4) return null;
        var version = 0;
        for (var i = 2; i < colon; i++)
        {
            if (t[i] is < '0' or > '9') return null;
            version = version * 10 + (t[i] - '0');
        }
        if (version > 15) return null;
        var body = t[(colon + 1)..];
        return Base91.IsEncodedText(body) ? new Prefix(t, version, body) : null;
    }

    public static bool IsImageText(string? text) => ParsePrefix(text) is not null;

    /// <summary>"im4:" text, which channels send as a datagram ("im3:" goes out as ordinary text).</summary>
    public static bool IsChannelDataText(string? text) => ParsePrefix(text) is { Version: 4 };

    /// <summary>The picture in a message; null when the message isn't an MCOimg.</summary>
    public static McoImageContent? Content(string? text)
    {
        if (ParsePrefix(text) is not { } p) return null;
        if (p.Version is not (3 or 4)) return new McoImageContent.Unsupported();
        try { return DecodeForChannel(p.Version, p.Body).Content; }
        catch (McoImageException ex) { return ex.IsUnsupported ? new McoImageContent.Unsupported() : new McoImageContent.Damaged(); }
    }

    internal static (McoImageContent Content, byte[] RawPayload) DecodeForChannel(int version, string body)
    {
        if (version is not (3 or 4)) throw McoImageException.Unsupported();
        var payload = AppPayload(version, body);
        return version == 3
            ? (new McoImageContent.Raster(McoV3.DecodeBody(payload[1..])), payload)
            : (new McoImageContent.Document(McoV4.DecodeBody(payload[1..])), payload);
    }

    /// <summary>The message text of a binary app payload (from a channel datagram, or a drawing made here).</summary>
    public static string TextFromAppPayload(byte[] payload)
    {
        if (payload.Length == 0 || payload[0] >> 4 != 1) throw McoImageException.Damaged();
        return $"im{payload[0] & 0x0F}:" + Base91.Encode(payload[0] == V4Subtype ? payload.AsSpan(1) : payload);
    }

    public static byte[] AppPayloadFromText(string text) =>
        ParsePrefix(text) is { } p ? AppPayload(p.Version, p.Body) : throw McoImageException.Damaged();

    private static byte[] AppPayload(int version, string body)
    {
        var decoded = Base91.Decode(body);
        if (decoded is not { Length: > 0 }) throw McoImageException.Damaged();
        if (version == 4) return [V4Subtype, .. decoded];
        return decoded[0] == (0x10 | version) ? decoded : throw McoImageException.Damaged();
    }

    /// <summary>The same picture with another nonce, so sending it again isn't dropped as a repeat.</summary>
    public static string RefreshNonce(string text)
    {
        var payload = AppPayloadFromText(text);
        if (payload.Length < 2) throw McoImageException.Damaged();
        var previous = payload[1];
        payload[1] = (byte)Random.Shared.Next(256);
        if (payload[1] == previous) payload[1]++;
        return TextFromAppPayload(payload);
    }

    /// <summary>What a channel datagram carries: version 3 pixel images are wrapped into a version 4 drawing.</summary>
    public static byte[] ChannelAppPayload(string text)
    {
        var payload = AppPayloadFromText(text);
        switch (payload[0])
        {
            case V3Subtype: return [V4Subtype, .. McoV4.WrapV3Body(payload[1..])];
            case V4Subtype:
                McoV4.DecodeBody(payload[1..]);
                return payload;
            default: throw McoImageException.Unsupported();
        }
    }

    /// <summary>The text of a pixel drawing made in the app: "im4:" for a channel datagram, "im3:" otherwise.</summary>
    public static string EncodeDrawing(McoRaster image, bool asChannelData)
    {
        var body = McoV3.Encode(image, (byte)Random.Shared.Next(256));
        return TextFromAppPayload(asChannelData ? [V4Subtype, .. McoV4.WrapV3Body(body)] : [V3Subtype, .. body]);
    }
}
