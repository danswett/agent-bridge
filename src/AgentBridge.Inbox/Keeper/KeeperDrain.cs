using System.Collections.Concurrent;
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
    readonly SemaphoreSlim pass = new(1, 1), reconciling = new(1, 1);
    readonly Sweep answering = new(Kind.Control), urging = new(Kind.Urgent);
    int urgeWanted, answerWanted, woken;
    int again;
    // #8104 review: the ordered mail whose own retry stopped the last pass; a redrain after urgent progress is not a wake, so it is not retried.
    Guid? retried;
    enum Kind { Ordered, Control, Urgent }
    sealed class Sweep(Kind kind) { public readonly Kind Kind = kind; public readonly SemaphoreSlim Gate = new(1, 1); public int Again; }

    KeeperDrain(InboxHost host, InboxStore store, string session, FileStream held, Func<DateTimeOffset> clock) =>
        (this.host, this.store, this.session, this.held, this.clock) = (host, store, session, held, clock);

    // Null when another keeper already drains this session; the caller then keeps the store. Otherwise the drain owns and disposes it.
    // claimed: the session's lock its resume already took (ClaimAsync); the drain owns it from here, so the session is never unheld between.
    public static KeeperDrain? TryOpen(string lockDirectory, InboxStore store, string account, string session, IInboxAdapter runtime, Func<DateTimeOffset> clock, FileStream? claimed = null)
    {
        var held = claimed ?? TryClaim(lockDirectory, account, session);
        if (held is null) { return null; }
        return new(new InboxHost(store, account, new KeeperJournal(store, runtime), clock, session), store, session, held, clock);
    }

    // #9043: a keeper resuming a session after an update claims that session's lock before it loads it, so it never loads alongside a keeper
    // the update left alive (one drains under the lock until it exits). The old keeper goes once it reconnects and is refused; past the bound
    // the claim is refused (null) and the resume fails closed, never loading the session twice.
    public static async Task<FileStream?> ClaimAsync(string lockDirectory, string account, string session, TimeSpan within, TimeSpan poll, CancellationToken ct = default)
    {
        var until = DateTimeOffset.UtcNow + within;
        while (true)
        {
            if (TryClaim(lockDirectory, account, session) is { } held) { return held; }
            if (DateTimeOffset.UtcNow >= until) { return null; }
            await Task.Delay(poll, ct);
        }
    }

    static FileStream? TryClaim(string lockDirectory, string account, string session)
    {
        Directory.CreateDirectory(lockDirectory);
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account + "\n" + session)))[..32];
        try { return new FileStream(Path.Combine(lockDirectory, $"drain-{name}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    public HostPhase Phase => host.Phase;

    // #8600: the session's mail not yet admitted by the runtime: the one a pass is waiting on and every one behind it, not the runtime's own
    // FIFO alone (ACP holds one there while the turn runs), with how many are urgent, the oldest of them and when it was admitted. Mail held
    // for good is skipped by the pass, so it is not behind anything. Read every 15s while a turn holds mail, so it reads only this session's
    // rows off the plaintext columns; an append's class is in its sealed envelope, opened once per operation and kept while it waits.
    public (int Count, int Urgent, Guid? Oldest, DateTimeOffset? Since) Backlog
    {
        get
        {
            var behind = store.Waiting(session).Where(w => w.Verb != Verb.Answer && (w.Reason is not { } why
                || !why.StartsWith(InboxHost.Held, StringComparison.Ordinal) && !why.StartsWith("unsupported:", StringComparison.Ordinal))).ToList();
            foreach (var gone in urgent.Keys.Except(behind.Select(w => w.Op))) { urgent.TryRemove(gone, out _); }
            var count = behind.Count(w => w.Verb == Verb.Append && urgent.GetOrAdd(w.Op, op => store.Sent(op)?.Fields.Class == MessageClass.Urgent));
            return behind is [var first, ..] ? (behind.Count, count, first.Op, first.AcceptedAt) : (0, 0, null, null);
        }
    }
    readonly ConcurrentDictionary<Guid, bool> urgent = new();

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
    public Task DrainAsync(CancellationToken ct = default) => DrainAsync(urge: true, ct);

    // #8104 review: a pass sweeps urgent mail only when a wake asked for it. The ordered pass an urgent sweep resumes asks for none, so that
    // sweep's refused mail is retried at the next independent wake, not again and again within this one.
    async Task DrainAsync(bool urge, CancellationToken ct)
    {
        if (urge) { Volatile.Write(ref urgeWanted, 1); Volatile.Write(ref answerWanted, 1); Volatile.Write(ref woken, 1); }
        Volatile.Write(ref again, 1);
        // #7218 F1: a running pass can wait long on one admission (ACP holds a prompt until the running turn ends), so a call meanwhile persists
        // the progress of work already handed off now; the pass's own claim is live and skipped. Headless ask_user Q2: that call also dispatches
        // queued answers, since the turn holding the prompt may be waiting on one of them (contract §2: answers go ahead of blocked next-turn appends).
        // Answers never wait on reconciliation: each is fenced to its own open question, and a retained uncertain claim is never queued.
        // Urgent mail likewise never waits behind the pass: an adapter that can steer takes it into the running turn (CopilotAcpAdapter).
        if (pass.CurrentCount == 0) { await ReconcileAsync(ct); await Answer(ct); if (urge && Interlocked.Exchange(ref urgeWanted, 0) == 1) { Urge(ct); } }
        while (Volatile.Read(ref again) == 1 && await pass.WaitAsync(0, ct))
        {
            try
            {
                Volatile.Write(ref again, 0);
                var wake = Interlocked.Exchange(ref woken, 0) == 1;
                Fault?.Invoke();
                // Retained claims the start could not reconcile (its negotiation or a query failed) are retried first; an unreachable runtime
                // hands nothing off this pass, so a later pass retries both.
                var reconciled = await ReconcileAsync(ct);
                await Answer(ct);
                if (!reconciled) { continue; }
                if (Interlocked.Exchange(ref urgeWanted, 0) == 1) { Urge(ct); }
                foreach (var id in Queued(Kind.Ordered))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!wake && id == retried) { break; }
                    if (Waiting((await host.DispatchAsync(id, ct)).Receipt)) { retried = id; break; }
                }
            }
            finally { pass.Release(); }
        }
    }

    // #8104 review (r5084437509): answers are swept once per wake, as urgent mail is; the ordered pass an urgent sweep resumes takes none, so a
    // refused answer is retried at the next wake rather than spending its retries in this one.
    Task Answer(CancellationToken ct) => Interlocked.Exchange(ref answerWanted, 0) == 1 ? SweepAsync(answering, ct) : Task.CompletedTask;

    // One reconciliation at a time; one already running answers for this call (its own negotiation decides that pass).
    async Task<bool> ReconcileAsync(CancellationToken ct)
    {
        if (!await reconciling.WaitAsync(0, ct)) { return true; }
        try { return await host.ReconcileAsync(ct); }
        finally { reconciling.Release(); }
    }

    // The session's queued answers, outside the ordered pass: none waits behind mail or another answer's retry, and each is fenced to its own
    // question. Urgent appends sweep the same way, in their own order, so a steering adapter delivers them while the pass waits on a held
    // prompt (contract: urgent grants priority, not an abort). One sweep of each at a time; a call meanwhile marks it, so work admitted
    // mid-sweep is still taken.
    // True when a dispatch left its mail no longer waiting, so an ordered pass it held back can go on.
    async Task<bool> SweepAsync(Sweep sweep, CancellationToken ct)
    {
        var progressed = false;
        Volatile.Write(ref sweep.Again, 1);
        while (Volatile.Read(ref sweep.Again) == 1 && await sweep.Gate.WaitAsync(0, ct))
        {
            try
            {
                Volatile.Write(ref sweep.Again, 0);
                foreach (var id in Queued(sweep.Kind))
                {
                    ct.ThrowIfCancellationRequested();
                    // Urgent mail keeps the ordered pass's retry barrier among itself; each answer or cancel is fenced alone, so none waits.
                    // Progress is a barrier lifted: mail the ordered pass stopped at (see Queued) that a dispatch left no longer waiting. Mail
                    // already past it (handed off, reconciling) re-dispatches without progress, so a steered message never redrains forever.
                    var blocked = Waiting(store.Outcome(id)?.Receipt);
                    var waiting = Waiting((await host.DispatchAsync(id, ct)).Receipt);
                    progressed |= blocked && !waiting;
                    if (waiting && sweep.Kind == Kind.Urgent) { break; }
                }
            }
            finally { sweep.Gate.Release(); }
        }
        return progressed;
    }

    // Mail still queued for a retry (a failed negotiation, a no-effect refusal, a sequence gap) holds back everything after it, so nothing
    // overtakes it; mail held for good (retries exhausted, unsupported) is skipped, so it never strands the rest of the session's mail.
    static bool Waiting(Receipt? r) => r is { State: ReceiptState.Queued, Reconciling: false }
        && r.Reason?.StartsWith(InboxHost.Held, StringComparison.Ordinal) != true && r.Reason?.StartsWith("unsupported:", StringComparison.Ordinal) != true;

    // The keeper's timer: a drain every interval until cancelled, beside the host's wakes. A failed pass (the store under backpressure, say) is
    // retried at the next tick: its claims are already durable or reconciling, so a retry resends nothing. #7218 F1: a tick never waits for the
    // last one, whose pass may wait long on an admission (ACP holds a prompt until the running turn ends); a tick that finds a pass running
    // persists progress instead. Every tick still running is joined before this returns. Cancellation always ends it with an
    // OperationCanceledException, including one that lands between a delay and the next tick (#9018).
    public async Task RunAsync(TimeSpan interval, CancellationToken ct, Action<Exception>? failed = null)
    {
        var ticks = new List<Task>();
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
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

    // Not awaited: an urgent message held until the turn ends (no steering) never holds back the caller or the ordered pass.
    // #8104 review: urgent mail that leaves the barrier (see Queued) lets the ordered pass it held back run again.
    void Urge(CancellationToken ct) => _ = UrgeAsync(ct).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    async Task UrgeAsync(CancellationToken ct) { if (await SweepAsync(urging, ct)) { await DrainAsync(urge: false, ct); } }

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
    // #8104 review: the ordered pass stops at earlier urgent mail still waiting to be sent (not yet swept, or queued for a retry), as it stops
    // at its own: normal mail never overtakes it, as a reply sent right after a launch never overtakes the launch's urgent first prompt.
    IEnumerable<Guid> Queued(Kind kind)
    {
        var latest = new Dictionary<Guid, ReceiptState>();
        var order = new List<Guid>();
        foreach (var (_, op, _, state) in store.Outbox(0))
        {
            if (!latest.ContainsKey(op)) { order.Add(op); }
            latest[op] = state;
        }
        var queued = new List<Guid>();
        foreach (var op in order)
        {
            if (latest[op] is not (ReceiptState.Queued or ReceiptState.CancelRequested) || store.Load(op) is not { } env || env.Fields.Destination.LogicalSessionId != session) { continue; }
            var of = Of(env.Fields, latest[op]);
            if (kind == Kind.Ordered && of == Kind.Urgent && Waiting(store.Outcome(op)?.Receipt)) { break; }
            if (of == kind) { queued.Add(op); }
        }
        return queued;
    }
    static Kind? Of(EnvelopeFields f, ReceiptState state) => state switch
    {
        ReceiptState.CancelRequested when f.Verb == Verb.CancelTurn => Kind.Control,
        ReceiptState.Queued when f.Verb == Verb.Answer => Kind.Control,
        ReceiptState.Queued when f is { Verb: Verb.Append, Class: MessageClass.Urgent } => Kind.Urgent,
        ReceiptState.Queued => Kind.Ordered,
        _ => null,
    };

    public void Dispose()
    {
        host.Dispose();
        held.Dispose();
        pass.Dispose();
        reconciling.Dispose();
        answering.Gate.Dispose(); urging.Gate.Dispose();
    }
}
