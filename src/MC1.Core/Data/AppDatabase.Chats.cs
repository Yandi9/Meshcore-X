using Dapper;
using MC1.Core.Models;
using MC1.Core.Utilities;
using Microsoft.Data.Sqlite;

namespace MC1.Core.Data;

/// <summary>Result of <see cref="AppDatabase.AdmitReaction"/>: the parent's summary after the write.</summary>
public sealed record ReactionAdmission(string MessageId, string? Summary, bool Inserted);

public sealed partial class AppDatabase
{
    /// <summary>The newest schema this build knows (PRAGMA user_version).</summary>
    public const int SchemaVersion = 4;

    /// <summary>Reactions counted in a message's summary (the most recent ones), like the iPhone app.</summary>
    public const int ReactionSummaryRowLimit = 100;

    /// <summary>The database's schema version (for diagnostics and tests).</summary>
    public int CurrentSchemaVersion
    {
        get
        {
            using var c = Open();
            return (int)c.ExecuteScalar<long>("PRAGMA user_version;");
        }
    }

    /// <summary>
    /// Brings an existing database up to <see cref="SchemaVersion"/>. Each step runs once, in one transaction with its
    /// version bump, so an interrupted upgrade is repeated as a whole on the next start. Columns are added only when
    /// missing, so a step never fails on a database that already has them.
    /// </summary>
    private static void Migrate(SqliteConnection c, long version)
    {
        if (version < 2) Step(c, 2, tx =>
        {
            // Chat pins live on this PC, separate from the radio's favourite flag.
            EnsureColumn(c, tx, "Contacts", "IsPinned", "INTEGER DEFAULT 0");
            EnsureColumn(c, tx, "Channels", "IsPinned", "INTEGER DEFAULT 0");
            EnsureColumn(c, tx, "RemoteSessions", "IsPinned", "INTEGER DEFAULT 0");
            // Unsent room text is kept like DM and channel drafts.
            EnsureColumn(c, tx, "RemoteSessions", "DraftText", "TEXT");
            // One-time copy (like the iPhone app): contacts that are favourites now start pinned. A favourite set
            // after this stays unpinned; the step's version bump records that the copy was made.
            c.Execute("UPDATE Contacts SET IsPinned=1 WHERE (Flags & @fav) <> 0", new { fav = (int)MeshCore.ContactFlags.Favorite }, tx);
        });
        if (version < 3) Step(c, 3, tx =>
        {
            // Messages hidden by a filter rule ("Recently blocked"); kept on this PC only, never in backups.
            c.Execute("""
                CREATE TABLE IF NOT EXISTS RecentlyBlocked(
                    Id TEXT PRIMARY KEY, RadioId TEXT NOT NULL, RadioName TEXT, ConversationKey TEXT NOT NULL, ConversationName TEXT,
                    Sender TEXT, Body TEXT NOT NULL DEFAULT '', ArrivedAt INTEGER DEFAULT 0, RulePhrase TEXT NOT NULL DEFAULT '',
                    RuleLookIn INTEGER DEFAULT 0, RuleMatch INTEGER DEFAULT 0, DedupKey TEXT NOT NULL DEFAULT '');
                CREATE INDEX IF NOT EXISTS IX_RecentlyBlocked_Arrived ON RecentlyBlocked(ArrivedAt);
                CREATE UNIQUE INDEX IF NOT EXISTS IX_RecentlyBlocked_Dedup ON RecentlyBlocked(RadioId, ConversationKey, DedupKey);
                """, transaction: tx);
        });
        if (version < 4) Step(c, 4, tx =>
        {
            // Pictures and tunes sent as channel data packets.
            foreach (var table in new[] { "Messages", "RxLog" })
            {
                EnsureColumn(c, tx, table, "DataType", "INTEGER");
                EnsureColumn(c, tx, table, "DataPayload", "BLOB");
            }
            EnsureColumn(c, tx, "Contacts", "IsWatched", "INTEGER DEFAULT 0");
            EnsureColumn(c, tx, "Contacts", "WatchFirmware", "TEXT");
            EnsureColumn(c, tx, "Contacts", "WatchFailedAt", "INTEGER");
            EnsureColumn(c, tx, "Contacts", "WatchFailure", "INTEGER DEFAULT 0");
            EnsureColumn(c, tx, "RoomMessages", "ReactionSummary", "TEXT");
            c.Execute("""
                CREATE TABLE IF NOT EXISTS RoomReactions(
                    Id TEXT PRIMARY KEY, MessageId TEXT NOT NULL REFERENCES RoomMessages(Id) ON DELETE CASCADE, SessionId TEXT NOT NULL,
                    Emoji TEXT NOT NULL, AuthorKeyPrefix BLOB NOT NULL, AuthorName TEXT NOT NULL DEFAULT '', MessageHash TEXT NOT NULL,
                    ReceivedAt INTEGER DEFAULT 0, IsOutgoing INTEGER DEFAULT 0, UNIQUE(SessionId, MessageHash, AuthorKeyPrefix, Emoji));
                CREATE INDEX IF NOT EXISTS IX_RoomReactions_Message ON RoomReactions(MessageId);
                CREATE INDEX IF NOT EXISTS IX_Messages_Data ON Messages(RadioId, ChannelIndex, DataType) WHERE DataType IS NOT NULL;
                """, transaction: tx);
        });
    }

    private static void Step(SqliteConnection c, int toVersion, Action<SqliteTransaction> apply)
    {
        using var tx = c.BeginTransaction();
        apply(tx);
        c.Execute($"PRAGMA user_version={toVersion};", transaction: tx);
        tx.Commit();
    }

    private static void EnsureColumn(SqliteConnection c, SqliteTransaction tx, string table, string column, string definition)
    {
        var columns = c.Query<string>($"SELECT name FROM pragma_table_info('{table}')", transaction: tx);
        if (columns.Contains(column, StringComparer.OrdinalIgnoreCase)) return;
        c.Execute($"ALTER TABLE {table} ADD COLUMN {column} {definition}", transaction: tx);
    }

    // MARK: Chat pins (this PC only; not the radio's favourite flag)

    public bool SetContactPinned(string contactId, bool pinned)
    {
        using var c = Open();
        return c.Execute("UPDATE Contacts SET IsPinned=@pinned WHERE Id=@contactId", new { contactId, pinned }) > 0;
    }

    public bool SetChannelPinned(string radioId, int idx, bool pinned)
    {
        using var c = Open();
        return c.Execute("UPDATE Channels SET IsPinned=@pinned WHERE RadioId=@radioId AND Idx=@idx", new { radioId, idx, pinned }) > 0;
    }

    public bool SetRemoteSessionPinned(string sessionId, bool pinned)
    {
        using var c = Open();
        return c.Execute("UPDATE RemoteSessions SET IsPinned=@pinned WHERE Id=@sessionId", new { sessionId, pinned }) > 0;
    }

    // MARK: Marked unread (the chat shows as unread until it is opened)

    public bool MarkContactUnread(string contactId)
    {
        using var c = Open();
        return c.Execute("UPDATE Contacts SET UnreadCount=MAX(UnreadCount, 1) WHERE Id=@contactId", new { contactId }) > 0;
    }

    public bool MarkChannelUnread(string radioId, int idx)
    {
        using var c = Open();
        return c.Execute("UPDATE Channels SET UnreadCount=MAX(UnreadCount, 1) WHERE RadioId=@radioId AND Idx=@idx", new { radioId, idx }) > 0;
    }

    public bool MarkRoomUnread(string sessionId)
    {
        using var c = Open();
        return c.Execute("UPDATE RemoteSessions SET UnreadCount=MAX(UnreadCount, 1) WHERE Id=@sessionId", new { sessionId }) > 0;
    }

    // MARK: Single-field updates (so an older copy of the row can't put back other fields)

    public void SetContactNotificationLevel(string contactId, NotificationLevel level)
    {
        using var c = Open();
        c.Execute("UPDATE Contacts SET NotificationLevel=@level WHERE Id=@contactId", new { contactId, level = (int)level });
    }

    public void SetChannelNotificationLevel(string radioId, int idx, NotificationLevel level)
    {
        using var c = Open();
        c.Execute("UPDATE Channels SET NotificationLevel=@level WHERE RadioId=@radioId AND Idx=@idx", new { radioId, idx, level = (int)level });
    }

    public void SetChannelFloodScope(string radioId, int idx, string? scope)
    {
        using var c = Open();
        c.Execute("UPDATE Channels SET FloodScope=@scope WHERE RadioId=@radioId AND Idx=@idx", new { radioId, idx, scope });
    }

    public void SetRemoteSessionNotificationLevel(string sessionId, NotificationLevel level)
    {
        using var c = Open();
        c.Execute("UPDATE RemoteSessions SET NotificationLevel=@level WHERE Id=@sessionId", new { sessionId, level = (int)level });
    }

    public void SetRoomDraft(string sessionId, string? draft)
    {
        using var c = Open();
        c.Execute("UPDATE RemoteSessions SET DraftText=@draft WHERE Id=@sessionId", new { sessionId, draft });
    }

    // MARK: Reactions

    /// <summary>
    /// Saves a reaction (unless that sender already sent that emoji) and writes the parent's summary from the rows as
    /// they are now, in one transaction. Null when the message is gone (deleted meanwhile).
    /// </summary>
    public ReactionAdmission? AdmitReaction(ReactionRecord r)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM Messages WHERE Id=@MessageId", r, tx) == 0) return null;
        var inserted = c.ExecuteScalar<long>("SELECT COUNT(*) FROM Reactions WHERE MessageId=@MessageId AND SenderName=@SenderName AND Emoji=@Emoji", r, tx) == 0;
        if (inserted)
            c.Execute("""
                INSERT INTO Reactions(Id,MessageId,RadioId,Emoji,SenderName,MessageHash,RawText,ContactId,ChannelIndex,ReceivedAt,IsOutgoing)
                VALUES(@Id,@MessageId,@RadioId,@Emoji,@SenderName,@MessageHash,@RawText,@ContactId,@ChannelIndex,@ReceivedAt,@IsOutgoing)
                """, r, tx);
        var rows = c.Query<ReactionRecord>(
            "SELECT Emoji, ReceivedAt FROM Reactions WHERE MessageId=@MessageId ORDER BY ReceivedAt DESC LIMIT @limit",
            new { r.MessageId, limit = ReactionSummaryRowLimit }, tx).ToList();
        var summary = ReactionParser.BuildSummary(rows.Select(x => (x.Emoji, x.ReceivedAt)));
        var stored = summary.Length == 0 ? null : summary;
        c.Execute("UPDATE Messages SET ReactionSummary=@stored WHERE Id=@MessageId", new { stored, r.MessageId }, tx);
        tx.Commit();
        return new ReactionAdmission(r.MessageId, stored, inserted);
    }

    // MARK: Room reactions

    /// <summary>Saves a reaction to a room post (once per author and emoji) and updates the post's summary; null when the post is gone.</summary>
    public ReactionAdmission? AdmitRoomReaction(RoomReactionRecord r)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM RoomMessages WHERE Id=@MessageId", r, tx) == 0) return null;
        var inserted = c.Execute("""
            INSERT OR IGNORE INTO RoomReactions(Id,MessageId,SessionId,Emoji,AuthorKeyPrefix,AuthorName,MessageHash,ReceivedAt,IsOutgoing)
            VALUES(@Id,@MessageId,@SessionId,@Emoji,@AuthorKeyPrefix,@AuthorName,@MessageHash,@ReceivedAt,@IsOutgoing)
            """, r, tx) > 0;
        var rows = c.Query<RoomReactionRecord>("SELECT Emoji, ReceivedAt FROM RoomReactions WHERE MessageId=@MessageId ORDER BY ReceivedAt DESC LIMIT @limit",
            new { r.MessageId, limit = ReactionSummaryRowLimit }, tx).ToList();
        var summary = ReactionParser.BuildSummary(rows.Select(x => (x.Emoji, x.ReceivedAt)));
        var stored = summary.Length == 0 ? null : summary;
        c.Execute("UPDATE RoomMessages SET ReactionSummary=@stored WHERE Id=@MessageId", new { stored, r.MessageId }, tx);
        tx.Commit();
        return new ReactionAdmission(r.MessageId, stored, inserted);
    }

    public IReadOnlyList<RoomReactionRecord> GetRoomReactions(string messageId)
    {
        using var c = Open();
        return c.Query<RoomReactionRecord>("SELECT * FROM RoomReactions WHERE MessageId=@messageId ORDER BY ReceivedAt", new { messageId }).ToList();
    }

    // MARK: Channel data packets

    /// <summary>Messages sent or received as this very data packet, around the given time (Unix seconds), newest first.</summary>
    public IReadOnlyList<MessageRecord> GetDatagramMessages(string radioId, int channelIndex, int dataType, byte[] payload, long around, int window)
    {
        using var c = Open();
        return c.Query<MessageRecord>("""
            SELECT * FROM Messages WHERE RadioId=@radioId AND ChannelIndex=@channelIndex AND DataType=@dataType AND DataPayload=@payload
                AND Timestamp BETWEEN @from AND @to ORDER BY SortDate DESC
            """, new { radioId, channelIndex, dataType, payload, from = around - window, to = around + window }).ToList();
    }

    /// <summary>Received packets with this data, oldest first (<paramref name="sinceMs"/>: received after).</summary>
    public IReadOnlyList<RxLogRecord> GetRxLogDatagrams(string radioId, int channelIndex, int dataType, byte[] payload, long sinceMs)
    {
        using var c = Open();
        return c.Query<RxLogRecord>("""
            SELECT * FROM RxLog WHERE RadioId=@radioId AND ReceivedAt>=@sinceMs AND ChannelIndex=@channelIndex AND DataType=@dataType AND DataPayload=@payload
            ORDER BY ReceivedAt
            """, new { radioId, channelIndex, dataType, payload, sinceMs }).ToList();
    }

    /// <summary>What a message is sent as this time (a picture sent again gets a new number, so repeaters pass it on).</summary>
    public void UpdateMessageContent(string id, string text, int? dataType, byte[]? dataPayload)
    {
        using var c = Open();
        c.Execute("UPDATE Messages SET Text=@text, DataType=@dataType, DataPayload=@dataPayload WHERE Id=@id", new { id, text, dataType, dataPayload });
    }

    public void SetIncomingRoute(string id, int routeType, string? regionScope)
    {
        using var c = Open();
        c.Execute("UPDATE Messages SET RouteType=@routeType, RegionScope=@regionScope WHERE Id=@id AND RouteType=-1", new { id, routeType, regionScope });
    }

    // MARK: Watchlist

    public void SetWatched(string contactId, bool watched)
    {
        using var c = Open();
        c.Execute("UPDATE Contacts SET IsWatched=@watched, WatchFailedAt=NULL, WatchFailure=0 WHERE Id=@contactId", new { contactId, watched });
    }

    public void SetWatchFirmware(string contactId, string version)
    {
        using var c = Open();
        c.Execute("UPDATE Contacts SET WatchFirmware=@version WHERE Id=@contactId", new { contactId, version });
    }

    public void SetWatchFailure(string contactId, WatchFailure failure)
    {
        using var c = Open();
        c.Execute("UPDATE Contacts SET WatchFailure=@f, WatchFailedAt=@at WHERE Id=@contactId",
            new { contactId, f = (int)failure, at = failure == WatchFailure.None ? (long?)null : Time.Now() });
    }

    /// <summary>The newest snapshot of a node that holds a battery voltage.</summary>
    public NodeSnapshotRecord? GetLatestBattery(string radioId, byte[] publicKey)
    {
        using var c = Open();
        return c.QueryFirstOrDefault<NodeSnapshotRecord>(
            "SELECT * FROM NodeSnapshots WHERE RadioId=@radioId AND PublicKey=@publicKey AND BatteryMv>0 ORDER BY CapturedAt DESC LIMIT 1", new { radioId, publicKey });
    }
}
