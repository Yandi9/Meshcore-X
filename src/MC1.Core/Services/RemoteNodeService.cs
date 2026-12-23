using System.Collections.Concurrent;
using System.Text.Json;
using MC1.Core.Models;
using MC1.Core.Utilities;
using MeshCore;

namespace MC1.Core.Services;

public class RemoteNodeException(string message) : Exception(message);

/// <summary>The node didn't answer in time.</summary>
public sealed class RemoteNodeTimeoutException(string message) : RemoteNodeException(message);

public sealed record LoginResult(bool Success, bool IsAdmin, RoomPermission Permission, DateTimeOffset? ServerTime, byte? FirmwareLevel = null);

/// <summary>Repeater and room-server administration: login/keep-alive, status, telemetry, neighbours, CLI.</summary>
public sealed partial class RemoteNodeService(MeshApp app)
{
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(90);
    private readonly ConcurrentDictionary<string, PendingCli> _pendingCli = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _keepAlives = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _cliSlots = new();
    private int _cliCounter;

    private sealed record PendingCli(string Id, string Command, string WirePrefix, bool AcceptAny, TaskCompletionSource<string> Tcs);

    public event Action<string, bool>? SessionStateChanged;

    private static string Prefix(byte[] key) => Convert.ToHexString(key, 0, Math.Min(6, key.Length));

    public IReadOnlyList<RemoteSessionRecord> Sessions() => app.RadioId is { } id ? app.Db.GetRemoteSessions(id) : [];

    public RemoteSessionRecord GetOrCreateSession(ContactRecord contact)
    {
        var radioId = app.RequireRadioId();
        var s = app.Db.GetRemoteSessionByKey(radioId, contact.PublicKey);
        if (s is null)
        {
            s = new RemoteSessionRecord { RadioId = radioId, PublicKey = contact.PublicKey, Name = contact.DisplayName, IsRoom = contact.ContactType == ContactType.Room, LastActivity = Time.Now() };
            app.Db.UpsertRemoteSession(s);
        }
        else if (s.Name != contact.DisplayName)
        {
            s.Name = contact.DisplayName;
            app.Db.UpsertRemoteSession(s);
        }
        return s;
    }

    public string? StoredPassword(byte[] key) => app.Secrets.GetPassword(key);
    public void ForgetPassword(byte[] key) => app.Secrets.DeletePassword(key);

    /// <summary>Logs into a repeater or room server. An empty password logs in as guest.</summary>
    public async Task<LoginResult> LoginAsync(ContactRecord contact, string? password, bool remember, IProgress<int>? timeoutSeconds = null, CancellationToken ct = default,
        MeshRequestPriority priority = MeshRequestPriority.Interactive)
    {
        try
        {
            return await WithFloodRecovery(contact, c => LoginOnceAsync(c, password, remember, timeoutSeconds, ct, priority), ct).ConfigureAwait(false);
        }
        catch (MeshCoreException ex) when (ex.Kind == MeshCoreErrorKind.Timeout)
        {
            throw new RemoteNodeTimeoutException(L.T("No response from the node (timed out)."));
        }
    }

    private async Task<LoginResult> LoginOnceAsync(ContactRecord contact, string? password, bool remember, IProgress<int>? timeoutSeconds, CancellationToken ct, MeshRequestPriority priority)
    {
        var session = app.RequireSession();
        var remote = GetOrCreateSession(contact);
        var pwd = password ?? app.Secrets.GetPassword(contact.PublicKey) ?? "";
        TimeSpan Budget(MessageSentInfo sent)
        {
            var timeout = RemoteTimeouts.Login(sent, contact.HopCount);
            timeoutSeconds?.Report((int)Math.Ceiling(timeout.TotalSeconds));
            return timeout;
        }
        LoginInfo? info;
        try { info = await session.LoginAsync(contact.PublicKey, pwd, Budget, priority, ct).ConfigureAwait(false); }
        catch (MeshCoreException ex) when (ex.FirmwareError == ErrorCode.NotFound)
        {
            // The radio lost this contact; re-add it (flood routed) and retry once.
            await session.AddContactAsync(contact.ToMeshContact() with { OutPathLength = 0xFF, OutPath = [] }, ct).ConfigureAwait(false);
            info = await session.LoginAsync(contact.PublicKey, pwd, Budget, priority, ct).ConfigureAwait(false);
        }
        if (info is null) throw new RemoteNodeException(L.T("Login failed — wrong password?"));
        var result = new LoginResult(true, info.IsAdmin, (RoomPermission)info.Permissions, info.ServerTime, info.FirmwareLevel);
        app.Db.SetRemoteSessionConnected(remote.Id, true, result.Permission);
        if (remember && password is not null) app.Secrets.SetPassword(contact.PublicKey, password);
        // A background check only reads the status: nothing has to be kept alive for it.
        if (priority == MeshRequestPriority.Interactive) StartKeepAlive(remote.Id);
        app.Notify(DataKind.Sessions, remote.Id);
        SessionStateChanged?.Invoke(remote.Id, true);
        return result;
    }

    public async Task LogoutAsync(RemoteSessionRecord remote)
    {
        StopKeepAlive(remote.Id);
        if (app.Session is { IsRunning: true } s)
        {
            try { await s.SendLogoutAsync(remote.PublicKey).ConfigureAwait(false); } catch (Exception ex) { app.Log.Debug("Remote", "Logout: " + ex.Message); }
        }
        app.Db.SetRemoteSessionConnected(remote.Id, false, RoomPermission.Guest);
        app.Notify(DataKind.Sessions, remote.Id);
        SessionStateChanged?.Invoke(remote.Id, false);
    }

    public void RemoveSession(RemoteSessionRecord remote)
    {
        StopKeepAlive(remote.Id);
        app.Db.DeleteRemoteSession(remote.Id);
        app.Notify(DataKind.Sessions);
        app.Notify(DataKind.Conversations);
    }

    private void StartKeepAlive(string sessionId)
    {
        StopKeepAlive(sessionId);
        var cts = new CancellationTokenSource();
        _keepAlives[sessionId] = cts;
        _ = Task.Run(async () =>
        {
            var failures = 0;
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(KeepAliveInterval, cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                var remote = app.Db.GetRemoteSession(sessionId);
                var session = app.Session;
                if (remote is null || session is null || !session.IsRunning) return;
                var contact = app.Db.GetContactByKey(remote.RadioId, remote.PublicKey);
                if (contact is null) { MarkDisconnected(sessionId); return; }
                if (contact.IsFloodRouted) continue; // keep-alives only make sense over a direct path
                try
                {
                    await session.SendKeepAliveAsync(remote.PublicKey, (uint)remote.LastSyncTimestamp, cts.Token).ConfigureAwait(false);
                    failures = 0;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    failures++;
                    app.Log.Warn("Remote", $"Keep-alive {failures}/2 failed for {remote.Name}: {ex.Message}");
                    if (failures >= 2) { MarkDisconnected(sessionId); return; }
                }
            }
        });
    }

    private void MarkDisconnected(string sessionId)
    {
        StopKeepAlive(sessionId);
        app.Db.SetRemoteSessionConnected(sessionId, false);
        app.Notify(DataKind.Sessions, sessionId);
        SessionStateChanged?.Invoke(sessionId, false);
    }

    private void StopKeepAlive(string sessionId)
    {
        if (_keepAlives.TryRemove(sessionId, out var cts)) cts.Cancel();
    }

    internal void OnDisconnected()
    {
        foreach (var k in _keepAlives.Keys.ToList()) StopKeepAlive(k);
        foreach (var c in _pendingCli.Values) c.Tcs.TrySetException(new RemoteNodeException(L.T("Disconnected from radio")));
        _pendingCli.Clear();
    }

    // MARK: Status / telemetry / neighbours

    public async Task<StatusResponse> RequestStatusAsync(ContactRecord contact, CancellationToken ct = default, MeshRequestPriority priority = MeshRequestPriority.Interactive)
    {
        var s = await WithFloodRecovery(contact, _ => app.RequireSession().RequestStatusAsync(contact.PublicKey, contact.ContactType, ct, priority), ct, priority).ConfigureAwait(false);
        RecordStatus(s, contact.PublicKey);
        return s;
    }

    internal void RecordStatus(StatusResponse s, byte[]? fullKey = null)
    {
        var radioId = app.RadioId;
        if (radioId is null) return;
        var key = fullKey ?? app.Db.GetContactByPrefix(radioId, s.PublicKeyPrefix)?.PublicKey;
        if (key is null) return;
        // Avoid duplicate snapshots when both routed and binary replies arrive.
        var last = app.Db.GetSnapshots(radioId, key, Time.Now() - 5000).LastOrDefault();
        if (last is not null && last.Uptime == s.Uptime) return;
        app.Db.SaveSnapshot(new NodeSnapshotRecord
        {
            RadioId = radioId, PublicKey = key, BatteryMv = s.Battery, NoiseFloor = s.NoiseFloor, LastRssi = s.LastRssi, LastSnr = s.LastSnr,
            Uptime = s.Uptime, PacketsReceived = s.PacketsReceived, PacketsSent = s.PacketsSent, Airtime = s.Airtime, RxAirtime = s.RxAirtime, TxQueue = s.TxQueueLength,
        });
        app.Db.TouchContactHeard(radioId, key, Time.Now());
        app.Notify(DataKind.Snapshots, Convert.ToHexString(key));
    }

    public async Task<TelemetryResponse> RequestTelemetryAsync(ContactRecord contact, CancellationToken ct = default, MeshRequestPriority priority = MeshRequestPriority.Interactive)
    {
        var t = await WithFloodRecovery(contact, _ => app.RequireSession().RequestTelemetryAsync(contact.PublicKey, ct, priority), ct, priority).ConfigureAwait(false);
        var radioId = app.RequireRadioId();
        var points = t.DataPoints.Select(p => new { ch = p.Channel, type = p.Type.ToString(), name = p.Type.DisplayName(), value = p.Value.NumericValue, text = p.FormattedValue }).ToList();
        app.Db.SaveSnapshot(new NodeSnapshotRecord
        {
            RadioId = radioId, PublicKey = contact.PublicKey,
            BatteryMv = t.DataPoints.FirstOrDefault(p => p.Type == LppSensorType.Voltage)?.Value.NumericValue is { } v ? (int)(v * 1000) : null,
            TelemetryJson = JsonSerializer.Serialize(points),
        });
        foreach (var gps in t.DataPoints.Select(p => p.Value).OfType<LppValue.Gps>())
        {
            if (gps.Latitude != 0 || gps.Longitude != 0)
            {
                contact.Latitude = gps.Latitude;
                contact.Longitude = gps.Longitude;
                app.Db.UpsertContact(contact);
                app.Notify(DataKind.Contacts, contact.Id);
            }
        }
        app.Db.TouchContactHeard(radioId, contact.PublicKey, Time.Now());
        app.Notify(DataKind.Snapshots, contact.PublicKeyHex);
        return t;
    }

    public async Task<NeighboursResponse> RequestNeighboursAsync(ContactRecord contact, CancellationToken ct = default)
    {
        var n = await WithFloodRecovery(contact, _ => app.RequireSession().FetchAllNeighboursAsync(contact.PublicKey, ct: ct), ct).ConfigureAwait(false);
        var radioId = app.RequireRadioId();
        app.Db.SaveSnapshot(new NodeSnapshotRecord
        {
            RadioId = radioId, PublicKey = contact.PublicKey,
            NeighboursJson = JsonSerializer.Serialize(n.Neighbours.Select(x => new { key = Convert.ToHexString(x.PublicKeyPrefix), secs = x.SecondsAgo, snr = x.Snr })),
        });
        app.Notify(DataKind.Snapshots, contact.PublicKeyHex);
        return n;
    }

    public Task<OwnerInfoResponse> RequestOwnerInfoAsync(ContactRecord contact, CancellationToken ct = default, MeshRequestPriority priority = MeshRequestPriority.Interactive) =>
        WithFloodRecovery(contact, _ => app.RequireSession().RequestOwnerInfoAsync(contact.PublicKey, ct, priority), ct, priority);

    public Task<AclResponse> RequestAclAsync(ContactRecord contact, CancellationToken ct = default) =>
        WithFloodRecovery(contact, _ => app.RequireSession().RequestAclAsync(contact.PublicKey, ct), ct);

    public Task<MmaResponse> RequestMmaAsync(ContactRecord contact, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
        WithFloodRecovery(contact, _ => app.RequireSession().RequestMmaAsync(contact.PublicKey, from, to, ct), ct);

    public Task<IReadOnlyList<string>> RequestRegionsAsync(ContactRecord contact, CancellationToken ct = default) =>
        app.RequireSession().RequestRegionsAsync(contact.ToMeshContact(), ct);

    private readonly ConcurrentDictionary<string, DateTime> _failedRepairs = new();
    private readonly ConcurrentDictionary<string, MeshContact> _pathsToRestore = new();

    /// <summary>
    /// When a request over a stored direct path gets no answer, the path may be stale: it's cleared and the request is made
    /// once more by flood. If that doesn't help either, the old path is put back, so a node that was only out of reach for
    /// a while keeps its route. Background requests never touch the path, and neither does anything while "Path fallback" is off.
    /// </summary>
    private async Task<T> WithFloodRecovery<T>(ContactRecord contact, Func<ContactRecord, Task<T>> op, CancellationToken ct, MeshRequestPriority priority = MeshRequestPriority.Interactive)
    {
        try { return await op(contact).ConfigureAwait(false); }
        catch (MeshCoreException ex) when (ex.Kind == MeshCoreErrorKind.Timeout && priority == MeshRequestPriority.Interactive && MayRepair(contact))
        {
            if (await StoredDirectPathAsync(contact, ct).ConfigureAwait(false) is not { } saved) throw;
            app.Log.Info("Remote", $"No reply over the direct path to {contact.DisplayName}; retrying via flood");
            var asked = false;
            try
            {
                ContactRecord flood;
                try
                {
                    await app.RequireSession().ResetPathAsync(contact.PublicKey, CancellationToken.None).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    flood = await app.Contacts.RefreshFromRadioAsync(contact).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    app.Log.Warn("Remote", "Path reset failed: " + e.Message);
                    throw ex; // the first timeout is what the user needs to know
                }
                asked = true;
                return await op(flood).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                await RestorePathAsync(contact, saved).ConfigureAwait(false);
                if (asked && e is MeshCoreException { Kind: MeshCoreErrorKind.Timeout })
                    _failedRepairs[contact.PublicKeyHex] = DateTime.UtcNow + RemoteTimeouts.FailedRepairWindow;
                throw;
            }
        }
    }

    private bool MayRepair(ContactRecord contact) =>
        !contact.IsFloodRouted && app.Settings.Current.RemoteFloodFallback
        && !(_failedRepairs.TryGetValue(contact.PublicKeyHex, out var until) && until > DateTime.UtcNow);

    /// <summary>The contact as the radio has it now, when it's routed over a path (null: it isn't, or can't be read).</summary>
    private async Task<MeshContact?> StoredDirectPathAsync(ContactRecord contact, CancellationToken ct)
    {
        try
        {
            var live = await app.RequireSession().GetContactAsync(contact.PublicKey, ct: ct).ConfigureAwait(false);
            return live is { OutPathLength: not PacketBuilder.FloodPathSentinel } ? live : null;
        }
        catch (Exception e) when (e is not OperationCanceledException) { return null; }
    }

    private async Task RestorePathAsync(ContactRecord contact, MeshContact saved)
    {
        try
        {
            var session = app.RequireSession();
            var now = await session.GetContactAsync(contact.PublicKey).ConfigureAwait(false);
            // A route learned meanwhile is better than the old one.
            if (now is { OutPathLength: PacketBuilder.FloodPathSentinel })
                await session.UpdateContactAsync(now with { OutPathLength = saved.OutPathLength, OutPath = saved.OutPath }).ConfigureAwait(false);
            _pathsToRestore.TryRemove(contact.PublicKeyHex, out _);
            await app.Contacts.RefreshFromRadioAsync(contact).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The link dropped in between: the path is put back after the next connection.
            _pathsToRestore[contact.PublicKeyHex] = saved;
            app.Log.Warn("Remote", $"The path to {contact.DisplayName} couldn't be put back yet: {e.Message}");
        }
    }

    /// <summary>Puts back paths that a dropped connection left cleared (run after the contacts are synced).</summary>
    internal async Task RestorePendingPathsAsync()
    {
        foreach (var (hex, saved) in _pathsToRestore.ToArray())
            if (app.RadioId is { } id && app.Db.GetContactByKey(id, Convert.FromHexString(hex)) is { } contact)
                await RestorePathAsync(contact, saved).ConfigureAwait(false);
    }

    public IReadOnlyList<NodeSnapshotRecord> History(ContactRecord contact, TimeSpan window) =>
        app.RadioId is { } id ? app.Db.GetSnapshots(id, contact.PublicKey, Time.Now() - (long)window.TotalMilliseconds) : [];

    /// <summary>The history to chart: <see cref="History"/> without captures holding impossible signal values.</summary>
    public IReadOnlyList<NodeSnapshotRecord> ChartHistory(ContactRecord contact, TimeSpan window) =>
        RadioHistoryFilter.Chartable(History(contact, window));

    // MARK: CLI

    /// <summary>Sends a CLI command to an admin session and waits for the textual reply.</summary>
    /// <remarks>When the node doesn't answer over its stored path, the route is checked by flood, and a command that only
    /// reads something is sent once more. One that changes something isn't repeated: it may have arrived.</remarks>
    public async Task<string> SendCliAsync(ContactRecord contact, string command, TimeSpan? timeout = null, bool acceptAny = true, CancellationToken ct = default)
    {
        command = CliResponse.RewriteCommand(command);
        try { return await SendCliOnceAsync(contact, command, timeout, acceptAny, ct).ConfigureAwait(false); }
        catch (CliTimedOut) when (MayRepair(contact))
        {
            try
            {
                if (contact.ContactType == ContactType.Sensor)
                    await WithFloodProbe(contact, () => app.RequireSession().RequestTelemetryAsync(contact.PublicKey, ct), ct).ConfigureAwait(false);
                else
                    await WithFloodProbe(contact, () => app.RequireSession().RequestStatusAsync(contact.PublicKey, contact.ContactType, ct), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw new RemoteNodeTimeoutException(L.T("No reply from the node (timed out).")); }
            if (!RemoteCliNoReply.IsReadOnly(command)) throw new RemoteNodeTimeoutException(L.T("No reply from the node (timed out)."));
            await Task.Delay(RemoteTimeouts.PathSettle, ct).ConfigureAwait(false);
            try { return await SendCliOnceAsync(contact, command, timeout, acceptAny, ct).ConfigureAwait(false); }
            catch (CliTimedOut) { throw new RemoteNodeTimeoutException(L.T("No reply from the node (timed out).")); }
        }
        catch (CliTimedOut) { throw new RemoteNodeTimeoutException(L.T("No reply from the node (timed out).")); }
    }

    private sealed class CliTimedOut : Exception;

    /// <summary>Makes <paramref name="op"/> by flood only: the direct path has just failed.</summary>
    private Task<T> WithFloodProbe<T>(ContactRecord contact, Func<Task<T>> op, CancellationToken ct)
    {
        var first = true;
        return WithFloodRecovery(contact, _ =>
        {
            if (!first) return op();
            first = false;
            return Task.FromException<T>(MeshCoreException.Timeout());
        }, ct);
    }

    private async Task<string> SendCliOnceAsync(ContactRecord contact, string command, TimeSpan? timeout, bool acceptAny, CancellationToken ct)
    {
        var session = app.RequireSession();
        var prefix = Prefix(contact.PublicKey);
        var slot = _cliSlots.GetOrAdd(prefix, _ => new SemaphoreSlim(1, 1));
        await slot.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wirePrefix = $"{(byte)Interlocked.Increment(ref _cliCounter):X2}|";
            var pending = new PendingCli(Guid.NewGuid().ToString(), command, wirePrefix, acceptAny, new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
            _pendingCli[prefix] = pending;
            try
            {
                var sent = await session.SendCommandAsync(contact.PublicKey, wirePrefix + command, ct: ct).ConfigureAwait(false);
                // The node doesn't answer a reboot or power off; this stands in for its reply (shown, never parsed for data).
                switch (RemoteCliNoReply.ForNode(command))
                {
                    case RemoteCliNoReplyKind.Reboot: return L.T("Reboot command sent.");
                    case RemoteCliNoReplyKind.PowerOff: return L.T("Power off command sent.");
                }
                var deadline = DateTime.UtcNow + RemoteTimeouts.Cli(sent, timeout ?? RemoteTimeouts.CliDefault);
                var poll = TimeSpan.FromMilliseconds(500);
                while (!pending.Tcs.Task.IsCompleted && DateTime.UtcNow < deadline)
                {
                    // Replies arrive as queued messages; nudge the radio in case no "messages waiting" push came.
                    var more = false;
                    try { more = await session.GetMessageAsync(poll, ct).ConfigureAwait(false) is not MessageResult.NoMoreMessages; }
                    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { /* a single poll can miss the reply */ }
                    if (more) continue; // the reply may be right behind the other messages
                    await Task.WhenAny(pending.Tcs.Task, Task.Delay(poll, ct)).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }
                if (!pending.Tcs.Task.IsCompleted) throw new CliTimedOut();
                var reply = await pending.Tcs.Task.ConfigureAwait(false);
                HandlePasswordChange(contact, command, reply);
                return reply;
            }
            finally { _pendingCli.TryRemove(new KeyValuePair<string, PendingCli>(prefix, pending)); }
        }
        finally { slot.Release(); }
    }

    private void HandlePasswordChange(ContactRecord contact, string command, string reply)
    {
        var lower = command.Trim().ToLowerInvariant();
        if (!lower.StartsWith("password ") || lower.Contains("guest.password")) return;
        if (CliResponse.Parse(reply) is CliResponse.Ok || reply.Trim().StartsWith("password now:", StringComparison.OrdinalIgnoreCase))
            app.Secrets.DeletePassword(contact.PublicKey);
    }

    internal void HandleCliResponse(ContactMessage m)
    {
        var prefix = Prefix(m.SenderPublicKeyPrefix);
        var text = m.Text;
        string? echo = null;
        if (CliResponse.SplitEchoedPrefix(text) is { } split) { echo = split.Prefix; text = split.Body; }
        if (!_pendingCli.TryGetValue(prefix, out var pending))
        {
            // The text isn't logged: a radio's reply can hold a WiFi password or a PIN.
            app.Log.Debug("Remote", $"Unmatched CLI reply from {prefix} ({text.Length} chars)");
            CliOutput?.Invoke(prefix, text);
            return;
        }
        if (echo is not null && echo != pending.WirePrefix)
        {
            app.Log.Debug("Remote", $"Stale CLI reply ({echo}) ignored");
            return;
        }
        pending.Tcs.TrySetResult(text);
        CliOutput?.Invoke(prefix, text);
    }

    /// <summary>Every CLI reply (matched or not), keyed by 6-byte hex prefix.</summary>
    public event Action<string, string>? CliOutput;

    /// <summary>Reads the common repeater/room settings via CLI "get" commands.</summary>
    public async Task<Dictionary<string, CliResponse>> ReadNodeSettingsAsync(ContactRecord contact, IEnumerable<string> queries, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var results = new Dictionary<string, CliResponse>();
        foreach (var q in queries)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(q);
            try
            {
                var reply = await SendCliAsync(contact, q, TimeSpan.FromSeconds(10), ct: ct).ConfigureAwait(false);
                results[q] = CliResponse.Parse(reply, q);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                results[q] = new CliResponse.Error(ex.Message);
            }
        }
        return results;
    }

    public static readonly string[] RepeaterSettingQueries =
        ["ver", "get name", "get radio", "get tx", "get repeat", "get advert.interval", "get flood.advert.interval", "get flood.max", "get lat", "get lon", "get owner.info", "clock"];

    public static readonly string[] RoomSettingQueries =
        ["ver", "get name", "get radio", "get tx", "get advert.interval", "get flood.advert.interval", "get lat", "get lon", "get owner.info", "get guest.password", "get allow.read.only", "clock"];
}
