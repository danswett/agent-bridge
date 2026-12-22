using System.Text;

namespace AgentBridge.Inbox.Store;

// A schedule a headless session's runtime made (/every, /after), as the keeper's ledger holds it. Epoch and RuntimeId name it in the runtime
// incarnation that made it (CopilotAcpAdapter.RuntimeEpoch, the runtime's own schedule id, which restarts with each incarnation). A null
// IntervalMs is a self-paced schedule; LastFiredAt is null until it first fires.
public sealed record KeeperSchedule(Guid Id, string Session, Guid Epoch, long RuntimeId, string Prompt, long? IntervalMs, bool Recurring,
    DateTimeOffset CreatedAt, DateTimeOffset? LastFiredAt)
{
    public bool SelfPaced => IntervalMs is null;
}

// #8288 row 1 (N1b, inbox-contract §11.3): the runtime keeps schedules in memory only and a session/load does not bring them back, so the
// keeper records each one here, the prompt sealed like a body (purpose 2). Re-arming them after a load and cancelling them are N1c.
public sealed partial class InboxStore
{
    public const int MaxSchedulesPerSession = 32;

    // Records a schedule the runtime reported made. Idempotent on (session, epoch, runtime id); refuses past MaxSchedulesPerSession.
    public string? RecordSchedule(string session, Guid epoch, long runtimeId, string prompt, long? intervalMs, bool recurring, DateTimeOffset at)
    {
        if (!Fits(session, MaxNameBytes) || !Fits(prompt, MaxEnvelopeBytes)) { return "field-too-long"; }
        if (runtimeId <= 0 || intervalMs is <= 0) { return "bad-schedule"; }
        return Progress(() =>
        {
            using var t = Begin();
            if (Scalar<long>("SELECT count(*) FROM keeper_schedules WHERE session = $0 AND epoch = $1 AND runtime_id = $2", session, epoch, runtimeId) != 0)
            {
                return (string?)null;
            }
            if (Scalar<long>("SELECT count(*) FROM keeper_schedules WHERE session = $0", session) >= MaxSchedulesPerSession) { return "backpressure: schedules"; }
            // New custody, like a launch row: it leaves the completion headroom above the admission threshold to accepted work (§4), and the
            // row is charged physically, so a full store refuses it rather than crowding out admitted work.
            if (Measure().Wal + LaunchWal > limits.WalBackpressure) { retry.Change(0, Timeout.Infinite); return "backpressure: wal"; }
            if (Measure().Db + Paged(prompt.Length * 3L + 256) > limits.Db) { return "backpressure: db"; }
            var id = Guid.NewGuid();
            Exec("INSERT INTO keeper_schedules(id, session, epoch, runtime_id, prompt, interval_ms, recurring, created_at) VALUES($0, $1, $2, $3, $4, $5, $6, $7)",
                id, session, epoch, runtimeId, Crypt(id, Encoding.UTF8.GetBytes(prompt), true, 2), intervalMs, recurring ? 1 : 0, at.UtcTicks);
            Commit();
            return null;
        });
    }

    // Records that a schedule fired: a recurring one keeps its row with the fire's time, a one-off one is gone (it will not fire again).
    public string? ScheduleFired(string session, Guid epoch, long runtimeId, DateTimeOffset at) => Progress(() =>
    {
        using var t = Begin();
        if (Exec("UPDATE keeper_schedules SET last_fired_at = $3 WHERE session = $0 AND epoch = $1 AND runtime_id = $2", session, epoch, runtimeId, at.UtcTicks) != 1)
        {
            return "unknown-schedule";
        }
        Exec("DELETE FROM keeper_schedules WHERE session = $0 AND epoch = $1 AND runtime_id = $2 AND recurring = 0", session, epoch, runtimeId);
        Commit();
        return (string?)null;
    });

    // N1c (§11.3): a re-armed schedule now lives in the runtime incarnation that re-made it. Its created time stays; its due time is anchored
    // where the runtime re-made it (at, with the interval as re-made: rounded, or a one-off's time left), so a crash and reload never sees it
    // overdue against its old deadline (#8305). False when the row is gone.
    public bool Rearmed(Guid id, Guid epoch, long runtimeId, DateTimeOffset at, long? intervalMs) => Progress(() =>
    {
        using var t = Begin();
        if (Exec("UPDATE keeper_schedules SET epoch = $1, runtime_id = $2, last_fired_at = $3, interval_ms = $4 WHERE id = $0",
            id, epoch, runtimeId, at.UtcTicks, intervalMs) != 1) { return false; }
        Commit();
        return true;
    });

    // N1c: an overdue recurring schedule is stamped before its one catch-up prompt is sent, so a crash between the two costs a fire, never doubles one.
    public bool ScheduleStamped(Guid id, DateTimeOffset at) => Progress(() =>
    {
        using var t = Begin();
        if (Exec("UPDATE keeper_schedules SET last_fired_at = $1 WHERE id = $0", id, at.UtcTicks) != 1) { return false; }
        Commit();
        return true;
    });

    // N1c: an overdue one-off is deleted before its one catch-up prompt is sent, for the same reason.
    public bool DeleteSchedule(Guid id) => Progress(() =>
    {
        using var t = Begin();
        if (Exec("DELETE FROM keeper_schedules WHERE id = $0", id) != 1) { return false; }
        Commit();
        return true;
    });

    // N1d (§11.3): cancels a schedule. The runtime has no cancel, so the row goes and the session is marked for a reload (session/load drops
    // every runtime schedule) in the one transaction: a keeper killed before it reloads takes its runtime with it, and the next one loads the
    // session and re-arms only what is left. Each cancel marks afresh, so a reload clears only a mark it read before the ledger.
    public string? CancelSchedule(string session, Guid id) => Progress(() =>
    {
        using var t = Begin();
        if (Exec("DELETE FROM keeper_schedules WHERE session = $0 AND id = $1", session, id) != 1) { return "unknown-schedule"; }
        Exec("INSERT OR REPLACE INTO meta VALUES($0, randomblob(16))", ReloadName(session));
        Commit();
        return (string?)null;
    });

    // Under the gate like Watermark: Scalar shares the one connection with the checkpoint timer (#8312 Hoew4).
    public byte[]? ReloadMark(string session) { lock (gate) { return Scalar<byte[]>("SELECT value FROM meta WHERE name = $0", ReloadName(session)); } }

    public void Reloaded(string session, byte[] mark) => Progress(() =>
    {
        using var t = Begin();
        Exec("DELETE FROM meta WHERE name = $0 AND value = $1", ReloadName(session), mark);
        Commit();
        return true;
    });

    static string ReloadName(string session) => "schedules-reload:" + session;

    // A session's schedules, oldest first: the ids CancelSchedule takes.
    public IReadOnlyList<KeeperSchedule> Schedules(string session) => Rows(
        "SELECT id, epoch, runtime_id, prompt, interval_ms, recurring, created_at, last_fired_at FROM keeper_schedules WHERE session = $0 ORDER BY created_at, runtime_id",
        r =>
        {
            var id = r.GetGuid(0);
            return new KeeperSchedule(id, session, r.GetGuid(1), r.GetInt64(2), Encoding.UTF8.GetString(Crypt(id, (byte[])r[3], false, 2)),
                r.IsDBNull(4) ? null : r.GetInt64(4), r.GetInt64(5) == 1, new DateTimeOffset(r.GetInt64(6), TimeSpan.Zero),
                r.IsDBNull(7) ? null : new DateTimeOffset(r.GetInt64(7), TimeSpan.Zero));
        }, session);
}
