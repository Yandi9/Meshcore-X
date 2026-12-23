using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MC1.Core.Mecp;

/// <summary>
/// A decoded MECP (Mesh Emergency Communication Protocol) message: <c>MECP/&lt;severity&gt;/&lt;codes…&gt; [free text]</c>.
/// Port of Swift <c>MECPMessage</c>/<c>MECPDecode</c> (MeshCore One).
/// </summary>
public sealed record MecpMessage(MecpSeverity Severity, IReadOnlyList<string> Codes, string? FreeText)
{
    /// <summary>UTF-8 budget a sender keeps to; decoding does not reject a longer string.</summary>
    public const int MaxUtf8Bytes = 200;

    internal MecpDecode.Extraction Extracted => MecpDecode.Extract(FreeText, Codes);
    public int? PersonCount => Extracted.PersonCount;
    public string? TimestampHhmm => Extracted.TimestampHhmm;
    public int? Eta => Extracted.Eta;
    public string? DisplayTail => Extracted.DisplayTail;
}

public enum MecpSeverity { Mayday = 0, Urgent = 1, Safety = 2, Routine = 3 }

/// <summary>The MECP wire grammar (MeshCore One 1.9). A string that doesn't match decodes to null.</summary>
public static partial class MecpDecode
{
    internal const string EtaCode = "R03";
    private const string NoBreak = @"[^\n\f\r\u0085\u2028\u2029]";
    private const string NoSpace = @"[^ \t\n\f\r\u0085\u2028\u2029]";

    [GeneratedRegex(@"\AMECP/([0-3])/([A-Z][0-9]{2}(?: [A-Z][0-9]{2})*)(?: (" + NoSpace + "(?:" + NoBreak + "*" + NoSpace + @")?))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex MessageRegex();

    [GeneratedRegex("0*([1-9][0-9]*) ?[Pp][Aa][Xx]", RegexOptions.CultureInvariant)]
    private static partial Regex PaxRegex();

    [GeneratedRegex("@(2[0-3]|[01][0-9]|[0-9]):?([0-5][0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex TimeRegex();

    [GeneratedRegex(@"\A[a-z][a-z0-9-]{0,31}", RegexOptions.CultureInvariant)]
    private static partial Regex AppRegex();

    [GeneratedRegex("(?:[Ee][Tt][Aa] ?)?([0-9]+) ?[Hh] ?([0-9]+) ?[Mm][Ii][Nn]", RegexOptions.CultureInvariant)]
    private static partial Regex HoursMinutesRegex();

    [GeneratedRegex("(?:[Ee][Tt][Aa] ?)?([0-9]+) ?[Hh]", RegexOptions.CultureInvariant)]
    private static partial Regex HoursRegex();

    [GeneratedRegex("(?:[Ee][Tt][Aa] ?)?([0-9]+) ?[Mm][Ii][Nn]", RegexOptions.CultureInvariant)]
    private static partial Regex MinutesRegex();

    [GeneratedRegex("(?:[Ee][Tt][Aa] ?)?([0-9]+) ?[Dd]", RegexOptions.CultureInvariant)]
    private static partial Regex DaysRegex();

    [GeneratedRegex(@"\A(?:[Ee][Tt][Aa] ?)?([0-9]+)", RegexOptions.CultureInvariant)]
    private static partial Regex BareDurationRegex();

    public static MecpMessage? Decode(string? input)
    {
        if (input is null || !input.StartsWith("MECP/", StringComparison.Ordinal)) return null;
        if (input.EndsWith('\n')) input = input[..^1];
        if (input.EndsWith('\r')) input = input[..^1];
        if (input.EndsWith(' ') || input.EndsWith('\t')) return null;
        var m = MessageRegex().Match(input);
        return m.Success
            ? new MecpMessage((MecpSeverity)(m.Groups[1].Value[0] - '0'), m.Groups[2].Value.Split(' '), m.Groups[3].Success ? m.Groups[3].Value : null)
            : null;
    }

    internal readonly record struct Extraction(int? PersonCount, string? TimestampHhmm, int? Eta, string? DisplayTail);

    /// <summary>
    /// Finds the app's name, the time, the number of people and (for R03) the arrival time in the free text, in that order: a
    /// later one doesn't use characters an earlier one took. The rest, with the app's name, stays as text.
    /// </summary>
    internal static Extraction Extract(string? text, IReadOnlyList<string> codes)
    {
        if (text is null) return default;
        var taken = new List<(int Start, int End)>();
        var removed = new List<(int Start, int End)>();
        bool Free(Group m) => taken.All(t => m.Index >= t.End || m.Index + m.Length <= t.Start);
        void Take(Group m) { taken.Add((m.Index, m.Index + m.Length)); removed.Add(taken[^1]); }

        if (codes.Any(c => c[0] == 'U') && AppRegex().Match(text) is { Success: true } app && IsBounded(app, text)) taken.Add((0, app.Length));

        string? clock = null;
        for (var m = TimeRegex().Match(text); m.Success; m = m.NextMatch())
            if (IsBounded(m, text) && Free(m))
            {
                clock = m.Groups[1].Value.PadLeft(2, '0') + m.Groups[2].Value;
                Take(m);
                break;
            }

        int? pax = null;
        for (var m = PaxRegex().Match(text); m.Success; m = m.NextMatch())
        {
            var digits = text[m.Index..(m.Groups[1].Index + m.Groups[1].Length)];
            if (!IsBounded(m, text) || !Free(m) || IsFraction(m.Index, text) || IsClockMinutes(digits, m.Index, text)) continue;
            if (int.TryParse(m.Groups[1].Value, out var count)) { pax = count; Take(m); }
            break;
        }

        int? eta = null;
        if (codes.Contains(EtaCode) && Duration(text, Free) is { } d) { eta = d.Minutes; Take(d.Match); }

        if (removed.Count == 0) return new Extraction(pax, clock, eta, string.IsNullOrWhiteSpace(text) ? null : text);
        foreach (var (start, end) in removed.OrderByDescending(r => r.Start)) text = text.Remove(start, end - start);
        var rest = string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim();
        return new Extraction(pax, clock, eta, rest.Length == 0 ? null : rest);
    }

    private static (int Minutes, Match Match)? Duration(string text, Func<Group, bool> free)
    {
        (int Minutes, Match Match)? best = null;
        foreach (var (regex, unit) in new[] { (HoursMinutesRegex(), 60), (HoursRegex(), 60), (MinutesRegex(), 1), (DaysRegex(), 1440) })
        {
            var at = 0;
            while (at <= text.Length && regex.Match(text, at) is { Success: true } m)
            {
                if (!IsBounded(m, text)) { at = m.Index + 1; continue; }
                var number = m.Groups[1];
                if (free(m) && !IsFraction(number.Index, text) && !IsClockMinutes(number.Value, number.Index, text)
                    && long.TryParse(number.Value, out var count) && count <= int.MaxValue
                    && (m.Groups.Count < 3 || int.TryParse(m.Groups[2].Value, out _))
                    && count * unit + (m.Groups.Count < 3 ? 0 : int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)) is > 0 and <= int.MaxValue and var total)
                {
                    if (best is null || m.Index < best.Value.Match.Index) best = ((int)total, m);
                    break;
                }
                at = m.Index + m.Length;
            }
        }
        if (best is not null) return best;
        // A number alone at the start counts as minutes.
        return BareDurationRegex().Match(text) is { Success: true } bare && free(bare) && !StartsFractionOrClock(bare.Length, text) && IsBounded(bare, text)
            && !IsClockMinutes(bare.Groups[1].Value, bare.Groups[1].Index, text) && int.TryParse(bare.Groups[1].Value, out var minutes) && minutes > 0
            ? (minutes, bare) : null;
    }

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    /// <summary>The number is what follows a decimal point ("1.5 h").</summary>
    private static bool IsFraction(int start, string text) => start > 1 && text[start - 1] is '.' or ',' && start > 1 && IsDigit(text[start - 2]);

    /// <summary>The number is the minutes of a time ("10:30 min").</summary>
    private static bool IsClockMinutes(string digits, int start, string text)
    {
        if (digits.Length != 2 || digits[0] is < '0' or > '5' || start < 2 || text[start - 1] != ':' || !IsDigit(text[start - 2])) return false;
        var hour = start - 2;
        if (hour > 0 && IsDigit(text[hour - 1])) hour--;
        return (hour == 0 || !IsDigit(text[hour - 1])) && int.Parse(text.AsSpan(hour, start - 1 - hour), NumberStyles.None, CultureInfo.InvariantCulture) <= 23;
    }

    private static bool StartsFractionOrClock(int end, string text) =>
        end + 1 < text.Length && (text[end] is '.' or ',' && IsDigit(text[end + 1])
            || text[end] == ':' && end + 2 < text.Length && text[end + 1] is >= '0' and <= '5' && IsDigit(text[end + 2]));

    private static bool IsBounded(Group m, string text) =>
        (m.Index == 0 || IsBoundary(text[m.Index - 1])) && (m.Index + m.Length == text.Length || IsBoundary(text[m.Index + m.Length]));

    private static bool IsBoundary(char c) => c is '\t' or '\n' or '\f' or '\r' or ' '
        or '!' or '"' or '\'' or '(' or ')' or ',' or '.' or ':' or ';' or '?' or '[' or ']' or '{' or '}'
        or '\u00A0' or '\u1680' or (>= '\u2000' and <= '\u200A') or '\u202F' or '\u205F' or '\u3000'
        or '\u060C' or '\u061B' or '\u061F' or '\u06D4'
        or '\u00AB' or '\u00BB' or '\u2013' or '\u2014' or (>= '\u2018' and <= '\u201D') or '\u2026'
        or '\u3001' or '\u3002' or (>= '\u300C' and <= '\u3011')
        or '\uFF01' or '\uFF08' or '\uFF09' or '\uFF0C' or '\uFF0E' or '\uFF1A' or '\uFF1B' or '\uFF1F';
}

/// <summary>
/// Reads a decoded MECP message as phrases in the app's language, from the MECP language packs (CC BY 4.0, see
/// licenses/MECP-LANGUAGES-CC-BY-4.0.txt). Port of Swift <c>MECPCatalog</c>.
/// </summary>
public static class MecpCatalog
{
    private const string EnglishStem = "en";
    private const string ShelterCode = "H07";
    private static readonly string[] Stems = ["en", "de", "es", "fr", "it", "nl", "pl", "pt"];
    private static readonly ConcurrentDictionary<string, LanguagePack?> Packs = new();

    private sealed record LanguagePack(Dictionary<string, string> Severity, Dictionary<string, string> Codes, string? UnknownCode);

    /// <summary>The reading, one part per line, or null when <paramref name="text"/> isn't MECP.</summary>
    public static string? Reading(string? text, string? language = null) =>
        Lines(text, language) is { } lines ? string.Join('\n', lines) : null;

    /// <summary>The reading on one line (chat list, notifications), or the text itself when it isn't MECP.</summary>
    public static string DisplayText(string text, string? language = null) =>
        Lines(text, language) is { } lines ? string.Join(' ', lines) : text;

    public static bool IsMecp(string? text) => MecpDecode.Decode(text) is not null;

    private static IReadOnlyList<string>? Lines(string? text, string? language)
    {
        if (MecpDecode.Decode(text) is not { } message) return null;
        if (Pack(EnglishStem) is not { } english) return null;
        var stem = StemFor(language ?? L.Code);
        var pack = Pack(stem) ?? english;
        var parts = new List<string>();
        var sevKey = ((int)message.Severity).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if ((pack.Severity.GetValueOrDefault(sevKey) ?? english.Severity.GetValueOrDefault(sevKey)) is { Length: > 0 } label) parts.Add(label);
        foreach (var code in message.Codes) parts.Add(Phrase(code, message, pack, english));
        if (message.PersonCount is { } count) parts.Add(L.Plural(count, "{0} person", "{0} people"));
        if (message.TimestampHhmm is { } hhmm) parts.Add($"{hhmm[..2]}:{hhmm[2..]}");
        if (message.DisplayTail is { } tail) parts.Add(tail);
        return parts.Count == 0 ? null : parts;
    }

    private static string Phrase(string code, MecpMessage message, LanguagePack pack, LanguagePack english)
    {
        if ((pack.Codes.GetValueOrDefault(code) ?? english.Codes.GetValueOrDefault(code)) is { } template)
        {
            if (code == MecpDecode.EtaCode && message.Eta is { } eta && ReplaceBracket(template, _ => DurationText(eta)) is { } withEta) return withEta;
            if (code == ShelterCode && message.PersonCount is { } n && ReplaceBracket(template, _ => n.ToString(System.Globalization.CultureInfo.InvariantCulture)) is { } withCount) return withCount;
            return template;
        }
        return $"{code}: {pack.UnknownCode ?? english.UnknownCode ?? "Unknown code"}";
    }

    /// <summary>"1 day, 2 hours, 30 minutes".</summary>
    private static string DurationText(int minutes) => string.Join(", ", new[]
    {
        minutes >= 1440 ? L.Plural(minutes / 1440, "{0} day", "{0} days") : null,
        minutes % 1440 >= 60 ? L.Plural(minutes % 1440 / 60, "{0} hour", "{0} hours") : null,
        minutes % 60 > 0 ? L.Plural(minutes % 60, "{0} minute", "{0} minutes") : null,
    }.Where(p => p is not null));

    private static string? ReplaceBracket(string template, Func<string, string> replacement)
    {
        var open = template.IndexOf('[');
        if (open < 0) return null;
        var close = template.IndexOf(']', open + 1);
        if (close < 0) return null;
        var inner = template[(open + 1)..close];
        return template[..open] + replacement(inner) + template[(close + 1)..];
    }

    private static string StemFor(string language)
    {
        var stem = language.Replace('_', '-').Split('-')[0].ToLowerInvariant();
        return Stems.Contains(stem) ? stem : EnglishStem;
    }

    private static LanguagePack? Pack(string stem) => Packs.GetOrAdd(stem, Load);

    private static LanguagePack? Load(string stem)
    {
        try
        {
            using var stream = typeof(MecpCatalog).Assembly.GetManifestResourceStream($"MC1.Core.Mecp.{stem}.json");
            if (stream is null) return null;
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            var severity = new Dictionary<string, string>();
            if (root.TryGetProperty("severities", out var sev))
                foreach (var p in sev.EnumerateObject())
                    if (p.Value.TryGetProperty("local", out var local) && local.GetString() is { } s) severity[p.Name] = s;
            var codes = new Dictionary<string, string>();
            if (root.TryGetProperty("codes", out var cs))
                foreach (var p in cs.EnumerateObject())
                    if (p.Value.GetString() is { } s) codes[p.Name] = s;
            string? unknown = root.TryGetProperty("ui", out var ui) && ui.TryGetProperty("unknown_code", out var u) ? u.GetString() : null;
            return new LanguagePack(severity, codes, unknown);
        }
        catch (Exception) { return null; }
    }
}
