using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Host;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Inbox.Store;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// #8439: a keeper of an earlier release is ended and its session resumed under a new keeper (the host's KeeperRefresh). What that may
// never do is lose a message or hand one to the agent twice. These run the real store, the real keeper drain (InboxHost and the keeper
// journal) and a runtime that takes prompts as Copilot over ACP does: one turn at a time, later prompts held behind it unwritten, and
// every held prompt withdrawn with proven no effect when its transport closes (CopilotAcpAdapter.OnClosed, pinned in its own tests).
public sealed class KeeperRefreshSafetyTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "keeper-refresh-tests", Guid.NewGuid().ToString("N"));
    readonly Guid stream = Guid.NewGuid(), request = Guid.NewGuid();
    readonly string session = Guid.NewGuid().ToString("D");
    readonly InboxStore host;
    long seq;
    DateTimeOffset now = new(2026, 12, 18, 20, 0, 0, TimeSpan.Zero);

    public KeeperRefreshSafetyTests()
    {
        host = Store();
        Assert.Null(host.BeginLaunch(request, Guid.Empty));
        Assert.Null(host.Register(request, Guid.Empty, "keeper-a"));
        Assert.Null(host.NameSession(request, "keeper-a", session));
    }

    public void Dispose() { host.Dispose(); if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    InboxStore Store() => OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key);
    KeeperDrain Drain(Acp runtime) => KeeperDrain.TryOpen(Path.Combine(root, "locks"), Store(), "acct", session, runtime, () => now)!;

    // Host-side admission: an append to the account store and nothing else, as HostInboxDelivery makes it.
    Guid Mail()
    {
        var bytes = Encoding.UTF8.GetBytes("mail " + ++seq);
        var e = Envelope.Create(new(1, Guid.NewGuid(), "acct", new(session, AddressMode.SuccessorAllowed, null), stream, 1, seq, Verb.Append, MessageClass.Normal,
            Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, now, null, "c", null, null),
            new(OriginKind.Agent, "pc", "s1"));
        Assert.Equal(S.Queued, host.Admit(e).Receipt!.State);
        return e.Fields.OperationId;
    }

    // The resume, as the host makes it: a fresh nonce, the new keeper registers at it and names the same session, then drains.
    async Task<KeeperDrain> Resumed(Acp runtime)
    {
        var nonce = Guid.NewGuid();
        Assert.True(host.Resume(request, nonce));
        Assert.Null(host.Register(request, nonce, "keeper-b"));
        Assert.Null(host.NameSession(request, "keeper-b", session));
        Assert.Equal(request, host.LaunchOf(session));
        var drain = Drain(runtime);
        await drain.StartAsync();
        await drain.DrainAsync();
        return drain;
    }

    (S State, bool Reconciling, string? Reason) Receipt(Guid id) => host.Outcome(id)!.Value.Receipt is var r ? (r.State, r.Reconciling, r.Reason) : default;

    // An idle refresh takes nothing out of a keeper's hands: the store suspends only when the session has no turn in flight and no mail
    // still to hand over, in one transaction. Mail that arrives after it (during the refresh) is claimed by nobody, waits queued, and
    // is handed to the agent once, by the keeper that resumes the same session.
    [Fact]
    public async Task Mail_arriving_while_an_idle_keeper_is_refreshed_is_delivered_exactly_once_after_the_resume()
    {
        var old = new Acp();
        var a = Drain(old);
        await a.StartAsync();
        var first = Mail();
        Assert.False(host.SuspendQuiet(request, "keeper-a")); // mail still to hand over
        await a.DrainAsync();
        Assert.False(host.SuspendQuiet(request, "keeper-a")); // a turn in flight
        old.Progress[first] = S.RuntimeIngested;
        await a.DrainAsync();
        Assert.False(host.SuspendQuiet(request, "keeper-a")); // still in that turn
        old.Progress[first] = S.Processed;
        await a.DrainAsync();
        Assert.False(host.SuspendQuiet(request, "keeper-x")); // not that keeper's row

        Assert.True(host.SuspendQuiet(request, "keeper-a"));
        Assert.True(host.Launch(request)!.Suspended);
        var during = Mail();
        await a.DrainAsync(); // the old keeper, still running until it has ended: it can claim nothing
        Assert.Equal((S.Queued, false), (Receipt(during).State, Receipt(during).Reconciling));
        a.Dispose();

        var next = new Acp { Turns = false };
        using var b = await Resumed(next);
        await b.DrainAsync();

        Assert.Equal([first], old.Written);
        Assert.Equal([during], next.Written);
        Assert.Equal(S.ProviderAdmitted, Receipt(during).State);
    }

    // The bounded refresh, over a turn that never ends. The prompt of the turn was written, so it is never sent again and its outcome
    // stays what its keeper left. The prompts held behind it were never written: when the keeper ends as asked, each is withdrawn with
    // proven no effect, goes back to queued, and is sent once by the new keeper, in order, with the mail that came meanwhile.
    [Fact]
    public async Task Prompts_held_behind_a_turn_when_its_keeper_is_ended_as_asked_are_each_delivered_exactly_once_after_the_resume()
    {
        var old = new Acp();
        var a = Drain(old);
        await a.StartAsync();
        var working = Mail();
        await a.DrainAsync();
        var (held, behind) = (Mail(), Mail());
        var pass = a.DrainAsync();
        await WaitUntil(() => old.Holding == 1);
        // Held is journaled as submitting under a live claim for as long as it is held.
        Assert.Equal((S.Queued, true, InboxHost.Dispatching), Receipt(held));
        Assert.Equal(KeeperState.Submitting, host.Submission(held)!.State);
        Assert.False(host.SuspendQuiet(request, "keeper-a"));

        Assert.Equal(request, Assert.Single(host.SuspendAll([(request, "keeper-a")], overTurns: true).Suspended));
        var during = Mail();
        old.Close(); // keeper.end: the keeper ends its runtime, whose transport closes
        await pass;

        Assert.Equal((S.Queued, false), (Receipt(held).State, Receipt(held).Reconciling));
        Assert.StartsWith("no-effect 1/3", Receipt(held).Reason, StringComparison.Ordinal);
        Assert.Equal(KeeperState.NotSubmitted, host.Submission(held)!.State);
        await a.DrainAsync(); // and it can claim nothing more on its way out
        a.Dispose();
        Assert.Equal([working], old.Written);

        var next = new Acp { Turns = false };
        using var b = await Resumed(next);
        await b.DrainAsync();

        Assert.Equal([working], old.Written);
        Assert.Equal([held, behind, during], next.Written);
        Assert.Equal(S.ProviderAdmitted, Receipt(working).State); // the cut turn's prompt: left as it was, never sent again
        Assert.All(new[] { held, behind, during }, id => Assert.Equal(S.ProviderAdmitted, Receipt(id).State));
    }

    // Why a refresh never ends a keeper by its pid. The existing rule for a prompt mid-dispatch (journaled keeper:submitting, its
    // outcome not recorded) is: never sent again; its claim becomes reconciling:host-restart and stays. A held prompt is in exactly that
    // state, so after a kill it is never sent twice, but it is never delivered either. The rest of the session's mail still goes once.
    [Fact]
    public async Task A_prompt_mid_dispatch_when_its_keeper_dies_is_never_sent_again_which_is_why_a_refresh_never_kills()
    {
        var old = new Acp();
        var a = Drain(old);
        await a.StartAsync();
        Mail();
        await a.DrainAsync();
        var (held, behind) = (Mail(), Mail());
        var pass = a.DrainAsync();
        await WaitUntil(() => old.Holding == 1);
        Assert.Single(host.SuspendAll([(request, "keeper-a")], overTurns: true).Suspended);
        a.Dispose(); // killed: nothing is withdrawn and nothing recorded
        _ = pass.ContinueWith(_ => { }, TaskScheduler.Default);

        var next = new Acp { Turns = false };
        using var b = await Resumed(next);
        await b.DrainAsync();

        Assert.Equal((S.Queued, true, InboxHost.PossibleEffect), Receipt(held));
        Assert.Equal([behind], next.Written);
    }

    static async Task WaitUntil(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) { await Task.Delay(20); }
        Assert.True(done());
    }

    // Prompts as Copilot over ACP takes them: admitted when written, one turn at a time (Turns), the rest held unwritten until the turn
    // ends; a closed transport withdraws every held prompt with proven no effect and refuses later ones. No durable ingestion query.
    sealed class Acp : IInboxAdapter
    {
        readonly Lock gate = new();
        readonly List<TaskCompletionSource<AdapterResult>> held = [];
        readonly Guid epoch = Guid.NewGuid();
        bool open, lost;
        public bool Turns = true;
        public readonly List<Guid> Written = [];
        public readonly Dictionary<Guid, S> Progress = [];
        public int Holding { get { lock (gate) { return held.Count; } } }

        public Task<Negotiation> NegotiateAsync(CancellationToken ct) => Task.FromResult(new Negotiation(new(Enum.GetValues<Cap>().ToDictionary(c => c,
            c => c == Cap.DurableIngestionQuery ? new Capability(Support.Unsupported, "adapter-lifetime-only") : Capability.Supported), 256 * 1024), epoch, new(null, new HashSet<Guid>())));

        public Task<AdapterResult> SendAsync(Envelope e, CancellationToken ct)
        {
            lock (gate)
            {
                if (lost) { return Task.FromResult(new AdapterResult(Outcome.Refused, Reason: "acp:transport-closed", ProvenNoEffect: true)); }
                if (open)
                {
                    var waiting = new TaskCompletionSource<AdapterResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    held.Add(waiting);
                    return waiting.Task;
                }
                open = Turns;
                Written.Add(e.Fields.OperationId);
                return Task.FromResult(new AdapterResult(Outcome.Admitted, "acp-turn-1", State: S.ProviderAdmitted));
            }
        }

        public void Close()
        {
            TaskCompletionSource<AdapterResult>[] dropped;
            lock (gate) { (lost, dropped) = (true, [.. held]); held.Clear(); }
            foreach (var waiting in dropped) { waiting.TrySetResult(new(Outcome.Refused, Reason: "acp:transport-closed", ProvenNoEffect: true)); }
        }

        public Task<AdapterResult> QueryOutcomeAsync(Guid id, CancellationToken ct)
        {
            lock (gate)
            {
                return Task.FromResult(!Written.Contains(id) ? new AdapterResult(Outcome.Unknown, Reason: "unknown-operation")
                    : new AdapterResult(Outcome.Evidence, "acp-turn-1", State: Progress.GetValueOrDefault(id, S.ProviderAdmitted)));
            }
        }

        public Task<AdapterResult> SteerAsync(Envelope e, CancellationToken ct) => throw new NotSupportedException();
        public Task<AdapterResult> CancelAsync(Guid id, Guid runtimeEpoch, string turn, long revision, CancelScope scope, CancellationToken ct) => throw new NotSupportedException();
        public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope e, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, CancellationToken ct) => throw new NotSupportedException();
        public Task QuiesceAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => Task.CompletedTask;
    }
}
