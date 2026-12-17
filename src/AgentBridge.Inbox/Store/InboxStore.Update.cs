using AgentBridge.Inbox.Update;

namespace AgentBridge.Inbox.Store;

// f-u2 (§7.2): the update-generation record in the account store, one row, so the record a host commits before quiescing survives it and
// the supervisor reads it while the host is stopped. Written as control progress (the WAL gate up to the hard cap, like a transition),
// never blocked by ordinary admission backpressure; its row is bounded by MaxNameBytes and charged in BootstrapDb.
public sealed partial class InboxStore : IUpdateGenerations
{
    public UpdateGeneration? Current => Rows("SELECT account, device, generation, start, deadline, phase FROM update_generation WHERE id = 1",
        r => new UpdateGeneration(r.GetString(0), r.GetString(1), r.GetInt64(2), new DateTimeOffset(r.GetInt64(3), TimeSpan.Zero),
            new DateTimeOffset(r.GetInt64(4), TimeSpan.Zero), (UpdatePhase)r.GetInt32(5))).SingleOrDefault();

    // Compare-and-set against the record read: false if it changed since, or if the new record's names exceed their bound.
    public bool Commit(UpdateGeneration? expected, UpdateGeneration next)
    {
        if (!Fits(next.Account, MaxNameBytes) || !Fits(next.DeviceId, MaxNameBytes)) { return false; }
        return Progress(() =>
        {
            using var t = Begin();
            if (Current != expected) { return false; }
            Exec("INSERT INTO update_generation VALUES(1, $0, $1, $2, $3, $4, $5) ON CONFLICT DO UPDATE SET account = excluded.account," +
                " device = excluded.device, generation = excluded.generation, start = excluded.start, deadline = excluded.deadline, phase = excluded.phase",
                next.Account, next.DeviceId, next.Generation, next.Start.UtcTicks, next.Deadline.UtcTicks, (int)next.Phase);
            Commit();
            return true;
        });
    }
}
