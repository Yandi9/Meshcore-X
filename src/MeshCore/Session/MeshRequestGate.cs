namespace MeshCore;

/// <summary>Who waits for a remote request: the user (goes first), or the app by itself (watchlist, reconnects).</summary>
public enum MeshRequestPriority { Interactive, Background }

/// <summary>What a remote request is; login and status replies carry no tag, only the node's key prefix.</summary>
public enum MeshExchangeKind { Login, Status, Telemetry, Binary }

/// <summary>A background request was stopped because the user asked for something meanwhile. It can be tried again.</summary>
public sealed class MeshRequestPreemptedException() : OperationCanceledException("The background request was interrupted by a request of the user.");

/// <summary>
/// Admits one remote request at a time: the radio remembers only one pending request, so a second one would drop the
/// first one's reply. The user's requests go before background ones, and stop a background one that is waiting for its
/// reply. After a login or status request that got no reply, the next one to the same node waits until a late reply can
/// no longer be mistaken for its own. (Port of MeshCore One's MeshRequestGate.)
/// </summary>
public sealed class MeshRequestGate
{
    private const int PrefixLength = 4;
    private readonly object _lock = new();
    private readonly LinkedList<Waiter> _interactive = new();
    private readonly LinkedList<Waiter> _background = new();
    private readonly Dictionary<string, DateTime> _holds = new();
    private Ticket? _holder;
    private Timer? _wake;
    private bool _stopped;

    public sealed class Ticket
    {
        private readonly CancellationTokenSource _preempted = new();
        internal string Contact { get; init; } = "";
        internal bool Preemptible { get; init; }
        /// <summary>Cancelled when the request has to make way for one of the user's.</summary>
        public CancellationToken Preempted => _preempted.Token;
        internal void Preempt() => _ = Task.Run(_preempted.Cancel);
    }

    private sealed record Waiter(Ticket Ticket, bool WaitsForHold, TaskCompletionSource<Ticket> Tcs);

    /// <summary>Requests waiting for their turn.</summary>
    public int WaiterCount { get { lock (_lock) return _interactive.Count + _background.Count; } }

    /// <param name="ignoreHold">A late reply to the earlier request would be just as good (the same login again).</param>
    public async Task<Ticket> AcquireAsync(byte[] publicKey, MeshExchangeKind kind, MeshRequestPriority priority, CancellationToken ct, bool ignoreHold = false)
    {
        ct.ThrowIfCancellationRequested();
        var waiter = new Waiter(new Ticket
        {
            Contact = Convert.ToHexString(publicKey, 0, PrefixLength),
            Preemptible = priority == MeshRequestPriority.Background && kind != MeshExchangeKind.Login,
        }, kind is MeshExchangeKind.Login or MeshExchangeKind.Status && !ignoreHold, new TaskCompletionSource<Ticket>(TaskCreationOptions.RunContinuationsAsynchronously));
        var queue = priority == MeshRequestPriority.Interactive ? _interactive : _background;
        LinkedListNode<Waiter> node;
        lock (_lock)
        {
            if (_stopped) throw new OperationCanceledException("The radio session was stopped.");
            if (priority == MeshRequestPriority.Interactive && _holder is { Preemptible: true } h) h.Preempt();
            node = queue.AddLast(waiter);
            AdmitNext();
        }
        await using var _ = ct.Register(() =>
        {
            lock (_lock)
            {
                if (node.List is null) return; // admitted already
                queue.Remove(node);
                AdmitNext();
            }
            waiter.Tcs.TrySetCanceled(ct);
        }).ConfigureAwait(false);
        return await waiter.Tcs.Task.ConfigureAwait(false);
    }

    /// <param name="hold">How long a late reply from this node could still arrive (null: the reply came).</param>
    public void Release(Ticket ticket, TimeSpan? hold)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_holder, ticket)) return;
            _holder = null;
            if (hold is { } h && h > TimeSpan.Zero)
            {
                var until = DateTime.UtcNow + h;
                if (!_holds.TryGetValue(ticket.Contact, out var old) || old < until) _holds[ticket.Contact] = until;
            }
            AdmitNext();
        }
    }

    /// <summary>The session ended: everybody waiting is told so.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _stopped = true;
            _wake?.Dispose();
            foreach (var w in _interactive.Concat(_background)) w.Tcs.TrySetCanceled();
            _interactive.Clear();
            _background.Clear();
        }
    }

    private TimeSpan HoldFor(Waiter w)
    {
        if (!w.WaitsForHold || !_holds.TryGetValue(w.Ticket.Contact, out var until)) return TimeSpan.Zero;
        var left = until - DateTime.UtcNow;
        if (left > TimeSpan.Zero) return left;
        _holds.Remove(w.Ticket.Contact);
        return TimeSpan.Zero;
    }

    private void AdmitNext()
    {
        if (_stopped || _holder is not null) return;
        // Background work waits while the user has anything queued.
        var queue = _interactive.Count > 0 ? _interactive : _background;
        var wait = TimeSpan.MaxValue;
        for (var n = queue.First; n is not null; n = n.Next)
        {
            var hold = HoldFor(n.Value);
            if (hold > TimeSpan.Zero) { if (hold < wait) wait = hold; continue; }
            queue.Remove(n);
            _holder = n.Value.Ticket;
            if (!n.Value.Tcs.TrySetResult(_holder)) { _holder = null; AdmitNext(); }
            return;
        }
        if (wait == TimeSpan.MaxValue) return;
        _wake?.Dispose();
        _wake = new Timer(_ => { lock (_lock) AdmitNext(); }, null, wait + TimeSpan.FromMilliseconds(5), Timeout.InfiniteTimeSpan);
    }
}
