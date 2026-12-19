using System.Threading.Channels;
using AgentBridge.Inbox.Store;

namespace AgentBridge.Inbox.Keeper;

// A schedule the runtime reported (CopilotAcpAdapter.Scheduled): made (Fired false, with its prompt and interval; a null interval is
// self-paced) or fired, in the runtime incarnation Epoch, by the runtime's own schedule id.
public sealed record ScheduleNotice(string Session, Guid Epoch, long RuntimeId, bool Fired, string? Prompt, long? IntervalMs, bool Recurring, DateTimeOffset At);

// #8288 row 1 (N1b): writes the runtime's schedules to the keeper's ledger (InboxStore.Schedules.cs). Notices are queued (Post never blocks
// the ACP reader that raises them) and written in order by RunAsync, on a store it opens on first use. A refused or failed write is said in
// the keeper's log, never silent; it does not stop the next one.
public sealed class KeeperSchedules
{
    readonly Channel<ScheduleNotice> pending = Channel.CreateUnbounded<ScheduleNotice>(new() { SingleReader = true });

    public void Post(ScheduleNotice notice) => pending.Writer.TryWrite(notice);

    public static string? Apply(InboxStore store, ScheduleNotice n) => n.Fired ? store.ScheduleFired(n.Session, n.Epoch, n.RuntimeId, n.At)
        : store.RecordSchedule(n.Session, n.Epoch, n.RuntimeId, n.Prompt ?? "", n.IntervalMs, n.Recurring, n.At);

    public async Task RunAsync(Func<InboxStore> open, Action<string> log, CancellationToken ct)
    {
        InboxStore? store = null;
        try
        {
            await foreach (var n in pending.Reader.ReadAllAsync(ct))
            {
                string? refused;
                try { refused = Apply(store ??= open(), n); }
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { store?.Dispose(); }
    }
}
