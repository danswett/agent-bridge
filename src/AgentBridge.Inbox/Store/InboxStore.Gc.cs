namespace AgentBridge.Inbox.Store;

// §4 result retention and GC (B, Chief S54): an operation's final evidence is deleted only once its final revision is durably acknowledged AND
// 24 h have passed since that revision settled (its receipt_history time). Dedup outlives the rows: the stream's watermark and ahead rows stay,
// so a duplicate after collection is refused sequence-closed and creates no operation, and an ack of it finds nothing (not retained).
public sealed partial class InboxStore
{
    internal static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    // One idle incremental vacuum step: 128 pages (512 KiB) freed from the file's end; moving the live pages it finds there, with their parent
    // and pointer-map pages, stays inside the maintenance WAL reservation (pinned by a test).
    internal const int VacuumPages = 128;

    static string Due => $"SELECT r.op FROM receipts r JOIN receipt_history h ON h.op = r.op AND h.revision = r.revision" +
        $" WHERE r.acked = 1 AND r.state NOT IN ({Live}) AND h.at <= $0 ORDER BY h.at LIMIT $1";

    // Collects every due operation in MigrationBatch transactions, each under the host gate with the maintenance WAL reservation free (a busy
    // checkpoint stops the sweep; the next one resumes it), then takes one vacuum step. Returns how many operations it deleted.
    public int Collect()
    {
        var total = 0;
        while (true)
        {
            lock (gate) { if (disposed || Rows(Due, r => r.GetGuid(0), Cutoff(), 1).Count == 0) { break; } }
            var deleted = CollectBatch();
            if (deleted <= 0) { break; }
            total += deleted;
        }
        if (total > 0) { Vacuum(); }
        return total;
    }

    long Cutoff() => (clock() - Retention).UtcTicks;

    int CollectBatch()
    {
        using (new HostGate(host))
        lock (gate)
        {
            if (disposed || !MaintenanceFree()) { return 0; }
            using var t = Begin();
            var ids = Rows(Due, r => r.GetGuid(0), Cutoff(), MigrationBatch);
            if (ids.Count == 0) { return 0; }
            // One statement per table for the batch: outbox has no op index, so a per-operation delete would scan it once per operation.
            var set = string.Join(", ", ids.Select((_, i) => "$" + i));
            var args = ids.Cast<object?>().ToArray();
            foreach (var (table, column) in new[] { ("bodies", "op"), ("keeper_submissions", "op"), ("outbox", "op"), ("receipt_history", "op"), ("receipts", "op"), ("operations", "id") })
            { Exec($"DELETE FROM {table} WHERE {column} IN ({set})", args); }
            Commit();
            return ids.Count;
        }
    }

    void Vacuum()
    {
        using (new HostGate(host))
        lock (gate)
        {
            if (disposed || Scalar<long>("PRAGMA freelist_count") == 0 || !MaintenanceFree()) { return; }
            Exec($"PRAGMA incremental_vacuum({VacuumPages})");
            AfterCommit();
        }
    }

    // Maintenance writes start only with their WAL reservation free below the admission threshold, after one checkpoint if needed.
    bool MaintenanceFree() => Measure().Wal + MaintenanceWal <= limits.WalBackpressure
        || Checkpoint() && Measure().Wal + MaintenanceWal <= limits.WalBackpressure;
}
