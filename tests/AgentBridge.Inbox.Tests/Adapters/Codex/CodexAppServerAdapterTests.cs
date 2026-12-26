using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters;
using AgentBridge.Inbox.Adapters.Codex;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// Plays `codex app-server` in memory with the README's JSON shapes (no "jsonrpc" member); never a live runtime.
public sealed class CodexAppServerAdapterTests
{
    sealed class FakeServer : IAcpLines
    {
        readonly Channel<string> toClient = Channel.CreateUnbounded<string>(), fromClient = Channel.CreateUnbounded<string>();
        int reads;
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct) { Interlocked.Increment(ref reads); return await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null; }
        // Says a line and returns once the client asks for the next one: the line has then been handled (docs/contributor-workflow.md handoff).
        public async Task Handled(Action say)
        {
            var asked = Volatile.Read(ref reads);
            say();
            for (var waited = 0; Volatile.Read(ref reads) == asked; waited += 5) { if (waited > 5000) { throw new TimeoutException(); } await Task.Delay(5); }
        }
        public bool FailWrites; // the stream stays open but writes fail
        // While turn/start is written: the turn completes, turn/start is answered and the stream closes; the write completes only once Hold does.
        public (string Turn, Task Hold)? EndDuringStart;
        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            if (FailWrites) { throw new IOException("write failed"); }
            if (EndDuringStart is { } e && line.Contains("\"turn/start\"", StringComparison.Ordinal))
            {
                EndDuringStart = null;
                Completed(e.Turn, "completed");
                Say("""{"id":ID,"result":{"turn":{"id":"TURN"}}}""".Replace("ID", JsonDocument.Parse(line).RootElement.GetProperty("id").GetInt64().ToString()).Replace("TURN", e.Turn));
                Close(); await e.Hold;
            }
            while (toClient.Reader.Count > 0) { await Task.Delay(5, ct); }
            await fromClient.Writer.WriteAsync(line, ct);
        }
        public async Task<JsonElement> Next() => JsonDocument.Parse(await fromClient.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).RootElement;
        public async Task<bool> Silent() { await Task.Delay(50); return !fromClient.Reader.TryPeek(out _); }
        public void Say(string json) => toClient.Writer.TryWrite(json);
        public void Reply(JsonElement request, string result) => Say($$"""{"id":{{request.GetProperty("id").GetInt64()}},"result":""" + result + "}");
        public void Item(string turn, string thread = "thr_1") => Say("""{"method":"item/started","params":{"threadId":"THREAD","turnId":"TURN","item":{"type":"userMessage","id":"i1"}}}""".Replace("THREAD", thread).Replace("TURN", turn));
        public void Delta(string turn) => Say("""{"method":"item/agentMessage/delta","params":{"threadId":"thr_1","turnId":"TURN","itemId":"i2","delta":"hi"}}""".Replace("TURN", turn));
        public void ItemDone(string turn) => Say("""{"method":"item/completed","params":{"threadId":"thr_1","turnId":"TURN","item":{"type":"userMessage","id":"i1"}}}""".Replace("TURN", turn));
        public void Completed(string turn, string status, string thread = "thr_1") => Say("""{"method":"turn/completed","params":{"threadId":"THREAD","turn":{"id":"TURN","status":"STATUS"}}}""".Replace("THREAD", thread).Replace("TURN", turn).Replace("STATUS", status));
        public void Close() => toClient.Writer.Complete();
    }
    readonly FakeServer server = new();
    CodexAppServerAdapter adapter;
    public CodexAppServerAdapterTests() => adapter = new(new CodexClient(server), @"C:\work");
    static Envelope Env(string text, Guid? op = null, int pad = 0) => Encoding.UTF8.GetBytes(text + new string('x', pad)) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append, MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;
    async Task<Negotiation> Ready()
    {
        var negotiate = adapter.NegotiateAsync(default);
        var init = await server.Next();
        Assert.Equal(("initialize", "agent_bridge", false), (init.GetProperty("method").GetString(), init.GetProperty("params").GetProperty("clientInfo").GetProperty("name").GetString(), init.TryGetProperty("jsonrpc", out _)));
        server.Reply(init, """{"userAgent":"codex"}""");
        var initialized = await server.Next();
        Assert.Equal(("initialized", false), (initialized.GetProperty("method").GetString(), initialized.TryGetProperty("id", out _)));
        var thread = await server.Next();
        Assert.Equal(("thread/start", @"C:\work"), (thread.GetProperty("method").GetString(), thread.GetProperty("params").GetProperty("cwd").GetString()));
        server.Reply(thread, """{"thread":{"id":"thr_1"}}""");
        return await negotiate;
    }
    async Task<JsonElement> Started(string text)
    {
        var (start, p) = await server.Next() is var m ? (m, m.GetProperty("params")) : default;
        Assert.Equal(("turn/start", "thr_1", "text", text), (start.GetProperty("method").GetString(), p.GetProperty("threadId").GetString(),
            p.GetProperty("input")[0].GetProperty("type").GetString(), p.GetProperty("input")[0].GetProperty("text").GetString()));
        return start;
    }
    Task<List<string>> Events(int count) => adapter.SubscribeAsync(0, default).Take(count).Select(e => e.Kind).ToListAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task Negotiation_declares_turn_scoped_cancel_only_and_a_send_while_idle_starts_one_turn_through_completion()
    {
        var caps = (await Ready()).Capabilities;
        Assert.Equal((true, false), (caps.Allows(Cap.Append) && caps.Allows(Cap.NextTurn), caps.Allows(Cap.Steer) || caps.Allows(Cap.EffectTimeFencing)));
        Assert.Equal((true, true, true), (caps.Allows(Cap.Questions), caps.Allows(Cap.Answer), caps.Allows(Cap.AnswerResolution)));
        Assert.Equal((Support.Qualified, "turn", "cancel-unknown-only"), (caps.Declared[Cap.CancelScope].Level, caps.Declared[Cap.CancelScope].Reason, caps.Declared[Cap.CancelTurn].Reason));
        Assert.Equal((Outcome.Unsupported, true), await adapter.SteerAsync(Env("now"), default) is var s ? (s.Outcome, s.ProvenNoEffect) : default);
        Assert.Equal((Outcome.Unsupported, true, "unsupported:max-input-bytes"), await adapter.SendAsync(Env("", pad: 256 * 1024 + 1), default) is var big ? (big.Outcome, big.ProvenNoEffect, big.Reason) : default);
        var env = Env("hello");
        var admission = adapter.SendAsync(env, default);
        server.Reply(await Started("hello"), """{"turn":{"id":"turn_1","status":"inProgress"}}""");
        var admitted = await admission.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((Outcome.Admitted, "turn_1", S.ProviderAdmitted), (admitted.Outcome, admitted.NativeId, admitted.State));
        Assert.Equal(admitted, await adapter.SendAsync(env, default));
        Assert.Equal((Outcome.Refused, S.IdentityConflict), await adapter.SendAsync(Env("other", env.Fields.OperationId), default) is var c ? (c.Outcome, c.State) : default);
        Assert.Equal("turn_1", (await adapter.NegotiateAsync(default)).Snapshot.TurnId);
        server.Completed("turn_1", "interrupted", thread: "thr_other");
        server.Item("turn_1", thread: "thr_other");
        server.Item("turn_1");
        server.Completed("turn_1", "completed");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:completed"], await Events(4));
        Assert.Equal((Outcome.Evidence, S.Processed), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
        Assert.Equal(Outcome.AlreadyCompleted, (await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "turn_1", 0, CancelScope.Turn, default)).Outcome);
        Assert.True(await server.Silent());
    }
    [Fact]
    public async Task Sends_during_a_turn_wait_in_fifo_order_and_notifications_ahead_of_the_answer_count()
    {
        await Ready();
        var firstEnv = Env("first");
        _ = adapter.SendAsync(firstEnv, default);
        var first = await Started("first");
        var (second, third) = (adapter.SendAsync(Env("second"), default), adapter.SendAsync(Env("third"), default));
        Assert.True(await server.Silent() && !second.IsCompleted && !third.IsCompleted);
        // The turn's content and its end can be read before turn/start's answer.
        server.Item("turn_1");
        server.Completed("turn_1", "failed");
        server.Reply(first, """{"turn":{"id":"turn_1"}}""");
        server.Reply(await Started("second"), """{"turn":{"id":"turn_2"}}""");
        Assert.Equal(("turn_2", false), ((await second.WaitAsync(TimeSpan.FromSeconds(5))).NativeId, third.IsCompleted));
        Assert.True(await server.Silent());
        server.Completed("turn_2", "completed");
        await Started("third");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:failed", "turn-start", "turn-end:completed"], await Events(6));
        // A failed turn started from the input but does not prove it processed.
        Assert.Equal((Outcome.Evidence, S.RuntimeIngested), await adapter.QueryOutcomeAsync(firstEnv.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
    }
    [Fact]
    public async Task A_turn_end_and_a_close_read_during_turn_start_still_settle_the_turn_processed()
    {
        await Ready();
        var release = new TaskCompletionSource();
        server.EndDuringStart = ("turn_1", release.Task);
        var env = Env("last");
        var send = adapter.SendAsync(env, default);
        Assert.Equal<string>(["negotiated", "unknown"], await Events(2)); // the close is handled before turn/start's answer is taken
        release.SetResult();
        Assert.Equal(Outcome.Admitted, (await send.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.Equal<string>(["negotiated", "unknown", "turn-start", "turn-end:completed"], await Events(4));
        Assert.Equal((Outcome.Evidence, S.Processed), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
    }
    [Fact]
    public async Task Cancel_interrupts_the_named_turn_and_an_interrupted_end_stays_cancel_unknown_and_replays()
    {
        await Ready();
        var admission = adapter.SendAsync(Env("long"), default);
        server.Reply(await Started("long"), """{"turn":{"id":"turn_1"}}""");
        await admission.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((Outcome.Stale, Outcome.Unsupported, Outcome.Stale), ((await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "turn_9", 0, CancelScope.Turn, default)).Outcome,
            (await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "turn_1", 0, CancelScope.Session, default)).Outcome,
            (await adapter.CancelAsync(Guid.NewGuid(), Guid.NewGuid(), "turn_1", 0, CancelScope.Turn, default)).Outcome));
        var cancel = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "turn_1", 0, CancelScope.Turn, default);
        var interrupt = await server.Next();
        Assert.Equal(("turn/interrupt", "thr_1", "turn_1"), (interrupt.GetProperty("method").GetString(), interrupt.GetProperty("params").GetProperty("threadId").GetString(), interrupt.GetProperty("params").GetProperty("turnId").GetString()));
        server.Completed("turn_1", "interrupted"); // the interrupt's answer is withheld: the turn's end decides
        var c = await cancel.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((Outcome.CancelUnknown, S.CancelUnknown, "cancel-unknown-only:no-ownership-proof"), (c.Outcome, c.State, c.Reason));
        Assert.Same(c, await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "turn_1", 0, CancelScope.Turn, default));
        Assert.True(await server.Silent());
    }
    // Neither waits for a turn end that will not come: an answered interrupt then a closed stream, or an interrupt that cannot be written.
    [Theory]
    [InlineData(false, "outcome-unknown:turn-end")]
    [InlineData(true, "outcome-unknown:IOException")]
    public async Task A_cancel_settles_cancel_unknown_when_the_stream_closes_or_the_interrupt_fails(bool failWrite, string reason)
    {
        await Ready();
        var admission = adapter.SendAsync(Env("long"), default);
        server.Reply(await Started("long"), """{"turn":{"id":"turn_1"}}""");
        await admission.WaitAsync(TimeSpan.FromSeconds(5));
        server.FailWrites = failWrite;
        var cancel = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "turn_1", 0, CancelScope.Turn, default);
        if (!failWrite) { server.Reply(await server.Next(), "{}"); server.Close(); }
        Assert.Equal((Outcome.CancelUnknown, reason), await cancel.WaitAsync(TimeSpan.FromSeconds(5)) is var c ? (c.Outcome, c.Reason) : default);
    }
    [Fact]
    public async Task A_turn_start_error_reconciles_and_dispatch_goes_on_but_a_lost_transport_blocks_and_refuses_held_work()
    {
        await Ready();
        var refused = adapter.SendAsync(Env("rejected"), default);
        var start = await Started("rejected");
        var next = adapter.SendAsync(Env("next"), default);
        server.Say($$$"""{"id":{{{start.GetProperty("id").GetInt64()}}},"error":{"code":-32600,"message":"busy"}}""");
        Assert.Equal((Outcome.Refused, false, "codex:turn-start-error:-32600"), await refused.WaitAsync(TimeSpan.FromSeconds(5)) is var r ? (r.Outcome, r.ProvenNoEffect, r.Reason) : default);
        var env = Env("working");
        await Started("next");
        var working = adapter.SendAsync(env, default);
        Assert.True(await server.Silent() && !next.IsCompleted);
        server.Close();
        Assert.Equal(Outcome.Unknown, (await next.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.Equal((Outcome.Refused, true, "codex:transport-closed"), await working.WaitAsync(TimeSpan.FromSeconds(5)) is var h ? (h.Outcome, h.ProvenNoEffect, h.Reason) : default);
        Assert.Equal((Outcome.Refused, "codex:transport-closed"), await adapter.SendAsync(Env("late"), default) is var l ? (l.Outcome, l.Reason) : default);
        Assert.Equal<string>(["negotiated", "unknown", "unknown"], await Events(3));
    }

    // #8493: a turn whose turn/completed is lost faults turn-silent (TurnSettle) in its report and its events; report-only, the turn stays open.
    sealed class Clock
    {
        readonly List<(TimeSpan Delay, TaskCompletionSource Done)> waits = [];
        public Task Wait(TimeSpan delay, CancellationToken ct)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => done.TrySetCanceled(ct));
            lock (waits) { waits.Add((delay, done)); }
            return done.Task;
        }
        public int Open { get { lock (waits) { return waits.Count(w => !w.Done.Task.IsCompleted); } } }
        public async Task<TaskCompletionSource> Pending(TimeSpan delay)
        {
            for (var until = DateTime.UtcNow + TimeSpan.FromSeconds(5); DateTime.UtcNow < until; await Task.Delay(5))
            {
                lock (waits) { if (waits.FirstOrDefault(w => w.Delay == delay && !w.Done.Task.IsCompleted) is { Done: { } done }) { return done; } }
            }
            throw new TimeoutException($"no {delay} wait");
        }
    }
    readonly Clock clock = new();
    DateTimeOffset now = DateTimeOffset.UnixEpoch;
    async Task Silenced()
    {
        adapter = new(new CodexClient(server), @"C:\work", wait: clock.Wait) { Clock = () => now };
        await Ready();
        var admission = adapter.SendAsync(Env("first"), default);
        server.Reply(await Started("first"), """{"turn":{"id":"turn_1","status":"inProgress"}}""");
        await admission.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.Pending(TurnSettle.SilentCheck);
    }
    async Task Check(TimeSpan by) { now += by; (await clock.Pending(TurnSettle.SilentCheck)).SetResult(); await clock.Pending(TurnSettle.SilentCheck); }
    async Task Quiet(TimeSpan span) { for (var left = span; left > TimeSpan.Zero; left -= TurnSettle.SilentCheck) { await Check(left < TurnSettle.SilentCheck ? left : TurnSettle.SilentCheck); } }
    string? Silent() => adapter.TurnReport?.Fault;

    [Fact]
    public async Task A_turn_whose_completion_is_lost_faults_turn_silent_stays_open_and_its_next_activity_clears_it()
    {
        await Silenced();
        await Quiet(TurnSettle.SilentAfter - TimeSpan.FromSeconds(1));
        Assert.Null(Silent()); // nothing held: SilentAfter applies
        await Check(TimeSpan.FromSeconds(1));
        Assert.Equal(("turn_1", "turn-silent"), adapter.TurnReport is { } t ? (t.Turn, t.Fault) : default);
        Assert.Equal("turn_1", (await adapter.NegotiateAsync(default)).Snapshot.TurnId); // nothing ended or settled
        var held = adapter.SendAsync(Env("second"), default);
        Assert.True(await server.Silent() && !held.IsCompleted); // nothing sent
        server.Delta("turn_1");
        Assert.Equal<string>(["negotiated", "turn-start", "fault:turn-silent", "turn-heard", "ingested"], await Events(5));
        Assert.Null(Silent());
        await Quiet(TurnSettle.SilentHeld - TimeSpan.FromSeconds(1));
        Assert.Null(Silent());
        await Check(TimeSpan.FromSeconds(1)); // a prompt held: SilentHeld applies
        Assert.Equal("turn-silent", Silent());
        server.Completed("turn_1", "completed");
        await Started("second");
        Assert.Null(adapter.TurnReport);
        Assert.Equal(0, clock.Open); // the turn's end stops its checks
    }

    // An item started before the turn/start answer is the turn's once it is answered: it keeps the turn from silence until it completes.
    [Fact]
    public async Task An_item_started_before_the_turn_start_answer_is_not_silence()
    {
        adapter = new(new CodexClient(server), @"C:\work", wait: clock.Wait) { Clock = () => now };
        await Ready();
        var admission = adapter.SendAsync(Env("first"), default);
        var start = await Started("first");
        server.Item("turn_1");
        server.Reply(start, """{"turn":{"id":"turn_1","status":"inProgress"}}""");
        await admission.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.Pending(TurnSettle.SilentCheck);
        await Quiet(TurnSettle.SilentAfter + TimeSpan.FromMinutes(1));
        Assert.Null(Silent());
        server.ItemDone("turn_1");
        for (var i = 0; i < TurnSettle.SilentAfter / TurnSettle.SilentCheck + 10 && Silent() is null; i++) { await Check(TurnSettle.SilentCheck); }
        Assert.Equal("turn-silent", Silent());
    }

    // An item started and completed before the turn/start answer, with the early buffer full, is not left running (it would hide silence).
    [Fact]
    public async Task An_item_completed_before_the_turn_start_answer_at_capacity_is_not_left_running()
    {
        adapter = new(new CodexClient(server), @"C:\work", capacity: 1, wait: clock.Wait) { Clock = () => now };
        await Ready();
        var admission = adapter.SendAsync(Env("first"), default);
        var start = await Started("first");
        server.Item("turn_1");
        server.ItemDone("turn_1");
        server.Reply(start, """{"turn":{"id":"turn_1","status":"inProgress"}}""");
        await admission.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.Pending(TurnSettle.SilentCheck);
        for (var i = 0; i < TurnSettle.SilentAfter / TurnSettle.SilentCheck + 10 && Silent() is null; i++) { await Check(TurnSettle.SilentCheck); }
        Assert.Equal("turn-silent", Silent());
    }

    // A question opened on a turn already faulted clears the fault at the next check: the turn waits on a person.
    [Fact]
    public async Task A_question_opened_on_a_silent_turn_clears_its_fault()
    {
        await Silenced();
        await Quiet(TurnSettle.SilentAfter);
        Assert.Equal("turn-silent", Silent());
        server.Say("""{"id":7,"method":"item/tool/requestUserInput","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"item_9","isBlocking":true,"questions":[{"id":"size","header":"Size","question":"Which size?","isOther":false,"isSecret":false,"options":[{"label":"Small","description":"Compact"}]}]}}""");
        for (var i = 0; i < 10 && Silent() is not null; i++) { await Check(TurnSettle.SilentCheck); }
        Assert.Null(Silent());
    }

    // A long command streams nothing while it runs: an item started and not completed keeps the turn from silence; a clock jump adds at most SilentGap.
    [Fact]
    public async Task A_running_item_is_not_silence_and_a_clock_jump_counts_at_most_one_gap()
    {
        await Silenced();
        await Check(TimeSpan.FromHours(8));
        await Check(-TimeSpan.FromHours(1));
        Assert.Null(Silent());
        await Quiet(TurnSettle.SilentAfter - TurnSettle.SilentGap - TimeSpan.FromSeconds(1));
        Assert.Null(Silent());
        await Check(TimeSpan.FromSeconds(1));
        Assert.Equal("turn-silent", Silent());
        server.Item("turn_1");
        Assert.Equal<string>(["fault:turn-silent", "turn-heard", "ingested"], (await Events(5))[^3..]);
        await Quiet(TurnSettle.SilentAfter * 2);
        Assert.Null(Silent());
        await server.Handled(() => server.ItemDone("turn_1")); // the client has read it before any check counts: silent within a few checks of the bound
        for (var i = 0; i < TurnSettle.SilentAfter / TurnSettle.SilentCheck + 10 && Silent() is null; i++) { await Check(TurnSettle.SilentCheck); }
        Assert.Equal("turn-silent", Silent());
    }
}
