using System.Buffers.Binary;
using System.Text;
using MC1.Core.Mcoimg;
using MC1.Core.Meshseq;
using MeshCore;

namespace MC1.Core.Utilities;

/// <summary>A picture or tune that arrived as channel data, as the text it's stored and shown with.</summary>
/// <param name="SendTime">When a tune was sent; pictures don't carry a time.</param>
public sealed record DecodedChannelDatagram(ushort DataType, string SenderName, string Text, uint? SendTime = null);

/// <summary>
/// Channel data packets shared with MeshCore One and MeshCore Open: [name length][sender name][app payload]. They hold a
/// whole picture (MCOimg) or tune (meshseq) in one packet.
/// </summary>
public static class ChannelAppData
{
    public const ushort PictureType = 0x0120;
    public const ushort TuneType = 0x0180;
    public const int MaxSendBytes = PacketBuilder.ChannelDataMaxPayloadBytes;
    /// <summary>Data packets have no time stamp: two equal ones this far apart are still the same one.</summary>
    public const int MatchWindowSeconds = 300;
    internal const int TuneHeaderBytes = 5;
    private const int MaxTuneNameBytes = 64;

    public static bool IsSupported(int? dataType) => dataType is PictureType or TuneType;

    public static byte[] Wrap(string senderName, byte[] appPayload)
    {
        var name = Encoding.UTF8.GetBytes(senderName);
        var w = new McoBitWriter();
        w.VarUint(name.Length);
        return [.. w.ToArray(), .. name, .. appPayload];
    }

    public static int WrappedBytes(int appPayloadBytes, int senderNameBytes)
    {
        var w = new McoBitWriter();
        w.VarUint(senderNameBytes);
        return w.ByteCount + senderNameBytes + appPayloadBytes;
    }

    public static (string SenderName, byte[] AppPayload)? Unwrap(byte[] data)
    {
        long length = 0;
        for (var i = 0; i < 5 && i < data.Length; i++)
        {
            length |= (long)(data[i] & 0x7F) << (7 * i);
            if ((data[i] & 0x80) != 0) continue;
            var at = i + 1;
            if ((i > 0 && data[i] == 0) || length >= data.Length - at) return null;
            try
            {
                var name = new UTF8Encoding(false, true).GetString(data, at, (int)length);
                return (name, data[(at + (int)length)..]);
            }
            catch (DecoderFallbackException) { return null; }
        }
        return null;
    }

    /// <summary>The packet for a picture (upgraded to the channel format when needed).</summary>
    public static byte[] PicturePacket(string text, string senderName) => Wrap(senderName, McoCodec.ChannelAppPayload(text));

    public static byte[] TunePacket(byte[] tune, string senderName, uint sendTime)
    {
        var app = new byte[TuneHeaderBytes + tune.Length];
        app[0] = 0x44;
        BinaryPrimitives.WriteUInt32LittleEndian(app.AsSpan(1), sendTime);
        tune.CopyTo(app, TuneHeaderBytes);
        return Wrap(SeqText.CleanName(senderName), app);
    }

    /// <summary>The picture or tune in a received packet; null for other apps' data and for damaged packets.</summary>
    public static DecodedChannelDatagram? Decode(int dataType, byte[] data)
    {
        if (data.Length > PacketBuilder.ChannelDataMaxReceiveBytes || Unwrap(data) is not { } packet) return null;
        var (name, app) = packet;
        switch (dataType)
        {
            case PictureType when app[0] >> 4 == 1:
                try { return new(PictureType, name, McoCodec.TextFromAppPayload(app)); }
                catch (McoImageException) { return null; }
            case TuneType when app.Length > TuneHeaderBytes && app[0] >> 4 == 4 && (app[0] & 15) == app[TuneHeaderBytes] >> 4
                               && Encoding.UTF8.GetByteCount(name) <= MaxTuneNameBytes:
                var tune = app[TuneHeaderBytes..];
                return SeqCodec.DecodeForChat(tune) is null ? null
                    : new(TuneType, name, SeqCodec.TextPrefix + Base91.Encode(tune), BinaryPrimitives.ReadUInt32LittleEndian(app.AsSpan(1)));
            default: return null;
        }
    }
}

public enum RichDraftState { Sendable, TooLarge, NeedsFirmware, Damaged, Unsupported }

/// <summary>
/// The picture or tune in a message box: whether and how it can be sent, and how much of the packet it takes.
/// </summary>
/// <param name="AsData">Sent as channel data (radio firmware 1.15 and later); otherwise as text.</param>
public sealed record RichDraft(bool IsTune, RichDraftState State, bool AsData, int Bytes, int MaxBytes, McoImageContent? Picture, SeqSummary? Tune)
{
    public bool IsSendable => State == RichDraftState.Sendable;

    /// <param name="supportsData">The radio's firmware sends channel data (null: not known yet).</param>
    public static RichDraft? ForChannel(string text, string senderName, bool? supportsData)
    {
        var nameBytes = Encoding.UTF8.GetByteCount(senderName);
        var maxText = Math.Max(0, Services.MessageService.MaxChannelMessageTotalBytes - Math.Max(1, nameBytes) - 2);
        if (McoCodec.ParsePrefix(text) is { } p)
        {
            if (p.Version is not (3 or 4)) return new(false, RichDraftState.Unsupported, false, 0, 0, null, null);
            if (p.Body.Length > 240)
            {
                if (p.Version == 4 && supportsData == false) return new(false, RichDraftState.NeedsFirmware, true, 0, 0, null, null);
                return p.Version == 3 && supportsData != true
                    ? new(false, RichDraftState.TooLarge, false, Encoding.UTF8.GetByteCount(p.Trimmed), maxText, null, null)
                    : new(false, RichDraftState.TooLarge, true, ChannelAppData.WrappedBytes(p.Body.Length / 2 * 13 / 8 + (p.Version == 4 ? 1 : 0), nameBytes), ChannelAppData.MaxSendBytes, null, null);
            }
            McoImageContent content;
            byte[] raw;
            try { (content, raw) = McoCodec.DecodeForChannel(p.Version, p.Body); }
            catch (McoImageException ex) { return new(false, ex.IsUnsupported ? RichDraftState.Unsupported : RichDraftState.Damaged, false, 0, 0, null, null); }
            if (p.Version == 4)
                return supportsData == false
                    ? new(false, RichDraftState.NeedsFirmware, true, 0, 0, content, null)
                    : Sized(false, true, ChannelAppData.WrappedBytes(raw.Length, nameBytes), ChannelAppData.MaxSendBytes, content, null);
            return supportsData == true
                ? Sized(false, true, ChannelAppData.WrappedBytes(McoCodec.ChannelAppPayload(p.Trimmed).Length, nameBytes), ChannelAppData.MaxSendBytes, content, null)
                : Sized(false, false, Encoding.UTF8.GetByteCount(p.Trimmed), maxText, content, null);
        }
        if (SeqCodec.ParsePasted(text) is not { } tune) return null;
        var tuneName = Encoding.UTF8.GetByteCount(SeqText.CleanName(senderName));
        if (tune.Song is null)
        {
            var least = ChannelAppData.WrappedBytes(tune.OversizedChars / 2 * 13 / 8 + ChannelAppData.TuneHeaderBytes, tuneName);
            return supportsData == false && least <= ChannelAppData.MaxSendBytes
                ? new(true, RichDraftState.NeedsFirmware, true, 0, 0, null, null)
                : new(true, RichDraftState.TooLarge, true, least, ChannelAppData.MaxSendBytes, null, null);
        }
        var summary = SeqWaveformBars.Summarize(tune.Song, tune.Payload.Length, tune.CanonicalText);
        if (supportsData == false)
        {
            var bytes = tune.CanonicalText.Length;
            return bytes <= maxText
                ? new(true, RichDraftState.Sendable, false, bytes, maxText, null, summary)
                : new(true, RichDraftState.NeedsFirmware, true, 0, 0, null, summary);
        }
        return Sized(true, true, ChannelAppData.WrappedBytes(ChannelAppData.TuneHeaderBytes + tune.Payload.Length, tuneName), ChannelAppData.MaxSendBytes, null, summary);
    }

    /// <summary>A direct message or room post carries pictures and tunes as text.</summary>
    public static RichDraft? ForText(string text, int maxBytes)
    {
        if (McoCodec.Content(text) is { } content)
            return content switch
            {
                McoImageContent.Unsupported => new(false, RichDraftState.Unsupported, false, 0, 0, null, null),
                McoImageContent.Damaged => new(false, RichDraftState.Damaged, false, 0, 0, null, null),
                _ => Sized(false, false, Encoding.UTF8.GetByteCount(text.Trim()), maxBytes, content, null),
            };
        if (SeqCodec.ParsePasted(text) is not { } tune) return null;
        return tune.Song is null
            ? new(true, RichDraftState.TooLarge, false, tune.OversizedChars + SeqCodec.TextPrefix.Length, maxBytes, null, null)
            : Sized(true, false, tune.CanonicalText.Length, maxBytes, null, SeqWaveformBars.Summarize(tune.Song, tune.Payload.Length, tune.CanonicalText));
    }

    private static RichDraft Sized(bool tune, bool asData, int bytes, int max, McoImageContent? picture, SeqSummary? summary) =>
        new(tune, bytes <= max ? RichDraftState.Sendable : RichDraftState.TooLarge, asData, bytes, max, picture, summary);
}

/// <summary>Recognises repeats of a data packet (pictures carry no time, so equal ones count as one only for a minute).</summary>
internal sealed class DatagramRepeats
{
    private const int Capacity = 128;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    private readonly List<(string Key, DateTime At)> _seen = [];

    public bool Admit(string radioId, ChannelDatagram d, DateTime now)
    {
        var key = $"{radioId}/{d.ChannelIndex}/{d.DataType}/{Convert.ToHexString(d.Data)}";
        lock (_seen)
        {
            _seen.RemoveAll(e => now - e.At >= Lifetime);
            if (_seen.Any(e => e.Key == key)) return false;
            if (_seen.Count == Capacity) _seen.RemoveAt(0);
            _seen.Add((key, now));
            return true;
        }
    }
}

/// <summary>One line of plain text for a message: what chat lists, notifications and replies show.</summary>
public static class MessagePreview
{
    public static string Text(string text)
    {
        if (McoCodec.Content(text) is { } c)
            return c switch
            {
                McoImageContent.Unsupported => L.T("Unsupported image format"),
                McoImageContent.Damaged => L.T("Damaged image"),
                _ => L.T("Pixel drawing"),
            };
        if (text.Contains(SeqCodec.TextPrefix, StringComparison.OrdinalIgnoreCase)) text = SeqCodec.DisplayText(text, L.T("Music sequence"));
        return Mecp.MecpCatalog.DisplayText(text);
    }
}
