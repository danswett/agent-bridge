using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Codex;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// Steering (inbox-contract §5a), the Codex adapter: turn/steer into the open turn and only that turn. The test names are the
// contract's own list, which every adapter must pass against its fake runtime. turn/steer's shape is the app-server's generated
// schema (TurnSteerParams, TurnSteerResponse); the server is played in memory.
public sealed class CodexSteerTests
{
    sealed class FakeServer : IAcpLines
    {
        readonly Channel<string> toClient = Channel.CreateUnbounded<string>(), fromClient = Channel.CreateUnbounded<string>();
        public bool FailWrites;
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct) => await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null;
        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            if (FailWrites) { throw new IOException("write failed"); }
            while (toClient.Reader.Count > 0) { await Task.Delay(5, ct); }
            await fromClient.Writer.WriteAsync(line, ct);
        }
        public async Task<string> NextLine() => await fromClient.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public async Task<bool> Silent() { await Task.Delay(50); return !fromClient.Reader.TryPeek(out _); }
        public void Say(string json) => toClient.Writer.TryWrite(json);
        public void Reply(string request, string result) => Say($$"""{"id":{{JsonDocument.Parse(request).RootElement.GetProperty("id").GetInt64()}},"result":""" + result + "}");
        public void Fail(string request, int code, string message) => Say("{\"id\":" + JsonDocument.Parse(request).RootElement.GetProperty("id").GetInt64() + ",\"error\":{\"code\":" + code + ",\"message\":\"" + message + "\"}}");
        public void Completed(string turn, string status) => Say("""{"method":"turn/completed","params":{"threadId":"thr_1","turn":{"id":"TURN","status":"STATUS"}}}""".Replace("TURN", turn).Replace("STATUS", status));
    }
    readonly FakeServer server = new();
    readonly CodexAppServerAdapter adapter;
    public CodexSteerTests() : this(CodexAppServerAdapter.Capacity) { }
    CodexSteerTests(int capacity) => adapter = new(new CodexClient(server), @"C:\work", capacity: capacity);

    static Envelope Append(string text, Guid? op = null) => Encoding.UTF8.GetBytes(text) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append, MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;
    // The keeper's steer: an urgent append's payload with the turn it read from the adapter.
    static Envelope Steer(string text, string turn = "turn_1", Guid? op = null) => Encoding.UTF8.GetBytes(text) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct",
        new("ls", AddressMode.Exact, Guid.NewGuid()), Guid.Empty, 1, 1, Verb.Steer, MessageClass.Urgent, Schedule.NextEligibleBoundary, turn, 0, null, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Agent, "pc", "s1")) : null!;

    async Task Negotiated()
    {
        var negotiate = adapter.NegotiateAsync(default);
        server.Reply(await server.NextLine(), """{"userAgent":"codex"}""");
        await server.NextLine();
        server.Reply(await server.NextLine(), """{"thread":{"id":"thr_1"},"model":"gpt"}""");
        await negotiate;
    }
    async Task InTurn(string turn = "turn_1")
    {
        await Negotiated();
        var send = adapter.SendAsync(Append("plan it"), default);
        server.Reply(await server.NextLine(), """{"turn":{"id":"TURN"}}""".Replace("TURN", turn));
        await send;
    }
    // Bounded: a steer that waits on a server that will never answer is a failure here, not a hang.
    Task<AdapterResult> Steered(Envelope envelope) => adapter.SteerAsync(envelope, default).WaitAsync(TimeSpan.FromSeconds(5));
    Task<List<RuntimeEvent>> Events(int count) => adapter.SubscribeAsync(0, default).Take(count).ToListAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    async Task<RuntimeSnapshot> Snapshot() => (await adapter.NegotiateAsync(default)).Snapshot;

    [Fact]
    public async Task A_steer_into_the_open_turn_is_written_once_to_that_turn_and_is_admitted_with_its_turn_id()
    {
        await InTurn();
        var envelope = Steer("stop after step two");

        var steering = Steered(envelope);
        var line = await server.NextLine();
        server.Reply(line, """{"turnId":"turn_1"}""");
        var result = await steering;

        Assert.Equal("""{"id":3,"method":"turn/steer","params":{"threadId":"thr_1","input":[{"type":"text","text":"stop after step two"}],"expectedTurnId":"turn_1","clientUserMessageId":"ID"}}""".Replace("ID", envelope.Fields.OperationId.ToString("D")), line);
        Assert.Equal((Outcome.Admitted, "turn_1", S.ProviderAdmitted), (result.Outcome, result.NativeId, result.State));
        Assert.True(await server.Silent());
        var steered = (await Events(3))[^1];
        Assert.Equal(("steered", envelope.Fields.OperationId, "turn_1"), (steered.Kind, steered.OperationId, steered.TurnId));
    }

    [Fact]
    public async Task A_steer_naming_a_turn_that_has_ended_writes_nothing_and_is_stale_proven_no_effect()
    {
        await InTurn();
        server.Completed("turn_1", "completed");
        await Task.Delay(60);

        var result = await Steered(Steer("too late"));

        Assert.Equal((Outcome.Stale, "stale:turn", true, S.RejectedStale), (result.Outcome, result.Reason, result.ProvenNoEffect, result.State));
        Assert.True(await server.Silent());
        // And one aimed at another turn than the open one, the same.
        var second = new CodexSteerTests();
        await second.InTurn("turn_2");
        Assert.Equal(Outcome.Stale, (await second.Steered(Steer("wrong turn", "turn_1"))).Outcome);
        Assert.True(await second.server.Silent());
    }

    [Fact]
    public async Task A_steer_with_no_turn_open_writes_nothing_and_is_stale_it_never_starts_a_turn()
    {
        await Negotiated();

        var result = await Steered(Steer("anyone there"));

        Assert.Equal((Outcome.Stale, "stale:turn", true), (result.Outcome, result.Reason, result.ProvenNoEffect));
        Assert.True(await server.Silent());
        Assert.Null((await Snapshot()).TurnId);
    }

    [Fact]
    public async Task A_steer_never_writes_a_cancel_or_an_interrupt()
    {
        await InTurn();
        var steering = Steered(Steer("urgent: read this"));
        var line = await server.NextLine();
        server.Reply(line, """{"turnId":"turn_1"}""");
        await steering;

        Assert.DoesNotContain("interrupt", line);
        Assert.DoesNotContain("cancel", line);
        Assert.True(await server.Silent());
        // The turn it went into is still the open one.
        Assert.Equal("turn_1", (await Snapshot()).TurnId);
    }

    [Fact]
    public async Task The_same_steer_again_shares_the_one_attempt_and_the_same_id_with_another_payload_is_an_identity_conflict()
    {
        await InTurn();
        var op = Guid.NewGuid();
        var envelope = Steer("once", op: op);

        var first = Steered(envelope);
        var again = Steered(envelope);
        server.Reply(await server.NextLine(), """{"turnId":"turn_1"}""");
        var conflicting = await Steered(Steer("twice", op: op));

        Assert.Equal((Outcome.Admitted, Outcome.Admitted), ((await first).Outcome, (await again).Outcome));
        Assert.Equal((Outcome.Refused, "identity-conflict"), (conflicting.Outcome, conflicting.Reason));
        Assert.True(await server.Silent());
    }

    [Fact]
    public async Task A_steer_whose_write_fails_is_unknown_and_is_not_written_again()
    {
        await InTurn();
        var envelope = Steer("did it land");
        server.FailWrites = true;

        var result = await Steered(envelope);
        server.FailWrites = false;
        var again = await Steered(envelope);

        Assert.Equal((Outcome.Unknown, Outcome.Unknown), (result.Outcome, again.Outcome));
        Assert.False(result.ProvenNoEffect);
        Assert.True(await server.Silent());
        Assert.Equal(Outcome.Unknown, (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)).Outcome);
    }

    [Fact]
    public async Task The_payload_reaches_the_runtime_byte_for_byte()
    {
        await InTurn();
        const string text = "say \"hi\"\nthen caf\u00E9 \u2192 \u65E5\u672C \\ end";

        var steering = Steered(Steer(text));
        var line = await server.NextLine();
        server.Reply(line, """{"turnId":"turn_1"}""");
        await steering;

        Assert.Equal(text, JsonDocument.Parse(line).RootElement.GetProperty("params").GetProperty("input")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task The_snapshot_says_idle_and_working_and_never_background()
    {
        await Negotiated();
        Assert.Equal((TurnPhase.Idle, (string?)null), ((await Snapshot()).Phase, (await Snapshot()).TurnId));

        var send = adapter.SendAsync(Append("plan it"), default);
        server.Reply(await server.NextLine(), """{"turn":{"id":"turn_1"}}""");
        await send;
        Assert.Equal((TurnPhase.Working, "turn_1"), ((await Snapshot()).Phase, (await Snapshot()).TurnId));

        server.Completed("turn_1", "completed");
        await Task.Delay(60);
        Assert.Equal(TurnPhase.Idle, (await Snapshot()).Phase);
    }

    [Fact]
    public async Task The_capability_table_says_exactly_what_the_tests_above_show()
    {
        await Negotiated();
        var caps = (await adapter.NegotiateAsync(default)).Capabilities;
        Assert.Equal((Support.Qualified, "codex:turn-steer"), (caps.Declared[Cap.Steer].Level, caps.Declared[Cap.Steer].Reason));
        Assert.Equal((Support.Qualified, "codex:turn-steer"), (caps.Declared[Cap.NextEligibleBoundary].Level, caps.Declared[Cap.NextEligibleBoundary].Reason));
        Assert.Equal((Support.Qualified, "codex:expected-turn-checked-by-server"), (caps.Declared[Cap.EffectTimeFencing].Level, caps.Declared[Cap.EffectTimeFencing].Reason));
        Assert.Equal(("codex:no-background-phase", "codex:not-yet-observed", "codex:not-observed"),
            (caps.Declared[Cap.BackgroundPhase].Reason, caps.Declared[Cap.SafePoints].Reason, caps.Declared[Cap.ConcurrentOwnerInput].Reason));
        Assert.False(caps.Allows(Cap.BackgroundPhase) || caps.Allows(Cap.SafePoints) || caps.Allows(Cap.ConcurrentOwnerInput));
        // So the host's own gate lets an urgent, next-eligible-boundary steer through, and nothing it could not before.
        Assert.Null(caps.Missing(Steer("x")));
    }

    [Fact]
    public async Task A_steered_message_is_runtime_ingested_only_on_evidence_that_names_it_and_processed_only_at_its_turns_end()
    {
        await InTurn();
        var envelope = Steer("stop after step two");
        var id = envelope.Fields.OperationId;
        var steering = Steered(envelope);
        server.Reply(await server.NextLine(), """{"turnId":"turn_1"}""");
        await steering;
        Assert.Equal(S.ProviderAdmitted, (await adapter.QueryOutcomeAsync(id, default)).State);

        // The turn goes on, and items arrive that are not this message: another user message, one with no client id, one for another turn.
        server.Say("""{"method":"item/started","params":{"threadId":"thr_1","turnId":"turn_1","item":{"type":"agentMessage","id":"m1"}}}""");
        server.Say("""{"method":"item/started","params":{"threadId":"thr_1","turnId":"turn_1","item":{"type":"userMessage","id":"u0","clientId":null}}}""");
        server.Say("""{"method":"item/started","params":{"threadId":"thr_1","turnId":"turn_1","item":{"type":"userMessage","id":"u1","clientId":"OTHER"}}}""".Replace("OTHER", Guid.NewGuid().ToString("D")));
        server.Say("""{"method":"item/started","params":{"threadId":"thr_1","turnId":"turn_9","item":{"type":"userMessage","id":"u2","clientId":"ID"}}}""".Replace("ID", id.ToString("D")));
        await Task.Delay(60);
        Assert.Equal(S.ProviderAdmitted, (await adapter.QueryOutcomeAsync(id, default)).State);

        server.Say("""{"method":"item/completed","params":{"threadId":"thr_1","turnId":"turn_1","item":{"type":"userMessage","id":"u3","clientId":"ID"}}}""".Replace("ID", id.ToString("D")));
        await Task.Delay(60);
        Assert.Equal((Outcome.Evidence, S.RuntimeIngested), (await adapter.QueryOutcomeAsync(id, default)) is var q ? (q.Outcome, q.State) : default);

        server.Completed("turn_1", "completed");
        await Task.Delay(60);
        Assert.Equal(S.Processed, (await adapter.QueryOutcomeAsync(id, default)).State);
        var kinds = (await Events(7)).Where(e => e.OperationId == id).Select(e => e.Kind);
        Assert.Equal(["steered", "ingested", "processed"], kinds);
    }

    // Admission is not ingestion: with no item naming it, even a completed turn does not make it processed.
    [Theory]
    [InlineData("completed")]
    [InlineData("interrupted")]
    [InlineData("failed")]
    public async Task A_steered_message_with_no_item_naming_it_is_never_processed_whatever_its_turns_end(string status)
    {
        await InTurn();
        var envelope = Steer("stop after step two");
        var steering = Steered(envelope);
        server.Reply(await server.NextLine(), """{"turnId":"turn_1"}""");
        await steering;

        server.Completed("turn_1", status);
        await Task.Delay(60);

        Assert.Equal(S.ProviderAdmitted, (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)).State);
    }

    // The server's own fence: the turn ended between this adapter's look and the server's. Its error is the proof nothing was steered,
    // and the same message may then be sent by the other door.
    [Fact]
    public async Task A_steer_the_server_refuses_is_refused_with_no_effect_and_may_be_tried_again()
    {
        await InTurn();
        var envelope = Steer("just too late");

        var steering = Steered(envelope);
        server.Fail(await server.NextLine(), -32600, "expected active turn id `turn_1` but found `turn_2`");
        var result = await steering;

        Assert.Equal((Outcome.Refused, "codex:turn-steer-refused:-32600", true), (result.Outcome, result.Reason, result.ProvenNoEffect));
        Assert.Equal("unknown-operation", (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)).Reason);
        var again = Steered(envelope);
        server.Reply(await server.NextLine(), """{"turnId":"turn_1"}""");
        Assert.Equal(Outcome.Admitted, (await again).Outcome);
    }

    // Any other error does not prove the message missed the turn (an internal error may follow queueing): unknown, kept, never sent again.
    [Theory]
    [InlineData(-32603, "failed to steer turn: boom")]
    [InlineData(-32600, "something else")]
    public async Task A_steer_failing_with_any_other_error_is_unknown_and_is_not_written_again(int code, string message)
    {
        await InTurn();
        var envelope = Steer("did it land");

        var steering = Steered(envelope);
        server.Fail(await server.NextLine(), code, message);
        var result = await steering;

        Assert.Equal((Outcome.Unknown, $"outcome-unknown:turn-steer-error:{code}", false), (result.Outcome, result.Reason, result.ProvenNoEffect));
        Assert.Equal(Outcome.Unknown, (await Steered(envelope)).Outcome);
        Assert.True(await server.Silent());
        Assert.Equal(Outcome.Unknown, (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)).Outcome);
    }

    // One operation, one door: an id a steer holds cannot then be sent as an ordinary message.
    [Fact]
    public async Task A_steers_id_sent_again_as_a_message_is_an_identity_conflict_and_writes_nothing()
    {
        await InTurn();
        var op = Guid.NewGuid();
        var steering = Steered(Steer("once", op: op));
        server.Reply(await server.NextLine(), """{"turnId":"turn_1"}""");
        await steering;

        var send = await adapter.SendAsync(Append("once", op), default).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal((Outcome.Refused, "identity-conflict"), (send.Outcome, send.Reason));
        server.Completed("turn_1", "completed");
        Assert.True(await server.Silent());
    }

    // The item naming it is evidence even while the turn/steer answer has not come.
    [Fact]
    public async Task A_steers_evidence_is_reported_before_its_answer_comes()
    {
        await InTurn();
        var envelope = Steer("stop after step two");
        _ = adapter.SteerAsync(envelope, default);
        await server.NextLine();

        server.Say("""{"method":"item/completed","params":{"threadId":"thr_1","turnId":"turn_1","item":{"type":"userMessage","id":"u3","clientId":"ID"}}}""".Replace("ID", envelope.Fields.OperationId.ToString("D")));
        await Task.Delay(60);

        Assert.Equal((Outcome.Evidence, S.RuntimeIngested), (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)) is var q ? (q.Outcome, q.State) : default);
    }

    // At capacity only a settled steer (admitted, its turn over) is reclaimed: one still in its turn, or unknown, is kept and the new one waits.
    [Fact]
    public async Task At_capacity_an_unsettled_steer_is_kept_and_the_new_one_is_backpressure()
    {
        var small = new CodexSteerTests(2);
        await small.InTurn();
        small.server.FailWrites = true;
        var lost = Steer("lost");
        Assert.Equal(Outcome.Unknown, (await small.Steered(lost)).Outcome);
        small.server.FailWrites = false;
        var first = small.Steered(Steer("one"));
        small.server.Reply(await small.server.NextLine(), """{"turnId":"turn_1"}""");
        Assert.Equal(Outcome.Admitted, (await first).Outcome);

        Assert.Equal("backpressure:adapter-capacity", (await small.Steered(Steer("two"))).Reason);
        Assert.True(await small.server.Silent());
        small.server.Completed("turn_1", "completed");
        var send = small.adapter.SendAsync(Append("next"), default);
        small.server.Reply(await small.server.NextLine(), """{"turn":{"id":"turn_2"}}""");
        await send;
        var third = small.Steered(Steer("three", "turn_2"));
        small.server.Reply(await small.server.NextLine(), """{"turnId":"turn_2"}""");
        Assert.Equal(Outcome.Admitted, (await third).Outcome);

        Assert.Equal("backpressure:adapter-capacity", (await small.Steered(Steer("four", "turn_2"))).Reason);
        Assert.Equal(Outcome.Unknown, (await small.adapter.QueryOutcomeAsync(lost.Fields.OperationId, default)).Outcome);
    }

    [Fact]
    public async Task An_answer_naming_another_turn_than_the_one_asked_for_is_unknown_never_admitted()
    {
        await InTurn();
        var steering = Steered(Steer("where did it go"));
        server.Reply(await server.NextLine(), """{"turnId":"turn_7"}""");

        var result = await steering;

        Assert.Equal((Outcome.Unknown, "outcome-unknown:another-turn"), (result.Outcome, result.Reason));
    }

    // turn/start during a turn steers into it (the adapter's own rule since X1), so a send must never become a steer by accident.
    [Fact]
    public async Task A_send_during_a_turn_still_waits_for_its_end_and_is_never_written_as_a_steer()
    {
        await InTurn();

        var later = adapter.SendAsync(Append("next thing"), default);

        Assert.True(await server.Silent());
        Assert.False(later.IsCompleted);
        server.Completed("turn_1", "completed");
        var line = await server.NextLine();
        Assert.Contains("\"turn/start\"", line);
        Assert.DoesNotContain("turn/steer", line);
    }
}