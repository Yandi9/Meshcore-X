using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC1.Core.Maps;
using MC1.Core.Models;
using MC1.Core.Services;
using MC1.Core.Utilities;
using MC1.Windows.Controls;
using MC1.Windows.Services;
using MeshCore;

namespace MC1.Windows.ViewModels;

public enum LiveMapMode { Live, Paused, Replay }

/// <summary>A packet in the list beside the Live Map.</summary>
public sealed record LiveFeedRow(string Hash, string Type, string Color, string IconKey, string? Subtitle, string Detail, string Time, int Copies)
{
    public bool HasSubtitle => !string.IsNullOrEmpty(Subtitle);
    public string CopiesText => $"×{Copies}";
    public bool HasCopies => Copies > 1;
}

/// <param name="Note">How sure its place is ("Location unknown").</param>
public sealed record LiveStopRow(string Name, string Hash, string Note, bool IsCertain);

/// <summary>One of the ways a packet came.</summary>
public sealed record LivePathRow(string Title, IReadOnlyList<LiveStopRow> Stops);

/// <summary>The Live Map: packets crossing the mesh as this radio hears them, live or replayed.</summary>
public sealed partial class LiveMapViewModel : ToolPage
{
    private const int Capacity = 3000;
    private const int FeedSize = 150;
    private readonly MainWindowViewModel _main;
    /// <summary>Received packets, newest first.</summary>
    private readonly List<RxLogRecord> _arrivals = [];
    private readonly List<RxLogRecord> _held = [];
    private readonly Dictionary<string, LiveRoute> _routes = [];
    private readonly Debouncer _nodesChanged;
    private readonly Debouncer _feedSoon;
    private readonly LiveMapSounds _sounds = new();
    private readonly Avalonia.Threading.DispatcherTimer _clock;
    private LiveMapNodes _nodes = LiveMapNodes.Empty;
    private bool _visible, _fitted;

    public LiveMapViewModel(MainWindowViewModel main)
    {
        _main = main;
        var s = Core.Settings.Current;
        (_centerLatitude, _centerLongitude, _zoom) = (s.MapLatitude, s.MapLongitude, s.MapZoom);
        _isSoundOn = s.LiveMapSound;
        Types = PacketLook.All.Select(t => new RxTypeChoice(t, !s.LiveMapHiddenTypes.Contains((int)t), TypesChanged)).ToList();
        IsFiltered = Types.Any(t => !t.IsShown);
        _nodesChanged = new Debouncer(TimeSpan.FromMilliseconds(600), () => { if (_visible) { ReloadNodes(); ReloadFeed(); } });
        _feedSoon = new Debouncer(TimeSpan.FromMilliseconds(200), () => { ReloadFeed(); if (_visible && !IsReplay) ReloadTimeline(); });
        _clock = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _clock.Tick += (_, _) => UpdateStatus();
        Action<RxLogRecord> onEntry = r => Ui(() => Receive(r));
        Core.RxLog.EntryAdded += onEntry;
        OnData(c => { if (c.Kind is DataKind.Contacts or DataKind.Discovered or DataKind.Radio) _nodesChanged.Trigger(); });
        OnStatus(() => Ui(UpdateStatus));
        Track(() => { Core.RxLog.EntryAdded -= onEntry; _clock.Stop(); _sounds.Dispose(); });
    }

    public LiveMapAnimations Animations { get; } = new();
    public ObservableCollection<MapMarker> Markers { get; } = [];
    public ObservableCollection<LiveFeedRow> Feed { get; } = [];
    public ObservableCollection<LivePathRow> Paths { get; } = [];
    public ObservableCollection<DetailRow> Details { get; } = [];
    public IReadOnlyList<RxTypeChoice> Types { get; }
    public IReadOnlyList<string> Speeds { get; } = ["1×", "2×", "4×", "8×"];

    [ObservableProperty] private double _centerLatitude;
    [ObservableProperty] private double _centerLongitude;
    [ObservableProperty] private double _zoom;
    [ObservableProperty] private MapMarker? _selectedMarker;
    [ObservableProperty] private bool _showGrid;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsLive), nameof(IsPaused), nameof(IsReplay), nameof(ModeText))] private LiveMapMode _mode;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private int _speed;
    [ObservableProperty] private LiveTimeline? _timeline;
    [ObservableProperty] private long? _playhead;
    [ObservableProperty] private string _playheadText = "";
    [ObservableProperty] private bool _isFiltered;
    [ObservableProperty] private bool _isSoundOn;
    [ObservableProperty] private bool _isFeedEmpty = true;
    [ObservableProperty] private string? _excludedText;

    /// <summary>The packet picked from the list.</summary>
    [ObservableProperty] private LiveFeedRow? _selected;
    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private string _selectedTitle = "";
    [ObservableProperty] private string? _selectedSubtitle;
    [ObservableProperty] private string _selectedColor = "#73699B";
    [ObservableProperty] private string _selectedIcon = "Icon.HelpCircleOutline";
    [ObservableProperty] private bool _hasNoPath;

    public bool IsLive => Mode == LiveMapMode.Live;
    public bool IsPaused => Mode == LiveMapMode.Paused;
    public bool IsReplay => Mode == LiveMapMode.Replay;
    public string ModeText => Mode switch { LiveMapMode.Live => L.T("Live"), LiveMapMode.Paused => L.T("Paused"), _ => L.T("Replay") };
    public bool HasSound => LiveMapSounds.IsAvailable;

    /// <summary>Set by the view.</summary>
    public Func<(double Width, double Height)>? ViewportSize { get; set; }
    /// <summary>Something moves: the overlay draws frames.</summary>
    public event Action? Animated;
    /// <summary>The routes to draw for the picked packet.</summary>
    public event Action<IReadOnlyList<LiveRoute>, PayloadType>? Highlighted;

    // MARK: Coming and going

    public override void OnShown()
    {
        _visible = true;
        ShowGrid = Core.Settings.Current.MapShowGrid;
        ReloadNodes();
        _held.Clear();
        _arrivals.Clear();
        _arrivals.AddRange(Core.RxLog.Recent(Capacity));
        if (IsReplay) ReturnToLive();
        ReloadFeed();
        ReloadTimeline();
        _clock.Start();
        _sounds.SetOn(IsSoundOn);
        if (_fitted) return;
        _fitted = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(ShowAllNodes, Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>Another tool or page is shown: nothing to draw or hear.</summary>
    public void OnHidden()
    {
        if (!_visible) return;
        _visible = false;
        _clock.Stop();
        _sounds.SetOn(false);
        IsPlaying = false;
        Animations.Clear();
    }

    private GeoPoint? Radio => Core.SelfInfo is { } s && (s.Latitude != 0 || s.Longitude != 0) ? new(s.Latitude, s.Longitude) : null;

    private void ReloadNodes()
    {
        _routes.Clear();
        var contacts = Core.Contacts.GetAll().Where(c => !c.IsBlocked).ToList();
        var discovered = Core.Contacts.GetDiscovered();
        _nodes = new LiveMapNodes(contacts, discovered);
        var selected = SelectedMarker?.Id;
        Markers.Clear();
        var seen = new HashSet<string>();
        foreach (var c in contacts.Where(c => c.HasLocation))
        {
            seen.Add(c.PublicKeyHex);
            Markers.Add(new MapMarker { Id = c.Id, Latitude = c.Latitude, Longitude = c.Longitude, Label = c.DisplayName, Color = Formatters.ContactColor(c.ContactType), Tag = c,
                Kind = c.ContactType == ContactType.Repeater ? MapMarkerKind.Repeater : MapMarkerKind.Chat });
        }
        foreach (var d in discovered.Where(d => d.HasLocation && d.ContactType == ContactType.Repeater && seen.Add(d.PublicKeyHex)))
            Markers.Add(new MapMarker { Id = d.Id, Latitude = d.Latitude, Longitude = d.Longitude, Label = d.Name, Color = Formatters.ContactColor(d.ContactType), Kind = MapMarkerKind.Discovered, Tag = d });
        if (Radio is { } me) Markers.Add(new MapMarker { Id = "self", Latitude = me.Lat, Longitude = me.Lon, Label = L.F("{0} (you)", Core.SelfName), Kind = MapMarkerKind.Self, Color = "#2463EB" });
        if (selected is not null) SelectedMarker = Markers.FirstOrDefault(m => m.Id == selected);
    }

    /// <summary>A dot on the map was clicked: its name shows; again for its page.</summary>
    [RelayCommand]
    private void OpenSelectedNode()
    {
        if (SelectedMarker?.Tag is not ContactRecord c) return;
        _main.Navigate(Page.Contacts);
        _main.Contacts.Select(c.Id);
    }

    // MARK: Packets

    private bool IsShown(RxLogRecord r) => !Types.Any(t => !t.IsShown && t.Type == r.Payload);

    private void Receive(RxLogRecord r)
    {
        if (!_visible) return;
        if (!IsLive)
        {
            _held.Add(r);
            UpdateStatus();
            return;
        }
        Take(r);
        if (IsShown(r) && Animations.Schedule(RouteOf(r), r.PacketHash, r.Payload, LiveMapOverlay.Now)) Animated?.Invoke();
        _feedSoon.Trigger();
        UpdateStatus();
    }

    private void Take(RxLogRecord r)
    {
        _arrivals.Insert(0, r);
        if (_arrivals.Count > Capacity) _arrivals.RemoveAt(_arrivals.Count - 1);
    }

    private void TakeHeld()
    {
        foreach (var r in _held) Take(r);
        _held.Clear();
        ReloadFeed();
        ReloadTimeline();
    }

    private LiveRoute RouteOf(RxLogRecord r)
    {
        if (_routes.TryGetValue(r.Id, out var route)) return route;
        if (_routes.Count > 4000) _routes.Clear();
        return _routes[r.Id] = LiveRouteResolver.Resolve(r, _nodes, Radio);
    }

    private void TypesChanged()
    {
        IsFiltered = Types.Any(t => !t.IsShown);
        Core.Settings.Update(s => s.LiveMapHiddenTypes = Types.Where(t => !t.IsShown).Select(t => (int)t.Type).ToList());
        Animations.Clear();
        ReloadFeed();
        ReloadTimeline();
        Animated?.Invoke();
    }

    [RelayCommand]
    private void ShowAllTypes()
    {
        foreach (var t in Types) t.IsShown = true;
    }

    private void ReloadFeed()
    {
        if (!_visible) return;
        // While a replay runs, the list shows what had been heard by then.
        var until = Playhead ?? long.MaxValue;
        var rows = LivePacket.Group(_arrivals.Where(r => IsShown(r) && r.ReceivedAt <= until).Take(FeedSize * 3)).Take(FeedSize).Select(Row).ToList();
        if (!rows.SequenceEqual(Feed))
        {
            var picked = Selected?.Hash;
            // Most of the time only new ones came in at the top.
            var same = Feed.Count > 0 ? rows.FindIndex(r => r.Hash == Feed[0].Hash) : -1;
            if (same >= 0 && rows.Skip(same).Take(Feed.Count).Zip(Feed).All(p => p.First.Hash == p.Second.Hash))
            {
                for (var i = same - 1; i >= 0; i--) Feed.Insert(0, rows[i]);
                for (var i = 0; i < rows.Count; i++)
                    if (i >= Feed.Count) Feed.Add(rows[i]); else if (Feed[i] != rows[i]) Feed[i] = rows[i];
                while (Feed.Count > rows.Count) Feed.RemoveAt(Feed.Count - 1);
            }
            else
            {
                Feed.Clear();
                foreach (var r in rows) Feed.Add(r);
            }
            if (picked is not null) { _reselecting = true; Selected = Feed.FirstOrDefault(f => f.Hash == picked); _reselecting = false; }
        }
        IsFeedEmpty = Feed.Count == 0;
        UpdateStatus();
    }

    private LiveFeedRow Row(LivePacket p)
    {
        var r = p.First;
        var route = RouteOf(r);
        return new(p.Hash, PacketLook.Name(r.Payload), PacketLook.Hex(r.Payload), PacketLook.IconKey(r.Payload), Subtitle(r, route), Detail(r, route), Formatters.ClockSeconds(DateTimeOffset.FromUnixTimeMilliseconds(r.ReceivedAt)), p.Arrivals.Count);
    }

    private string NameOf(byte[] hash) => _nodes.NameOf(hash) ?? (Core.SelfInfo is { } me && me.PublicKey.AsSpan().StartsWith(hash) ? Core.SelfName : Convert.ToHexString(hash));
    private static string NameOf(LiveHop h) => h.Node?.Name ?? Convert.ToHexString(h.Hash);

    private string? Subtitle(RxLogRecord r, LiveRoute route) => r.Payload switch
    {
        PayloadType.GroupText or PayloadType.GroupData when r.Decrypt == DecryptStatus.Success =>
            string.Join(" · ", new[] { r.ChannelName, r.DecodedText is { } t ? ChannelMessageFormat.Parse(t).Item1 : r.FromContactName }.Where(s => !string.IsNullOrEmpty(s))),
        PayloadType.Advert => r.FromContactName ?? route.OriginName ?? RxLogSearch.AdvertName(r),
        PayloadType.TextMessage when r.PacketPayload.Length >= 2 => $"{r.FromContactName ?? route.OriginName ?? NameOf([r.PacketPayload[1]])} → {NameOf([r.PacketPayload[0]])}",
        _ => null,
    };

    private string Detail(RxLogRecord r, LiveRoute route)
    {
        var parts = new List<string> { r.PathLength == 0xFF ? L.T("direct (0 hops)") : L.Plural(r.HopCount, "{0} hop", "{0} hops") };
        if (r.Payload == PayloadType.Trace || r.Route.IsFlood() || r.Payload == PayloadType.Advert)
        {
            if (route.Hops.LastOrDefault(h => !h.IsAhead) is { } last) parts.Add(L.F("via {0}", NameOf(last)));
        }
        // A direct packet lists where it still has to go.
        else if (LiveRouteResolver.PathHashes(r).FirstOrDefault() is { } next) parts.Add(L.F("next {0}", NameOf(next)));
        if (r.Snr is { } snr) parts.Add($"{snr:0.#} dB");
        return string.Join(" · ", parts);
    }

    private void UpdateStatus()
    {
        var recent = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();
        Status = !Core.IsConnected ? L.T("Not connected")
            : IsReplay ? L.F("Replay · {0} held", _held.Count)
            : IsPaused ? L.F("Paused · {0} held", _held.Count)
            : L.Plural(_arrivals.TakeWhile(r => r.ReceivedAt >= recent).Count(IsShown), "Listening · {0} packet in 5 min", "Listening · {0} packets in 5 min");
    }

    // MARK: The picked packet

    private bool _reselecting;

    partial void OnSelectedChanged(LiveFeedRow? value)
    {
        if (_reselecting && value is null) return;
        if (_reselecting) { Describe(value!, fit: false); return; }
        if (value is null) CloseDetails();
        else Describe(value, fit: true);
    }

    [RelayCommand]
    private void CloseDetails()
    {
        HasSelection = false;
        if (Selected is not null) Selected = null;
        Highlighted?.Invoke([], PayloadType.Unknown);
    }

    private void Describe(LiveFeedRow row, bool fit)
    {
        var copies = _arrivals.Where(r => r.PacketHash == row.Hash).Reverse().ToList();
        if (copies.Count == 0) return;
        var r = copies[0];
        (SelectedTitle, SelectedSubtitle, SelectedColor, SelectedIcon) = (row.Type, row.Subtitle, row.Color, row.IconKey);
        Details.Clear();
        Details.Add(new(L.T("Received"), DateTimeOffset.FromUnixTimeMilliseconds(r.ReceivedAt).LocalDateTime.ToString("G")));
        if (r.DecodedText is { Length: > 0 } text && r.Decrypt == DecryptStatus.Success) Details.Add(new(L.T("Text"), MessagePreview.Text(text)));
        if (r.Snr is { } snr) Details.Add(new("SNR", $"{snr:0.#} dB"));
        if (r.Rssi is { } rssi) Details.Add(new("RSSI", $"{rssi} dBm"));
        Details.Add(new(L.T("Hops"), r.PathLength == 0xFF ? "0" : r.HopCount.ToString()));
        Details.Add(new(L.T("Arrivals"), copies.Count.ToString()));
        var routes = copies.Select(RouteOf).DistinctBy(x => x.Signature).ToList();
        Paths.Clear();
        var n = 0;
        foreach (var route in routes)
        {
            n++;
            var stops = new List<LiveStopRow>();
            if (route.OriginName is { } from) stops.Add(new(from, "", route.OriginIsGuess ? L.T("Sender · not verified") : L.T("Sender"), !route.OriginIsGuess));
            foreach (var h in route.Hops) stops.Add(new(NameOf(h), h.Node is null ? "" : Convert.ToHexString(h.Hash), Note(h), h.Confidence == HopConfidence.Exact && !h.IsAhead));
            if (stops.Count == 0) continue;
            stops.Add(new(L.F("{0} (you)", Core.SelfName), "", "", true));
            Paths.Add(new(routes.Count > 1 ? L.F("Path {0}", n) : L.T("Path"), stops));
        }
        HasNoPath = Paths.Count == 0;
        HasSelection = true;
        Highlighted?.Invoke(routes, r.Payload);
        if (fit && routes.SelectMany(x => x.Segments).SelectMany(s => new[] { s.From, s.To }).Distinct().ToList() is { Count: > 0 } places) Fit(places);
    }

    private static string Note(LiveHop h) => h.IsAhead ? L.T("Not reached yet") : h.Confidence switch
    {
        HopConfidence.Exact => L.T("Repeater"),
        HopConfidence.Ambiguous when h.Candidates > 1 => L.F("Location uncertain · {0} repeaters match · nearest shown", h.Candidates),
        HopConfidence.Ambiguous => L.T("Location uncertain · another repeater matches too"),
        HopConfidence.Implausible => L.T("Location uncertain · too far from its neighbours"),
        _ => L.T("Location unknown"),
    };

    [RelayCommand] private void ShowInRxLog() { if (Selected is { } s) _main.Tools.OpenRxLogAt(s.Hash); }

    // MARK: Camera

    private void Fit(IReadOnlyCollection<GeoPoint> places)
    {
        var (n, s, w, e) = (places.Max(p => p.Lat), places.Min(p => p.Lat), places.Min(p => p.Lon), places.Max(p => p.Lon));
        (CenterLatitude, CenterLongitude) = ((n + s) / 2, (w + e) / 2);
        var (width, height) = ViewportSize?.Invoke() ?? (800, 500);
        Zoom = places.Count == 1 ? 12 : Math.Clamp(MapMath.FitZoom(n, s, w, e, width, height, 80), 1, 14);
    }

    [RelayCommand]
    private void ShowAllNodes()
    {
        var me = Radio;
        var fit = MapFit.Fit(Markers.Where(m => m.Kind != MapMarkerKind.Self).Select(m => (m.Latitude, m.Longitude)), me is { } p ? (p.Lat, p.Lon) : null, pinned: me is not null, radius: MapFit.NeighborRadiusMeters);
        if (fit is null) return;
        Fit(fit.Inliers.Select(x => new GeoPoint(x.Lat, x.Lon)).ToList());
        ExcludedText = fit.Excluded > 0 ? L.Plural(fit.Excluded, "{0} distant pin excluded", "{0} distant pins excluded") : null;
    }

    [RelayCommand]
    private void ShowEveryPin()
    {
        ExcludedText = null;
        if (Markers.Count > 0) Fit(Markers.Select(m => new GeoPoint(m.Latitude, m.Longitude)).ToList());
    }

    [RelayCommand] private void ZoomIn() => Zoom = Math.Min(19, Math.Round(Zoom) + 1);
    [RelayCommand] private void ZoomOut() => Zoom = Math.Max(1, Math.Round(Zoom) - 1);

    // MARK: Pause and replay

    private LiveMapMode _before;
    private double _anchorWall;
    private long _anchorTime;
    private long? _fedThrough;
    private int _pass;
    private bool _resumeAfterScrub;

    private static readonly int[] Rates = [1, 2, 4, 8];
    private double Rate => IsPlaying ? Rates[Math.Clamp(Speed, 0, 3)] : 0;
    private long TimeNow(double wall) => _anchorTime + (long)((wall - _anchorWall) * Rate * 1000);

    private void ReloadTimeline() => Timeline = new LiveTimeline(_arrivals.Where(IsShown));

    /// <summary>The main button: pause and resume, or play and stop in a replay.</summary>
    [RelayCommand]
    private void TogglePlay()
    {
        switch (Mode)
        {
            case LiveMapMode.Live: Mode = LiveMapMode.Paused; break;
            case LiveMapMode.Paused:
                Mode = LiveMapMode.Live;
                TakeHeld();
                break;
            default:
                var wall = LiveMapOverlay.Now;
                if (!IsPlaying && Timeline is { IsEmpty: false } t && TimeNow(wall) >= t.Last) Seek(t.First);
                else Reanchor(wall);
                IsPlaying = !IsPlaying;
                break;
        }
        UpdateStatus();
        Animated?.Invoke();
    }

    partial void OnSpeedChanging(int value) => Reanchor(LiveMapOverlay.Now);
    partial void OnIsPlayingChanging(bool value) => Reanchor(LiveMapOverlay.Now);

    private void Reanchor(double wall)
    {
        if (!IsReplay) return;
        _anchorTime = TimeNow(wall);
        _anchorWall = wall;
    }

    [RelayCommand]
    private void StartReplay()
    {
        if (Timeline is not { IsEmpty: false } t) return;
        EnterReplay(t.First);
        IsPlaying = true;
        Animated?.Invoke();
    }

    private void EnterReplay(long at)
    {
        if (!IsReplay) _before = Mode;
        CloseDetails();
        Animations.Clear();
        IsPlaying = false;
        Mode = LiveMapMode.Replay;
        Seek(at);
        UpdateStatus();
    }

    private void Seek(long at)
    {
        if (Timeline is not { IsEmpty: false } t) return;
        (_anchorTime, _anchorWall, _fedThrough) = (Math.Clamp(at, t.First, t.Last), LiveMapOverlay.Now, null);
        _pass++;
        SetPlayhead(_anchorTime);
        _feedSoon.Trigger();
        Animated?.Invoke();
    }

    private void SetPlayhead(long at)
    {
        Playhead = at;
        PlayheadText = DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime.ToString(DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime.Date == DateTime.Today ? "T" : "G");
    }

    [RelayCommand]
    private void ReturnToLive()
    {
        IsPlaying = false;
        Mode = _before == LiveMapMode.Paused ? LiveMapMode.Paused : LiveMapMode.Live;
        _before = LiveMapMode.Live;
        Playhead = null;
        PlayheadText = "";
        Animations.Clear();
        if (IsLive) TakeHeld();
        else ReloadFeed();
        UpdateStatus();
        Animated?.Invoke();
    }

    /// <summary>To the packet before; from live that starts a replay at the newest one.</summary>
    [RelayCommand]
    private void StepBack()
    {
        if (Timeline is not { IsEmpty: false } t) return;
        if (!IsReplay) { EnterReplay(t.Packets[^1].First.ReceivedAt); FeedOne(); return; }
        var now = TimeNow(LiveMapOverlay.Now);
        if (t.Packets.LastOrDefault(p => p.First.ReceivedAt < now) is { } p) { Seek(p.First.ReceivedAt); FeedOne(); }
    }

    [RelayCommand]
    private void StepForward()
    {
        if (!IsReplay || Timeline is not { } t) return;
        var now = TimeNow(LiveMapOverlay.Now);
        if (t.Packets.FirstOrDefault(p => p.First.ReceivedAt > now) is { } p) { Seek(p.First.ReceivedAt); FeedOne(); }
        else ReturnToLive();
    }

    /// <summary>Shows the packet at the playhead moving, also while the replay is stopped.</summary>
    private void FeedOne()
    {
        if (IsPlaying || Timeline?.PacketAt(_anchorTime) is not { } p) return;
        Animations.Clear();
        foreach (var r in p.Arrivals) Animations.Schedule(RouteOf(r), r.PacketHash, r.Payload, LiveMapOverlay.Now, 1, _pass);
        Animated?.Invoke();
    }

    public void BeginScrub()
    {
        if (Timeline is not { IsEmpty: false } t) return;
        if (!IsReplay) EnterReplay(t.Last);
        _resumeAfterScrub = IsPlaying;
        IsPlaying = false;
    }

    public void Scrub(long to)
    {
        Seek(to);
        FeedOne();
    }

    public void EndScrub()
    {
        if (_resumeAfterScrub) { Reanchor(LiveMapOverlay.Now); IsPlaying = true; }
        _resumeAfterScrub = false;
        Animated?.Invoke();
    }

    /// <summary>Called for every frame: a running replay starts the packets that are due.</summary>
    public void OnFrame(double wall)
    {
        if (!IsReplay || !IsPlaying || Timeline is not { IsEmpty: false } t) return;
        var rate = Rate;
        var through = Math.Min(TimeNow(wall), t.Last);
        var from = _fedThrough ?? _anchorTime;
        foreach (var p in t.Packets.SelectMany(p => p.Arrivals).Where(r => r.ReceivedAt <= through && (_fedThrough is null ? r.ReceivedAt >= from : r.ReceivedAt > from)))
            Animations.Schedule(RouteOf(p), p.PacketHash, p.Payload, _anchorWall + (p.ReceivedAt - _anchorTime) / 1000.0 / rate, rate, _pass);
        _fedThrough = through;
        SetPlayhead(through);
        if (Environment.TickCount64 - _feedAt > 500) { _feedAt = Environment.TickCount64; ReloadFeed(); }
        if (through < t.Last) return;
        IsPlaying = false;
        ReloadFeed();
        Animated?.Invoke();
    }

    private long _feedAt;

    // MARK: Sound

    partial void OnIsSoundOnChanged(bool value)
    {
        Core.Settings.Update(s => s.LiveMapSound = value);
        if (_visible) _sounds.SetOn(value);
    }

    /// <summary>Packets passed a repeater or arrived.</summary>
    public void OnCrossed(IReadOnlyList<LiveMapAnimations.Crossing> crossings, int onTheirWay, double now, Func<GeoPoint, double> pan)
    {
        if (IsSoundOn) _sounds.Play(crossings, onTheirWay, now, pan);
    }
}
