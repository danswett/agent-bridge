using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Adapters.Claude;
using AgentBridge.Inbox.Contract;
using Xunit;
using static ClaudeClientTests;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// The adapter core against the in-memory peer of ClaudeClientTests, which speaks the captured lines; never a live runtime.
public sealed class ClaudeStreamJsonAdapterTests
{
    const string Other = "00000000-0000-4000-8000-000000000002", Init = """{"type":"control_request","request_id":"bridge-1","request":{"subtype":"initialize","hooks":null}}""";
    readonly FakeClaude claude = new();
    ClaudeStreamJsonAdapter adapter;
    public ClaudeStreamJsonAdapterTests() => adapter = new(new ClaudeClient(claude), Session);
    static Envelope Env(string text, Guid? op = null, int pad = 0) => Encoding.UTF8.GetBytes(text + new string('x', pad)) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append, MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;
    async Task<Negotiation> Ready()
    {
        var negotiate = adapter.NegotiateAsync(default);
        var init = await claude.Next();
        Assert.Equal(Init, init);
        claude.Answer(init);
        return await negotiate.WaitAsync(Within);
    }
    // Sends, and checks the one line written: the operation id as the uuid, our session, the text, and always priority "later".
    async Task<(Envelope Env, string Uuid, Task<AdapterResult> Admission)> Sent(string text)
    {
        var (env, admission) = Env(text) is var e ? (e, adapter.SendAsync(e, default)) : default;
        var uuid = env.Fields.OperationId.ToString("D");
        Assert.Equal($$"""{"type":"user","uuid":"{{uuid}}","session_id":"{{Session}}","parent_tool_use_id":null,"message":{"role":"user","content":[{"type":"text","text":"{{text}}"}]},"priority":"later"}""", await claude.Next());
        return (env, uuid, admission);
    }
    Task<List<string>> Events(int count) => adapter.SubscribeAsync(0, default).Take(count).Select(e => e.Kind).ToListAsync().AsTask().WaitAsync(Within);
    async Task<(Outcome, S?, string?)> Query(Envelope env) => await adapter.QueryOutcomeAsync(env.Fields.OperationId, default).WaitAsync(Within) is var q ? (q.Outcome, q.State, q.NativeId) : default;
    async Task<string?> Turn() => (await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot.TurnId;
    // A message written and named queued by the runtime; awaiting its admission also proves every line said before it was handled.
    async Task<(Envelope Env, string Uuid, Task<AdapterResult> Admission)> Admitted(string text)
    {
        var sent = await Sent(text);
        claude.Lifecycle(sent.Uuid, "queued");
        Assert.Equal((Outcome.Admitted, sent.Uuid, S.ProviderAdmitted), await sent.Admission.WaitAsync(Within) is var a ? (a.Outcome, a.NativeId, a.State) : default);
        return sent;
    }

    [Fact]
    public async Task Negotiation_declares_only_ordinary_mail_and_steer_cancel_and_answer_are_unsupported_without_a_write()
    {
        var n = await Ready();
        Assert.Equal((true, false, Session, null), (n.Capabilities.Allows(Cap.Append) && n.Capabilities.Allows(Cap.NextTurn),
            new[] { Cap.Steer, Cap.NextEligibleBoundary, Cap.CancelTurn, Cap.CancelScope, Cap.Answer, Cap.Questions, Cap.KeyedIdempotence }.Any(n.Capabilities.Allows), adapter.SessionId, n.Snapshot.TurnId));
        Assert.Equal(("deferred:claude-steer", "deferred:claude-cancel", "deferred:claude-questions"), (n.Capabilities.Declared[Cap.Steer].Reason, n.Capabilities.Declared[Cap.CancelTurn].Reason, n.Capabilities.Declared[Cap.Questions].Reason));
        foreach (var refused in new[] { await adapter.SteerAsync(Env("now"), default).WaitAsync(Within), await adapter.AnswerAsync(Guid.NewGuid(), Env("yes"), default).WaitAsync(Within),
            await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, A, 0, CancelScope.Turn, default).WaitAsync(Within), await adapter.SendAsync(Env("", pad: 256 * 1024 + 1), default).WaitAsync(Within) })
        {
            Assert.Equal((Outcome.Unsupported, true), (refused.Outcome, refused.ProvenNoEffect));
        }
        Assert.True(await claude.Silent());
    }
    [Theory]
    [InlineData("error", typeof(ClaudeException), "claude:control-error")]
    [InlineData(null, typeof(TimeoutException), "claude:negotiation-timeout")]
    public async Task Negotiation_fails_on_an_initialize_refused_or_not_answered_in_time_and_nothing_is_sent_after(string? answer, Type error, string reason)
    {
        adapter = new(new ClaudeClient(claude), Session) { NegotiateWithin = TimeSpan.FromMilliseconds(answer is null ? 100 : 30_000) };
        Assert.Equal((Outcome.Refused, true, "claude:not-negotiated"), await adapter.SendAsync(Env("early"), default).WaitAsync(Within) is var early ? (early.Outcome, early.ProvenNoEffect, early.Reason) : default);
        var negotiate = adapter.NegotiateAsync(default);
        var init = await claude.Next();
        if (answer is not null) { claude.Answer(init, subtype: answer); }
        Assert.StartsWith(reason, (await Assert.ThrowsAsync(error, () => negotiate.WaitAsync(Within))).Message);
        Assert.Equal((Outcome.Refused, true, "claude:not-negotiated"), await adapter.SendAsync(Env("late"), default).WaitAsync(Within) is var late ? (late.Outcome, late.ProvenNoEffect, late.Reason) : default);
        Assert.True(await claude.Silent());
    }
    [Fact]
    public async Task A_message_moves_only_on_evidence_naming_its_own_uuid_in_this_session_and_a_success_result_is_processed()
    {
        await Ready();
        var (a, b) = (await Sent("first"), await Sent("second"));
        // Queued: another session's line names nothing of ours, and the line for the second message admits only the second.
        claude.Lifecycle(a.Uuid, "queued", session: Other);
        claude.Lifecycle(b.Uuid, "queued");
        Assert.Equal((Outcome.Admitted, b.Uuid, S.ProviderAdmitted), await b.Admission.WaitAsync(Within) is var admitted ? (admitted.Outcome, admitted.NativeId, admitted.State) : default);
        Assert.Equal((false, (Outcome.Evidence, S.Queued, a.Uuid)), (a.Admission.IsCompleted, await Query(a.Env)));
        claude.Lifecycle(a.Uuid, "queued");
        Assert.Equal(Outcome.Admitted, (await a.Admission.WaitAsync(Within)).Outcome);
        // The same identity shares the attempt; the same id with another payload is refused; neither writes.
        Assert.Equal(await a.Admission, await adapter.SendAsync(a.Env, default).WaitAsync(Within));
        Assert.Equal((Outcome.Refused, true, S.IdentityConflict, "identity-conflict"), await adapter.SendAsync(Env("other", a.Env.Fields.OperationId), default).WaitAsync(Within) is var c ? (c.Outcome, c.ProvenNoEffect, c.State, c.Reason) : default);
        // Started: only the message named is ingested, and it opens the turn that carries its uuid.
        claude.Lifecycle(a.Uuid, "started", session: Other);
        claude.Lifecycle(b.Uuid, "started");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested"], await Events(3));
        Assert.Equal(((Outcome.Evidence, S.ProviderAdmitted, a.Uuid), (Outcome.Evidence, S.RuntimeIngested, b.Uuid), b.Uuid), (await Query(a.Env), await Query(b.Env), await Turn()));
        // Result: one for another session, one naming no message of ours and "completed" for the other message settle nothing.
        claude.Result("success", [b.Uuid], session: Other);
        claude.Result("success", [A, "not-a-uuid"]);
        claude.Lifecycle(a.Uuid, "completed");
        claude.Result("success", [b.Uuid]);
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:success"], await Events(4));
        Assert.Equal(((Outcome.Evidence, S.ProviderAdmitted, a.Uuid), (Outcome.Evidence, S.Processed, b.Uuid), null), (await Query(a.Env), await Query(b.Env), await Turn()));
        Assert.True(await claude.Silent());
    }
    // The capture's interrupted turn: a message written during a turn is written at once, waits for the turn's end and has its own turn.
    [Fact]
    public async Task A_message_sent_during_a_turn_is_written_at_once_and_a_turn_that_did_not_succeed_is_ingested_never_processed()
    {
        await Ready();
        var a = await Admitted("long");
        claude.Lifecycle(a.Uuid, "started");
        var b = await Admitted("later");
        Assert.Equal(a.Uuid, await Turn());
        claude.Result("error_during_execution", [a.Uuid], isError: true, reason: "aborted_tools");
        claude.Lifecycle(a.Uuid, "cancelled");
        claude.Result("success", [a.Uuid]); // settled already: a later line never rewrites it
        claude.Lifecycle(b.Uuid, "started");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:error_during_execution", "turn-start", "ingested"], await Events(6));
        Assert.Equal(((Outcome.Evidence, S.RuntimeIngested, a.Uuid), b.Uuid), (await Query(a.Env), await Turn()));
        claude.Result("success", [b.Uuid]);
        Assert.Equal("turn-end:success", (await Events(7))[6]);
        Assert.Equal((Outcome.Evidence, S.Processed, b.Uuid), await Query(b.Env));
    }
    // This slice writes only "later", but the runtime decides what a turn reads: the capture's one result named two messages.
    [Fact]
    public async Task A_message_the_runtime_starts_inside_an_open_turn_shares_that_turn_and_its_one_result()
    {
        await Ready();
        var (a, b) = (await Admitted("first"), await Admitted("second"));
        claude.Lifecycle(a.Uuid, "started");
        claude.Lifecycle(b.Uuid, "started");
        claude.Result("success", [a.Uuid, b.Uuid]);
        Assert.Equal([("negotiated", null), ("turn-start", a.Uuid), ("ingested", a.Uuid), ("ingested", a.Uuid), ("turn-end:success", a.Uuid), ("turn-end:success", a.Uuid)],
            await adapter.SubscribeAsync(0, default).Take(6).Select(e => (e.Kind, e.TurnId)).ToListAsync().AsTask().WaitAsync(Within));
        Assert.Equal(((Outcome.Evidence, S.Processed, a.Uuid), (Outcome.Evidence, S.Processed, b.Uuid), null), (await Query(a.Env), await Query(b.Env), await Turn()));
    }
    // Any line naming the message proves the runtime had it, so it admits even when the "queued" line was never read; it proves no more.
    [Theory]
    [InlineData("started", S.RuntimeIngested)]
    [InlineData("cancelled", S.ProviderAdmitted)]
    [InlineData("result", S.ProviderAdmitted)]
    public async Task Evidence_past_queued_admits_a_message_whose_queued_line_was_never_seen_and_claims_no_more_than_it_shows(string evidence, S state)
    {
        await Ready();
        var a = await Sent("unannounced");
        if (evidence == "result") { claude.Result("error_during_execution", [a.Uuid], isError: true, reason: "aborted_tools"); } else { claude.Lifecycle(a.Uuid, evidence); }
        Assert.Equal((Outcome.Admitted, a.Uuid, S.ProviderAdmitted), await a.Admission.WaitAsync(Within) is var r ? (r.Outcome, r.NativeId, r.State) : default);
        Assert.Equal((Outcome.Evidence, (S?)state, a.Uuid), await Query(a.Env));
    }
    [Theory]
    [InlineData(true, false, S.RuntimeIngested)] // cancelled after it started: the turn ends without processed
    [InlineData(true, true, S.RuntimeIngested)] // a result that says success but is an error proves no more than a turn
    [InlineData(false, false, S.ProviderAdmitted)] // cancelled while still queued: it never started
    public async Task A_cancelled_message_or_an_error_result_is_never_processed_even_if_a_success_names_it_later(bool started, bool errorResult, S state)
    {
        await Ready();
        var a = await Admitted("doomed");
        if (started) { claude.Lifecycle(a.Uuid, "started"); }
        if (errorResult) { claude.Result("success", [a.Uuid], isError: true); } else { claude.Lifecycle(a.Uuid, "cancelled"); }
        claude.Result("success", [a.Uuid]);
        await Admitted("next");
        Assert.Equal(((Outcome.Evidence, (S?)state, a.Uuid), null), (await Query(a.Env), await Turn()));
        Assert.Equal(errorResult ? "turn-end:success" : "turn-end:cancelled", (await Events(started ? 4 : 2))[^1]);
    }
    // Without msg_lifecycle_v1 the runtime never names a message, so nothing could be admitted or settled: down, as for a closed stream.
    [Fact]
    public async Task A_turn_start_of_our_session_that_does_not_declare_msg_lifecycle_v1_takes_the_adapter_down_once_without_rewriting()
    {
        await Ready();
        var done = await Admitted("done");
        claude.Lifecycle(done.Uuid, "started");
        claude.Result("success", [done.Uuid]);
        var written = await Sent("written");
        await adapter.QuiesceAsync(default);
        var unwritten = adapter.SendAsync(Env("unwritten"), default);
        claude.TurnInit(capabilities: """["interrupt_receipt_v1","msg_lifecycle_v2","lifecycle_idle_v1"]""");
        Assert.Equal((Outcome.Unknown, false, "outcome-unknown:no-msg-lifecycle"), await written.Admission.WaitAsync(Within) is var u ? (u.Outcome, u.ProvenNoEffect, u.Reason) : default);
        Assert.Equal((Outcome.Refused, true, "claude:no-msg-lifecycle"), await unwritten.WaitAsync(Within) is var w ? (w.Outcome, w.ProvenNoEffect, w.Reason) : default);
        Assert.Equal((Outcome.Refused, true, "claude:no-msg-lifecycle"), await adapter.SendAsync(Env("late"), default).WaitAsync(Within) is var l ? (l.Outcome, l.ProvenNoEffect, l.Reason) : default);
        Assert.Equal(((Outcome.Unknown, S.Queued, written.Uuid), (Outcome.Evidence, S.Processed, done.Uuid)), (await Query(written.Env), await Query(done.Env)));
        Assert.Equal(await written.Admission, await adapter.SendAsync(written.Env, default).WaitAsync(Within));
        claude.TurnInit(capabilities: "[]"); // the next turn's line says it again: still one unknown
        await claude.Handled();
        await adapter.ResumeAsync(adapter.RuntimeEpoch, default).WaitAsync(Within);
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:success", "unknown"], await Events(5));
        Assert.True(await claude.Silent() && !adapter.SubscribeAsync(5, default).FirstAsync().AsTask().IsCompleted);
    }
    [Theory]
    [InlineData("""["msg_lifecycle_v1"]""", Session)] // the capture's turn start, which declares it
    [InlineData("[]", Other)] // another session's line says nothing about ours
    public async Task A_turn_start_that_declares_msg_lifecycle_v1_or_is_for_another_session_changes_nothing(string capabilities, string session)
    {
        await Ready();
        var a = await Admitted("first");
        claude.Lifecycle(a.Uuid, "started");
        claude.TurnInit(capabilities, session);
        claude.Result("success", [a.Uuid]);
        await Admitted("second");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:success"], await Events(4));
        Assert.Equal(((Outcome.Evidence, S.Processed, a.Uuid), false), (await Query(a.Env), adapter.SubscribeAsync(4, default).FirstAsync().AsTask().IsCompleted));
    }
    [Fact]
    public async Task A_failed_write_is_unknown_and_never_written_again_and_later_sends_are_refused_without_effect()
    {
        await Ready();
        claude.FailWrites = true;
        var env = Env("lost");
        var unknown = await adapter.SendAsync(env, default).WaitAsync(Within);
        Assert.Equal((Outcome.Unknown, false, "outcome-unknown:IOException"), (unknown.Outcome, unknown.ProvenNoEffect, unknown.Reason));
        claude.FailWrites = false;
        Assert.Equal(unknown, await adapter.SendAsync(env, default).WaitAsync(Within));
        Assert.Equal((Outcome.Unknown, "reconciling", S.Queued), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.Reason, q.State) : default);
        Assert.Equal((Outcome.Refused, true, "claude:write-failed"), await adapter.SendAsync(Env("after"), default).WaitAsync(Within) is var l ? (l.Outcome, l.ProvenNoEffect, l.Reason) : default);
        Assert.Equal<string>(["negotiated", "unknown"], await Events(2));
        Assert.True(await claude.Silent());
    }
    [Fact]
    public async Task A_caller_cancel_before_the_write_withdraws_without_effect_and_a_line_naming_an_unwritten_message_moves_nothing()
    {
        await Ready();
        await adapter.QuiesceAsync(default);
        using var cancel = new CancellationTokenSource();
        var (withdrawn, kept) = (Env("withdrawn"), Env("kept"));
        var (first, second) = (adapter.SendAsync(withdrawn, cancel.Token), adapter.SendAsync(kept, default));
        cancel.Cancel();
        Assert.Equal((Outcome.Refused, true, "withdrawn-before-write"), await first.WaitAsync(Within) is var w ? (w.Outcome, w.ProvenNoEffect, w.Reason) : default);
        Assert.Equal(Outcome.Unknown, (await adapter.QueryOutcomeAsync(withdrawn.Fields.OperationId, default)).Outcome);
        claude.Lifecycle(kept.Fields.OperationId.ToString("D"), "queued"); // nothing of ours was written under it yet
        await claude.Handled();
        await adapter.ResumeAsync(adapter.RuntimeEpoch, default).WaitAsync(Within);
        Assert.Contains("\"text\":\"kept\"", await claude.Next());
        Assert.True(await claude.Silent() && !second.IsCompleted);
    }
    [Fact]
    public async Task A_closed_stream_leaves_written_work_unknown_and_reconciling_and_only_exit_is_ended()
    {
        await Ready();
        var (a, b) = (await Admitted("working"), await Sent("unseen"));
        claude.Lifecycle(a.Uuid, "started");
        claude.Close();
        Assert.Equal((Outcome.Unknown, false, "outcome-unknown:transport-closed"), await b.Admission.WaitAsync(Within) is var u ? (u.Outcome, u.ProvenNoEffect, u.Reason) : default);
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "unknown"], await Events(4));
        Assert.Equal(((Outcome.Unknown, S.RuntimeIngested, a.Uuid), (Outcome.Unknown, S.Queued, b.Uuid), a.Uuid), (await Query(a.Env), await Query(b.Env), await Turn()));
        Assert.Equal((Outcome.Refused, true, "claude:transport-closed"), await adapter.SendAsync(Env("late"), default).WaitAsync(Within) is var l ? (l.Outcome, l.ProvenNoEffect, l.Reason) : default);
        var next = adapter.SubscribeAsync(4, default).FirstAsync().AsTask(); // nothing follows "unknown" until the keeper sees the exit
        Assert.False(next.IsCompleted);
        adapter.ProcessExited();
        Assert.Equal("ended", (await next.WaitAsync(Within)).Kind);
    }
    // The known gap: nothing answers the request, so a real turn would wait on it. Here the peer ends the turn anyway to show nothing broke.
    [Fact]
    public async Task A_permission_request_and_lines_of_no_known_shape_are_left_unanswered_and_change_nothing()
    {
        await Ready();
        var a = await Admitted("ask");
        claude.Lifecycle(a.Uuid, "started");
        claude.Say(CanUseTool);
        foreach (var line in PassedOver) { claude.Say(line); }
        claude.TurnInit();
        await claude.Handled();
        Assert.True(await claude.Silent());
        claude.Result("success", [a.Uuid]);
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:success"], await Events(4));
        Assert.Equal((Outcome.Evidence, S.Processed, a.Uuid), await Query(a.Env));
    }
}
