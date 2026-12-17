using AgentBridge.Roster;

namespace AgentBridge.Relay;

// Inert: the supervisor connections this relay holds, each under one delegation's lease epoch until its NotAfter.
// Nothing registers a socket yet. Admission verifies the delegation against the durable epoch (SupervisorEpochStore);
// raising the epoch closes every connection held under a lower one, and Current fences each later frame and closes a
// connection whose delegation has expired. The fence is in memory, which covers the one production replica
// (docs/design/relay-scale-out.md); a restart drops every socket, and readmission reads the durable epoch again.
// Scale-out must move this fence with presence.
public sealed class SupervisorConnections(TimeProvider? time = null)
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly object gate = new();
    readonly Dictionary<(string Account, string Host), long> epochs = [];
    readonly Dictionary<(string Account, string Host), Task> closing = [];
    readonly HashSet<Held> open = [];

    public sealed class Held(string account, string host, long lease, long notAfter, Action close)
    {
        public string Account => account;
        public string Host => host;
        public long Lease => lease;
        public long NotAfter => notAfter;
        internal Action Close => close;
        internal bool Closed;
    }

    // Possession first, then the delegation against the higher of the durable epoch and any epoch this relay has
    // raised since that read, so a raise landing between the read and the registration still refuses it.
    public async Task<Held> AdmitAsync(SupervisorEpochStore store, string account, RosterVerifier roster,
        SupervisorDelegation delegation, ReadOnlyMemory<byte> challenge, byte[]? proof, DateTimeOffset now, Action close,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(close);
        SupervisorDelegationVerifier.VerifyPossession(delegation, challenge.Span, proof);
        var durable = await store.CurrentAsync(account, delegation.Host, ct);
        lock (gate)
        {
            var epoch = Math.Max(durable, epochs.GetValueOrDefault((account, delegation.Host)));
            SupervisorDelegationVerifier.Verify(delegation, account, roster, epoch, now);
            var held = new Held(account, delegation.Host, delegation.Lease, delegation.NotAfter, close);
            open.Add(held);
            return held;
        }
    }

    // Called with the epoch the durable store holds after a verified notice; never lowers the fence. Completes only
    // when every connection under a lower epoch has been closed, including closes a concurrent raise started, so an
    // acknowledgement sent after it never precedes a predecessor's close.
    public Task RaisedAsync(string account, string host, long epoch)
    {
        (TaskCompletionSource Mine, List<Held> Stale, Task All) retiring;
        lock (gate)
        {
            var key = (account, host);
            if (epoch > epochs.GetValueOrDefault(key)) { epochs[key] = epoch; }
            var fence = epochs[key];
            retiring = Retire(key, [.. open.Where(h => h.Account == account && h.Host == host && h.Lease < fence)]);
        }
        Close(retiring.Mine, retiring.Stale);
        return retiring.All;
    }

    // Every frame from a supervisor connection is refused once its lease is passed, its delegation has expired or the
    // connection is gone. An expired connection is closed here.
    public bool Current(Held held)
    {
        (TaskCompletionSource Mine, List<Held> Stale, Task All) retiring;
        lock (gate)
        {
            if (held.Closed || !open.Contains(held)) { return false; }
            if (held.Lease >= epochs.GetValueOrDefault((held.Account, held.Host)) &&
                held.NotAfter > clock.GetUtcNow().ToUnixTimeSeconds())
            { return true; }
            retiring = Retire((held.Account, held.Host), [held]);
        }
        try { Close(retiring.Mine, retiring.Stale); }
        catch (Exception e) when (e is not OutOfMemoryException) { } // the frame is refused either way; a raise awaiting it sees the fault
        return false;
    }

    public void Release(Held held)
    {
        lock (gate) { held.Closed = true; open.Remove(held); }
    }

    // Under gate: takes the connections out of the fence and joins their close to the host's close barrier, which every
    // close (a raise's or an expiry's) completes, so a raise never completes ahead of a predecessor's close.
    (TaskCompletionSource Mine, List<Held> Stale, Task All) Retire((string, string) key, List<Held> stale)
    {
        foreach (var held in stale) { held.Closed = true; open.Remove(held); }
        TaskCompletionSource mine = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var all = closing[key] = closing.TryGetValue(key, out var pending) && !pending.IsCompleted
            ? Task.WhenAll(pending, mine.Task) : mine.Task;
        return (mine, stale, all);
    }

    // A close that fails in an unexpected way faults the barrier, so no acknowledgement follows a close that may not
    // have happened; the barrier still completes, so later raises are never blocked by it.
    static void Close(TaskCompletionSource mine, List<Held> stale)
    {
        try
        {
            foreach (var held in stale)
            {
                try { held.Close(); }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { } // already gone
            }
        }
        catch (Exception e) { mine.SetException(e); throw; }
        mine.SetResult();
    }
}
