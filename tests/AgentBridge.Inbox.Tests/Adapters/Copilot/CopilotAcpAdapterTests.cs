using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    internal sealed class FakeAgent : IAcpLines
    {
        readonly Channel<string> toClient = Channel.CreateUnbounded<string>(), fromClient = Channel.CreateUnbounded<string>();
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct) => await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null;
        public string? DuringPrompt; // turn content delivered and handled while the prompt write is still in progress
        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            if (DuringPrompt is { } kind && line.Contains("\"session/prompt\"")) { Update(kind); Say("""{"jsonrpc":"2.0","method":"_ping"}"""); DuringPrompt = null; }
            while (toClient.Reader.Count > 0) { await Task.Delay(5, ct); } // a line is read only after earlier ones were handled
            await fromClient.Writer.WriteAsync(line, ct);
        }
        public async Task<JsonElement> Next() => JsonDocument.Parse(await fromClient.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).RootElement;
        public async Task<bool> Silent() { await Task.Delay(50); return !fromClient.Reader.TryPeek(out _); }
        public void Say(string json) => toClient.Writer.TryWrite(json);
        public void Reply(JsonElement request, string result) => Say($$"""{"jsonrpc":"2.0","id":{{request.GetProperty("id").GetInt64()}},"result":""" + result + "}");
        public void Update(string kind) => Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"KIND","content":{"type":"text","text":"ok"}}}}""".Replace("KIND", kind));
        public void Close() => toClient.Writer.Complete();
    }
    readonly FakeAgent agent = new();
    CopilotAcpAdapter adapter;
    public CopilotAcpAdapterTests() => adapter = new(new AcpClient(agent), @"C:\work");
    static Envelope Env(string text, Guid? op = null, int pad = 0) => Encoding.UTF8.GetBytes(text + new string('x', pad)) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append, MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;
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
        Assert.Null(adapter.SessionId);
        var n = await Ready();
        Assert.Equal("sess_1", adapter.SessionId);
        var caps = n.Capabilities.Declared;
        Assert.Equal((Support.Unsupported, "acp:one-prompt-per-turn"), (caps[Cap.Steer].Level, caps[Cap.Steer].Reason));
        Assert.Equal((Support.Qualified, "session", "cancel-unknown-only"), (caps[Cap.CancelScope].Level, caps[Cap.CancelScope].Reason, caps[Cap.CancelTurn].Reason));
        Assert.Equal((true, false), (n.Capabilities.Allows(Cap.Append) && n.Capabilities.Allows(Cap.NextTurn),
            n.Capabilities.Allows(Cap.NextEligibleBoundary) || n.Capabilities.Allows(Cap.Answer) || n.Capabilities.Allows(Cap.EffectTimeFencing)));
        Assert.Equal((256 * 1024, (string?)null, adapter.RuntimeEpoch), (n.Capabilities.MaxInputBytes, n.Snapshot.TurnId, n.RuntimeEpoch));
        Assert.Equal((Outcome.Unsupported, true), await adapter.SteerAsync(Env("now"), default) is var s ? (s.Outcome, s.ProvenNoEffect) : default);
        var big = await adapter.SendAsync(Env("", pad: 256 * 1024 + 1), default);
        Assert.Equal((Outcome.Unsupported, true, "unsupported:max-input-bytes"), (big.Outcome, big.ProvenNoEffect, big.Reason));
        Assert.True(await agent.Silent());
    }
    [Fact]
    public async Task Send_while_idle_prompts_once_per_operation_and_tracks_admission_ingestion_and_turn_end()
    {
        await Ready();
        agent.DuringPrompt = "agent_message_chunk";
        var env = Env("hello");
        var admitted = await adapter.SendAsync(env, default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), (admitted.Outcome, admitted.State));
        Assert.Equal(admitted, await adapter.SendAsync(env, default));
        Assert.Equal((Outcome.Refused, true, S.IdentityConflict), await adapter.SendAsync(Env("other", env.Fields.OperationId), default) is var c ? (c.Outcome, c.ProvenNoEffect, c.State) : default);
        var prompt = await Prompted("hello");
        Assert.Equal(admitted.NativeId, (await adapter.NegotiateAsync(default)).Snapshot.TurnId);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:end_turn"], await Events(4));
        Assert.Equal((Outcome.Evidence, S.Processed), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
        Assert.Equal(Outcome.AlreadyCompleted, (await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, admitted.NativeId!, 0, CancelScope.Session, default)).Outcome);
        Assert.True(await agent.Silent());
    }
    [Fact]
    public async Task Sends_while_a_turn_runs_are_held_never_refused_or_typed_then_submitted_in_fifo_order()
    {
        await Ready();
        agent.Update("available_commands_update");
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        agent.Update("available_commands_update");
        agent.Update("current_mode_update");
        var (second, third) = (adapter.SendAsync(Env("second"), default), adapter.SendAsync(Env("third"), default));
        Assert.True(await agent.Silent() && !second.IsCompleted && !third.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        var next = await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await second.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.True(await agent.Silent() && !third.IsCompleted);
        agent.Reply(next, """{"stopReason":"max_tokens"}""");
        await Prompted("third");
        Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), await third.WaitAsync(TimeSpan.FromSeconds(5)) is var r ? (r.Outcome, r.State) : default);
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:end_turn", "turn-start", "turn-end:max_tokens", "turn-start"], await Events(6));
    }
    [Fact]
    public async Task Malformed_prompt_response_blocks_dispatch_then_transport_close_stays_reconciling_and_unknown()
    {
        await Ready();
        var env = Env("working");
        await adapter.SendAsync(env, default);
        var prompt = await Prompted("working");
        var held = adapter.SendAsync(Env("held"), default);
        agent.Reply(prompt, "{}");
        Assert.Equal<string>(["negotiated", "turn-start", "unknown"], await Events(3));
        Assert.True(await agent.Silent() && !held.IsCompleted);
        agent.Close();
        Assert.Equal((Outcome.Refused, true, "acp:transport-closed"), await held.WaitAsync(TimeSpan.FromSeconds(5)) is var h ? (h.Outcome, h.ProvenNoEffect, h.Reason) : default);
        Assert.Equal((Outcome.Unknown, S.ProviderAdmitted), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
    }
    [Fact]
    public async Task Cancel_sends_session_cancel_and_a_cancelled_stop_stays_cancel_unknown_and_replays()
    {
        await Ready();
        var turn = (await adapter.SendAsync(Env("long"), default)).NativeId!;
        var prompt = await Prompted("long");
        agent.Update("tool_call");
        Assert.Equal((Outcome.Stale, Outcome.Unsupported), ((await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "acp-turn-9", 0, CancelScope.Session, default)).Outcome,
            (await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Turn, default)).Outcome));
        var cancel = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default);
        var note = await agent.Next();
        Assert.Equal(("session/cancel", "sess_1", false), (note.GetProperty("method").GetString(), note.GetProperty("params").GetProperty("sessionId").GetString(), note.TryGetProperty("id", out _)));
        agent.Reply(prompt, """{"stopReason":"cancelled"}""");
        var c = await cancel.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((Outcome.CancelUnknown, S.CancelUnknown, "cancel-unknown-only:no-ownership-proof"), (c.Outcome, c.State, c.Reason));
        Assert.Same(c, await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default));
        Assert.True(await agent.Silent());
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:cancelled"], await Events(4));
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    (WeakReference, Guid, Task<AdapterResult>) Start(Envelope env) =>
        (new(MemoryMarshal.TryGetArray(env.Fields.Payload, out var bytes) ? bytes.Array : null), env.Fields.OperationId, adapter.SendAsync(env, default));
    [Fact]
    public async Task Settled_work_keeps_identity_not_payload_and_custody_is_capped_without_evicting_unsettled_work()
    {
        adapter = new(new AcpClient(agent), @"C:\work", capacity: 2);
        await Ready();
        var (payload, id, _) = Start(Env("first"));
        var first = await Prompted("first");
        var second = adapter.SendAsync(Env("second"), default);
        Assert.Equal((Outcome.Refused, true, "backpressure:adapter-capacity"), await adapter.SendAsync(Env("third"), default).WaitAsync(TimeSpan.FromSeconds(2)) is var r ? (r.Outcome, r.ProvenNoEffect, r.Reason) : default);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("second");
        Assert.Equal((Outcome.Evidence, S.Processed), await adapter.QueryOutcomeAsync(id, default) is var q ? (q.Outcome, q.State) : default);
        // A frame still unwinding (the first turn's pump starts the second on the reader thread) may hold a stale reference for a moment.
        for (var i = 0; i < 50 && payload.IsAlive; i++) { await Task.Delay(20); GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
        Assert.False(payload.IsAlive);
        Assert.False(adapter.SendAsync(Env("third"), default).IsCompleted);
        Assert.Equal(Outcome.Unknown, (await adapter.QueryOutcomeAsync(id, default)).Outcome);
    }
    [Fact]
    public async Task A_response_without_result_or_error_faults_its_request()
    {
        var client = new AcpClient(agent);
        _ = client.RunAsync();
        var call = client.RequestAsync("session/cancel", new AcpCancel("sess_1"), AcpJson.Default.AcpCancel, default);
        agent.Say($$"""{"jsonrpc":"2.0","id":{{(await agent.Next()).GetProperty("id").GetInt64()}}}""");
        await Assert.ThrowsAsync<AcpException>(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // A caller's long-lived token (a host-lifetime one, say) must not keep an adapter alive: its withdrawal is released once the send leaves the FIFO.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<WeakReference> SendAndFinish(CancellationToken longLived)
    {
        var agent = new FakeAgent();
        var adapter = new CopilotAcpAdapter(new AcpClient(agent), @"C:\work");
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{},"authMethods":[]}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1"}""");
        await negotiate;
        var admitted = adapter.SendAsync(Env("hello"), longLived);
        agent.Reply(await agent.Next(), """{"stopReason":"end_turn"}""");
        await admitted.WaitAsync(TimeSpan.FromSeconds(5));
        agent.Close();
        return new WeakReference(adapter);
    }

    [Fact]
    public async Task A_sent_operation_releases_its_callers_token()
    {
        using var longLived = new CancellationTokenSource();
        var adapter = await SendAndFinish(longLived.Token);
        for (var i = 0; i < 50 && adapter.IsAlive; i++) { await Task.Delay(20); GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
        Assert.False(adapter.IsAlive);
        GC.KeepAlive(longLived);
    }
}