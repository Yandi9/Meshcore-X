using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC1.Core.Models;
using MC1.Core.Services;
using MC1.Core.Utilities;
using MC1.Windows.Services;
using MeshCore;

namespace MC1.Windows.ViewModels;

public enum ContactSegment { Contacts, Discover }
public enum ContactTypeFilter { All, Companions, Repeaters, Rooms, Sensors, Favorites, Blocked }

public sealed class ContactRow
{
    public required ContactRecord Contact { get; init; }
    public string Name => Contact.DisplayName;
    public string Detail { get; init; } = "";
    public string IconKey => Formatters.ContactIcon(Contact.ContactType);
    public string Color => Formatters.ContactColor(Contact.ContactType);
    public string AvatarText => Formatters.Initials(Contact.DisplayName);
    public string? Emoji => Formatters.AvatarEmoji(Contact.DisplayName);
    public int Unread => Contact.UnreadCount;
    public bool HasUnread => Contact.UnreadCount > 0;
    public string UnreadText => Contact.UnreadCount > 99 ? "99+" : Contact.UnreadCount.ToString();
    public bool IsFavorite => Contact.IsFavorite;
    public bool IsBlocked => Contact.IsBlocked;
    public bool CanAddToWatchlist => !Contact.IsWatched && AppHost.Core.Watchlist.CanWatch(Contact);
    public bool IsWatched => Contact.IsWatched;
    /// <summary>Blocking hides a companion's messages (as on the iPhone, offered for companions).</summary>
    public bool CanBlock => Contact.ContactType == ContactType.Chat && !Contact.IsBlocked;
    public bool CanMessage => (Contact.ContactType is ContactType.Chat or ContactType.Room or ContactType.Sensor) && !Contact.IsBlocked;
    /// <summary>The time the list is sorted by (last advert, or last heard when the advert time is off), as "5 min ago".</summary>
    public string Heard { get; init; } = "";
}

public sealed class DiscoveredRow
{
    public required DiscoveredNodeRecord Node { get; init; }
    public string Name => Node.Name;
    public string Detail => $"{Formatters.TypeName(Node.ContactType)} · {L.F("heard {0}", Formatters.AgoMs(Node.LastHeard))}" + (Node.HasLocation ? " · " + L.T("has location") : "");
    public string IconKey => Formatters.ContactIcon(Node.ContactType);
    public string? Emoji => Formatters.AvatarEmoji(Node.Name);
    public string Color => Formatters.ContactColor(Node.ContactType);
}

public sealed partial class ContactsViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _main;
    private readonly Debouncer _reload;
    private readonly Debouncer _watch;
    private List<ContactRecord> _contacts = new();

    public ContactsViewModel(MainWindowViewModel main)
    {
        _main = main;
        _sortOrder = Enum.IsDefined(Core.Settings.Current.ContactsSortOrder) ? Core.Settings.Current.ContactsSortOrder : NodeSortOrder.LastHeard;
        _isRadioReady = Core.IsReady;
        _reload = new Debouncer(TimeSpan.FromMilliseconds(200), Reload);
        OnData(c => { if (c.Kind is DataKind.Contacts or DataKind.Discovered or DataKind.Radio) _reload.Trigger(); });
        // The favourite switch needs the radio (the change is confirmed by it).
        OnStatus(() => Ui(() =>
        {
            IsRadioReady = Core.IsReady;
            Detail?.UpdateRadioState();
            ReloadWatchlist();
        }));
        void WatchlistChanged() => _watch.Trigger();
        _watch = new Debouncer(TimeSpan.FromMilliseconds(80), ReloadWatchlist);
        Core.Watchlist.Changed += WatchlistChanged;
        Track(() => Core.Watchlist.Changed -= WatchlistChanged);
    }

    /// <summary>Connected and synced: radio commands (favourite) can run.</summary>
    [ObservableProperty] private bool _isRadioReady;

    [ObservableProperty] private NodeSortOrder _sortOrder;
    public bool SortByLastHeard => SortOrder == NodeSortOrder.LastHeard;
    public bool SortByName => SortOrder == NodeSortOrder.Name;
    public bool SortByDistance => SortOrder == NodeSortOrder.Distance;
    public bool SortByHops => SortOrder == NodeSortOrder.Hops;

    partial void OnSortOrderChanged(NodeSortOrder value)
    {
        OnPropertyChanged(nameof(SortByLastHeard));
        OnPropertyChanged(nameof(SortByName));
        OnPropertyChanged(nameof(SortByDistance));
        OnPropertyChanged(nameof(SortByHops));
        Core.Settings.Update(s => s.ContactsSortOrder = value);
        ApplyFilter();
    }

    [RelayCommand] private void SetSort(NodeSortOrder order) => SortOrder = order;

    /// <summary>Shown instead of the list when it's empty ("No results for …").</summary>
    [ObservableProperty] private string? _emptyText;

    public ObservableCollection<ContactRow> Contacts { get; } = new();
    public ObservableCollection<DiscoveredRow> Discovered { get; } = new();
    public ObservableCollection<ContactRecord> BlockedContacts { get; } = new();
    public ObservableCollection<BlockedSenderRecord> BlockedSenders { get; } = new();
    public IReadOnlyList<ContactTypeFilter> TypeFilters { get; } = Enum.GetValues<ContactTypeFilter>();

    [ObservableProperty] private ContactSegment _segment;
    [ObservableProperty] private ContactTypeFilter _typeFilter;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private ContactRow? _selected;
    [ObservableProperty] private ContactDetailViewModel? _detail;
    [ObservableProperty] private string _countText = "";
    [ObservableProperty] private bool _isContactsSegment = true;
    [ObservableProperty] private bool _isDiscoverSegment;
    /// <summary>The "Blocked" chip is picked: blocked contacts and channel senders are shown instead of the list.</summary>
    public bool IsBlockedFilter => TypeFilter == ContactTypeFilter.Blocked;
    public bool IsContactList => TypeFilter != ContactTypeFilter.Blocked;
    public bool HasNoBlocked => BlockedContacts.Count == 0 && BlockedSenders.Count == 0;

    partial void OnSegmentChanged(ContactSegment value)
    {
        IsContactsSegment = value == ContactSegment.Contacts;
        IsDiscoverSegment = value == ContactSegment.Discover;
        Reload();
    }

    partial void OnTypeFilterChanged(ContactTypeFilter value)
    {
        OnPropertyChanged(nameof(IsBlockedFilter));
        OnPropertyChanged(nameof(IsContactList));
        ApplyFilter();
    }
    partial void OnSearchChanged(string value) => ApplyFilter();

    partial void OnSelectedChanged(ContactRow? value)
    {
        if (value is null) return;
        if (Detail?.Contact.Id == value.Contact.Id) { Detail.Refresh(); return; }
        Detail = new ContactDetailViewModel(value.Contact, _main);
    }

    [RelayCommand] private void ShowContacts() => Segment = ContactSegment.Contacts;
    [RelayCommand] private void ShowDiscover() => Segment = ContactSegment.Discover;
    [RelayCommand]
    private void ShowBlocked()
    {
        Segment = ContactSegment.Contacts;
        TypeFilter = ContactTypeFilter.Blocked;
    }

    public void Select(string contactId)
    {
        Segment = ContactSegment.Contacts;
        TypeFilter = ContactTypeFilter.All;
        Search = "";
        Reload();
        Selected = Contacts.FirstOrDefault(c => c.Contact.Id == contactId);
    }

    public void Reload()
    {
        _contacts = Core.Contacts.GetAll().ToList();
        ApplyFilter();
        ReloadWatchlist();
        Discovered.Clear();
        foreach (var d in Core.Contacts.GetDiscovered()) Discovered.Add(new DiscoveredRow { Node = d });
        _blockedSenders = Core.Contacts.BlockedSenders().ToList();
        var max = Core.Capabilities?.MaxContacts ?? Core.Radio?.MaxContacts ?? 0;
        CountText = max > 0 ? L.F("{0} of {1} on radio", _contacts.Count, max) : L.Plural(_contacts.Count, "{0} contact", "{0} contacts");
        // The open detail follows the reloaded list; a contact that's gone (removed on the radio) closes it.
        if (Detail is { } open)
        {
            if (_contacts.Any(c => c.Id == open.Contact.Id)) open.Refresh();
            else { Detail = null; Selected = null; }
        }
    }

    private List<BlockedSenderRecord> _blockedSenders = [];

    /// <summary>The radio's advertised position (for "Distance"), when it has one.</summary>
    private static (double Lat, double Lon)? SelfLocation =>
        Core.SelfInfo is { } s && (s.Latitude != 0 || s.Longitude != 0) ? (s.Latitude, s.Longitude) : null;

    private void ApplyFilter()
    {
        var q = Search.Trim();
        var selectedId = Selected?.Contact.Id;
        bool Matches(string name, string key) =>
            q.Length == 0 || name.Contains(q, StringComparison.OrdinalIgnoreCase) || key.StartsWith(q, StringComparison.OrdinalIgnoreCase);
        // Blocked contacts and channel senders have their own chip.
        BlockedContacts.Clear();
        foreach (var b in _contacts.Where(c => c.IsBlocked && Matches(c.DisplayName, c.PublicKeyHex)).OrderBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            BlockedContacts.Add(b);
        BlockedSenders.Clear();
        foreach (var bs in _blockedSenders.Where(b => Matches(b.Name, ""))) BlockedSenders.Add(bs);
        OnPropertyChanged(nameof(HasNoBlocked));
        // Like the Chats list: a search looks through every kind of node and the chip stays as it was.
        var searching = Search.Length > 0;
        var now = DateTimeOffset.UtcNow;
        var candidates = _contacts.Where(c => !c.IsBlocked && TypeFilter != ContactTypeFilter.Blocked).Where(c => searching
            ? q.Length > 0 && Matches(c.DisplayName, c.PublicKeyHex)
            : TypeFilter switch
            {
                ContactTypeFilter.Companions => c.ContactType == ContactType.Chat,
                ContactTypeFilter.Repeaters => c.ContactType == ContactType.Repeater,
                ContactTypeFilter.Rooms => c.ContactType == ContactType.Room,
                ContactTypeFilter.Sensors => c.ContactType == ContactType.Sensor,
                ContactTypeFilter.Favorites => c.IsFavorite,
                _ => true,
            });
        var rows = NodeList.Sort(candidates, SortOrder, now, SelfLocation)
            .Select(c => new ContactRow
            {
                Contact = c,
                Detail = $"{Formatters.TypeName(c.ContactType)} · {c.RouteDescription}",
                Heard = NodeList.TimestampMs(c, now) is { } ms ? Formatters.AgoMs(ms) : "",
            }).ToList();
        Contacts.Clear();
        foreach (var r in rows) Contacts.Add(r);
        EmptyText = rows.Count > 0 || TypeFilter == ContactTypeFilter.Blocked ? null
            : searching ? L.F("No results for \"{0}\"", q)
            : _contacts.Count == 0 ? L.T("No contacts yet.")
            : L.T("No contacts match this filter.");
        if (selectedId is not null)
        {
            var again = Contacts.FirstOrDefault(c => c.Contact.Id == selectedId);
            if (again is not null) Selected = again;
        }
    }

    [RelayCommand]
    private async Task AddContact()
    {
        var input = await AppHost.Dialogs.Prompt(L.T("Add contact"), L.T("Paste a meshcore:// contact link, a shared contact token, or an exported contact card (hex)."), watermark: "meshcore://contact/add?…");
        if (string.IsNullOrWhiteSpace(input)) return;
        await Guard(async () =>
        {
            var rec = await Core.Contacts.ImportAsync(input);
            Reload();
            if (rec is not null) Select(rec.Id);
        }, L.T("Add contact"));
    }

    [RelayCommand]
    private async Task Advertise(string flood) => await Guard(async () =>
    {
        await Core.Device.SendAdvertAsync(flood == "flood");
        _main.ShowToast(L.T("Advert sent"), flood == "flood" ? L.T("Your node was announced across the mesh.") : L.T("Your node was announced to nearby nodes."));
    }, L.T("Advertise"));

    [RelayCommand]
    private async Task Resync() => await Guard(async () =>
    {
        await Core.SyncContactsAsync(force: true);
        Reload();
    }, L.T("Refresh contacts"));

    [RelayCommand]
    private async Task ShowMyCard()
    {
        if (Core.SelfInfo is null) { await AppHost.Dialogs.ShowError(L.T("Not connected"), L.T("Connect to your radio first.")); return; }
        await AppHost.Dialogs.ShowDialog(new ShareContactViewModel(null), L.T("My contact"), 440, 560);
    }

    [RelayCommand]
    private async Task AddDiscovered(DiscoveredRow row) => await Guard(async () =>
    {
        var rec = await Core.Contacts.AddDiscoveredAsync(row.Node);
        Reload();
        _main.ShowToast(L.T("Contact added"), L.F("{0} was added to your radio.", rec.DisplayName));
    }, L.T("Add contact"));

    [RelayCommand]
    private void DeleteDiscovered(DiscoveredRow row) { Core.Contacts.DeleteDiscovered(row.Node); Reload(); }

    [RelayCommand]
    private void ClearDiscovered() { Core.Contacts.ClearDiscovered(); Reload(); }

    [RelayCommand]
    private void ShowDiscoveredOnMap(DiscoveredRow row)
    {
        if (!row.Node.HasLocation) return;
        _main.Navigate(Page.Map);
        _main.Map.CenterOn(row.Node.Latitude, row.Node.Longitude, 13, row.Node.Name);
    }

    [RelayCommand]
    private void Unblock(ContactRecord c) { Core.Contacts.SetBlocked(c, false); Reload(); }

    [RelayCommand]
    private void UnblockSender(BlockedSenderRecord s) { Core.Contacts.UnblockChannelSender(s.Name); Reload(); }

    [RelayCommand] private Task ToggleWatchedRow(ContactRow row) => SetWatchedAsync(row.Contact, !row.Contact.IsWatched);

    // Row context menu (right-click): Message, Block, Favorite, then Remove last.

    [RelayCommand]
    private void MessageRow(ContactRow row)
    {
        if (!row.CanMessage) return;
        if (row.Contact.ContactType == ContactType.Room) { _ = RoomLoginFlow.JoinAsync(row.Contact); return; }
        _main.Navigate(Page.Chats);
        _main.Chats.OpenByKeyForce(MessageService.DmKey(row.Contact.Id));
    }

    [RelayCommand]
    private void ToggleBlockRow(ContactRow row)
    {
        Core.Contacts.SetBlocked(row.Contact, !row.Contact.IsBlocked);
        Reload();
    }

    [RelayCommand]
    private async Task ToggleFavoriteRow(ContactRow row)
    {
        if (!Core.IsReady) return;
        await Guard(async () => { await Core.Contacts.SetFavoriteAsync(row.Contact, !row.Contact.IsFavorite); Reload(); }, L.T("Favorite"));
    }

    [RelayCommand]
    private async Task RemoveRow(ContactRow row)
    {
        var c = row.Contact;
        if (!Core.IsConnected) { await AppHost.Dialogs.ShowError(L.T("Not connected"), L.T("Connect to your radio first.")); return; }
        if (!await AppHost.Dialogs.Confirm(L.F("Remove {0}?", c.DisplayName), L.T("Removes the contact from your radio. Message history on this PC is deleted too."), L.T("Remove"), true)) return;
        await Guard(async () => { await Core.Contacts.RemoveAsync(c, deleteMessages: true); Reload(); }, L.T("Remove contact"));
    }
}

// The Watchlist at the top of the page.
public sealed partial class ContactsViewModel
{
    public ObservableCollection<WatchItem> Watchlist { get; } = [];
    [ObservableProperty] private bool _hasWatchlist;
    [ObservableProperty] private bool _isWatchlistOpen = true;
    [ObservableProperty] private bool _isRefreshingWatchlist;
    [ObservableProperty] private string _watchlistProgress = "";
    [ObservableProperty] private bool _canRefreshWatchlist;
    /// <summary>Some didn't answer last time: offer to skip them, or to ask only them.</summary>
    [ObservableProperty] private bool _watchlistHasFailures;
    [ObservableProperty] private string _refreshAllText = "";
    [ObservableProperty] private string _refreshActiveText = "";
    [ObservableProperty] private string _retryFailedText = "";

    private void ReloadWatchlist()
    {
        var rows = Core.Watchlist.Rows().Select(WatchItem.From).ToList();
        if (!rows.SequenceEqual(Watchlist))
        {
            // Only what changed, so the list doesn't flicker while a refresh goes through it.
            for (var i = 0; i < rows.Count; i++)
                if (i >= Watchlist.Count) Watchlist.Add(rows[i]);
                else if (Watchlist[i] != rows[i]) Watchlist[i] = rows[i];
            while (Watchlist.Count > rows.Count) Watchlist.RemoveAt(Watchlist.Count - 1);
        }
        HasWatchlist = rows.Count > 0;
        IsRefreshingWatchlist = Core.Watchlist.IsRefreshing;
        var (done, total) = Core.Watchlist.Progress;
        WatchlistProgress = IsRefreshingWatchlist ? L.F("Refreshing {0} of {1}", Math.Min(done + 1, total), total) : "";
        CanRefreshWatchlist = Core.IsReady && !IsRefreshingWatchlist;
        var failed = rows.Count(r => r.HasFailed);
        WatchlistHasFailures = failed > 0 && failed < rows.Count;
        RefreshAllText = L.F("Refresh all ({0})", rows.Count);
        RefreshActiveText = L.F("Refresh the others ({0})", rows.Count - failed);
        RetryFailedText = L.F("Retry failed ({0})", failed);
    }

    [RelayCommand]
    private async Task RefreshWatchlist(string scope) => await Guard(() => Core.Watchlist.RefreshAsync(scope switch
    {
        "active" => WatchRefreshScope.SkippingFailed,
        "failed" => WatchRefreshScope.FailedOnly,
        _ => WatchRefreshScope.All,
    }), L.T("Watchlist"));

    [RelayCommand] private void StopWatchlist() => Core.Watchlist.Cancel();
    [RelayCommand] private void OpenWatched(WatchItem item) => Select(item.Id);

    [RelayCommand]
    private Task Unwatch(WatchItem item) => Core.Contacts.Get(item.Id) is { } c ? SetWatchedAsync(c, false) : Task.CompletedTask;

    internal static async Task SetWatchedAsync(ContactRecord contact, bool watched)
    {
        if (watched && !contact.IsFavorite)
        {
            if (!Core.IsReady) { await AppHost.Dialogs.ShowError(L.T("Not connected"), L.T("Connect to your radio first.")); return; }
            if (!await AppHost.Dialogs.Confirm(L.F("Add {0} to the Watchlist?", contact.DisplayName),
                    L.T("Adding to your Watchlist also makes this node a favorite, so your radio keeps it when its node list is full."), L.T("Add"))) return;
        }
        await Guard(() => Core.Watchlist.SetWatchedAsync(contact, watched), L.T("Watchlist"));
    }
}

/// <summary>A node on the Watchlist, as shown.</summary>
public sealed record WatchItem(string Id, string Name, string IconKey, string Color, string? Emoji, string Battery, string BatteryColor, bool IsLow, string Detail, bool IsBusy, bool HasFailed)
{
    public bool HasBattery => Battery.Length > 0;

    public static WatchItem From(WatchRow r)
    {
        var c = r.Contact;
        var detail = new List<string>();
        if (r.Phase is { } phase) detail.Add(WatchlistService.PhaseText(phase));
        else
        {
            if (r.Failure != WatchFailure.None) detail.Add(r.Failure == WatchFailure.NoReply ? L.T("No reply") : L.T("Couldn't refresh"));
            else if (r.MissingBattery) detail.Add(L.T("Couldn't fetch battery"));
            else if (r.MissingFirmware) detail.Add(L.T("Couldn't fetch firmware"));
            detail.Add(r.CheckedAt is { } at ? L.F("Checked {0}", Formatters.AgoMs(at)) : L.T("Not checked"));
            if (!string.IsNullOrEmpty(c.WatchFirmware)) detail.Add(L.F("Firmware {0}", c.WatchFirmware));
        }
        var low = r.BatteryPercent is <= 20;
        return new(c.Id, c.DisplayName, Formatters.ContactIcon(c.ContactType), Formatters.ContactColor(c.ContactType), Formatters.AvatarEmoji(c.DisplayName),
            r.BatteryPercent is { } p ? $"{p}%" : r.BatteryMv is { } mv ? $"{mv / 1000.0:0.00} V" : "", low ? "#DC2626" : r.BatteryPercent is <= 40 ? "#D97706" : "#16A34A", low,
            string.Join(" · ", detail), r.Phase is not null, r.Failure != WatchFailure.None);
    }
}

public sealed partial class ContactDetailViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _main;

    public ContactDetailViewModel(ContactRecord contact, MainWindowViewModel main)
    {
        _main = main;
        Contact = contact;
        Refresh();
    }

    public ContactRecord Contact { get; private set; }
    public ObservableCollection<DetailRow> Info { get; } = new();
    public ObservableCollection<DetailRow> Telemetry { get; } = new();

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _typeText = "";
    [ObservableProperty] private string _iconKey = "Icon.Account";
    [ObservableProperty] private string _color = "#2463EB";
    [ObservableProperty] private string _avatarText = "";
    [ObservableProperty] private string? _emoji;
    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private bool _isBlocked;
    [ObservableProperty] private bool _canMessage;
    [ObservableProperty] private bool _canManage;
    [ObservableProperty] private bool _isRoom;
    [ObservableProperty] private bool _hasLocation;
    [ObservableProperty] private string _routeText = "";
    [ObservableProperty] private string? _actionResult;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private NotificationLevel _notificationLevel;
    [ObservableProperty] private bool _hasTelemetry;
    /// <summary>What this contact may request from the radio (companions only: other nodes don't ask).</summary>
    [ObservableProperty] private ContactSharingViewModel? _sharing;
    [ObservableProperty] private bool _isWatched;
    [ObservableProperty] private bool _canWatch;
    /// <summary>A favourite change is waiting for the radio to confirm it.</summary>
    [ObservableProperty] private bool _isSettingFavorite;
    /// <summary>The favourite switch works only while the radio is ready, and not during a change.</summary>
    [ObservableProperty] private bool _canToggleFavorite;
    public IReadOnlyList<NotificationLevel> Levels { get; } = Enum.GetValues<NotificationLevel>();

    /// <summary>The radio connected, disconnected or finished syncing.</summary>
    public void UpdateRadioState()
    {
        CanToggleFavorite = Core.IsReady && !IsSettingFavorite;
        Sharing?.Refresh();
        UpdateRemoteCliState();
    }

    partial void OnIsSettingFavoriteChanged(bool value) => UpdateRadioState();
    public string PublicKey => Convert.ToHexString(Contact.PublicKey);

    public void Refresh()
    {
        Contact = Core.Db.GetContact(Contact.Id) ?? Contact;
        var c = Contact;
        Name = c.DisplayName;
        TypeText = Formatters.TypeName(c.ContactType) + (c.Nickname is not null ? " · " + L.F("advertised as \"{0}\"", c.Name) : "");
        IconKey = Formatters.ContactIcon(c.ContactType);
        Color = Formatters.ContactColor(c.ContactType);
        AvatarText = Formatters.Initials(c.DisplayName);
        Emoji = Formatters.AvatarEmoji(c.DisplayName);
        IsFavorite = c.IsFavorite;
        IsBlocked = c.IsBlocked;
        UpdateRadioState();
        CanMessage = c.ContactType is ContactType.Chat or ContactType.Room or ContactType.Sensor;
        CanManage = c.ContactType is ContactType.Repeater or ContactType.Room or ContactType.Sensor;
        IsRoom = c.ContactType == ContactType.Room;
        HasLocation = c.HasLocation;
        RouteText = c.IsFloodRouted ? L.T("Flood (no known path)") : c.HopCount == 0 ? L.T("Direct (neighbour)") : L.Plural(c.HopCount, "{0} hop: {1}", "{0} hops: {1}",
            string.Join(" → ", PathEncoding.HopHexes(c.OutPath, c.HashSize).Select(h => Core.Contacts.ResolveHopName(Convert.FromHexString(h)) is { } n ? $"{n} ({h})" : h)));
        _refreshing = true;
        NotificationLevel = (NotificationLevel)c.NotificationLevel;
        _refreshing = false;
        IsWatched = c.IsWatched;
        CanWatch = !c.IsBlocked && (c.IsWatched || Core.Watchlist.CanWatch(c));
        if (c.ContactType != ContactType.Chat) Sharing = null;
        else if (Sharing is null) Sharing = new ContactSharingViewModel(c);
        else Sharing.Refresh();
        Info.Clear();
        Info.Add(new(L.T("Public key"), Convert.ToHexString(c.PublicKey)[..16] + "…"));
        Info.Add(new(L.T("Last advert"), Formatters.AgoSeconds(c.LastAdvert)));
        Info.Add(new(L.T("Last heard"), Formatters.AgoMs(c.LastHeard)));
        if (c.InboundHops is { } ih) Info.Add(new(L.T("Advert reached us in"), L.Plural(ih, "{0} hop", "{0} hops")));
        if (c.HasLocation)
        {
            Info.Add(new(L.T("Location"), Formatters.Coordinates(c.Latitude, c.Longitude)));
            if (MaidenheadLocator.Encode(c.Latitude, c.Longitude) is { } grid) Info.Add(new(L.T("Grid square"), grid));
            if (Core.SelfInfo is { } self && (self.Latitude != 0 || self.Longitude != 0))
                Info.Add(new(L.T("Distance"), Formatters.Distance(RfCalculator.Distance(self.Latitude, self.Longitude, c.Latitude, c.Longitude))));
        }
    }

    private bool _refreshing;

    partial void OnNotificationLevelChanged(NotificationLevel value)
    {
        if (!_refreshing) Core.Contacts.SetNotificationLevel(Contact, value);
    }

    /// <summary>Runs a radio action; <paramref name="failed"/> turns the error message into the whole (translated) failure sentence.</summary>
    private async Task Run(Func<Task> action, Func<string, string> failed)
    {
        if (!Core.IsConnected) { await AppHost.Dialogs.ShowError(L.T("Not connected"), L.T("Connect to your radio first.")); return; }
        Busy = true;
        ActionResult = null;
        try { await action(); }
        catch (Exception ex) { ActionResult = failed(ex.Message); }
        finally { Busy = false; Refresh(); }
    }

    [RelayCommand]
    private void Message()
    {
        if (Contact.ContactType == ContactType.Room) { _ = RoomLoginFlow.JoinAsync(Contact); return; }
        _main.Chats.OpenByKeyForce(MessageService.DmKey(Contact.Id));
    }

    [RelayCommand]
    private async Task Ping() => await Run(async () =>
    {
        ActionResult = L.T("Pinging…");
        var r = await Core.Contacts.PingAsync(Contact);
        ActionResult = r.Success ? L.F("Reply in {0} ms · SNR there {1:0.#} dB · back {2:0.#} dB", r.LatencyMs, r.SnrThere, r.SnrBack) : L.F("No reply ({0})", r.Error);
    }, e => L.F("Ping failed: {0}", e));

    [RelayCommand]
    private async Task RequestTelemetry() => await Run(async () =>
    {
        ActionResult = L.T("Requesting telemetry…");
        var t = await Core.Remote.RequestTelemetryAsync(Contact);
        Telemetry.Clear();
        foreach (var p in t.DataPoints) Telemetry.Add(new DetailRow(L.F("{0} (ch {1})", TelemetryFormat.Label(p), p.Channel), TelemetryFormat.Value(p, Core.Settings.Current.UseMetricUnits)));
        HasTelemetry = Telemetry.Count > 0;
        ActionResult = Telemetry.Count == 0 ? L.T("The node sent no telemetry (it may not share it with you).") : L.Plural(Telemetry.Count, "Telemetry received ({0} value).", "Telemetry received ({0} values).");
    }, e => L.F("Telemetry failed: {0}", e));

    /// <summary>Asks the radio to change the favourite; the star changes only once the radio confirmed it.</summary>
    [RelayCommand]
    private async Task ToggleFavorite()
    {
        if (!Core.IsReady || IsSettingFavorite) return;
        IsSettingFavorite = true;
        ActionResult = null;
        try { await Core.Contacts.SetFavoriteAsync(Contact, !Contact.IsFavorite); }
        catch (Exception ex) { ActionResult = L.F("Favorite failed: {0}", ex.Message); }
        finally
        {
            IsSettingFavorite = false;
            Refresh();
        }
    }

    [RelayCommand]
    private async Task OpenSharingPermissions()
    {
        await AppHost.Dialogs.ShowDialog(new TelemetrySharingViewModel(), L.T("Sharing permissions"), 640, 760);
        Refresh();
    }

    /// <summary>Puts the node on the Watchlist or takes it off.</summary>
    [RelayCommand]
    private async Task ToggleWatched() => await ContactsViewModel.SetWatchedAsync(Contact, !Contact.IsWatched);

    [RelayCommand]
    private async Task Rename()
    {
        var name = await AppHost.Dialogs.Prompt(L.T("Nickname"), L.F("Local nickname for {0} (leave empty to use the advertised name).", Contact.Name), Contact.Nickname ?? "");
        if (name is null) return;
        Core.Contacts.SetNickname(Contact, name);
        Refresh();
    }

    [RelayCommand]
    private async Task Share() => await AppHost.Dialogs.ShowDialog(new ShareContactViewModel(Contact), L.F("Share {0}", Contact.DisplayName), 440, 600);

    [RelayCommand]
    private async Task ResetPath() => await Run(async () => { await Core.Contacts.ResetPathAsync(Contact); ActionResult = L.T("Path reset to flood."); }, e => L.F("Reset path failed: {0}", e));

    [RelayCommand]
    private async Task DiscoverPath() => await Run(async () =>
    {
        ActionResult = L.T("Discovering path…");
        // Null: saved on the radio; otherwise why the radio didn't take it.
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Saved(ContactRecord c, PathInfo p) { if (c.Id == Contact.Id) tcs.TrySetResult(null); }
        void Failed(ContactRecord c, PathInfo p, string error) { if (c.Id == Contact.Id) tcs.TrySetResult(error); }
        Core.Contacts.PathDiscovered += Saved;
        Core.Contacts.PathDiscoveryFailed += Failed;
        try
        {
            await Core.Contacts.DiscoverPathAsync(Contact);
            var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            ActionResult = done != tcs.Task ? L.T("No path response yet (it may still arrive).")
                : tcs.Task.Result is { } error ? L.F("A path was found, but the radio didn't save it: {0}", error)
                : L.T("Path updated.");
        }
        finally
        {
            Core.Contacts.PathDiscovered -= Saved;
            Core.Contacts.PathDiscoveryFailed -= Failed;
        }
    }, e => L.F("Discover path failed: {0}", e));

    [RelayCommand]
    private async Task EditPath()
    {
        var current = Contact.IsFloodRouted ? "" : string.Join(",", PathEncoding.HopHexes(Contact.OutPath, Contact.HashSize));
        var input = await AppHost.Dialogs.Prompt(L.T("Edit out path"), L.T("Enter repeater hashes separated by commas (e.g. A1,B2). Leave empty for flood."), current);
        if (input is null) return;
        var hops = input.Split([',', ' ', '>'], StringSplitOptions.RemoveEmptyEntries).Select(h => h.Trim()).ToList();
        if (hops.Count == 0) { await Run(() => Core.Contacts.ResetPathAsync(Contact), e => L.F("Edit path failed: {0}", e)); return; }
        var size = hops[0].Length / 2;
        if (size is < 1 or > 3 || hops.Any(h => h.Length != size * 2 || Bytes.FromHex(h) is null))
        {
            await AppHost.Dialogs.ShowError(L.T("Invalid path"), L.T("Each hop must be 1–3 bytes of hex, all the same length."));
            return;
        }
        await Run(() => Core.Contacts.SetPathAsync(Contact, hops.SelectMany(h => Convert.FromHexString(h)).ToArray(), size), e => L.F("Edit path failed: {0}", e));
    }

    [RelayCommand]
    private async Task Manage()
    {
        if (!Core.IsConnected) { await AppHost.Dialogs.ShowError(L.T("Not connected"), L.T("Connect to your radio first.")); return; }
        await AppHost.Dialogs.ShowDialog(new NodeManagementViewModel(Contact), L.F("Manage {0}", Contact.DisplayName), 920, 740);
    }

    [RelayCommand]
    private void ShowOnMap()
    {
        _main.Navigate(Page.Map);
        _main.Map.CenterOn(Contact.Latitude, Contact.Longitude, 14, Contact.DisplayName);
    }

    [RelayCommand]
    private void ToggleBlock()
    {
        Core.Contacts.SetBlocked(Contact, !Contact.IsBlocked);
        Refresh();
    }

    [RelayCommand]
    private async Task Remove()
    {
        if (!await AppHost.Dialogs.Confirm(L.F("Remove {0}?", Contact.DisplayName), L.T("Removes the contact from your radio. Message history on this PC is deleted too."), L.T("Remove"), true)) return;
        await Run(() => Core.Contacts.RemoveAsync(Contact, deleteMessages: true), e => L.F("Remove contact failed: {0}", e));
        _main.Contacts.Reload();
    }

    [RelayCommand]
    private async Task ShareOverMesh() => await Run(async () => { await Core.Contacts.ShareOverMeshAsync(Contact); ActionResult = L.T("Contact advert re-broadcast to nearby nodes."); }, e => L.F("Share failed: {0}", e));

    [RelayCommand]
    private async Task CopyKey() { await AppHost.Dialogs.CopyToClipboard(Convert.ToHexString(Contact.PublicKey)); ActionResult = L.T("Public key copied."); }
}

public sealed partial class ShareContactViewModel : ViewModelBase
{
    public ShareContactViewModel(ContactRecord? contact)
    {
        if (contact is null)
        {
            Name = Core.SelfName;
            Uri = Core.Contacts.SelfContactUri();
            Key = Core.SelfInfo is { } s ? Convert.ToHexString(s.PublicKey) : "";
            Token = Core.SelfInfo is { } s2 ? ContactShareUtilities.FormatShare(s2.PublicKey, ContactType.Chat, s2.Name) : "";
            IsSelf = true;
        }
        else
        {
            Name = contact.DisplayName;
            Uri = ContactService.ContactUri(contact);
            Key = Convert.ToHexString(contact.PublicKey);
            Token = ContactShareUtilities.FormatShare(contact.PublicKey, contact.ContactType, contact.Name);
        }
        Qr = QrService.Render(Uri);
    }

    public string Name { get; }
    public string Uri { get; }
    public string Key { get; }
    public string Token { get; }
    public bool IsSelf { get; }
    public Avalonia.Media.Geometry? Qr { get; }
    [ObservableProperty] private string? _message;

    [RelayCommand] private async Task CopyLink() { await AppHost.Dialogs.CopyToClipboard(Uri); Message = L.T("Link copied to clipboard."); }
    [RelayCommand] private async Task CopyToken() { await AppHost.Dialogs.CopyToClipboard(Token); Message = L.T("Chat token copied — paste it into any conversation."); }
    [RelayCommand] private async Task CopyKey() { await AppHost.Dialogs.CopyToClipboard(Key); Message = L.T("Public key copied."); }

    [RelayCommand]
    private async Task SaveQr()
    {
        var path = await AppHost.Dialogs.PickSaveFile(L.T("Save QR code"), $"{Name}-meshcore.png", "png", L.T("PNG image"));
        if (path is null) return;
        await File.WriteAllBytesAsync(path, QrService.RenderPng(Uri));
        Message = L.T("QR code saved.");
    }

    [RelayCommand]
    private async Task ExportCard() => await Guard(async () =>
    {
        var card = await Core.Contacts.ExportCardAsync(IsSelf ? null : Core.Contacts.GetAll().FirstOrDefault(c => Convert.ToHexString(c.PublicKey) == Key));
        await AppHost.Dialogs.CopyToClipboard(card);
        Message = L.T("Signed advert card copied (can be imported by other MeshCore apps).");
    }, L.T("Export card"));
}
