using MC1.Core.Models;
using MC1.Core.Utilities;
using MeshCore;

namespace MC1.Core.Services;

public enum WatchPhase { CheckingStatus, LoggingIn, FetchingStatus, FetchingFirmware, FetchingTelemetry }

public enum WatchRefreshScope { All, SkippingFailed, FailedOnly }

/// <param name="BatteryMv">The newest battery reading, and when it was taken.</param>
public sealed record WatchRow(ContactRecord Contact, int? BatteryMv, int? BatteryPercent, long? CheckedAt, WatchPhase? Phase, bool MissingBattery, bool MissingFirmware)
{
    public WatchFailure Failure => (WatchFailure)Contact.WatchFailure;
}

/// <summary>
/// The Watchlist: nodes whose battery and firmware the user wants to see at a glance. A refresh asks one node after the other in
/// the background; whatever the user does meanwhile goes first.
/// </summary>
public sealed class WatchlistService(MeshApp app)
{
    /// <summary>Repeaters below this firmware level don't report their version.</summary>
    private const int OwnerInfoLevel = 2;
    private readonly object _lock = new();
    private readonly Dictionary<string, (bool Battery, bool Firmware)> _missing = new();
    private readonly HashSet<string> _firmwareChecked = [];
    private CancellationTokenSource? _run;
    private string? _activeId;
    private WatchPhase _phase;

    /// <summary>Rows or progress changed (raised on any thread).</summary>
    public event Action? Changed;

    public bool IsRefreshing { get { lock (_lock) return _run is not null; } }

    /// <summary>(done, total) of the running refresh.</summary>
    public (int Done, int Total) Progress { get; private set; }

    /// <summary>Repeaters and companions can be watched, except the radio's own virtual contact.</summary>
    public static bool IsEligible(ContactRecord c, byte[]? selfKey) =>
        c.ContactType == ContactType.Repeater || (c.TypeRaw == (int)ContactType.Chat && !(selfKey is not null && VContactIdentity.IsVContact(c.PublicKey, selfKey)));

    public bool CanWatch(ContactRecord c) => IsEligible(c, app.SelfInfo?.PublicKey);

    /// <summary>Repeaters first, then companions, each by name.</summary>
    public IReadOnlyList<WatchRow> Rows()
    {
        if (app.RadioId is not { } radioId) return [];
        string? active;
        WatchPhase phase;
        Dictionary<string, (bool Battery, bool Firmware)> missing;
        lock (_lock) { active = _run is null ? null : _activeId; phase = _phase; missing = new(_missing); }
        return Watched().Select(c =>
        {
            var snapshot = app.Db.GetLatestBattery(radioId, c.PublicKey);
            var m = missing.GetValueOrDefault(c.Id);
            return new WatchRow(c, snapshot?.BatteryMv, snapshot?.BatteryMv is { } mv ? OcvPresets.Percent(mv, OcvPresets.Default.Curve) : null,
                snapshot?.CapturedAt, c.Id == active ? phase : null, m.Battery, m.Firmware);
        }).ToList();
    }

    private IEnumerable<ContactRecord> Watched() => app.Contacts.GetAll().Where(c => c.IsWatched && CanWatch(c))
        .OrderBy(c => c.ContactType != ContactType.Repeater).ThenBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase);

    /// <summary>Adds or removes a node. Added ones also become a favourite, so the radio keeps them when its list is full.</summary>
    public async Task SetWatchedAsync(ContactRecord contact, bool watched)
    {
        if (watched && !CanWatch(contact)) throw new MessageServiceException(L.T("This node can't be on the Watchlist."));
        if (watched && !contact.IsFavorite) await app.Contacts.SetFavoriteAsync(contact, true).ConfigureAwait(false);
        app.Db.SetWatched(contact.Id, watched);
        contact.IsWatched = watched;
        lock (_lock) _missing.Remove(contact.Id);
        app.Notify(DataKind.Contacts, contact.Id);
        RaiseChanged();
    }

    public void Cancel()
    {
        lock (_lock) _run?.Cancel();
    }

    /// <summary>Asks the watched nodes for their battery and firmware; returns when done (at once when one is running already).</summary>
    public async Task RefreshAsync(WatchRefreshScope scope = WatchRefreshScope.All)
    {
        if (!app.IsConnected) throw new MessageServiceException(L.T("Not connected to a radio."));
        var session = app.RequireSession();
        var targets = Watched().Where(c => scope switch
        {
            WatchRefreshScope.SkippingFailed => c.WatchFailure == 0,
            WatchRefreshScope.FailedOnly => c.WatchFailure != 0,
            _ => true,
        }).Select(c => c.Id).ToList();
        if (targets.Count == 0) return;
        CancellationTokenSource run;
        lock (_lock)
        {
            if (_run is not null) return;
            run = _run = new CancellationTokenSource();
            Progress = (0, targets.Count);
        }
        RaiseChanged();
        try
        {
            var queue = new Queue<(string Id, int Interruptions)>(targets.Select(t => (t, 0)));
            var done = 0;
            while (queue.TryDequeue(out var target) && !run.IsCancellationRequested && session.IsRunning && ReferenceEquals(session, app.Session))
            {
                if (app.Db.GetContact(target.Id) is { } contact)
                {
                    lock (_lock) _activeId = contact.Id;
                    try
                    {
                        await RefreshNodeAsync(contact, run.Token).ConfigureAwait(false);
                    }
                    catch (MeshRequestPreemptedException) when (target.Interruptions < 3)
                    {
                        // The user needed the radio: this node gets its turn again at the end.
                        queue.Enqueue((target.Id, target.Interruptions + 1));
                        continue;
                    }
                    catch (OperationCanceledException) { if (run.IsCancellationRequested || !session.IsRunning) break; }
                    catch (Exception ex)
                    {
                        if (!session.IsRunning) break;
                        app.Log.Info("Watchlist", $"{contact.DisplayName}: {ex.Message}");
                        var noReply = ex is MeshCoreException { Kind: MeshCoreErrorKind.Timeout } or RemoteNodeTimeoutException;
                        app.Db.SetWatchFailure(contact.Id, noReply ? WatchFailure.NoReply : WatchFailure.Other);
                    }
                }
                lock (_lock) Progress = (++done, targets.Count);
                RaiseChanged();
            }
        }
        finally
        {
            lock (_lock) { _run = null; _activeId = null; }
            run.Dispose();
            RaiseChanged();
        }
    }

    private async Task RefreshNodeAsync(ContactRecord c, CancellationToken ct)
    {
        if (c.ContactType != ContactType.Repeater)
        {
            Enter(WatchPhase.FetchingTelemetry);
            var telemetry = await app.Remote.RequestTelemetryAsync(c, ct, MeshRequestPriority.Background).ConfigureAwait(false);
            app.Db.SetWatchFailure(c.Id, WatchFailure.None);
            SetMissing(c.Id, battery: !telemetry.DataPoints.Any(p => p.Type == LppSensorType.Voltage), firmware: false);
            return;
        }

        LoginResult? login = null;
        Exception? statusError = null;
        var connected = app.Remote.Sessions().Any(s => s.IsConnected && s.PublicKey.SequenceEquals(c.PublicKey));
        var answered = false;
        if (connected)
        {
            Enter(WatchPhase.CheckingStatus);
            try { await app.Remote.RequestStatusAsync(c, ct, MeshRequestPriority.Background).ConfigureAwait(false); answered = true; }
            catch (MeshCoreException ex) when (ex.Kind == MeshCoreErrorKind.Timeout) { /* it may have forgotten us: sign in again */ }
        }
        if (!answered)
        {
            Enter(WatchPhase.LoggingIn);
            // Without a saved password, a guest sign-in is enough to read the status.
            login = await app.Remote.LoginAsync(c, null, remember: false, ct: ct, priority: MeshRequestPriority.Background).ConfigureAwait(false);
            Enter(WatchPhase.FetchingStatus);
            try { await app.Remote.RequestStatusAsync(app.Db.GetContact(c.Id) ?? c, ct, MeshRequestPriority.Background).ConfigureAwait(false); answered = true; }
            catch (MeshCoreException ex) { statusError = ex; }
        }

        var firmwareMissing = false;
        var firmwareAnswered = false;
        if (c.WatchFirmware is null || !_firmwareChecked.Contains(c.Id))
        {
            if (login?.FirmwareLevel is < OwnerInfoLevel) RememberFirmware(c, c.WatchFirmware ?? "");
            else
            {
                Enter(WatchPhase.FetchingFirmware);
                try
                {
                    var info = await app.Remote.RequestOwnerInfoAsync(c, ct, MeshRequestPriority.Background).ConfigureAwait(false);
                    RememberFirmware(c, info.FirmwareVersion);
                    firmwareAnswered = true;
                }
                // An old repeater that answers its status but not this just can't tell its version.
                catch (MeshCoreException ex) when (ex.Kind == MeshCoreErrorKind.Timeout && answered && string.IsNullOrEmpty(c.WatchFirmware) && login?.FirmwareLevel is null) { RememberFirmware(c, ""); }
                catch (MeshCoreException) { firmwareMissing = true; }
            }
        }
        if (!answered && !firmwareAnswered) throw statusError ?? MeshCoreException.Timeout();
        app.Db.SetWatchFailure(c.Id, WatchFailure.None);
        SetMissing(c.Id, !answered, firmwareMissing);
    }

    private void RememberFirmware(ContactRecord c, string version)
    {
        app.Db.SetWatchFirmware(c.Id, version);
        lock (_lock) _firmwareChecked.Add(c.Id);
    }

    private void SetMissing(string id, bool battery, bool firmware)
    {
        lock (_lock)
            if (battery || firmware) _missing[id] = (battery, firmware);
            else _missing.Remove(id);
    }

    private void Enter(WatchPhase phase)
    {
        lock (_lock) _phase = phase;
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { /* a view's problem isn't the refresh's */ }
    }

    public static string PhaseText(WatchPhase p) => p switch
    {
        WatchPhase.CheckingStatus => L.T("Checking status…"),
        WatchPhase.LoggingIn => L.T("Signing in…"),
        WatchPhase.FetchingStatus => L.T("Fetching status…"),
        WatchPhase.FetchingFirmware => L.T("Fetching firmware…"),
        _ => L.T("Fetching telemetry…"),
    };
}
