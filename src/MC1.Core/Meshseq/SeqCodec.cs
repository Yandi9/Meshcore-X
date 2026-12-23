using System.Text;
using MC1.Core.Mcoimg;

namespace MC1.Core.Meshseq;

/// <summary>What a chat bubble shows of a tune.</summary>
public sealed record SeqSummary(string CanonicalText, int PayloadBytes, double DurationSeconds, bool IsPlayable, int Bpm, string Meter,
    int VoiceCount, bool HasDrums, bool LoopByDefault, string? Message, float[] Waveform)
{
    public string DurationText => $"{(int)Math.Round(DurationSeconds, MidpointRounding.AwayFromZero) / 60}:{(int)Math.Round(DurationSeconds, MidpointRounding.AwayFromZero) % 60:00}";
}

/// <summary>A tune inside a message: where its text is, and the decoded song.</summary>
public sealed record SeqMatch(int Start, int End, string CanonicalText, byte[] Payload, SeqSong Song)
{
    public SeqSummary Summary() => SeqWaveformBars.Summarize(Song, Payload.Length, CanonicalText);
}

/// <summary>A message with tunes in it: the tunes, and the words around them (empty when it's only a tune).</summary>
public sealed record SeqMessage(IReadOnlyList<SeqMatch> Matches, string Prose)
{
    public bool IsOnlyTunes => Prose.Length == 0;
}

/// <summary>
/// meshseq: music in one packet, as "sq1:…" text or a channel datagram (https://github.com/gurton-thego/meshseq).
/// Text that merely starts with "sq1:" but isn't a playable tune stays ordinary text.
/// </summary>
public static class SeqCodec
{
    public const string TextPrefix = "sq1:";
    private const int MaxBodyChars = 240;

    /// <summary>Text that is one pasted tune: its canonical form, bytes and song; or only its length when far too long.</summary>
    internal sealed record Pasted(string CanonicalText, byte[] Payload, SeqSong? Song, int OversizedChars);

    internal static Pasted? ParsePasted(string? text)
    {
        if (text is null || !text.Contains(TextPrefix, StringComparison.Ordinal) || PastedBody(text) is not { } body) return null;
        if (body.Length > MaxBodyChars) return new Pasted("", [], null, body.Length);
        if (RawFromBody(body) is not { } raw || DecodeForChat(raw) is not { } song) return null;
        return new Pasted(TextPrefix + body, raw, song, 0);
    }

    public static bool IsTune(string? text) => ParsePasted(text) is { Song: not null };

    /// <summary>The bytes of a pasted tune's text, checked to be its canonical form but not decoded; null when it isn't one.</summary>
    public static byte[]? RawPayload(string text) => PastedBody(text) is { } body ? RawFromBody(body) : null;

    /// <summary>Decodes a tune for playing (no limit beyond the format's own).</summary>
    public static SeqSong DecodeSong(string text) => SeqDecoder.Decode(RawPayload(text) ?? throw new SeqException());

    private static string? PastedBody(string text)
    {
        var t = SeqText.TrimDropped(text);
        if (!t.StartsWith(TextPrefix, StringComparison.Ordinal)) return null;
        var raw = t[TextPrefix.Length..];
        if (raw.IsEmpty || SeqText.IsSpace(raw[0])) return null;
        var body = SeqText.Clean(raw.ToString());
        return Base91.IsEncodedText(body) ? body : null;
    }

    private static byte[]? RawFromBody(string body)
    {
        var raw = Base91.Decode(body);
        return raw is { Length: > 0 } && Base91.Encode(raw) == body ? raw : null;
    }

    internal static SeqSong? DecodeForChat(byte[] raw)
    {
        try { return SeqDecoder.Decode(raw, SeqDecoder.ChatEventCap); }
        catch (Exception ex) when (ex is SeqException or SeqEventCapException) { return null; }
    }

    // MARK: Tunes in chat messages

    private static bool IsTrailingPunctuation(char c) => c is '.' or ',' or ')' or '!' or '?' or ':' or '"';

    /// <summary>Finds the tunes in a message (words separated by spaces; one punctuation mark may follow a tune).</summary>
    public static IReadOnlyList<SeqMatch> Find(string text)
    {
        if (!text.Contains(TextPrefix, StringComparison.Ordinal)) return [];
        var found = new List<SeqMatch>();
        for (var i = 0; i < text.Length;)
        {
            while (i < text.Length && SeqText.IsSpace(text[i])) i++;
            var start = i;
            while (i < text.Length && !SeqText.IsSpace(text[i])) i++;
            var end = i;
            while (start < end && SeqText.IsInvisible(text[start])) start++;
            if (end - start <= TextPrefix.Length || string.CompareOrdinal(text, start, TextPrefix, 0, TextPrefix.Length) != 0) continue;
            if (Token(text, start, end) is { } match) { found.Add(match); continue; }
            var visible = end;
            while (visible > start + TextPrefix.Length && SeqText.IsInvisible(text[visible - 1])) visible--;
            if (visible - 1 > start + TextPrefix.Length && IsTrailingPunctuation(text[visible - 1]) && Token(text, start, visible - 1) is { } shorter) found.Add(shorter);
        }
        return found;
    }

    private static SeqMatch? Token(string text, int start, int end)
    {
        var body = SeqText.Clean(text[(start + TextPrefix.Length)..end]);
        if (body.Length > MaxBodyChars || !Base91.IsEncodedText(body)) return null;
        return RawFromBody(body) is { } raw && DecodeForChat(raw) is { } song ? new SeqMatch(start, end, TextPrefix + body, raw, song) : null;
    }

    /// <summary>The tunes and the words of a message; null when it has no tune.</summary>
    public static SeqMessage? ParseMessage(string? text)
    {
        if (text is null) return null;
        var matches = Find(text);
        return matches.Count == 0 ? null : new SeqMessage(matches, Prose(text, matches));
    }

    private static string Prose(string text, IReadOnlyList<SeqMatch> matches)
    {
        var rest = new StringBuilder();
        var at = 0;
        foreach (var m in matches) { rest.Append(text, at, m.Start - at); at = m.End; }
        rest.Append(text, at, text.Length - at);
        var o = new StringBuilder();
        var spaced = false;
        foreach (var c in SeqText.TrimDropped(rest.ToString()))
        {
            if (SeqText.IsInvisible(c)) continue;
            var space = SeqText.IsSpace(c) && c is not ('\n' or '\r');
            if (space && spaced) continue;
            o.Append(c);
            spaced = space;
        }
        var prose = SeqText.TrimDropped(o.ToString()).ToString();
        // "sq1:….": the full stop after the only tune isn't a message of its own.
        if (matches.Count == 1 && prose.Length == 1 && IsTrailingPunctuation(prose[0]))
        {
            var end = matches[0].End;
            if (end < text.Length && text[end] == prose[0] && SeqText.TrimDropped(text.AsSpan(end + 1)).IsEmpty) return "";
        }
        return prose;
    }

    /// <summary>A message as one line for the chat list and notifications: tunes read "♪ title".</summary>
    /// <param name="untitled">What a tune without a title is called.</param>
    public static string DisplayText(string text, string untitled)
    {
        if (ParseMessage(text) is not { } m) return text;
        string Name(SeqMatch x) => x.Song.Message is { } t && t.Trim().Length > 0 ? "♪ " + t.Trim() : "♪ " + untitled;
        var o = new StringBuilder();
        var at = 0;
        foreach (var x in m.Matches) { o.Append(text, at, x.Start - at).Append(Name(x)); at = x.End; }
        if (!m.IsOnlyTunes) o.Append(text, at, text.Length - at);
        return SeqText.TrimDropped(o.ToString()).ToString();
    }
}
