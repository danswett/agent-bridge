namespace AgentBridge.Inbox.Store;

// §4 result GC: final evidence goes only when its matching final revision is durably acked (AckOutcome) AND Retention has passed since
// settlement (the final revision's history time). One bounded transaction per call under the host gate, inside the maintenance WAL
// reservation; no headroom means nothing is collected this round. The stream's watermark and ahead rows stay, so a late duplicate of a
// collected sequence is still closed, and Envelope.Validate refuses its age (21 h) long before 24 h after settlement.
public sealed partial class InboxStore
{
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    internal const int CollectBatch = 32;

    public int Collect()
    {
        using (new HostGate(host))
        lock (gate)
        {
            if (Measure().Wal + MaintenanceWal > limits.WalBackpressure && (!Checkpoint() || Measure().Wal + MaintenanceWal > limits.WalBackpressure)) { return 0; }
            using var t = Begin();
            var ids = Rows("SELECT r.op FROM receipts r JOIN receipt_history h ON h.op = r.op AND h.revision = r.revision" +
                " WHERE r.acked = 1 AND h.at <= $0 ORDER BY h.at LIMIT $1", r => r.GetGuid(0), (clock() - Retention).UtcTicks, CollectBatch);
            foreach (var id in ids)
            {
                Exec("DELETE FROM operations WHERE id = $0; DELETE FROM bodies WHERE op = $0; DELETE FROM receipts WHERE op = $0;" +
                    " DELETE FROM receipt_history WHERE op = $0; DELETE FROM outbox WHERE op = $0; DELETE FROM keeper_submissions WHERE op = $0", id);
            }
            Commit();
            return ids.Count;
        }
    }
}
