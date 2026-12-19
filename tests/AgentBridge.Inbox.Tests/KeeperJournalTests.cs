using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Host;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Inbox.Store;
using Microsoft.Data.Sqlite;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// f1 keeper dedup (§7.4) under the e host: the journal turns a crash before any runtime call into proven no effect, and never resubmits an uncertain one.
public sealed class KeeperJournalTests : IDisposable
{
    static readonly Guid E1 = Guid.NewGuid();
    readonly string root = Path.Combine(AppContext.BaseDirectory, "keeper-journal-tests", Guid.NewGuid().ToString("N"));
    readonly Guid stream = Guid.NewGuid();
    readonly Runtime runtime = new();
    readonly DateTimeOffset now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    InboxStore Open() => OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key);

    (InboxHost Host, KeeperJournal Keeper) Start(IInboxAdapter? rt = null)
    {
        var store = Open();
        var keeper = new KeeperJournal(store, rt ?? runtime);
        return (new InboxHost(store, "acct", keeper, () => now), keeper);
    }

    Envelope E(long seq)
    {
        var bytes = Encoding.UTF8.GetBytes("hi " + seq);
        return Envelope.Create(new(1, Guid.NewGuid(), "acct", new("ls", AddressMode.Exact, E1), stream, 1, seq, Verb.Append, MessageClass.Normal,
            Schedule.NextEligibleBoundary, null, null, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, now, null, "c", null, null),
            new(OriginKind.Agent, "pc", "s1"));
    }

    // Host crash points (claim committed, keeper never called) and keeper crash points (journal committed, call made or not).
    [Theory]
    [InlineData("host:after-claim", false, S.ProviderAdmitted, false, 1)]
    [InlineData("keeper:after-submitting", false, S.Queued, true, 0)]
    [InlineData("keeper:after-submitting", true, S.ProviderAdmitted, false, 1)] // the runtime proves absence: one retry on the same row
    [InlineData("keeper:after-call", false, S.Queued, true, 1)]
    [InlineData("keeper:after-call", true, S.RuntimeIngested, false, 1)]
    public async Task A_crash_mid_send_is_redispatched_only_when_the_journal_proves_no_call(string point, bool query, S final, bool reconciling, int sends)
    {
        runtime.Query = query;
        var a = E(1);
        var id = a.Fields.OperationId;
        var (host, keeper) = Start();
        using (host)
        {
            await host.StartAsync();
            host.Admit(a);
            Action<string> crash = p => { if (p == point[(point.IndexOf(':') + 1)..]) { throw new IOException("crash"); } };
            if (point.StartsWith("host:")) { host.Fault = crash; await Assert.ThrowsAsync<IOException>(() => host.DispatchAsync(id)); }
            else { keeper.Fault = crash; Assert.True((await host.DispatchAsync(id)).Receipt!.Reconciling); } // the keeper died: the host sees an unknown outcome
        }
        (host, keeper) = Start();
        using (host)
        {
            await host.StartAsync();
            var r = host.Query(id).Receipt!;
            Assert.Equal((final, reconciling, sends), (r.State, r.Reconciling, runtime.Sends(id)));
            await host.DispatchAsync(id);
            Assert.Equal(sends, runtime.Sends(id));
            Assert.Equal(final == S.ProviderAdmitted ? KeeperState.Admitted : KeeperState.Submitting, host.Store.Submission(id)!.State); // a crash before its record stays uncertain
        }
    }

    [Fact]
    public async Task An_admitted_submit_replays_its_result_and_an_unknown_one_is_never_resent()
    {
        var (host, keeper) = Start();
        using var _ = host;
        await host.StartAsync();
        var (a, b) = (E(1), E(2));
        host.Admit(a);
        host.Admit(b);
        Assert.Equal((S.ProviderAdmitted, false, "native"), Tuple(await host.DispatchAsync(a.Fields.OperationId)));
        Claim(host.Store, a.Fields.OperationId, S.ProviderAdmitted); // a dispatcher that lost its result asks again: the journal answers, no second send
        Assert.Equal(new AdapterResult(Outcome.Admitted, "native"), await keeper.SendAsync(a, default));
        runtime.Next = () => throw new TimeoutException();
        Assert.Equal((S.Queued, true, "outcome-unknown:TimeoutException"), Tuple(await host.DispatchAsync(b.Fields.OperationId)));
        runtime.Next = () => new(Outcome.Admitted, "n");
        Claim(host.Store, b.Fields.OperationId, S.Queued);
        Assert.Equal(new AdapterResult(Outcome.Unknown, Reason: KeeperJournal.Submitting), await keeper.SendAsync(b, default));
        Assert.Equal(new AdapterResult(Outcome.Unknown, Reason: KeeperJournal.Submitting), await keeper.QueryOutcomeAsync(b.Fields.OperationId, default));
        var c = E(3); // a refusal without proof of no effect is no admission: it stays uncertain, never admission evidence
        host.Admit(c);
        runtime.Next = () => new(Outcome.Refused, Reason: "maybe");
        Assert.True((await host.DispatchAsync(c.Fields.OperationId)).Receipt!.Reconciling);
        Assert.Equal((KeeperState.Submitting, Outcome.Unknown), (host.Store.Submission(c.Fields.OperationId)!.State, (await keeper.QueryOutcomeAsync(c.Fields.OperationId, default)).Outcome));
        Assert.Equal((1, 1), (runtime.Sends(a.Fields.OperationId), runtime.Sends(b.Fields.OperationId)));
        (runtime.Query, runtime.QueryThrows) = (true, true); // a failing runtime query never hides the journal's admission
        await keeper.NegotiateAsync(default);
        Assert.Equal(new AdapterResult(Outcome.Evidence, "native", State: S.ProviderAdmitted), await keeper.QueryOutcomeAsync(a.Fields.OperationId, default));
        await Assert.ThrowsAsync<IOException>(() => keeper.QueryOutcomeAsync(b.Fields.OperationId, default)); // nor reads as a lasting unknown
    }

    // Headless ask_user Q2: a written answer is the runtime's admission and is journaled as one, so after a host crash before its receipt
    // settled, the restarted host's reconcile still finds it admitted rather than a lasting unknown (and never answers it again).
    [Fact]
    public async Task An_answer_whose_receipt_never_settled_is_known_admitted_after_a_restart()
    {
        var q = Guid.NewGuid();
        runtime.Open.Add(q);
        var bytes = Encoding.UTF8.GetBytes("""{"choice":"yes"}""");
        var answer = Envelope.Create(new(1, Guid.NewGuid(), "acct", new("ls", AddressMode.Exact, E1), Guid.NewGuid(), 1, 1, Verb.Answer, MessageClass.Normal,
            Schedule.NextEligibleBoundary, "t1", 0, q, "application/json", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, now, null, "c", null, null),
            new(OriginKind.Person, "pc", null));
        var id = answer.Fields.OperationId;
        var (host, _) = Start();
        using (host)
        {
            await host.StartAsync();
            host.Admit(answer);
            host.Fault = p => { if (p == "after-call") { throw new IOException("crash"); } };
            await Assert.ThrowsAsync<IOException>(() => host.DispatchAsync(id));
        }
        (host, _) = Start();
        using (host)
        {
            await host.StartAsync();
            var r = host.Query(id).Receipt!;
            Assert.Equal((S.ProviderAdmitted, false, KeeperState.Admitted, 1),
                (r.State, r.Reconciling, host.Store.Submission(id)!.State, runtime.Answers));
        }
    }

    [Fact]
    public async Task A_proven_no_effect_attempt_is_retried_on_the_same_row_and_ingested_once()
    {
        var (host, _) = Start();
        using var __ = host;
        await host.StartAsync();
        var a = E(1);
        host.Admit(a);
        runtime.Next = () => new(Outcome.Refused, Reason: "busy", ProvenNoEffect: true);
        Assert.Equal((S.Queued, false, "no-effect 1/3: busy"), Tuple(await host.DispatchAsync(a.Fields.OperationId)));
        Assert.Equal((1L, KeeperState.NotSubmitted), (host.Store.Submission(a.Fields.OperationId)!.Attempt, host.Store.Submission(a.Fields.OperationId)!.State));
        runtime.Next = () => new(Outcome.Admitted, "n");
        Assert.Equal(S.ProviderAdmitted, (await host.DispatchAsync(a.Fields.OperationId)).Receipt!.State);
        Assert.Equal((2L, KeeperState.Admitted, 2, 1), (host.Store.Submission(a.Fields.OperationId)!.Attempt, host.Store.Submission(a.Fields.OperationId)!.State,
            runtime.Sends(a.Fields.OperationId), runtime.Ingested));
    }

    // A late call (e.g. from a previous host incarnation) after its claim was marked, reconciled or settled never reaches the runtime.
    [Fact]
    public async Task A_submit_outside_the_live_claim_is_refused_with_no_effect()
    {
        var (host, keeper) = Start();
        using var _ = host;
        await host.StartAsync();
        var a = E(1);
        host.Admit(a);
        Assert.Equal(new AdapterResult(Outcome.Refused, Reason: "keeper:not-claimed", ProvenNoEffect: true), await keeper.SendAsync(a, default));
        Claim(host.Store, a.Fields.OperationId, S.Queued, InboxHost.PossibleEffect);
        Assert.Equal("keeper:not-claimed", (await keeper.SendAsync(a, default)).Reason);
        Assert.Equal((0, (KeeperSubmission?)null), (runtime.Sends(a.Fields.OperationId), host.Store.Submission(a.Fields.OperationId)));
        Assert.True((await keeper.QueryOutcomeAsync(a.Fields.OperationId, default)).ProvenNoEffect);
        Assert.Equal(Support.Qualified, (await keeper.NegotiateAsync(default)).Capabilities.Declared[Cap.DurableIngestionQuery].Level);
    }

    [Fact]
    public async Task A_version_1_store_gains_the_keeper_journal_keeping_its_claims_and_charge()
    {
        var (h, _) = Start();
        var (a, b, d) = (E(1), E(2), E(3));
        using (h)
        {
            await h.StartAsync();
            Assert.All(new[] { a, b, d }, e => h.Admit(e));
            Claim(h.Store, a.Fields.OperationId, S.Queued); // a: a v1 claim, maybe sent; d: v1 admitted progress
            Assert.Null(h.Store.Transition(d.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.ProviderAdmitted, "n")));
        }
        Sql("DROP TABLE keeper_submissions; DROP TABLE launches; UPDATE operations SET meta_bytes = 1; PRAGMA user_version=1;");
        using var host = Start().Host;
        Assert.Equal(((KeeperSubmission?)null, (object)6L, 3 * InboxStore.MetaPerOp), (host.Store.Submission(b.Fields.OperationId), host.Store.Pragma("user_version"), host.Store.Usage().Metadata));
        await host.StartAsync();
        Assert.Equal((KeeperState.Submitting, true, 0, 1, KeeperState.Admitted), (host.Store.Submission(a.Fields.OperationId)!.State, host.Query(a.Fields.OperationId).Receipt!.Reconciling,
            runtime.Sends(a.Fields.OperationId), runtime.Sends(b.Fields.OperationId), host.Store.Submission(d.Fields.OperationId)!.State));
    }

    // F2: a v1 store that fits its caps but would not once repriced stays version 1, unopened, and nothing in it is discarded.
    [Fact]
    public async Task A_migration_that_would_exceed_the_metadata_cap_is_refused_and_the_store_stays_version_1()
    {
        var (h, _) = Start();
        using (h) { await h.StartAsync(); h.Admit(E(1)); }
        Sql("DROP TABLE keeper_submissions; DROP TABLE launches; UPDATE operations SET meta_bytes = 1; PRAGMA user_version=1;");
        var tight = StoreLimits.Default with { Metadata = 1 + 8 * InboxStore.MetaPerOp }; // the v1 row plus its session's protected reserve
        Assert.Equal("backpressure: migration", Assert.Throws<StoreBackpressureException>(() => OperatingSystem.IsWindows()
            ? InboxStore.Open(root, "acct", () => now, tight) : InboxStore.Open(root, "acct", () => now, (key, _) => key, tight)).Message);
        Assert.Equal(1L, Sql("PRAGMA user_version"));
        using var host = Start().Host; // with room, the same store migrates
        Assert.Equal((object)6L, host.Store.Pragma("user_version"));
    }

    // F1: a send whose admission waits in the runtime (ACP holds a prompt during a turn) never blocks a control of another operation.
    [Fact]
    public async Task A_cancel_reaches_the_runtime_while_another_operations_admission_waits()
    {
        var (host, keeper) = Start();
        using var _ = host;
        await host.StartAsync();
        var a = E(1);
        var none = Array.Empty<byte>();
        var cancel = Envelope.Create(E(2).Fields with { Verb = Verb.CancelTurn, ExpectedTurnId = "t1", ExpectedOwnerRevision = 0, OriginalUtf8Length = 0,
            PayloadDigest = Convert.ToHexString(SHA256.HashData(none)), Payload = none }, a.Origin);
        host.Admit(a);
        Assert.Equal(S.CancelRequested, host.Store.Admit(cancel).Receipt!.State);
        Claim(host.Store, cancel.Fields.OperationId, S.CancelRequested);
        runtime.Hold = new();
        var send = host.DispatchAsync(a.Fields.OperationId);
        Assert.False(send.IsCompleted);
        var cancelled = keeper.CancelAsync(cancel.Fields.OperationId, E1, "t1", 0, CancelScope.Turn, default);
        try { Assert.True(cancelled.IsCompleted, "the cancel waited behind the pending send"); }
        finally { runtime.Hold.TrySetResult(new(Outcome.Admitted, "native")); }
        Assert.Equal((Outcome.Cancelled, S.ProviderAdmitted), ((await cancelled).Outcome, (await send).Receipt!.State));
    }

    // F1 (98fd571f): migration writes only with the maintenance WAL reservation free below the admission threshold; a pinned reader that
    // blocks the checkpoint refuses the open losslessly (still version 1, nothing written), and it migrates once the reader is gone.
    [Fact]
    public async Task A_migration_without_maintenance_wal_headroom_is_refused_losslessly_until_the_checkpoint_can_run()
    {
        var (h, _) = Start();
        using (h) { await h.StartAsync(); h.Admit(E(1)); }
        Sql("DROP TABLE keeper_submissions; UPDATE operations SET meta_bytes = 1; PRAGMA user_version=1;");
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        var limits = StoreLimits.Default with { WalBackpressure = InboxStore.MaintenanceWal + (256L << 10) };
        InboxStore Open() => OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now, limits) : InboxStore.Open(root, "acct", () => now, (key, _) => key, limits);
        using (var reader = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            reader.Open();
            using var snapshot = reader.BeginTransaction(deferred: true);
            using (var c = reader.CreateCommand()) { (c.Transaction, c.CommandText) = (snapshot, "SELECT count(*) FROM operations"); c.ExecuteScalar(); }
            Sql("CREATE TABLE pad(x BLOB); INSERT INTO pad VALUES(randomblob(600000));"); // WAL frames the pinned snapshot keeps from truncation
            Assert.Equal("backpressure: migration", Assert.Throws<StoreBackpressureException>(Open).Message);
            Assert.Equal((1L, 0L, 1L), ((long)Sql("PRAGMA user_version")!, (long)Sql("SELECT count(*) FROM sqlite_schema WHERE name = 'keeper_submissions'")!,
                (long)Sql("SELECT max(meta_bytes) FROM operations")!));
        }
        using var store = Open();
        Assert.Equal(((object)6L, InboxStore.MetaPerOp), (store.Pragma("user_version"), store.Usage().Metadata));
    }

    // A crash between batches leaves some rows repriced and the journal table present at version 1: the next open finishes the rest.
    [Fact]
    public async Task An_interrupted_migration_resumes_and_reprices_only_what_is_left()
    {
        var (h, _) = Start();
        using (h) { await h.StartAsync(); h.Admit(E(1)); h.Admit(E(2)); h.Admit(E(3)); }
        Sql("UPDATE operations SET meta_bytes = 1 WHERE rowid IN (SELECT rowid FROM operations LIMIT 2); PRAGMA user_version=1;");
        using var host = Start().Host;
        Assert.Equal(((object)6L, 3 * InboxStore.MetaPerOp), (host.Store.Pragma("user_version"), host.Store.Usage().Metadata));
    }

    // #8101 P2: a restart between a cancel's claim and its journal row clears the claim on proof of no call, so the cancel is not stranded.
    [Fact]
    public async Task A_cancel_claimed_before_a_crash_is_cleared_and_sent_once_after_restart()
    {
        var none = Array.Empty<byte>();
        var cancel = Envelope.Create(E(1).Fields with { Verb = Verb.CancelTurn, ExpectedTurnId = "t1", ExpectedOwnerRevision = 0, OriginalUtf8Length = 0,
            PayloadDigest = Convert.ToHexString(SHA256.HashData(none)), Payload = none }, new(OriginKind.Person, "pc", null));
        var id = cancel.Fields.OperationId;
        var (host, _) = Start();
        using (host)
        {
            await host.StartAsync();
            Assert.Equal(S.CancelRequested, host.Admit(cancel).Receipt!.State);
            host.Fault = p => { if (p == "after-claim") { throw new IOException("crash"); } };
            await Assert.ThrowsAsync<IOException>(() => host.DispatchAsync(id));
            Assert.Equal((S.CancelRequested, true), (host.Query(id).Receipt!.State, host.Query(id).Receipt!.Reconciling));
        }
        (host, _) = Start();
        using (host)
        {
            await host.StartAsync();
            Assert.Equal((S.Cancelled, 1), (host.Query(id).Receipt!.State, runtime.Cancels));
        }
    }

    // #7792: a send parked behind a running turn is journaled `held` and only becomes `submitting` at the runtime's write signal. A keeper
    // killed while it is parked leaves a held row, which the replacement sends once on the same row; one killed after the signal stays unknown.
    [Theory]
    [InlineData("held")]
    [InlineData("submitting")]
    public async Task A_keeper_killed_with_a_parked_send_retries_it_only_if_no_write_started(string at)
    {
        var a = E(1);
        var id = a.Fields.OperationId;
        var first = new Signalling { Gate = new(), CrashAfterSignal = at == "submitting" };
        var (host, _) = Start(first);
        using (host)
        {
            await host.StartAsync();
            host.Admit(a);
            var send = host.DispatchAsync(id);
            Assert.Equal(KeeperState.Held, host.Store.Submission(id)!.State);
            if (at == "submitting") { first.Gate!.SetResult(); Assert.True((await send).Receipt!.Reconciling); } // the write began, then the keeper died
        }
        using (var dead = Open()) // what the dead keeper left on disk, before any replacement reads it
        {
            var left = dead.Submission(id)!;
            Assert.Equal((at == "held" ? KeeperState.Held : KeeperState.Submitting, 1L, (AdapterResult?)null), (left.State, left.Attempt, left.Result));
        }
        var second = new Signalling();
        (host, _) = Start(second);
        using (host)
        {
            await host.StartAsync();
            await host.DispatchAsync(id);
            var r = host.Query(id).Receipt!;
            var row = host.Store.Submission(id)!;
            Assert.Equal(at == "held" ? (S.ProviderAdmitted, false, 1, KeeperState.Admitted, 1L) : (S.Queued, true, 0, KeeperState.Submitting, 1L),
                (r.State, r.Reconciling, second.Sends(id), row.State, row.Attempt));
        }
    }

    // #7792 (5): a held send withdrawn before its prompt was written is proven not submitted.
    [Fact]
    public async Task A_held_send_withdrawn_before_its_prompt_is_not_submitted()
    {
        var rt = new Signalling { Gate = new(), Withdraw = true };
        var (host, _) = Start(rt);
        using var _ = host;
        await host.StartAsync();
        var a = E(1);
        host.Admit(a);
        var send = host.DispatchAsync(a.Fields.OperationId);
        Assert.Equal(KeeperState.Held, host.Store.Submission(a.Fields.OperationId)!.State);
        rt.Gate!.SetResult();
        await send;
        Assert.Equal((KeeperState.NotSubmitted, 0), (host.Store.Submission(a.Fields.OperationId)!.State, rt.Sends(a.Fields.OperationId)));
    }

    object? Sql(string text)
    {
        using var c = new SqliteConnection($"Data Source={Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single()};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = text;
        return cmd.ExecuteScalar();
    }

    static void Claim(InboxStore s, Guid id, S state, string reason = InboxHost.Dispatching)
    {
        var o = s.Outcome(id)!.Value;
        Assert.Null(s.Transition(id, o.Revision, new Receipt(state, true, reason)));
    }

    static (S, bool, string?) Tuple(HostReply r) => (r.Receipt!.State, r.Receipt.Reconciling, r.Receipt.Reason);

    // A runtime that parks a send until Gate opens, then signals its write (counted as a send only once the signal allows it).
    sealed class Signalling : IInboxAdapter, IWriteSignal
    {
        readonly Runtime inner = new();
        public TaskCompletionSource? Gate;
        public bool CrashAfterSignal, Withdraw;
        public Func<Guid, bool>? WriteStarting { get; set; }
        public int Sends(Guid id) => inner.Sends(id);
        public Task<Negotiation> NegotiateAsync(CancellationToken ct) => inner.NegotiateAsync(ct);
        public async Task<AdapterResult> SendAsync(Envelope e, CancellationToken ct)
        {
            if (Gate is { } gate) { await gate.Task; }
            if (Withdraw) { return new(Outcome.Refused, Reason: "withdrawn-before-prompt", ProvenNoEffect: true); }
            if (WriteStarting?.Invoke(e.Fields.OperationId) == false) { return new(Outcome.Refused, Reason: IWriteSignal.NotHeld, ProvenNoEffect: true); }
            if (CrashAfterSignal) { throw new IOException("crash"); }
            return await inner.SendAsync(e, ct);
        }
        public Task<AdapterResult> QueryOutcomeAsync(Guid id, CancellationToken ct) => inner.QueryOutcomeAsync(id, ct);
        public Task<AdapterResult> SteerAsync(Envelope e, CancellationToken ct) => inner.SteerAsync(e, ct);
        public Task<AdapterResult> CancelAsync(Guid id, Guid epoch, string turn, long revision, CancelScope scope, CancellationToken ct) => inner.CancelAsync(id, epoch, turn, revision, scope, ct);
        public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope e, CancellationToken ct) => inner.AnswerAsync(questionId, e, ct);
        public IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, CancellationToken ct) => inner.SubscribeAsync(afterCursor, ct);
        public Task QuiesceAsync(CancellationToken ct) => inner.QuiesceAsync(ct);
        public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => inner.ResumeAsync(runtimeEpoch, ct);
    }

    sealed class Runtime : IInboxAdapter
    {
        readonly Dictionary<Guid, int> sends = [];
        readonly HashSet<Guid> ingested = [];
        public bool Query, QueryThrows;
        public int Ingested => ingested.Count;
        public Func<AdapterResult> Next = () => new(Outcome.Admitted, "native");
        public TaskCompletionSource<AdapterResult>? Hold;
        public int Sends(Guid id) => sends.GetValueOrDefault(id);
        public readonly HashSet<Guid> Open = [];
        public int Answers;
        public Task<Negotiation> NegotiateAsync(CancellationToken ct) => Task.FromResult(new Negotiation(new(Enum.GetValues<Cap>()
            .Where(c => Query || c != Cap.DurableIngestionQuery).ToDictionary(c => c, _ => Capability.Supported), 256 * 1024), E1, new("t1", new HashSet<Guid>(Open))));
        public Task<AdapterResult> SendAsync(Envelope e, CancellationToken ct)
        {
            sends[e.Fields.OperationId] = Sends(e.Fields.OperationId) + 1;
            if (Hold is { } held) { return held.Task; }
            var result = Next();
            if (result.Outcome == Outcome.Admitted) { ingested.Add(e.Fields.OperationId); }
            return Task.FromResult(result);
        }
        public Task<AdapterResult> QueryOutcomeAsync(Guid id, CancellationToken ct) => QueryThrows ? throw new IOException("down") : Task.FromResult(ingested.Contains(id)
            ? new AdapterResult(Outcome.Evidence, State: S.RuntimeIngested) : new AdapterResult(Outcome.Evidence, ProvenNoEffect: true));
        public Task<AdapterResult> SteerAsync(Envelope e, CancellationToken ct) => throw new NotSupportedException();
        // Cancelling the running turn is what frees a held admission.
        public int Cancels;
        public Task<AdapterResult> CancelAsync(Guid id, Guid epoch, string turn, long revision, CancelScope scope, CancellationToken ct)
        {
            Cancels++;
            Hold?.TrySetResult(new(Outcome.Admitted, "native"));
            return Task.FromResult(new AdapterResult(Outcome.Cancelled));
        }
        public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope e, CancellationToken ct)
        {
            Answers++;
            return Task.FromResult(new AdapterResult(Outcome.Answered, "accept", State: S.ProviderAdmitted));
        }
        public IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, CancellationToken ct) => throw new NotSupportedException();
        public Task QuiesceAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => Task.CompletedTask;
    }
}
