using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC1.Core.Models;
using MC1.Core.Services;
using MC1.Windows.Controls;
using MC1.Windows.Services;
using MeshCore;

namespace MC1.Windows.ViewModels;

// ───────────────────────────── RX log ─────────────────────────────

/// <summary>A packet in the list; with duplicates grouped, all the copies of it that were heard.</summary>
public sealed partial class RxLogRow : ObservableObject
{
    /// <param name="nodes">Known nodes, to name who a packet is from and for.</param>
    public RxLogRow(RxLogRecord r, MC1.Core.Maps.LiveMapNodes? nodes = null)
    {
        Record = r;
        Time = DateTimeOffset.FromUnixTimeMilliseconds(r.ReceivedAt).LocalDateTime.ToString(Formatters.Use24h ? "HH:mm:ss" : "h:mm:ss tt");
        Type = PacketLook.Name(r.Payload);
        _copies.Add(r);
        Route = r.Route.DisplayName();
        Hops = r.PathLength == 0xFF ? "–" : r.HopCount.ToString();
        Snr = r.Snr is { } s ? $"{s:0.#}" : "–";
        Rssi = r.Rssi is { } rs ? rs.ToString() : "–";
        Region = r.RegionScope ?? (IsUnscoped(r.TransportCode) ? L.T("Unscoped") : null);
        Summary = r.Payload switch
        {
            PayloadType.GroupText when r.Decrypt == DecryptStatus.Success => $"[{r.ChannelName}] {MC1.Core.Utilities.MessagePreview.Text(r.DecodedText ?? "")}",
            PayloadType.GroupText => r.ChannelName is not null ? L.F("[{0}] (couldn't decrypt)", r.ChannelName) : L.T("Channel message (unknown channel)"),
            PayloadType.TextMessage when r.Decrypt == DecryptStatus.Success => L.F("From {0}: {1}", r.FromContactName, r.DecodedText),
            PayloadType.TextMessage => L.T("Direct message (not for you)"),
            PayloadType.GroupData when r.Decrypt == DecryptStatus.Success => $"[{r.ChannelName}] {(r.DecodedText is { Length: > 0 } t ? MC1.Core.Utilities.MessagePreview.Text(t) : L.T("Channel data"))}",
            PayloadType.GroupData => L.T("Channel data (unknown channel)"),
            PayloadType.Advert => (r.FromContactName ?? RxLogSearch.AdvertName(r)) is { } n ? L.F("Advert from {0}", n) : L.T("Advert"),
            PayloadType.Ack => L.T("Acknowledgement"),
            PayloadType.Path or PayloadType.Request or PayloadType.Response when r.PacketPayload.Length >= 2 => $"{Who(r.PacketPayload[1])} → {Who(r.PacketPayload[0])}",
            PayloadType.Path => L.T("Path return"),
            PayloadType.Trace => L.T("Trace"),
            PayloadType.Request => L.T("Request"),
            PayloadType.Response => L.T("Response"),
            PayloadType.AnonRequest => L.T("Anonymous request (login)"),
            PayloadType.Control => L.T("Control"),
            _ => L.Plural(r.RawPayload.Length, "{0} byte", "{0} bytes"),
        };
        TypeColor = PacketLook.Hex(r.Payload);
        string Who(byte hash) => nodes?.NameOf([hash]) ?? $"{hash:X2}";
    }

    private readonly List<RxLogRecord> _copies = [];
    /// <summary>Every time it was heard, first to last.</summary>
    public IReadOnlyList<RxLogRecord> Copies => _copies;
    public string CopiesText => _copies.Count > 1 ? $"×{_copies.Count}" : "";
    public string CopiesTip => L.Plural(_copies.Count, "Received once", "Received {0} times");
    public bool HasCopies => _copies.Count > 1;

    /// <summary>The same packet was heard another time (another way through the mesh).</summary>
    public void Add(RxLogRecord copy)
    {
        _copies.Add(copy);
        _copies.Sort((a, b) => a.ReceivedAt.CompareTo(b.ReceivedAt));
        OnPropertyChanged(nameof(CopiesText));
        OnPropertyChanged(nameof(CopiesTip));
        OnPropertyChanged(nameof(HasCopies));
    }

    /// <summary>
    /// A transport code whose first little-endian UInt16 is 0 was sent unscoped (no region). Shorter codes are not
    /// unscoped. Reads only what is there, so a short or odd code can't break the log.
    /// </summary>
    public static bool IsUnscoped(byte[]? transportCode) => transportCode is { Length: >= 2 } tc && tc[0] == 0 && tc[1] == 0;

    public RxLogRecord Record { get; }
    public string Time { get; }
    public string Type { get; }
    public string TypeColor { get; }
    public string Route { get; }
    public string Hops { get; }
    public string HopsText => Record.PathLength == 0xFF ? "" : L.Plural(Record.HopCount, "{0} hop", "{0} hops");
    public string SnrText => Record.Snr is null ? "–" : $"{Snr} dB";
    public string RssiText => Record.Rssi is null ? "" : $"{Rssi} dBm";
    public string Snr { get; }
    public string Rssi { get; }
    public string? Region { get; }
    public string Summary { get; }
}

/// <summary>A kind of packet in the filter.</summary>
public sealed partial class RxTypeChoice(PayloadType type, bool shown, Action changed) : ObservableObject
{
    public PayloadType Type { get; } = type;
    public string Name => PacketLook.Name(Type);
    public string Color => PacketLook.Hex(Type);
    [ObservableProperty] private bool _isShown = shown;
    partial void OnIsShownChanged(bool value) => changed();
}

public sealed partial class RxLogViewModel : ToolPage
{
    private const int Capacity = 2000;
    private readonly MainWindowViewModel _main;
    /// <summary>Newest first, whatever the filter.</summary>
    private readonly List<RxLogRecord> _all = new();
    private readonly Debouncer _refilter;
    private readonly RxLogFilterSettings _filter;
    private RxLogSearch _query = new("", []);
    private MC1.Core.Maps.LiveMapNodes _nodes = MC1.Core.Maps.LiveMapNodes.Empty;
    private bool _batch;

    public RxLogViewModel(MainWindowViewModel main)
    {
        _main = main;
        _refilter = new Debouncer(TimeSpan.FromMilliseconds(150), ApplyFilter);
        var saved = Core.Settings.Current.RxLogFilter;
        _filter = new RxLogFilterSettings { Route = saved.Route, Decrypt = saved.Decrypt, HiddenTypes = [.. saved.HiddenTypes], GroupDuplicates = saved.GroupDuplicates };
        _route = (int)_filter.Route;
        _decrypt = (int)_filter.Decrypt;
        _groupDuplicates = _filter.GroupDuplicates;
        Types = PacketLook.All.Select(t => new RxTypeChoice(t, !_filter.HiddenTypes.Contains((int)t), FilterChanged)).ToList();
        IsFiltered = _filter.HidesPackets();
        Action<MC1.Core.Models.RxLogRecord> onEntry = r => Ui(() => Add(r));
        Core.RxLog.EntryAdded += onEntry;
        Track(() => Core.RxLog.EntryAdded -= onEntry);
    }

    public ObservableCollection<RxLogRow> Rows { get; } = new();
    public IReadOnlyList<RxTypeChoice> Types { get; }
    public IReadOnlyList<string> Routes { get; } = [L.T("All"), L.T("Flood only"), L.T("Direct only")];
    public IReadOnlyList<string> DecryptStates { get; } = [L.T("All"), L.T("Decrypted"), L.T("Failed")];

    [ObservableProperty] private int _route;
    [ObservableProperty] private int _decrypt;
    [ObservableProperty] private bool _groupDuplicates;
    /// <summary>Some packets are hidden by the filter.</summary>
    [ObservableProperty] private bool _isFiltered;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private bool _paused;
    /// <summary>Packets that came in while the list stands still.</summary>
    [ObservableProperty] private int _pendingCount;
    [ObservableProperty] private RxLogRow? _selected;
    [ObservableProperty] private string _countText = "";
    [ObservableProperty] private string _detailText = "";
    [ObservableProperty] private bool _loggingEnabled;
    [ObservableProperty] private string? _emptyTitle;
    [ObservableProperty] private string? _emptyHint;
    public string PendingText => L.F("{0} new", PendingCount);
    partial void OnPendingCountChanged(int value) => OnPropertyChanged(nameof(PendingText));

    /// <summary>The list stands still while it's scrolled down (told by the view), so what is being read doesn't move away.</summary>
    public bool IsAtTop { get; private set; } = true;

    /// <summary>The view scrolls the list to its start.</summary>
    public event Action? ScrollToTopRequested;

    public void SetAtTop(bool top)
    {
        if (IsAtTop == top) return;
        IsAtTop = top;
        if (top && PendingCount > 0 && !Paused) ShowPending();
    }

    private bool IsHeld => Paused || !IsAtTop;

    private void Add(RxLogRecord r)
    {
        _all.Insert(0, r);
        if (_all.Count > Capacity) _all.RemoveAt(_all.Count - 1);
        if (IsHeld) { if (Matches(r)) PendingCount++; }
        else
        {
            Show(r);
            while (Rows.Count > Capacity) Rows.RemoveAt(Rows.Count - 1);
        }
        UpdateCount();
    }

    private void Show(RxLogRecord r)
    {
        if (!Matches(r)) return;
        // A copy joins the packet's row, which keeps its place.
        if (GroupDuplicates && r.PacketHash.Length > 0 && Rows.FirstOrDefault(x => x.Record.PacketHash == r.PacketHash) is { } row)
        {
            row.Add(r);
            if (ReferenceEquals(row, Selected)) Describe(row);
        }
        else Rows.Insert(0, new RxLogRow(r, _nodes));
        UpdateEmpty();
    }

    [RelayCommand]
    private void ShowPending()
    {
        Paused = false;
        IsAtTop = true;
        ApplyFilter();
        ScrollToTopRequested?.Invoke();
    }

    public override void OnShown()
    {
        LoggingEnabled = Core.Settings.Current.RxLogEnabled;
        Reload();
    }

    partial void OnLoggingEnabledChanged(bool value)
    {
        if (Core.Settings.Current.RxLogEnabled != value) Core.Settings.Update(s => s.RxLogEnabled = value);
        UpdateEmpty();
    }

    partial void OnPausedChanged(bool value)
    {
        if (!value && PendingCount > 0) ShowPending();
    }

    partial void OnRouteChanged(int value) => FilterChanged();
    partial void OnDecryptChanged(int value) => FilterChanged();
    partial void OnGroupDuplicatesChanged(bool value) => FilterChanged();
    partial void OnSearchChanged(string value) => _refilter.Trigger();

    private void FilterChanged()
    {
        if (_batch) return;
        _filter.Route = (RxRouteFilter)Math.Clamp(Route, 0, 2);
        _filter.Decrypt = (RxDecryptFilter)Math.Clamp(Decrypt, 0, 2);
        _filter.HiddenTypes = Types.Where(t => !t.IsShown).Select(t => (int)t.Type).ToList();
        _filter.GroupDuplicates = GroupDuplicates;
        IsFiltered = _filter.HidesPackets();
        Core.Settings.Update(s => s.RxLogFilter = new RxLogFilterSettings { Route = _filter.Route, Decrypt = _filter.Decrypt, HiddenTypes = [.. _filter.HiddenTypes], GroupDuplicates = _filter.GroupDuplicates });
        ApplyFilter();
    }

    /// <summary>Shows every packet again (the search too).</summary>
    [RelayCommand]
    private void ClearFilters()
    {
        _batch = true;
        (Route, Decrypt) = (0, 0);
        foreach (var t in Types) t.IsShown = true;
        _batch = false;
        Search = "";
        FilterChanged();
    }

    [RelayCommand]
    private void HideType(RxLogRow row)
    {
        if (Types.FirstOrDefault(t => t.Type == row.Record.Payload) is { } type) type.IsShown = false;
    }

    [RelayCommand] private Task CopyHash(RxLogRow row) => AppHost.Dialogs.CopyToClipboard(row.Record.PacketHash);
    [RelayCommand] private Task CopyRaw(RxLogRow row) => AppHost.Dialogs.CopyToClipboard(Convert.ToHexString(row.Record.RawPayload));

    partial void OnSelectedChanged(RxLogRow? value)
    {
        if (value is null) DetailText = "";
        else Describe(value);
    }

    private void Describe(RxLogRow value)
    {
        var r = value.Record;
        // Label / value rows; the labels are padded to one column (at least as wide as the English layout).
        var rows = new List<(string Label, string Value)>
        {
            (L.T("Received"), $"{DateTimeOffset.FromUnixTimeMilliseconds(r.ReceivedAt).LocalDateTime:yyyy-MM-dd HH:mm:ss.fff}"),
            (L.T("Type"), $"{value.Type} (v{r.PayloadVersion})"),
            (L.T("Route"), r.RegionScope is { } rg ? L.F("{0} · region {1}", value.Route, rg)
                : RxLogRow.IsUnscoped(r.TransportCode) ? L.F("{0} · region {1}", value.Route, L.T("Unscoped"))
                : r.TransportCode is { Length: > 0 } tc ? L.F("{0} · transport {1}", value.Route, Convert.ToHexString(tc)) : value.Route),
            (L.T("Signal"), $"SNR {value.Snr} dB · RSSI {value.Rssi} dBm"),
        };
        if (r.PathLength != 0xFF && r.HopCount > 0)
        {
            var hops = PathEncoding.HopHexes(r.PathNodes, r.HashSize).Select(h => Core.Contacts.ResolveHopName(Convert.FromHexString(h)) is { } n ? $"{h} ({n})" : h);
            rows.Add((L.T("Path"), string.Join(" → ", hops)));
        }
        else rows.Add((L.T("Path"), r.PathLength == 0 ? L.T("direct (0 hops)") : "–"));
        if (r.ChannelName is not null) rows.Add((L.T("Channel"), r.ChannelName));
        if (r.FromContactName is not null) rows.Add((L.T("From"), r.FromContactName));
        if (r.SenderTimestamp is { } ts) rows.Add((L.T("Sent at"), $"{DateTimeOffset.FromUnixTimeSeconds(ts).LocalDateTime:yyyy-MM-dd HH:mm:ss}"));
        if (r.DecodedText is not null) rows.Add((L.T("Text"), r.DecodedText));
        rows.Add((L.T("Decrypt"), DecryptText(r.Decrypt)));
        if (r.DataType is { } dataType) rows.Add((L.T("Data type"), $"0x{dataType:X4}"));
        rows.Add((L.T("Size"), L.Plural(r.RawPayload.Length, "{0} byte", "{0} bytes")));
        rows.Add((L.T("Hash"), r.PacketHash));
        var width = Math.Max(11, rows.Max(x => x.Label.Length) + 2);
        var sb = new StringBuilder();
        foreach (var (label, text) in rows) sb.AppendLine(label.PadRight(width) + text);
        if (value.HasCopies)
        {
            sb.AppendLine();
            sb.AppendLine(L.Plural(value.Copies.Count, "Received once", "Received {0} times") + ":");
            foreach (var c in value.Copies)
            {
                var via = c.PathLength == 0xFF || c.HopCount == 0 ? L.T("direct (0 hops)") : string.Join(" → ", PathEncoding.HopHexes(c.PathNodes, c.HashSize));
                sb.AppendLine($"  {DateTimeOffset.FromUnixTimeMilliseconds(c.ReceivedAt).LocalDateTime:HH:mm:ss}  SNR {c.Snr:0.#}  RSSI {c.Rssi}  {via}");
            }
        }
        sb.AppendLine();
        sb.AppendLine(L.T("Raw packet:"));
        sb.AppendLine(HexDump(r.RawPayload));
        DetailText = sb.ToString();
    }

    private static string DecryptText(DecryptStatus s) => s switch
    {
        DecryptStatus.Success => L.T("Decrypted"),
        DecryptStatus.NoMatchingKey => L.T("No key"),
        DecryptStatus.DmNoMatchingKey => L.T("No key (direct message)"),
        DecryptStatus.Pending => L.T("Has key"),
        _ => "–",
    };

    private static string HexDump(byte[] data)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < data.Length; i += 16)
        {
            var chunk = data.AsSpan(i, Math.Min(16, data.Length - i));
            sb.Append($"{i:X4}  ");
            for (var j = 0; j < 16; j++) sb.Append(j < chunk.Length ? $"{chunk[j]:X2} " : "   ");
            sb.Append(' ');
            foreach (var b in chunk) sb.Append(b is >= 32 and < 127 ? (char)b : '.');
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private void Reload()
    {
        _all.Clear();
        _all.AddRange(Core.RxLog.Recent(Capacity));
        _nodes = new MC1.Core.Maps.LiveMapNodes(Core.Contacts.GetAll(), Core.Contacts.GetDiscovered());
        ApplyFilter();
    }

    private bool Matches(RxLogRecord r) => _filter.Matches(r) && _query.Matches(r);

    private void ApplyFilter()
    {
        var selected = Selected?.Record.Id;
        _query = new RxLogSearch(Search, Search.Trim().Length == 0 ? [] : Core.Contacts.GetAll());
        Rows.Clear();
        var byHash = new Dictionary<string, RxLogRow>();
        foreach (var r in _all)
        {
            if (!Matches(r)) continue;
            if (GroupDuplicates && r.PacketHash.Length > 0)
            {
                if (byHash.TryGetValue(r.PacketHash, out var row)) { row.Add(r); continue; }
                byHash[r.PacketHash] = row = new RxLogRow(r, _nodes);
                Rows.Add(row);
            }
            else Rows.Add(new RxLogRow(r, _nodes));
        }
        PendingCount = 0;
        if (selected is not null) Selected = Rows.FirstOrDefault(r => r.Copies.Any(c => c.Id == selected));
        UpdateCount();
    }

    private void UpdateCount()
    {
        var shown = Rows.Sum(r => r.Copies.Count) + PendingCount;
        CountText = shown >= _all.Count ? L.Plural(_all.Count, "{0} packet", "{0} packets") : L.F("{0} of {1} packets", shown, _all.Count);
        UpdateEmpty();
    }

    private void UpdateEmpty()
    {
        (EmptyTitle, EmptyHint) = Rows.Count > 0 ? (null, null)
            : _all.Count > 0 ? (L.T("No matching packets"), L.T("No packets match the search and filters."))
            : !LoggingEnabled ? (L.T("Logging off"), L.T("Turn logging on to see packets here."))
            : Core.IsConnected ? (L.T("Listening…"), L.T("Packets appear here as your radio hears them."))
            : (L.T("Not connected"), L.T("Connect to your radio to see its packets."));
    }

    [RelayCommand]
    private async Task Clear()
    {
        if (!await AppHost.Dialogs.Confirm(L.T("Clear RX log?"), L.T("Deletes every logged packet for this radio."), L.T("Clear"), true)) return;
        Core.RxLog.Clear();
        Reload();
        Selected = null;
    }

    [RelayCommand]
    private async Task Export()
    {
        var path = await AppHost.Dialogs.PickSaveFile(L.T("Export RX log"), $"rxlog-{DateTime.Now:yyyyMMdd-HHmm}.csv", "csv", L.T("CSV file"));
        if (path is null) return;
        var sb = new StringBuilder("time,type,route,hops,snr,rssi,region,path,channel,from,text,hash,raw\n");
        foreach (var r in _all.AsEnumerable().Reverse())
        {
            var row = new RxLogRow(r);
            string Esc(string? s) => s is null ? "" : "\"" + s.Replace("\"", "\"\"") + "\"";
            sb.Append(DateTimeOffset.FromUnixTimeMilliseconds(r.ReceivedAt).ToString("o")).Append(',')
              .Append(r.Payload.DisplayName()).Append(',').Append(row.Route).Append(',').Append(row.Hops).Append(',')
              .Append(r.Snr?.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',').Append(r.Rssi).Append(',')
              .Append(Esc(r.RegionScope)).Append(',').Append(Convert.ToHexString(r.PathNodes)).Append(',')
              .Append(Esc(r.ChannelName)).Append(',').Append(Esc(r.FromContactName)).Append(',').Append(Esc(r.DecodedText)).Append(',')
              .Append(r.PacketHash).Append(',').Append(Convert.ToHexString(r.RawPayload)).Append('\n');
        }
        await File.WriteAllTextAsync(path, sb.ToString());
        _main.ShowToast(L.T("Exported"), L.Plural(_all.Count, "{0} packet saved.", "{0} packets saved."));
    }

    [RelayCommand]
    private async Task CopyDetail()
    {
        if (DetailText.Length > 0) await AppHost.Dialogs.CopyToClipboard(DetailText);
    }
}

// ───────────────────────────── Noise floor ─────────────────────────────

public sealed partial class NoiseFloorViewModel : ToolPage
{
    private readonly List<ChartPoint> _noise = new();
    private readonly List<ChartPoint> _rssi = new();
    private readonly List<ChartPoint> _snr = new();

    public NoiseFloorViewModel(MainWindowViewModel main)
    {
        Action<NoiseReading> onReading = r => Ui(() => Add(r));
        Core.Tools.NoiseReadingAdded += onReading;
        Track(() => Core.Tools.NoiseReadingAdded -= onReading);
        OnStatus(() => Ui(() => IsMonitoring = Core.Tools.IsNoiseMonitoring));
    }

    public ObservableCollection<ChartSeries> SignalSeries { get; } = new();
    public ObservableCollection<ChartSeries> SnrSeries { get; } = new();
    public IReadOnlyList<string> Intervals { get; } =
        [L.Plural(1, "{0} second", "{0} seconds"), L.Plural(2, "{0} second", "{0} seconds"), L.Plural(5, "{0} second", "{0} seconds"), L.Plural(10, "{0} second", "{0} seconds")];

    [ObservableProperty] private bool _isMonitoring;
    [ObservableProperty] private int _intervalIndex = 1;
    [ObservableProperty] private string _currentNoise = "–";
    [ObservableProperty] private string _quality = "";
    [ObservableProperty] private string _qualityColor = "#6B7280";
    [ObservableProperty] private string _currentRssi = "–";
    [ObservableProperty] private string _currentSnr = "–";
    [ObservableProperty] private string _stats = "";
    [ObservableProperty] private int _revision;
    [ObservableProperty] private string? _status;

    public override void OnShown() => IsMonitoring = Core.Tools.IsNoiseMonitoring;

    private TimeSpan Interval => IntervalIndex switch { 0 => TimeSpan.FromSeconds(1), 2 => TimeSpan.FromSeconds(5), 3 => TimeSpan.FromSeconds(10), _ => TimeSpan.FromSeconds(2) };

    partial void OnIntervalIndexChanged(int value)
    {
        if (IsMonitoring) Core.Tools.StartNoiseMonitor(Interval);
    }

    [RelayCommand]
    private void Toggle()
    {
        if (Core.Tools.IsNoiseMonitoring) { Core.Tools.StopNoiseMonitor(); IsMonitoring = false; return; }
        if (!Core.IsConnected) { Status = L.T("Connect to your radio first."); return; }
        Status = null;
        Core.Tools.StartNoiseMonitor(Interval);
        IsMonitoring = true;
    }

    [RelayCommand]
    private void Reset()
    {
        _noise.Clear(); _rssi.Clear(); _snr.Clear();
        Rebuild();
        Stats = "";
    }

    private void Add(NoiseReading r)
    {
        var x = r.Time.ToUnixTimeMilliseconds();
        _noise.Add(new ChartPoint(x, r.NoiseFloor));
        _rssi.Add(new ChartPoint(x, r.LastRssi));
        _snr.Add(new ChartPoint(x, r.LastSnr));
        const int max = 600;
        if (_noise.Count > max) { _noise.RemoveAt(0); _rssi.RemoveAt(0); _snr.RemoveAt(0); }
        CurrentNoise = $"{r.NoiseFloor} dBm";
        Quality = ToolsService.NoiseQuality(r.NoiseFloor);
        // Colour from the English rating key (the shown text is translated).
        QualityColor = ToolsService.NoiseQualityKey(r.NoiseFloor) switch { "Excellent" => "#22A06B", "Good" => "#65A30D", "Fair" => "#F59E0B", _ => "#E5484D" };
        CurrentRssi = $"{r.LastRssi} dBm";
        CurrentSnr = $"{r.LastSnr:0.#} dB";
        Stats = L.Plural(_noise.Count, "Noise floor min {1:0} · avg {2:0.#} · max {3:0} dBm over {0} sample", "Noise floor min {1:0} · avg {2:0.#} · max {3:0} dBm over {0} samples",
            _noise.Min(p => p.Y), _noise.Average(p => p.Y), _noise.Max(p => p.Y));
        Rebuild();
    }

    private void Rebuild()
    {
        SignalSeries.Clear();
        SignalSeries.Add(new ChartSeries { Name = L.T("Noise floor"), Color = "#E5484D", Points = _noise.ToList(), Fill = true });
        SignalSeries.Add(new ChartSeries { Name = L.T("Last RSSI"), Color = "#2463EB", Points = _rssi.ToList() });
        SnrSeries.Clear();
        SnrSeries.Add(new ChartSeries { Name = L.T("Last SNR"), Color = "#22A06B", Points = _snr.ToList(), Fill = true });
        Revision++;
    }
}

// ───────────────────────────── Node discovery ─────────────────────────────

public sealed partial class DiscoveredNeighbourRow : ObservableObject
{
    public required DiscoveredNeighbour Node { get; init; }
    public string Name => Node.Name ?? Node.Type switch
    {
        ContactType.Repeater => L.T("Unknown repeater"),
        ContactType.Room => L.T("Unknown room server"),
        ContactType.Sensor => L.T("Unknown sensor"),
        _ => L.T("Unknown companion"),
    };
    public string KeyText => Convert.ToHexString(Node.PublicKey.Length > 8 ? Node.PublicKey[..8] : Node.PublicKey);
    public string IconKey => Formatters.ContactIcon(Node.Type);
    public string? Emoji => Formatters.AvatarEmoji(Node.Name);
    public string Color => Formatters.ContactColor(Node.Type);
    public string Signal => L.F("SNR {0:0.#} dB (they heard you {1:0.#} dB) · RSSI {2} dBm", Node.Snr, Node.SnrIn, Node.Rssi);
    public bool IsKnown => Node.Name is not null;
    [ObservableProperty] private bool _added;
}

public sealed partial class NodeDiscoveryViewModel : ToolPage
{
    private readonly MainWindowViewModel _main;
    private CancellationTokenSource? _cts;

    public NodeDiscoveryViewModel(MainWindowViewModel main)
    {
        _main = main;
        Results.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowHiddenRepeatersNote));
        // A scan keeps listening while the user is on another page; only rebuilding the UI retires this one.
        Track(() => _cts?.Cancel());
    }

    public ObservableCollection<DiscoveredNeighbourRow> Results { get; } = new();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowHiddenRepeatersNote))] private bool _includeRepeaters = true;
    [ObservableProperty] private bool _includeRooms = true;
    [ObservableProperty] private bool _includeSensors = true;
    [ObservableProperty] private int _listenSeconds = 10;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowHiddenRepeatersNote))] private bool _isScanning;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private double _progress;

    /// <summary>Why a repeater may not answer, shown with the scan prompt and after a scan nobody answered (as on the iPhone).</summary>
    public string HiddenRepeatersNote => L.T("Repeaters with both advert intervals set to 0 don't respond to the discovery ping.");

    public bool ShowHiddenRepeatersNote => IncludeRepeaters && !IsScanning && Results.Count == 0;

    /// <summary>Replies are only added to the scan they answered.</summary>
    private int _scanGeneration;

    [RelayCommand]
    private async Task Scan()
    {
        if (!Core.IsConnected) { Status = L.T("Connect to your radio first."); return; }
        if (!IncludeRepeaters && !IncludeRooms && !IncludeSensors) { Status = L.T("Pick at least one node type."); return; }
        var cts = new CancellationTokenSource();
        _cts = cts;
        var generation = ++_scanGeneration;
        Results.Clear();
        IsScanning = true;
        Status = L.T("Listening for replies…");
        Progress = 0;
        var started = DateTime.UtcNow;
        var listen = ListenSeconds;
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) => Progress = Math.Min(100, (DateTime.UtcNow - started).TotalSeconds / listen * 100);
        timer.Start();
        try
        {
            var found = await Core.Tools.DiscoverNodesAsync(IncludeRepeaters, IncludeRooms, IncludeSensors, TimeSpan.FromSeconds(listen),
                n => Ui(() => { if (generation == _scanGeneration) Results.Add(new DiscoveredNeighbourRow { Node = n }); }), cts.Token);
            Status = found.Count == 0 ? L.T("No nodes replied. Discovery only reaches nodes in direct radio range (zero hop).") : L.Plural(found.Count, "{0} node replied.", "{0} nodes replied.");
        }
        catch (Exception ex) { Status = L.F("Discovery failed: {0}", ex.Message); }
        finally { timer.Stop(); Progress = 100; IsScanning = false; _cts = null; }
    }

    [RelayCommand] private void Stop() => _cts?.Cancel();

    [RelayCommand]
    private async Task Add(DiscoveredNeighbourRow row)
    {
        await Guard(async () =>
        {
            if (row.Node.PublicKey.Length < 32)
            {
                await AppHost.Dialogs.ShowError(L.T("Can't add yet"), L.T("Only part of this node's key is known. Wait for its advert, then add it from Contacts → Discover."));
                return;
            }
            await Core.Contacts.AddAsync(row.Node.PublicKey, row.Node.Name ?? Convert.ToHexString(row.Node.PublicKey[..4]), row.Node.Type, outPathLength: 0, outPath: []);
            row.Added = true;
            _main.ShowToast(L.T("Contact added"), L.F("{0} was added as a direct neighbour.", row.Name));
        }, L.T("Add node"));
    }
}
