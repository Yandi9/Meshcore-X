using System.Globalization;
using Dapper;
using MC1.Core.Mcoimg;
using MC1.Core.Meshseq;
using MC1.Core.Models;
using MC1.Core.Services;
using MC1.Core.Utilities;

namespace MC1.Core.Data;

/// <param name="ConversationKey">"dm:…", "ch:…" or "room:…".</param>
public sealed record MessageSearchHit(string MessageId, string ConversationKey, string ConversationTitle, string? SenderName, bool IsOutgoing, string Text, long SortDate);

/// <summary>Words to look for: every one has to be in the message or its sender's name, in any order, ignoring case and accents.</summary>
public sealed class MessageSearchQuery
{
    private static readonly CompareInfo Compare = CultureInfo.InvariantCulture.CompareInfo;
    private const CompareOptions Options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    public MessageSearchQuery(string raw)
    {
        raw = raw.Trim();
        if (raw.Length > 200) raw = raw[..200];
        Words = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList();
    }

    public IReadOnlyList<string> Words { get; }
    public bool IsEmpty => Words.Count == 0;

    /// <summary>The text people see: mentions, shared contacts and emergency codes written out.</summary>
    public static string Readable(string text)
    {
        if (text.Contains(SeqCodec.TextPrefix, StringComparison.OrdinalIgnoreCase)) text = SeqCodec.DisplayText(text, "♪");
        text = Mecp.MecpCatalog.DisplayText(text);
        return MentionUtilities.ReadableText(ContactShareUtilities.ReadableText(text));
    }

    /// <summary>The readable text when the message matches, otherwise null. Pictures and tunes hold no words.</summary>
    public string? Match(string text, string? sender)
    {
        if (IsEmpty || McoCodec.IsImageText(text)) return null;
        if (text.Contains(SeqCodec.TextPrefix, StringComparison.OrdinalIgnoreCase) && SeqCodec.ParseMessage(text) is { IsOnlyTunes: true }) return null;
        var readable = Readable(text);
        foreach (var word in Words)
            if (Compare.IndexOf(readable, word, Options) < 0 && Compare.IndexOf(text, word, Options) < 0 && (sender is null || Compare.IndexOf(sender, word, Options) < 0))
                return null;
        return readable;
    }

    /// <summary>Where the words are in <paramref name="text"/>, sorted and without overlaps, to highlight them.</summary>
    public IReadOnlyList<(int Start, int Length)> Highlights(string text)
    {
        var found = new List<(int Start, int End)>();
        foreach (var word in Words)
            for (var at = 0; at < text.Length;)
            {
                var i = Compare.IndexOf(text.AsSpan(at), word, Options, out var length);
                if (i < 0 || length == 0) break;
                found.Add((at + i, at + i + length));
                at += i + length;
            }
        found.Sort();
        var merged = new List<(int Start, int End)>();
        foreach (var f in found)
            if (merged.Count > 0 && f.Start <= merged[^1].End) merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, f.End));
            else merged.Add(f);
        return merged.Select(m => (m.Start, m.End - m.Start)).ToList();
    }
}

public sealed partial class AppDatabase
{
    private sealed class SearchRow
    {
        public string Id { get; set; } = "";
        public string? Owner { get; set; }
        public int? ChannelIndex { get; set; }
        public string Text { get; set; } = "";
        public string? SenderName { get; set; }
        public bool IsOutgoing { get; set; }
        public long SortDate { get; set; }
    }

    private const string MessageSearchColumns = "Id, ContactId AS Owner, ChannelIndex, Text, SenderName, Direction AS IsOutgoing, SortDate";
    private const string RoomSearchColumns = "Id, SessionId AS Owner, NULL AS ChannelIndex, Text, AuthorName AS SenderName, IsFromSelf AS IsOutgoing, Timestamp*1000 AS SortDate";

    /// <summary>Messages of one chat with these words, newest first.</summary>
    public IReadOnlyList<MessageSearchHit> SearchConversation(string radioId, string key, MessageSearchQuery query, int limit = 500, CancellationToken ct = default)
    {
        if (query.IsEmpty) return [];
        using var c = Open();
        IEnumerable<SearchRow> rows;
        if (key.StartsWith("dm:")) rows = c.Query<SearchRow>($"SELECT {MessageSearchColumns} FROM Messages WHERE ContactId=@id ORDER BY SortDate DESC", new { id = key[3..] }, buffered: false);
        else if (key.StartsWith("ch:")) rows = c.Query<SearchRow>($"SELECT {MessageSearchColumns} FROM Messages WHERE RadioId=@radioId AND ChannelIndex=@idx ORDER BY SortDate DESC", new { radioId, idx = int.Parse(key[3..]) }, buffered: false);
        else rows = c.Query<SearchRow>($"SELECT {RoomSearchColumns} FROM RoomMessages WHERE SessionId=@id ORDER BY Timestamp DESC, CreatedAt DESC", new { id = key[5..] }, buffered: false);
        var hits = new List<MessageSearchHit>();
        foreach (var r in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (query.Match(r.Text, r.SenderName) is not { } text) continue;
            hits.Add(new(r.Id, key, "", r.SenderName, r.IsOutgoing, text, r.SortDate));
            if (hits.Count >= limit) break;
        }
        return hits;
    }

    /// <summary>
    /// Messages of every chat with these words, newest first. Blocked contacts and senders, and channels that are no longer on
    /// the radio, are left out.
    /// </summary>
    public IReadOnlyList<MessageSearchHit> SearchAllMessages(string radioId, MessageSearchQuery query, bool direct = true, bool channels = true, bool rooms = true, int limit = 200, CancellationToken ct = default)
    {
        if (query.IsEmpty) return [];
        var contacts = GetContacts(radioId).Where(x => !x.IsBlocked && x.ContactType is not (MeshCore.ContactType.Repeater or MeshCore.ContactType.Sensor)).ToDictionary(x => x.Id, x => x.DisplayName);
        var slots = GetChannels(radioId).ToDictionary(x => x.Idx, x => x.DisplayName);
        var blocked = GetBlockedSenders(radioId).Select(b => b.Name).Concat(GetBlockedContacts(radioId).Select(b => b.Name)).ToHashSet();
        var roomNames = GetRemoteSessions(radioId).Where(s => s.IsRoom).ToDictionary(s => s.Id, s => s.Name);
        using var c = Open();
        var hits = new List<MessageSearchHit>();
        if (direct || channels)
            foreach (var r in c.Query<SearchRow>($"SELECT {MessageSearchColumns} FROM Messages WHERE RadioId=@radioId ORDER BY SortDate DESC", new { radioId }, buffered: false))
            {
                ct.ThrowIfCancellationRequested();
                string? title = null, key = null;
                if (r.ChannelIndex is { } idx)
                {
                    if (channels && slots.TryGetValue(idx, out title) && (r.IsOutgoing || r.SenderName is null || !blocked.Contains(r.SenderName))) key = MessageService.ChannelKey(idx);
                }
                else if (direct && r.Owner is { } id && contacts.TryGetValue(id, out title)) key = MessageService.DmKey(id);
                if (key is null || query.Match(r.Text, r.SenderName ?? (r.IsOutgoing ? null : title)) is not { } text) continue;
                hits.Add(new(r.Id, key, title!, r.SenderName, r.IsOutgoing, text, r.SortDate));
                if (hits.Count >= limit) break;
            }
        if (rooms && roomNames.Count > 0)
        {
            var found = 0;
            foreach (var r in c.Query<SearchRow>($"SELECT {RoomSearchColumns} FROM RoomMessages WHERE SessionId IN @ids ORDER BY Timestamp DESC", new { ids = roomNames.Keys }, buffered: false))
            {
                ct.ThrowIfCancellationRequested();
                if (query.Match(r.Text, r.SenderName) is not { } text) continue;
                hits.Add(new(r.Id, MessageService.RoomKey(r.Owner!), roomNames[r.Owner!], r.SenderName, r.IsOutgoing, text, r.SortDate));
                if (++found >= limit) break;
            }
        }
        return hits.OrderByDescending(h => h.SortDate).Take(limit).ToList();
    }

    /// <summary>How many of a chat's messages are at least as new as this one, so it can be loaded (0: it's gone).</summary>
    public int CountMessagesFrom(string radioId, string key, string messageId)
    {
        using var c = Open();
        if (key.StartsWith("room:"))
            return (int)c.ExecuteScalar<long>("""
                SELECT COUNT(*) FROM RoomMessages WHERE SessionId=@id AND Timestamp >= (SELECT Timestamp FROM RoomMessages WHERE Id=@messageId)
                """, new { id = key[5..], messageId });
        return (int)c.ExecuteScalar<long>($"""
            SELECT COUNT(*) FROM Messages WHERE {(key.StartsWith("dm:") ? "ContactId=@id" : "RadioId=@radioId AND ChannelIndex=@idx")}
                AND SortDate >= (SELECT SortDate FROM Messages WHERE Id=@messageId)
            """, new { id = key[3..], radioId, idx = key.StartsWith("ch:") ? int.Parse(key[3..]) : 0, messageId });
    }
}
