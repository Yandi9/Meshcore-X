using System.Text;

namespace MeshCore;

public sealed partial class MeshCoreSession
{
    public Task<StatusResponse> RequestStatusAsync(byte[] publicKey, ContactType type = ContactType.Repeater, CancellationToken ct = default, MeshRequestPriority priority = MeshRequestPriority.Interactive)
    {
        RequireFullKey(publicKey, "requestStatus");
        var layout = type == ContactType.Room ? StatusLayout.RoomServer : StatusLayout.Repeater;
        var prefix = publicKey.Prefix(6);
        return PerformMeshExchangeAsync(publicKey,
            PacketBuilder.SendStatusRequest(publicKey), "Status", MeshExchangeKind.Status, priority,
            e =>
            {
                if (e is not MeshEvent.StatusResponseEvent s || !s.Response.PublicKeyPrefix.SequenceEquals(prefix)) return null;
                return layout == StatusLayout.RoomServer && s.Response.Layout == StatusLayout.Repeater
                    ? Parsers.RoomServerStatusFromRepeaterLayout(s.Response)
                    : s.Response;
            },
            (payload, _) => Parsers.ParseStatusFromBinary(payload, prefix, layout), ct);
    }

    public Task<TelemetryResponse> RequestTelemetryAsync(byte[] publicKey, CancellationToken ct = default, MeshRequestPriority priority = MeshRequestPriority.Interactive)
    {
        RequireFullKey(publicKey, "requestTelemetry");
        var prefix = publicKey.Prefix(6);
        return PerformMeshExchangeAsync(publicKey,
            PacketBuilder.GetSelfTelemetry(publicKey), "Telemetry", MeshExchangeKind.Telemetry, priority,
            e => e is MeshEvent.TelemetryResponseEvent t && t.Response.PublicKeyPrefix.SequenceEquals(prefix) ? t.Response : null,
            (payload, _) => new TelemetryResponse(prefix, null, payload), ct);
    }

    public Task<OwnerInfoResponse> RequestOwnerInfoAsync(byte[] publicKey, CancellationToken ct = default, MeshRequestPriority priority = MeshRequestPriority.Interactive)
    {
        RequireFullKey(publicKey, "requestOwnerInfo");
        return PerformMeshExchangeAsync<OwnerInfoResponse>(publicKey,
            PacketBuilder.BinaryRequest(publicKey, BinaryRequestType.OwnerInfo), "Owner info", MeshExchangeKind.Binary, priority, null,
            (payload, _) => Parsers.ParseOwnerInfo(payload), ct);
    }

    /// <summary>
    /// Min/max/average sensor history. The firmware takes the range as whole seconds <i>ago</i> (start exclusive, end
    /// inclusive; future dates clamp to 0) and replies [server clock u32][entries…].
    /// </summary>
    public Task<MmaResponse> RequestMmaAsync(byte[] publicKey, DateTimeOffset start, DateTimeOffset end, CancellationToken ct = default, MeshRequestPriority priority = MeshRequestPriority.Interactive)
    {
        RequireFullKey(publicKey, "requestMMA");
        var payload = BuildMmaRequestPayload(start, end, DateTimeOffset.UtcNow);
        var prefix = publicKey.Prefix(6);
        return PerformMeshExchangeAsync<MmaResponse>(publicKey,
            PacketBuilder.BinaryRequest(publicKey, BinaryRequestType.Mma, payload), "MMA", MeshExchangeKind.Binary, priority, null,
            (p, tag) => Parsers.ParseMmaReply(p) is { } entries ? new MmaResponse(prefix, tag, entries) : null, ct);
    }

    internal static byte[] BuildMmaRequestPayload(DateTimeOffset start, DateTimeOffset end, DateTimeOffset now)
    {
        static uint SecondsAgo(DateTimeOffset now, DateTimeOffset date)
        {
            var seconds = (now - date).TotalSeconds;
            if (!double.IsFinite(seconds) || seconds <= 0) return 0;
            return seconds >= uint.MaxValue ? uint.MaxValue : (uint)seconds;
        }
        return new ByteWriter().U32(SecondsAgo(now, start)).U32(SecondsAgo(now, end)).Raw([0, 0]).ToArray();
    }

    public Task<AclResponse> RequestAclAsync(byte[] publicKey, CancellationToken ct = default, MeshRequestPriority priority = MeshRequestPriority.Interactive)
    {
        RequireFullKey(publicKey, "requestACL");
        var prefix = publicKey.Prefix(6);
        return PerformMeshExchangeAsync<AclResponse>(publicKey,
            PacketBuilder.BinaryRequest(publicKey, BinaryRequestType.Acl, [0, 0]), "ACL", MeshExchangeKind.Binary, priority, null,
            (p, tag) => new AclResponse(prefix, tag, Parsers.ParseAcl(p)), ct);
    }

    public Task<NeighboursResponse> RequestNeighboursAsync(byte[] publicKey, byte count = 255, ushort offset = 0, byte orderBy = 0, byte pubkeyPrefixLength = 4, CancellationToken ct = default, MeshRequestPriority priority = MeshRequestPriority.Interactive)
    {
        RequireFullKey(publicKey, "requestNeighbours");
        var tag = (uint)Random.Shared.NextInt64(1, uint.MaxValue);
        var payload = new ByteWriter(0, count).U16(offset).U8(orderBy).U8(pubkeyPrefixLength).U32(tag).ToArray();
        var prefix = publicKey.Prefix(6);
        return PerformMeshExchangeAsync<NeighboursResponse>(publicKey,
            PacketBuilder.BinaryRequest(publicKey, BinaryRequestType.Neighbours, payload), "Neighbours", MeshExchangeKind.Binary, priority, null,
            (p, t) => Parsers.ParseNeighbours(p, prefix, t, pubkeyPrefixLength), ct);
    }

    /// <summary>Pages through a repeater's full neighbour table.</summary>
    public async Task<NeighboursResponse> FetchAllNeighboursAsync(byte[] publicKey, byte orderBy = 0, byte pubkeyPrefixLength = 4, CancellationToken ct = default)
    {
        var all = new List<Neighbour>();
        NeighboursResponse? first = null;
        var total = 0;
        for (var page = 0; page < NeighboursResponse.MaxPaginationPages; page++)
        {
            if (page > 0) await Task.Delay(1000, ct).ConfigureAwait(false);
            var r = await RequestNeighboursAsync(publicKey, 255, (ushort)Math.Min(all.Count, ushort.MaxValue), orderBy, pubkeyPrefixLength, ct).ConfigureAwait(false);
            first ??= r;
            total = r.TotalCount;
            if (r.Neighbours.Count == 0) break;
            all.AddRange(r.Neighbours);
            if (all.Count >= total) break;
        }
        return new NeighboursResponse(first?.PublicKeyPrefix ?? [], first?.Tag ?? [], total, all);
    }

    /// <summary>Asks a repeater which regions it allows (anonymous request).</summary>
    /// <summary>
    /// Asks a repeater which regions it allows (anonymous request). Region requests need a direct out path, so a
    /// flood-routed contact is temporarily set to zero-hop direct (raw type byte preserved) and flood routing is
    /// restored afterwards — also when the caller cancels during the temporary write (a stopped session skips the
    /// restore because it can no longer write).
    /// </summary>
    public async Task<IReadOnlyList<string>> RequestRegionsAsync(MeshContact contact, CancellationToken ct = default)
    {
        var isFlood = contact.OutPathLength == 0xFF;
        try
        {
            if (isFlood) await AddContactAsync(contact with { OutPathLength = 0, OutPath = [] }, ct).ConfigureAwait(false);
            return await PerformMeshExchangeAsync<IReadOnlyList<string>>(contact.PublicKey,
                PacketBuilder.SendAnonReq(contact.PublicKey, AnonRequestType.Regions, isFlood ? (byte)0 : contact.OutPathLength, isFlood ? [] : contact.OutPath),
                "Regions", MeshExchangeKind.Binary, MeshRequestPriority.Interactive, null, (p, _) => Parsers.ParseRegions(p), ct).ConfigureAwait(false);
        }
        finally
        {
            if (isFlood && _isRunning) { try { await ResetPathAsync(contact.PublicKey, CancellationToken.None).ConfigureAwait(false); } catch { /* best effort */ } }
        }
    }

    /// <summary>Orders remote requests (one at a time, the user's before background ones).</summary>
    public MeshRequestGate RequestGate { get; } = new();

    /// <summary>
    /// Sends a request that a remote node answers: by a <see cref="MeshEvent.BinaryResponse"/> tagged with the expected-ACK
    /// code of its <see cref="MeshEvent.MessageSent"/> reply, or by a routed event (<paramref name="matchRouted"/>). It is
    /// sent again on the radio's suggested cadence while there is time for a reply. The request holds the radio's command
    /// slot only while a frame is written, so messages can be sent while the node takes its time to answer.
    /// </summary>
    /// <param name="budget">How long to wait in all, from the radio's answer to the first send.</param>
    internal async Task<T> PerformMeshExchangeAsync<T>(byte[] publicKey, byte[] request, string operation, MeshExchangeKind kind, MeshRequestPriority priority,
        Func<MeshEvent, T?>? matchRouted, Func<byte[], byte[], T?>? parse, CancellationToken ct, Func<MessageSentInfo, TimeSpan>? budget = null, bool ignoreHold = false) where T : class
    {
        var ticket = await RequestGate.AcquireAsync(publicKey, kind, priority, ct, ignoreHold).ConfigureAwait(false);
        TimeSpan? hold = null;
        try
        {
            using var sub = Dispatcher.Subscribe();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, ticket.Preempted);
            var tags = new List<byte[]>();
            MessageSentInfo sent;
            try { sent = await SendRemoteFrameAsync(request, stop.Token).ConfigureAwait(false); }
            catch (MeshCoreException ex) when (ex.Kind == MeshCoreErrorKind.Timeout) { hold = TimeSpan.FromSeconds(1); throw; }
            tags.Add(sent.ExpectedAck);
            var sends = 1;
            var deadline = DateTime.UtcNow + (budget?.Invoke(sent) ?? Configuration.BinaryRequestOverallTimeout);
            var floor = Configuration.BinaryRequestRetransmitInterval;
            TimeSpan Spacing() => MeshResendPolicy.Spacing(kind, sent, floor ?? TimeSpan.FromSeconds(1));
            var maxSends = floor is null ? 1 : MeshResendPolicy.MaxSends(kind, priority, sent);
            var next = DateTime.UtcNow + Spacing();
            // Until its reply arrives, a login or status request leaves a reply on its way that names only the node.
            hold = Spacing();
            while (true)
            {
                // Nothing is gained from another send that leaves no time for its reply.
                var canResend = sends < maxSends && deadline - next >= Spacing() * 0.5;
                var until = canResend ? next : deadline;
                if (!canResend && sends >= maxSends && MeshResendPolicy.EndsAfterLastSend(kind, priority, sent) && next < until) until = next;
                var wait = until - DateTime.UtcNow;
                if (wait <= TimeSpan.Zero)
                {
                    if (!canResend) throw StoppedOr(MeshCoreException.Timeout());
                    try
                    {
                        sent = await SendRemoteFrameAsync(request, stop.Token).ConfigureAwait(false);
                        tags.Add(sent.ExpectedAck);
                    }
                    catch (MeshCoreException ex) when (ex.Kind is MeshCoreErrorKind.DeviceError or MeshCoreErrorKind.Timeout) { /* keep waiting for the earlier one */ }
                    sends++;
                    next = DateTime.UtcNow + Spacing();
                    continue;
                }
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                waiting.CancelAfter(wait);
                bool has;
                try { has = await sub.Reader.WaitToReadAsync(waiting.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { continue; }
                if (!has) throw StoppedOr(new MeshCoreException(MeshCoreErrorKind.ConnectionLost));
                while (sub.Reader.TryRead(out var e))
                {
                    T? result = null;
                    if (e is MeshEvent.BinaryResponse br && parse is not null && tags.Any(t => br.Tag.SequenceEquals(t)))
                        result = parse(br.Data, br.Tag) ?? throw new MeshCoreException(MeshCoreErrorKind.ParseError, $"{operation} binary response unparseable ({br.Data.Length} bytes)");
                    else if (e is MeshEvent.ConnectionStateChanged { State.Kind: ConnectionStateKind.Disconnected })
                        throw new MeshCoreException(MeshCoreErrorKind.ConnectionLost);
                    else result = matchRouted?.Invoke(e);
                    if (result is null) continue;
                    if (sends == 1) hold = null; // sent twice: the other reply may still come
                    return result;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && ticket.Preempted.IsCancellationRequested)
        {
            throw new MeshRequestPreemptedException();
        }
        finally { RequestGate.Release(ticket, _isRunning ? hold : null); }
    }

    /// <summary>Writes one remote request and waits for the radio to take it (it holds the command slot only for this).</summary>
    private Task<MessageSentInfo> SendRemoteFrameAsync(byte[] request, CancellationToken ct) =>
        WithDrainingSerialization(() => SendAndMatchHoldingSerialization(request, e => e switch
        {
            MeshEvent.MessageSent s => Match<MessageSentInfo>.Ok(s.Info),
            MeshEvent.Error err => Match<MessageSentInfo>.Fail(MeshCoreException.Device(err.Code)),
            _ => Match<MessageSentInfo>.Skip,
        }, null, ct, beforeSend: ct.ThrowIfCancellationRequested, drainOnCancel: true), ct);

    /// <summary>
    /// Signs in to a repeater, room or sensor and waits for its answer: the login info, or null when it refused the
    /// password. <paramref name="budget"/> is how long to wait for the answer in all.
    /// </summary>
    public async Task<LoginInfo?> LoginAsync(byte[] publicKey, string password, Func<MessageSentInfo, TimeSpan> budget,
        MeshRequestPriority priority = MeshRequestPriority.Interactive, CancellationToken ct = default)
    {
        RequireFullKey(publicKey, "login");
        var prefix = publicKey.Prefix(6);
        // The same login once more (by another route, say) can take the first one's late answer.
        var node = Convert.ToHexString(publicKey);
        var again = _lastLogins.TryGetValue(node, out var last) && last == password;
        _lastLogins[node] = password;
        var answer = await PerformMeshExchangeAsync<LoginAnswer>(publicKey, PacketBuilder.SendLogin(publicKey, password), "Login", MeshExchangeKind.Login, priority,
            e => e switch
            {
                MeshEvent.LoginSuccess l when l.Info.PublicKeyPrefix.SequenceEquals(prefix) => new LoginAnswer(l.Info),
                MeshEvent.LoginFailed f when f.PublicKeyPrefix is null || f.PublicKeyPrefix.SequenceEquals(prefix) => new LoginAnswer(null),
                _ => null,
            }, null, ct, budget, ignoreHold: again).ConfigureAwait(false);
        return answer.Info;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _lastLogins = new();

    private sealed record LoginAnswer(LoginInfo? Info);
}

/// <summary>When a remote request is sent again, and how often (port of MeshCore One's MeshResendPolicy).</summary>
internal static class MeshResendPolicy
{
    private static bool IsFlood(MessageSentInfo s) => s.Route == 1;

    public static int MaxSends(MeshExchangeKind kind, MeshRequestPriority priority, MessageSentInfo sent) =>
        kind == MeshExchangeKind.Login || IsFlood(sent) || priority == MeshRequestPriority.Background ? 2 : int.MaxValue;

    /// <summary>Time between sends. The radio's estimate covers the way there; the way back needs the same again.</summary>
    public static TimeSpan Spacing(MeshExchangeKind kind, MessageSentInfo sent, TimeSpan floor)
    {
        var estimate = TimeSpan.FromMilliseconds(sent.SuggestedTimeoutMs);
        if (kind != MeshExchangeKind.Login) return Max(floor, estimate * SessionConfiguration.BinaryRetransmitRttHeadroom);
        return Max(IsFlood(sent) ? Max(floor, TimeSpan.FromSeconds(15)) : floor, estimate * 1.25);
    }

    /// <summary>Flood and background requests don't wait out the whole time once their last send had time to be answered.</summary>
    public static bool EndsAfterLastSend(MeshExchangeKind kind, MeshRequestPriority priority, MessageSentInfo sent) =>
        kind != MeshExchangeKind.Login && sent.SuggestedTimeoutMs > 0 && (IsFlood(sent) || priority == MeshRequestPriority.Background);

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
