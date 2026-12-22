using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Keeper;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// Plays the ACP agent side in memory with the spec's JSON shapes (https://agentclientprotocol.com/protocol/v1/prompt-turn); never a live runtime.
public sealed class CopilotAcpAdapterTests
{
    // Bounds a wait for a frame or event, never times it: an in-memory frame took over 5 s on a loaded hosted shard (#7522).
    internal static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(1);
    internal sealed class FakeAgent : IAcpLines
    {
        readonly Channel<string> toClient = Channel.CreateUnbounded<string>(), fromClient = Channel.CreateUnbounded<string>();
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct) => await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null;
        public string? DuringPrompt; // turn content delivered and handled while the prompt write is still in progress
        public Action? OnPrompt; // runs once while the next prompt is being written
        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            if (OnPrompt is { } on && line.Contains("\"session/prompt\"")) { OnPrompt = null; on(); }
            if (DuringPrompt is { } kind && line.Contains("\"session/prompt\"")) { Update(kind); Say("""{"jsonrpc":"2.0","method":"_ping"}"""); DuringPrompt = null; }
            while (toClient.Reader.Count > 0) { await Task.Delay(5, ct); } // a line is read only after earlier ones were handled
            await fromClient.Writer.WriteAsync(line, ct);
        }
        public async Task<JsonElement> Next() => JsonDocument.Parse(await fromClient.Reader.ReadAsync().AsTask().WaitAsync(HangGuard)).RootElement;
        public async Task<bool> Silent() { await Task.Delay(50); return !fromClient.Reader.TryPeek(out _); }
        public void Say(string json) => toClient.Writer.TryWrite(json);
        public void Reply(JsonElement request, string result) => Say($$"""{"jsonrpc":"2.0","id":{{request.GetProperty("id").GetInt64()}},"result":""" + result + "}");
        public void Update(string kind) => Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"KIND","content":{"type":"text","text":"ok"}}}}""".Replace("KIND", kind));
        public void Close() => toClient.Writer.Complete();
    }
    readonly FakeAgent agent = new();
    CopilotAcpAdapter adapter;
    public CopilotAcpAdapterTests() => adapter = new(new AcpClient(agent), @"C:\work");
    static Envelope Env(string text, Guid? op = null, int pad = 0, MessageClass cls = MessageClass.Normal) => Encoding.UTF8.GetBytes(text + new string('x', pad)) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append, cls, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;
    async Task<Negotiation> Ready(string capabilities = """{"loadSession":true}""", string meta = "{}")
    {
        var negotiate = adapter.NegotiateAsync(default);
        var init = await agent.Next();
        Assert.Equal(("initialize", 1), (init.GetProperty("method").GetString(), init.GetProperty("params").GetProperty("protocolVersion").GetInt32()));
        agent.Reply(init, """{"protocolVersion":1,"agentCapabilities":""" + capabilities + ""","authMethods":[],"_meta":""" + meta + "}");
        var (session, p) = await agent.Next() is var s ? (s, s.GetProperty("params")) : default;
        Assert.Equal(("session/new", @"C:\work", 0), (session.GetProperty("method").GetString(), p.GetProperty("cwd").GetString(), p.GetProperty("mcpServers").GetArrayLength()));
        agent.Reply(session, """{"sessionId":"sess_1"}""");
        return await negotiate;
    }
    // F25 #7807: a runtime that never answers initialize fails a bounded negotiation with a timeout, rather than leaving the keeper unnamed.
    [Fact]
    public async Task A_bounded_negotiation_the_agent_never_answers_fails_with_a_timeout()
    {
        adapter = new(new AcpClient(agent), @"C:\work") { NegotiateWithin = TimeSpan.FromMilliseconds(100) };
        var negotiate = adapter.NegotiateAsync(default);
        Assert.Equal("initialize", (await agent.Next()).GetProperty("method").GetString());
        var failed = await Assert.ThrowsAsync<TimeoutException>(() => negotiate.WaitAsync(HangGuard));
        Assert.StartsWith("acp:negotiation-timeout", failed.Message, StringComparison.Ordinal);
        Assert.Null(adapter.SessionId);
    }

    // A keeper spawned again after an app update loads its session (session/load) rather than starting one. The history the load replays
    // is never a turn's content; prompts then go to the loaded session. An agent without loadSession, or a load that fails, leaves no session.
    [Theory]
    [InlineData("loaded")]
    [InlineData("unsupported")]
    [InlineData("failed")]
    public async Task A_resumed_session_is_loaded_and_a_load_that_cannot_happen_leaves_no_session(string how)
    {
        adapter = new(new AcpClient(agent), @"C:\work", resume: "sess_1");
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":""" + (how == "unsupported" ? "{}" : """{"loadSession":true}""") + "}");
        if (how != "unsupported")
        {
            var (load, p) = await agent.Next() is var l ? (l, l.GetProperty("params")) : default;
            Assert.Equal(("session/load", "sess_1", @"C:\work", 0), (load.GetProperty("method").GetString(), p.GetProperty("sessionId").GetString(),
                p.GetProperty("cwd").GetString(), p.GetProperty("mcpServers").GetArrayLength()));
            agent.Update("agent_message_chunk");
            Commands("""{"name":"compact"}"""); // the load replays the session's commands before it answers
            var id = load.GetProperty("id").GetInt64();
            agent.Say(how == "loaded" ? $$"""{"jsonrpc":"2.0","id":{{id}},"result":null}""" : $$"""{"jsonrpc":"2.0","id":{{id}},"error":{"code":-32002,"message":"not found"}""" + "}");
        }
        await negotiate;
        Assert.Equal(how == "loaded" ? "sess_1" : null, adapter.SessionId);
        Assert.Equal<string>(how == "loaded" ? ["compact"] : [], adapter.Commands);
        Assert.Equal(how switch { "loaded" => null, "unsupported" => "acp:load-unsupported", _ => "acp:load-failed:" },
            adapter.ResumeFailure?[..Math.Min(adapter.ResumeFailure.Length, how == "failed" ? 16 : 99)]);
        if (how != "loaded") { Assert.True(await agent.Silent()); return; }
        var sent = adapter.SendAsync(Env("hello"), default);
        await Prompted("hello");
        Assert.False(sent.IsCompleted && (await sent).Outcome != Outcome.Admitted);
    }

    async Task<JsonElement> Prompted(string text)
    {
        var (prompt, p) = await agent.Next() is var m ? (m, m.GetProperty("params")) : default;
        Assert.Equal(("session/prompt", "sess_1", "text", text), (prompt.GetProperty("method").GetString(), p.GetProperty("sessionId").GetString(),
            p.GetProperty("prompt")[0].GetProperty("type").GetString(), p.GetProperty("prompt")[0].GetProperty("text").GetString()));
        return prompt;
    }
    // Background work (#8288 row 9) is read through its own helper below, so the event lists here leave it out.
    Task<List<string>> Events(int count) => adapter.SubscribeAsync(0, default).Select(e => e.Kind).Where(k => k != "background").Take(count).ToListAsync().AsTask().WaitAsync(HangGuard);

    // A reply's attachments (InboxPrompt): its words, then each staged file, an image inline only when the agent declared it takes images,
    // anything else (or with images off) a resource_link to the staged copy. A body that is not a prompt is refused without effect.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_prompt_with_attachments_sends_its_words_then_each_file_inline_or_as_a_link(bool images)
    {
        var dir = Directory.CreateTempSubdirectory("acp-attach-").FullName;
        try
        {
            var png = Path.Combine(dir, "a-shot.png");
            var pdf = Path.Combine(dir, "b-doc.pdf");
            File.WriteAllBytes(png, [0x89, 0x50, 0x4E, 0x47, 1, 2]);
            File.WriteAllBytes(pdf, "%PDF-1"u8.ToArray());
            await Ready(images ? """{"loadSession":true,"promptCapabilities":{"image":true}}""" : """{"loadSession":true}""");
            Assert.Equal(images, adapter.TakesImages);
            var bad = Encoding.UTF8.GetBytes("""{"text":"x","files":[{"path":"relative.png","name":"r","mimeType":"image/png","size":1}]}""");
            Assert.Equal((Outcome.Unsupported, "unsupported:prompt-body"), await adapter.SendAsync(Prompt(bad), default) is var r ? (r.Outcome, r.Reason) : default);

            var body = InboxPrompt.Encode("see these", [new(png, "shot.png", "image/png", 6), new(pdf, "doc.pdf", "application/pdf", 6)]);
            _ = adapter.SendAsync(Prompt(body), default);
            var blocks = (await agent.Next()).GetProperty("params").GetProperty("prompt");
            Assert.Equal(3, blocks.GetArrayLength());
            Assert.Equal(("text", "see these"), (blocks[0].GetProperty("type").GetString(), blocks[0].GetProperty("text").GetString()));
            if (images)
            {
                Assert.Equal(("image", "image/png", Convert.ToBase64String(File.ReadAllBytes(png)), new Uri(png).AbsoluteUri), (blocks[1].GetProperty("type").GetString(),
                    blocks[1].GetProperty("mimeType").GetString(), blocks[1].GetProperty("data").GetString(), blocks[1].GetProperty("uri").GetString()));
            }
            else
            {
                Assert.Equal(("resource_link", "shot.png", new Uri(png).AbsoluteUri, 6), (blocks[1].GetProperty("type").GetString(),
                    blocks[1].GetProperty("name").GetString(), blocks[1].GetProperty("uri").GetString(), blocks[1].GetProperty("size").GetInt32()));
            }
            Assert.Equal(("resource_link", "doc.pdf", "application/pdf", new Uri(pdf).AbsoluteUri), (blocks[2].GetProperty("type").GetString(),
                blocks[2].GetProperty("name").GetString(), blocks[2].GetProperty("mimeType").GetString(), blocks[2].GetProperty("uri").GetString()));
            Assert.False(blocks[2].TryGetProperty("data", out _));
        }
        finally { Directory.Delete(dir, true); }

        static Envelope Prompt(byte[] bytes) => Envelope.Create(new(1, Guid.NewGuid(), "acct", new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1,
            Verb.Append, MessageClass.Normal, Schedule.NextTurn, null, null, null, InboxPrompt.ContentType, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
            bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null));
    }

    [Fact]
    public async Task Negotiation_initializes_creates_a_session_and_declares_steer_unsupported()
    {
        Assert.Null(adapter.SessionId);
        var n = await Ready();
        Assert.Equal("sess_1", adapter.SessionId);
        var caps = n.Capabilities.Declared;
        Assert.Equal((Support.Unsupported, "acp:one-prompt-per-turn"), (caps[Cap.Steer].Level, caps[Cap.Steer].Reason));
        Assert.Equal((Support.Qualified, "session", "cancel-unknown-only"), (caps[Cap.CancelScope].Level, caps[Cap.CancelScope].Reason, caps[Cap.CancelTurn].Reason));
        // Questions, answers and their resolution (the tool call progressing after the response) are qualified.
        Assert.Equal((Support.Qualified, Support.Qualified, Support.Qualified, "acp:tool-call-update-after-response"), (caps[Cap.Questions].Level,
            caps[Cap.Answer].Level, caps[Cap.AnswerResolution].Level, caps[Cap.AnswerResolution].Reason));
        Assert.Equal((true, false), (n.Capabilities.Allows(Cap.Append) && n.Capabilities.Allows(Cap.NextTurn),
            n.Capabilities.Allows(Cap.NextEligibleBoundary) || n.Capabilities.Allows(Cap.EffectTimeFencing)));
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
        var admitted = await adapter.SendAsync(env, default).WaitAsync(HangGuard);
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
    public async Task Sends_while_a_turn_runs_are_held_never_refused_or_typed_then_submitted_urgent_first_then_in_fifo_order()
    {
        await Ready();
        agent.Update("available_commands_update");
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        agent.Update("available_commands_update");
        agent.Update("current_mode_update");
        var (second, third) = (adapter.SendAsync(Env("second"), default), adapter.SendAsync(Env("third", cls: MessageClass.Urgent), default));
        Assert.True(await agent.Silent() && !second.IsCompleted && !third.IsCompleted);
        // The keeper's watch sees the turn holding them (KeeperWatch).
        Assert.Equal(("acp-turn-1", 2), adapter.Running is { } r1 ? (r1.Turn, r1.Held) : default);
        // And the keeper's report to its host counts the urgent one (KeeperTurnReport).
        Assert.Equal(("acp-turn-1", 2, 1), adapter.TurnReport is { } t1 ? (t1.Turn, t1.Held, t1.Urgent) : default);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        // Urgent mail goes ahead of normal mail held before it (#8088 GlsQn).
        var next = await Prompted("third");
        Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), await third.WaitAsync(HangGuard) is var r ? (r.Outcome, r.State) : default);
        Assert.Equal(("acp-turn-2", 1), adapter.Running is { } r2 ? (r2.Turn, r2.Held) : default);
        Assert.Equal(0, adapter.TurnReport?.Urgent);
        Assert.True(await agent.Silent() && !second.IsCompleted);
        agent.Reply(next, """{"stopReason":"max_tokens"}""");
        await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await second.WaitAsync(HangGuard)).Outcome);
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:end_turn", "turn-start", "turn-end:max_tokens", "turn-start"], await Events(6));
    }
    static Envelope Urgent(string text, OriginKind from = OriginKind.Agent) => Env(text) is var e
        ? Envelope.Create(e.Fields with { Class = MessageClass.Urgent }, new(from, "pc", from == OriginKind.Agent ? "peer" : null)) : null!;
    const string Steering = """{"steering":{"supported":true}}""";
    // Urgent mail during a turn goes into it with _session/steering when the agent advertises steering: provider-admitted on that turn, never
    // cancelling it and never claimed ingested. promptRequired (the turn just ended) or an error answer sends it the usual way, as the next prompt.
    [Theory]
    [InlineData("injected")]
    [InlineData("promptRequired")]
    [InlineData("error")]
    public async Task Urgent_mail_during_a_turn_is_steered_into_it_and_otherwise_becomes_the_next_prompt(string answer)
    {
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var urgent = Urgent("now");
        var sent = adapter.SendAsync(urgent, default);
        var (steer, p) = await agent.Next() is var m ? (m, m.GetProperty("params")) : default;
        Assert.Equal(("_session/steering", "sess_1", "now", "promptRequired"), (steer.GetProperty("method").GetString(), p.GetProperty("sessionId").GetString(),
            p.GetProperty("prompt")[0].GetProperty("text").GetString(), p.GetProperty("_meta").GetProperty("steering").GetProperty("idleBehavior").GetString()));
        if (answer == "error") { agent.Say("""{"jsonrpc":"2.0","id":ID,"error":{"code":-32601,"message":"no"}}""".Replace("ID", steer.GetProperty("id").GetInt64().ToString())); }
        else { agent.Reply(steer, $$"""{"outcome":"{{answer}}"}"""); }
        if (answer == "injected")
        {
            Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), await sent.WaitAsync(HangGuard) is var r ? (r.Outcome, r.State) : default);
            Assert.Equal(r.NativeId, (await adapter.NegotiateAsync(default)).Snapshot.TurnId);
            agent.Reply(first, """{"stopReason":"end_turn"}""");
            Assert.Equal<string>(["negotiated", "turn-start", "steered", "turn-end:end_turn"], await Events(4));
            Assert.Equal(S.ProviderAdmitted, (await adapter.QueryOutcomeAsync(urgent.Fields.OperationId, default)).State);
            Assert.True(await agent.Silent());
            await adapter.SendAsync(Env("second"), default);
            var second = await Prompted("second");
            var again = adapter.SendAsync(Urgent("again"), default); // within a minute of the last steer: waits for the next prompt
            Assert.True(await agent.Silent() && !again.IsCompleted);
            var owner = adapter.SendAsync(Urgent("owner", OriginKind.Person), default); // the owner's mail is never limited
            var steered = await agent.Next();
            Assert.Equal(("_session/steering", "owner"), (steered.GetProperty("method").GetString(),
                steered.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString()));
            agent.Reply(steered, """{"outcome":"injected"}""");
            Assert.Equal(Outcome.Admitted, (await owner.WaitAsync(HangGuard)).Outcome);
            Assert.True(await agent.Silent() && !again.IsCompleted);
            agent.Reply(second, """{"stopReason":"end_turn"}""");
            await Prompted("again");
            return;
        }
        Assert.True(await agent.Silent() && !sent.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("now");
        Assert.Equal(Outcome.Admitted, (await sent.WaitAsync(HangGuard)).Outcome);
    }
    // Without the agent's steering advertisement, or with no turn running, urgent mail is a prompt like any other.
    [Fact]
    public async Task Urgent_mail_is_never_steered_unless_advertised_and_a_turn_runs()
    {
        await Ready();
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var held = adapter.SendAsync(Urgent("held"), default);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        agent.Reply(await Prompted("held"), """{"stopReason":"end_turn"}""");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.Equal(Outcome.Admitted, (await adapter.SendAsync(Urgent("idle"), default).WaitAsync(HangGuard)).Outcome);
        await Prompted("idle");
    }
    sealed class Ticks : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref Now);
        public void Add(TimeSpan by) => Interlocked.Add(ref Now, by.Ticks);
    }
    async Task<JsonElement> Steered(string text, string answer = "injected")
    {
        var steer = await agent.Next();
        Assert.Equal(("_session/steering", text), (steer.GetProperty("method").GetString(), steer.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString()));
        agent.Reply(steer, $$"""{"outcome":"{{answer}}"}""");
        return steer;
    }
    // Nothing waits on a turn held open by background agents: an agent's urgent mail limited inside the minute is steered once the minute is
    // up, and normal mail once held HoldBound, each at most one a minute. A steer not injected is never tried again: it goes as the next prompt.
    [Fact]
    public async Task Held_mail_is_steered_into_a_running_turn_when_due_at_most_one_a_minute()
    {
        var time = new Ticks();
        adapter = new(new AcpClient(agent), @"C:\work", wait: clock.Wait, time: time);
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var a = adapter.SendAsync(Urgent("a"), default);
        await Steered("a");
        Assert.Equal(Outcome.Admitted, (await a.WaitAsync(HangGuard)).Outcome);
        var b = adapter.SendAsync(Urgent("b"), default);
        var minute = await clock.Pending(CopilotAcpAdapter.SteerEvery);
        Assert.True(await agent.Silent() && !b.IsCompleted);
        time.Add(CopilotAcpAdapter.SteerEvery);
        minute.SetResult();
        await Steered("b");
        Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), await b.WaitAsync(HangGuard) is var r ? (r.Outcome, r.State) : default);
        var c = adapter.SendAsync(Env("c"), default);
        var bound = await clock.Pending(CopilotAcpAdapter.HoldBound);
        Assert.True(await agent.Silent() && !c.IsCompleted);
        time.Add(CopilotAcpAdapter.HoldBound);
        _ = adapter.SendAsync(Env("d"), default); // held after c: c's failed steer keeps c ahead of it (#8134 GrDJr)
        bound.SetResult();
        await Steered("c", "promptRequired");
        Assert.True(await agent.Silent() && !c.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("c");
        Assert.Equal(Outcome.Admitted, (await c.WaitAsync(HangGuard)).Outcome);
    }
    // A turn the runtime started itself is a steering target too: held mail never waits on its idle, even once held HoldBound.
    [Fact]
    public async Task Held_mail_is_steered_into_a_turn_the_runtime_started()
    {
        var time = new Ticks();
        adapter = new(new AcpClient(agent), @"C:\work", wait: clock.Wait, time: time);
        await Ready(meta: Steering);
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "turn-start").AsTask().WaitAsync(HangGuard);
        _ = adapter.SendAsync(Urgent("/compact", OriginKind.Person), default); // a slash command is never steered: it waits for idle (#8134 GquGM)
        var urgent = adapter.SendAsync(Urgent("now", OriginKind.Person), default);
        await Steered("now");
        Assert.Equal((Outcome.Admitted, "acp-run-1"), await urgent.WaitAsync(HangGuard) is var u ? (u.Outcome, u.NativeId) : default);
        var c = adapter.SendAsync(Env("c"), default);
        var bound = await clock.Pending(CopilotAcpAdapter.HoldBound);
        Assert.True(await agent.Silent() && !c.IsCompleted);
        time.Add(CopilotAcpAdapter.HoldBound);
        bound.SetResult();
        await Steered("c");
        Assert.Equal((Outcome.Admitted, "acp-run-1"), await c.WaitAsync(HangGuard) is var r ? (r.Outcome, r.NativeId) : default);
        Runtime("assistant.idle");
        agent.Reply(await Prompted("/compact"), """{"stopReason":"end_turn"}""");
        await adapter.SendAsync(Env("next"), default);
        await Prompted("next");
    }
    // Q12 on #8134: a runtime turn that ends and is succeeded before the steer is written is never steered (the mail goes as the next prompt);
    // one succeeded after it is written leaves the steer unknown, never credited to the old turn.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)] // #8134 GquGS: answered as the transport closes, never settled by that close
    public async Task A_steer_is_never_credited_to_a_runtime_turn_that_was_succeeded(bool? beforeWrite)
    {
        // Closed as the steer's answer is taken, before the adapter acts on it (cancelling its answer bound runs this inline).
        if (beforeWrite is null) { adapter = new(new AcpClient(agent), @"C:\work", wait: (d, ct) => { if (d == CopilotAcpAdapter.SteerAnswerWithin) { ct.Register(() => { agent.Close(); SpinWait.SpinUntil(() => adapter.Running is null, HangGuard); }); } return Task.Delay(d, ct); }); }
        await Ready(meta: Steering);
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "turn-start").AsTask().WaitAsync(HangGuard);
        void Succeed() { Runtime("assistant.idle"); Runtime("assistant.turn_start", """{"turnId":"1"}"""); Assert.True(SpinWait.SpinUntil(() => adapter.Running?.Turn == "acp-run-2", HangGuard)); }
        if (beforeWrite == true) { adapter.BeforeWrite = _ => { adapter.BeforeWrite = null; Succeed(); return true; }; }
        var urgent = adapter.SendAsync(Urgent("now", OriginKind.Person), default);
        if (beforeWrite == true)
        {
            Assert.True(await agent.Silent());
            Runtime("assistant.idle");
            agent.Reply(await Prompted("now"), """{"stopReason":"end_turn"}""");
            Assert.Equal((Outcome.Admitted, "acp-turn-1"), await urgent.WaitAsync(HangGuard) is var p ? (p.Outcome, p.NativeId) : default);
            return;
        }
        var steer = await agent.Next();
        if (beforeWrite == false) { Succeed(); }
        agent.Reply(steer, """{"outcome":"injected"}""");
        Assert.Equal(Outcome.Unknown, (await urgent.WaitAsync(HangGuard)).Outcome);
    }
    // Quiesce pauses steering as it pauses prompts: mail due while quiesced keeps custody and is steered once resumed.
    [Fact]
    public async Task Nothing_is_steered_while_quiesced_and_held_mail_goes_on_resume()
    {
        var time = new Ticks();
        adapter = new(new AcpClient(agent), @"C:\work", wait: clock.Wait, time: time);
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var c = adapter.SendAsync(Env("c"), default);
        var bound = await clock.Pending(CopilotAcpAdapter.HoldBound);
        await adapter.QuiesceAsync(default);
        var urgent = adapter.SendAsync(Urgent("now", OriginKind.Person), default);
        time.Add(CopilotAcpAdapter.HoldBound);
        bound.SetResult();
        Assert.True(await agent.Silent() && !c.IsCompleted && !urgent.IsCompleted);
        await adapter.ResumeAsync(adapter.RuntimeEpoch, default);
        await Steered("now");
        await Steered("c");
        Assert.Equal(Outcome.Admitted, (await c.WaitAsync(HangGuard)).Outcome);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
    }
    // One steer is out at a time, so the first chosen (urgent before held) is the first written: a second waits for the first's answer.
    [Fact]
    public async Task A_second_steer_waits_for_the_first_steers_answer()
    {
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var a = adapter.SendAsync(Urgent("a", OriginKind.Person), default);
        var steer = await agent.Next();
        Assert.Equal("a", steer.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString());
        var b = adapter.SendAsync(Urgent("b", OriginKind.Person), default);
        Assert.True(await agent.Silent() && !b.IsCompleted);
        agent.Reply(steer, """{"outcome":"injected"}""");
        Assert.Equal(Outcome.Admitted, (await a.WaitAsync(HangGuard)).Outcome);
        await Steered("b");
        Assert.Equal(Outcome.Admitted, (await b.WaitAsync(HangGuard)).Outcome);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
    }
    // Q16 #8134 P1: a steer never answered holds the one-steer guard only SteerAnswerWithin. It is then left reconciling, never sent again, and
    // later urgent and held mail goes on; its late answer changes nothing.
    [Fact]
    public async Task A_steer_never_answered_releases_the_guard_after_its_bound_and_is_never_sent_again()
    {
        Clocked();
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var a = Urgent("a", OriginKind.Person);
        var sentA = adapter.SendAsync(a, default);
        var lostSteer = await agent.Next();
        var b = adapter.SendAsync(Urgent("b", OriginKind.Person), default);
        var held = adapter.SendAsync(Env("held"), default);
        Assert.True(await agent.Silent() && !sentA.IsCompleted && !b.IsCompleted);
        (await clock.Pending(CopilotAcpAdapter.SteerAnswerWithin)).SetResult();
        Assert.Equal((Outcome.Unknown, "outcome-unknown:steer-unanswered"), await sentA.WaitAsync(HangGuard) is var r ? (r.Outcome, r.Reason) : default);
        await Steered("b");
        Assert.Equal(Outcome.Admitted, (await b.WaitAsync(HangGuard)).Outcome);
        agent.Reply(lostSteer, """{"outcome":"promptRequired"}""");
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("held");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.True(await agent.Silent());
        Assert.Equal((Outcome.Unknown, "reconciling"), await adapter.QueryOutcomeAsync(a.Fields.OperationId, default) is var q ? (q.Outcome, q.Reason) : default);
    }
    // R10 P1: a turn whose prompt response was unreadable is lost (it stays current, never ended), so nothing is steered into it: no urgent
    // mail, and no steer timer re-arming for held mail against a target that will never settle it.
    [Fact]
    public async Task Nothing_is_steered_into_a_lost_turn()
    {
        adapter = new(new AcpClient(agent), @"C:\work", wait: clock.Wait, time: new Ticks());
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        agent.Reply(await Prompted("first"), """{"unexpected":true}""");
        Assert.Equal<string>(["negotiated", "turn-start", "unknown"], await Events(3));
        var urgent = adapter.SendAsync(Urgent("now", OriginKind.Person), default);
        var normal = adapter.SendAsync(Env("later"), default);
        Assert.True(await agent.Silent() && !urgent.IsCompleted && !normal.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(() => clock.Pending(CopilotAcpAdapter.HoldBound).WaitAsync(TimeSpan.FromMilliseconds(200)));
    }
    // R10 P3: mail cancelled while its steer is being answered is withdrawn when the steer is not taken, never sent later as a prompt.
    [Theory]
    [InlineData("promptRequired")]
    [InlineData("error")]
    public async Task A_steer_not_taken_after_its_mail_was_cancelled_is_withdrawn_never_prompted(string answer)
    {
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        using var cts = new CancellationTokenSource();
        var sent = adapter.SendAsync(Urgent("now"), cts.Token);
        var steer = await agent.Next();
        Assert.Equal("_session/steering", steer.GetProperty("method").GetString());
        cts.Cancel();
        if (answer == "error") { agent.Say("""{"jsonrpc":"2.0","id":ID,"error":{"code":-32601,"message":"no"}}""".Replace("ID", steer.GetProperty("id").GetInt64().ToString())); }
        else { agent.Reply(steer, """{"outcome":"promptRequired"}"""); }
        Assert.Equal((Outcome.Refused, "withdrawn-before-prompt", true), await sent.WaitAsync(HangGuard) is var r ? (r.Outcome, r.Reason, r.ProvenNoEffect) : default);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        Assert.True(await agent.Silent());
        // Not cancelled, a steer not taken goes back to the FIFO with its withdrawal armed again: a cancel then still withdraws it.
        await adapter.SendAsync(Env("second"), default);
        var second = await Prompted("second");
        using var later = new CancellationTokenSource();
        var again = adapter.SendAsync(Urgent("again", OriginKind.Person), later.Token);
        agent.Reply(await agent.Next(), """{"outcome":"promptRequired"}""");
        Assert.True(await agent.Silent() && !again.IsCompleted);
        later.Cancel();
        Assert.Equal((Outcome.Refused, "withdrawn-before-prompt"), await again.WaitAsync(HangGuard) is var w ? (w.Outcome, w.Reason) : default);
        agent.Reply(second, """{"stopReason":"end_turn"}""");
        Assert.True(await agent.Silent());
    }
    // Q2 #8088 P1: a steer is a write like a prompt. The keeper's mark (single-shot, as the journal's is) is asked before its first byte; a steer
    // it will not mark is refused unsent, and one that falls back to a prompt (promptRequired) was marked already, so it is not asked again.
    [Fact]
    public async Task A_steer_is_written_only_after_its_mark_and_its_prompt_fallback_keeps_that_mark()
    {
        await Ready(meta: Steering);
        var (refused, marks) = (Urgent("refused", OriginKind.Person), new Dictionary<Guid, int>());
        adapter.BeforeWrite = id => { lock (marks) { marks[id] = marks.GetValueOrDefault(id) + 1; return marks[id] == 1 && id != refused.Fields.OperationId; } };
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        Assert.Equal(new AdapterResult(Outcome.Refused, Reason: "acp:unmarked-before-write", ProvenNoEffect: true),
            await adapter.SendAsync(refused, default).WaitAsync(HangGuard));
        Assert.True(await agent.Silent());
        var now = Urgent("now", OriginKind.Person);
        var sent = adapter.SendAsync(now, default);
        var steer = await agent.Next();
        Assert.Equal("_session/steering", steer.GetProperty("method").GetString());
        agent.Reply(steer, """{"outcome":"promptRequired"}""");
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("now");
        Assert.Equal(Outcome.Admitted, (await sent.WaitAsync(HangGuard)).Outcome);
        Assert.Equal(1, marks[now.Fields.OperationId]);
    }
    // Q2 #8088 P1: only promptRequired or a JSON-RPC error proves a steer was not taken. Any other answer may have injected it, so it stays
    // reconciling and is never sent again as a prompt.
    [Theory]
    [InlineData("""{"result":{"outcome":"queued"}}""")]
    [InlineData("""{"result":{}}""")]
    [InlineData("""{"result":{"outcome":7}}""")]
    [InlineData("""{"result":{"outcome":"injected"},"error":{"code":-32601,"message":"no"}}""")] // #8088 Gq9iZ: both is malformed, not an error
    public async Task An_unrecognised_steer_answer_leaves_it_reconciling_and_never_sends_it_again(string answer)
    {
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var urgent = Urgent("now", OriginKind.Person);
        var sent = adapter.SendAsync(urgent, default);
        agent.Say($$"""{"jsonrpc":"2.0","id":{{(await agent.Next()).GetProperty("id").GetInt64()}},{{answer[1..^1]}}}""");
        Assert.Equal(Outcome.Unknown, (await sent.WaitAsync(HangGuard)).Outcome);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        Assert.True(await agent.Silent());
        Assert.Equal((Outcome.Unknown, "reconciling"), await adapter.QueryOutcomeAsync(urgent.Fields.OperationId, default) is var q ? (q.Outcome, q.Reason) : default);
    }
    // #8088 GlsQn/GqoiO: urgent mail not steered (no steering, or a steer the agent declined) is held ahead of normal mail, and no prompt starts
    // while a steer is out, so a steer meant for a turn that just ended is never injected into the next one.
    [Theory]
    [InlineData("{}")]
    [InlineData(Steering)]
    public async Task Urgent_mail_not_steered_goes_before_held_mail_and_no_prompt_starts_while_a_steer_is_out(string meta)
    {
        await Ready(meta: meta);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var normal = adapter.SendAsync(Env("normal"), default);
        var urgent = adapter.SendAsync(Urgent("now", OriginKind.Person), default);
        var steer = meta == Steering ? await agent.Next() : default;
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        if (meta == Steering)
        {
            Assert.True(await agent.Silent() && !normal.IsCompleted);
            agent.Reply(steer, """{"outcome":"promptRequired"}""");
        }
        agent.Reply(await Prompted("now"), """{"stopReason":"end_turn"}""");
        await Prompted("normal");
        Assert.Equal(Outcome.Admitted, (await urgent.WaitAsync(HangGuard)).Outcome);
    }
    // Q2 #8088 P1: a steered message is settled when its turn ends: still provider-admitted (never claimed ingested), and reported settled.
    [Fact]
    public async Task A_steered_message_is_reported_settled_once_its_turn_ends()
    {
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var urgent = Urgent("now", OriginKind.Person);
        var sent = adapter.SendAsync(urgent, default);
        agent.Reply(await agent.Next(), """{"outcome":"injected"}""");
        await sent.WaitAsync(HangGuard);
        Assert.Null((await adapter.QueryOutcomeAsync(urgent.Fields.OperationId, default)).Reason);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Events(4);
        Assert.Equal((Outcome.Evidence, S.ProviderAdmitted, AgentBridge.Inbox.Host.InboxHost.SteerSettled),
            await adapter.QueryOutcomeAsync(urgent.Fields.OperationId, default) is var q ? (q.Outcome, q.State, q.Reason) : default);
    }
    // #7800: one line on the runtime's stdout that was not a message ended the reader, and every later prompt read as transport-closed.
    [Theory]
    [InlineData("copilot 1.0.125 starting"), InlineData(""), InlineData("[1,2]"), InlineData("{\"jsonrpc\":")]
    public async Task A_line_that_is_not_a_message_is_passed_over_and_the_session_goes_on_taking_prompts(string noise)
    {
        await Ready();
        agent.Say(noise);
        var sent = await adapter.SendAsync(Env("after"), default).WaitAsync(HangGuard);
        Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), (sent.Outcome, sent.State));
        var prompt = await Prompted("after");
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:end_turn"], await Events(3));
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
        Assert.Equal((Outcome.Refused, true, "acp:transport-closed"), await held.WaitAsync(HangGuard) is var h ? (h.Outcome, h.ProvenNoEffect, h.Reason) : default);
        Assert.Equal((Outcome.Unknown, S.ProviderAdmitted), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
    }
    // #8397: the keeper's mark is asked before a prompt's first byte, never after. A prompt it will not mark is not written and is refused as
    // never sent (the keeper journals it not-submitted), and the session takes its next prompt.
    [Fact]
    public async Task A_prompt_is_written_only_after_its_mark_and_an_unmarked_one_is_refused_unsent()
    {
        await Ready();
        var order = new List<string>();
        adapter.BeforeWrite = _ => { order.Add("mark"); return true; };
        agent.OnPrompt = () => order.Add("write");
        await adapter.SendAsync(Env("one"), default);
        var prompt = await Prompted("one");
        Assert.Equal<string>(["mark", "write"], order);
        adapter.BeforeWrite = _ => false;
        var held = adapter.SendAsync(Env("two"), default);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal(new AdapterResult(Outcome.Refused, Reason: "acp:unmarked-before-write", ProvenNoEffect: true), await held.WaitAsync(HangGuard));
        Assert.True(await agent.Silent());
        adapter.BeforeWrite = null;
        _ = adapter.SendAsync(Env("three"), default);
        await Prompted("three");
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
        var c = await cancel.WaitAsync(HangGuard);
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
        await Assert.ThrowsAsync<AcpException>(() => call.WaitAsync(HangGuard));
    }

    // Live-shaped (CLI 1.0.125): the agent's own request id space, a tool call and three offered options.
    void AskPermission(string id = "0", string session = "sess_1") => agent.Say($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"session/request_permission","params":{"sessionId":"{{{session}}}","toolCall":{"toolCallId":"toolu_1","title":"Set-Content probe.txt hi","kind":"execute","status":"pending"},"options":[{"optionId":"allow_once","kind":"allow_once","name":"Allow once"},{"optionId":"allow_always","kind":"allow_always","name":"Always allow"},{"optionId":"reject_once","kind":"reject_once","name":"Deny"}]}}""");
    static Envelope Answer(Guid question, string option, OriginKind origin = OriginKind.Person, Guid? op = null) => Encoding.UTF8.GetBytes(option) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct",
        new("ls", AddressMode.Exact, Guid.NewGuid()), Guid.Empty, 1, 1, Verb.Answer, MessageClass.Normal, Schedule.NextEligibleBoundary, "t", 0, question, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(origin, "pc", null)) : null!;
    async Task<JsonElement> Working(string text = "write it")
    {
        await Ready();
        await adapter.SendAsync(Env(text), default);
        return await Prompted(text);
    }
    async Task<Guid> Asked()
    {
        var question = await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "question").AsTask().WaitAsync(HangGuard);
        return question.QuestionId!.Value;
    }

    [Fact]
    public async Task A_permission_request_is_an_open_question_a_person_answers_with_an_offered_option()
    {
        await Ready();
        await adapter.SendAsync(Env("write it"), default);
        await Prompted("write it");
        AskPermission();
        AskPermission(); // a duplicate keeps its mapping
        var q = await Asked();
        Assert.Equal(new HashSet<Guid> { q }, (await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        var shown = adapter.Question(q)!;
        Assert.Equal(("Set-Content probe.txt hi", "execute"), (shown.Title, shown.Kind));
        Assert.Equal<string>(["allow_once", "allow_always", "reject_once"], shown.Options.Select(o => o.Id));

        var answer = Answer(q, "allow_once");
        var result = await adapter.AnswerAsync(q, answer, default);
        Assert.Equal((Outcome.Answered, S.ProviderAdmitted), (result.Outcome, result.State));
        var response = await agent.Next();
        Assert.Equal((0, "selected", "allow_once"), (response.GetProperty("id").GetInt32(),
            response.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString(),
            response.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString()));
        Assert.Equal(result, await adapter.AnswerAsync(q, answer, default));
        Assert.Equal((Outcome.Refused, true, S.IdentityConflict), await adapter.AnswerAsync(q, Answer(q, "reject_once", op: answer.Fields.OperationId), default)
            is var conflict ? (conflict.Outcome, conflict.ProvenNoEffect, conflict.State) : default);
        Assert.Equal((Outcome.Stale, true), await adapter.AnswerAsync(q, Answer(q, "reject_once"), default) is var again ? (again.Outcome, again.ProvenNoEffect) : default);
        Assert.Null(adapter.Question(q));
        Assert.True(await agent.Silent());
        Assert.Equal((Outcome.Evidence, "allow_once", S.ProviderAdmitted), await adapter.QueryOutcomeAsync(answer.Fields.OperationId, default) is var admitted
            ? (admitted.Outcome, admitted.NativeId, admitted.State) : default);

        // Resolution is the agent's own evidence: its tool call moving on after the response, never the write.
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call_update","toolCallId":"toolu_1","status":"in_progress"}}}""");
        var resolved = await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "question-resolved").AsTask().WaitAsync(HangGuard);
        Assert.Equal((q, answer.Fields.OperationId, S.AnswerResolved), (resolved.QuestionId!.Value, resolved.OperationId!.Value, resolved.State!.Value));
        // The keeper's query sees the same evidence, with the NativeId its journal recorded at admission (headless ask_user Q2).
        Assert.Equal((Outcome.Evidence, "allow_once", S.AnswerResolved), await adapter.QueryOutcomeAsync(answer.Fields.OperationId, default) is var settled
            ? (settled.Outcome, settled.NativeId, settled.State) : default);
    }

    [Fact]
    public async Task A_written_answer_without_the_agents_evidence_is_never_resolved()
    {
        await Ready();
        await adapter.SendAsync(Env("write it"), default);
        await Prompted("write it");
        AskPermission();
        var q = await Asked();
        await adapter.AnswerAsync(q, Answer(q, "allow_once"), default);
        await agent.Next();
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call_update","toolCallId":"toolu_other","status":"in_progress"}}}""");
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call_update","toolCallId":"toolu_1","status":"pending"}}}""");
        agent.Close();
        var kinds = await adapter.SubscribeAsync(0, default).Select(e => e.Kind).TakeWhile(k => k != "unknown").ToListAsync().AsTask().WaitAsync(HangGuard);
        Assert.Contains("question-answered", kinds);
        Assert.DoesNotContain("question-resolved", kinds);
    }

    [Theory]
    [InlineData("unknown-question")]
    [InlineData("not-offered")]
    [InlineData("agent")]
    public async Task An_answer_that_cannot_apply_has_no_effect_and_leaves_the_question_open(string kind)
    {
        await Working();
        AskPermission();
        var q = await Asked();
        var result = kind switch
        {
            "unknown-question" => await adapter.AnswerAsync(Guid.NewGuid(), Answer(q, "allow_once"), default),
            "not-offered" => await adapter.AnswerAsync(q, Answer(q, "allow_forever"), default),
            _ => await adapter.AnswerAsync(q, Answer(q, "allow_once", OriginKind.Agent), default),
        };
        Assert.True(result.ProvenNoEffect);
        Assert.NotEqual(Outcome.Answered, result.Outcome);
        Assert.NotNull(adapter.Question(q));
        Assert.True(await agent.Silent());
    }

    [Fact]
    public async Task Past_the_open_question_cap_a_request_fails_closed_and_no_open_question_is_evicted()
    {
        var other = new FakeAgent();
        var capped = new CopilotAcpAdapter(new AcpClient(other), @"C:\work", capacity: 1);
        var negotiate = capped.NegotiateAsync(default);
        other.Reply(await other.Next(), """{"protocolVersion":1,"agentCapabilities":{},"authMethods":[]}""");
        other.Reply(await other.Next(), """{"sessionId":"sess_1"}""");
        await negotiate;
        await capped.SendAsync(Env("work"), default);
        await other.Next();
        other.Say("""{"jsonrpc":"2.0","id":1,"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":{"toolCallId":"t1","title":"one"},"options":[{"optionId":"allow_once"}]}}""");
        var first = (await capped.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "question").AsTask().WaitAsync(HangGuard)).QuestionId;
        other.Say("""{"jsonrpc":"2.0","id":2,"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":{"toolCallId":"t2","title":"two"},"options":[{"optionId":"allow_once"}]}}""");
        var refused = await other.Next();
        Assert.Equal((2, "cancelled"), (refused.GetProperty("id").GetInt32(), refused.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        Assert.Equal(new HashSet<Guid> { first!.Value }, (await capped.NegotiateAsync(default)).Snapshot.OpenQuestions);
    }

    [Fact]
    public async Task A_cancel_given_up_before_it_starts_leaves_the_question_open_and_answerable()
    {
        await Ready();
        var admitted = await adapter.SendAsync(Env("write it"), default);
        await Prompted("write it");
        AskPermission();
        var q = await Asked();
        using var gaveUp = new CancellationTokenSource();
        gaveUp.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, admitted.NativeId!, 0, CancelScope.Session, gaveUp.Token));
        Assert.True(await agent.Silent());
        Assert.NotNull(adapter.Question(q));
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(q, Answer(q, "reject_once"), default)).Outcome);
    }

    [Fact]
    public async Task Cancel_answers_a_pending_permission_request_cancelled_before_cancelling_the_turn()
    {
        await Ready();
        var admitted = await adapter.SendAsync(Env("write it"), default);
        var prompt = await Prompted("write it");
        AskPermission("7");
        var q = await Asked();
        var cancel = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, admitted.NativeId!, 0, CancelScope.Session, default);
        var first = await agent.Next();
        Assert.Equal((7, "cancelled"), (first.GetProperty("id").GetInt32(), first.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        Assert.Equal("session/cancel", (await agent.Next()).GetProperty("method").GetString());
        AskPermission("8"); // arrives while the turn is being cancelled: answered cancelled, never opened
        var late = await agent.Next();
        Assert.Equal((8, "cancelled"), (late.GetProperty("id").GetInt32(), late.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        agent.Reply(prompt, """{"stopReason":"cancelled"}""");
        await cancel.WaitAsync(HangGuard);
        Assert.Equal(Outcome.Stale, (await adapter.AnswerAsync(q, Answer(q, "allow_once"), default)).Outcome);
    }

    [Fact]
    public async Task Questions_close_with_the_transport_and_ids_never_collide_across_incarnations()
    {
        await Working();
        AskPermission("0", "another-session");
        AskPermission("0");
        var q = await Asked();
        Assert.Single((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);

        var other = new FakeAgent();
        var second = new CopilotAcpAdapter(new AcpClient(other), @"C:\work");
        var negotiate = second.NegotiateAsync(default);
        other.Reply(await other.Next(), """{"protocolVersion":1,"agentCapabilities":{},"authMethods":[]}""");
        other.Reply(await other.Next(), """{"sessionId":"sess_1"}""");
        await negotiate;
        await second.SendAsync(Env("work"), default);
        await other.Next();
        other.Say("""{"jsonrpc":"2.0","id":0,"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":{"toolCallId":"t1","title":"one"},"options":[{"optionId":"allow_once"}]}}""");
        var q2 = (await second.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "question").AsTask().WaitAsync(HangGuard)).QuestionId;
        Assert.NotEqual(q, q2);

        agent.Close();
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "question-closed").AsTask().WaitAsync(HangGuard);
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        Assert.Equal(Outcome.Stale, (await adapter.AnswerAsync(q, Answer(q, "allow_once"), default)).Outcome);
    }

    // Live-shaped (CLI 1.0.127, ask_user once forms are offered): an enum field and the ask_user call's own id.
    void AskForm(string id = "9", string rest = ""","mode":"form","toolCallId":"toolu_9","message":"Tea or coffee?","requestedSchema":{"type":"object","properties":{"drink":{"type":"string","enum":["tea","coffee"]}}}""") =>
        agent.Say($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"elicitation/create","params":{"sessionId":"sess_1"{{{rest}}}}}""");

    // Copilot gives its model ask_user only to a client offering forms. Offered, ask_user's elicitation is an open question named by its
    // session and tool call (as the host names it from the events), answered with the form's own fields; anything else has no effect.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Forms_are_offered_only_when_asked_and_a_form_is_a_question_answered_with_its_fields(bool forms)
    {
        adapter = new(new AcpClient(agent), @"C:\work", forms: forms);
        var negotiate = adapter.NegotiateAsync(default);
        var init = await agent.Next();
        var caps = init.GetProperty("params").GetProperty("clientCapabilities");
        Assert.Equal(forms, caps.TryGetProperty("elicitation", out var e) && e.GetProperty("form").ValueKind == JsonValueKind.Object);
        agent.Reply(init, """{"protocolVersion":1,"agentCapabilities":{},"authMethods":[]}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1"}""");
        await negotiate;
        await adapter.SendAsync(Env("ask me"), default);
        await Prompted("ask me");
        AskForm();
        if (!forms)
        {
            var refused = await agent.Next();
            Assert.Equal((9, -32601), (refused.GetProperty("id").GetInt32(), refused.GetProperty("error").GetProperty("code").GetInt32()));
            Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
            return;
        }
        var q = await Asked();
        Assert.Equal(CopilotAcpAdapter.FormQuestionId("sess_1", "toolu_9"), q);
        var shown = adapter.Question(q)!;
        Assert.Equal(("Tea or coffee?", "form", 0), (shown.Title, shown.Kind, shown.Options.Count));
        Assert.Equal<string>(["drink"], shown.Fields!);

        foreach (var wrong in new[] { "tea", """{"food":"cake"}""", "[]" })
        {
            var no = await adapter.AnswerAsync(q, Answer(q, wrong), default);
            Assert.Equal((Outcome.Refused, true), (no.Outcome, no.ProvenNoEffect));
        }
        Assert.True(await agent.Silent());
        var answer = Answer(q, """{"drink":"tea"}""");
        Assert.Equal((Outcome.Answered, S.ProviderAdmitted), await adapter.AnswerAsync(q, answer, default) is var r ? (r.Outcome, r.State) : default);
        var response = await agent.Next();
        Assert.Equal((9, "accept", "tea"), (response.GetProperty("id").GetInt32(), response.GetProperty("result").GetProperty("action").GetString(),
            response.GetProperty("result").GetProperty("content").GetProperty("drink").GetString()));
        Assert.Null(adapter.Question(q));
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call_update","toolCallId":"toolu_9","status":"completed"}}}""");
        var resolved = await adapter.SubscribeAsync(0, default).FirstAsync(x => x.Kind == "question-resolved").AsTask().WaitAsync(HangGuard);
        Assert.Equal((q, answer.Fields.OperationId), (resolved.QuestionId!.Value, resolved.OperationId!.Value));
    }

    // No form is ever left unanswered: one the host could not name or show is cancelled, a mode not offered is invalid, and one its turn
    // outlived is cancelled when the turn ends.
    [Theory]
    [InlineData("no-tool-call", ""","mode":"form","message":"Tea?","requestedSchema":{"type":"object","properties":{"drink":{"type":"string"}}}""")]
    [InlineData("no-fields", ""","mode":"form","toolCallId":"toolu_9","message":"Tea?","requestedSchema":{"type":"object","properties":{}}""")]
    [InlineData("no-message", ""","mode":"form","toolCallId":"toolu_9","requestedSchema":{"type":"object","properties":{"drink":{"type":"string"}}}""")]
    [InlineData("url", ""","mode":"url","elicitationId":"e1","url":"https://example.invalid/","message":"Sign in","n":1""")]
    [InlineData("turn-end", null)]
    [InlineData("request-scoped", null)]
    public async Task A_form_that_cannot_be_asked_or_that_its_turn_outlived_is_still_answered(string how, string? rest)
    {
        adapter = new(new AcpClient(agent), @"C:\work", forms: true);
        var prompt = await Working();
        if (how == "request-scoped")
        {
            agent.Say("""{"jsonrpc":"2.0","id":9,"method":"elicitation/create","params":{"requestId":1,"mode":"form","toolCallId":"toolu_9","message":"Tea?","requestedSchema":{"type":"object","properties":{"drink":{"type":"string"}}}}}""");
        }
        else if (rest is null) { AskForm(); await Asked(); agent.Reply(prompt, """{"stopReason":"end_turn"}"""); }
        else { AskForm("9", rest); }
        var response = await agent.Next();
        Assert.Equal(9, response.GetProperty("id").GetInt32());
        if (how == "url") { Assert.Equal(-32602, response.GetProperty("error").GetProperty("code").GetInt32()); }
        else { Assert.Equal("cancel", response.GetProperty("result").GetProperty("action").GetString()); }
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
    }

    // A duplicate of the open request keeps it; another request for the same tool call, open or answered, is one the host could not tell
    // apart from it, so it is cancelled rather than left waiting.
    [Fact]
    public async Task Another_form_for_the_same_tool_call_is_cancelled_and_a_duplicate_keeps_the_open_one()
    {
        adapter = new(new AcpClient(agent), @"C:\work", forms: true);
        await Working();
        AskForm();
        var q = await Asked();
        AskForm();
        Assert.True(await agent.Silent());
        AskForm("10");
        var second = await agent.Next();
        Assert.Equal((10, "cancel"), (second.GetProperty("id").GetInt32(), second.GetProperty("result").GetProperty("action").GetString()));
        Assert.Equal(q, Assert.Single((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions));
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(q, Answer(q, """{"drink":"tea"}"""), default)).Outcome);
        Assert.Equal(9, (await agent.Next()).GetProperty("id").GetInt32());
        AskForm("11");
        Assert.Equal(11, (await agent.Next()).GetProperty("id").GetInt32());
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
    }

    // ACP's permission toolCall is a ToolCallUpdate: only its id is required. What the turn's tool_call said fills in what it would allow.
    [Fact]
    public async Task An_id_only_permission_request_shows_what_the_tool_call_reported()
    {
        await Working();
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call","toolCallId":"tool","title":"Delete project directory","kind":"delete","status":"pending"}}}""");
        agent.Say("""{"jsonrpc":"2.0","id":3,"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":{"toolCallId":"tool"},"options":[{"optionId":"allow_once","kind":"allow_once","name":"Allow once"}]}}""");
        var shown = adapter.Question(await Asked())!;
        Assert.Equal(("Delete project directory", "delete"), (shown.Title, shown.Kind));
    }

    [Theory]
    [InlineData("""{"toolCallId":"unknown"},"options":[{"optionId":"allow_once"}]""")]
    [InlineData("""{"toolCallId":"t","title":"rm"},"options":[]""")]
    [InlineData("""{"toolCallId":"t","title":"rm"},"options":[{"name":"Allow"}]""")]
    public async Task A_request_that_cannot_say_what_it_would_allow_or_offers_no_usable_option_fails_closed(string rest)
    {
        await Working();
        agent.Say("""{"jsonrpc":"2.0","id":4,"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":""" + rest + "}}");
        var response = await agent.Next();
        Assert.Equal((4, "cancelled"), (response.GetProperty("id").GetInt32(), response.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
    }

    [Fact]
    public async Task A_question_its_turn_outlived_is_closed_and_no_longer_answerable()
    {
        var prompt = await Working();
        AskPermission("7");
        var q = await Asked();
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        var closed = await agent.Next();
        Assert.Equal((7, "cancelled"), (closed.GetProperty("id").GetInt32(), closed.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind.StartsWith("turn-end:", StringComparison.Ordinal)).AsTask().WaitAsync(HangGuard);
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        Assert.Equal((Outcome.Stale, true), await adapter.AnswerAsync(q, Answer(q, "allow_once"), default) is var late ? (late.Outcome, late.ProvenNoEffect) : default);
        Assert.True(await agent.Silent());
    }

    [Fact]
    public async Task A_replayed_request_never_reopens_a_question_already_answered()
    {
        await Working();
        AskPermission("7");
        var q = await Asked();
        await adapter.AnswerAsync(q, Answer(q, "allow_once"), default);
        await agent.Next();
        AskPermission("7");
        Assert.True(await agent.Silent());
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        Assert.Equal(Outcome.Stale, (await adapter.AnswerAsync(q, Answer(q, "reject_once"), default)).Outcome);
        Assert.True(await agent.Silent());
    }

    [Fact]
    public async Task Refused_requests_never_crowd_out_the_record_of_an_answered_question()
    {
        await Working();
        AskPermission("7");
        var q = await Asked();
        await adapter.AnswerAsync(q, Answer(q, "allow_once"), default);
        await agent.Next();
        for (var i = 100; i < 100 + CopilotAcpAdapter.Capacity + 5; i++)
        {
            agent.Say($$$"""{"jsonrpc":"2.0","id":{{{i}}},"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":{"toolCallId":"x"},"options":[{"optionId":"allow_once"}]}}""");
        }
        AskPermission("7");
        await adapter.NegotiateAsync(default);
        await Task.Delay(200);
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        Assert.Equal(Outcome.Stale, (await adapter.AnswerAsync(q, Answer(q, "reject_once"), default)).Outcome);
    }

    [Fact]
    public async Task A_native_id_reused_in_a_later_turn_is_a_different_question()
    {
        var prompt = await Working("first");
        AskPermission("7");
        var first = await Asked();
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        await agent.Next(); // the closed question's "cancelled"
        await adapter.SendAsync(Env("second"), default);
        await Prompted("second");
        AskPermission("7");
        var second = (await adapter.SubscribeAsync(0, default).Where(e => e.Kind == "question").Skip(1).FirstAsync().AsTask().WaitAsync(HangGuard)).QuestionId!.Value;
        Assert.NotEqual(first, second);
        Assert.Equal(Outcome.Stale, (await adapter.AnswerAsync(first, Answer(first, "allow_once"), default)).Outcome);
        Assert.NotNull(adapter.Question(second));
    }

    [Fact]
    public async Task A_finished_turns_cancelled_responses_reach_the_agent_before_the_next_prompt()
    {
        var prompt = await Working("first");
        AskPermission("7");
        await Asked();
        var next = adapter.SendAsync(Env("second"), default);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        var closed = await agent.Next();
        Assert.Equal((7, "cancelled"), (closed.GetProperty("id").GetInt32(), closed.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await next.WaitAsync(HangGuard)).Outcome);
    }

    // #8288 row 1 (N1a): a turn the runtime starts itself (a /every or /after scheduled prompt, background completion) is a turn too.
    // Live-shaped (CLI 1.0.128 probe): github.com/copilot/sessionEvent notifications the client subscribed to at initialize.
    void Runtime(string type, string data = "{}", string session = "sess_1", string? agentId = null) => agent.Say(
        $$$"""{"jsonrpc":"2.0","method":"github.com/copilot/sessionEvent","params":{"sessionId":"{{{session}}}","type":"{{{type}}}","timestamp":"2026-12-17T16:24:31.355Z","data":{{{data}}}{{{(agentId is null ? "" : $",\"agentId\":\"{agentId}\"")}}}}}""");

    [Fact]
    public async Task Initialize_subscribes_to_the_runtimes_turn_events_as_an_automated_client()
    {
        var negotiate = adapter.NegotiateAsync(default);
        var init = await agent.Next();
        var meta = init.GetProperty("params").GetProperty("clientCapabilities").GetProperty("_meta").GetProperty("github.com/copilot");
        Assert.Equal<string>(["assistant.turn_start", "assistant.idle", "session.idle", "subagent.started", "subagent.completed", "subagent.failed"],
            meta.GetProperty("events").EnumerateArray().Select(e => e.GetString()!));
        Assert.Equal(JsonValueKind.False, meta.GetProperty("interactive").ValueKind);
        agent.Reply(init, """{"protocolVersion":1,"agentCapabilities":{},"authMethods":[]}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1"}""");
        await negotiate;
    }

    [Fact]
    public async Task A_turn_the_runtime_starts_holds_prompts_until_it_settles_and_is_reported_as_a_turn()
    {
        await Ready();
        // Not ours: another session's turn and a subagent's turn never start one.
        Runtime("assistant.turn_start", """{"turnId":"0"}""", session: "sess_2");
        Runtime("assistant.turn_start", """{"turnId":"0"}""", agentId: "sub-1");
        Runtime("assistant.turn_start", """{"turnId":"0","interactionId":"i1","agentMode":"interactive"}""");
        Runtime("assistant.turn_start", """{"turnId":"1"}"""); // a run has several model turns: still one runtime turn
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "turn-start").AsTask().WaitAsync(HangGuard);
        var held = adapter.SendAsync(Env("after"), default);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        Assert.Equal(("acp-run-1", 1), adapter.Running is { } r ? (r.Turn, r.Held) : default);
        Assert.Equal(("acp-run-1", 1), adapter.TurnReport is { } t ? (t.Turn, t.Held) : default);
        Assert.Equal("acp-run-1", (await adapter.NegotiateAsync(default)).Snapshot.TurnId);
        Assert.Equal(Outcome.Stale, (await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "acp-run-1", 0, CancelScope.Session, default)).Outcome);
        Runtime("assistant.idle", "{}", agentId: "sub-1");
        Assert.True(await agent.Silent());
        Runtime("assistant.idle");
        var prompt = await Prompted("after");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        var events = await adapter.SubscribeAsync(0, default).Where(e => e.Kind != "background").Take(5).ToListAsync().AsTask().WaitAsync(HangGuard);
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:idle", "turn-start", "turn-end:end_turn"], events.Select(e => e.Kind));
        Assert.Equal(("acp-run-1", "acp-run-1", "acp-turn-1"), (events[1].TurnId, events[2].TurnId, events[3].TurnId));
        Assert.Null(events[1].OperationId);
    }

    [Fact]
    public async Task The_runtimes_turn_events_during_our_own_prompt_are_that_prompts_turn()
    {
        var prompt = await Working("mine");
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        Runtime("assistant.idle");
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:end_turn"], await Events(3));
        Assert.Null(adapter.Running);
        await adapter.SendAsync(Env("next"), default);
        await Prompted("next");
    }

    [Fact]
    public async Task A_question_asked_in_a_runtime_turn_is_answerable_in_it_and_closed_when_it_settles()
    {
        await Ready();
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        AskPermission("7");
        var q = await Asked();
        Assert.NotNull(adapter.Question(q));
        Runtime("assistant.idle", """{"aborted":true}""");
        var closed = await agent.Next();
        Assert.Equal((7, "cancelled"), (closed.GetProperty("id").GetInt32(), closed.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        Assert.Equal<string>(["negotiated", "turn-start", "question", "question-closed", "turn-end:aborted"], await Events(5));
        Assert.Equal(Outcome.Stale, (await adapter.AnswerAsync(q, Answer(q, "allow_once"), default)).Outcome);

        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        AskPermission("8");
        var second = (await adapter.SubscribeAsync(0, default).Where(e => e.Kind == "question").Skip(1).FirstAsync().AsTask().WaitAsync(HangGuard));
        Assert.Equal("acp-run-2", second.TurnId);
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(second.QuestionId!.Value, Answer(second.QuestionId!.Value, "allow_once"), default)).Outcome);
    }

    // #8288 row 9 (N9): background work is what the runtime still runs after its loop went idle (assistant.idle) until the session is idle
    // (session.idle: no background agents or attached shells in flight, CLI 1.0.129 schema), and each subagent from its start to its end.
    async Task<int> Background(int nth) => await adapter.SubscribeAsync(0, default).Where(e => e.Kind == "background").Skip(nth - 1).FirstAsync()
        .AsTask().WaitAsync(HangGuard) is not null ? adapter.BackgroundWork : -1;
    void Subagent(string type, string call, string agentId = "agent-1") => Runtime(type, $$"""{"toolCallId":"{{call}}","agentName":"explore","agentDisplayName":"Explore","agentDescription":"d","executionMode":"background"}""", agentId: agentId);

    [Fact]
    public async Task Background_work_runs_from_the_loops_idle_until_the_session_is_idle_and_never_holds_a_prompt()
    {
        await Ready();
        Assert.Equal(0, adapter.BackgroundWork);
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        Subagent("subagent.started", "call-1");
        Assert.Equal(1, await Background(1));
        Subagent("subagent.started", "call-2", "agent-2");
        Subagent("subagent.started", "call-2", "agent-2"); // a replay of the same start is the same agent
        Assert.Equal(2, await Background(2));
        Runtime("assistant.idle");
        Assert.Equal(2, adapter.BackgroundWork);
        Subagent("subagent.completed", "call-1");
        Assert.Equal(1, await Background(3));
        Subagent("subagent.failed", "call-2", "agent-2");
        Runtime("session.idle", "{}", session: "sess_2");
        await RuntimeTurn(2); // events are read in order: both above were seen
        Assert.Equal(1, adapter.BackgroundWork); // agents done, but the session is not idle yet: an attached shell may still run
        Assert.Null(adapter.Running);
        await adapter.SendAsync(Env("while-background"), default);
        agent.Reply(await Prompted("while-background"), """{"stopReason":"end_turn"}""");
        Runtime("session.idle");
        Assert.Equal(0, await Background(4));
        Assert.All(await adapter.SubscribeAsync(0, default).Where(e => e.Kind == "background").Take(4).ToListAsync().AsTask().WaitAsync(HangGuard),
            e => Assert.True(e.TurnId is null && e.OperationId is null));
    }
    async Task RuntimeTurn(int nth)
    {
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        await adapter.SubscribeAsync(0, default).Where(e => e.Kind == "turn-start").Skip(nth - 1).FirstAsync().AsTask().WaitAsync(HangGuard);
        Runtime("assistant.idle");
        await adapter.SubscribeAsync(0, default).Where(e => e.Kind.StartsWith("turn-end:")).Skip(nth - 1).FirstAsync().AsTask().WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Our_own_prompts_idle_opens_background_work_a_subagents_idle_does_not_and_the_session_idle_clears_what_was_missed()
    {
        var prompt = await Working("mine");
        Runtime("assistant.idle", "{}", agentId: "agent-1");
        Assert.True(await agent.Silent());
        Assert.Equal(0, adapter.BackgroundWork);
        Runtime("assistant.idle");
        Assert.Equal(1, await Background(1));
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Subagent("subagent.started", "call-9");
        Runtime("session.idle"); // the session is idle with nothing in flight, so an end it never sent is not waited on
        Assert.Equal(0, await Background(2));
    }

    [Fact]
    public async Task A_closed_transport_leaves_no_background_work_behind()
    {
        await Ready();
        Subagent("subagent.started", "call-1");
        Assert.Equal(1, await Background(1));
        agent.Close();
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "unknown").AsTask().WaitAsync(HangGuard);
        Assert.Equal(0, adapter.BackgroundWork);
    }

    // The adapter's backoff and stall waits, each finishing only when a test releases it.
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
        public async Task<TaskCompletionSource> Pending(TimeSpan delay)
        {
            for (var until = DateTime.UtcNow + HangGuard; DateTime.UtcNow < until; await Task.Delay(5))
            {
                lock (waits) { if (waits.FirstOrDefault(w => w.Delay == delay && !w.Done.Task.IsCompleted) is { Done: { } done }) { return done; } }
            }
            throw new TimeoutException($"no {delay} wait");
        }
    }
    readonly Clock clock = new();
    void Clocked(bool forms = false) => adapter = new(new AcpClient(agent), @"C:\work", forms: forms, wait: clock.Wait);
    // The CLI's own words for a managed policy it could not apply (1.0.126), never to be logged.
    void Fail(JsonElement prompt, int code = -32603) => agent.Say($$$"""{"jsonrpc":"2.0","id":{{{prompt.GetProperty("id").GetInt64()}}},"error":{"code":{{{code}}},"message":"Execution failed: GenericFailure, Managed MCP policy could not be applied"}}""");

    [Fact]
    public async Task An_error_answer_before_any_content_sends_that_prompt_again_after_a_backoff_ahead_of_held_work()
    {
        Clocked();
        await Ready();
        var env = Env("first");
        await adapter.SendAsync(env, default);
        Fail(await Prompted("first"));
        var held = adapter.SendAsync(Env("second"), default);
        var backoff = await clock.Pending(TimeSpan.FromSeconds(2));
        Assert.True(await agent.Silent() && !held.IsCompleted);
        Assert.Equal((Outcome.Evidence, S.ProviderAdmitted), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
        backoff.SetResult();
        var again = await Prompted("first");
        Assert.True(await agent.Silent() && !held.IsCompleted);
        agent.Reply(again, """{"stopReason":"end_turn"}""");
        await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.Equal<string>(["negotiated", "turn-start", "prompt-error", "turn-start", "turn-end:end_turn", "turn-start"], await Events(6));
        Assert.Equal((Outcome.Evidence, S.Processed, "acp-turn-1"), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var r ? (r.Outcome, r.State, r.NativeId) : default);
        Assert.Null(adapter.Fault);
    }
    [Fact]
    public async Task Error_answers_in_a_row_fault_the_session_under_fixed_log_codes_and_a_normal_turn_end_recovers_it()
    {
        Clocked();
        await Ready();
        var log = Channel.CreateUnbounded<string>();
        using var stop = new CancellationTokenSource();
        var logging = AgentBridge.Inbox.Keeper.KeeperServe.LogFaultsAsync(adapter.SubscribeAsync(0, stop.Token), line => log.Writer.TryWrite(line), stop.Token);
        await adapter.SendAsync(Env("x"), default);
        for (var i = 1; i <= CopilotAcpAdapter.FaultAfter; i++)
        {
            Assert.Null(adapter.Fault);
            Fail(await Prompted("x"));
            (await clock.Pending(TimeSpan.FromSeconds(2 << (i - 1)))).SetResult();
        }
        Assert.Equal("prompt-failed", adapter.Fault);
        var last = await Prompted("x");
        agent.Update("agent_message_chunk");
        Assert.Equal<string>(["negotiated", "turn-start", "prompt-error", "turn-start", "prompt-error", "turn-start", "fault:prompt-failed", "prompt-error",
            "turn-start", "ingested", "recovered"], await Events(11));
        Assert.Null(adapter.Fault);
        agent.Reply(last, """{"stopReason":"end_turn"}""");
        Assert.Equal("turn-end:end_turn", (await Events(12))[^1]);
        var lines = await log.Reader.ReadAllAsync().Take(5).ToListAsync().AsTask().WaitAsync(HangGuard);
        Assert.Equal<string>(["keeper: acp-prompt-error: the prompt goes again after a backoff (acp-turn-1)", "keeper: acp-prompt-error: the prompt goes again after a backoff (acp-turn-1)",
            "keeper: acp-prompt-failed: prompts keep failing (acp-turn-1)", "keeper: acp-prompt-error: the prompt goes again after a backoff (acp-turn-1)", "keeper: acp-recovered (-)"], lines);
        stop.Cancel();
        await logging.WaitAsync(HangGuard);
    }
    // FABLE-KEEPER-TURN-NEVER-ENDS item 3: the trace keeps the last lines only, each on one line and cut short, and a streamed run as one line.
    [Fact]
    public void An_acp_trace_keeps_only_its_latest_lines_each_cut_short_and_a_repeated_line_once_with_its_count()
    {
        var trace = new AcpTrace(3) { Clock = () => new DateTimeOffset(2026, 1, 2, 3, 4, 5, 678, TimeSpan.Zero) };
        foreach (var line in new[] { "a", "b", "c\r\nd", "c\r\nd", new string('e', 300) }) { trace.Add(line); }
        var kept = trace.Since(0);
        Assert.Equal<string>(["03:04:05.678 b", "03:04:05.678 c  d (x2)", "03:04:05.678 " + new string('e', AcpTrace.Width)], [.. kept.Select(l => l.Line)]);
        Assert.Empty(trace.Since(kept[^1].Seq));
        trace.Add("f");
        Assert.Equal<string>(["03:04:05.678 f"], [.. trace.Since(kept[^1].Seq).Select(l => l.Line)]);
    }
    async Task<(Channel<string> Log, CancellationTokenSource Stop, Task Logging)> Traced(AcpTrace trace, bool clocked = false)
    {
        adapter = clocked ? new(new AcpClient(agent) { Trace = trace }, @"C:\work", wait: clock.Wait) : new(new AcpClient(agent) { Trace = trace }, @"C:\work");
        await Ready();
        var (log, stop) = (Channel.CreateUnbounded<string>(), new CancellationTokenSource());
        return (log, stop, AgentBridge.Inbox.Keeper.KeeperServe.LogFaultsAsync(adapter.SubscribeAsync(0, stop.Token), line => log.Writer.TryWrite(line), stop.Token, trace.Since));
    }
    static async Task<List<string>> Logged(Channel<string> log, int count) =>
        [.. (await log.Reader.ReadAllAsync().Take(count).ToListAsync().AsTask().WaitAsync(HangGuard)).Select(l => l.StartsWith("keeper: acp-trace: ") ? "trace: " + l[(19 + 13)..] : l)];
    // An error answer is logged with the frames that led to it, by shape only: the prompt's text and the agent's error words stay out.
    [Fact]
    public async Task An_error_answer_is_logged_with_the_acp_frames_before_it_by_shape_never_their_text()
    {
        var (log, stop, logging) = await Traced(new AcpTrace(), clocked: true);
        await adapter.SendAsync(Env("secret words"), default);
        var prompt = await Prompted("secret words");
        agent.Say("a banner, not a message");
        Fail(prompt);
        Assert.Equal<string>(["keeper: acp-prompt-error: the prompt goes again after a backoff (acp-turn-1)", "trace: out: initialize id 0", "trace: in: result id 0",
            "trace: out: session/new id 1", "trace: in: result id 1", "trace: out: session/prompt id 2", "trace: in: not a message (23 chars)", "trace: in: error id 2 code -32603"],
            await Logged(log, 8));
        stop.Cancel();
        await logging.WaitAsync(HangGuard);
    }
    // Q8's read of #8549: what the agent names (a method, a request id, an update kind, an event type, a stop reason) is shown only when it
    // is a value this client knows; anything else, even a short identifier, is a fixed marker, so an agent-chosen word never reaches the log.
    [Fact]
    public async Task An_agent_chosen_name_never_reaches_the_trace_only_known_labels_do()
    {
        var (log, stop, logging) = await Traced(new AcpTrace(), clocked: true);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        agent.Say("""{"jsonrpc":"2.0","method":"hunter2","params":{"type":"hunter2","update":{"sessionUpdate":"hunter2"}}}""");
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","type":"hunter2"}}""");
        agent.Update("hunter2");
        agent.Say("""{"jsonrpc":"2.0","id":"hunter2","method":"hunter2","params":{}}""");
        agent.Reply(first, """{"stopReason":"hunter2"}""");
        await adapter.SendAsync(Env("second"), default);
        Fail(await Prompted("second"));
        var lines = new List<string>();
        while (lines.LastOrDefault()?.Contains("in: error id") != true) { lines.Add(await log.Reader.ReadAsync().AsTask().WaitAsync(HangGuard)); }
        Assert.DoesNotContain(lines, l => l.Contains("hunter2"));
        Assert.Contains(lines, l => l.EndsWith("in: other other"));
        Assert.Contains(lines, l => l.Contains("in: session/update other"));
        Assert.Contains(lines, l => l.EndsWith("in: other id string(7)"));
        Assert.Contains(lines, l => l.EndsWith("stopReason other"));
        stop.Cancel();
        await logging.WaitAsync(HangGuard);
    }
    // An answer that cannot be read, and then the transport closing, are each logged under a fixed code with only the trace since the last dump.
    [Fact]
    public async Task An_unreadable_answer_and_a_closed_transport_are_logged_with_only_the_trace_since_the_last_dump()
    {
        var (log, stop, logging) = await Traced(new AcpTrace());
        await adapter.SendAsync(Env("working"), default);
        var prompt = await Prompted("working");
        agent.Update("agent_message_chunk");
        agent.Update("agent_message_chunk");
        agent.Update("my token is hunter2");
        agent.Reply(prompt, "{}");
        Assert.Equal<string>(["keeper: acp-prompt-unknown: no readable answer (malformed, or the transport closed) (acp-turn-1)", "trace: out: initialize id 0",
            "trace: in: result id 0", "trace: out: session/new id 1", "trace: in: result id 1", "trace: out: session/prompt id 2",
            "trace: in: session/update agent_message_chunk (x2)", "trace: in: session/update other", "trace: in: result id 2"], await Logged(log, 9));
        agent.Close();
        var closed = await Logged(log, 2);
        Assert.StartsWith("keeper: acp-prompt-unknown: ", closed[0]);
        Assert.Equal("trace: closed with 0 pending", closed[1]);
        stop.Cancel();
        await logging.WaitAsync(HangGuard);
    }
    // An error once the turn began settles it (the agent may have acted, so it is never sent again), as does one for a request the agent
    // could not take; the next prompt goes at once.
    [Theory]
    [InlineData(-32603, true)]
    [InlineData(-32602, false)]
    public async Task An_error_answer_that_cannot_be_retried_ends_that_turn_and_the_next_prompt_goes(int code, bool content)
    {
        Clocked();
        await Ready();
        var env = Env("working");
        await adapter.SendAsync(env, default);
        var prompt = await Prompted("working");
        if (content) { agent.Update("agent_message_chunk"); }
        var held = adapter.SendAsync(Env("next"), default);
        Assert.True(await agent.Silent());
        Fail(prompt, code);
        await Prompted("next");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.Equal<string>(["negotiated", "turn-start", .. content ? ["ingested"] : Array.Empty<string>(), "turn-end:error", "turn-start"], await Events(content ? 5 : 4));
        Assert.Equal((Outcome.Evidence, content ? S.RuntimeIngested : S.ProviderAdmitted), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
        Assert.Equal((Outcome.CancelUnknown, "outcome-unknown:prompt-error"), await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "acp-turn-1", 0, CancelScope.Session, default) is var c ? (c.Outcome, c.Reason) : default);
    }
    [Fact]
    public async Task A_prompt_with_no_content_past_the_stall_limit_faults_the_session_without_cancelling_and_its_content_recovers_it()
    {
        Clocked();
        await Ready();
        await adapter.SendAsync(Env("slow"), default);
        var prompt = await Prompted("slow");
        (await clock.Pending(CopilotAcpAdapter.StallAfter)).SetResult();
        Assert.Equal<string>(["negotiated", "turn-start", "fault:prompt-stalled"], await Events(3));
        Assert.Equal("prompt-stalled", adapter.Fault);
        Assert.True(await agent.Silent());
        agent.Update("agent_message_chunk");
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "fault:prompt-stalled", "ingested", "recovered", "turn-end:end_turn"], await Events(6));
        Assert.Null(adapter.Fault);
    }
    [Fact]
    public async Task Transport_close_while_a_prompt_waits_to_go_again_leaves_it_reconciling_never_refused()
    {
        Clocked();
        await Ready();
        var env = Env("first");
        await adapter.SendAsync(env, default);
        Fail(await Prompted("first"));
        var backoff = await clock.Pending(TimeSpan.FromSeconds(2));
        agent.Close();
        Assert.Equal<string>(["negotiated", "turn-start", "prompt-error", "unknown"], await Events(4));
        Assert.Equal((Outcome.Unknown, "reconciling"), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.Reason) : default);
        backoff.SetResult();
        Assert.True(await agent.Silent());
    }
    // A cancel names the turn its caller was given, which a prompt going again keeps: while it waits it is withdrawn, never sent again.
    [Fact]
    public async Task Cancel_while_a_prompt_waits_to_go_again_withdraws_it_and_held_work_goes_on()
    {
        Clocked();
        await Ready();
        var env = Env("first");
        var turn = (await adapter.SendAsync(env, default)).NativeId!;
        Fail(await Prompted("first"));
        var backoff = await clock.Pending(TimeSpan.FromSeconds(2));
        var held = adapter.SendAsync(Env("second"), default);
        var c = await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default);
        Assert.Equal((Outcome.CancelUnknown, "outcome-unknown:prompt-error"), (c.Outcome, c.Reason));
        await Prompted("second"); // without waiting out the withdrawn prompt's backoff
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.Equal<string>(["negotiated", "turn-start", "prompt-error", "turn-end:error", "turn-start"], await Events(5));
        Assert.Equal((Outcome.Evidence, S.ProviderAdmitted, turn), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State, q.NativeId) : default);
        backoff.SetResult();
        Assert.True(await agent.Silent());
    }
    // A response the client could not decode is not a stall: nothing more can show progress for it, so it is never faulted as one.
    [Fact]
    public async Task An_undecodable_response_cancels_the_stall_watch()
    {
        Clocked();
        await Ready();
        await adapter.SendAsync(Env("first"), default);
        var prompt = await Prompted("first");
        var stall = await clock.Pending(CopilotAcpAdapter.StallAfter);
        agent.Say($$$"""{"jsonrpc":"2.0","id":{{{prompt.GetProperty("id").GetInt64()}}}}""");
        Assert.Equal("unknown", (await Events(3))[^1]);
        Assert.True(stall.Task.IsCanceled);
    }
    // While it is being written again it can be neither withdrawn nor yet cancelled; a cancel then is unknown and not kept, so the next reaches it.
    [Fact]
    public async Task Cancel_while_a_prompt_is_written_again_is_unknown_and_a_later_cancel_reaches_it()
    {
        Clocked();
        await Ready();
        var turn = (await adapter.SendAsync(Env("first"), default)).NativeId!;
        Fail(await Prompted("first"));
        Task<AdapterResult>? during = null;
        agent.OnPrompt = () => during = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default);
        (await clock.Pending(TimeSpan.FromSeconds(2))).SetResult();
        var again = await Prompted("first");
        Assert.Equal((Outcome.CancelUnknown, "outcome-unknown:prompt-resending"), await during!.WaitAsync(HangGuard) is var d ? (d.Outcome, d.Reason) : default);
        var cancel = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default);
        Assert.Equal("session/cancel", (await agent.Next()).GetProperty("method").GetString());
        agent.Reply(again, """{"stopReason":"cancelled"}""");
        Assert.Equal(Outcome.CancelUnknown, (await cancel.WaitAsync(HangGuard)).Outcome);
    }
    // A permission request, even with no turn content before it, shows the prompt running: a tool a person allowed may have run, so an
    // error answering that prompt ends it and never sends it again (nor does waiting on a person count as a stall). So does an ask_user form.
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_prompt_that_asked_a_question_is_never_sent_again_after_an_error(bool form)
    {
        Clocked(form);
        await Ready();
        await adapter.SendAsync(Env("first"), default);
        var prompt = await Prompted("first");
        var stall = await clock.Pending(CopilotAcpAdapter.StallAfter);
        if (form) { AskForm(); } else { AskPermission(); }
        var q = await Asked();
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(q, Answer(q, form ? """{"drink":"tea"}""" : "allow_once"), default)).Outcome);
        var answered = (await agent.Next()).GetProperty("result");
        Assert.Equal(form ? "accept" : "allow_once", form ? answered.GetProperty("action").GetString() : answered.GetProperty("outcome").GetProperty("optionId").GetString());
        stall.SetResult();
        Fail(prompt);
        Assert.Equal("turn-end:error", (await Events(5))[^1]);
        await adapter.SendAsync(Env("second"), default);
        await Prompted("second");
    }
    // An error answering a prompt being cancelled (it may come instead of "cancelled") ends it: the cancel is not undone by sending it again.
    [Fact]
    public async Task A_cancelled_prompt_answered_with_an_error_is_not_sent_again()
    {
        Clocked();
        await Ready();
        var turn = (await adapter.SendAsync(Env("first"), default)).NativeId!;
        var prompt = await Prompted("first");
        var cancel = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default);
        Assert.Equal("session/cancel", (await agent.Next()).GetProperty("method").GetString());
        Fail(prompt);
        Assert.Equal((Outcome.CancelUnknown, "outcome-unknown:prompt-error"), await cancel.WaitAsync(HangGuard) is var c ? (c.Outcome, c.Reason) : default);
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:error"], await Events(3));
        Assert.True(await agent.Silent());
    }
    // Only an error the agent sent is its answer; a response this client could not decode stays unknown and blocks the session, as before.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_agent_error_ends_the_turn_but_an_undecodable_response_stays_unknown(bool sent)
    {
        Clocked();
        await Ready();
        await adapter.SendAsync(Env("first"), default);
        var prompt = await Prompted("first");
        agent.Update("agent_message_chunk");
        var held = adapter.SendAsync(Env("second"), default);
        if (sent) { Fail(prompt); } else { agent.Say($$$"""{"jsonrpc":"2.0","id":{{{prompt.GetProperty("id").GetInt64()}}}}"""); }
        Assert.Equal(sent ? "turn-end:error" : "unknown", (await Events(4))[^1]);
        if (sent) { await Prompted("second"); } else { Assert.True(await agent.Silent() && !held.IsCompleted); }
    }

    // #8288 row 2 (N2): the slash commands the runtime lists (ACP available_commands_update) are the session's commands[], each update
    // replacing the last. A message whose first token is one goes out as its own session/prompt once the session is idle, never by steering.
    void Commands(string names, string session = "sess_1") => agent.Say(
        $$$$"""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"{{{{session}}}}","update":{"sessionUpdate":"available_commands_update","availableCommands":[{{{{names}}}}]}}}""");
    Task Published(int count) => adapter.SubscribeAsync(0, default).Where(e => e.Kind == "commands").Skip(count - 1).FirstAsync().AsTask().WaitAsync(HangGuard);

    [Fact]
    public async Task The_runtimes_slash_commands_are_published_and_replaced_by_each_update()
    {
        await Ready();
        Assert.Empty(adapter.Commands);
        Commands("""{"name":"model","description":"Pick a model","input":{"hint":"model id"}},{"name":"compact","description":"Compact"}""");
        await Published(1);
        Assert.Equal<string>(["model", "compact"], adapter.Commands);
        Commands("""{"name":"other"}""", session: "sess_2"); // another session's list is not this one's
        Commands("""{"name":"help","description":"Help"},{"description":"no name"}""");
        await Published(2);
        Assert.Equal<string>(["help"], adapter.Commands);
        Assert.True(adapter.IsCommand("/help me") && adapter.IsCommand("  /help") && !adapter.IsCommand("/model") && !adapter.IsCommand("help") && !adapter.IsCommand("/helps"));
        Assert.Null(adapter.Running); // a commands update is not turn content
    }

    [Fact]
    public async Task A_listed_slash_command_goes_as_a_session_prompt_when_the_session_is_idle()
    {
        await Ready();
        Commands("""{"name":"compact"}""");
        await Published(1);
        var sent = adapter.SendAsync(Env("/compact"), default);
        var prompt = await Prompted("/compact");
        Assert.Equal(Outcome.Admitted, (await sent.WaitAsync(HangGuard)).Outcome);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "commands", "turn-start", "turn-end:end_turn"], await Events(4));
    }

    [Fact]
    public async Task A_listed_slash_command_during_a_turn_is_never_steered_and_goes_once_the_turn_ends()
    {
        var prompt = await Working("first");
        Commands("""{"name":"compact"}""");
        await Published(1);
        Assert.Equal((Outcome.Unsupported, "acp:command-next-turn"), await adapter.SteerAsync(Env("/compact", cls: MessageClass.Urgent), default) is var s ? (s.Outcome, s.Reason) : default);
        Assert.Equal((Outcome.Unsupported, Capabilities.Unsupported(Cap.Steer)), await adapter.SteerAsync(Env("/nope"), default) is var n ? (n.Outcome, n.Reason) : default);
        var held = adapter.SendAsync(Env("/compact", cls: MessageClass.Urgent), default);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        Assert.Equal((1, 0), adapter.TurnReport is { } t ? (t.Held, t.Urgent) : default); // never counted as urgent mail a steer could take
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        await Prompted("/compact");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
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
        await admitted.WaitAsync(HangGuard);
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

    // #8288 row 16 (N16a): a headless session's turns, kept by its keeper and served as session.history.
    void Said(string update) => agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":""" + update + "}}");
    void Chunk(string kind, string text) => Said($$$"""{"sessionUpdate":"{{{kind}}}","content":{"type":"text","text":"{{{text}}}"}}""");
    static string Folder() => Path.Combine(AppContext.BaseDirectory, "transcripts-" + Guid.NewGuid().ToString("N"));
    static async Task<IReadOnlyList<AgentBridge.Protocol.HistoryTurn>> Kept(string folder, int count, bool running = false)
    {
        for (var waited = TimeSpan.Zero; waited < HangGuard; waited += TimeSpan.FromMilliseconds(20))
        {
            if (KeeperTranscript.Read(folder, "sess_1", null, 50).Turns is { } turns && turns.Count == count && (turns[^1].Running == true) == running) { return turns; }
            await Task.Delay(20);
        }
        throw new TimeoutException();
    }

    [Fact]
    public async Task A_headless_turn_is_kept_for_history_when_it_ends_with_its_tool_call_and_updates_as_one_part()
    {
        var folder = Folder();
        adapter = new(new AcpClient(agent), @"C:\work") { Transcript = new(folder) };
        try
        {
            var prompt = await Working("mine");
            Chunk("agent_thought_chunk", "think");
            Chunk("agent_message_chunk", "hel");
            Chunk("agent_message_chunk", "lo");
            Said("""{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Read file","kind":"read","status":"pending"}""");
            Said("""{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"completed"}""");
            var live = Assert.Single(await Kept(folder, 1, running: true)); // served while it runs, marked so
            Assert.Equal("mine", live.Prompt!.Text);
            agent.Reply(prompt, """{"stopReason":"end_turn"}""");
            var mine = Assert.Single(await Kept(folder, 1));
            Assert.Equal(live.Id, mine.Id);
            Assert.Equal((AgentBridge.Protocol.TurnKind.User, "mine"), (mine.Kind!.Value, mine.Prompt!.Text));
            Assert.Equal<string>(["Reasoning:think", "Response:hello", "Tool:t1"], mine.Parts.Select(p => $"{p.Kind}:{p.Text ?? p.Id}"));
            Assert.Equal(("Read file", AgentBridge.Protocol.ToolStatus.Done), (mine.Parts[2].Tool!.Name, mine.Parts[2].Tool!.Status));
            Assert.Empty(Directory.GetFiles(folder, "*.tmp"));

            Runtime("assistant.turn_start", """{"turnId":"0"}""");
            Chunk("user_message_chunk", "every 5m");
            Chunk("agent_message_chunk", "tick");
            Runtime("assistant.idle");
            var both = await Kept(folder, 2);
            Assert.Equal((AgentBridge.Protocol.TurnKind.Scheduled, "every 5m", "tick"), (both[1].Kind!.Value, both[1].Prompt!.Text, both[1].Parts[0].Text));
            // Paged newest first by a turn-id cursor; the oldest page says where the session starts; a cursor no longer kept is stale.
            var newest = KeeperTranscript.Read(folder, "sess_1", null, 1);
            Assert.Equal((both[1].Id, both[1].Id), (newest.Turns![0].Id, newest.Before));
            var oldest = KeeperTranscript.Read(folder, "sess_1", newest.Before, 1);
            Assert.Equal((mine.Id, (string?)null, mine.At), (oldest.Turns![0].Id, oldest.Before, oldest.Start!.At));
            Assert.True(KeeperTranscript.Read(folder, "sess_1", "gone", 1).Stale == true);
        }
        finally { Directory.Delete(folder, true); }
    }

    // A load's replay rebuilds the transcript (never appended to what was kept), its ids stable; a failed load keeps what was.
    [Fact]
    public async Task A_resumed_sessions_replay_replaces_its_transcript_and_a_failed_load_keeps_it()
    {
        var folder = Folder();
        try
        {
            string[] ids = [];
            string? cursor = null;
            foreach (var how in new[] { "loaded", "loaded", "failed" })
            {
                var fake = new FakeAgent();
                var resumed = new CopilotAcpAdapter(new AcpClient(fake), @"C:\work", resume: "sess_1") { Transcript = new(folder) };
                var negotiate = resumed.NegotiateAsync(default);
                fake.Reply(await fake.Next(), """{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}""");
                var id = (await fake.Next()).GetProperty("id").GetInt64();
                foreach (var (kind, text) in new[] { ("user_message_chunk", "a"), ("user_message_chunk", "b"), ("agent_message_chunk", "c"), ("user_message_chunk", "d"), ("agent_thought_chunk", "e") })
                {
                    fake.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"KIND","content":{"type":"text","text":"TEXT"}}}}""".Replace("KIND", kind).Replace("TEXT", text));
                }
                fake.Say(how == "loaded" ? $$"""{"jsonrpc":"2.0","id":{{id}},"result":null}""" : $$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32002,"message":"not found"}}""");
                await negotiate;
                var turns = await Kept(folder, 2);
                Assert.Equal<string>(["ab:c", "d:e"], turns.Select(t => t.Prompt!.Text + ":" + t.Parts[0].Text));
                Assert.Equal(ids.Length > 0, ids.SequenceEqual(turns.Select(t => t.Id))); // stable across a rebuild
                ids = [.. turns.Select(t => t.Id)];
                Assert.Equal("ab", KeeperTranscript.Read(folder, "sess_1", cursor ?? ids[1], 1).Turns![0].Prompt!.Text);
                cursor = KeeperTranscript.Read(folder, "sess_1", null, 1).Before;
                using var quiet = new CancellationTokenSource(200);
                var events = new List<string>();
                try { await foreach (var e in resumed.SubscribeAsync(0, quiet.Token)) { events.Add(e.Kind); } } catch (OperationCanceledException) { }
                Assert.Equal(how == "loaded" ? ["negotiated"] : [], events); // the replay was never turn evidence; a failed load reports no runtime
                Assert.Null(resumed.Running);
            }
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void A_transcript_keeps_the_newest_turns_and_bounds_each_turns_text()
    {
        var folder = Folder();
        try
        {
            var kept = new KeeperTranscript(folder);
            var big = new string('x', AgentBridge.Protocol.HistoryLimits.Response + 10);
            for (var i = 0; i <= AgentBridge.Protocol.HistoryLimits.Kept; i++)
            {
                kept.Begin(AgentBridge.Protocol.TurnKind.User, $"p{i}");
                kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = i == AgentBridge.Protocol.HistoryLimits.Kept ? big : "r" } }));
                kept.End("sess_1");
            }
            kept.Flush();
            var page = KeeperTranscript.Read(folder, "sess_1", null, 1);
            Assert.Equal((AgentBridge.Protocol.HistoryLimits.Response, true), (Encoding.UTF8.GetByteCount(page.Turns![0].Parts[0].Text!), page.Turns[0].Parts[0].Truncated));
            var all = new List<AgentBridge.Protocol.HistoryTurn>();
            for (string? before = null; ; )
            {
                var p = KeeperTranscript.Read(folder, "sess_1", before, 50);
                all.InsertRange(0, p.Turns!);
                if (p.Start is { } start) { Assert.True(start.Limited == true); break; }
                before = p.Before;
            }
            Assert.Equal((AgentBridge.Protocol.HistoryLimits.Kept, "p1"), (all.Count, all[0].Prompt!.Text));
            Assert.True(KeeperTranscript.Read(folder, "other", null, 1).Missing == true);
        }
        finally { Directory.Delete(folder, true); }
    }

    // A replay covering less than was kept (after compaction) keeps the older turns and matches only the overlap, as the same turns. A
    // completed turn matches only its exact answer (#8316 review), so the replay repeats it.
    [Fact]
    public void A_shorter_replay_never_shrinks_the_transcript()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder);
            foreach (var (kind, prompt) in new[] { (AgentBridge.Protocol.TurnKind.User, "p0"), (AgentBridge.Protocol.TurnKind.Scheduled, "p1"), (AgentBridge.Protocol.TurnKind.User, "p2") })
            {
                kept.Begin(kind, prompt);
                kept.Apply(Update("agent_message_chunk", "old"));
                kept.End("sess_1");
            }
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            foreach (var (kind, text) in new[] { ("user_message_chunk", "p1"), ("agent_message_chunk", "old"), ("user_message_chunk", "p2"), ("agent_message_chunk", "old") })
            {
                resumed.ApplyReplay(Update(kind, text));
            }
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var after = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal<string>(["p0:old", "p1:old", "p2:old"], after.Select(t => t.Prompt!.Text + ":" + t.Parts[0].Text));
            Assert.Equal(before.Select(t => (t.Id, t.Kind, t.At)), after.Select(t => (t.Id, t.Kind, t.At)));
        }
        finally { Directory.Delete(folder, true); }
    }

    // A replay sharing no prompt with what was kept follows it: no saved turn is replaced by one it was not shown to cover.
    [Fact]
    public void A_replay_with_no_overlap_keeps_every_saved_turn()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder);
            foreach (var prompt in new[] { "p0", "p1", "p2" })
            {
                kept.Begin(AgentBridge.Protocol.TurnKind.User, prompt);
                kept.Apply(Update("agent_message_chunk", "old"));
                kept.End("sess_1");
            }
            kept.Flush();
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", "x"));
            resumed.ApplyReplay(Update("agent_message_chunk", "new"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            Assert.Equal<string>(["p0", "p1", "p2", "x"], KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Prompt!.Text));
        }
        finally { Directory.Delete(folder, true); }
    }

    // An agent's prompt is never shown as the owner's words, and a replay of it keeps who sent it.
    [Fact]
    public void A_transcript_keeps_who_sent_each_prompt_across_a_replay()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "mine");
            kept.Apply(Update("agent_message_chunk", "ok"));
            kept.End("sess_1");
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "theirs", AgentBridge.Protocol.UserMessageFrom.Agent);
            kept.Apply(Update("agent_message_chunk", "ok"));
            kept.End("sess_1");
            kept.Flush();
            Assert.Equal<AgentBridge.Protocol.UserMessageFrom?>([null, AgentBridge.Protocol.UserMessageFrom.Agent], KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Prompt!.From));
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            foreach (var text in new[] { "mine", "theirs", "unsaved" }) { resumed.ApplyReplay(Update("user_message_chunk", text)); resumed.ApplyReplay(Update("agent_message_chunk", "ok")); }
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            // One the keeper never saved (a crash before its turn was written) has no known sender: never the person's (#8316 review).
            Assert.Equal<AgentBridge.Protocol.UserMessageFrom?>([null, AgentBridge.Protocol.UserMessageFrom.Agent, AgentBridge.Protocol.UserMessageFrom.Other],
                KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Prompt!.From));
        }
        finally { Directory.Delete(folder, true); }
    }

    // A long turn holds no more than its limits keep while it runs: a part's text stays bounded and the oldest parts past a kind's cap go.
    [Fact]
    public void A_running_turn_is_bounded_as_it_streams()
    {
        var folder = Folder();
        try
        {
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            var chunk = new string('x', 1024);
            for (var i = 0; i < 4 * AgentBridge.Protocol.HistoryLimits.Response / chunk.Length; i++)
            {
                kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = chunk } }));
            }
            for (var i = 0; i < AgentBridge.Protocol.HistoryLimits.TextsPerTurn + 5; i++)
            {
                kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "tool_call", toolCallId = $"t{i}", title = "t", status = "completed" }));
                kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_thought_chunk", content = new { type = "text", text = "r" } }));
            }
            var running = typeof(KeeperTranscript).GetField("running", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(kept)!;
            var parts = (List<AgentBridge.Protocol.HistoryPart>)running.GetType().GetField("Parts")!.GetValue(running)!;
            Assert.True(parts.Sum(p => p.Text?.Length ?? 0) <= 2 * AgentBridge.Protocol.HistoryLimits.Response + AgentBridge.Protocol.HistoryLimits.TextsPerTurn);
            Assert.All(parts.Where(p => p.Kind != AgentBridge.Protocol.HistoryPartKind.Tool).GroupBy(p => p.Kind), g => Assert.True(g.Count() <= AgentBridge.Protocol.HistoryLimits.TextsPerTurn));
            Assert.Equal(parts.Count, parts.Select(p => p.Id).Distinct().Count());
            kept.End("sess_1");
            kept.Flush();
            var turn = KeeperTranscript.Read(folder, "sess_1", null, 1).Turns![0];
            Assert.True(turn.PartsMore > 0);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // #8316 review: a known prompt and a first large chunk are bounded when taken, not only at Finish.
    [Fact]
    public void A_running_turns_prompt_and_first_chunks_are_bounded_when_taken()
    {
        var folder = Folder();
        try
        {
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, new string('p', 3 * AgentBridge.Protocol.HistoryLimits.Prompt));
            kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = new string('x', 5 * AgentBridge.Protocol.HistoryLimits.Response) } }));
            kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_thought_chunk", content = new { type = "text", text = new string('y', 5 * AgentBridge.Protocol.HistoryLimits.Reasoning) } }));
            var running = typeof(KeeperTranscript).GetField("running", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(kept)!;
            Assert.True(((string)running.GetType().GetField("Prompt")!.GetValue(running)!).Length <= AgentBridge.Protocol.HistoryLimits.Prompt);
            var parts = (List<AgentBridge.Protocol.HistoryPart>)running.GetType().GetField("Parts")!.GetValue(running)!;
            Assert.All(parts, p => Assert.True(p.Text!.Length <= 2 * AgentBridge.Protocol.HistoryLimits.Response && p.Truncated == true));
            kept.End("sess_1");
            kept.Flush();
            Assert.True(KeeperTranscript.Read(folder, "sess_1", null, 1).Turns![0].Prompt!.Truncated);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // #8316 review: a tool call whose id looks like a text part's never shares its part id, and its updates still find it.
    [Fact]
    public void A_tool_calls_part_id_never_collides_with_a_text_parts()
    {
        var folder = Folder();
        try
        {
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "a" } }));
            kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "tool_call", toolCallId = "r0", title = "t", status = "pending" }));
            kept.Apply(JsonSerializer.SerializeToElement(new { sessionUpdate = "tool_call_update", toolCallId = "r0", status = "completed" }));
            kept.End("sess_1");
            kept.Flush();
            var parts = KeeperTranscript.Read(folder, "sess_1", null, 1).Turns![0].Parts;
            Assert.Equal(2, parts.Select(p => p.Id).Distinct().Count());
            Assert.Equal(("r0", AgentBridge.Protocol.ToolStatus.Done), (parts[1].Tool!.Id, parts[1].Tool!.Status));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // #8316 review: a write whose move fails leaves no temporary file behind.
    [Fact]
    public void A_failed_transcript_write_leaves_no_temporary_file()
    {
        var folder = Folder();
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "sess_1.json")); // the move onto it fails
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.End("sess_1");
            kept.Flush();
            Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // #8316 review: a turn asking the same thing but answering differently is never merged into a saved one, and a replay matching more
    // than one place in the saved turns overwrites none of them.
    [Fact]
    public void A_replay_never_overwrites_a_saved_turn_it_is_not_shown_to_be()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.Apply(Update("agent_message_chunk", "one"));
            kept.End("sess_1");
            kept.Flush();
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", "p"));
            resumed.ApplyReplay(Update("agent_message_chunk", "two"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var turns = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal<string>(["p:one", "p:two"], turns.Select(t => t.Prompt!.Text + ":" + t.Parts[0].Text));
            Assert.Equal<AgentBridge.Protocol.UserMessageFrom?>([null, AgentBridge.Protocol.UserMessageFrom.Other], turns.Select(t => t.Prompt!.From));

            var ambiguous = new KeeperTranscript(folder);
            ambiguous.BeginReplay();
            foreach (var (kind, text) in new[] { ("user_message_chunk", "p"), ("agent_message_chunk", "two"), ("user_message_chunk", "x"), ("agent_message_chunk", "y") })
            {
                ambiguous.ApplyReplay(Update(kind, text));
            }
            ambiguous.CommitReplay("sess_1");
            ambiguous.Flush();
            var after = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal(turns.Select(t => t.Id), after.Take(2).Select(t => t.Id));
        }
        finally { Directory.Delete(folder, true); }
    }

    // #8316 review: after compaction, a replayed turn whose answer only contains the saved one ("NOT OK" holding "OK") is a different turn:
    // the saved turn stays as it was and the replayed one is never shown as the person's words.
    [Fact]
    public void A_replayed_answer_containing_a_saved_one_is_a_different_turn()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder);
            foreach (var (prompt, answer) in new[] { ("p0", "a"), ("p1", "b"), ("x", "OK") })
            {
                kept.Begin(AgentBridge.Protocol.TurnKind.User, prompt);
                kept.Apply(Update("agent_message_chunk", answer));
                kept.End("sess_1");
            }
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", "x"));
            resumed.ApplyReplay(Update("agent_message_chunk", "NOT OK"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var after = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal<string>(["p0:a", "p1:b", "x:OK", "x:NOT OK"], after.Select(t => t.Prompt!.Text + ":" + t.Parts[0].Text));
            Assert.Equal(before.Select(t => t.Id), after.Take(3).Select(t => t.Id));
            Assert.Equal(AgentBridge.Protocol.UserMessageFrom.Other, after[^1].Prompt!.From);
        }
        finally { Directory.Delete(folder, true); }
    }

    // #8316 review: a cut reasoning part leaves the response whole, so the saved answer must equal the replayed one ("NOT OK" holding "OK" is
    // still a different turn).
    [Fact]
    public void A_cut_reasoning_part_still_needs_the_same_answer()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var thought = new string('t', AgentBridge.Protocol.HistoryLimits.Reasoning + 1);
            var kept = new KeeperTranscript(folder);
            foreach (var (prompt, answer) in new[] { ("p0", "a"), ("p1", "b"), ("x", "OK") })
            {
                kept.Begin(AgentBridge.Protocol.TurnKind.User, prompt);
                if (prompt == "x") { kept.Apply(Update("agent_thought_chunk", thought)); }
                kept.Apply(Update("agent_message_chunk", answer));
                kept.End("sess_1");
            }
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.True(before[^1].Parts[0].Truncated);
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", "x"));
            resumed.ApplyReplay(Update("agent_thought_chunk", thought));
            resumed.ApplyReplay(Update("agent_message_chunk", "NOT OK"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var after = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal<string>(["p0:a", "p1:b", "x:OK", "x:NOT OK"], after.Select(t => t.Prompt!.Text + ":" + t.Parts[^1].Text));
            Assert.Equal(before.Select(t => t.Id), after.Take(3).Select(t => t.Id));
            Assert.Equal(AgentBridge.Protocol.UserMessageFrom.Other, after[^1].Prompt!.From);
        }
        finally { Directory.Delete(folder, true); }
    }

    // #8316 review: a tool-only turn says nothing, so its prompt alone never identifies it: a replayed one calling another tool is a different turn.
    [Fact]
    public void A_replayed_tool_only_turn_with_other_tools_is_a_different_turn()
    {
        var folder = Folder();
        try
        {
            JsonElement Text(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            JsonElement Tool(string id) => JsonSerializer.SerializeToElement(new { sessionUpdate = "tool_call", toolCallId = id, title = "t", status = "completed" });
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "x");
            kept.Apply(Tool("t1"));
            kept.End("sess_1");
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Text("user_message_chunk", "x"));
            resumed.ApplyReplay(Tool("t2"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            var after = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal(2, after.Count);
            Assert.Equal(before[0].Id, after[0].Id);
            Assert.Equal("t1", after[0].Parts.Single().Tool!.Id);
            Assert.Null(after[0].Prompt!.From);
            Assert.Equal("t2", after[1].Parts.Single().Tool!.Id);
            Assert.Equal(AgentBridge.Protocol.UserMessageFrom.Other, after[1].Prompt!.From);
        }
        finally { Directory.Delete(folder, true); }
    }

    // #8316 review: the running turn's snapshot keeps the newest Kept turns too, so a page never serves one outside them.
    [Fact]
    public void A_running_turn_never_serves_more_than_the_kept_turns()
    {
        var folder = Folder();
        try
        {
            var now = DateTimeOffset.UnixEpoch;
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var kept = new KeeperTranscript(folder, () => now);
            for (var i = 0; i < AgentBridge.Protocol.HistoryLimits.Kept; i++) { kept.Begin(AgentBridge.Protocol.TurnKind.User, $"p{i}"); kept.End("sess_1"); }
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "live");
            now = now.AddSeconds(5);
            kept.Apply(Update("agent_message_chunk", "r"), "sess_1");
            kept.Flush();
            var served = new List<AgentBridge.Protocol.HistoryTurn>();
            string? before = null;
            AgentBridge.Protocol.HistoryResult page;
            do { page = KeeperTranscript.Read(folder, "sess_1", before, 50); served.InsertRange(0, page.Turns!); before = page.Before; } while (before is not null);
            Assert.Equal(AgentBridge.Protocol.HistoryLimits.Kept, served.Count);
            Assert.Equal("live", served[^1].Prompt!.Text);
            Assert.True(page.Start!.Limited);
        }
        finally { Directory.Delete(folder, true); }
    }

    // #8316 review: a prompt the byte budget shortens keeps its turn id across a replay.
    [Fact]
    public void A_shortened_prompt_keeps_its_turn_id_across_a_replay()
    {
        var folder = Folder();
        try
        {
            JsonElement Update(string kind, string text) => JsonSerializer.SerializeToElement(new { sessionUpdate = kind, content = new { type = "text", text } });
            var prompt = new string('\u0001', 8192);
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, prompt);
            kept.Apply(Update("agent_message_chunk", "r"));
            kept.End("sess_1");
            kept.Flush();
            var before = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            var resumed = new KeeperTranscript(folder);
            resumed.BeginReplay();
            resumed.ApplyReplay(Update("user_message_chunk", prompt));
            resumed.ApplyReplay(Update("agent_message_chunk", "r"));
            resumed.CommitReplay("sess_1");
            resumed.Flush();
            Assert.Equal(before.Select(t => t.Id), KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Id));
        }
        finally { Directory.Delete(folder, true); }
    }

    // #8316 review: steering admitted into a running turn is kept, with its sender, right after that turn; with none running, at once.
    [Fact]
    public void Steering_is_kept_after_the_turn_it_went_into()
    {
        var folder = Folder();
        try
        {
            var kept = new KeeperTranscript(folder);
            kept.Begin(AgentBridge.Protocol.TurnKind.User, "p");
            kept.Steered("sess_1", "steer", AgentBridge.Protocol.UserMessageFrom.Agent);
            kept.End("sess_1");
            kept.Flush();
            var turns = KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!;
            Assert.Equal<string>(["p", "steer"], turns.Select(t => t.Prompt!.Text));
            Assert.Equal(AgentBridge.Protocol.TurnKind.Notification, turns[1].Kind);
            Assert.Equal(AgentBridge.Protocol.UserMessageFrom.Agent, turns[1].Prompt!.From);
            kept.Steered("sess_1", "idle", AgentBridge.Protocol.UserMessageFrom.Agent);
            kept.Flush();
            Assert.Equal<string>(["p", "steer", "idle"], KeeperTranscript.Read(folder, "sess_1", null, 50).Turns!.Select(t => t.Prompt!.Text));
        }
        finally { Directory.Delete(folder, true); }
    }
}
