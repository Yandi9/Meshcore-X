using System.Text;

namespace MC1.Core.Meshseq;

/// <summary>Text rules of the meshseq format: what may surround a tune in a message, and how titles and names are cleaned.</summary>
internal static class SeqText
{
    public static bool IsSpace(char c) => c is ' ' or '\u0085' or '\u00A0' or '\u1680' or '\u2028' or '\u2029' or '\u202F' or '\u205F' or '\u3000'
        or (>= '\t' and <= '\r') or (>= '\u2000' and <= '\u200A');

    public static bool IsInvisible(char c) => c is '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\uFEFF' or (>= '\u001C' and <= '\u001F');
    public static bool IsDropped(char c) => IsSpace(c) || IsInvisible(c);
    private static bool IsQuote(char c) => c is '\u201C' or '\u201D' or '\u201E' or '\u201F' or '\u2033' or '\u02BA';

    /// <summary>Undoes what phones do to a pasted tune: curly quotes, an ellipsis, and stray spaces.</summary>
    public static string Clean(string text)
    {
        var o = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (IsQuote(c)) o.Append('"');
            else if (c == '\u2026') o.Append("...");
            else if (!IsDropped(c)) o.Append(c);
        }
        return o.ToString();
    }

    public static string? CleanMessage(byte[] bytes) => CleanScalars(Encoding.UTF8.GetString(bytes), 40);
    public static string CleanName(string name) => CleanScalars(name, 32) ?? "";

    private static bool IsControl(int v) => v is 0x061C or 0x200E or 0x200F or 0xFEFF or <= 0x1F or (>= 0x7F and <= 0x9F) or (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069);
    private static bool IsEdge(int v) => v is 0x20 or 0xA0 or 0x1680 or 0x202F or 0x205F or 0x3000 or (>= 0x2000 and <= 0x200A);

    private static string? CleanScalars(string text, int max)
    {
        var o = new List<Rune>();
        var pending = false;
        foreach (var r in text.EnumerateRunes())
        {
            var v = r.Value;
            if (v is 0x20 or 0x2028 or 0x2029 or (>= 9 and <= 13)) { pending |= o.Count > 0; continue; }
            if (IsControl(v)) continue;
            if (pending) o.Add(new Rune(' '));
            pending = false;
            o.Add(r);
        }
        void Trim()
        {
            while (o.Count > 0 && IsEdge(o[0].Value)) o.RemoveAt(0);
            while (o.Count > 0 && IsEdge(o[^1].Value)) o.RemoveAt(o.Count - 1);
        }
        Trim();
        if (o.Count > max) o.RemoveRange(max, o.Count - max);
        Trim();
        return o.Count == 0 ? null : string.Concat(o.Select(r => r.ToString()));
    }

    public static ReadOnlySpan<char> TrimDropped(ReadOnlySpan<char> s)
    {
        while (s.Length > 0 && IsDropped(s[0])) s = s[1..];
        while (s.Length > 0 && IsDropped(s[^1])) s = s[..^1];
        return s;
    }
}
