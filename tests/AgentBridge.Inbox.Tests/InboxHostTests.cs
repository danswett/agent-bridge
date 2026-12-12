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

    [Fact]
    public async Task Proven_no_effect_and_stale_fences_settle_but_uncertainty_never_does()
    {
        using var host = Host();
        await host.StartAsync();
        var (a, b, c) = (E(1), E(2, Guid.NewGuid()), E(3));
        Assert.All(new[] { a, b, c }, e => host.Admit(e));
        runtime.Next = () => new(Outcome.Refused, Reason: "busy", ProvenNoEffect: true);
        Assert.Equal((S.Queued, false, "busy"), Tuple(await host.DispatchAsync(a.Fields.OperationId)));
        Assert.Equal((S.RejectedStale, false, "stale:runtime-epoch"), Tuple(await host.DispatchAsync(b.Fields.OperationId)));
        runtime.Next = () => throw new TimeoutException();
        Assert.Equal((S.Queued, true, "outcome-unknown:TimeoutException"), Tuple(await host.DispatchAsync(c.Fields.OperationId)));
        runtime.Next = () => new(Outcome.Admitted, "n");
        Assert.Equal((S.Queued, true, "outcome-unknown:TimeoutException"), Tuple(await host.DispatchAsync(c.Fields.OperationId)));
        Assert.Equal((S.ProviderAdmitted, false, "n"), Tuple(await host.DispatchAsync(a.Fields.OperationId)));
        Assert.Equal((2, 0, 1), (runtime.Sends(a.Fields.OperationId), runtime.Sends(b.Fields.OperationId), runtime.Sends(c.Fields.OperationId)));
    }

    static (S, bool, string?) Tuple(HostReply r) => (r.Receipt!.State, r.Receipt.Reconciling, r.Receipt.Reason);

    sealed class FakeRuntime : IInboxAdapter
    {
        readonly Dictionary<Guid, int> sends = [];
        public bool Query;
        public Func<AdapterResult> Next = () => new(Outcome.Admitted, "native");
        public int Sends(Guid id) => sends.GetValueOrDefault(id);
        public Task<Negotiation> NegotiateAsync(CancellationToken ct) => Task.FromResult(new Negotiation(new(Enum.GetValues<Cap>()
            .Where(c => Query || c != Cap.DurableIngestionQuery).ToDictionary(c => c, _ => Capability.Supported), 256 * 1024), E1, new("t1", new HashSet<Guid>())));
        public Task<AdapterResult> SendAsync(Envelope e, CancellationToken ct)
        {
            sends[e.Fields.OperationId] = Sends(e.Fields.OperationId) + 1;
            return Task.FromResult(Next());
        }
        // A durable ingestion query: ingested if any send reached the runtime, otherwise proven absent.
        public Task<AdapterResult> QueryOutcomeAsync(Guid id, CancellationToken ct) => Task.FromResult(Sends(id) > 0
            ? new AdapterResult(Outcome.Evidence, State: S.RuntimeIngested) : new AdapterResult(Outcome.Evidence, ProvenNoEffect: true));
        public Task<AdapterResult> SteerAsync(Envelope e, CancellationToken ct) => throw new NotSupportedException();
        public Task<AdapterResult> CancelAsync(Guid id, Guid epoch, string turn, long revision, CancelScope scope, CancellationToken ct) => throw new NotSupportedException();
        public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope e, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, CancellationToken ct) => throw new NotSupportedException();
        public Task QuiesceAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => Task.CompletedTask;
    }
}
