using System.Collections.Concurrent;
using MC1.Core.Mcoimg;
using MC1.Core.Meshseq;
using MC1.Core.Models;
using MC1.Core.Utilities;
using MeshCore;

namespace MC1.Core.Services;

public sealed class MessageServiceException(string message) : Exception(message);

/// <summary>Sending, receiving, ACK tracking, retries and reactions for DMs and channels.</summary>
public sealed class MessageService
{
    public const int MaxDirectMessageBytes = 150;
    public const int MaxChannelMessageTotalBytes = 139;
    private static readonly TimeSpan AckGiveUpWindow = TimeSpan.FromSeconds(30);
    private const uint ReactionWindowSeconds = 300;

    private readonly MeshApp _app;
    private readonly ConcurrentDictionary<string, PendingAck> _pendingAcks = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _conversationLocks = new();
    private readonly ConcurrentDictionary<string, byte> _inFlight = new();
    private readonly List<(string Key, ParsedReaction? Channel, ParsedDmReaction? Dm, string Sender, string Raw, string RadioId, int? ChannelIndex, string? ContactId)> _pendingReactions = new();
    /// <summary>Direct messages whose send was cut off by the connection going away: sent again when that radio is back.</summary>
    private readonly ConcurrentDictionary<string, (string RadioId, string ContactId)> _interrupted = new();
    private Timer? _ackTimer;

    private sealed class PendingAck
    {
        public required string MessageId { get; init; }
        public required string ContactId { get; init; }
        public HashSet<string> Codes { get; } = new();
        public DateTimeOffset SentAt { get; set; } = DateTimeOffset.UtcNow;
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
        public bool Delivered { get; set; }
        public bool LoopFinished { get; set; }
        /// <summary>The session stopped while this send was still trying: it stays pending for a later replay.</summary>
        public bool Interrupted { get; set; }
    }

    public MessageService(MeshApp app) => _app = app;

    /// <summary>Raised when a message row changes (status, repeats, reactions).</summary>
    public event Action<string>? MessageUpdated;

    private void Updated(string messageId, string conversationKey)
    {
        try { MessageUpdated?.Invoke(messageId); } catch { /* ignore */ }
        _app.Notify(DataKind.Messages, conversationKey, messageId);
    }

    public static string DmKey(string contactId) => "dm:" + contactId;
    public static string ChannelKey(int idx) => "ch:" + idx;
    public static string RoomKey(string sessionId) => "room:" + sessionId;

    public int MaxChannelMessageBytes => Math.Max(0, MaxChannelMessageTotalBytes - Math.Max(1, _app.SelfName.Utf8Length()) - 2);

    // MARK: Incoming

    private static (long Timestamp, bool Corrected) CorrectTimestamp(uint ts, DateTimeOffset now)
    {
        var s = now.ToUnixTimeSeconds();
        if (ts > s + 5 * 60 || ts < s - 180L * 24 * 3600) return (s, true);
        return (ts, false);
    }

    internal async Task IngestDirectAsync(ContactMessage m, bool fromInitialSync)
    {
        var radioId = _app.RequireRadioId();
        var contact = _app.Db.GetContactByPrefix(radioId, m.SenderPublicKeyPrefix);
        if (contact is null && _app.IsConnected)
        {
            // The radio only decrypts DMs from contacts it knows; our copy is just stale.
            try { await _app.SyncContactsAsync(false).ConfigureAwait(false); } catch (Exception ex) { _app.Log.Warn("Messages", "Contact refresh for unknown sender failed: " + ex.Message); }
            contact = _app.Db.GetContactByPrefix(radioId, m.SenderPublicKeyPrefix);
        }

        var now = DateTimeOffset.UtcNow;
        var ts = (uint)m.SenderTimestamp.ToUnixTimeSeconds();
        var (finalTs, corrected) = CorrectTimestamp(ts, now);
        var text = m.Text;
        var dedup = DeduplicationKey.ContentBased(contact?.Id, null, null, ts, text);
        if (_app.Db.GetMessageByDedup(radioId, dedup) is not null) return;

        if (contact is not null)
        {
            _app.Db.TouchContactHeard(radioId, contact.PublicKey, Time.Now());
            if (_app.TextRules.ShouldHide(TextRuleKind.DirectMessage, TextRules.ConversationKey(radioId, contact), contact.DisplayName,
                    text, contact.DisplayName, LooksLikeReaction(text, isDm: true), dedup)) return;
            if (HandleDmReaction(text, contact, radioId)) return;
        }

        var selfName = _app.SelfName;
        var mention = MentionUtilities.ContainsSelfMention(text, selfName);
        var msg = new MessageRecord
        {
            RadioId = radioId,
            ContactId = contact?.Id,
            Text = text,
            Timestamp = finalTs,
            SenderTimestamp = corrected ? ts : null,
            TimestampCorrected = corrected,
            SortDate = fromInitialSync && !corrected ? Math.Min(Time.Now(), finalTs * 1000) : Time.Now(),
            Direction = (int)MessageDirection.Incoming,
            Status = (int)MessageStatus.Delivered,
            TextType = m.TextType,
            PathLength = m.PathLength,
            Snr = m.Snr,
            SenderKeyPrefix = m.SenderPublicKeyPrefix,
            DedupKey = dedup,
            ContainsSelfMention = mention,
        };
        _app.Db.SaveMessage(msg);
        if (contact is null)
        {
            _app.Log.Warn("Messages", $"Stored DM from unknown sender {Convert.ToHexString(m.SenderPublicKeyPrefix)}");
            _app.Notify(DataKind.Conversations);
            return;
        }
        ApplyPendingReactions(DmKey(contact.Id), msg, null);
        _app.Db.UpdateContactLastMessage(contact.Id, Time.Now());
        if (!contact.IsBlocked)
        {
            if (!IsSeenOnArrival(DmKey(contact.Id))) _app.Db.IncrementContactUnread(contact.Id, mention);
            else _app.Db.ClearContactUnread(contact.Id);
            var s = _app.Settings.Current;
            if (s.NotificationsEnabled && s.NotifyDirectMessages && !contact.IsMuted && !IsConversationOpen(DmKey(contact.Id)))
                _app.Notifier.ShowMessage(contact.DisplayName, MessagePreview.Text(text), DmKey(contact.Id), allowReply: true);
        }
        _app.Notify(DataKind.Messages, DmKey(contact.Id), msg.Id);
        _app.Notify(DataKind.Conversations);
        UpdateBadge();
    }

    internal void IngestChannel(ChannelMessage m, bool fromInitialSync)
    {
        var radioId = _app.RequireRadioId();
        var channel = _app.Db.GetChannel(radioId, m.ChannelIndex);
        var (sender, text) = ChannelMessageFormat.Parse(m.Text);
        var now = DateTimeOffset.UtcNow;
        var ts = (uint)m.SenderTimestamp.ToUnixTimeSeconds();
        var (finalTs, corrected) = CorrectTimestamp(ts, now);
        var dedup = DeduplicationKey.ContentBased(null, m.ChannelIndex, sender, ts, text);
        var existing = _app.Db.GetMessageByDedup(radioId, dedup);
        if (existing is not null) return;
        if (sender is not null && IsBlockedSender(radioId, sender)) return;
        if (channel is not null && _app.TextRules.ShouldHide(TextRules.ChannelKind(channel), TextRules.ConversationKey(radioId, channel),
                channel.DisplayName, text, sender, LooksLikeReaction(text, isDm: false), dedup)) return;
        if (HandleChannelReaction(text, m.ChannelIndex, sender, radioId)) return;

        var selfName = _app.SelfName;
        var mention = sender != selfName && MentionUtilities.ContainsSelfMention(text, selfName);
        var rx = _app.RxLog.LookupPathForChannel(radioId, m.ChannelIndex, ts, dedup);
        var msg = new MessageRecord
        {
            RadioId = radioId,
            ChannelIndex = m.ChannelIndex,
            Text = text,
            Timestamp = finalTs,
            SenderTimestamp = corrected ? ts : null,
            TimestampCorrected = corrected,
            SortDate = fromInitialSync && !corrected ? Math.Min(Time.Now(), finalTs * 1000) : Time.Now(),
            Direction = (int)MessageDirection.Incoming,
            Status = (int)MessageStatus.Delivered,
            TextType = m.TextType,
            PathLength = rx?.PathLength ?? m.PathLength,
            PathNodes = rx?.PathNodes,
            RouteType = rx?.RouteType ?? -1,
            RegionScope = rx?.RegionScope,
            Snr = m.Snr,
            SenderName = sender,
            DedupKey = dedup,
            ContainsSelfMention = mention,
        };
        SaveIncomingChannel(msg, channel, mention);
    }

    private readonly DatagramRepeats _datagramRepeats = new();

    /// <summary>A channel data packet: a picture or a tune (data of other apps isn't shown).</summary>
    internal void IngestDatagram(ChannelDatagram d, bool fromInitialSync)
    {
        var radioId = _app.RequireRadioId();
        if (ChannelAppData.Decode(d.DataType, d.Data) is not { } content)
        {
            _app.Log.Debug("Messages", $"Channel data of type 0x{d.DataType:X4} ({d.Data.Length} bytes) isn't a picture or tune");
            return;
        }
        if (!_datagramRepeats.Admit(radioId, d, DateTime.UtcNow)) return;
        var channel = _app.Db.GetChannel(radioId, d.ChannelIndex);
        var sender = content.SenderName.Length == 0 ? null : content.SenderName;
        var now = DateTimeOffset.UtcNow;
        // Pictures don't say when they were sent.
        var (ts, corrected) = content.SendTime is { } sent and > 0 ? CorrectTimestamp(sent, now) : (now.ToUnixTimeSeconds(), false);
        var dedup = DeduplicationKey.ContentBased(null, d.ChannelIndex, sender, content.SendTime ?? now.ToUnixTimeMilliseconds(), content.Text);
        if (_app.Db.GetMessageByDedup(radioId, dedup) is not null) return;
        if (sender is not null && IsBlockedSender(radioId, sender)) return;
        if (channel is not null && _app.TextRules.ShouldHide(TextRules.ChannelKind(channel), TextRules.ConversationKey(radioId, channel),
                channel.DisplayName, MessagePreview.Text(content.Text), sender, false, dedup)) return;
        var rx = _app.RxLog.LookupPathForDatagram(radioId, d.ChannelIndex, d.DataType, d.Data);
        SaveIncomingChannel(new MessageRecord
        {
            RadioId = radioId,
            ChannelIndex = d.ChannelIndex,
            Text = content.Text,
            Timestamp = ts,
            SenderTimestamp = corrected ? content.SendTime : null,
            TimestampCorrected = corrected,
            SortDate = fromInitialSync && !corrected && content.SendTime is not null ? Math.Min(Time.Now(), ts * 1000) : Time.Now(),
            Direction = (int)MessageDirection.Incoming,
            Status = (int)MessageStatus.Delivered,
            PathLength = rx?.PathLength ?? d.PathLength,
            PathNodes = rx?.PathNodes,
            RouteType = rx?.RouteType ?? -1,
            RegionScope = rx?.RegionScope,
            Snr = d.Snr,
            SenderName = sender,
            DedupKey = dedup,
            DataType = d.DataType,
            DataPayload = d.Data,
        }, channel, mention: false);
    }

    private void SaveIncomingChannel(MessageRecord msg, ChannelRecord? channel, bool mention)
    {
        var radioId = msg.RadioId;
        var idx = msg.ChannelIndex!.Value;
        var key = ChannelKey(idx);
        var sender = msg.SenderName;
        _app.Db.SaveMessage(msg);
        ApplyPendingReactions(key, msg, sender);
        _app.Db.UpdateChannelLastMessage(radioId, idx, Time.Now());
        if (!IsSeenOnArrival(key)) _app.Db.IncrementChannelUnread(radioId, idx, mention);
        var s = _app.Settings.Current;
        var level = (NotificationLevel)(channel?.NotificationLevel ?? 0);
        if (channel is not null && s.NotificationsEnabled && s.NotifyChannelMessages && !IsConversationOpen(key) &&
            (level == NotificationLevel.All || (level == NotificationLevel.MentionsOnly && mention)))
            _app.Notifier.ShowMessage($"{channel.DisplayName}", sender is null ? MessagePreview.Text(msg.Text) : $"{sender}: {MessagePreview.Text(msg.Text)}", key, allowReply: true);
        _app.Notify(DataKind.Messages, key, msg.Id);
        _app.Notify(DataKind.Conversations);
        UpdateBadge();
    }

    /// <summary>Reaction text in any of the formats this app reads (filter rules check only a reaction's sender).</summary>
    internal static bool LooksLikeReaction(string text, bool isDm) =>
        ReactionParser.IsReactionText(text, isDm) || MeshCoreOpenReactionParser.Parse(text) is not null || MeshCoreOpenReactionParser.ParseV1(text) is not null;

    private readonly ConcurrentDictionary<string, HashSet<string>> _blockedCache = new();

    internal void InvalidateBlockedCache() => _blockedCache.Clear();

    private bool IsBlockedSender(string radioId, string name)
    {
        var set = _blockedCache.GetOrAdd(radioId, id =>
        {
            var names = _app.Db.GetBlockedSenders(id).Select(b => b.Name).ToHashSet();
            foreach (var c in _app.Db.GetBlockedContacts(id)) names.Add(c.Name);
            return names;
        });
        return set.Contains(name);
    }

    // MARK: Open conversation tracking (for unread counts)

    private readonly ConcurrentDictionary<string, byte> _openConversations = new();

    public void SetConversationOpen(string key, bool open)
    {
        if (open) _openConversations[key] = 0; else _openConversations.TryRemove(key, out _);
    }

    public bool AppIsForeground { get; set; } = true;

    /// <summary>The PC is locked: nothing is on screen, so arriving messages stay unread (and show on the lock screen).</summary>
    public bool ScreenLocked { get; set; }

    public bool IsConversationOpen(string key) => AppIsForeground && !ScreenLocked && _openConversations.ContainsKey(key);

    /// <summary>
    /// True when a message arriving now is seen immediately: its chat is on screen and the window is in front.
    /// Messages the radio queued while the app was closed or disconnected (initial sync) always count as unread,
    /// so the chat shows a "New messages" line above them.
    /// </summary>
    public bool IsSeenOnArrival(string key) => IsConversationOpen(key) && !_app.IsInitialSyncRunning;

    /// <summary>Unread count stored for a conversation.</summary>
    public int UnreadCount(string key)
    {
        var radioId = _app.RadioId;
        if (radioId is null) return 0;
        if (key.StartsWith("dm:")) return _app.Db.GetContact(key[3..])?.UnreadCount ?? 0;
        if (key.StartsWith("ch:") && int.TryParse(key[3..], out var idx)) return _app.Db.GetChannel(radioId, idx)?.UnreadCount ?? 0;
        if (key.StartsWith("room:")) return _app.Db.GetRemoteSession(key[5..])?.UnreadCount ?? 0;
        return 0;
    }

    public void MarkRead(string key)
    {
        var radioId = _app.RadioId;
        if (radioId is null) return;
        if (key.StartsWith("dm:")) _app.Db.ClearContactUnread(key[3..]);
        else if (key.StartsWith("ch:")) _app.Db.ClearChannelUnread(radioId, int.Parse(key[3..]));
        else if (key.StartsWith("room:")) _app.Db.ClearRoomUnread(key[5..]);
        _app.Notify(DataKind.Conversations);
        UpdateBadge();
        try { ConversationRead?.Invoke(key); } catch { /* notifications are best effort */ }
    }

    /// <summary>A chat was read (opened, or marked read): its notifications can be taken down.</summary>
    public event Action<string>? ConversationRead;

    /// <summary>True when the chat has unread messages, or unseen mentions, or was marked unread.</summary>
    public bool IsUnread(string key)
    {
        var radioId = _app.RadioId;
        if (radioId is null) return false;
        if (key.StartsWith("dm:")) return _app.Db.GetContact(key[3..]) is { } c && (c.UnreadCount > 0 || c.UnreadMentions > 0);
        if (key.StartsWith("ch:") && int.TryParse(key[3..], out var idx)) return _app.Db.GetChannel(radioId, idx) is { } ch && (ch.UnreadCount > 0 || ch.UnreadMentions > 0);
        if (key.StartsWith("room:")) return (_app.Db.GetRemoteSession(key[5..])?.UnreadCount ?? 0) > 0;
        return false;
    }

    /// <summary>
    /// Marks a chat read, or unread: an unread chat keeps its count (or shows one) until it is opened. The unread
    /// totals (taskbar, tray, lock screen) follow.
    /// </summary>
    public void SetReadState(string key, bool isRead)
    {
        if (isRead) { MarkRead(key); return; }
        var radioId = _app.RequireRadioId();
        var saved = key.StartsWith("dm:") ? _app.Db.MarkContactUnread(key[3..])
            : key.StartsWith("ch:") && int.TryParse(key[3..], out var idx) ? _app.Db.MarkChannelUnread(radioId, idx)
            : key.StartsWith("room:") && _app.Db.MarkRoomUnread(key[5..]);
        if (!saved) throw new MessageServiceException(L.T("Couldn't save the read state. Try again."));
        _app.Notify(DataKind.Conversations);
        UpdateBadge();
    }

    // MARK: Pins (this PC only; the radio's favourite flag is separate)

    public bool IsPinned(string key)
    {
        var radioId = _app.RadioId;
        if (radioId is null) return false;
        if (key.StartsWith("dm:")) return _app.Db.GetContact(key[3..])?.IsPinned ?? false;
        if (key.StartsWith("ch:") && int.TryParse(key[3..], out var idx)) return _app.Db.GetChannel(radioId, idx)?.IsPinned ?? false;
        if (key.StartsWith("room:")) return _app.Db.GetRemoteSession(key[5..])?.IsPinned ?? false;
        return false;
    }

    /// <summary>Pins a chat to the top of the chat list, or unpins it. Doesn't change the contact's favourite flag on the radio.</summary>
    public void SetPinned(string key, bool pinned)
    {
        var radioId = _app.RequireRadioId();
        var (saved, kind) = key.StartsWith("dm:") ? (_app.Db.SetContactPinned(key[3..], pinned), DataKind.Contacts)
            : key.StartsWith("ch:") && int.TryParse(key[3..], out var idx) ? (_app.Db.SetChannelPinned(radioId, idx, pinned), DataKind.Channels)
            : key.StartsWith("room:") ? (_app.Db.SetRemoteSessionPinned(key[5..], pinned), DataKind.Sessions)
            : (false, DataKind.Conversations);
        if (!saved) throw new MessageServiceException(L.T("Couldn't save the pin. Try again."));
        _app.Notify(kind, key);
        _app.Notify(DataKind.Conversations);
    }

    // MARK: Replies from notifications

    /// <summary>The radio a conversation belongs to (a channel slot: the radio shown now).</summary>
    public string? RadioIdFor(string key)
    {
        if (key.StartsWith("dm:")) return _app.Db.GetContact(key[3..])?.RadioId;
        if (key.StartsWith("room:")) return _app.Db.GetRemoteSession(key[5..])?.RadioId;
        return _app.RadioId;
    }

    /// <summary>
    /// Sends a reply typed into a notification. It goes out only through the radio the notification came from: a
    /// notification can outlive its connection, and a channel slot on another radio is another channel.
    /// </summary>
    public void SendQuickReply(string? radioId, string key, string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (!_app.IsConnected) throw new MessageServiceException(L.T("Not connected to a radio."));
        if (radioId is null || radioId != _app.RadioId || RadioIdFor(key) != radioId)
            throw new MessageServiceException(L.T("This notification is from another radio. Connect to that radio to reply."));
        if (key.StartsWith("dm:") && _app.Db.GetContact(key[3..]) is { } contact) QueueDirectMessage(contact, text);
        else if (key.StartsWith("ch:") && int.TryParse(key[3..], out var idx) && _app.Db.GetChannel(radioId, idx) is not null) QueueChannelMessage(idx, text);
        else if (key.StartsWith("room:") && _app.Db.GetRemoteSession(key[5..]) is { } room) _app.Rooms.Post(room, text);
        else throw new MessageServiceException(L.T("This conversation is no longer on your radio."));
        MarkRead(key);
    }

    public int TotalUnread()
    {
        var radioId = _app.RadioId;
        if (radioId is null) return 0;
        var contacts = _app.Db.GetContacts(radioId).Where(c => !c.IsBlocked && !c.IsMuted).Sum(c => c.UnreadCount);
        var channels = _app.Db.GetChannels(radioId).Where(c => !c.IsMuted).Sum(c => c.UnreadCount);
        var rooms = _app.Db.GetRemoteSessions(radioId).Where(r => r.IsRoom && r.NotificationLevel != (int)NotificationLevel.Muted).Sum(r => r.UnreadCount);
        return contacts + channels + rooms;
    }

    /// <summary>Recounts the unread total for the badges (taskbar, tray, lock screen).</summary>
    public void UpdateBadge()
    {
        try { _app.Notifier.UpdateBadge(TotalUnread()); } catch { /* ignore */ }
    }

    // MARK: Sending direct messages

    public MessageRecord QueueDirectMessage(ContactRecord contact, string text, string? replyToId = null)
    {
        if (contact.ContactType == ContactType.Repeater) throw new MessageServiceException(L.T("Repeaters can't receive messages."));
        if (text.Utf8Length() > MaxDirectMessageBytes) throw new MessageServiceException(L.F("Message is too long (max {0} bytes).", MaxDirectMessageBytes));
        var radioId = _app.RequireRadioId();
        var msg = new MessageRecord
        {
            RadioId = radioId,
            ContactId = contact.Id,
            Text = text,
            Timestamp = Bytes.NowEpoch(),
            Direction = (int)MessageDirection.Outgoing,
            Status = (int)MessageStatus.Pending,
            ReplyToId = replyToId,
            MaxRetryAttempts = DmSendBudget.From(_app.Settings.Current).TotalAttempts - 1,
        };
        _app.Db.SaveMessage(msg);
        _app.Db.UpdateContactLastMessage(contact.Id, Time.Now());
        _app.Notify(DataKind.Messages, DmKey(contact.Id), msg.Id);
        _app.Notify(DataKind.Conversations);
        _ = Task.Run(() => SendDirectLoopAsync(msg.Id, contact.Id, preserveTimestamp: true));
        return msg;
    }

    public void ResendDirect(string messageId)
    {
        var m = _app.Db.GetMessage(messageId);
        if (m?.ContactId is null) return;
        if (McoCodec.IsImageText(m.Text)) _app.Db.UpdateMessageContent(messageId, McoCodec.RefreshNonce(m.Text), null, null);
        _app.Db.UpdateMessageStatus(messageId, MessageStatus.Pending);
        Updated(messageId, DmKey(m.ContactId));
        _ = Task.Run(() => SendDirectLoopAsync(messageId, m.ContactId, preserveTimestamp: false, isResend: true));
    }

    private SemaphoreSlim LockFor(string key) => _conversationLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));

    private async Task SendDirectLoopAsync(string messageId, string contactId, bool preserveTimestamp, bool isResend = false)
    {
        if (!_inFlight.TryAdd(messageId, 0)) return;
        var key = DmKey(contactId);
        var gate = LockFor(key);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var session = _app.Session;
            var contact = _app.Db.GetContact(contactId);
            var msg = _app.Db.GetMessage(messageId);
            if (contact is null || msg is null) return;
            if (session is null || !session.IsRunning || session.SelfInfo is null)
            {
                _app.Db.UpdateMessageStatus(messageId, MessageStatus.Failed);
                Updated(messageId, key);
                return;
            }
            uint ts;
            if (preserveTimestamp) ts = (uint)msg.Timestamp;
            else { ts = Bytes.NowEpoch(); _app.Db.UpdateMessageTimestamp(messageId, ts); }
            var wireTime = DateTimeOffset.FromUnixTimeSeconds(ts);
            // Attempts on the known path, then (with "Fall back to flood") the path is cleared once and the flood attempts follow.
            var budget = DmSendBudget.From(_app.Settings.Current);
            var maxAttempts = budget.TotalAttempts;
            var pending = new PendingAck { MessageId = messageId, ContactId = contactId };
            _pendingAcks[messageId] = pending;
            var attempts = 0;
            MessageSentInfo? lastSent = null;
            var initialPathLen = contact.OutPathLength;

            _app.Db.UpdateMessageStatus(messageId, MessageStatus.Sending);
            Updated(messageId, key);

            // The connection went away before the radio confirmed it: keep the message (and its time stamp) pending,
            // to be sent again when this radio is back, instead of failing it.
            void KeepPending()
            {
                pending.LoopFinished = true;
                _pendingAcks.TryRemove(messageId, out _);
                if (pending.Delivered) return;
                if (_app.Db.UpdateMessageStatusUnlessDelivered(messageId, MessageStatus.Pending)) Updated(messageId, key);
                _interrupted[messageId] = (contact.RadioId, contactId);
                _app.Log.Info("Messages", $"DM to {contact.DisplayName} interrupted by the disconnect; it stays queued");
            }

            while (attempts < maxAttempts)
            {
                if (pending.Delivered) break;
                if (attempts > 0)
                {
                    _app.Db.UpdateMessageRetry(messageId, MessageStatus.Retrying, attempts - 1, maxAttempts - 1);
                    Updated(messageId, key);
                }
                if (budget.ResetsPathBefore(attempts) && !(_app.Db.GetContact(contactId) ?? contact).IsFloodRouted)
                {
                    try
                    {
                        await session.ResetPathAsync(contact.PublicKey).ConfigureAwait(false);
                        _app.Log.Info("Messages", $"Reset path to flood for {contact.DisplayName} after {attempts} attempts");
                        if (await session.GetContactAsync(contact.PublicKey).ConfigureAwait(false) is { } updated)
                            _app.Db.SaveContactFrame(contact.RadioId, updated);
                        _app.Notify(DataKind.Contacts);
                    }
                    catch (Exception ex) { _app.Log.Warn("Messages", "Path reset failed: " + ex.Message); }
                }
                var predicted = AckCodeBuilder.ExpectedAck(ts, (byte)attempts, msg.Text, session.SelfInfo!.PublicKey);
                pending.Codes.Add(predicted.ToHex());
                MessageSentInfo sent;
                try
                {
                    var attempt = (byte)attempts;
                    sent = await _app.Channels.SendDirectScopedAsync(session,
                        () => SendWithPoolBackoffAsync(() => session.SendMessageAsync(contact.PublicKey.Prefix(6), msg.Text, wireTime, attempt))).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (!session.IsRunning || pending.Interrupted) { KeepPending(); return; }
                    _app.Log.Warn("Messages", $"DM send failed: {ex.Message}");
                    _pendingAcks.TryRemove(messageId, out _);
                    _app.Db.UpdateMessageStatus(messageId, MessageStatus.Failed);
                    Updated(messageId, key);
                    return;
                }
                lastSent = sent;
                pending.Codes.Add(sent.ExpectedAck.ToHex());
                pending.SentAt = DateTimeOffset.UtcNow;
                var ackTimeout = TimeSpan.FromMilliseconds(Math.Max(1000, sent.SuggestedTimeoutMs * 1.2));
                pending.Timeout = ackTimeout;
                if (attempts == 0) { _app.Db.UpdateMessageAck(messageId, sent.AckCodeUInt32, MessageStatus.Sent); Updated(messageId, key); }
                if (isResend && attempts == 0) _app.Db.IncrementSendCount(messageId);
                var deadline = DateTimeOffset.UtcNow + ackTimeout;
                while (!pending.Delivered && DateTimeOffset.UtcNow < deadline && session.IsRunning && !pending.Interrupted)
                    await Task.Delay(100).ConfigureAwait(false);
                if (pending.Delivered) break;
                attempts++;
                if (!session.IsRunning || pending.Interrupted) break;
            }

            if (!pending.Delivered && (!session.IsRunning || pending.Interrupted))
            {
                KeepPending();
                return;
            }
            pending.LoopFinished = true;
            if (pending.Delivered)
            {
                _pendingAcks.TryRemove(messageId, out _);
            }
            else if (lastSent is not null)
            {
                // Keep listening for a late ACK; the expiry timer fails it afterwards.
                _app.Db.UpdateMessageStatus(messageId, MessageStatus.Sent);
                Updated(messageId, key);
                EnsureAckTimer();
            }
            if (_app.Session is { IsRunning: true } s2)
            {
                try
                {
                    if (await s2.GetContactAsync(contact.PublicKey).ConfigureAwait(false) is { } updated && updated.OutPathLength != initialPathLen)
                    {
                        _app.Db.SaveContactFrame(contact.RadioId, updated);
                        _app.Notify(DataKind.Contacts);
                    }
                }
                catch { /* informational */ }
            }
        }
        finally
        {
            gate.Release();
            _inFlight.TryRemove(messageId, out _);
        }
    }

    private static async Task<T> SendWithPoolBackoffAsync<T>(Func<Task<T>> send)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await send().ConfigureAwait(false); }
            catch (MeshCoreException ex) when (ex.Kind == MeshCoreErrorKind.DeviceError && ex.FirmwareError is ErrorCode.TableFull or ErrorCode.NotFound && attempt < 3)
            {
                var delay = 500 * Math.Pow(2, attempt) * (0.8 + Random.Shared.NextDouble() * 0.4);
                await Task.Delay(TimeSpan.FromMilliseconds(delay)).ConfigureAwait(false);
            }
        }
    }

    private async Task SendWithPoolBackoffAsync(Func<Task> send) =>
        await SendWithPoolBackoffAsync<object>(async () => { await send().ConfigureAwait(false); return true; }).ConfigureAwait(false);

    internal void HandleAck(byte[] code, uint? tripTime)
    {
        var hex = code.ToHex();
        foreach (var p in _pendingAcks.Values)
        {
            if (p.Delivered || !p.Codes.Contains(hex)) continue;
            p.Delivered = true;
            var rtt = tripTime ?? (uint)(DateTimeOffset.UtcNow - p.SentAt).TotalMilliseconds;
            _app.Db.UpdateMessageAck(p.MessageId, code.ReadUInt32LE(0), MessageStatus.Delivered, rtt);
            _app.Db.UpdateContactLastMessage(p.ContactId, Time.Now());
            if (p.LoopFinished) _pendingAcks.TryRemove(p.MessageId, out _);
            Updated(p.MessageId, DmKey(p.ContactId));
            return;
        }
        // Also covers room posts, which use the session retry helper.
        _app.Rooms.HandleAck(code);
    }

    private void EnsureAckTimer()
    {
        _ackTimer ??= new Timer(_ => CheckExpiredAcks(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    private void CheckExpiredAcks()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var p in _pendingAcks.Values.ToList())
        {
            if (p.Delivered || !p.LoopFinished) continue;
            var deadline = p.Timeout > AckGiveUpWindow ? p.Timeout : AckGiveUpWindow;
            if (now - p.SentAt <= deadline) continue;
            if (_pendingAcks.TryRemove(p.MessageId, out _) && _app.Db.UpdateMessageStatusUnlessDelivered(p.MessageId, MessageStatus.Failed))
                Updated(p.MessageId, DmKey(p.ContactId));
        }
    }

    internal void OnDisconnected()
    {
        foreach (var p in _pendingAcks.Values.ToList())
        {
            if (!p.LoopFinished)
            {
                // Still being sent (waiting for its ACK or a retry): the send loop keeps it pending for a replay.
                p.Interrupted = true;
                continue;
            }
            _pendingAcks.TryRemove(p.MessageId, out _);
            if (!p.Delivered && _app.Db.UpdateMessageStatusUnlessDelivered(p.MessageId, MessageStatus.Failed))
                Updated(p.MessageId, DmKey(p.ContactId));
        }
        lock (_pendingReactions) _pendingReactions.Clear();
    }

    /// <summary>Direct messages kept pending after a disconnect (sent again when their radio reconnects).</summary>
    public int InterruptedCount => _interrupted.Count;

    /// <summary>
    /// After connecting: direct messages whose send the disconnect cut off are sent again (same time stamp, so the
    /// recipient sees one message). Messages left pending by an earlier run are marked failed so the user can retry them.
    /// </summary>
    internal void ResumePendingAfterConnect()
    {
        var radioId = _app.RadioId;
        if (radioId is null) return;
        var pendingRows = _app.Db.GetPendingOutgoing(radioId);
        foreach (var m in pendingRows)
        {
            if (m.ContactId is { } contactId && _interrupted.TryGetValue(m.Id, out var origin) && origin.RadioId == radioId
                && _interrupted.TryRemove(m.Id, out _))
            {
                _ = Task.Run(() => ReplayInterruptedAsync(m.Id, contactId));
                continue;
            }
            if (_inFlight.ContainsKey(m.Id)) continue;
            _app.Db.UpdateMessageStatus(m.Id, MessageStatus.Failed);
            Updated(m.Id, m.ContactId is { } c ? DmKey(c) : ChannelKey(m.ChannelIndex ?? 0));
        }
        // Rows deleted (or delivered) meanwhile.
        foreach (var id in _interrupted.Where(e => e.Value.RadioId == radioId).Select(e => e.Key).ToList())
            if (_app.Db.GetMessage(id) is not { Status: (int)MessageStatus.Pending }) _interrupted.TryRemove(id, out _);
    }

    private async Task ReplayInterruptedAsync(string messageId, string contactId)
    {
        // The cut-off send may still be unwinding.
        for (var i = 0; i < 100 && _inFlight.ContainsKey(messageId); i++) await Task.Delay(50).ConfigureAwait(false);
        _app.Log.Info("Messages", "Sending a direct message the disconnect interrupted");
        await SendDirectLoopAsync(messageId, contactId, preserveTimestamp: true).ConfigureAwait(false);
    }

    // MARK: Channels

    /// <summary>Queues a channel message. A picture or tune goes out as channel data when the radio can send that.</summary>
    public MessageRecord QueueChannelMessage(int channelIndex, string text)
    {
        if (ChannelDraft(text) is { } draft)
        {
            if (!draft.IsSendable) throw new MessageServiceException(DraftProblem(draft));
            text = draft.Tune?.CanonicalText ?? (draft.AsData ? McoCodec.TextFromAppPayload(McoCodec.ChannelAppPayload(text)) : text.Trim());
        }
        else if (text.Utf8Length() > MaxChannelMessageBytes) throw new MessageServiceException(L.F("Message is too long (max {0} bytes on channels).", MaxChannelMessageBytes));
        var radioId = _app.RequireRadioId();
        var msg = new MessageRecord
        {
            RadioId = radioId,
            ChannelIndex = channelIndex,
            Text = text,
            Timestamp = Bytes.NowEpoch(),
            Direction = (int)MessageDirection.Outgoing,
            Status = (int)MessageStatus.Pending,
            SenderName = _app.SelfName,
        };
        _app.Db.SaveMessage(msg);
        _app.Db.UpdateChannelLastMessage(radioId, channelIndex, Time.Now());
        _app.Notify(DataKind.Messages, ChannelKey(channelIndex), msg.Id);
        _app.Notify(DataKind.Conversations);
        _ = Task.Run(() => SendChannelAsync(msg.Id, channelIndex, preserveTimestamp: true));
        return msg;
    }

    /// <summary>What the picture or tune in a channel's message box can be sent as (null: ordinary text).</summary>
    public RichDraft? ChannelDraft(string text) => RichDraft.ForChannel(text, _app.SelfName, _app.Capabilities?.SupportsChannelData);

    public static string DraftProblem(RichDraft d) => d.State switch
    {
        RichDraftState.TooLarge when d.IsTune => L.F("This tune is too large to send ({0} of {1} bytes).", d.Bytes, d.MaxBytes),
        RichDraftState.TooLarge => L.F("This image is too large to send ({0} of {1} bytes).", d.Bytes, d.MaxBytes),
        RichDraftState.NeedsFirmware when d.IsTune => L.T("This tune needs radio firmware 1.15 or later."),
        RichDraftState.NeedsFirmware => L.T("This image needs radio firmware 1.15 or later."),
        RichDraftState.Unsupported => L.T("Unsupported image format"),
        RichDraftState.Damaged => L.T("Damaged image"),
        _ => "",
    };

    /// <summary>The data packet a channel message is sent as; null for text.</summary>
    private (ushort Type, byte[] Data)? DatagramFor(MessageRecord m, uint sendTime)
    {
        if (_app.Capabilities?.SupportsChannelData != true) return McoCodec.IsChannelDataText(m.Text)
            ? throw new MessageServiceException(L.T("This image needs radio firmware 1.15 or later.")) : null;
        var name = m.SenderName ?? _app.SelfName;
        var (type, data) = McoCodec.IsImageText(m.Text) ? (ChannelAppData.PictureType, ChannelAppData.PicturePacket(m.Text, name))
            : SeqCodec.IsTune(m.Text) && SeqCodec.RawPayload(m.Text) is { } tune ? (ChannelAppData.TuneType, ChannelAppData.TunePacket(tune, name, sendTime))
            : (default, null!);
        if (data is null) return null;
        return data.Length <= ChannelAppData.MaxSendBytes ? (type, data) : throw new MessageServiceException(L.T("Message is too long."));
    }

    public void ResendChannel(string messageId)
    {
        var m = _app.Db.GetMessage(messageId);
        if (m?.ChannelIndex is not { } idx) return;
        _app.Db.ResetHeardRepeats(messageId);
        _ = Task.Run(() => SendChannelAsync(messageId, idx, preserveTimestamp: false, isResend: true));
    }

    private async Task SendChannelAsync(string messageId, int channelIndex, bool preserveTimestamp, bool isResend = false)
    {
        var key = ChannelKey(channelIndex);
        var gate = LockFor(key);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var msg = _app.Db.GetMessage(messageId);
            if (msg is null) return;
            var session = _app.Session;
            if (session is null || !session.IsRunning)
            {
                _app.Db.UpdateMessageStatus(messageId, MessageStatus.Failed);
                Updated(messageId, key);
                return;
            }
            uint ts = preserveTimestamp ? (uint)msg.Timestamp : Bytes.NowEpoch();
            if (!preserveTimestamp) _app.Db.UpdateMessageTimestamp(messageId, ts);
            _app.Db.UpdateMessageStatus(messageId, MessageStatus.Sending);
            Updated(messageId, key);
            try
            {
                // Repeaters drop a packet they've already passed on, so a picture sent again needs a new number.
                if (isResend && McoCodec.IsImageText(msg.Text)) msg.Text = McoCodec.RefreshNonce(msg.Text);
                var data = DatagramFor(msg, ts);
                if (data is { } packet || isResend || msg.IsDatagram)
                    _app.Db.UpdateMessageContent(messageId, msg.Text, data?.Type, data?.Data);
                // The channel's region is set right before the message (also for retries and notification replies).
                await _app.Channels.SendChannelScopedAsync(session, channelIndex, () => SendWithPoolBackoffAsync(() => data is { } d
                    ? session.SendChannelDataAsync((byte)channelIndex, d.Type, d.Data)
                    : session.SendChannelMessageAsync((byte)channelIndex, msg.Text, DateTimeOffset.FromUnixTimeSeconds(ts)))).ConfigureAwait(false);
                _app.Db.UpdateMessageStatus(messageId, MessageStatus.Sent);
                if (isResend) _app.Db.IncrementSendCount(messageId);
            }
            catch (Exception ex)
            {
                _app.Log.Warn("Messages", "Channel send failed: " + ex.Message);
                _app.Db.UpdateMessageStatus(messageId, MessageStatus.Failed);
            }
            Updated(messageId, key);
        }
        finally { gate.Release(); }
    }

    public void DeleteMessage(MessageRecord m)
    {
        _app.Db.DeleteMessage(m.Id);
        _interrupted.TryRemove(m.Id, out _);
        var key = m.ContactId is { } c ? DmKey(c) : ChannelKey(m.ChannelIndex ?? 0);
        _app.Notify(DataKind.Messages, key, m.Id);
        _app.Notify(DataKind.Conversations);
    }

    // MARK: Reactions

    public async Task SendReactionAsync(MessageRecord target, string emoji)
    {
        var radioId = _app.RequireRadioId();
        var session = _app.RequireSession();
        string text;
        if (target.ChannelIndex is { } idx)
        {
            var targetSender = target.IsOutgoing ? _app.SelfName : target.SenderName ?? "";
            text = $"@[{targetSender}]{emoji}\n{ReactionParser.HashOf(target)}";
            var reaction = text;
            await _app.Channels.SendChannelScopedAsync(session, idx,
                () => SendWithPoolBackoffAsync(() => session.SendChannelMessageAsync((byte)idx, reaction, DateTimeOffset.UtcNow))).ConfigureAwait(false);
        }
        else if (target.ContactId is { } cid)
        {
            var contact = _app.Db.GetContact(cid) ?? throw new MessageServiceException(L.T("Contact not found"));
            text = ReactionParser.BuildDmReaction(emoji, target.Text, target.WireTimestamp);
            var reaction = text;
            await _app.Channels.SendDirectScopedAsync(session, () => session.SendMessageAsync(contact.PublicKey.Prefix(6), reaction, DateTimeOffset.UtcNow)).ConfigureAwait(false);
        }
        else return;
        // Saved with the summary of the rows as they are now (another reaction may have arrived meanwhile).
        if (_app.Db.AdmitReaction(new ReactionRecord
            {
                MessageId = target.Id,
                RadioId = radioId,
                Emoji = emoji,
                SenderName = _app.SelfName,
                MessageHash = ReactionParser.HashOf(target),
                RawText = text,
                ContactId = target.ContactId,
                ChannelIndex = target.ChannelIndex,
                IsOutgoing = true,
            }) is not null)
            Updated(target.Id, target.ContactId is { } c2 ? DmKey(c2) : ChannelKey(target.ChannelIndex!.Value));
        RememberEmoji(emoji);
    }

    internal void RememberEmoji(string emoji) => _app.Settings.Update(s =>
    {
        s.RecentEmoji.Remove(emoji);
        s.RecentEmoji.Insert(0, emoji);
        if (s.RecentEmoji.Count > 12) s.RecentEmoji.RemoveRange(12, s.RecentEmoji.Count - 12);
    });

    /// <summary>Saves a received reaction and its message's summary together; false if it was a repeat or the message is gone.</summary>
    private bool PersistReaction(ReactionRecord r, string key)
    {
        if (_app.Db.AdmitReaction(r) is not { Inserted: true }) return false;
        Updated(r.MessageId, key);
        return true;
    }

    private bool HandleDmReaction(string text, ContactRecord contact, string radioId)
    {
        var key = DmKey(contact.Id);
        var now = Bytes.NowEpoch();
        if (MeshCoreOpenReactionParser.Parse(text) is { } mco)
        {
            foreach (var c in DmCandidates(contact.Id, now))
                if (MeshCoreOpenReactionParser.ComputeReactionHash(c.WireTimestamp, null, c.Text) == mco.DartHash)
                {
                    PersistReaction(new ReactionRecord { MessageId = c.Id, RadioId = radioId, Emoji = mco.Emoji, SenderName = contact.DisplayName, MessageHash = mco.DartHash, RawText = text, ContactId = contact.Id }, key);
                    break;
                }
            return true;
        }
        if (MeshCoreOpenReactionParser.ParseV1(text) is { } v1)
        {
            foreach (var c in DmCandidates(contact.Id, v1.TimestampSeconds))
                if (MeshCoreOpenReactionParser.DartStringHash(c.Text) == v1.TextHash)
                {
                    PersistReaction(new ReactionRecord { MessageId = c.Id, RadioId = radioId, Emoji = v1.Emoji, SenderName = contact.DisplayName, MessageHash = $"{v1.TimestampSeconds}", RawText = text, ContactId = contact.Id }, key);
                    break;
                }
            return true;
        }
        if (ReactionParser.ParseDm(text) is not { } parsed) return false;
        var target = _app.Db.GetDirectMessages(contact.Id, 500).LastOrDefault(m =>
            !ReactionParser.IsReactionText(m.Text, true) && ReactionParser.GenerateMessageHash(m.Text, m.WireTimestamp) == parsed.MessageHash);
        if (target is not null)
            PersistReaction(new ReactionRecord { MessageId = target.Id, RadioId = radioId, Emoji = parsed.Emoji, SenderName = contact.DisplayName, MessageHash = parsed.MessageHash, RawText = text, ContactId = contact.Id }, key);
        else
            QueuePending(key, null, parsed, contact.DisplayName, text, radioId, null, contact.Id);
        return true;
    }

    private IEnumerable<MessageRecord> DmCandidates(string contactId, uint anchor) =>
        _app.Db.GetDirectMessages(contactId, 200).Where(m => Math.Abs((long)m.WireTimestamp - anchor) <= ReactionWindowSeconds && !ReactionParser.IsReactionText(m.Text, true)).Reverse();

    private IEnumerable<MessageRecord> ChannelCandidates(string radioId, int idx, uint anchor) =>
        _app.Db.GetChannelMessages(radioId, idx, 200).Where(m => !m.IsDatagram && Math.Abs((long)m.WireTimestamp - anchor) <= ReactionWindowSeconds && !ReactionParser.IsReactionText(m.Text, false)).Reverse();

    private bool HandleChannelReaction(string text, byte channelIndex, string? sender, string radioId)
    {
        var key = ChannelKey(channelIndex);
        var senderName = sender ?? "Unknown";
        var selfName = _app.SelfName;
        string? CandidateSender(MessageRecord m) => m.IsOutgoing ? (selfName.Length == 0 ? null : selfName) : m.SenderName;
        if (MeshCoreOpenReactionParser.Parse(text) is { } mco)
        {
            foreach (var c in ChannelCandidates(radioId, channelIndex, Bytes.NowEpoch()))
                if (MeshCoreOpenReactionParser.ComputeReactionHash(c.WireTimestamp, CandidateSender(c), c.Text) == mco.DartHash)
                {
                    PersistReaction(new ReactionRecord { MessageId = c.Id, RadioId = radioId, Emoji = mco.Emoji, SenderName = senderName, MessageHash = mco.DartHash, RawText = text, ChannelIndex = channelIndex }, key);
                    break;
                }
            return true;
        }
        if (MeshCoreOpenReactionParser.ParseV1(text) is { } v1)
        {
            foreach (var c in ChannelCandidates(radioId, channelIndex, v1.TimestampSeconds))
            {
                if (CandidateSender(c) is { } n && MeshCoreOpenReactionParser.DartStringHash(n) != v1.SenderNameHash) continue;
                if (MeshCoreOpenReactionParser.DartStringHash(c.Text) != v1.TextHash) continue;
                PersistReaction(new ReactionRecord { MessageId = c.Id, RadioId = radioId, Emoji = v1.Emoji, SenderName = senderName, MessageHash = $"{v1.TimestampSeconds}", RawText = text, ChannelIndex = channelIndex }, key);
                break;
            }
            return true;
        }
        if (ReactionParser.Parse(text) is not { } parsed) return false;
        var target = _app.Db.GetChannelMessages(radioId, channelIndex, 500).LastOrDefault(m =>
            string.Equals(CandidateSender(m), parsed.TargetSender, StringComparison.Ordinal) &&
            ReactionParser.HashOf(m) == parsed.MessageHash);
        if (target is not null)
            PersistReaction(new ReactionRecord { MessageId = target.Id, RadioId = radioId, Emoji = parsed.Emoji, SenderName = senderName, MessageHash = parsed.MessageHash, RawText = text, ChannelIndex = channelIndex }, key);
        else
            QueuePending(key, parsed, null, senderName, text, radioId, channelIndex, null);
        return true;
    }

    private void QueuePending(string key, ParsedReaction? ch, ParsedDmReaction? dm, string sender, string raw, string radioId, int? channelIndex, string? contactId)
    {
        lock (_pendingReactions)
        {
            _pendingReactions.Add((key, ch, dm, sender, raw, radioId, channelIndex, contactId));
            if (_pendingReactions.Count > 100) _pendingReactions.RemoveAt(0);
        }
    }

    private void ApplyPendingReactions(string key, MessageRecord msg, string? senderName)
    {
        List<(string Key, ParsedReaction? Channel, ParsedDmReaction? Dm, string Sender, string Raw, string RadioId, int? ChannelIndex, string? ContactId)> matches;
        var hash = ReactionParser.HashOf(msg);
        lock (_pendingReactions)
        {
            matches = _pendingReactions.Where(p => p.Key == key &&
                ((p.Dm is not null && p.Dm.MessageHash == hash) ||
                 (p.Channel is not null && p.Channel.MessageHash == hash && p.Channel.TargetSender == senderName))).ToList();
            foreach (var m in matches) _pendingReactions.Remove(m);
        }
        foreach (var p in matches)
            PersistReaction(new ReactionRecord
            {
                MessageId = msg.Id, RadioId = p.RadioId, Emoji = p.Channel?.Emoji ?? p.Dm!.Emoji, SenderName = p.Sender,
                MessageHash = hash, RawText = p.Raw, ContactId = p.ContactId, ChannelIndex = p.ChannelIndex,
            }, key);
    }
}
