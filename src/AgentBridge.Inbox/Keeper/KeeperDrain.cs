using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Host;
using AgentBridge.Inbox.Store;

namespace AgentBridge.Inbox.Keeper;

// L5 pilot (Eng ruling, Dec 13: InboxHost runs in the keeper). The keeper's drain of its own session's inbox, over that session's runtime adapter
// behind the keeper journal (§7.4: submitting before the call, admitted or proven no-effect after, so a crash between submit and record never
// resends). INERT: KeeperMain constructs it once keeper.session is acked (NATIVE), and routes the host's wake events and its own timer to Drain.
// - One drainer per session: an exclusive lock file per account and session, held for the drain's life and released by the OS if the keeper
//   dies, so a second or replacement keeper for the same session cannot deliver while this one lives (Eng condition 1, with the runtimeEpoch fence
//   InboxHost already checks before every handoff).
// - Admission stays host-side and append-only (condition 4): the drain only dispatches what the store already holds for its session, in admission
//   order; it never accepts or routes new work. Another session's operations are never delivered (InboxHost's session scope); only the timer's
//   §4 GC, store maintenance under the host gate, deletes any session's acknowledged, retention-expired results.
// - Wakes are hints: a wake during a pass makes that pass run again, and the timer drains anyway, so a lost wake loses nothing.
public sealed class KeeperDrain : IDisposable
{
    readonly InboxHost host;
    readonly InboxStore store;
    readonly string session;
    readonly FileStream held;
    readonly Func<DateTimeOffset> clock;
    readonly SemaphoreSlim pass = new(1, 1), reconciling = new(1, 1), answering = new(1, 1);
    int again, answersAgain;

    KeeperDrain(InboxHost host, InboxStore store, string session, FileStream held, Func<DateTimeOffset> clock) =>
        (this.host, this.store, this.session, this.held, this.clock) = (host, store, session, held, clock);

    // Null when another keeper already drains this session; the caller then keeps the store. Otherwise the drain owns and disposes it.
    public static KeeperDrain? TryOpen(string lockDirectory, InboxStore store, string account, string session, IInboxAdapter runtime, Func<DateTimeOffset> clock)
    {
        Directory.CreateDirectory(lockDirectory);
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account + "\n" + session)))[..32];
        FileStream held;
        try { held = new FileStream(Path.Combine(lockDirectory, $"drain-{name}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
        return new(new InboxHost(store, account, new KeeperJournal(store, runtime), clock, session), store, session, held, clock);
    }

    public HostPhase Phase => host.Phase;

    // #8600: the session's mail not yet admitted by the runtime: the one a pass is waiting on and every one behind it, not the runtime's own
    // FIFO alone (ACP holds one there while the turn runs), with the oldest of them and when it was admitted. Mail held for good is skipped by
    // the pass, so it is not behind anything. #8692: with how many of them are urgent, so the turn report's urgent has the same source as its held.
    public (int Count, int Urgent, Guid? Oldest, DateTimeOffset? Since) Backlog
    {
        get
        {
            var behind = Queued(controls: false).Where(op => store.Outcome(op)?.Receipt.Reason is not { } why
                || !why.StartsWith(InboxHost.Held, StringComparison.Ordinal) && !why.StartsWith("unsupported:", StringComparison.Ordinal))
                .Select(op => (Op: op, Envelope: store.Load(op))).ToList();
            var urgent = behind.Count(b => b.Envelope?.Fields.Class == MessageClass.Urgent);
            return behind is [var first, ..] ? (behind.Count, urgent, first.Op, first.Envelope?.AcceptedAt) : (0, 0, null, null);
        }
    }

    // Test-only: runs at the start of each pass; internal, visible only to AgentBridge.Inbox.Tests.
    internal Action? Fault { get; set; }

    // §7.5 reattach for this session only, then a first drain. The scoped host reconciles at start, and each pass retries that until it completes;
    // its first dispatch is this ordered pass.
    public async Task StartAsync(CancellationToken ct = default)
    {
        await OpenAsync(ct);
        await DrainAsync(ct);
    }

    // The start without its first pass: KeeperServe runs that pass itself, so a pass waiting on an admission never holds back its wakes and timer.
    public Task OpenAsync(CancellationToken ct = default) => host.StartAsync(ct);

    // Dispatches the session's queued operations in admission order. A call while a pass runs only marks it: the running pass, on release,
    // sees the mark and takes the pass again, so a wake that lands mid-pass always gets one more pass.
    public async Task DrainAsync(CancellationToken ct = default)
    {
        Volatile.Write(ref again, 1);
        // #7218 F1: a running pass can wait long on one admission (ACP holds a prompt until the running turn ends), so a call meanwhile persists
        // the progress of work already handed off now; the pass's own claim is live and skipped. Headless ask_user Q2: that call also dispatches
        // queued answers, since the turn holding the prompt may be waiting on one of them (contract §2: answers go ahead of blocked next-turn appends).
        // Answers never wait on reconciliation: each is fenced to its own open question, and a retained uncertain claim is never queued.
        if (pass.CurrentCount == 0) { await ReconcileAsync(ct); await AnswersAsync(ct); }
        while (Volatile.Read(ref again) == 1 && await pass.WaitAsync(0, ct))
        {
            try
            {
                Volatile.Write(ref again, 0);
                Fault?.Invoke();
                // Retained claims the start could not reconcile (its negotiation or a query failed) are retried first; an unreachable runtime
                // hands nothing off this pass, so a later pass retries both.
                var reconciled = await ReconcileAsync(ct);
                await AnswersAsync(ct);
                if (!reconciled) { continue; }
                foreach (var id in Queued(controls: false))
                {
                    ct.ThrowIfCancellationRequested();
                    if (Waiting((await host.DispatchAsync(id, ct)).Receipt)) { break; }
                }
            }
            finally { pass.Release(); }
        }
    }

    // One reconciliation at a time; one already running answers for this call (its own negotiation decides that pass).
    async Task<bool> ReconcileAsync(CancellationToken ct)
    {
        if (!await reconciling.WaitAsync(0, ct)) { return true; }
        try { return await host.ReconcileAsync(ct); }
        finally { reconciling.Release(); }
    }

    // The session's queued answers, outside the ordered pass: none waits behind mail or another answer's retry, and each is fenced to its own
    // question. One sweep at a time; a call meanwhile marks it, so an answer admitted mid-sweep is still taken.
    async Task AnswersAsync(CancellationToken ct)
    {
        Volatile.Write(ref answersAgain, 1);
        while (Volatile.Read(ref answersAgain) == 1 && await answering.WaitAsync(0, ct))
        {
            try
            {
                Volatile.Write(ref answersAgain, 0);
                foreach (var id in Queued(controls: true))
                {
                    ct.ThrowIfCancellationRequested();
                    await host.DispatchAsync(id, ct);
                }
            }
            finally { answering.Release(); }
        }
    }

    // Mail still queued for a retry (a failed negotiation, a no-effect refusal, a sequence gap) holds back everything after it, so nothing
    // overtakes it; mail held for good (retries exhausted, unsupported) is skipped, so it never strands the rest of the session's mail.
    static bool Waiting(Receipt? r) => r is { State: ReceiptState.Queued, Reconciling: false }
        && r.Reason?.StartsWith(InboxHost.Held, StringComparison.Ordinal) != true && r.Reason?.StartsWith("unsupported:", StringComparison.Ordinal) != true;

    // The keeper's timer: a drain every interval until cancelled, beside the host's wakes. A failed pass (the store under backpressure, say) is
    // retried at the next tick: its claims are already durable or reconciling, so a retry resends nothing. #7218 F1: a tick never waits for the
    // last one, whose pass may wait long on an admission (ACP holds a prompt until the running turn ends); a tick that finds a pass running
    // persists progress instead. Every tick still running is joined before this returns.
    public async Task RunAsync(TimeSpan interval, CancellationToken ct, Action<Exception>? failed = null)
    {
        var ticks = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ticks.RemoveAll(tick => tick.IsCompleted);
                ticks.Add(Tick(ct, failed));
                await Task.Delay(interval, ct);
            }
        }
        finally { foreach (var tick in ticks) { try { await tick; } catch (Exception) { } } }
    }

    async Task Tick(CancellationToken ct, Action<Exception>? failed)
    {
        try { await DrainAsync(ct); Collect(); }
        catch (Exception error) when (error is not OutOfMemoryException && !ct.IsCancellationRequested) { failed?.Invoke(error); }
    }

    // §4 GC rides the timer, at most once an hour per drain. It is store maintenance, not delivery: it sweeps every session's acknowledged,
    // retention-expired results (an ended session has no keeper left to sweep its own), under the host gate, never touching live work.
    internal static readonly TimeSpan CollectEvery = TimeSpan.FromHours(1);
    long nextCollect;

    void Collect()
    {
        var now = clock().UtcTicks;
        var due = Interlocked.Read(ref nextCollect);
        if (now < due || Interlocked.CompareExchange(ref nextCollect, now + CollectEvery.Ticks, due) != due) { return; }
        store.Collect();
    }

    // Controls are answers at queued and turn cancels at cancel-requested (FABLE step 7): both must reach a turn the ordered pass waits behind.
    IEnumerable<Guid> Queued(bool controls)
    {
        var latest = new Dictionary<Guid, ReceiptState>();
        var order = new List<Guid>();
        foreach (var (_, op, _, state) in store.Outbox(0))
        {
            if (!latest.ContainsKey(op)) { order.Add(op); }
            latest[op] = state;
        }
        return order.Where(op => (latest[op] == ReceiptState.Queued || controls && latest[op] == ReceiptState.CancelRequested)
            && store.Load(op) is { } env && env.Fields.Destination.LogicalSessionId == session
            && (controls ? env.Fields.Verb == (latest[op] == ReceiptState.Queued ? Verb.Answer : Verb.CancelTurn) : env.Fields.Verb != Verb.Answer)).ToList();
    }

    public void Dispose()
    {
        host.Dispose();
        held.Dispose();
        pass.Dispose();
        reconciling.Dispose();
        answering.Dispose();
    }
}
