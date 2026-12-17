using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Adapters.Claude;
using AgentBridge.Inbox.Contract;
using Xunit;
using static ClaudeClientTests;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// Steering (§5a, C2) against the in-memory peer, which plays what the capture showed: a "next" message written during a turn is named
// started inside that turn and the turn's one result names both. The keeper steers, through SteerAsync; a send never does. Never a live runtime.
public sealed class ClaudeSteerTests
{
    readonly FakeClaude claude = new();
    readonly ClaudeStreamJsonAdapter adapter;
    public ClaudeSteerTests() => adapter = new(new ClaudeClient(claude), Session);
    // turn: a steer envelope naming that turn; null: an append.
    static Envelope Env(string text, string? turn = null, Guid? op = null, MessageClass cls = MessageClass.Urgent, Schedule schedule = Schedule.NextTurn) =>
        Encoding.UTF8.GetBytes(text) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct", new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1,
            turn is null ? Verb.Append : Verb.Steer, cls, schedule, turn, turn is null ? null : 0, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes,
            DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;
    static string Uuid(Envelope env) => env.Fields.OperationId.ToString("D");
    static string Line(Envelope env, string text, string priority) =>
        $$"""{"type":"user","uuid":"{{Uuid(env)}}","session_id":"{{Session}}","parent_tool_use_id":null,"message":{"role":"user","content":[{"type":"text","text":"{{text}}"}]},"priority":"{{priority}}"}""";
    async Task Ready()
    {
        var negotiate = adapter.NegotiateAsync(default);
        claude.Answer(await claude.Next());
        await negotiate.WaitAsync(Within);
    }
    // Sends or (naming a turn) steers; checks the one line written and its priority; the peer names it queued and the admission is awaited.
    async Task<Envelope> Admitted(Envelope env, string text, string priority)
    {
        var admission = env.Fields.Verb == Verb.Steer ? adapter.SteerAsync(env, default) : adapter.SendAsync(env, default);
        Assert.Equal(Line(env, text, priority), await claude.Next());
        claude.Lifecycle(Uuid(env), "queued");
        Assert.Equal((Outcome.Admitted, Uuid(env), S.ProviderAdmitted), await admission.WaitAsync(Within) is var a ? (a.Outcome, a.NativeId, a.State) : default);
        return env;
    }
    // An ordinary message sent, named queued and started: it opens the turn, whose id is its uuid.
    async Task<Envelope> Opened(string text)
    {
        var env = await Admitted(Env(text, cls: MessageClass.Normal), text, "later");
        claude.Lifecycle(Uuid(env), "started");
        await claude.Handled();
        return env;
    }
    Task<List<(string Kind, string? Turn)>> Events(int count) => adapter.SubscribeAsync(0, default).Take(count).Select(e => (e.Kind, e.TurnId)).ToListAsync().AsTask().WaitAsync(Within);
    bool NothingAfter(int cursor) => !adapter.SubscribeAsync(cursor, default).FirstAsync().AsTask().IsCompleted;
    async Task<S?> State(Envelope env) => await adapter.QueryOutcomeAsync(env.Fields.OperationId, default).WaitAsync(Within) is { Outcome: Outcome.Evidence } q ? q.State : null;
    async Task<(TurnPhase Phase, string? Turn, TurnPhase? Stated)> Snapshot() => (await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot is var s ? (s.Phase, s.TurnId, s.Stated) : default;
    static (Outcome, bool, string?, S?) Brief(AdapterResult r) => (r.Outcome, r.ProvenNoEffect, r.Reason, r.State);
    static readonly (Outcome, bool, string?, S?) Stale = (Outcome.Stale, true, "stale:turn", S.RejectedStale), Conflict = (Outcome.Refused, true, "identity-conflict", S.IdentityConflict);

    [Theory]
    [InlineData(MessageClass.Urgent, Schedule.NextTurn)]
    [InlineData(MessageClass.Normal, Schedule.NextEligibleBoundary)]
    [InlineData(MessageClass.Urgent, Schedule.NextEligibleBoundary)]
    [InlineData(MessageClass.Normal, Schedule.NextTurn)]
    public async Task A_send_never_steers_on_its_own_whatever_its_class_or_schedule_it_is_written_later_even_during_a_turn(MessageClass cls, Schedule schedule)
    {
        await Ready();
        await Admitted(Env("idle", cls: cls, schedule: schedule), "idle", "later");
        await Opened("first");
        await Admitted(Env("during", cls: cls, schedule: schedule), "during", "later");
    }
    [Fact]
    public async Task A_steer_naming_the_open_turn_is_written_once_with_priority_next_is_ingested_into_that_turn_and_shares_its_one_result()
    {
        await Ready();
        Assert.Equal((TurnPhase.Idle, null, null), await Snapshot());
        var first = await Opened("first");
        var steered = await Admitted(Env("steered", Uuid(first)), "steered", "next");
        Assert.Equal((S.ProviderAdmitted, (TurnPhase.Working, Uuid(first), null)), (await State(steered), await Snapshot())); // queued proves no ingestion
        claude.Lifecycle(Uuid(steered), "started");
        Assert.Equal([("negotiated", null), ("turn-start", Uuid(first)), ("ingested", Uuid(first)), ("ingested", Uuid(first))], await Events(4));
        Assert.Equal((S.RuntimeIngested, (TurnPhase.Working, Uuid(first), null)), (await State(steered), await Snapshot()));
        claude.Result("success", [Uuid(first), Uuid(steered)]);
        Assert.Equal([("turn-end:success", Uuid(first)), ("turn-end:success", Uuid(first))], (await Events(6))[4..]);
        Assert.Equal((S.Processed, S.Processed, (TurnPhase.Idle, null, null), true), (await State(first), await State(steered), await Snapshot(), NothingAfter(6)));
    }
    [Theory]
    [InlineData("none-open")]
    [InlineData("another-turn")]
    [InlineData("an-ended-turn")]
    [InlineData("no-turn-named")]
    public async Task A_steer_for_any_turn_but_the_open_one_is_stale_and_writes_nothing_and_that_message_may_then_be_sent_once(string how)
    {
        await Ready();
        var first = how == "none-open" ? null : await Opened("first");
        if (how == "an-ended-turn") { claude.Result("success", [Uuid(first!)]); await Admitted(Env("sync", cls: MessageClass.Normal), "sync", "later"); }
        var turn = how switch { "another-turn" => A, "no-turn-named" => "", _ => first is null ? B : Uuid(first) };
        var steer = Env("held", turn);
        await adapter.QuiesceAsync(default); // it is answered at once, not left waiting for a write that will never be made
        Assert.Equal(Stale, Brief(await adapter.SteerAsync(steer, default).WaitAsync(Within)));
        await adapter.ResumeAsync(adapter.RuntimeEpoch, default).WaitAsync(Within);
        Assert.Equal((null, true), (await State(steer), await claude.Silent()));
        // Forgotten, so the keeper may send it: an append with the same operation id and payload is taken and written once, "later".
        var sent = await Admitted(Env("held", op: steer.Fields.OperationId), "held", "later");
        Assert.Equal((S.ProviderAdmitted, true), (await State(sent), await claude.Silent()));
    }
    [Fact]
    public async Task A_steer_whose_turn_ends_before_its_write_is_stale_and_one_whose_turn_ends_after_it_starts_a_turn_of_its_own()
    {
        await Ready();
        var first = await Opened("first");
        // Not yet written (quiesced) when its turn ends: the fence is checked again at the moment of writing.
        await adapter.QuiesceAsync(default);
        var lateSteer = Env("late", Uuid(first));
        var late = adapter.SteerAsync(lateSteer, default);
        claude.Result("success", [Uuid(first)]);
        await claude.Handled();
        await adapter.ResumeAsync(adapter.RuntimeEpoch, default).WaitAsync(Within);
        Assert.Equal((Stale, true), (Brief(await late.WaitAsync(Within)), await claude.Silent()));
        await Admitted(Env("late", op: lateSteer.Fields.OperationId), "late", "later"); // forgotten too, so it may be sent
        // Written while its turn was open, but that turn reaches no tool boundary (seen live: the model was only writing): its result
        // names only its own message, and the steered one, still only admitted, is then started in a turn of its own. Once, not lost.
        var second = await Opened("second");
        var steered = await Admitted(Env("steered", Uuid(second)), "steered", "next");
        claude.Result("success", [Uuid(second)]);
        await claude.Handled();
        Assert.Equal((S.Processed, S.ProviderAdmitted, (TurnPhase.Idle, null, null)), (await State(second), await State(steered), await Snapshot()));
        claude.Lifecycle(Uuid(steered), "started");
        Assert.Equal(("turn-start", Uuid(steered)), (await Events(8))[7]);
        Assert.Equal((S.RuntimeIngested, (TurnPhase.Working, Uuid(steered), null)), (await State(steered), await Snapshot()));
        claude.Result("success", [Uuid(steered)]);
        Assert.Equal(("turn-end:success", Uuid(steered)), (await Events(10))[9]);
        Assert.Equal((S.Processed, (TurnPhase.Idle, null, null), true), (await State(steered), await Snapshot(), await claude.Silent()));
    }
    [Fact] // Seen live: two "next" messages behind one tool call were started together and the one result named all three.
    public async Task Two_steers_into_one_turn_share_its_id_and_the_one_result_naming_all_three_messages_processes_each_and_ends_it_once()
    {
        await Ready();
        var first = await Opened("first");
        var (one, two) = (await Admitted(Env("one", Uuid(first)), "one", "next"), await Admitted(Env("two", Uuid(first)), "two", "next"));
        claude.Lifecycle(Uuid(one), "started");
        claude.Lifecycle(Uuid(two), "started");
        claude.Result("success", [Uuid(first), Uuid(one), Uuid(two)]);
        Assert.Equal([("ingested", Uuid(first)), ("ingested", Uuid(first)), ("turn-end:success", Uuid(first)), ("turn-end:success", Uuid(first)), ("turn-end:success", Uuid(first))], (await Events(8))[3..]);
        Assert.Equal((S.Processed, S.Processed, S.Processed, (TurnPhase.Idle, null, null), true), (await State(first), await State(one), await State(two), await Snapshot(), NothingAfter(8)));
    }
    [Fact]
    public async Task A_result_naming_only_the_first_message_leaves_the_steered_one_unsettled_until_its_own_evidence_which_ends_no_other_turn()
    {
        await Ready();
        var first = await Opened("first");
        var steered = await Admitted(Env("steered", Uuid(first)), "steered", "next");
        claude.Lifecycle(Uuid(steered), "started");
        claude.Result("success", [Uuid(first)]);
        var other = await Opened("other");
        Assert.Equal((S.Processed, S.RuntimeIngested), (await State(first), await State(steered)));
        claude.Result("success", [Uuid(steered)]);
        await Admitted(Env("last", cls: MessageClass.Normal), "last", "later");
        // The steered message is processed by the result that names it; the turn another message has since opened stays open.
        Assert.Equal((S.Processed, S.RuntimeIngested, (TurnPhase.Working, Uuid(other), null)), (await State(steered), await State(other), await Snapshot()));
    }
    [Theory]
    [InlineData(false)] // the turn's result is not a success: it names both, and neither is processed
    [InlineData(true)] // the steered message is cancelled, then a success names both: only the first is processed
    public async Task A_steered_message_that_is_cancelled_or_whose_turn_did_not_succeed_is_never_processed(bool cancelled)
    {
        await Ready();
        var first = await Opened("first");
        var steered = await Admitted(Env("steered", Uuid(first)), "steered", "next");
        claude.Lifecycle(Uuid(steered), "started");
        if (cancelled) { claude.Lifecycle(Uuid(steered), "cancelled"); }
        claude.Result(cancelled ? "success" : "error_during_execution", [Uuid(first), Uuid(steered)], isError: !cancelled, reason: cancelled ? "completed" : "aborted_tools");
        await Admitted(Env("next", cls: MessageClass.Normal), "next", "later");
        Assert.Equal((cancelled ? S.Processed : S.RuntimeIngested, S.RuntimeIngested, (TurnPhase.Idle, null, null)), (await State(first), await State(steered), await Snapshot()));
    }
    [Fact]
    public async Task One_operation_by_two_doors_is_written_once_the_written_attempt_answers_the_other_door_and_another_payload_conflicts()
    {
        await Ready();
        var first = await Opened("first");
        var steered = await Admitted(Env("steered", Uuid(first)), "steered", "next");
        var id = steered.Fields.OperationId;
        var admitted = await adapter.SteerAsync(steered, default).WaitAsync(Within);
        // The same steer again, and a send of the same message, are answered by the one attempt; another payload under that id conflicts by either door.
        Assert.Equal((Outcome.Admitted, Uuid(steered)), (admitted.Outcome, admitted.NativeId));
        Assert.Equal(admitted, await adapter.SendAsync(Env("steered", op: id), default).WaitAsync(Within));
        Assert.Equal((Conflict, Conflict), (Brief(await adapter.SendAsync(Env("other", op: id), default).WaitAsync(Within)), Brief(await adapter.SteerAsync(Env("other", Uuid(first), id), default).WaitAsync(Within))));
        // The reverse: a steer for a message already sent shares its attempt, or conflicts on another payload, even naming the open turn.
        var sent = await Admitted(Env("sent"), "sent", "later");
        Assert.Equal((Outcome.Admitted, Uuid(sent)), await adapter.SteerAsync(Env("sent", Uuid(first), sent.Fields.OperationId), default).WaitAsync(Within) is var shared ? (shared.Outcome, shared.NativeId) : default);
        Assert.Equal(Conflict, Brief(await adapter.SteerAsync(Env("else", Uuid(first), sent.Fields.OperationId), default).WaitAsync(Within)));
        Assert.True(await claude.Silent() && claude.Written.Count == 4); // initialize and three messages
    }
    [Fact]
    public async Task A_steer_whose_write_fails_is_unknown_is_never_written_again_by_either_door_and_nothing_is_written_after_it()
    {
        await Ready();
        var first = await Opened("first");
        claude.FailWrites = true;
        var steer = Env("lost", Uuid(first));
        var unknown = await adapter.SteerAsync(steer, default).WaitAsync(Within);
        Assert.Equal((Outcome.Unknown, false, "outcome-unknown:IOException", (S?)null), Brief(unknown));
        claude.FailWrites = false;
        Assert.Equal((unknown, unknown), (await adapter.SteerAsync(steer, default).WaitAsync(Within), await adapter.SendAsync(Env("lost", op: steer.Fields.OperationId), default).WaitAsync(Within)));
        Assert.Equal((Outcome.Refused, true, "claude:write-failed", (S?)null), Brief(await adapter.SteerAsync(Env("after", Uuid(first)), default).WaitAsync(Within)));
        Assert.Equal((Outcome.Refused, true, "claude:write-failed", (S?)null), Brief(await adapter.SendAsync(Env("after"), default).WaitAsync(Within)));
        Assert.True(await claude.Silent() && claude.Written.Count == 2);
    }
    [Fact]
    public async Task The_capability_table_says_what_is_true_and_nothing_written_is_ever_an_interrupt_or_priority_now()
    {
        await Ready();
        var first = await Opened("first");
        await Admitted(Env("steered", Uuid(first)), "steered", "next");
        await adapter.SteerAsync(Env("stale", B), default).WaitAsync(Within);
        await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, Uuid(first), 0, CancelScope.Turn, default).WaitAsync(Within);
        var caps = (await adapter.NegotiateAsync(default).WaitAsync(Within)).Capabilities;
        Capability Of(Cap cap) => caps.Declared[cap];
        Assert.Equal((new(Support.Qualified, "claude:priority-next:tool-boundary-or-next-turn"), new(Support.Unsupported, "claude:no-turn-on-the-wire"), new(Support.Qualified, "claude:priority-next"),
            new(Support.Qualified, "claude:tool-boundary-only"), new(Support.Unsupported, "claude:not-observed"), new(Support.Unsupported, "claude:no-background-signal")),
            (Of(Cap.Steer), Of(Cap.EffectTimeFencing), Of(Cap.NextEligibleBoundary), Of(Cap.SafePoints), Of(Cap.ConcurrentOwnerInput), Of(Cap.BackgroundPhase)));
        Assert.Equal((null, null, null), (caps.Missing(Env("u")), caps.Missing(Env("b", cls: MessageClass.Normal, schedule: Schedule.NextEligibleBoundary)), caps.Missing(Env("s", Uuid(first)))));
        Assert.True(await claude.Silent());
        Assert.Equal((3, 1, 0, 0), (claude.Written.Count, claude.Written.Count(l => l.Contains("control_request")), claude.Written.Count(l => l.Contains("\"priority\":\"now\"")), claude.Written.Count(l => l.Contains("interrupt"))));
    }
}
