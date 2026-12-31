using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Host;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Inbox.Store;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// L5 pilot (Eng ruling Dec 13): InboxHost runs in the keeper and drains only its own session, one drainer per session.
public sealed class KeeperDrainTests : IDisposable
{
    static readonly Guid E1 = Guid.NewGuid();
    readonly string root = Path.Combine(AppContext.BaseDirectory, "keeper-drain-tests", Guid.NewGuid().ToString("N"));
    readonly Guid stream = Guid.NewGuid();
    readonly Runtime runtime = new();
    long seq;
    DateTimeOffset now = new(2026, 12, 13, 20, 0, 0, TimeSpan.Zero);

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    InboxStore Store() => OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key);
    KeeperDrain? Drain(InboxStore store, string session = "ls", IInboxAdapter? runtime = null) =>
        KeeperDrain.TryOpen(Path.Combine(root, "locks"), store, "acct", session, runtime ?? this.runtime, () => now);

    // #9043 review: an update can leave a suspended keeper alive (outside the installation, its image unreadable) while the new host resumes
    // its session. Two loaders, one session: the resume claims the session's drain lock before it loads, so one wins; the other waits its
    // bound for the first to go, and past it refuses, never loading alongside it.
    [Fact]
    public async Task A_resume_claims_its_session_before_loading_and_waits_out_a_keeper_still_holding_it()
    {
        var locks = Path.Combine(root, "locks");
        var old = Drain(Store())!;
        Assert.Null(await KeeperDrain.ClaimAsync(locks, "acct", "ls", TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20)));
        var waiting = KeeperDrain.ClaimAsync(locks, "acct", "ls", TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(20));
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        old.Dispose();
        var claim = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(claim);
        using var store = Store();
        Assert.Null(Drain(store));
        using var resumed = KeeperDrain.TryOpen(locks, Store(), "acct", "ls", runtime, () => now, claim);
        Assert.NotNull(resumed);
        Assert.Null(Drain(store));
    }
    Envelope E(string session = "ls", Schedule schedule = Schedule.NextEligibleBoundary, MessageClass cls = MessageClass.Normal)
    {
        var bytes = Encoding.UTF8.GetBytes("hi " + ++seq);
        return Envelope.Create(new(1, Guid.NewGuid(), "acct", new(session, AddressMode.Exact, E1), stream, 1, seq, Verb.Append, cls,
            schedule, null, null, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, now, null, "c", null, null),
            new(OriginKind.Agent, "pc", "s1"));
    }

    // Host-side admission: an append to the account store, nothing else.
    static Guid Admit(InboxStore store, Envelope e) { Assert.Equal(S.Queued, store.Admit(e).Receipt!.State); return e.Fields.OperationId; }

    readonly Guid answers = Guid.NewGuid();
    long answerSeq;

    // A person's answer to question q in turn t1, on the person's own stream.
    Envelope Answer(Guid q, string session = "ls")
    {
        var bytes = Encoding.UTF8.GetBytes("""{"choice":"yes"}""");
        return Envelope.Create(new(1, Guid.NewGuid(), "acct", new(session, AddressMode.Exact, E1), answers, 1, ++answerSeq, Verb.Answer, MessageClass.Normal,
            Schedule.NextEligibleBoundary, "t1", 0, q, "application/json", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, now, null, "c", null, null),
            new(OriginKind.Person, "pc", null));
    }

    // FABLE step 7: a lead's cancel of turn `turn`, on its own stream.
    Envelope Cancel(string turn = "t1")
    {
        var bytes = Array.Empty<byte>();
        return Envelope.Create(new(1, Guid.NewGuid(), "acct", new("ls", AddressMode.Exact, E1), answers, 1, ++answerSeq, Verb.CancelTurn, MessageClass.Normal,
            Schedule.NextTurn, turn, 0, null, "text/plain", 0, Convert.ToHexString(SHA256.HashData(bytes)), bytes, now, null, "c", null, null),
            new(OriginKind.Agent, "pc", "lead"));
    }

    // FABLE step 7: a turn cancel cannot wait behind the prompt the open turn holds, so the controls sweep takes it while the pass waits;
    // a cancel naming a turn no longer running is stale with no effect and never reaches the runtime.
    [Fact]
    public async Task A_cancel_is_dispatched_while_the_pass_waits_and_a_stale_one_never_reaches_the_runtime()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        runtime.Boundary = false;
        var held = runtime.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = Admit(host, E(schedule: Schedule.NextTurn));
        var pass = drain.DrainAsync();
        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var ops = new[] { Cancel(), Cancel("t0") }.Select(c => { Assert.Equal(S.CancelRequested, host.Admit(c).Receipt!.State); return c.Fields.OperationId; }).ToArray();
        await drain.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(pass.IsCompleted);
        Assert.Equal([ops[0]], runtime.Cancels);
        Assert.Equal(new Receipt(S.Cancelled, false, "cancelled"), host.Outcome(ops[0])!.Value.Receipt);
        Assert.Equal(new Receipt(S.RejectedStale, false, "stale:turn"), host.Outcome(ops[1])!.Value.Receipt);
        held.SetResult(new(Outcome.Admitted, "native"));
        await pass.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(S.ProviderAdmitted, host.Outcome(a)!.Value.Receipt.State);
        Assert.Equal([ops[0]], runtime.Cancels); // never sent twice
    }

    // ACP proves no ownership through the effect, so its cancel stays unknown and reconciling; a turn already over is already-completed.
    [Theory]
    [InlineData(Outcome.CancelUnknown, S.CancelUnknown, true)]
    [InlineData(Outcome.AlreadyCompleted, S.AlreadyCompleted, false)]
    [InlineData(Outcome.Unknown, S.CancelUnknown, true)]
    public async Task A_cancels_runtime_result_settles_its_receipt(Outcome outcome, S state, bool reconciling)
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        runtime.CancelResult = new(outcome, "t1", "r");
        var c = Cancel();
        host.Admit(c);
        await drain.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await drain.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((state, reconciling), (host.Outcome(c.Fields.OperationId)!.Value.Receipt.State, host.Outcome(c.Fields.OperationId)!.Value.Receipt.Reconciling));
        Assert.Single(runtime.Cancels);
    }

    // Headless ask_user Q2 (contract §2): the turn holding the next prompt may be waiting on its ask_user form, so a queued answer is dispatched
    // while the pass waits on that prompt's admission, and an answer to a question no longer open is stale with no effect.
    [Fact]
    public async Task An_answer_is_dispatched_while_the_pass_waits_on_a_held_append_and_a_closed_question_is_stale()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        var q = Guid.NewGuid();
        (runtime.Boundary, runtime.Query) = (false, true); // as ACP: prompts are next-turn only; an answer has no schedule capability to need
        runtime.Open.Add(q);
        var held = runtime.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = Admit(host, E(schedule: Schedule.NextTurn));
        var pass = drain.DrainAsync();
        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var (answer, closed) = (Admit(host, Answer(q)), Admit(host, Answer(Guid.NewGuid())));
        await drain.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5)); // the wake while a waits: the answer goes now, not behind a
        Assert.False(pass.IsCompleted);
        Assert.Equal([answer], runtime.Answered);
        Assert.Equal(S.ProviderAdmitted, host.Outcome(answer)!.Value.Receipt.State);
        Assert.Equal((S.RejectedStale, "stale:question"), (host.Outcome(closed)!.Value.Receipt.State, host.Outcome(closed)!.Value.Receipt.Reason));
        held.SetResult(new(Outcome.Admitted, "native"));
        await pass.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(S.ProviderAdmitted, host.Outcome(a)!.Value.Receipt.State);
        Assert.Equal([answer], runtime.Answered); // never sent twice
    }

    // Urgent mail is dispatched outside the ordered pass too, so an adapter that can steer (ACP) takes it into the running turn while the pass
    // waits on a held prompt; normal mail behind that prompt still waits its turn.
    [Fact]
    public async Task Urgent_mail_is_dispatched_while_the_pass_waits_on_a_held_append_and_normal_mail_still_waits()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        runtime.Boundary = false;
        var held = runtime.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = Admit(host, E(schedule: Schedule.NextTurn));
        var pass = drain.DrainAsync();
        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var (normal, urgent) = (Admit(host, E(schedule: Schedule.NextTurn)), Admit(host, E(schedule: Schedule.NextTurn, cls: MessageClass.Urgent)));
        await drain.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntil(() => host.Outcome(urgent)!.Value.Receipt.State == S.ProviderAdmitted);
        Assert.Equal((false, 0), (pass.IsCompleted, runtime.Sends(normal)));
        held.SetResult(new(Outcome.Admitted, "native"));
        await pass.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([a, urgent, normal], runtime.Order);
    }

    // The urgent sweep keeps the ordered pass's retry barrier: urgent mail queued for a retry is not overtaken by the next urgent mail.
    [Fact]
    public async Task Urgent_mail_waiting_for_a_retry_is_not_overtaken_by_later_urgent_mail()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        var (a, b) = (Admit(host, E(cls: MessageClass.Urgent)), Admit(host, E(cls: MessageClass.Urgent)));
        runtime.RefuseOnce.Add(a);
        await drain.DrainAsync();
        await WaitUntil(() => runtime.Order.Count >= 1);
        await drain.DrainAsync();
        await WaitUntil(() => runtime.Order.Count >= 3);
        Assert.Equal([a, a, b], runtime.Order);
    }

    // #8104 review: a launch's first prompt is urgent, so it leaves the ordered pass; normal mail admitted after it (a reply sent right after
    // the launch) must still not overtake it while it waits for a retry.
    [Fact]
    public async Task Normal_mail_does_not_overtake_earlier_urgent_mail_waiting_for_a_retry()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        var (a, b) = (Admit(host, E(cls: MessageClass.Urgent)), Admit(host, E()));
        runtime.RefuseOnce.Add(a);
        await drain.DrainAsync();
        await WaitUntil(() => runtime.Order.Count >= 1);
        await Task.Delay(100);
        Assert.Equal([a], runtime.Order);
        await drain.DrainAsync();
        await WaitUntil(() => runtime.Order.Count >= 3);
        Assert.Equal([a, a, b], runtime.Order);
    }

    // #8104 review (r5043140624): an urgent sweep that sends one message resumes only the ordered pass. Re-sweeping urgent mail there spent a
    // transiently refused message's retries in one wake and held it for good before its condition could clear.
    [Fact]
    public async Task One_wake_tries_refused_urgent_mail_once_after_earlier_urgent_mail_is_sent()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        var (a, b) = (Admit(host, E(cls: MessageClass.Urgent)), Admit(host, E(cls: MessageClass.Urgent)));
        runtime.Refuse.Add(b);
        await drain.DrainAsync();
        await WaitUntil(() => runtime.Sends(b) >= 1);
        await Task.Delay(300);
        Assert.Equal((1, 1), (runtime.Sends(a), runtime.Sends(b)));
        Assert.StartsWith("no-effect 1/", host.Outcome(b)!.Value.Receipt.Reason);
        runtime.Refuse.Remove(b);
        await drain.DrainAsync();
        await WaitUntil(() => runtime.Sends(b) >= 2);
        await WaitUntil(() => host.Outcome(b)!.Value.Receipt.State == S.ProviderAdmitted);
    }

    // #8104 review (r5083764198): a wake while the ordered pass waits on a held prompt sweeps urgent mail once; the pass it lets go on
    // does not sweep it again in the same wake.
    [Fact]
    public async Task A_wake_during_a_held_pass_tries_refused_urgent_mail_once()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        runtime.Boundary = false;
        var held = runtime.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Admit(host, E(schedule: Schedule.NextTurn));
        var pass = drain.DrainAsync();
        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var urgent = Admit(host, E(schedule: Schedule.NextTurn, cls: MessageClass.Urgent));
        runtime.Refuse.Add(urgent);
        await drain.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntil(() => runtime.Sends(urgent) >= 1);
        held.SetResult(new(Outcome.Admitted, "native"));
        await pass.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(300);
        Assert.Equal(1, runtime.Sends(urgent));
    }

    // #8104 review (r5083764233): urgent mail sent in a wake lets the ordered pass go on, but refused normal mail is still tried once per
    // wake, whichever was admitted first.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_wake_tries_refused_normal_mail_once_beside_sent_urgent_mail(bool urgentFirst)
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        var first = Admit(host, urgentFirst ? E(cls: MessageClass.Urgent) : E());
        var second = Admit(host, urgentFirst ? E() : E(cls: MessageClass.Urgent));
        var (urgent, normal) = urgentFirst ? (first, second) : (second, first);
        runtime.Refuse.Add(normal);
        await drain.DrainAsync();
        await WaitUntil(() => runtime.Sends(normal) >= 1 && runtime.Sends(urgent) >= 1);
        await Task.Delay(300);
        Assert.Equal((1, 1), (runtime.Sends(urgent), runtime.Sends(normal)));
        runtime.Refuse.Remove(normal);
        await drain.DrainAsync();
        await WaitUntil(() => host.Outcome(normal)!.Value.Receipt.State == S.ProviderAdmitted);
    }

    // #8104 review (r5084437509): urgent mail sent in a wake resumes the ordered pass, but a refused answer is still tried once per wake,
    // so a transient refusal does not spend its retries in one wake.
    [Fact]
    public async Task One_wake_tries_a_refused_answer_once_beside_sent_urgent_mail()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        var q = Guid.NewGuid();
        runtime.Query = true;
        runtime.Open.Add(q);
        var answer = Admit(host, Answer(q));
        runtime.Refuse.Add(answer);
        var urgent = Admit(host, E(cls: MessageClass.Urgent));
        await drain.DrainAsync();
        await WaitUntil(() => runtime.Sends(urgent) >= 1 && runtime.Answered.Count >= 1);
        await Task.Delay(300);
        Assert.Equal(1, runtime.Answered.Count(id => id == answer));
        Assert.StartsWith("no-effect 1/", host.Outcome(answer)!.Value.Receipt.Reason);
        runtime.Refuse.Remove(answer);
        await drain.DrainAsync();
        await WaitUntil(() => host.Outcome(answer)!.Value.Receipt.State == S.ProviderAdmitted);
    }

    [Fact]
    public async Task A_keeper_drains_only_its_own_session_and_never_marks_another_keepers_live_claim()
    {
        using var host = Store();
        var mine = Admit(host, E());
        var other = Admit(host, E("other"));
        var claimed = Admit(host, E("other"));
        var revision = host.Outcome(claimed)!.Value.Revision;
        Assert.Null(host.Transition(claimed, revision, host.Outcome(claimed)!.Value.Receipt.Uncertain(InboxHost.Dispatching))); // another keeper's live claim

        using var drain = Drain(Store())!;
        await drain.StartAsync();
        Assert.Equal((1, 0, 0), (runtime.Sends(mine), runtime.Sends(other), runtime.Sends(claimed)));
        Assert.Equal(S.ProviderAdmitted, host.Outcome(mine)!.Value.Receipt.State);
        Assert.Equal((S.Queued, false), (host.Outcome(other)!.Value.Receipt.State, host.Outcome(other)!.Value.Receipt.Reconciling));
        Assert.Equal(InboxHost.Dispatching, host.Outcome(claimed)!.Value.Receipt.Reason);
    }

    // An app update suspends the connected keepers all or none: not while any of their sessions is in a turn (a live claim), and once
    // suspended no claim is made for the session, so its queued operation waits for the resumed keeper.
    [Fact]
    public void An_update_suspends_keepers_only_between_turns_all_or_none_and_holds_their_claims()
    {
        using var store = Store();
        (Guid Request, string Keeper, string Session) Named(string keeper)
        {
            var (request, nonce, session) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("D"));
            Assert.Null(store.BeginLaunch(request, nonce));
            Assert.Null(store.Register(request, nonce, keeper));
            Assert.Null(store.NameSession(request, keeper, session));
            return (request, keeper, session);
        }
        var (a, b) = (Named("keeper-a"), Named("keeper-b"));
        var waiting = Admit(store, E(a.Session));
        var turn = Admit(store, E(b.Session));
        Assert.Null(store.Transition(turn, store.Outcome(turn)!.Value.Revision, store.Outcome(turn)!.Value.Receipt.Uncertain(InboxHost.Dispatching)));

        var (busy, none) = store.SuspendAll([(a.Request, a.Keeper), (b.Request, b.Keeper)]);
        Assert.Equal(b.Session, busy);
        Assert.Empty(none);
        Assert.True(store.Launch(a.Request)!.Registered);

        var (idle, suspended) = store.SuspendAll([(a.Request, a.Keeper), (b.Request, "keeper-x")]); // b: not that keeper's row
        Assert.Null(idle);
        Assert.Equal(a.Request, Assert.Single(suspended).Request);
        Assert.Equal((true, true), (store.Launch(a.Request)!.Suspended, store.Launch(b.Request)!.Registered));
        var o = store.Outcome(waiting)!.Value;
        Assert.Equal(LaunchRow.SuspendedCode, store.Transition(waiting, o.Revision, o.Receipt.Uncertain(InboxHost.Dispatching)));
        Assert.Equal((S.Queued, false), (store.Outcome(waiting)!.Value.Receipt.State, store.Outcome(waiting)!.Value.Receipt.Reconciling));

        // Owner, Dec 18: an update goes over a running turn. Asked to, the store suspends a session in a turn too, and leaves the turn's
        // receipt exactly as its keeper left it: a claim, for the resumed keeper to reconcile, never settled or sent again by the suspension.
        var over = store.SuspendAll([(b.Request, b.Keeper)], overTurns: true);
        Assert.Equal((null, b.Request), (over.Busy, Assert.Single(over.Suspended).Request));
        Assert.True(store.Launch(b.Request)!.Suspended);
        Assert.Equal((S.Queued, true, InboxHost.Dispatching), (store.Outcome(turn)!.Value.Receipt.State, store.Outcome(turn)!.Value.Receipt.Reconciling, store.Outcome(turn)!.Value.Receipt.Reason));
    }

    // Keeper-turn-never-ends (Eng R5 and Fable rulings): once the host closed a stuck turn, what that runtime ingested keeps its state, outcome
    // unknown, marked closed by the host (never Processed, never a no-effect state that would invite a redispatch), and the session no longer
    // holds an update; evidence still moves it forward. Neither what was only admitted nor another session's receipts are touched.
    [Fact]
    public void A_turn_closed_by_the_host_settles_what_its_runtime_ingested_and_no_longer_holds_an_update()
    {
        using var store = Store();
        var (request, nonce, session) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("D"));
        Assert.Null(store.BeginLaunch(request, nonce));
        Assert.Null(store.Register(request, nonce, "keeper-a"));
        Assert.Null(store.NameSession(request, "keeper-a", session));
        Guid Moved(string s, S state)
        {
            var op = Admit(store, E(s));
            var o = store.Outcome(op)!.Value;
            Assert.Null(store.Transition(op, o.Revision, o.Receipt.Move(state)));
            return op;
        }
        var (ingested, admitted, other) = (Moved(session, S.RuntimeIngested), Moved(session, S.ProviderAdmitted), Moved("other", S.RuntimeIngested));
        Assert.Equal(session, store.SuspendAll([(request, "keeper-a")]).Busy);

        Assert.Equal(1, store.CloseTurnByHost(session, now));
        Assert.Equal(new Receipt(S.RuntimeIngested, false, InboxStore.TurnClosedByHost), store.Outcome(ingested)!.Value.Receipt);
        Assert.Equal((S.ProviderAdmitted, S.RuntimeIngested), (store.Outcome(admitted)!.Value.Receipt.State, store.Outcome(other)!.Value.Receipt.State));
        Assert.Equal(0, store.CloseTurnByHost(session, now));
        Assert.Equal(session, store.SuspendAll([(request, "keeper-a")]).Busy); // what was only admitted: recovery decides
        Assert.Null(store.Transition(admitted, store.Outcome(admitted)!.Value.Revision, store.Outcome(admitted)!.Value.Receipt.Move(S.TargetEnded)));
        Assert.Null(store.SuspendAll([(request, "keeper-a")]).Busy);
        var closedAt = store.Outcome(ingested)!.Value;
        Assert.Null(store.Transition(ingested, closedAt.Revision, closedAt.Receipt.Move(S.Processed)));
    }

    // Fable's read of #8458: only what reached the runtime since the stuck turn began is closed,
    // never an older one ingested before it, and never one being reconciled (its mark and body kept).
    [Fact]
    public void A_turn_closed_by_the_host_settles_only_what_that_turn_took_in()
    {
        using var store = Store();
        var session = Guid.NewGuid().ToString("D");
        Guid Ingested(bool reconciling = false)
        {
            var op = Admit(store, E(session));
            var o = store.Outcome(op)!.Value;
            var moved = o.Receipt.Move(S.RuntimeIngested);
            Assert.Null(store.Transition(op, o.Revision, moved));
            if (reconciling) { Assert.Null(store.Transition(op, store.Outcome(op)!.Value.Revision, moved.Uncertain("query"))); }
            return op;
        }
        var older = Ingested();
        var olderApplied = Ingested(); // ingested before the turn, applied in it: still not the turn's (thread 252)
        now = now.AddMinutes(30);
        var since = now;
        now = now.AddSeconds(2);
        var a = store.Outcome(olderApplied)!.Value;
        Assert.Null(store.Transition(olderApplied, a.Revision, a.Receipt.Move(S.Applied)));
        var reconciled = Ingested(reconciling: true);
        var turn = Ingested();
        now = now.AddMinutes(11);

        Assert.Equal(1, store.CloseTurnByHost(session, since));
        Assert.Equal(InboxStore.TurnClosedByHost, store.Outcome(turn)!.Value.Receipt.Reason);
        Assert.Equal(new Receipt(S.RuntimeIngested, false, null), store.Outcome(older)!.Value.Receipt);
        Assert.Null(store.Outcome(olderApplied)!.Value.Receipt.Reason);
        Assert.Equal((S.RuntimeIngested, true), (store.Outcome(reconciled)!.Value.Receipt.State, store.Outcome(reconciled)!.Value.Receipt.Reconciling));
        Assert.Equal(0, store.CloseTurnByHost(session, since));
    }

    // #10271 review: a host close settles every receipt the turn took in, in one transaction, so it waits for EndWalFor them, not one
    // transition's ProgressWal: under a WAL cap only the smaller fits, it writes nothing.
    [Fact]
    public void A_turn_closed_by_the_host_waits_for_its_whole_wal_reservation()
    {
        var session = Guid.NewGuid().ToString("D");
        using (var first = Store())
        {
            var op = Admit(first, E(session));
            var o = first.Outcome(op)!.Value;
            Assert.Null(first.Transition(op, o.Revision, o.Receipt.Move(S.RuntimeIngested)));
            Assert.True(first.Checkpoint());
        }
        var limits = StoreLimits.Default with { Wal = InboxStore.ProgressWal + (16 << 10) };
        using var store = OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now, limits) : InboxStore.Open(root, "acct", () => now, (key, _) => key, limits);
        store.ProgressWaitMs = 0;
        Assert.Throws<StoreBackpressureException>(() => store.CloseTurnByHost(session, now.AddMinutes(-1)));
    }

    // Q8's read of #8532: closing a turn never takes the last revision, which is kept for a terminal move, so Processed stays reachable.
    [Fact]
    public void A_turn_closed_by_the_host_leaves_the_terminal_revision_free()
    {
        using var store = Store();
        var session = Guid.NewGuid().ToString("D");
        var op = Admit(store, E(session));
        var o = store.Outcome(op)!.Value;
        Assert.Null(store.Transition(op, o.Revision, o.Receipt.Move(S.RuntimeIngested)));
        while ((o = store.Outcome(op)!.Value).Revision < InboxStore.MaxRevisions - 1)
        {
            Assert.Null(store.Transition(op, o.Revision, o.Receipt with { Reason = "r" + o.Revision }));
        }

        Assert.Equal(0, store.CloseTurnByHost(session, now));
        o = store.Outcome(op)!.Value;
        Assert.Null(store.Transition(op, o.Revision, o.Receipt.Move(S.Processed)));
    }

    // Q16's read of #10271: a turn already settled idle is final; closing the turn never reopens it.
    [Fact]
    public void A_turn_closed_by_the_host_never_reopens_an_idle_settled_receipt()
    {
        using var store = Store();
        var session = Guid.NewGuid().ToString("D");
        var op = Admit(store, E(session));
        var o = store.Outcome(op)!.Value;
        Assert.Null(store.Transition(op, o.Revision, o.Receipt.Move(S.RuntimeIngested)));
        o = store.Outcome(op)!.Value;
        Assert.Null(store.Transition(op, o.Revision, o.Receipt with { Reason = Receipt.IdleSettled }));
        var settled = store.Outcome(op)!.Value;
        Assert.True(settled.Receipt.IsTerminal);

        Assert.Equal(0, store.CloseTurnByHost(session, now));
        Assert.Equal(settled, store.Outcome(op)!.Value);
    }

    // #8864: a person's update waiting out a turn suspends each keeper already between turns (holding its claims, so no new turn starts
    // there) and names the rest busy; given back, a held keeper is registered again at its own nonce and its queued operation may be claimed.
    [Fact]
    public void An_update_holds_keepers_between_turns_while_others_finish_and_gives_them_back_unchanged()
    {
        using var store = Store();
        (Guid Request, Guid Nonce, string Keeper, string Session) Named(string keeper)
        {
            var (request, nonce, session) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("D"));
            Assert.Null(store.BeginLaunch(request, nonce));
            Assert.Null(store.Register(request, nonce, keeper));
            Assert.Null(store.NameSession(request, keeper, session));
            return (request, nonce, keeper, session);
        }
        var (a, b) = (Named("keeper-a"), Named("keeper-b"));
        var waiting = Admit(store, E(a.Session));
        var turn = Admit(store, E(b.Session));
        Assert.Null(store.Transition(turn, store.Outcome(turn)!.Value.Revision, store.Outcome(turn)!.Value.Receipt.Uncertain(InboxHost.Dispatching)));

        var (busy, held, _) = store.SuspendIdle([(a.Request, a.Keeper), (b.Request, b.Keeper)]);
        Assert.Equal([b.Session], busy);
        var hold = Assert.Single(held);
        Assert.Equal((a.Request, a.Nonce), (hold.Request, hold.Nonce));
        Assert.Equal((true, true), (store.Launch(a.Request)!.Suspended, store.Launch(b.Request)!.Registered));
        var o = store.Outcome(waiting)!.Value;
        Assert.Equal(LaunchRow.SuspendedCode, store.Transition(waiting, o.Revision, o.Receipt.Uncertain(InboxHost.Dispatching)));

        Assert.True(store.Unsuspend(hold));
        Assert.False(store.Unsuspend(hold)); // once only
        Assert.Equal((a.Nonce, a.Keeper, a.Session), (store.Launch(a.Request)!.Nonce, store.Launch(a.Request)!.Keeper, store.Launch(a.Request)!.Session));
        o = store.Outcome(waiting)!.Value;
        Assert.Null(store.Transition(waiting, o.Revision, o.Receipt.Uncertain(InboxHost.Dispatching)));
    }

    [Fact]
    public async Task One_drainer_per_session_until_it_ends()
    {
        var first = Drain(Store())!;
        var store = Store();
        Assert.Null(Drain(store)); // a second keeper for the same session cannot deliver
        using (var other = Drain(Store(), "other")) { Assert.NotNull(other); } // another session can
        first.Dispose();
        using var next = Drain(store);
        Assert.NotNull(next);
        await next!.StartAsync();
        Assert.Equal(HostPhase.Running, next.Phase);
    }

    [Fact]
    public async Task Mail_drains_in_admission_order_and_a_wake_during_a_pass_is_not_lost()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        var a = Admit(host, E());
        var held = runtime.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pass = drain.DrainAsync();
        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var b = Admit(host, E());
        await drain.DrainAsync(); // the wake while a passes: returns at once, the running pass runs again
        held.SetResult(new(Outcome.Admitted, "native"));
        await pass.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([a, b], runtime.Order);
        Assert.All(new[] { a, b }, id => Assert.Equal(S.ProviderAdmitted, host.Outcome(id)!.Value.Receipt.State));
    }

    [Fact]
    public async Task Mail_waiting_for_a_retry_is_not_overtaken_and_held_mail_strands_nothing()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        var (a, b) = (Admit(host, E()), Admit(host, E()));
        runtime.RefuseOnce.Add(a);
        await drain.DrainAsync();
        Assert.Equal([a], runtime.Order); // a stays queued for its retry, and b waits behind it
        await drain.DrainAsync();
        Assert.Equal([a, a, b], runtime.Order);

        var c = Admit(host, E());
        var revision = host.Outcome(c)!.Value.Revision;
        Assert.Null(host.Transition(c, revision, host.Outcome(c)!.Value.Receipt with { Reason = InboxHost.Held + "no-effect-retries-exhausted: busy" }));
        var d = Admit(host, E());
        await drain.DrainAsync();
        Assert.Equal([a, a, b, d], runtime.Order); // held c is skipped, never sent, and d is delivered
    }

    // #8600: a pass waiting on one admission (ACP holds it until the running turn ends) leaves the rest of the session's mail undispatched, so
    // the runtime's own FIFO holds one prompt while the inbox holds them all. The backlog counts the one in flight and every one behind it;
    // mail held for good is not behind the turn; urgent mail is counted until it is steered in or sent.
    [Fact]
    public async Task The_backlog_counts_all_mail_behind_a_held_admission_not_only_the_runtimes_one()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        var a = Admit(host, E());
        var held = runtime.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pass = drain.DrainAsync();
        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var (b, c) = (Admit(host, E()), Admit(host, E()));
        var revision = host.Outcome(c)!.Value.Revision;
        Assert.Null(host.Transition(c, revision, host.Outcome(c)!.Value.Receipt with { Reason = InboxHost.Held + "no-effect-retries-exhausted: busy" }));
        Admit(host, E());
        Admit(host, E(cls: MessageClass.Urgent)); // urgent mail not yet steered in waits too, and is counted as urgent
        Admit(host, E(session: "other")); // another session's mail is not behind this turn
        Assert.Equal<(int, int, Guid?)>((4, 1, a), (drain.Backlog.Count, drain.Backlog.Urgent, drain.Backlog.Oldest)); // a, in flight, is the oldest waiting
        held.SetResult(new(Outcome.Admitted, "native"));
        await pass.WaitAsync(TimeSpan.FromSeconds(5));
        await drain.DrainAsync(); // mail admitted mid-pass goes on the next one
        Assert.Equal<(int, int, Guid?)>((0, 0, null), (drain.Backlog.Count, drain.Backlog.Urgent, drain.Backlog.Oldest));
        Assert.Equal(S.ProviderAdmitted, host.Outcome(b)!.Value.Receipt.State);
    }

    // #8692: the turn report's urgent has the same source as its held. Urgent mail behind the held admission is in the inbox backlog, not the
    // runtime's FIFO, so the adapter counts it in neither; the report must not read "N held (0 urgent)" while it waits.
    [Fact]
    public async Task The_turn_report_counts_urgent_mail_in_the_backlog_that_the_runtime_does_not_hold()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        var a = Admit(host, E());
        var held = runtime.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pass = drain.DrainAsync();
        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Admit(host, E(cls: MessageClass.Urgent));
        Admit(host, E());
        Assert.Equal((3, 1), (drain.Backlog.Count, drain.Backlog.Urgent));
        var runtimeOnly = new KeeperTurn("t1", now, Held: 1, Urgent: 0);
        var reported = KeeperTurnReport.Merge(runtimeOnly, () => drain.Backlog)!;
        Assert.Equal((3, 1, a), (reported.Held, reported.Urgent, reported.Oldest!.Value.Op));
        Assert.Same(runtimeOnly, KeeperTurnReport.Merge(runtimeOnly, () => null)); // backlog unread: the runtime's own counts stand
        held.SetResult(new(Outcome.Admitted, "native"));
        await pass.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // Mail queued before the keeper starts gets the same barrier: startup's first dispatch is the keeper's ordered pass.
    [Fact]
    public async Task Mail_queued_before_start_is_not_overtaken_by_a_retry_or_a_failed_negotiation()
    {
        using var host = Store();
        var (a, b) = (Admit(host, E()), Admit(host, E()));
        runtime.RefuseOnce.Add(a);
        using (var drain = Drain(Store())!)
        {
            await drain.StartAsync();
            Assert.Equal([a], runtime.Order); // a stays queued for its retry, and b waits behind it
            await drain.DrainAsync();
            Assert.Equal([a, a, b], runtime.Order);
        }

        var (c, d) = (Admit(host, E()), Admit(host, E()));
        runtime.FailNegotiations = 2; // the host's start and the keeper's first pass
        using var next = Drain(Store())!;
        await next.StartAsync();
        Assert.Equal([a, a, b], runtime.Order); // c could not be offered, so d is not either
        await next.DrainAsync();
        Assert.Equal([a, a, b, c, d], runtime.Order);
    }

    [Fact]
    public async Task A_failed_pass_does_not_stop_the_timer()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        var a = Admit(host, E());
        var failures = 0;
        drain.Fault = () => { if (failures++ == 0) { throw new IOException("backpressure: wal-wait"); } };
        using var cts = new CancellationTokenSource();
        var errors = new List<Exception>();
        var run = drain.RunAsync(TimeSpan.FromMilliseconds(10), cts.Token, errors.Add);
        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Single(errors);
        Assert.Equal(1, runtime.Sends(a));
    }

    // §4 GC rides the keeper's timer: a result acknowledged and a day past settlement is deleted, whichever session it was for.
    [Fact]
    public async Task The_timer_collects_acknowledged_results_a_day_past_settlement()
    {
        using var host = Store();
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        var (e, live) = (E("other"), E("other"));
        var id = Admit(host, e);
        Admit(host, live);
        Assert.Null(host.Transition(id, 1, new Receipt(S.Queued).Move(S.Withdrawn)));
        Assert.True(host.AckOutcome(id, e.Fingerprint, 2));
        now += InboxStore.Retention;
        using var stop = new CancellationTokenSource();
        var timer = drain.RunAsync(TimeSpan.FromMilliseconds(10), stop.Token);
        for (var i = 0; i < 500 && host.Outcome(id) is not null; i++) { await Task.Delay(10); }
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => timer);
        Assert.Null(host.Outcome(id));
        Assert.Equal(S.Queued, host.Outcome(live.Fields.OperationId)!.Value.Receipt.State);
    }

    // Eng condition 2: a keeper that dies between its submit and the record redelivers nothing; its successor reconciles instead.
    [Fact]
    public async Task A_keeper_crash_after_submitting_never_resends_through_its_successor()
    {
        using var host = Store();
        var id = Admit(host, E());
        runtime.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var crashed = Drain(Store())!;
        var start = crashed.StartAsync();
        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        crashed.Dispose(); // the keeper dies with the call in flight: submitting is committed, its record never is
        runtime.Hold = null;

        using var next = Drain(Store())!;
        await next.StartAsync();
        await next.DrainAsync();
        Assert.Equal(1, runtime.Sends(id));
        Assert.True(host.Outcome(id)!.Value.Receipt.Reconciling);
        _ = start.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    // #8397: ACP holds a prompt behind the open turn without writing it, and its journal row is `submitting` all that time. A keeper killed
    // then (hard kill, crash, power cut) left the prompt reconciling for ever although no byte of it had left. Its successor now sends it
    // once, ahead of what was queued after it; one whose write had begun (the transport failed under it, or it was written and the keeper
    // died before recording that) may have reached the agent and is never sent again, nor is the turn the dead keeper was running.
    [Theory]
    [InlineData("held", "b c")]
    [InlineData("marked", "c")]
    [InlineData("write-failed", "c")]
    [InlineData("written", "c")]
    [InlineData("admitted", "c")]
    public async Task A_killed_keepers_successor_sends_only_the_prompt_it_held_unwritten_once_and_in_order(string died, string expected)
    {
        using var host = Store();
        var (a, b, c) = (Admit(host, P("a")), Admit(host, P("b")), Admit(host, P("c")));
        var (agent, adapter, journal, keeper) = await Acp();
        Assert.Equal(S.ProviderAdmitted, (await keeper.DispatchAsync(a)).Receipt!.State);
        var running = await agent.Next();
        if (died == "held")
        {
            _ = keeper.DispatchAsync(b); // held behind a's open turn: claimed and journaled, never written
            await WaitUntil(() => adapter.Running?.Held == 1);
        }
        else
        {
            agent.Reply(running, """{"stopReason":"end_turn"}""");
            await WaitUntil(() => adapter.Running is null);
            Action<string> crash = point => { if (point == "after-call") { throw new IOException("crash"); } };
            if (died is "marked" or "write-failed") { agent.OnPrompt = () => throw new IOException("the keeper died before the prompt's bytes left"); }
            // #8770: the write itself fails and the keeper lives on: the receipt is reconciling for that failure, not for a host restart.
            if (died == "write-failed") { var w = (await keeper.DispatchAsync(b)).Receipt!; Assert.Equal((S.Queued, true, "outcome-unknown:IOException"), (w.State, w.Reconciling, w.Reason)); }
            else if (died != "admitted") { (journal.Fault, keeper.Fault) = (crash, crash); await Assert.ThrowsAsync<IOException>(() => keeper.DispatchAsync(b)); }
            else { Assert.Equal(S.ProviderAdmitted, (await keeper.DispatchAsync(b)).Receipt!.State); }
        }
        keeper.Dispose(); // the keeper dies: nothing more of it reaches the store

        var next = new CopilotAcpAdapterTests.FakeAgent();
        using var successor = Drain(Store(), runtime: new CopilotAcpAdapter(new AcpClient(next), @"C:\work"))!;
        var resumed = successor.StartAsync();
        await Ready(next);
        var sent = new List<string>();
        foreach (var _ in expected.Split(' '))
        {
            var prompt = await next.Next();
            sent.Add(prompt.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString()!);
            next.Reply(prompt, """{"stopReason":"end_turn"}""");
        }
        Assert.Equal(expected, string.Join(' ', sent));
        await resumed.WaitAsync(CopilotAcpAdapterTests.HangGuard);
        await successor.DrainAsync();
        Assert.True(await next.Silent()); // nothing twice, and never the turn the dead keeper was running
        var (was, after) = (host.Outcome(b)!.Value.Receipt, host.Outcome(c)!.Value.Receipt);
        // One that may have been written says so, for good; the others went through (admitted, or processed once the turn's end is persisted).
        if (died is "marked" or "write-failed" or "written") { Assert.Equal(new Receipt(S.Queued, true, "unknown:written-unconfirmed"), was); }
        else { Assert.True(was is { Reconciling: false, State: S.ProviderAdmitted or S.Processed }, $"{was}"); }
        Assert.True(after is { Reconciling: false, State: S.ProviderAdmitted or S.Processed }, $"{after}");
    }

    // The mark is on disk before the write: another connection to the store already reads the row as written while the prompt's line is
    // still on its way out. A keeper that cannot commit the mark (its store is gone) writes nothing, and the row stays held, unwritten.
    [Fact]
    public async Task The_written_mark_is_committed_before_a_prompts_first_byte_and_without_it_nothing_is_written()
    {
        using var host = Store();
        var (a, b) = (Admit(host, P("a")), Admit(host, P("b")));
        var (agent, adapter, _, keeper) = await Acp();
        bool? atWrite = null;
        agent.OnPrompt = () => atWrite = host.Submission(a)!.Written;
        await keeper.DispatchAsync(a);
        var running = await agent.Next();
        Assert.Equal((true, KeeperState.Admitted), (atWrite, host.Submission(a)!.State));

        var held = keeper.DispatchAsync(b);
        await WaitUntil(() => adapter.Running?.Held == 1);
        Assert.Equal(new KeeperSubmission(1, KeeperState.Submitting, null, Written: false), host.Submission(b));
        keeper.Dispose();
        agent.Reply(running, """{"stopReason":"end_turn"}""");
        await Assert.ThrowsAnyAsync<ObjectDisposedException>(() => held.WaitAsync(CopilotAcpAdapterTests.HangGuard));
        Assert.True(await agent.Silent());
        Assert.Equal(new KeeperSubmission(1, KeeperState.Submitting, null, Written: false), host.Submission(b));
    }

    // Keepers that keep dying on the same held prompt cannot loop: it is put back once, saying so on its receipt, and then held
    // visibly, in custody and never sent, while the mail after it still goes. The no-effect tries are not spent on a keeper's death.
    [Fact]
    public async Task A_prompt_held_by_one_dying_keeper_after_another_is_put_back_once_then_held_and_strands_nothing()
    {
        using var host = Store();
        var (a, d) = (Admit(host, E()), Admit(host, E()));
        foreach (var (attempt, reason) in new[] { (1, "resent:held-unwritten 1/1"), (2, "held: resent-exhausted: held-unwritten") })
        {
            var o = host.Outcome(a)!.Value;
            Assert.Null(host.Transition(a, o.Revision, o.Receipt.Uncertain(InboxHost.Dispatching)));
            Assert.Null(host.BeginSubmit(a, attempt, InboxHost.Dispatching, held: true)); // the keeper dies holding it
            var store = Store();
            using var successor = new InboxHost(store, "acct", new KeeperJournal(store, runtime), () => now, "ls");
            await successor.StartAsync();
            Assert.Equal((new Receipt(S.Queued, false, reason), KeeperState.NotSubmitted), (host.Outcome(a)!.Value.Receipt, host.Submission(a)!.State));
        }
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        Assert.Equal([d], runtime.Order);
    }

    // Q2 #8088 P1: steered mail is marked written before its first byte, as a prompt is. A keeper killed with the steer's answer outstanding
    // leaves the row marked, so its successor reconciles it as possibly written and never sends it again.
    [Fact]
    public async Task A_killed_keepers_successor_never_resends_mail_it_steered()
    {
        using var host = Store();
        var (a, b) = (Admit(host, P("a")), Admit(host, P("b", MessageClass.Urgent)));
        var (agent, _, _, keeper) = await Acp(steering: true);
        Assert.Equal(S.ProviderAdmitted, (await keeper.DispatchAsync(a)).Receipt!.State);
        await agent.Next();
        var steered = keeper.DispatchAsync(b);
        Assert.Equal("_session/steering", (await agent.Next()).GetProperty("method").GetString());
        keeper.Dispose(); // the keeper dies with the steer's answer outstanding

        var next = new CopilotAcpAdapterTests.FakeAgent();
        using var successor = Drain(Store(), runtime: new CopilotAcpAdapter(new AcpClient(next), @"C:\work"))!;
        var resumed = successor.StartAsync();
        await Ready(next);
        await resumed.WaitAsync(CopilotAcpAdapterTests.HangGuard);
        await successor.DrainAsync();
        Assert.True(await next.Silent());
        Assert.Equal(new Receipt(S.Queued, true, "unknown:written-unconfirmed"), host.Outcome(b)!.Value.Receipt);
        _ = steered.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    // Q2 #8088 P1: steered mail stays provider-admitted (never claimed ingested or processed), but once its turn ends the durable receipt says
    // it settled, so an app update is no longer held by it.
    [Fact]
    public async Task Steered_mail_stops_holding_an_update_once_its_turn_ends_and_is_never_claimed_processed()
    {
        using var host = Store();
        var (request, nonce, session) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("D"));
        Assert.Null(host.BeginLaunch(request, nonce));
        Assert.Null(host.Register(request, nonce, "keeper-a"));
        Assert.Null(host.NameSession(request, "keeper-a", session));
        var (a, b) = (Admit(host, P("a", session: session)), Admit(host, P("b", MessageClass.Urgent, session)));
        var (agent, adapter, _, keeper) = await Acp(steering: true, session);
        Assert.Equal(S.ProviderAdmitted, (await keeper.DispatchAsync(a)).Receipt!.State);
        var running = await agent.Next();
        var steered = keeper.DispatchAsync(b);
        agent.Reply(await agent.Next(), """{"outcome":"injected"}""");
        Assert.Equal(S.ProviderAdmitted, (await steered).Receipt!.State);
        Assert.Equal(session, host.SuspendAll([(request, "keeper-a")]).Busy);
        agent.Reply(running, """{"stopReason":"end_turn"}""");
        await WaitUntil(() => adapter.Running is null);
        Assert.True(await keeper.ReconcileAsync());
        Assert.Equal(new Receipt(S.ProviderAdmitted, false, InboxHost.SteerSettled), host.Outcome(b)!.Value.Receipt);
        Assert.Null(host.SuspendAll([(request, "keeper-a")]).Busy);
        keeper.Dispose();
    }

    // #8088 Gq9i3: a steer whose admission receipt was never written (the keeper failed after the call) reads steer-settled when it is first
    // reconciled after its turn ended, straight from its claim.
    [Fact]
    public async Task A_steer_reconciled_from_its_claim_once_its_turn_ended_is_settled()
    {
        using var host = Store();
        var (a, b) = (Admit(host, P("a")), Admit(host, P("b", MessageClass.Urgent)));
        var (agent, adapter, _, keeper) = await Acp(steering: true);
        Assert.Equal(S.ProviderAdmitted, (await keeper.DispatchAsync(a)).Receipt!.State);
        var running = await agent.Next();
        keeper.Fault = p => { if (p == "after-call") { throw new IOException("store backpressure"); } };
        var steered = keeper.DispatchAsync(b);
        agent.Reply(await agent.Next(), """{"outcome":"injected"}""");
        await Assert.ThrowsAsync<IOException>(() => steered);
        keeper.Fault = null;
        agent.Reply(running, """{"stopReason":"end_turn"}""");
        await WaitUntil(() => adapter.Running is null);
        Assert.True(await keeper.ReconcileAsync());
        Assert.Equal(new Receipt(S.ProviderAdmitted, false, InboxHost.SteerSettled), host.Outcome(b)!.Value.Receipt);
        keeper.Dispose();
    }

    // A keeper's stack over the real ACP adapter and an in-memory agent, negotiated; its host does not dispatch at start.
    async Task<(CopilotAcpAdapterTests.FakeAgent Agent, CopilotAcpAdapter Adapter, KeeperJournal Journal, InboxHost Keeper)> Acp(bool steering = false, string session = "ls")
    {
        var agent = new CopilotAcpAdapterTests.FakeAgent();
        var adapter = new CopilotAcpAdapter(new AcpClient(agent), @"C:\work");
        var store = Store();
        var journal = new KeeperJournal(store, adapter);
        var keeper = new InboxHost(store, "acct", journal, () => now, session);
        var start = keeper.StartAsync();
        await Ready(agent, steering);
        await start;
        return (agent, adapter, journal, keeper);
    }

    // A prompt as ACP takes it (next turn), addressed to whichever runtime holds the session, as a resumed session's mail is.
    Envelope P(string text, MessageClass cls = MessageClass.Normal, string session = "ls")
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return Envelope.Create(new(1, Guid.NewGuid(), "acct", new(session, AddressMode.SuccessorAllowed, null), stream, 1, ++seq, Verb.Append, cls,
            Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, now, null, "c", null, null),
            new(OriginKind.Agent, "pc", "s1"));
    }

    // The agent's side of the adapter's negotiation: initialize, then session/new.
    static async Task Ready(CopilotAcpAdapterTests.FakeAgent agent, bool steering = false)
    {
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{},"authMethods":[]""" + (steering ? ""","_meta":{"steering":{"supported":true}}}""" : "}"));
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1"}""");
    }

    // A keeper whose start could not negotiate reconciles its retained claims on a later pass, without being recreated and without a resend:
    // the journal-admitted claim settles forward, and the claim the journal proves was never sent is delivered once.
    [Fact]
    public async Task Retained_claims_are_reconciled_once_a_failed_startup_negotiation_recovers()
    {
        using var host = Store();
        var (admitted, absent) = (Admit(host, E()), Admit(host, E()));
        foreach (var id in new[] { admitted, absent })
        {
            var o = host.Outcome(id)!.Value;
            Assert.Null(host.Transition(id, o.Revision, o.Receipt.Uncertain(InboxHost.Dispatching)));
        }
        Assert.Null(host.BeginSubmit(admitted, 1, InboxHost.Dispatching));
        Assert.Null(host.EndSubmit(admitted, 1, new(Outcome.Admitted, "native-1"))); // the previous keeper's call was admitted; its receipt never settled

        runtime.FailNegotiations = 2; // the host's start and the keeper's first pass
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        Assert.All(new[] { admitted, absent }, id => Assert.True(host.Outcome(id)!.Value.Receipt.Reconciling));
        Assert.Empty(runtime.Order);

        await drain.DrainAsync();
        Assert.Equal((S.ProviderAdmitted, false), (host.Outcome(admitted)!.Value.Receipt.State, host.Outcome(admitted)!.Value.Receipt.Reconciling));
        Assert.Equal(S.ProviderAdmitted, host.Outcome(absent)!.Value.Receipt.State);
        await drain.DrainAsync();
        Assert.Equal([absent], runtime.Order);
    }

    // A runtime query that fails during reconciliation is asked again on a later pass: the never-arrived attempt is then proven and sent once.
    [Fact]
    public async Task A_retained_claim_whose_runtime_query_failed_is_reconciled_on_a_later_pass()
    {
        using var host = Store();
        var id = Admit(host, E());
        var o = host.Outcome(id)!.Value;
        Assert.Null(host.Transition(id, o.Revision, o.Receipt.Uncertain(InboxHost.Dispatching)));
        Assert.Null(host.BeginSubmit(id, 1, InboxHost.Dispatching)); // the previous keeper died mid-call: only the runtime can say it never arrived

        (runtime.Query, runtime.FailQueries) = (true, 2); // the host's start and the keeper's first pass
        using var drain = Drain(Store())!;
        await drain.StartAsync();
        Assert.True(host.Outcome(id)!.Value.Receipt.Reconciling);
        Assert.Empty(runtime.Order);

        await drain.DrainAsync();
        Assert.Equal(S.ProviderAdmitted, host.Outcome(id)!.Value.Receipt.State);
        Assert.Equal([id], runtime.Order);
    }

    // #7218 gpt F1: a running keeper persists what its live runtime proves for an operation it admitted (ingestion, then the turn's end) into
    // the durable receipt, so a reply settles and its body is released. Copilot's runtime answers only for its own lifetime: no durable query
    // is declared, nothing is resent, and admission alone is never delivered.
    [Fact]
    public async Task A_running_keeper_persists_its_runtimes_ingestion_and_completion_and_releases_the_body()
    {
        using var drain = Drain(Store(), runtime: live)!;
        await drain.StartAsync(); // an empty store: start reconciles nothing
        using var replies = Store();
        Assert.Null(replies.SetOwner("ls", InputOwner.Legacy, InputOwner.Inbox));
        var reply = new InboxReplies("acct", () => replies, _ => { }, () => now);
        var request = new AgentBridge.Protocol.ReplyRequest { Id = "ls", Request = Guid.NewGuid().ToString(), Text = "hello" };
        Assert.Equal(AgentBridge.Protocol.AnswerOutcome.Queued, (await reply.ReplyAsync(request, null, default)).Outcome);
        var id = Guid.Parse(request.Request);

        await drain.DrainAsync();
        Assert.Equal(S.ProviderAdmitted, replies.Outcome(id)!.Value.Receipt.State);
        Assert.Equal(new AgentBridge.Protocol.ReplyResult(AgentBridge.Protocol.AnswerOutcome.Queued, "inbox:provider-admitted"), await reply.ReplyAsync(request, null, default));

        live.Progress[id] = S.RuntimeIngested;
        await drain.DrainAsync();
        Assert.Equal(S.RuntimeIngested, replies.Outcome(id)!.Value.Receipt.State);
        Assert.Equal(AgentBridge.Protocol.AnswerOutcome.Delivered, (await reply.ReplyAsync(request, null, default)).Outcome);
        Assert.NotNull(replies.Load(id));

        live.Progress[id] = S.Processed;
        await drain.DrainAsync();
        Assert.Equal(S.Processed, replies.Outcome(id)!.Value.Receipt.State);
        Assert.Null(replies.Load(id)); // terminal: the body is released
        Assert.Equal(1, live.Sends);
    }

    // #8442: a turn its own idle settled without the prompt response stays runtime-ingested (never claimed processed) but is final: the
    // durable receipt says idle-settled, its body is released and it no longer counts as live.
    [Theory, InlineData(false), InlineData(true)]
    public async Task An_idle_settled_turn_is_final_and_releases_its_body(bool ingestedFirst)
    {
        using var drain = Drain(Store(), runtime: live)!;
        await drain.StartAsync();
        using var replies = Store();
        Assert.Null(replies.SetOwner("ls", InputOwner.Legacy, InputOwner.Inbox));
        var reply = new InboxReplies("acct", () => replies, _ => { }, () => now);
        var request = new AgentBridge.Protocol.ReplyRequest { Id = "ls", Request = Guid.NewGuid().ToString(), Text = "hello" };
        Assert.Equal(AgentBridge.Protocol.AnswerOutcome.Queued, (await reply.ReplyAsync(request, null, default)).Outcome);
        var id = Guid.Parse(request.Request);
        await drain.DrainAsync();
        if (ingestedFirst)
        {
            live.Progress[id] = S.RuntimeIngested;
            await drain.DrainAsync();
            Assert.Equal(new Receipt(S.RuntimeIngested), replies.Outcome(id)!.Value.Receipt);
        }
        (live.Progress[id], live.Reasons[id]) = (S.RuntimeIngested, Receipt.IdleSettled);
        await drain.DrainAsync();
        Assert.Equal(new Receipt(S.RuntimeIngested, false, Receipt.IdleSettled), replies.Outcome(id)!.Value.Receipt);
        Assert.True(replies.Outcome(id)!.Value.Receipt.IsTerminal);
        Assert.Null(replies.Load(id));
        Assert.Equal(1, live.Sends);
    }

    // Evidence counts only from the runtime that admitted the operation, for that turn: a replacement runtime (another keeper incarnation) or a
    // different turn proves nothing, and the receipt stays admitted.
    [Theory]
    [InlineData("other-turn")]
    [InlineData("another-runtime")]
    public async Task Runtime_evidence_counts_only_for_the_turn_this_runtime_admitted(string which)
    {
        using var host = Store();
        var id = Admit(host, E());
        var drain = Drain(Store(), runtime: live)!;
        await drain.StartAsync();
        Assert.Equal(S.ProviderAdmitted, host.Outcome(id)!.Value.Receipt.State);
        if (which == "other-turn")
        {
            (live.Turn, live.Progress[id]) = ("turn-other", S.Processed);
            await drain.DrainAsync();
            drain.Dispose();
        }
        else
        {
            drain.Dispose();
            var other = new LiveRuntime();
            other.Progress[id] = S.Processed;
            using var again = Drain(Store(), runtime: other)!;
            await again.StartAsync();
            await again.DrainAsync();
        }
        Assert.Equal(S.ProviderAdmitted, host.Outcome(id)!.Value.Receipt.State);
    }

    // #10374: a keeper restart (an update) ends the runtime that admitted a prompt, and that turn with it. Its replacement never admitted the
    // prompt, so the receipt stayed live for good, and an update's hold counted the session in a turn on every try.
    [Theory]
    [InlineData(S.ProviderAdmitted)]
    [InlineData(S.RuntimeIngested)]
    public async Task A_turn_whose_runtime_ended_is_final_and_no_longer_holds_an_update(S state)
    {
        var (session, request, nonce) = (Guid.NewGuid().ToString("D"), Guid.NewGuid(), Guid.NewGuid());
        using var host = Store();
        Assert.Null(host.BeginLaunch(request, nonce));
        Assert.Null(host.Register(request, nonce, "keeper"));
        Assert.Null(host.NameSession(request, "keeper", session));
        var id = Admit(host, E(session));
        var drain = Drain(Store(), session, live)!;
        await drain.StartAsync();
        live.Progress[id] = state;
        await drain.DrainAsync();
        await drain.DrainAsync();
        Assert.Equal((state, false), host.Outcome(id)!.Value.Receipt is var open ? (open.State, open.IsTerminal) : default); // the live turn stays open
        Assert.NotEmpty(host.SuspendIdle([(request, "keeper")]).Busy);
        drain.Dispose();

        using var again = Drain(Store(), session, new LiveRuntime())!;
        await again.StartAsync();
        await again.DrainAsync();
        Assert.Equal(new Receipt(state, false, Receipt.RuntimeGone), host.Outcome(id)!.Value.Receipt);
        Assert.Empty(host.SuspendIdle([(request, "keeper")]).Busy);
    }

    // #10374: a turn that failed before its input was ingested stayed provider-admitted and live for good, the same deaf hold.
    [Fact]
    public async Task A_turn_that_ended_before_ingestion_is_final_and_no_longer_holds_an_update()
    {
        var (session, request, nonce) = (Guid.NewGuid().ToString("D"), Guid.NewGuid(), Guid.NewGuid());
        using var host = Store();
        Assert.Null(host.BeginLaunch(request, nonce));
        Assert.Null(host.Register(request, nonce, "keeper"));
        Assert.Null(host.NameSession(request, "keeper", session));
        var id = Admit(host, E(session));
        using var drain = Drain(Store(), session, live)!;
        await drain.StartAsync();
        (live.Progress[id], live.Reasons[id]) = (S.ProviderAdmitted, Receipt.TurnSettled);
        await drain.DrainAsync();
        await drain.DrainAsync();
        Assert.Equal(new Receipt(S.ProviderAdmitted, false, Receipt.TurnSettled), host.Outcome(id)!.Value.Receipt);
        Assert.Empty(host.SuspendIdle([(request, "keeper")]).Busy);
    }

    // Self-review: the runtime's terminal evidence is asked again until the receipt holds it; a pass whose persist failed (store backpressure)
    // must find it once more, never fall back to admission for good.
    [Fact]
    public async Task Terminal_runtime_evidence_is_answered_again_until_the_receipt_holds_it()
    {
        var store = Store();
        var id = Admit(store, E());
        var keeper = new KeeperJournal(store, live);
        using var host = new InboxHost(store, "acct", keeper, () => now, "ls");
        await host.StartAsync();
        Assert.Equal(S.ProviderAdmitted, (await host.DispatchAsync(id)).Receipt!.State);

        live.Progress[id] = S.Processed;
        Assert.Equal(S.Processed, (await keeper.QueryOutcomeAsync(id, default)).State); // as if persisting it then failed
        Assert.Equal(S.Processed, (await keeper.QueryOutcomeAsync(id, default)).State);
    }

    // Self-review: ACP holds the next prompt's admission until the running turn ends, so a pass waits on it. A wake meanwhile still persists
    // the running turn's progress; the held send is not resent and stays the pass's own.
    [Fact]
    public async Task Progress_is_persisted_while_a_pass_waits_on_the_next_prompts_admission()
    {
        using var host = Store();
        var (a, b) = (Admit(host, E()), Admit(host, E()));
        live.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var drain = Drain(Store(), runtime: live)!;
        var started = drain.StartAsync();
        await WaitUntil(() => live.Sends == 2);
        Assert.Equal(S.ProviderAdmitted, host.Outcome(a)!.Value.Receipt.State);

        live.Progress[a] = S.Processed;
        await drain.DrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(S.Processed, host.Outcome(a)!.Value.Receipt.State);
        Assert.False(started.IsCompleted);

        live.Hold.SetResult(new(Outcome.Admitted, live.Turn, State: S.ProviderAdmitted));
        await started.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((S.ProviderAdmitted, 2), (host.Outcome(b)!.Value.Receipt.State, live.Sends));
    }

    // Self-review: a reconciliation and a dispatch never act on one operation at once. While a pass reconciles a claim, a dispatch of it
    // sends nothing; the reconciliation's proof then clears it, and the next dispatch sends it once.
    [Fact]
    public async Task A_dispatch_during_a_reconciliation_of_the_same_operation_sends_nothing()
    {
        var store = Store();
        var id = Admit(store, E());
        Assert.Null(store.Transition(id, store.Outcome(id)!.Value.Revision, store.Outcome(id)!.Value.Receipt.Uncertain(InboxHost.Dispatching)));
        (runtime.Query, runtime.FailQueries) = (true, 1); // the start's query fails, so the claim waits for a pass
        using var host = new InboxHost(store, "acct", runtime, () => now, "ls");
        await host.StartAsync();
        var sentDuring = -1;
        host.Fault = point => { if (point == "reconcile-owned") { host.DispatchAsync(id).GetAwaiter().GetResult(); sentDuring = runtime.Sends(id); } };
        await host.ReconcileAsync();
        host.Fault = null;
        Assert.Equal(0, sentDuring);
        Assert.Equal((S.Queued, false), (store.Outcome(id)!.Value.Receipt.State, store.Outcome(id)!.Value.Receipt.Reconciling));
        await host.DispatchAsync(id);
        Assert.Equal(1, runtime.Sends(id));
    }

    // Self-review: the keeper's handle opens the drain's host without a dispatch pass, so a pass waiting on an admission never holds back the
    // wakes and the timer that persist progress; KeeperServe's own first pass dispatches.
    [Fact]
    public async Task The_keepers_start_opens_the_host_and_dispatches_nothing()
    {
        using var host = Store();
        Admit(host, E());
        using var drain = Drain(Store(), runtime: live)!;
        await KeeperDrainHandle.Of(drain, TimeSpan.FromHours(1)).Start(default);
        Assert.Equal((HostPhase.Running, 0), (drain.Phase, live.Sends));
    }

    // Self-review: the timer alone (no wakes: a lost host connection) keeps persisting progress while its own pass waits on an admission.
    [Fact]
    public async Task The_timer_persists_progress_while_its_own_pass_waits_on_an_admission()
    {
        using var host = Store();
        var a = Admit(host, E());
        Admit(host, E());
        live.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var drain = Drain(Store(), runtime: live)!;
        await drain.OpenAsync();
        using var stop = new CancellationTokenSource();
        var timer = drain.RunAsync(TimeSpan.FromMilliseconds(20), stop.Token);
        await WaitUntil(() => live.Sends == 2);

        live.Progress[a] = S.Processed;
        await WaitUntil(() => host.Outcome(a)!.Value.Receipt.State == S.Processed);
        stop.Cancel();
        live.Hold.SetResult(new(Outcome.Admitted, live.Turn, State: S.ProviderAdmitted));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => timer.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // #9018: a cancel that lands between the timer's delay and its next tick ends it the same way as one during the delay, not with a
    // normal return. An already-cancelled token is that window, held open.
    [Fact]
    public async Task The_timer_ends_cancelled_even_when_the_cancel_lands_between_ticks()
    {
        using var host = Store();
        Admit(host, E());
        using var drain = Drain(Store(), runtime: live)!;
        await drain.OpenAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drain.RunAsync(TimeSpan.FromMilliseconds(20), new CancellationToken(true)));
        Assert.Equal(0, live.Sends);
    }

    // Self-review: the runtime admitted it but the journal could not record that (store backpressure): the receipt is uncertain, and this
    // runtime's own evidence for the operation still settles it, with nothing resent.
    [Fact]
    public async Task An_admission_the_journal_could_not_record_is_still_settled_by_this_runtimes_evidence()
    {
        var store = Store();
        var id = Admit(store, E());
        var keeper = new KeeperJournal(store, live) { Fault = point => { if (point == "after-call") { throw new IOException("store backpressure"); } } };
        using var host = new InboxHost(store, "acct", keeper, () => now, "ls");
        await host.StartAsync();
        Assert.True((await host.DispatchAsync(id)).Receipt!.Reconciling);
        keeper.Fault = null;

        live.Progress[id] = S.Processed;
        await host.ReconcileAsync();
        Assert.Equal(S.Processed, store.Outcome(id)!.Value.Receipt.State);
        Assert.Equal(1, live.Sends);
    }

    static async Task WaitUntil(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) { await Task.Delay(20); }
        Assert.True(done());
    }

    readonly LiveRuntime live = new();

    // Like Copilot over ACP: admission on the prompt write, then the adapter-lifetime, ID-correlated progress of that turn; no durable query.
    sealed class LiveRuntime : IInboxAdapter
    {
        public readonly Dictionary<Guid, S> Progress = [];
        public readonly Dictionary<Guid, string> Reasons = [];
        readonly HashSet<Guid> took = [];
        public string Turn = "turn-1";
        public int Sends;
        // The second send waits for it, as ACP holds a prompt until the running turn ends.
        public TaskCompletionSource<AdapterResult>? Hold;
        public Task<Negotiation> NegotiateAsync(CancellationToken ct) => Task.FromResult(new Negotiation(new(Enum.GetValues<Cap>().ToDictionary(c => c,
            c => c == Cap.DurableIngestionQuery ? new Capability(Support.Unsupported, "adapter-lifetime-only") : Capability.Supported), 256 * 1024), E1, new(null, new HashSet<Guid>())));
        public Task<AdapterResult> SendAsync(Envelope e, CancellationToken ct)
        {
            Sends++; took.Add(e.Fields.OperationId);
            return Sends > 1 && Hold is { } hold ? hold.Task : Task.FromResult(new AdapterResult(Outcome.Admitted, Turn, State: S.ProviderAdmitted));
        }
        public Task<AdapterResult> QueryOutcomeAsync(Guid id, CancellationToken ct) => Task.FromResult(!took.Contains(id) && !Progress.ContainsKey(id)
            ? new AdapterResult(Outcome.Unknown, Reason: "unknown-operation") : new AdapterResult(Outcome.Evidence, Turn, Reasons.GetValueOrDefault(id), State: Progress.GetValueOrDefault(id, S.ProviderAdmitted)));
        public Task<AdapterResult> SteerAsync(Envelope e, CancellationToken ct) => throw new NotSupportedException();
        public Task<AdapterResult> CancelAsync(Guid id, Guid epoch, string turn, long revision, CancelScope scope, CancellationToken ct) => throw new NotSupportedException();
        public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope e, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, CancellationToken ct) => throw new NotSupportedException();
        public Task QuiesceAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => Task.CompletedTask;
    }

    sealed class Runtime : IInboxAdapter
    {
        readonly Dictionary<Guid, int> sends = [];
        public readonly List<Guid> Order = [];
        public TaskCompletionSource<AdapterResult>? Hold;
        public readonly HashSet<Guid> RefuseOnce = [];
        public readonly HashSet<Guid> Refuse = [];
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int FailNegotiations;
        public bool Query;
        public bool Boundary = true; // off: next-eligible-boundary unsupported, as ACP declares it
        public int FailQueries;
        public int Sends(Guid id) { lock (sends) { return sends.GetValueOrDefault(id); } }
        public readonly HashSet<Guid> Open = [];
        public readonly List<Guid> Answered = [];
        public Task<Negotiation> NegotiateAsync(CancellationToken ct) => Interlocked.Decrement(ref FailNegotiations) >= 0
            ? Task.FromException<Negotiation>(new IOException("runtime not ready"))
            : Task.FromResult(new Negotiation(new(Enum.GetValues<Cap>()
            .Where(c => (Query || c != Cap.DurableIngestionQuery) && (Boundary || c != Cap.NextEligibleBoundary)).ToDictionary(c => c, _ => Capability.Supported), 256 * 1024), E1, new("t1", new HashSet<Guid>(Open))));
        public Task<AdapterResult> SendAsync(Envelope e, CancellationToken ct)
        {
            lock (sends) { sends[e.Fields.OperationId] = sends.GetValueOrDefault(e.Fields.OperationId) + 1; Order.Add(e.Fields.OperationId); }
            Started.TrySetResult();
            if (Refuse.Contains(e.Fields.OperationId) || RefuseOnce.Remove(e.Fields.OperationId)) { return Task.FromResult(new AdapterResult(Outcome.Refused, Reason: "busy", ProvenNoEffect: true)); }
            var held = Hold;
            if (held is not null) { Hold = null; return held.Task; }
            return Task.FromResult(new AdapterResult(Outcome.Admitted, "native"));
        }
        // With Query on, the runtime proves an operation it never took (after FailQueries failures), and nothing it took is in this fake.
        public Task<AdapterResult> QueryOutcomeAsync(Guid id, CancellationToken ct) => !Query ? Task.FromResult(new AdapterResult(Outcome.Unknown))
            : Interlocked.Decrement(ref FailQueries) >= 0 ? Task.FromException<AdapterResult>(new IOException("runtime query failed"))
            : Task.FromResult(Sends(id) == 0 ? new AdapterResult(Outcome.Evidence, ProvenNoEffect: true) : new AdapterResult(Outcome.Unknown));
        public Task<AdapterResult> SteerAsync(Envelope e, CancellationToken ct) => throw new NotSupportedException();
        public Task<AdapterResult> CancelAsync(Guid id, Guid epoch, string turn, long revision, CancelScope scope, CancellationToken ct)
        {
            lock (sends) { Cancels.Add(id); }
            return Task.FromResult(CancelResult);
        }
        public readonly List<Guid> Cancels = [];
        public AdapterResult CancelResult = new(Outcome.Cancelled, "t1", "cancelled");
        public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope e, CancellationToken ct)
        {
            lock (sends) { Answered.Add(e.Fields.OperationId); }
            if (Refuse.Contains(e.Fields.OperationId)) { return Task.FromResult(new AdapterResult(Outcome.Refused, Reason: "busy", ProvenNoEffect: true)); }
            return Task.FromResult(new AdapterResult(Outcome.Answered, "accept", State: S.ProviderAdmitted));
        }
        public IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, CancellationToken ct) => throw new NotSupportedException();
        public Task QuiesceAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => Task.CompletedTask;
    }
}
