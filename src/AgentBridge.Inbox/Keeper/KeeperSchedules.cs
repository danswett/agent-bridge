using System.Globalization;
using System.Threading.Channels;
using AgentBridge.Inbox.Store;

namespace AgentBridge.Inbox.Keeper;

// A schedule the runtime reported (CopilotAcpAdapter.Scheduled): made (Fired false, with its prompt and interval; a null interval is
// self-paced) or fired, in the runtime incarnation Epoch, by the runtime's own schedule id.
public sealed record ScheduleNotice(string Session, Guid Epoch, long RuntimeId, bool Fired, string? Prompt, long? IntervalMs, bool Recurring, DateTimeOffset At);

// #8288 row 1 (N1b): writes the runtime's schedules to the keeper's ledger (InboxStore.Schedules.cs). Notices are queued (Post never blocks
// the ACP reader that raises them) and written in order by RunAsync, on a store it opens on first use. A refused or failed write is said in
// the keeper's log, never silent; it does not stop the next one.
// N1c (§11.3): after a session/load, RearmAsync makes the ledger's schedules again in the new runtime, on the same loop and store. Each re-made
// one is expected, once armed, by its prompt and shape (its interval, self-paced, or one-off), so the runtime's created notice for it moves
// its row to the new incarnation instead of adding a second row, and one the user makes meanwhile with another shape is a row of its own.
public sealed class KeeperSchedules
{
    sealed record Rearm(string Session, Guid Epoch, DateTimeOffset Now, Func<Func<string>, string?> Arm, TaskCompletionSource Done);
    sealed record Pending(string Session, TaskCompletionSource<bool> Done);
    readonly Channel<object> pending = Channel.CreateUnbounded<object>(new() { SingleReader = true });
    readonly Dictionary<(string Session, string Prompt, long Shape), Queue<Guid>> expected = []; // the loop's own
    readonly HashSet<(Guid Row, Guid Epoch)> planned = []; // #8305: rows already armed for an incarnation, so a reconnect skips them
    readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CancellationTokenSource abort = new();
    int started;
    int reloading;
    int requested;

    // After CompleteAsync a notice is dropped: the runtime that raised it has already stopped.
    public void Post(ScheduleNotice notice) => pending.Writer.TryWrite(notice);

    // #9337 (r5013162786): when a one-off's time left is measured, at dispatch.
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    // Re-arms the session's schedules from another incarnation: arm queues one keeper prompt ahead of any held mail (null, or why it could
    // not), its text made when it is sent. Completes once every prompt is queued (not written), or when the loop ends.
    public Task RearmAsync(string session, Guid epoch, DateTimeOffset now, Func<Func<string>, string?> arm)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.Writer.TryWrite(new Rearm(session, epoch, now, arm, done))) { done.TrySetResult(); }
        return done.Task;
    }

    // N1d (§11.3): a cancel (InboxStore.CancelSchedule) leaves the session marked for a reload. This reloads it once no turn runs (reload is
    // null while one does, so a cancel waits for the turn) and re-arms the ledger's rest in the reloaded runtime, which clears the mark. One
    // at a time; false when nothing was pending. #8312 HdaKL: a wake that finds one running leaves a request, which the running one checks
    // after each reload (and again once it lets go), so a cancel marked while it re-arms is still reloaded.
    public async Task<bool> ReloadIfPendingAsync(string session, Func<Func<Guid, Task>, CancellationToken, Task<Guid?>> reload, Func<Func<string>, string?> arm,
        Func<DateTimeOffset> now, TimeSpan poll, CancellationToken ct)
    {
        Volatile.Write(ref requested, 1);
        var reloaded = false;
        while (Volatile.Read(ref requested) == 1 && Interlocked.Exchange(ref reloading, 1) == 0)
        {
            try
            {
                while (Interlocked.Exchange(ref requested, 0) == 1)
                {
                    var marked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!pending.Writer.TryWrite(new Pending(session, marked)) || !await marked.Task.WaitAsync(ct)) { continue; }
                    Guid? epoch;
                    while ((epoch = await reload(_ => Task.CompletedTask, ct)) is null) { await Task.Delay(poll, ct); }
                    await RearmAsync(session, epoch.Value, now(), arm).WaitAsync(ct);
                    reloaded = true;
                }
            }
            finally { Volatile.Write(ref reloading, 0); }
        }
        return reloaded;
    }

    // #8303 GUsFm/HH_9i: an orderly stop. No more notices are taken, and every one already posted is written before this returns. Only a
    // write still blocked after `within` is abandoned (said in the log by the caller), so an exceptional shutdown is never held for good.
    public async Task<bool> CompleteAsync(TimeSpan within)
    {
        pending.Writer.TryComplete();
        if (Volatile.Read(ref started) == 0) { return true; }
        try { await drained.Task.WaitAsync(within); return true; }
        catch (TimeoutException)
        {
            abort.Cancel();
            return false;
        }
    }

    public static string? Apply(InboxStore store, ScheduleNotice n) => n.Fired ? store.ScheduleFired(n.Session, n.Epoch, n.RuntimeId, n.At)
        : store.RecordSchedule(n.Session, n.Epoch, n.RuntimeId, n.Prompt ?? "", n.IntervalMs, n.Recurring, n.At);

    string? Correlated(InboxStore store, ScheduleNotice n)
    {
        var key = (n.Session, n.Prompt ?? "", Shape(n.IntervalMs, n.Recurring));
        // #9337: a repeated notice (already a row in this incarnation) takes no expectation; Apply says it is a duplicate. The expectation is
        // consumed only once the store has answered, so a failed write leaves it for the same incarnation's reconnect, and a row deleted
        // meanwhile (its ownership ended) is not made again.
        if (n.Fired || n.Prompt is null || !expected.TryGetValue(key, out var rows)
            || store.Schedules(n.Session).Any(s => s.Epoch == n.Epoch && s.RuntimeId == n.RuntimeId)) { return Apply(store, n); }
        var row = rows.Peek();
        store.Rearmed(row, n.Epoch, n.RuntimeId, n.At, n.IntervalMs);
        rows.Dequeue();
        planned.Remove((row, n.Epoch));
        if (rows.Count == 0) { expected.Remove(key); }
        return null;
    }

    // The steps, in order, for each schedule not made in this incarnation. An overdue one gets one catch-up prompt, after its row is stamped
    // (recurring) or deleted (one-off), so a crash between the two costs a fire and never doubles one. A recurring one is made again with its
    // interval from now; a one-off is made again for the time it has left. A crash before the runtime's created notice is recorded leaves the
    // row in its old incarnation, which the next load re-arms once more: the runtime that held the first one is gone with the keeper.
    // A reload mark read before the ledger is cleared once all is re-armed; a cancel after that read marks afresh, for another reload.
    void Plan(InboxStore store, Rearm r, Action<string> log)
    {
        var mark = store.ReloadMark(r.Session);
        foreach (var s in store.Schedules(r.Session))
        {
            if (s.Epoch == r.Epoch || planned.Contains((s.Id, r.Epoch))) { continue; }
            var due = s.IntervalMs is { } every ? Later(s.LastFiredAt ?? s.CreatedAt, every) : (DateTimeOffset?)null;
            var overdue = due <= r.Now;
            if (overdue && !(s.Recurring ? store.ScheduleStamped(s.Id, r.Now) : store.DeleteSchedule(s.Id))) { continue; }
            if (overdue && !Arm(r, () => s.Prompt, log)) { return; }
            if (overdue && !s.Recurring) { continue; }
            // A one-off's time left is measured when its prompt is sent, after any catch-up ahead of it; once past, it goes in a minute.
            var text = s.SelfPaced ? $"/every {s.Prompt}" : s.Recurring ? $"/every {Span(s.IntervalMs!.Value)} {s.Prompt}" : null;
            var left = due.GetValueOrDefault();
            if (!Arm(r, text is null ? () => $"/after {Span(Math.Max(0, (long)(left - Clock()).TotalMilliseconds))} {s.Prompt}" : () => text, log)) { return; }
            // Expected only once armed, so a refused one leaves nothing behind; its created notice still cannot come first, as notices are
            // handled on this same loop after Plan returns.
            var key = (r.Session, s.Prompt, Shape(s.SelfPaced ? null : Whole(s.IntervalMs!.Value), s.Recurring));
            if (!expected.TryGetValue(key, out var rows)) { expected[key] = rows = new(); }
            rows.Enqueue(s.Id);
            planned.Add((s.Id, r.Epoch));
        }
        if (mark is not null) { store.Reloaded(r.Session, mark); }
    }

    // A made schedule's shape: its interval when recurring (as re-armed, in whole minutes), 0 when self-paced, -1 for a one-off (whose
    // interval is the time it had left).
    static long Shape(long? intervalMs, bool recurring) => intervalMs is not { } every ? 0 : recurring ? every : -1;

    // Rounded up without overflowing near long.MaxValue (#8305).
    static long Minutes(long ms) => Math.Max(1, ms / 60_000 + (ms % 60_000 == 0 ? 0 : 1));

    // The interval as re-armed, in milliseconds, saturating at long.MaxValue rather than overflowing (#8305).
    static long Whole(long ms) => Minutes(ms) is var minutes && minutes > long.MaxValue / 60_000 ? long.MaxValue : minutes * 60_000;

    static DateTimeOffset Later(DateTimeOffset from, long ms) =>
        ms >= (DateTimeOffset.MaxValue - from).TotalMilliseconds ? DateTimeOffset.MaxValue : from.AddMilliseconds(ms);

    static bool Arm(Rearm r, Func<string> text, Action<string> log)
    {
        if (r.Arm(text) is not { } refused) { return true; }
        log($"keeper: schedules were not re-armed ({refused})");
        return false;
    }

    // The runtime's duration form: whole minutes, rounded up (at least one), or hours when they divide evenly.
    public static string Span(long ms)
    {
        var minutes = Minutes(ms);
        return minutes % 60 == 0 ? (minutes / 60).ToString(CultureInfo.InvariantCulture) + "h" : minutes.ToString(CultureInfo.InvariantCulture) + "m";
    }

    public async Task RunAsync(Func<InboxStore> open, Action<string> log, CancellationToken ct)
    {
        Interlocked.Exchange(ref started, 1);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, abort.Token);
        InboxStore? store = null;
        try
        {
            await foreach (var item in pending.Reader.ReadAllAsync(stop.Token))
            {
                if (item is Rearm r)
                {
                    try { Plan(store ??= open(), r, log); }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        log($"keeper: schedules were not re-armed ({e.GetType().Name})");
                        store?.Dispose();
                        store = null;
                    }
                    finally { r.Done.TrySetResult(); }
                    continue;
                }
                if (item is Pending p)
                {
                    try { p.Done.TrySetResult((store ??= open()).ReloadMark(p.Session) is not null); }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        log($"keeper: schedules were not reloaded ({e.GetType().Name})");
                        store?.Dispose();
                        store = null;
                    }
                    finally { p.Done.TrySetResult(false); }
                    continue;
                }
                var n = (ScheduleNotice)item;
                string? refused;
                try { refused = Correlated(store ??= open(), n); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // The next notice opens the store again rather than reusing one that failed.
                    refused = e.GetType().Name;
                    store?.Dispose();
                    store = null;
                }
                if (refused is not null) { log($"keeper: schedule #{n.RuntimeId} was not {(n.Fired ? "marked fired" : "recorded")} ({refused})"); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            store?.Dispose();
            pending.Writer.TryComplete();
            while (pending.Reader.TryRead(out var left)) { if (left is Rearm r) { r.Done.TrySetResult(); } else if (left is Pending p) { p.Done.TrySetResult(false); } }
            drained.TrySetResult();
        }
    }
}
