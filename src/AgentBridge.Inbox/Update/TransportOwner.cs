namespace AgentBridge.Inbox.Update;

public enum LeaseState { Held, Offered }

// Who owns the logical host's one relay connection. Epoch fences every earlier owner; Successor is named only while Offered.
public sealed record TransportLease(string Owner, long Epoch, LeaseState State, string? Successor = null);

// Where the lease is kept: one record, replaced only by compare-and-set against the one read (durably: InboxStore.Lease.cs, f-u5).
public interface ITransportLeases
{
    TransportLease? Current { get; }
    bool Commit(TransportLease? expected, TransportLease next);
}

// f-u4 (§6: "transfer device identity/cursors under an exclusive transport-owner lease, never two relay connections"): the lease by which
// one supervisor hands the logical host's relay connection to its successor. INERT: nothing constructs it yet; the
// identity/cursor transfer itself and the supervisor process are later f-u cuts. Narrowest readings, open:
// - only the holder at the current epoch may connect; while the lease is offered nobody may, so the holder offers it only after closing
//   its connection, and the named successor connects only after accepting it at the next epoch, which fences the old owner for good;
// - a handoff is offered and accepted only with no update generation in flight (the host Running, §6); an accept after one opened cancels
//   the handoff, and one that cannot complete is withdrawn by the holder: either way the holder keeps the lease and may reconnect, so the
//   supervisor upgrade is deferred, never the host update (an update opening between the accept's check and its commit still leaves one
//   owner, the successor);
// - owner and successor ids are what the supervisors' authenticated local transport proved, never what a request body claims;
// - an offered lease has no deadline: if the holder dies after offering and the successor never accepts, nobody may connect until the
//   holder (the same id, at its epoch) withdraws; recovery of an abandoned offer is a later cut, as is what senders are told during the gap.
// The epoch the relay has acknowledged from the host's signed epoch notice (docs/design/inbox-supervisor-delegation.md §4).
public interface IRelayEpochAcks
{
    long Acknowledged { get; }
}

public sealed class TransportOwner(ITransportLeases leases, IUpdateGenerations generations, IRelayEpochAcks relay)
{
    // A first owner takes an unowned lease at epoch 1; a held or offered lease is never taken any other way than Accept.
    public TransportLease? Claim(string owner)
    {
        var first = new TransportLease(owner, 1, LeaseState.Held);
        return leases.Current is null && Named(owner) && leases.Commit(null, first) ? first : null;
    }

    // Only once the relay has acknowledged exactly this epoch: before that an earlier owner's delegation may still verify there, and
    // past it the host has revoked this one. Until then the transport stays down (fail closed).
    public bool MayConnect(string owner, long epoch) =>
        leases.Current is { State: LeaseState.Held } l && l.Owner == owner && l.Epoch == epoch && relay.Acknowledged == epoch;

    public bool Offer(string owner, long epoch, string successor) =>
        Named(successor) && successor != owner && NoUpdate()
        && leases.Current is { State: LeaseState.Held } l && l.Owner == owner && l.Epoch == epoch
        && leases.Commit(l, l with { State = LeaseState.Offered, Successor = successor });

    // The named successor takes the lease at the next epoch; from then on the old owner's epoch can never connect again.
    // If an update generation opened since the offer, the handoff is cancelled instead: the holder keeps the lease and may reconnect to
    // serve status through the update, which never waits on the handoff.
    public TransportLease? Accept(string successor, long epoch)
    {
        if (leases.Current is not { State: LeaseState.Offered } l || l.Successor != successor || l.Epoch != epoch) { return null; }
        if (!NoUpdate()) { leases.Commit(l, l with { State = LeaseState.Held, Successor = null }); return null; }
        var taken = new TransportLease(successor, epoch + 1, LeaseState.Held);
        return leases.Commit(l, taken) ? taken : null;
    }

    // The holder takes back an offer the successor has not accepted; it keeps its epoch and may reconnect.
    public bool Withdraw(string owner, long epoch) =>
        leases.Current is { State: LeaseState.Offered } l && l.Owner == owner && l.Epoch == epoch && leases.Commit(l, l with { State = LeaseState.Held, Successor = null });

    // Only no record or an explicitly closed one is no update: an unknown phase counts as one in flight.
    bool NoUpdate() => generations.Current is null or { Phase: UpdatePhase.Closed };

    static bool Named(string? id) => !string.IsNullOrWhiteSpace(id);
}
