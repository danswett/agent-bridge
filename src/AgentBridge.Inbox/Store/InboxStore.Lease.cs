using AgentBridge.Inbox.Update;

namespace AgentBridge.Inbox.Store;

// f-u5 (§6): the transport-owner lease (TransportOwner, f-u4) in the account store, one row, so the lease by which one supervisor hands
// the relay connection to its successor survives a restart of either. Compare-and-set against the lease read, written as control progress
// like the update-generation row (never blocked by ordinary admission backpressure); owner and successor bounded by MaxNameBytes, the row
// charged in BootstrapDb. Implemented explicitly, since IUpdateGenerations names the same members.
public sealed partial class InboxStore : ITransportLeases
{
    TransportLease? ITransportLeases.Current => Lease();

    TransportLease? Lease() => Rows("SELECT owner, epoch, state, successor FROM transport_lease WHERE id = 1",
        r => new TransportLease(r.GetString(0), r.GetInt64(1), (LeaseState)r.GetInt32(2), r.IsDBNull(3) ? null : r.GetString(3))).SingleOrDefault();

    // False if the lease changed since it was read, or if the new one is not a lease TransportOwner could make: names over their bound, an
    // epoch below 1, an unknown state, or a successor named exactly while offered.
    bool ITransportLeases.Commit(TransportLease? expected, TransportLease next)
    {
        if (string.IsNullOrWhiteSpace(next.Owner) || !Fits(next.Owner, MaxNameBytes) || !Fits(next.Successor, MaxNameBytes) || next.Epoch < 1 || !Enum.IsDefined(next.State)
            || (next.State == LeaseState.Offered) != next.Successor is not null) { return false; }
        return Progress(() =>
        {
            using var t = Begin();
            if (Lease() != expected) { return false; }
            Exec("INSERT INTO transport_lease VALUES(1, $0, $1, $2, $3) ON CONFLICT DO UPDATE SET owner = excluded.owner, epoch = excluded.epoch," +
                " state = excluded.state, successor = excluded.successor", next.Owner, next.Epoch, (int)next.State, next.Successor);
            Commit();
            return true;
        });
    }
}
