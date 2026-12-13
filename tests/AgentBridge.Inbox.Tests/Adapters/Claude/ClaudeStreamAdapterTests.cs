using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Claude;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// Plays Claude Code's stream-JSON side in memory (user messages in; assistant, result and control_response lines out); never a live CLI.
public sealed class ClaudeStreamAdapterTests
{
    sealed class FakeCli : IAcpLines
    {
        readonly Channel<string> toClient = Channel.CreateUnbounded<string>(), fromClient = Channel.CreateUnbounded<string>();
        public bool FailWrites; // the stream stays open but writes fail
        public string? DuringUser; // a line delivered and handled while a user message's write is still in progress
        public Task? CloseDuringUser; // then the stream closes, and the write completes only once this does
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct) => await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null;
        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            if (FailWrites) { throw new IOException("write failed"); }
            if (DuringUser is { } json && line.StartsWith("{\"type\":\"user\"", StringComparison.Ordinal)) { Say(json); DuringUser = null; if (CloseDuringUser is { } hold) { Close(); await hold; } }
            while (toClient.Reader.Count > 0) { await Task.Delay(5, ct); } // a line is read only after earlier ones were handled
            await fromClient.Writer.WriteAsync(line, ct);
        }
        public async Task<JsonElement> Next() => JsonDocument.Parse(await fromClient.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).RootElement;
        public async Task<bool> Silent() { await Task.Delay(50); return !fromClient.Reader.TryPeek(out _); }
        public void Say(string json) => toClient.Writer.TryWrite(json);
        public void Ok(JsonElement control) => Say("""{"type":"control_response","response":{"subtype":"success","request_id":"ID","response":{}}}""".Replace("ID", control.GetProperty("request_id").GetString()));
        public const string Assistant = """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"ok"}]},"session_id":"s1"}""";
        public void Result(string subtype) => Say("""{"type":"result","subtype":"SUB","is_error":false,"session_id":"s1"}""".Replace("SUB", subtype));
        public void Close() => toClient.Writer.Complete();
    }
    readonly FakeCli cli = new();
    readonly ClaudeStreamAdapter adapter;
    public ClaudeStreamAdapterTests() => adapter = new(new ClaudeStreamClient(cli));
    static Envelope Env(string text, Guid? op = null, int pad = 0) => Encoding.UTF8.GetBytes(text + new string('x', pad)) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append, MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;
    async Task<Negotiation> Ready()
    {
        var negotiate = adapter.NegotiateAsync(default);
        var init = await cli.Next();
        Assert.Equal(("control_request", "initialize"), (init.GetProperty("type").GetString(), init.GetProperty("request").GetProperty("subtype").GetString()));
        cli.Say("""{"type":"system","subtype":"init","session_id":"s1"}""");
        cli.Ok(init);
        return await negotiate;
    }
    async Task Wrote(string text)
    {
        var m = await cli.Next();
        Assert.Equal(("user", "user", "text", text), (m.GetProperty("type").GetString(), m.GetProperty("message").GetProperty("role").GetString(),
            m.GetProperty("message").GetProperty("content")[0].GetProperty("type").GetString(), m.GetProperty("message").GetProperty("content")[0].GetProperty("text").GetString()));
    }
    Task<List<string>> Events(int count) => adapter.SubscribeAsync(0, default).Take(count).Select(e => e.Kind).ToListAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task Negotiation_declares_session_cancel_only_and_a_send_while_idle_is_one_turn_through_its_result()
    {
        var caps = (await Ready()).Capabilities;
        Assert.Equal((true, false), (caps.Allows(Cap.Append) && caps.Allows(Cap.NextTurn), caps.Allows(Cap.Steer) || caps.Allows(Cap.Answer) || caps.Allows(Cap.EffectTimeFencing)));
        Assert.Equal((Support.Qualified, "session", "cancel-unknown-only"), (caps.Declared[Cap.CancelScope].Level, caps.Declared[Cap.CancelScope].Reason, caps.Declared[Cap.CancelTurn].Reason));
        Assert.Equal((Outcome.Unsupported, true, "unsupported:max-input-bytes"), await adapter.SendAsync(Env("", pad: 256 * 1024 + 1), default) is var big ? (big.Outcome, big.ProvenNoEffect, big.Reason) : default);
        var env = Env("hello");
        var admitted = await adapter.SendAsync(env, default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), (admitted.Outcome, admitted.State));
        await Wrote("hello");
        Assert.Equal(admitted, await adapter.SendAsync(env, default));
        Assert.Equal((Outcome.Refused, S.IdentityConflict), await adapter.SendAsync(Env("other", env.Fields.OperationId), default) is var c ? (c.Outcome, c.State) : default);
        Assert.Equal(admitted.NativeId, (await adapter.NegotiateAsync(default)).Snapshot.TurnId);
        cli.Say("""{"type":"system","subtype":"status"}"""); // not turn content
        cli.Result("success");
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:success"], await Events(3));
        Assert.Equal((Outcome.Evidence, S.Processed), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
        Assert.Equal(Outcome.AlreadyCompleted, (await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, admitted.NativeId!, 0, CancelScope.Session, default)).Outcome);
        Assert.True(await cli.Silent());
    }
    [Fact]
    public async Task Sends_during_a_turn_wait_in_fifo_order_and_lines_read_during_the_write_count_for_it()
    {
        await Ready();
        cli.DuringUser = FakeCli.Assistant;
        var firstEnv = Env("first");
        var first = adapter.SendAsync(firstEnv, default);
        await Wrote("first");
        var (second, third) = (adapter.SendAsync(Env("second"), default), adapter.SendAsync(Env("third"), default));
        Assert.True(await cli.Silent() && !second.IsCompleted && !third.IsCompleted);
        cli.DuringUser = """{"type":"result","subtype":"success"}"""; // the second turn's result is read before its write completes
        cli.Result("error_during_execution");
        await Wrote("second");
        Assert.Equal(Outcome.Admitted, (await second.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        await Wrote("third");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:error_during_execution", "turn-start", "turn-end:success"], await Events(6));
        // An error result started from the input but does not prove it processed.
        Assert.Equal((Outcome.Evidence, S.RuntimeIngested), await adapter.QueryOutcomeAsync(firstEnv.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
    }
    [Fact]
    public async Task A_result_and_a_close_read_during_the_write_still_settle_the_turn_processed()
    {
        await Ready();
        var release = new TaskCompletionSource();
        (cli.DuringUser, cli.CloseDuringUser) = ("""{"type":"result","subtype":"success"}""", release.Task);
        var env = Env("last");
        var send = adapter.SendAsync(env, default);
        Assert.Equal<string>(["negotiated", "unknown"], await Events(2)); // the close is handled before the write completes
        release.SetResult();
        Assert.Equal(Outcome.Admitted, (await send.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.Equal<string>(["negotiated", "unknown", "turn-start", "turn-end:success"], await Events(4));
        Assert.Equal((Outcome.Evidence, S.Processed), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
    }
    [Fact]
    public async Task Cancel_interrupts_and_an_aborted_result_stays_cancel_unknown_and_replays()
    {
        await Ready();
        var turn = (await adapter.SendAsync(Env("long"), default).WaitAsync(TimeSpan.FromSeconds(5))).NativeId!;
        await Wrote("long");
        Assert.Equal((Outcome.Stale, Outcome.Unsupported, Outcome.Stale), ((await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "claude-turn-9", 0, CancelScope.Session, default)).Outcome,
            (await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Turn, default)).Outcome,
            (await adapter.CancelAsync(Guid.NewGuid(), Guid.NewGuid(), turn, 0, CancelScope.Session, default)).Outcome));
        cli.Say(FakeCli.Assistant);
        var cancel = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default);
        var interrupt = await cli.Next();
        Assert.Equal(("control_request", "interrupt"), (interrupt.GetProperty("type").GetString(), interrupt.GetProperty("request").GetProperty("subtype").GetString()));
        cli.Result("error_during_execution"); // the interrupt's answer is withheld: the turn's result decides
        var c = await cancel.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((Outcome.CancelUnknown, S.CancelUnknown, "cancel-unknown-only:no-ownership-proof"), (c.Outcome, c.State, c.Reason));
        Assert.Same(c, await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default));
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:error_during_execution"], await Events(4));
        Assert.True(await cli.Silent());
    }
    // Neither waits for a result that will not come: an answered interrupt then a closed stream, or an interrupt that cannot be written.
    [Theory]
    [InlineData(false, "outcome-unknown:turn-end")]
    [InlineData(true, "outcome-unknown:IOException")]
    public async Task A_cancel_settles_cancel_unknown_when_the_stream_closes_or_the_interrupt_fails(bool failWrite, string reason)
    {
        await Ready();
        var turn = (await adapter.SendAsync(Env("long"), default).WaitAsync(TimeSpan.FromSeconds(5))).NativeId!;
        await Wrote("long");
        cli.FailWrites = failWrite;
        var cancel = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default);
        if (!failWrite) { cli.Ok(await cli.Next()); cli.Close(); }
        Assert.Equal((Outcome.CancelUnknown, reason), await cancel.WaitAsync(TimeSpan.FromSeconds(5)) is var c ? (c.Outcome, c.Reason) : default);
    }
    [Fact]
    public async Task A_failed_write_blocks_dispatch_then_a_closed_stream_refuses_held_work_without_effect()
    {
        await Ready();
        cli.FailWrites = true;
        var env = Env("lost");
        Assert.Equal(Outcome.Unknown, (await adapter.SendAsync(env, default).WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        cli.FailWrites = false;
        var held = adapter.SendAsync(Env("held"), default);
        Assert.True(await cli.Silent() && !held.IsCompleted);
        cli.Close();
        Assert.Equal((Outcome.Refused, true, "claude:transport-closed"), await held.WaitAsync(TimeSpan.FromSeconds(5)) is var h ? (h.Outcome, h.ProvenNoEffect, h.Reason) : default);
        Assert.Equal((Outcome.Unknown, "reconciling"), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.Reason) : default);
        Assert.Equal<string>(["negotiated", "unknown", "unknown"], await Events(3));
    }
}
