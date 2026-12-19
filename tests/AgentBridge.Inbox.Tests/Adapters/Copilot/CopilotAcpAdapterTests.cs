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
    async Task<Negotiation> Ready(string capabilities = """{"loadSession":true}""")
    {
        var negotiate = adapter.NegotiateAsync(default);
        var init = await agent.Next();
        Assert.Equal(("initialize", 1), (init.GetProperty("method").GetString(), init.GetProperty("params").GetProperty("protocolVersion").GetInt32()));
        agent.Reply(init, """{"protocolVersion":1,"agentCapabilities":""" + capabilities + ""","authMethods":[]}""");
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
            var id = load.GetProperty("id").GetInt64();
            agent.Say(how == "loaded" ? $$"""{"jsonrpc":"2.0","id":{{id}},"result":null}""" : $$"""{"jsonrpc":"2.0","id":{{id}},"error":{"code":-32002,"message":"not found"}""" + "}");
        }
        await negotiate;
        Assert.Equal(how == "loaded" ? "sess_1" : null, adapter.SessionId);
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
    Task<List<string>> Events(int count) => adapter.SubscribeAsync(0, default).Take(count).Select(e => e.Kind).ToListAsync().AsTask().WaitAsync(HangGuard);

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
    public async Task Sends_while_a_turn_runs_are_held_never_refused_or_typed_then_submitted_in_fifo_order()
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
        var next = await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await second.WaitAsync(HangGuard)).Outcome);
        Assert.Equal(("acp-turn-2", 1), adapter.Running is { } r2 ? (r2.Turn, r2.Held) : default);
        Assert.Equal(1, adapter.TurnReport?.Urgent);
        Assert.True(await agent.Silent() && !third.IsCompleted);
        agent.Reply(next, """{"stopReason":"max_tokens"}""");
        await Prompted("third");
        Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), await third.WaitAsync(HangGuard) is var r ? (r.Outcome, r.State) : default);
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:end_turn", "turn-start", "turn-end:max_tokens", "turn-start"], await Events(6));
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
    // outlived is cancelled when the turn ends. Each one never asked is reported refused with why (L2), so a person can see a form went.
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
        if (how == "turn-end") { return; } // an asked form its turn outlived is closed (question-closed), not refused
        var refused = await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind.StartsWith("question-refused:", StringComparison.Ordinal))
            .AsTask().WaitAsync(HangGuard);
        var reason = how switch { "no-fields" or "no-message" => "unreadable", "url" => "mode", "request-scoped" => "no-session", _ => how };
        Assert.Equal("question-refused:" + reason, refused.Kind);
        Assert.Equal(how is "no-fields" or "no-message" ? CopilotAcpAdapter.FormQuestionId("sess_1", "toolu_9") : null, refused.QuestionId);
        Assert.Equal("acp-turn-1", refused.TurnId);
    }

    // A form refused (never opened) holds no pause on the silent bound: the turn's silence still counts (MESSAGING on #8461).
    [Fact]
    public async Task A_refused_form_leaves_the_silent_bound_counting()
    {
        await Silenced(forms: true);
        AskForm("9", ""","mode":"form","toolCallId":"toolu_9","message":"Tea?","requestedSchema":{"type":"object","properties":{}}""");
        Assert.Equal("cancel", (await agent.Next()).GetProperty("result").GetProperty("action").GetString());
        await Quiet(CopilotAcpAdapter.SilentAfter - TimeSpan.FromSeconds(1));
        Assert.Null(Silent());
        await Check(TimeSpan.FromSeconds(1));
        Assert.Equal("turn-silent", Silent());
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "question-refused:unreadable", "fault:turn-silent"], await Events(5));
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
        Assert.Equal<string>(["assistant.turn_start", "assistant.idle"], meta.GetProperty("events").EnumerateArray().Select(e => e.GetString()!));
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
        var events = await adapter.SubscribeAsync(0, default).Take(5).ToListAsync().AsTask().WaitAsync(HangGuard);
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

    // #8353 keeper-turn-never-ends (CLI 1.0.129 probe): with background work left running, the CLI holds the prompt's response until session.idle,
    // which may never come; the prompt's own top-level assistant.idle ends its turn after IdleSettleAfter, and the late response is ignored.
    async Task<(JsonElement Prompt, Guid Op)> Idled(string text, Action<Func<Task>>? settleRuns = null)
    {
        Clocked();
        if (settleRuns is not null) { adapter.SettleRuns = settleRuns; }
        await Ready();
        var env = Env(text);
        await adapter.SendAsync(env, default);
        var prompt = await Prompted(text);
        agent.Update("agent_message_chunk");
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "ingested").AsTask().WaitAsync(HangGuard);
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        Runtime("assistant.idle");
        return (prompt, env.Fields.OperationId);
    }

    [Fact]
    public async Task Our_prompts_idle_ends_its_turn_when_its_response_is_held_for_background_work()
    {
        var (first, op) = await Idled("first");
        var held = adapter.SendAsync(Env("second"), default);
        var settle = await clock.Pending(CopilotAcpAdapter.IdleSettleAfter);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        settle.SetResult();
        var second = await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        agent.Reply(first, """{"stopReason":"cancelled"}"""); // what the CLI answers the held prompt when the next one goes
        agent.Reply(second, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:idle-unanswered", "turn-start", "turn-end:end_turn"], await Events(6));
        Assert.Null(adapter.Running);
        // Settled without its response: nothing proves the input was processed.
        Assert.Equal((Outcome.Evidence, S.RuntimeIngested), await adapter.QueryOutcomeAsync(op, default) is var q ? (q.Outcome, q.State) : default);
    }

    [Fact]
    public async Task Another_model_turn_after_our_prompts_idle_keeps_its_turn_open()
    {
        var (first, op) = await Idled("first");
        var held = adapter.SendAsync(Env("second"), default);
        var settle = await clock.Pending(CopilotAcpAdapter.IdleSettleAfter);
        Assert.True(adapter.Ending); // what a steer reads (#8143): this turn may end at any moment
        Runtime("assistant.turn_start", """{"turnId":"1"}""");
        await Task.Run(async () => { while (adapter.Ending) { await Task.Delay(5); } }).WaitAsync(HangGuard); // the new model turn clears it
        Runtime("assistant.idle");
        var later = await clock.Pending(CopilotAcpAdapter.IdleSettleAfter, nth: 1); // both seen, in order
        Assert.True(adapter.Ending);
        settle.SetResult();
        Assert.True(await agent.Silent() && !held.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("second");
        Assert.True(later.Task.IsCanceled);
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:end_turn", "turn-start"], await Events(5));
    }

    // Q17 #8442: an idle's generation is taken when the idle is read, under the gate, so a settle that starts only after a later model
    // turn's start is not that turn's idle and does not end it.
    [Fact]
    public async Task A_settle_that_starts_after_a_later_model_turn_does_not_end_it()
    {
        var runs = new List<Func<Task>>();
        var (first, _) = await Idled("first", run => { lock (runs) { runs.Add(run); } });
        var held = adapter.SendAsync(Env("second"), default);
        await Task.Run(async () => { while (!adapter.Ending) { await Task.Delay(5); } }).WaitAsync(HangGuard); // the idle is read
        Runtime("assistant.turn_start", """{"turnId":"1"}""");
        await Task.Run(async () => { while (adapter.Ending) { await Task.Delay(5); } }).WaitAsync(HangGuard); // then the new model turn
        Func<Task> settle;
        lock (runs) { settle = Assert.Single(runs); }
        _ = Task.Run(settle);
        (await clock.Pending(CopilotAcpAdapter.IdleSettleAfter)).SetResult();
        Assert.True(await agent.Silent() && !held.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("second");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:end_turn", "turn-start"], await Events(5));
    }

    [Fact]
    public async Task Our_prompts_response_within_the_grace_ends_its_turn_once()
    {
        var (first, op) = await Idled("first");
        var settle = await clock.Pending(CopilotAcpAdapter.IdleSettleAfter);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await settle.Task.ContinueWith(_ => { }).WaitAsync(HangGuard); // cancelled by the turn's end
        Assert.True(settle.Task.IsCanceled);
        await adapter.SendAsync(Env("second"), default);
        await Prompted("second");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:end_turn", "turn-start"], await Events(5));
    }

    // A malformed answer to our prompt proves nothing (the op reconciles) but leaves the turn to its idle, which still settles it (#8353).
    [Fact]
    public async Task A_malformed_answer_leaves_the_turn_to_its_idle_which_settles_it()
    {
        var (first, op) = await Idled("first");
        var held = adapter.SendAsync(Env("second"), default);
        var settle = await clock.Pending(CopilotAcpAdapter.IdleSettleAfter);
        agent.Say($$$"""{"jsonrpc":"2.0","id":{{{first.GetProperty("id").GetInt64()}}}}""");
        Assert.Equal("unknown", (await Events(4))[^1]);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        settle.SetResult();
        await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "unknown", "turn-end:idle-unanswered", "turn-start"], await Events(6));
    }

    // #8353 part 2, the silent bound: a turn with no runtime activity for SilentAfter, or SilentHeld with prompts held behind it, faults
    // turn-silent, logged and carried in the keeper's turn report; nothing is ended or sent. Its next activity clears it (turn-heard).
    async Task<JsonElement> Silenced(bool forms = false)
    {
        Clocked(forms);
        await Ready();
        await adapter.SendAsync(Env("first"), default);
        var prompt = await Prompted("first");
        agent.Update("agent_message_chunk");
        Assert.Equal("ingested", (await Events(3))[^1]);
        return prompt;
    }
    // One silent check, `by` after the last; then waits for the next to be armed.
    async Task Check(TimeSpan by) { now += by; (await clock.Pending(CopilotAcpAdapter.SilentCheck)).SetResult(); await clock.Pending(CopilotAcpAdapter.SilentCheck); }
    // Checks SilentCheck apart until `span` has passed.
    async Task Quiet(TimeSpan span) { for (var left = span; left > TimeSpan.Zero; left -= CopilotAcpAdapter.SilentCheck) { await Check(left < CopilotAcpAdapter.SilentCheck ? left : CopilotAcpAdapter.SilentCheck); } }
    string? Silent() => adapter.TurnReport?.Fault;

    [Fact]
    public async Task A_silent_turn_faults_turn_silent_in_its_report_and_its_next_activity_clears_it()
    {
        var prompt = await Silenced();
        var log = Channel.CreateUnbounded<string>();
        using var stop = new CancellationTokenSource();
        var logging = AgentBridge.Inbox.Keeper.KeeperServe.LogFaultsAsync(adapter.SubscribeAsync(0, stop.Token), line => log.Writer.TryWrite(line), stop.Token);
        await Quiet(CopilotAcpAdapter.SilentAfter - TimeSpan.FromSeconds(1));
        Assert.Null(Silent()); // nothing held: SilentAfter applies
        await Check(TimeSpan.FromSeconds(1));
        Assert.Equal("turn-silent", Silent());
        Assert.Null(adapter.Fault); // the session's prompt faults are another thing
        var held = adapter.SendAsync(Env("second"), default);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        agent.Update("agent_message_chunk");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "fault:turn-silent", "turn-heard"], await Events(5));
        Assert.Null(Silent());
        await Quiet(CopilotAcpAdapter.SilentHeld - TimeSpan.FromSeconds(1));
        Assert.Null(Silent());
        await Check(TimeSpan.FromSeconds(1)); // a prompt held: SilentHeld applies
        Assert.Equal("turn-silent", Silent());
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        await Prompted("second");
        Assert.Equal<string>(["fault:turn-silent", "turn-heard", "fault:turn-silent", "turn-end:end_turn", "turn-start"], (await Events(8))[^5..]);
        Assert.Null(Silent());
        var lines = await log.Reader.ReadAllAsync().Take(3).ToListAsync().AsTask().WaitAsync(HangGuard);
        Assert.Equal<string>(["keeper: acp-turn-silent: the turn has shown no runtime activity (acp-turn-1)",
            "keeper: acp-turn-heard: the turn shows runtime activity again (acp-turn-1)",
            "keeper: acp-turn-silent: the turn has shown no runtime activity (acp-turn-1)"], lines);
        stop.Cancel();
        await logging.WaitAsync(HangGuard);
    }

    // Silence is summed over the checks, never read off the wall clock: a machine that slept 8 hours, or a clock stepped back, adds at most SilentGap.
    [Fact]
    public async Task A_clock_jump_counts_at_most_one_gap_of_silence()
    {
        await Silenced();
        await Check(TimeSpan.FromHours(8));
        await Check(-TimeSpan.FromHours(1));
        await Check(TimeSpan.FromHours(8));
        Assert.Null(Silent());
        await Quiet(CopilotAcpAdapter.SilentAfter - 2 * CopilotAcpAdapter.SilentGap - TimeSpan.FromSeconds(1));
        Assert.Null(Silent());
        await Check(TimeSpan.FromSeconds(1));
        Assert.Equal("turn-silent", Silent());
    }

    // A turn waiting on a person is not silent: no silence accrues while a question bound to it is open (Fable P1 on #8461).
    [Fact]
    public async Task An_open_question_pauses_the_silent_bound()
    {
        await Silenced();
        var held = adapter.SendAsync(Env("second"), default);
        AskPermission("7");
        var q = await Asked();
        await Quiet(CopilotAcpAdapter.SilentAfter + TimeSpan.FromMinutes(1));
        Assert.Null(Silent());
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(q, Answer(q, "allow_once"), default)).Outcome);
        await Quiet(CopilotAcpAdapter.SilentHeld - TimeSpan.FromSeconds(1));
        Assert.Null(Silent());
        await Check(TimeSpan.FromSeconds(1));
        Assert.Equal("turn-silent", Silent());
        Assert.False(held.IsCompleted);
    }

    // A long synchronous tool streams nothing while it runs: the turn is not silent until the tool call says completed or failed.
    [Fact]
    public async Task A_running_tool_call_pauses_the_silent_bound()
    {
        await Silenced();
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Build","kind":"execute","status":"in_progress"}}}""");
        Assert.True(await agent.Silent());
        await Quiet(CopilotAcpAdapter.SilentAfter + TimeSpan.FromMinutes(1));
        Assert.Null(Silent());
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"completed"}}}""");
        Assert.True(await agent.Silent());
        await Quiet(CopilotAcpAdapter.SilentAfter - TimeSpan.FromSeconds(1));
        Assert.Null(Silent());
        await Check(TimeSpan.FromSeconds(1));
        Assert.Equal("turn-silent", Silent());
    }

    // A sub-agent's events are our session's activity, though its idle never settles our turn; another session's are not.
    [Fact]
    public async Task A_sub_agents_events_count_as_activity_and_another_sessions_do_not()
    {
        await Silenced();
        await Quiet(CopilotAcpAdapter.SilentAfter - TimeSpan.FromMinutes(1));
        Runtime("assistant.turn_start", """{"turnId":"0"}""", agentId: "sub-1");
        Runtime("assistant.idle", "{}", agentId: "sub-1");
        Assert.True(await agent.Silent());
        await Quiet(CopilotAcpAdapter.SilentAfter - TimeSpan.FromMinutes(1));
        Assert.Null(Silent());
        Assert.Equal("acp-turn-1", adapter.Running?.Turn); // the sub-agent's idle did not end it
        Runtime("assistant.turn_start", """{"turnId":"0"}""", session: "sess_2");
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_2","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"ok"}}}}""");
        Assert.True(await agent.Silent());
        await Quiet(TimeSpan.FromMinutes(1));
        Assert.Equal("turn-silent", Silent());
    }

    // A prompt fault and the turn's silence are kept apart: neither hides, replaces nor clears the other (Fable P2 on #8461).
    [Fact]
    public async Task A_stalled_prompt_and_a_silent_turn_are_both_reported()
    {
        Clocked();
        await Ready();
        await adapter.SendAsync(Env("slow"), default);
        await Prompted("slow");
        (await clock.Pending(CopilotAcpAdapter.StallAfter)).SetResult();
        Assert.Equal<string>(["negotiated", "turn-start", "fault:prompt-stalled"], await Events(3));
        await Quiet(CopilotAcpAdapter.SilentAfter);
        Assert.Equal(("prompt-stalled", "turn-silent"), (adapter.Fault, Silent()));
        agent.Update("agent_message_chunk");
        var seen = await Events(7);
        Assert.Equal(["ingested", "recovered", "turn-heard"], seen[^4..].Order().Where(k => k != "fault:turn-silent"));
        Assert.Equal((null, null), (adapter.Fault, Silent()));
    }

    // A malformed answer with no idle after it is taken as the turn's idle: the same grace, then the turn settles (Fable P2 on #8461).
    [Fact]
    public async Task A_malformed_answer_with_no_idle_after_it_settles_the_turn_after_the_grace()
    {
        var prompt = await Silenced();
        var held = adapter.SendAsync(Env("second"), default);
        agent.Say($$$"""{"jsonrpc":"2.0","id":{{{prompt.GetProperty("id").GetInt64()}}}}""");
        Assert.Equal("unknown", (await Events(4))[^1]);
        var settle = await clock.Pending(CopilotAcpAdapter.IdleSettleAfter);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        settle.SetResult();
        await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "unknown", "turn-end:idle-unanswered", "turn-start"], await Events(6));
    }    [Fact]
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
        public async Task<TaskCompletionSource> Pending(TimeSpan delay, int nth = 0)
        {
            for (var until = DateTime.UtcNow + HangGuard; DateTime.UtcNow < until; await Task.Delay(5))
            {
                lock (waits) { if (waits.Where(w => w.Delay == delay && !w.Done.Task.IsCompleted).Skip(nth).FirstOrDefault() is { Done: { } done }) { return done; } }
            }
            throw new TimeoutException($"no {delay} wait");
        }
    }
    readonly Clock clock = new();
    DateTimeOffset now = DateTimeOffset.UnixEpoch;
    void Clocked(bool forms = false) => adapter = new(new AcpClient(agent), @"C:\work", forms: forms, wait: clock.Wait) { Clock = () => now };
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
}
