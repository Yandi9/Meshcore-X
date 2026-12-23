using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC1.Core.Data;
using MC1.Core.Models;
using MC1.Core.Services;
using MC1.Core.Utilities;
using MeshCore;

namespace MC1.Windows.ViewModels;

public enum ChatFilter { All, Unread, Direct, Channels, Rooms }

public sealed partial class ConversationListItem : ObservableObject
{
    public required string Key { get; init; }
    public required string Title { get; init; }
    public string Preview { get; init; } = "";
    public string TimeText { get; init; } = "";
    public long SortKey { get; init; }
    public int Unread { get; init; }
    public int Mentions { get; init; }
    public bool IsMuted { get; init; }
    /// <summary>Only mentions notify.</summary>
    public bool IsMentionsOnly { get; init; }
    /// <summary>Channels and rooms can notify for mentions only.</summary>
    public bool CanSetMentionsOnly => Kind is ChatFilter.Channels && !IsMentionsOnly;
    public bool CanNotifyAll => IsMuted || IsMentionsOnly;
    /// <summary>Pinned on this PC (listed under "Pinned"); not the radio's favourite flag.</summary>
    public bool IsPinned { get; init; }
    public bool IsRoomConnected { get; init; }
    public required string IconKey { get; init; }
    public required string AvatarText { get; init; }
    public string? Emoji { get; init; }
    public string? AvatarIcon => ShowIcon ? IconKey : null;
    public required string AvatarColor { get; init; }
    public ChatFilter Kind { get; init; }
    /// <summary>Unread messages or unseen mentions (a chat marked unread counts one).</summary>
    public bool IsUnread => Unread > 0 || Mentions > 0;
    public bool HasUnread => IsUnread;
    public bool HasUnreadMuted => Unread > 0 && IsMuted;
    public bool HasUnreadActive => IsUnread && !IsMuted;
    public bool ShowCountBadge => Unread > 0 && !IsMuted;
    public bool HasMentions => Mentions > 0;
    public string UnreadText => Unread > 99 ? "99+" : Unread.ToString();
    public bool ShowIcon => Kind != ChatFilter.Direct;
}

/// <summary>A heading in the chat list ("Pinned", "Chats"), shown when some of the listed chats are pinned.</summary>
public sealed record ChatSectionHeader(string Title);

public sealed partial class ChatsViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _main;
    private readonly Debouncer _reload;
    private List<ConversationListItem> _all = new();
    private bool _visible = true;

    public ChatsViewModel(MainWindowViewModel main)
    {
        _main = main;
        _reload = new Debouncer(TimeSpan.FromMilliseconds(150), Reload);
        OnData(c =>
        {
            if (c.Kind is DataKind.Conversations or DataKind.Contacts or DataKind.Channels or DataKind.Rooms or DataKind.Sessions or DataKind.Radio)
                _reload.Trigger();
        });
    }

    /// <summary>The chats shown (after search and filter), in list order.</summary>
    public ObservableCollection<ConversationListItem> Conversations { get; } = new();
    /// <summary>What the list shows: <see cref="Conversations"/> with "Pinned" and "Chats" headings when some are pinned.</summary>
    public ObservableCollection<object> ListRows { get; } = new();
    /// <summary>Every conversation regardless of the current search/filter.</summary>
    public IReadOnlyList<ConversationListItem> AllItems => _all;

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private ChatFilter _filter = ChatFilter.All;
    [ObservableProperty] private ConversationListItem? _selected;
    [ObservableProperty] private ConversationViewModel? _active;
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private int _totalUnread;
    [ObservableProperty] private string _unreadSummary = "";
    [ObservableProperty] private string _emptyTitle = "";
    [ObservableProperty] private string _emptyHint = "";
    /// <summary>The empty list offers "New chat" (no chats at all) or "Clear filter" (a filter hides them all).</summary>
    [ObservableProperty] private bool _emptyOffersNewChat;
    [ObservableProperty] private bool _emptyOffersClearFilter;

    public IReadOnlyList<ChatFilter> Filters { get; } = Enum.GetValues<ChatFilter>();

    partial void OnSearchChanged(string value)
    {
        // Results of another search don't belong to this one.
        _searchRun?.Cancel();
        if (value.Trim().Length == 0) { _hits = []; IsSearchingMessages = false; }
        ApplyFilter();
        if (value.Trim().Length > 0) (_searchSoon ??= new Debouncer(TimeSpan.FromMilliseconds(250), () => _ = SearchMessagesAsync())).Trigger();
    }

    // MARK: Searching the messages of every chat

    private Debouncer? _searchSoon;
    private CancellationTokenSource? _searchRun;
    private IReadOnlyList<MessageHitItem> _hits = [];

    /// <summary>The saved messages are being searched.</summary>
    [ObservableProperty] private bool _isSearchingMessages;

    private async Task SearchMessagesAsync()
    {
        _searchRun?.Cancel();
        var run = _searchRun = new CancellationTokenSource();
        var query = new MessageSearchQuery(Search);
        if (query.IsEmpty || Core.RadioId is not { } radio) return;
        IsSearchingMessages = true;
        try
        {
            // The filter chosen above the list holds for messages too.
            var filter = Filter;
            var hits = await Task.Run(() => Core.Db.SearchAllMessages(radio, query, filter is not (ChatFilter.Channels or ChatFilter.Rooms),
                filter is not (ChatFilter.Direct or ChatFilter.Rooms), filter is not (ChatFilter.Direct or ChatFilter.Channels), 200, run.Token), run.Token);
            if (run.IsCancellationRequested) return;
            _hits = hits.Select(h => MessageHitItem.From(h, query)).ToList();
            IsSearchingMessages = false;
            ApplyFilter();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Core.Log.Warn("Search", ex.Message);
            if (!run.IsCancellationRequested) IsSearchingMessages = false;
        }
    }

    /// <summary>Opens the chat at the found message; the results stay so another can be picked.</summary>
    public void OpenHit(MessageHitItem item)
    {
        if (Active?.Key != item.Hit.ConversationKey)
        {
            Active?.Deactivate();
            Active = ConversationViewModel.Create(item.Hit.ConversationKey, _main);
            Active?.Activate(_visible);
            _rebuilding = true;
            try { Selected = Conversations.FirstOrDefault(c => c.Key == item.Hit.ConversationKey); }
            finally { _rebuilding = false; }
        }
        Active?.SearchAt(Search, item.Hit.MessageId);
    }

    partial void OnFilterChanged(ChatFilter value)
    {
        ApplyFilter();
        if (Search.Trim().Length > 0) _searchSoon?.Trigger();
    }

    private bool _rebuilding;
    private object? _selectedRow;

    /// <summary>The highlighted row of the list: a chat, or a found message.</summary>
    public object? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (!SetProperty(ref _selectedRow, value) || _rebuilding) return;
            if (value is MessageHitItem hit) OpenHit(hit);
            else Selected = value as ConversationListItem;
        }
    }

    partial void OnSelectedChanged(ConversationListItem? oldValue, ConversationListItem? newValue)
    {
        if (_rebuilding) return;
        SetProperty(ref _selectedRow, newValue, nameof(SelectedRow));
        if (newValue is not null && Active is not null && Active.Key == newValue.Key) return;
        Active?.Deactivate();
        Active = newValue is null ? null : ConversationViewModel.Create(newValue.Key, _main);
        Active?.Activate(_visible);
        if (Active is null && Core.Settings.Current.LastConversation is not null) Core.Settings.Update(s => s.LastConversation = null);
    }

    public void SetVisible(bool visible)
    {
        _visible = visible;
        Active?.SetOpen(visible);
    }

    /// <summary>The open chat's row was clicked again: a chat marked unread while open counts as opened now.</summary>
    public void ReopenActive(string key)
    {
        if (Active is { } a && a.Key == key) a.ReleaseUnreadHold();
    }

    public void OpenByKey(string key)
    {
        Reload();
        var item = _all.FirstOrDefault(c => c.Key == key);
        if (item is null) return;
        Filter = ChatFilter.All;
        Search = "";
        Selected = Conversations.FirstOrDefault(c => c.Key == key) ?? item;
        ReopenActive(key);
    }

    public void Reload()
    {
        var radioId = Core.RadioId;
        if (radioId is null)
        {
            _all = new();
            ApplyFilter();
            return;
        }
        var db = Core.Db;
        var last = db.GetLastMessages(radioId);
        var list = new List<ConversationListItem>();
        foreach (var c in db.GetContacts(radioId))
        {
            if (c.IsBlocked) continue;
            last.TryGetValue(c.Id, out var m);
            if (m is null && c.UnreadCount == 0 && c.DraftText is null) continue;
            list.Add(new ConversationListItem
            {
                Key = MessageService.DmKey(c.Id),
                Title = c.DisplayName,
                Preview = m is null ? "" : m.IsOutgoing ? L.F("You: {0}", OneLine(m.Text)) : OneLine(m.Text),
                TimeText = m is null ? "" : Formatters.RelativeTime(m.Date),
                SortKey = Math.Max(c.LastMessageAt, m?.SortDate ?? 0),
                Unread = c.UnreadCount,
                Mentions = c.UnreadMentions,
                IsMuted = c.IsMuted,
                IsPinned = c.IsPinned,
                IconKey = Formatters.ContactIcon(c.ContactType),
                AvatarText = Formatters.Initials(c.DisplayName),
                Emoji = Formatters.AvatarEmoji(c.DisplayName),
                AvatarColor = Formatters.ColorFor(c.PublicKeyHex),
                Kind = ChatFilter.Direct,
            });
        }
        foreach (var ch in db.GetChannels(radioId))
        {
            last.TryGetValue("ch:" + ch.Idx, out var m);
            list.Add(new ConversationListItem
            {
                Key = MessageService.ChannelKey(ch.Idx),
                Title = ch.DisplayName,
                Preview = m is null ? (ch.IsPublic ? L.T("Public channel") : ch.IsHashtag ? L.T("Hashtag channel") : L.T("Private channel"))
                    : m.IsOutgoing ? L.F("You: {0}", OneLine(m.Text)) : (m.SenderName ?? "?") + ": " + OneLine(m.Text),
                TimeText = m is null ? "" : Formatters.RelativeTime(m.Date),
                SortKey = Math.Max(ch.LastMessageAt, m?.SortDate ?? 0),
                Unread = ch.UnreadCount,
                Mentions = ch.UnreadMentions,
                IsMuted = ch.IsMuted,
                IsMentionsOnly = ch.NotificationLevel == (int)NotificationLevel.MentionsOnly,
                IsPinned = ch.IsPinned,
                IconKey = ch.IsPublic ? "Icon.Earth" : ch.IsHashtag ? "Icon.Pound" : "Icon.Lock",
                AvatarText = ch.IsHashtag ? "#" : Formatters.Initials(ch.DisplayName),
                AvatarColor = ch.IsPublic ? "#22A559" : Formatters.ColorFor(ch.Secret.ToHex()),
                Kind = ChatFilter.Channels,
            });
        }
        foreach (var r in db.GetRemoteSessions(radioId).Where(s => s.IsRoom))
        {
            var msgs = db.GetRoomMessages(r.Id, 1);
            var m = msgs.LastOrDefault();
            list.Add(new ConversationListItem
            {
                Key = MessageService.RoomKey(r.Id),
                Title = r.Name,
                Preview = m is null ? (r.IsConnected ? L.T("Room · signed in") : L.T("Room · not signed in"))
                    : m.IsFromSelf ? L.F("You: {0}", OneLine(m.Text)) : $"{m.AuthorName}: {OneLine(m.Text)}",
                TimeText = m is null ? "" : Formatters.RelativeTime(DateTimeOffset.FromUnixTimeSeconds(m.Timestamp)),
                SortKey = Math.Max(r.LastActivity, (m?.Timestamp ?? 0) * 1000),
                Unread = r.UnreadCount,
                IsMuted = r.NotificationLevel == (int)NotificationLevel.Muted,
                IsPinned = r.IsPinned,
                IsRoomConnected = r.IsConnected,
                IconKey = "Icon.ForumOutline",
                AvatarText = Formatters.Initials(r.Name),
                Emoji = Formatters.AvatarEmoji(r.Name),
                AvatarColor = "#F59E0B",
                Kind = ChatFilter.Rooms,
            });
        }
        // Pinned chats first (newest first among them), then the rest.
        _all = list.OrderByDescending(x => x.IsPinned).ThenByDescending(x => x.SortKey).ToList();
        TotalUnread = _all.Where(x => !x.IsMuted).Sum(x => x.Unread);
        var chats = _all.Count(x => x.Unread > 0);
        UnreadSummary = TotalUnread == 0 ? "" : L.Plural(chats, "{1} unread in {0} chat", "{1} unread in {0} chats", TotalUnread);
        ApplyFilter();
    }

    private static string OneLine(string s)
    {
        // Pictures, tunes and emergency codes by name rather than their code.
        s = MessagePreview.Text(s);
        // Shared contacts show as "Contact: name" rather than their long key.
        if (s.Contains('<')) s = string.Concat(LinkDetector.Tokenize(s).Select(t => t.Text));
        var t = s.Replace('\n', ' ').Replace('\r', ' ');
        return t.Length > 90 ? t[..90] + "…" : t;
    }

    /// <summary>
    /// The chats to list for a search and filter, like the iPhone app: a search looks through every chat whatever the
    /// filter (which stays selected), and a search of only spaces finds nothing rather than showing the filter.
    /// </summary>
    public static IReadOnlyList<ConversationListItem> FilterItems(IEnumerable<ConversationListItem> all, ChatFilter filter, string search)
    {
        if (search.Length > 0)
        {
            var q = search.Trim();
            if (q.Length == 0) return [];
            // What's written in them is found by the message search.
            return all.Where(c => c.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        }
        return all.Where(c => filter switch
        {
            ChatFilter.Unread => c.IsUnread && !c.IsMuted,
            ChatFilter.Direct => c.Kind == ChatFilter.Direct,
            ChatFilter.Channels => c.Kind == ChatFilter.Channels,
            ChatFilter.Rooms => c.Kind == ChatFilter.Rooms,
            _ => true,
        }).ToList();
    }

    private void ApplyFilter()
    {
        var items = FilterItems(_all, Filter, Search);
        var selectedKey = Active?.Key ?? Selected?.Key;
        var hitRow = SelectedRow as MessageHitItem;
        _rebuilding = true;
        try
        {
            Conversations.Clear();
            ListRows.Clear();
            var anyPinned = Search.Trim().Length == 0 && items.Any(i => i.IsPinned);
            var othersHeaded = false;
            if (anyPinned) ListRows.Add(new ChatSectionHeader(L.T("Pinned")));
            foreach (var i in items)
            {
                if (anyPinned && !i.IsPinned && !othersHeaded)
                {
                    ListRows.Add(new ChatSectionHeader(L.T("Chats")));
                    othersHeaded = true;
                }
                Conversations.Add(i);
                ListRows.Add(i);
            }
            if (Search.Trim().Length > 0 && _hits.Count > 0)
            {
                if (items.Count > 0) ListRows.Insert(0, new ChatSectionHeader(L.T("Conversations")));
                ListRows.Add(new ChatSectionHeader(L.T("Messages")));
                foreach (var h in _hits) ListRows.Add(h);
            }
            // Keep the active conversation without recreating it.
            Selected = selectedKey is null ? null : Conversations.FirstOrDefault(c => c.Key == selectedKey);
            SelectedRow = hitRow is not null && ListRows.Contains(hitRow) ? hitRow : Selected;
        }
        finally { _rebuilding = false; }
        IsEmpty = ListRows.Count == 0;
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        EmptyOffersNewChat = false;
        EmptyOffersClearFilter = false;
        if (Search.Length > 0)
        {
            if (IsSearchingMessages || Search.Trim().Length > 0 && _searchRun is null) { (EmptyTitle, EmptyHint) = (L.T("Searching saved messages…"), ""); return; }
            EmptyTitle = Search.Trim() is { Length: > 0 } q ? L.F("No results for “{0}”", q) : L.T("No results");
            EmptyHint = L.T("Check the spelling or try a new search.");
            return;
        }
        if (Filter != ChatFilter.All && _all.Count > 0)
        {
            (EmptyTitle, EmptyHint) = Filter switch
            {
                ChatFilter.Unread => (L.T("No unread messages"), L.T("You're all caught up.")),
                ChatFilter.Direct => (L.T("No direct messages"), L.T("Start a chat from Contacts.")),
                ChatFilter.Channels => (L.T("No channels"), L.T("Join or create a channel.")),
                _ => (L.T("No rooms"), L.T("Join a room from Contacts.")),
            };
            EmptyOffersClearFilter = true;
            return;
        }
        EmptyTitle = L.T("No conversations yet");
        EmptyHint = L.T("Connect your radio, then start a chat with a contact or join a channel.");
        EmptyOffersNewChat = true;
    }

    [RelayCommand]
    private void ClearFilter() => Filter = ChatFilter.All;

    [RelayCommand]
    private async Task NewChat()
    {
        var vm = new NewChatViewModel(this);
        await AppHost.Dialogs.ShowDialog(vm, L.T("New conversation"), 460, 560);
    }

    [RelayCommand]
    private void MarkRead(ConversationListItem item)
    {
        Core.Messages.MarkRead(item.Key);
        ReopenActive(item.Key);
    }

    /// <summary>"Mark as read" / "Mark as unread": an unread chat stays unread until it is opened.</summary>
    [RelayCommand]
    private async Task ToggleReadState(ConversationListItem item)
    {
        var markRead = Core.Messages.IsUnread(item.Key);
        await Guard(() =>
        {
            Core.Messages.SetReadState(item.Key, markRead);
            // The chat on screen stays unread until it is opened again (its row clicked, or a message sent).
            if (Active is { } a && a.Key == item.Key)
            {
                if (markRead) a.ReleaseUnreadHold();
                else a.HoldUnread();
            }
            return Task.CompletedTask;
        });
    }

    /// <summary>Pins the chat to the top of the list, or unpins it (on this PC; the radio's favourite flag is separate).</summary>
    [RelayCommand]
    private async Task TogglePin(ConversationListItem item)
    {
        // The row may be older than the saved pin (changed in the chat's details meanwhile): flip what is saved.
        var pinned = Core.Messages.IsPinned(item.Key);
        await Guard(() => { Core.Messages.SetPinned(item.Key, !pinned); return Task.CompletedTask; });
        Reload();
    }

    [RelayCommand]
    private void ToggleMute(ConversationListItem item)
    {
        SetLevel(item, item.IsMuted ? NotificationLevel.All : NotificationLevel.Muted);
    }

    [RelayCommand] private void MentionsOnly(ConversationListItem item) => SetLevel(item, NotificationLevel.MentionsOnly);
    [RelayCommand] private void NotifyAll(ConversationListItem item) => SetLevel(item, NotificationLevel.All);
    [RelayCommand] private void Mute(ConversationListItem item) => SetLevel(item, NotificationLevel.Muted);

    private static void SetLevel(ConversationListItem item, NotificationLevel level)
    {
        if (item.Key.StartsWith("dm:") && Core.Contacts.Get(item.Key[3..]) is { } c) Core.Contacts.SetNotificationLevel(c, level);
        else if (item.Key.StartsWith("ch:") && Core.RadioId is { } rid && Core.Db.GetChannel(rid, int.Parse(item.Key[3..])) is { } ch) Core.Channels.SetNotificationLevel(ch, level);
        else if (item.Key.StartsWith("room:") && Core.Db.GetRemoteSession(item.Key[5..]) is { } room) Core.Rooms.SetNotificationLevel(room, level);
        Core.Notify(DataKind.Conversations);
        // Muted chats don't count towards the unread totals (taskbar, tray, lock screen).
        Core.Messages.UpdateBadge();
    }

    [RelayCommand]
    private async Task ClearConversation(ConversationListItem item)
    {
        if (!await AppHost.Dialogs.Confirm(L.F("Clear {0}?", item.Title), L.T("Deletes this conversation's messages from this PC. Your radio and contacts aren't changed."), L.T("Clear"), true)) return;
        if (item.Key.StartsWith("dm:")) Core.Db.ClearDirectMessages(item.Key[3..]);
        else if (item.Key.StartsWith("ch:") && Core.RadioId is { } rid && Core.Db.GetChannel(rid, int.Parse(item.Key[3..])) is { } ch) Core.Channels.ClearMessages(ch);
        else if (item.Key.StartsWith("room:")) Core.Db.ClearRoomMessages(item.Key[5..]);
        Core.Messages.MarkRead(item.Key);
        Core.Notify(DataKind.Messages, item.Key);
        Core.Notify(DataKind.Conversations);
    }

    [RelayCommand]
    private async Task CustomizeAppearance(ConversationListItem item) =>
        await AppHost.Dialogs.ShowDialog(new ChatAppearanceViewModel(item.Key, L.F("Appearance · {0}", item.Title)), L.T("Chat appearance"), 860, 700);

    [RelayCommand]
    private void MarkAllRead()
    {
        foreach (var c in _all.Where(c => c.IsUnread)) Core.Messages.MarkRead(c.Key);
        Active?.ReleaseUnreadHold();
        Reload();
    }
}

/// <summary>Picker for starting a DM, joining a channel or opening a room.</summary>
public sealed partial class NewChatViewModel : ViewModelBase
{
    private readonly ChatsViewModel _chats;

    public NewChatViewModel(ChatsViewModel chats)
    {
        _chats = chats;
        _all = Core.Contacts.GetAll().Where(c => c.ContactType != ContactType.Repeater && !c.IsBlocked).OrderBy(c => c.DisplayName).ToList();
        ApplyFilter();
    }

    private readonly List<ContactRecord> _all;
    public ObservableCollection<ContactRecord> Contacts { get; } = new();
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _hashtag = "";
    [ObservableProperty] private string _privateName = "";
    [ObservableProperty] private string _channelLink = "";
    [ObservableProperty] private string? _error;
    public Action? Close { get; set; }

    partial void OnSearchChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        Contacts.Clear();
        foreach (var c in _all.Where(c => Search.Length == 0 || c.DisplayName.Contains(Search, StringComparison.OrdinalIgnoreCase))) Contacts.Add(c);
    }

    [RelayCommand]
    private async Task OpenContact(ContactRecord c)
    {
        if (c.ContactType == ContactType.Room)
        {
            Close?.Invoke();
            await RoomLoginFlow.JoinAsync(c);
            return;
        }
        Close?.Invoke();
        _chats.OpenByKeyForce(MessageService.DmKey(c.Id));
    }

    [RelayCommand]
    private async Task JoinHashtag()
    {
        Error = null;
        try
        {
            var ch = await Core.Channels.JoinHashtagAsync(Hashtag);
            Close?.Invoke();
            _chats.OpenByKeyForce(MessageService.ChannelKey(ch.Idx));
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    [RelayCommand]
    private async Task CreatePrivate()
    {
        Error = null;
        if (string.IsNullOrWhiteSpace(PrivateName)) { Error = L.T("Enter a channel name."); return; }
        try
        {
            var ch = await Core.Channels.CreatePrivateAsync(PrivateName.Trim());
            Close?.Invoke();
            _chats.OpenByKeyForce(MessageService.ChannelKey(ch.Idx));
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    [RelayCommand]
    private async Task JoinPublic()
    {
        Error = null;
        try
        {
            var ch = await Core.Channels.AddPublicAsync();
            Close?.Invoke();
            _chats.OpenByKeyForce(MessageService.ChannelKey(ch.Idx));
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    [RelayCommand]
    private async Task JoinFromLink()
    {
        Error = null;
        try
        {
            var ch = await Core.Channels.JoinFromUriAsync(ChannelLink);
            Close?.Invoke();
            _chats.OpenByKeyForce(MessageService.ChannelKey(ch.Idx));
        }
        catch (Exception ex) { Error = ex.Message; }
    }
}

public sealed partial class ChatsViewModel
{
    /// <summary>Opens a conversation even if it has no messages yet.</summary>
    public void OpenByKeyForce(string key)
    {
        Reload();
        var item = _all.FirstOrDefault(c => c.Key == key);
        if (item is null && key.StartsWith("dm:") && Core.Db.GetContact(key[3..]) is { } c)
        {
            item = new ConversationListItem
            {
                Key = key, Title = c.DisplayName, IconKey = Formatters.ContactIcon(c.ContactType),
                AvatarText = Formatters.Initials(c.DisplayName), Emoji = Formatters.AvatarEmoji(c.DisplayName), AvatarColor = Formatters.ColorFor(c.PublicKeyHex), Kind = ChatFilter.Direct,
                SortKey = long.MaxValue,
            };
            _all.Insert(0, item);
        }
        if (item is null) return;
        Filter = ChatFilter.All;
        Search = "";
        ApplyFilter();
        Selected = Conversations.FirstOrDefault(x => x.Key == key);
        _main.Navigate(Page.Chats);
    }
}
