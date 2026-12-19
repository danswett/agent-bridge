using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Host;
using AgentBridge.Inbox.Store;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// e fake-host restart (§3, §7.5), messages only; launch-once across restart is cut f. The fake adapter stands in for a surviving keeper/runtime.
public sealed class InboxHostTests : IDisposable
{
    static readonly Guid E1 = Guid.NewGuid();
    readonly string root = Path.Combine(AppContext.BaseDirectory, "inbox-host-tests", Guid.NewGuid().ToString("N"));
    readonly Guid stream = Guid.NewGuid();
    readonly FakeRuntime runtime = new();
    DateTimeOffset now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    InboxHost Host() => new(OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now)
        : InboxStore.Open(root, "acct", () => now, (key, _) => key), "acct", runtime, () => now);

    Envelope E(long seq, Guid? epoch = null)
    {
        var bytes = Encoding.UTF8.GetBytes("hi " + seq);
        return Envelope.Create(new(1, Guid.NewGuid(), "acct", new("ls", AddressMode.Exact, epoch ?? E1), stream, 1, seq, Verb.Append, MessageClass.Normal,
            Schedule.NextEligibleBoundary, null, null, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, now, null, "c", null, null),
            new(OriginKind.Agent, "pc", "s1"));
    }

    // Every committed receipt revision has exactly its history and outbox row; nothing half-written survives a crash.
    static void AssertAtomic(InboxStore s, Guid id)
    {
        var revisions = s.Outbox(0).Where(o => o.Op == id).Select(o => o.Revision).ToList();
        Assert.Equal(Enumerable.Range(1, (int)s.Outcome(id)!.Value.Revision).Select(i => (long)i), revisions);
        Assert.Equal(revisions.Count, s.History(id).Count);
    }

    [Theory]
    [InlineData("before-claim", false, S.ProviderAdmitted, false, 1)]
    [InlineData("before-claim", true, S.ProviderAdmitted, false, 1)]
    [InlineData("store:after-receipt", false, S.ProviderAdmitted, false, 1)]
    [InlineData("after-claim", false, S.Queued, true, 0)]
    [InlineData("after-claim", true, S.ProviderAdmitted, false, 1)]
    [InlineData("after-call", false, S.Queued, true, 1)]
    [InlineData("after-call", true, S.RuntimeIngested, false, 1)]
    public async Task A_host_crashing_mid_send_reattaches_without_a_duplicate_delivery(string point, bool query, S final, bool reconciling, int sends)
    {
        runtime.Query = query;
        var (a, b) = (E(1), E(2));
        var (ida, idb) = (a.Fields.OperationId, b.Fields.OperationId);
        using (var host = Host())
        {
            await host.StartAsync();
            Assert.All(new[] { a, b }, e => Assert.Equal(S.Queued, host.Admit(e).Receipt!.State));
            if (point.StartsWith("store:")) { host.Store.Fault = p => { if (p == point[6..]) { throw new IOException("crash"); } }; }
            else { host.Fault = p => { if (p == point) { throw new IOException("crash"); } }; }
            await Assert.ThrowsAsync<IOException>(() => host.DispatchAsync(ida));
        } // dispose without completing: the crash
        using (var host = Host())
        {
            await host.StartAsync();
            var r = host.Query(ida);
            Assert.Equal((final, reconciling, sends), (r.Receipt!.State, r.Receipt.Reconciling, runtime.Sends(ida)));
            if (reconciling) { Assert.Equal(InboxHost.PossibleEffect, r.Receipt.Reason); }
            Assert.Equal((S.ProviderAdmitted, 1), (host.Query(idb).Receipt!.State, runtime.Sends(idb)));
            await host.DispatchAsync(ida);
            await host.DispatchAsync(idb);
            Assert.Equal(host.Admit(a).Receipt, host.Query(ida).Receipt); // same ID retry: retained evidence, no new operation
            AssertAtomic(host.Store, ida);
            AssertAtomic(host.Store, idb);
        }
        using (var host = Host()) { await host.StartAsync(); } // a further restart changes nothing
        Assert.Equal((sends, 1), (runtime.Sends(ida), runtime.Sends(idb)));
    }

    [Fact]
    public async Task Senders_get_truthful_pending_outside_running_and_overdue_after_the_window()
    {
        var (a, b) = (E(1), E(2));
        using var host = Host();
        var starting = host.Admit(a);
        Assert.Equal((null, InboxHost.Updating, InboxHost.MaxRestartWindow), (starting.Receipt, starting.Pending, starting.RetryAfter));
        now += InboxHost.MaxRestartWindow;
        Assert.Equal((null, InboxHost.Overdue), (host.Admit(a).Receipt, host.Admit(a).Pending));
        await host.StartAsync();
        Assert.Equal((S.Queued, (string?)null), (host.Admit(a).Receipt!.State, host.Admit(a).Pending));
        var unbound = Envelope.Create(E(3).Fields with { Destination = new("ls", AddressMode.Exact, null) }, a.Origin);
        Assert.Equal(((Receipt?)null, "runtime-epoch-required"), (host.Admit(unbound).Receipt, host.Admit(unbound).Refused));
        host.Quiesce();
        Assert.Equal((null, InboxHost.Updating), (host.Admit(b).Receipt, host.Admit(b).Pending));
        var retry = host.Admit(a); // an accepted ID keeps its evidence and is told why it waits
        Assert.Equal((S.Queued, InboxHost.Updating), (retry.Receipt!.State, retry.Pending));
        Assert.Equal(S.Queued, (await host.DispatchAsync(a.Fields.OperationId)).Receipt!.State);
        Assert.Equal(0, runtime.Sends(a.Fields.OperationId));
    }

    // §7.3: a Quiesce racing admission never returns before new custody commits; one landing before a startup claim stops that handoff.
    [Fact]
    public async Task Quiesce_fences_new_custody_and_new_handoffs_at_their_commit()
    {
        var (b, a) = (E(1), E(2));
        using (var host = Host())
        {
            await host.StartAsync();
            Assert.Equal(S.Queued, host.Admit(b).Receipt!.State);
            var (quiescedFirst, quiesce) = (false, (Task?)null);
            host.Fault = p => { if (p == "before-admit") { quiesce = Task.Run(host.Quiesce); quiescedFirst = quiesce.Wait(300); } };
            var raced = host.Admit(a);
            await quiesce!;
            Assert.False(quiescedFirst && raced.Receipt is not null);
        }
        using (var host = Host())
        {
            host.Fault = p => { if (p == "before-claim") { host.Quiesce(); } };
            await host.StartAsync();
            var r = host.Query(b.Fields.OperationId).Receipt!;
            Assert.Equal((S.Queued, false, 0), (r.State, r.Reconciling, runtime.Sends(b.Fields.OperationId)));
        }
    }

    [Fact]
    public async Task Proven_no_effect_and_stale_fences_settle_but_uncertainty_never_does()
    {
        using var host = Host();
        await host.StartAsync();
        var (a, b, c) = (E(1), E(2, Guid.NewGuid()), E(3));
        Assert.All(new[] { a, b, c }, e => host.Admit(e));
        runtime.Next = () => new(Outcome.Refused, Reason: "busy", ProvenNoEffect: true);
        Assert.Equal((S.Queued, false, "no-effect 1/3: busy"), Tuple(await host.DispatchAsync(a.Fields.OperationId)));
        Assert.Equal((S.RejectedStale, false, "stale:runtime-epoch"), Tuple(await host.DispatchAsync(b.Fields.OperationId)));
        runtime.Next = () => throw new TimeoutException();
        Assert.Equal((S.Queued, true, "outcome-unknown:TimeoutException"), Tuple(await host.DispatchAsync(c.Fields.OperationId)));
        runtime.Next = () => new(Outcome.Admitted, "n");
        Assert.Equal((S.Queued, true, "outcome-unknown:TimeoutException"), Tuple(await host.DispatchAsync(c.Fields.OperationId)));
        Assert.Equal((S.ProviderAdmitted, false, "n"), Tuple(await host.DispatchAsync(a.Fields.OperationId)));
        Assert.Equal((2, 0, 1), (runtime.Sends(a.Fields.OperationId), runtime.Sends(b.Fields.OperationId), runtime.Sends(c.Fields.OperationId)));
    }

    static (S, bool, string?) Tuple(HostReply r) => (r.Receipt!.State, r.Receipt.Reconciling, r.Receipt.Reason);

    async Task<Guid> Queued(Envelope e)
    {
        using var host = Host();
        await host.StartAsync();
        host.Admit(e);
        return e.Fields.OperationId;
    }

    [Fact]
    public async Task Startup_owns_its_live_claim_so_neither_external_dispatch_nor_a_second_dispatcher_sends_again()
    {
        runtime.Query = true;
        var a = await Queued(E(1));
        using var host = Host();
        runtime.Hold = new();
        var external = host.DispatchAsync(a); // during Starting: must not claim, or startup would see a "foreign" claim and resend
        var start = host.StartAsync(); // its drain claims a and is held inside SendAsync
        var during = await host.DispatchAsync(a);
        Assert.Equal((S.Queued, true, InboxHost.Dispatching, InboxHost.Updating), (during.Receipt!.State, during.Receipt.Reconciling, during.Receipt.Reason, during.Pending));
        runtime.Hold.SetResult(new(Outcome.Admitted, "n"));
        await Task.WhenAll(external, start);
        Assert.Equal(InboxHost.Updating, (await external).Pending);
        Assert.Equal((S.ProviderAdmitted, 1), (host.Query(a).Receipt!.State, runtime.Sends(a)));
        var b = E(2);
        host.Admit(b);
        runtime.Hold = new();
        var first = host.DispatchAsync(b.Fields.OperationId);
        Assert.True((await host.DispatchAsync(b.Fields.OperationId)).Receipt!.Reconciling);
        await host.StartAsync();
        runtime.Hold.SetResult(new(Outcome.Admitted, "n"));
        Assert.Equal((S.ProviderAdmitted, 1), ((await first).Receipt!.State, runtime.Sends(b.Fields.OperationId)));
    }

    [Theory]
    [InlineData(false, S.ProviderAdmitted)]
    [InlineData(true, S.RuntimeIngested)]
    public async Task Restart_queries_retained_admitted_progress_forward_only(bool query, S final)
    {
        var a = E(1);
        using (var host = Host())
        {
            await host.StartAsync();
            host.Admit(a);
            Assert.Equal(S.ProviderAdmitted, (await host.DispatchAsync(a.Fields.OperationId)).Receipt!.State);
        }
        runtime.Query = query;
        using (var host = Host())
        {
            await host.StartAsync();
            Assert.Equal((final, false, 1), (host.Query(a.Fields.OperationId).Receipt!.State, host.Query(a.Fields.OperationId).Receipt!.Reconciling, runtime.Sends(a.Fields.OperationId)));
        }
    }

    [Fact]
    public async Task No_effect_retries_are_bounded_and_the_revision_limit_is_explicit_with_the_terminal_still_reachable()
    {
        using var host = Host();
        await host.StartAsync();
        var (a, b) = (E(1), E(2));
        var (ida, idb) = (a.Fields.OperationId, b.Fields.OperationId);
        host.Admit(a);
        host.Admit(b);
        runtime.Next = () => new(Outcome.Refused, Reason: "busy", ProvenNoEffect: true);
        var reasons = new List<string?>();
        for (var i = 0; i < 4; i++) { reasons.Add((await host.DispatchAsync(ida)).Receipt!.Reason); }
        Assert.Equal(["no-effect 1/3: busy", "no-effect 2/3: busy", "held: no-effect-retries-exhausted: busy", "held: no-effect-retries-exhausted: busy"], reasons);
        Assert.Equal((3, 7L), (runtime.Sends(ida), host.Query(ida).Revision));
        HostReply last = null!;
        for (var i = 0; i < 6; i++) { runtime.Append = i % 2 == 1; last = await host.DispatchAsync(idb); } // unsupported and refused, alternately
        Assert.Equal(("revision-limit", "held: revision-limit", 9L), (last.Refused, last.Receipt!.Reason, last.Revision));
        Assert.Equal((2, "held: revision-limit"), (runtime.Sends(idb), (await host.DispatchAsync(idb)).Receipt!.Reason));
        Assert.Null(host.Store.Transition(idb, 9, new Receipt(S.Queued).Move(S.Withdrawn)));
    }

    // Contract §5a: in a Working turn (t1) the keeper steers urgent mail, the owner's, and mail older than SteerAfter, naming the turn it read.
    // A steer proven to have had no effect is sent instead; an unknown one is never sent again by either door.
    [Theory]
    [InlineData("urgent", "admitted", 1, 0, S.ProviderAdmitted)]
    [InlineData("owner", "admitted", 1, 0, S.ProviderAdmitted)]
    [InlineData("old", "admitted", 1, 0, S.ProviderAdmitted)]
    [InlineData("normal", "admitted", 0, 1, S.ProviderAdmitted)]
    [InlineData("urgent", "limited", 1, 1, S.ProviderAdmitted)]
    [InlineData("owner", "stale", 1, 1, S.ProviderAdmitted)]
    [InlineData("urgent", "unknown", 1, 0, S.Queued)]
    public async Task The_keeper_steers_urgent_owner_and_old_mail_into_a_working_turn_and_sends_it_only_after_a_no_effect_steer(string kind, string steer, int steers, int sends, S final)
    {
        using var host = Host();
        await host.StartAsync();
        var e = E(1);
        e = Envelope.Create(e.Fields with { Class = kind == "urgent" ? MessageClass.Urgent : MessageClass.Normal, CreatedAt = kind == "old" ? now - InboxHost.SteerAfter : now },
            kind == "owner" ? new(OriginKind.Person, "pc", null) : e.Origin);
        runtime.SteerNext = steer switch
        {
            "limited" => () => new(Outcome.Refused, Reason: "limited", ProvenNoEffect: true),
            "stale" => () => new(Outcome.Stale, Reason: "stale:turn", ProvenNoEffect: true),
            "unknown" => () => new(Outcome.Unknown, Reason: "outcome-unknown:steer"),
            _ => runtime.SteerNext,
        };
        Assert.Equal(S.Queued, host.Admit(e).Receipt!.State);
        var r = (await host.DispatchAsync(e.Fields.OperationId)).Receipt!;
        Assert.Equal((final, final == S.Queued, steers, sends), (r.State, r.Reconciling, runtime.Steered.Count, runtime.Sends(e.Fields.OperationId)));
        Assert.All(runtime.Steered, s => Assert.Equal((e.Fields.OperationId, "t1"), s));
    }

    sealed class FakeRuntime : IInboxAdapter
    {
        readonly Dictionary<Guid, int> sends = [];
        readonly HashSet<Guid> ingested = [];
        public bool Query, Append = true;
        public TaskCompletionSource<AdapterResult>? Hold;
        public Func<AdapterResult> Next = () => new(Outcome.Admitted, "native");
        public int Sends(Guid id) => sends.GetValueOrDefault(id);
        public Task<Negotiation> NegotiateAsync(CancellationToken ct) => Task.FromResult(new Negotiation(new(Enum.GetValues<Cap>()
            .Where(c => (Query || c != Cap.DurableIngestionQuery) && (Append || c != Cap.Append)).ToDictionary(c => c, _ => Capability.Supported), 256 * 1024), E1, new("t1", new HashSet<Guid>())));
        public Task<AdapterResult> SendAsync(Envelope e, CancellationToken ct)
        {
            sends[e.Fields.OperationId] = Sends(e.Fields.OperationId) + 1;
            return Ingest(Hold?.Task ?? Task.FromResult(Next()), e.Fields.OperationId);
        }
        // A durable ingestion query: ingested once an admitted call completed in the runtime, otherwise proven absent (an in-flight call is not yet seen).
        public Task<AdapterResult> QueryOutcomeAsync(Guid id, CancellationToken ct) => Task.FromResult(ingested.Contains(id)
            ? new AdapterResult(Outcome.Evidence, State: S.RuntimeIngested) : new AdapterResult(Outcome.Evidence, ProvenNoEffect: true));
        async Task<AdapterResult> Ingest(Task<AdapterResult> call, Guid id)
        {
            var result = await call;
            if (result.Outcome == Outcome.Admitted) { ingested.Add(id); }
            return result;
        }
        public readonly List<(Guid Id, string? Turn)> Steered = [];
        public Func<AdapterResult> SteerNext = () => new(Outcome.Admitted, "t1", State: S.ProviderAdmitted);
        public Task<AdapterResult> SteerAsync(Envelope e, CancellationToken ct)
        {
            Steered.Add((e.Fields.OperationId, e.Fields.ExpectedTurnId));
            return Task.FromResult(SteerNext());
        }
        public Task<AdapterResult> CancelAsync(Guid id, Guid epoch, string turn, long revision, CancelScope scope, CancellationToken ct) => throw new NotSupportedException();
        public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope e, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, CancellationToken ct) => throw new NotSupportedException();
        public Task QuiesceAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => Task.CompletedTask;
    }
}
