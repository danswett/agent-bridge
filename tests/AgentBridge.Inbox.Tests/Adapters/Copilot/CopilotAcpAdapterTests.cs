using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// Plays the ACP agent side in memory with the spec's JSON shapes (https://agentclientprotocol.com/protocol/v1/prompt-turn); never a live runtime.
public sealed class CopilotAcpAdapterTests
{
    sealed class FakeAgent : IAcpLines
    {
        readonly Channel<string> toClient = Channel.CreateUnbounded<string>(), fromClient = Channel.CreateUnbounded<string>();
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct) => await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null;
        public ValueTask WriteLineAsync(string line, CancellationToken ct) => fromClient.Writer.WriteAsync(line, ct);
        public async Task<JsonElement> Next() => JsonDocument.Parse(await fromClient.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).RootElement;
        public async Task<bool> Silent() { await Task.Delay(50); return !fromClient.Reader.TryPeek(out _); }
        public void Say(string json) => toClient.Writer.TryWrite(json);
        public void Reply(JsonElement request, string result) => Say($$"""{"jsonrpc":"2.0","id":{{request.GetProperty("id").GetInt64()}},"result":""" + result + "}");
        public void Update(string kind) => Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"KIND","content":{"type":"text","text":"ok"}}}}""".Replace("KIND", kind));
        public void Close() => toClient.Writer.Complete();
    }

    readonly FakeAgent agent = new();
    readonly CopilotAcpAdapter adapter;
    public CopilotAcpAdapterTests() => adapter = new(new AcpClient(agent), @"C:\work");

    static Envelope Env(string text, Guid? op = null, int pad = 0)
    {
        var bytes = Encoding.UTF8.GetBytes(text + new string('x', pad));
        return Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct", new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append,
            MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes,
            DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null));
    }

    async Task<Negotiation> Ready()
    {
        var negotiate = adapter.NegotiateAsync(default);
        var init = await agent.Next();
        Assert.Equal(("initialize", 1), (init.GetProperty("method").GetString(), init.GetProperty("params").GetProperty("protocolVersion").GetInt32()));
        agent.Reply(init, """{"protocolVersion":1,"agentCapabilities":{"loadSession":true},"authMethods":[]}""");
        var (session, p) = await agent.Next() is var s ? (s, s.GetProperty("params")) : default;
        Assert.Equal(("session/new", @"C:\work", 0), (session.GetProperty("method").GetString(), p.GetProperty("cwd").GetString(), p.GetProperty("mcpServers").GetArrayLength()));
        agent.Reply(session, """{"sessionId":"sess_1"}""");
        return await negotiate;
    }

    async Task<JsonElement> Prompted(string text)
    {
        var (prompt, p) = await agent.Next() is var m ? (m, m.GetProperty("params")) : default;
        Assert.Equal(("session/prompt", "sess_1", "text", text), (prompt.GetProperty("method").GetString(), p.GetProperty("sessionId").GetString(),
            p.GetProperty("prompt")[0].GetProperty("type").GetString(), p.GetProperty("prompt")[0].GetProperty("text").GetString()));
        return prompt;
    }

    Task<List<string>> Events(int count) => adapter.SubscribeAsync(0, default).Take(count).Select(e => e.Kind).ToListAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task Negotiation_initializes_creates_a_session_and_declares_steer_unsupported()
    {
        var n = await Ready();
        var caps = n.Capabilities.Declared;
        Assert.Equal((Support.Unsupported, "acp:one-prompt-per-turn"), (caps[Cap.Steer].Level, caps[Cap.Steer].Reason));
        Assert.Equal((Support.Qualified, "session"), (caps[Cap.CancelScope].Level, caps[Cap.CancelScope].Reason));
        Assert.True(n.Capabilities.Allows(Cap.Append) && n.Capabilities.Allows(Cap.NextTurn));
        Assert.False(n.Capabilities.Allows(Cap.NextEligibleBoundary) || n.Capabilities.Allows(Cap.Answer) || n.Capabilities.Allows(Cap.EffectTimeFencing));
        Assert.Equal((256 * 1024, (string?)null, adapter.RuntimeEpoch), (n.Capabilities.MaxInputBytes, n.Snapshot.TurnId, n.RuntimeEpoch));
        Assert.Equal((Outcome.Unsupported, true), await adapter.SteerAsync(Env("now"), default) is var s ? (s.Outcome, s.ProvenNoEffect) : default);
        Assert.True(await agent.Silent());
    }
    [Fact]
    public async Task Send_while_idle_prompts_and_tracks_admission_ingestion_and_turn_end()
    {
        await Ready();
        var env = Env("hello");
        var admitted = await adapter.SendAsync(env, default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), (admitted.Outcome, admitted.State));
        var prompt = await Prompted("hello");
        Assert.Equal(admitted.NativeId, (await adapter.NegotiateAsync(default)).Snapshot.TurnId);
        agent.Update("agent_message_chunk");
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["turn-start", "ingested", "turn-end:end_turn"], await Events(3));
        Assert.Equal((Outcome.Evidence, S.Processed), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
        Assert.Equal(Outcome.AlreadyCompleted, (await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, admitted.NativeId!, 0, CancelScope.Session, default)).Outcome);
        Assert.True(await agent.Silent());
    }
    [Fact]
    public async Task Sends_while_a_turn_runs_are_held_never_refused_or_typed_then_submitted_in_fifo_order()
    {
        await Ready();
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var (second, third) = (adapter.SendAsync(Env("second"), default), adapter.SendAsync(Env("third"), default));
        Assert.True(await agent.Silent());
        Assert.False(second.IsCompleted || third.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        var next = await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await second.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.True(await agent.Silent());
        Assert.False(third.IsCompleted);
        agent.Reply(next, """{"stopReason":"max_tokens"}""");
        await Prompted("third");
        Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), await third.WaitAsync(TimeSpan.FromSeconds(5)) is var r ? (r.Outcome, r.State) : default);
    }
    [Fact]
    public async Task Transport_close_mid_turn_is_reconciling_and_unknown_never_idle_or_ended()
    {
        await Ready();
        var env = Env("working");
        await adapter.SendAsync(env, default);
        await Prompted("working");
        var held = adapter.SendAsync(Env("held"), default);
        agent.Close();
        Assert.Equal((Outcome.Refused, true, "acp:transport-closed"), await held.WaitAsync(TimeSpan.FromSeconds(5)) is var h ? (h.Outcome, h.ProvenNoEffect, h.Reason) : default);
        Assert.Equal<string>(["turn-start", "unknown"], await Events(2));
        Assert.Equal((Outcome.Unknown, S.ProviderAdmitted), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
    }
    [Fact]
    public async Task Duplicate_operation_is_idempotent_and_conflicting_reuse_is_identity_conflict()
    {
        await Ready();
        var env = Env("once");
        var first = await adapter.SendAsync(env, default);
        Assert.Equal(first, await adapter.SendAsync(env, default));
        var conflict = await adapter.SendAsync(Env("other", env.Fields.OperationId), default);
        Assert.Equal((Outcome.Refused, true, S.IdentityConflict), (conflict.Outcome, conflict.ProvenNoEffect, conflict.State));
        await Prompted("once");
        Assert.True(await agent.Silent());
    }
    [Fact]
    public async Task Cancel_sends_session_cancel_and_maps_the_cancelled_stop_reason()
    {
        await Ready();
        var turn = (await adapter.SendAsync(Env("long"), default)).NativeId!;
        var prompt = await Prompted("long");
        Assert.Equal(Outcome.Stale, (await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "acp-turn-9", 0, CancelScope.Session, default)).Outcome);
        Assert.Equal(Outcome.Unsupported, (await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Turn, default)).Outcome);
        var cancel = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default);
        var note = await agent.Next();
        Assert.Equal(("session/cancel", "sess_1", false), (note.GetProperty("method").GetString(), note.GetProperty("params").GetProperty("sessionId").GetString(), note.TryGetProperty("id", out _)));
        agent.Reply(prompt, """{"stopReason":"cancelled"}""");
        Assert.Equal((Outcome.Cancelled, S.Cancelled), await cancel.WaitAsync(TimeSpan.FromSeconds(5)) is var c ? (c.Outcome, c.State) : default);
        Assert.Equal<string>(["turn-start", "turn-end:cancelled"], await Events(2));
    }
    [Fact]
    public async Task Oversized_payload_is_refused_without_effect()
    {
        await Ready();
        var r = await adapter.SendAsync(Env("", pad: 256 * 1024 + 1), default);
        Assert.Equal((Outcome.Unsupported, true, "unsupported:max-input-bytes"), (r.Outcome, r.ProvenNoEffect, r.Reason));
        Assert.True(await agent.Silent());
    }
}
