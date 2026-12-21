namespace AgentBridge.Inbox.Store;

// §4 result retention and GC (B, Chief S54): an operation's final evidence is deleted only once its final revision is durably acknowledged AND
// 24 h have passed since that revision settled (its receipt_history time). Dedup outlives the rows: the stream's watermark and ahead rows stay,
// so a duplicate after collection is refused sequence-closed and creates no operation, and an ack of it finds nothing (not retained).
public sealed partial class InboxStore
{
    internal static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    // Each GC transaction must fit the 2 MiB maintenance WAL reservation (§4), so both are bounded by the pages they can dirty, not by rows.
    // A collected operation's rows are not clustered: its revisions and outbox rows were written interleaved with every other operation's, so
    // each can sit on its own table page (12 history and 12 outbox pages, plus its operations, receipts, keeper and index entries and their
    // free-list bookkeeping). 8 operations dirty at most about 300 pages (1.2 MiB). A vacuum step of 64 pages moves at most 64 live pages from
    // the file's end, each with its parent, pointer-map and free-list pages. Both are pinned by an interleaved worst-case test.
    internal const int GcBatch = 8, VacuumPages = 64;

    static string Due => $"SELECT r.op FROM receipts r JOIN receipt_history h ON h.op = r.op AND h.revision = r.revision" +
        $" WHERE r.acked = 1 AND NOT {LiveRow()} AND h.at <= $0 ORDER BY h.at LIMIT $1";

    // Collects every due operation in GcBatch transactions, each under the host gate with the maintenance WAL reservation free (a busy
    // checkpoint stops the sweep; the next one resumes it), each followed by one vacuum step that returns free pages from the file's end.
    // Returns how many operations it deleted.
    public int Collect()
    {
        while (Reprice() == MigrationBatch) { }
        var total = 0;
        while (true)
        {
            var deleted = CollectBatch();
            if (deleted <= 0) { break; }
            total += deleted;
            Vacuum();
        }
        return total;
    }

    long Cutoff() => (clock() - Retention).UtcTicks;

    // #8568: rows settled before the real-size charge (Transition now applies it) still hold MetaPerOp; each sweep reprices them in
    // MigrationBatch transactions, the batch the maintenance WAL reservation is pinned for.
    int Reprice()
    {
        using (new HostGate(host))
        lock (gate)
        {
            if (disposed || !MaintenanceFree()) { return 0; }
            using var t = Begin();
            var repriced = Exec($"{RealMeta} WHERE id IN (SELECT o.id FROM operations o JOIN receipts r ON r.op = o.id WHERE r.state NOT IN ({Live})" +
                " AND o.meta_bytes >= $0 LIMIT $1)", MetaPerOp, MigrationBatch);
            Commit();
            return repriced;
        }
    }

    int CollectBatch() => DeleteBatch(() => Rows(Due, r => r.GetGuid(0), Cutoff(), GcBatch));

    // #8568 item 4: every session with rows here (operations or the ownership row) and how many operations it holds.
    public IReadOnlyList<(string Session, int Ops)> HeldSessions() => Rows("SELECT session, sum(n) FROM (SELECT session, count(*) n FROM operations" +
        " GROUP BY session UNION ALL SELECT session, 0 FROM sessions) GROUP BY session ORDER BY session", r => (r.GetString(0), r.GetInt32(1)));

    // #8568 item 4: a session's operations, which the person's preview names and clear-ended deletes (and nothing admitted after it).
    public IReadOnlyList<Guid> OpsOf(string session) => Rows("SELECT id FROM operations WHERE session = $0 ORDER BY id", r => r.GetGuid(0), session);

    // #8568 item 4 (the person's `inbox clear-ended`): deletes exactly the confirmed operations of each session, in GC's bounded batches, and
    // then its ownership row once it holds none. Each batch first asks ended, under the gate admission takes, so a session that comes back
    // keeps everything not yet deleted, and work admitted after the preview is never in the set. Dedup stays (streams, windows, ahead), as
    // after GC. Returns how many operations it deleted and whether every confirmed session is gone, its ownership row too (#9051 GdnbD: a
    // count cannot say so, as an ownership-only session confirms none); not complete when maintenance is busy or a session came back or
    // holds work admitted after the preview (run it again).
    public (int Deleted, bool Complete) ClearSessions(IReadOnlyCollection<(string Session, IReadOnlyList<Guid> Ops)> confirmed, Func<string, bool> ended)
    {
        var total = 0;
        var complete = true;
        foreach (var (session, ops) in confirmed)
        {
            var back = false;
            foreach (var chunk in ops.Chunk(GcBatch))
            {
                var deleted = DeleteBatch(() => (back = !ended(session)) ? [] : [.. chunk]);
                if (deleted < 0) { return (total, false); }
                if (back) { break; }
                total += deleted;
                Vacuum();
            }
            using (new HostGate(host))
            lock (gate)
            {
                if (disposed || !MaintenanceFree()) { return (total, false); }
                if (!back && ended(session) && Scalar<long>("SELECT count(*) FROM operations WHERE session = $0", session) == 0)
                { Exec("DELETE FROM sessions WHERE session = $0", session); AfterCommit(); }
                else { complete = false; }
            }
        }
        return (total, complete);
    }

    // One GC transaction over the operations select names; -1 when the store is disposed or maintenance is not free.
    int DeleteBatch(Func<List<Guid>> select)
    {
        using (new HostGate(host))
        lock (gate)
        {
            if (disposed || !MaintenanceFree()) { return -1; }
            using var t = Begin();
            var ids = select();
            if (ids.Count == 0) { return 0; }
            // One statement per table for the batch: outbox has no op index, so a per-operation delete would scan it once per operation.
            var set = string.Join(", ", ids.Select((_, i) => "$" + i));
            var args = ids.Cast<object?>().ToArray();
            foreach (var (table, column) in new[] { ("bodies", "op"), ("keeper_submissions", "op"), ("outbox", "op"), ("receipt_history", "op"), ("receipts", "op"), ("operations", "id") })
            { Exec($"DELETE FROM {table} WHERE {column} IN ({set})", args); }
            Commit();
            Fault?.Invoke("gc-batch");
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
            Fault?.Invoke("gc-vacuum");
            AfterCommit();
        }
    }

    // Maintenance writes start only with their WAL reservation free below the admission threshold, after one checkpoint if needed.
    bool MaintenanceFree() => Measure().Wal + MaintenanceWal <= limits.WalBackpressure
        || Checkpoint() && Measure().Wal + MaintenanceWal <= limits.WalBackpressure;
}
