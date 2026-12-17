using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Adapters.Claude;
using AgentBridge.Inbox.Contract;
using Xunit;
using static ClaudeClientTests;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// Steering (§5a, C2) against the in-memory peer, which plays what the capture showed: a "next" message written during a turn is named
// started inside that turn and the turn's one result names both. Never a live runtime.
public sealed class ClaudeSteerTests
{
    readonly FakeClaude claude = new();
    readonly ClaudeStreamJsonAdapter adapter;
    public ClaudeSteerTests() => adapter = new(new ClaudeClient(claude), Session);
    static Envelope Env(string text, MessageClass cls = MessageClass.Urgent, Schedule schedule = Schedule.NextTurn, Guid? op = null, Verb verb = Verb.Append) =>
        Encoding.UTF8.GetBytes(text) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct", new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, verb, cls, schedule,
            verb == Verb.Steer ? "a-turn" : null, verb == Verb.Steer ? 0 : null, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null),
            new(OriginKind.Person, "pc", null)) : null!;
    async Task Ready()
    {
        var negotiate = adapter.NegotiateAsync(default);
        claude.Answer(await claude.Next());
        await negotiate.WaitAsync(Within);
    }
    // Sends; checks the one line written, with the priority expected; the peer names it queued and the admission is awaited.
    async Task<(Envelope Env, string Uuid)> Admitted(string text, string priority, MessageClass cls = MessageClass.Urgent, Schedule schedule = Schedule.NextTurn)
    {
        var (env, admission) = Env(text, cls, schedule) is var e ? (e, adapter.SendAsync(e, default)) : default;
        var uuid = env.Fields.OperationId.ToString("D");
        Assert.Equal($$"""{"type":"user","uuid":"{{uuid}}","session_id":"{{Session}}","parent_tool_use_id":null,"message":{"role":"user","content":[{"type":"text","text":"{{text}}"}]},"priority":"{{priority}}"}""", await claude.Next());
        claude.Lifecycle(uuid, "queued");
        Assert.Equal((Outcome.Admitted, uuid, S.ProviderAdmitted), await admission.WaitAsync(Within) is var a ? (a.Outcome, a.NativeId, a.State) : default);
        return (env, uuid);
    }
    Task<List<(string Kind, string? Turn)>> Events(int count) => adapter.SubscribeAsync(0, default).Take(count).Select(e => (e.Kind, e.TurnId)).ToListAsync().AsTask().WaitAsync(Within);
    bool NothingAfter(int cursor) => !adapter.SubscribeAsync(cursor, default).FirstAsync().AsTask().IsCompleted;
    async Task<S?> State(Envelope env) => await adapter.QueryOutcomeAsync(env.Fields.OperationId, default).WaitAsync(Within) is { Outcome: Outcome.Evidence } q ? q.State : null;
    async Task<(TurnPhase Phase, string? Turn, TurnPhase? Stated)> Snapshot() => (await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot is var s ? (s.Phase, s.TurnId, s.Stated) : default;

    [Theory]
    [InlineData(MessageClass.Urgent, Schedule.NextTurn, "next")]
    [InlineData(MessageClass.Normal, Schedule.NextEligibleBoundary, "next")]
    [InlineData(MessageClass.Urgent, Schedule.NextEligibleBoundary, "next")]
    [InlineData(MessageClass.Normal, Schedule.NextTurn, "later")]
    public async Task An_append_is_written_with_priority_next_when_its_class_is_urgent_or_its_schedule_is_the_next_boundary_and_later_otherwise(MessageClass cls, Schedule schedule, string priority)
    {
        await Ready();
        await Admitted("first", priority, cls, schedule);
        // Writes stay in the order sent: ordinary mail sent before an urgent message is written before it, each with its own priority.
        await Admitted("ordinary", "later", MessageClass.Normal);
        await Admitted("urgent", "next");
    }
    [Fact]
    public async Task An_urgent_append_during_a_turn_is_ingested_into_that_turn_and_the_one_result_naming_both_processes_both_and_ends_it_once()
    {
        await Ready();
        var first = await Admitted("first", "later", MessageClass.Normal);
        claude.Lifecycle(first.Uuid, "started");
        var steered = await Admitted("steered", "next");
        Assert.Equal((S.ProviderAdmitted, (TurnPhase.Working, first.Uuid, null)), (await State(steered.Env), await Snapshot())); // queued proves no ingestion
        claude.Lifecycle(steered.Uuid, "started");
        Assert.Equal([("negotiated", null), ("turn-start", first.Uuid), ("ingested", first.Uuid), ("ingested", first.Uuid)], await Events(4));
        Assert.Equal((S.RuntimeIngested, (TurnPhase.Working, first.Uuid, null)), (await State(steered.Env), await Snapshot()));
        claude.Result("success", [first.Uuid, steered.Uuid]);
        Assert.Equal([("turn-end:success", first.Uuid), ("turn-end:success", first.Uuid)], (await Events(6))[4..]);
        Assert.Equal((S.Processed, S.Processed, (TurnPhase.Idle, null, null), true), (await State(first.Env), await State(steered.Env), await Snapshot(), NothingAfter(6)));
    }
    [Fact]
    public async Task A_result_naming_only_the_first_message_leaves_the_steered_one_unsettled_until_its_own_evidence_which_ends_no_other_turn()
    {
        await Ready();
        var first = await Admitted("first", "later", MessageClass.Normal);
        claude.Lifecycle(first.Uuid, "started");
        var steered = await Admitted("steered", "next");
        claude.Lifecycle(steered.Uuid, "started");
        claude.Result("success", [first.Uuid]);
        var other = await Admitted("other", "later", MessageClass.Normal);
        Assert.Equal((S.Processed, S.RuntimeIngested, (TurnPhase.Idle, null, null)), (await State(first.Env), await State(steered.Env), await Snapshot()));
        claude.Lifecycle(other.Uuid, "started");
        claude.Result("success", [steered.Uuid]);
        await Admitted("last", "later", MessageClass.Normal);
        // The steered message is processed by the result that names it; the turn another message has since opened stays open.
        Assert.Equal((S.Processed, S.RuntimeIngested, (TurnPhase.Working, other.Uuid, null)), (await State(steered.Env), await State(other.Env), await Snapshot()));
    }
    [Fact]
    public async Task An_urgent_append_with_no_turn_open_opens_a_turn_of_its_own_when_the_runtime_starts_it()
    {
        await Ready();
        Assert.Equal((TurnPhase.Idle, null, null), await Snapshot());
        var urgent = await Admitted("urgent", "next");
        Assert.Equal((TurnPhase.Idle, null, null), await Snapshot());
        claude.Lifecycle(urgent.Uuid, "started");
        Assert.Equal([("negotiated", null), ("turn-start", urgent.Uuid), ("ingested", urgent.Uuid)], await Events(3));
        Assert.Equal((TurnPhase.Working, urgent.Uuid, null), await Snapshot());
        claude.Result("success", [urgent.Uuid]);
        Assert.Equal(("turn-end:success", urgent.Uuid), (await Events(4))[3]);
        Assert.Equal((S.Processed, (TurnPhase.Idle, null, null)), (await State(urgent.Env), await Snapshot()));
    }
    [Theory]
    [InlineData(false)] // the turn's result is not a success: it names both, and neither is processed
    [InlineData(true)] // the steered message is cancelled, then a success names both: only the first is processed
    public async Task A_steered_message_that_is_cancelled_or_whose_turn_did_not_succeed_is_never_processed(bool cancelled)
    {
        await Ready();
        var first = await Admitted("first", "later", MessageClass.Normal);
        claude.Lifecycle(first.Uuid, "started");
        var steered = await Admitted("steered", "next");
        claude.Lifecycle(steered.Uuid, "started");
        if (cancelled) { claude.Lifecycle(steered.Uuid, "cancelled"); }
        claude.Result(cancelled ? "success" : "error_during_execution", [first.Uuid, steered.Uuid], isError: !cancelled, reason: cancelled ? "completed" : "aborted_tools");
        await Admitted("next", "later", MessageClass.Normal);
        Assert.Equal((cancelled ? S.Processed : S.RuntimeIngested, S.RuntimeIngested, (TurnPhase.Idle, null, null)), (await State(first.Env), await State(steered.Env), await Snapshot()));
    }
    [Fact]
    public async Task The_same_urgent_append_again_shares_the_one_attempt_and_the_same_id_with_another_payload_is_an_identity_conflict()
    {
        await Ready();
        var urgent = await Admitted("urgent", "next");
        var again = await adapter.SendAsync(urgent.Env, default).WaitAsync(Within);
        Assert.Equal((Outcome.Admitted, urgent.Uuid), (again.Outcome, again.NativeId));
        var conflict = await adapter.SendAsync(Env("other", op: urgent.Env.Fields.OperationId), default).WaitAsync(Within);
        Assert.Equal((Outcome.Refused, true, S.IdentityConflict), (conflict.Outcome, conflict.ProvenNoEffect, conflict.State));
        Assert.True(await claude.Silent() && claude.Written.Count == 2); // initialize and the one message
    }
    [Fact]
    public async Task The_targeted_steer_verb_is_unsupported_and_writes_nothing_and_the_capability_table_says_what_is_true()
    {
        await Ready();
        var first = await Admitted("first", "later", MessageClass.Normal);
        claude.Lifecycle(first.Uuid, "started");
        await Admitted("steered", "next");
        var steer = await adapter.SteerAsync(Env("now", verb: Verb.Steer), default).WaitAsync(Within);
        Assert.Equal((Outcome.Unsupported, true, "unsupported:steer"), (steer.Outcome, steer.ProvenNoEffect, steer.Reason));
        var caps = (await adapter.NegotiateAsync(default).WaitAsync(Within)).Capabilities;
        Capability Of(Cap cap) => caps.Declared[cap];
        Assert.Equal((new(Support.Unsupported, "claude:no-turn-on-the-wire"), new(Support.Unsupported, "claude:no-turn-on-the-wire"), new(Support.Qualified, "claude:priority-next"),
            new(Support.Qualified, "claude:tool-boundary-only-seen"), new(Support.Unsupported, "claude:not-observed"), new(Support.Unsupported, "claude:no-background-signal")),
            (Of(Cap.Steer), Of(Cap.EffectTimeFencing), Of(Cap.NextEligibleBoundary), Of(Cap.SafePoints), Of(Cap.ConcurrentOwnerInput), Of(Cap.BackgroundPhase)));
        Assert.Equal((null, null, "unsupported:steer"), (caps.Missing(Env("u")), caps.Missing(Env("b", MessageClass.Normal, Schedule.NextEligibleBoundary)), caps.Missing(Env("s", verb: Verb.Steer))));
        // Never an interrupt: beside initialize no control request is written, and no message is ever written "now".
        Assert.True(await claude.Silent());
        Assert.Equal((3, 1, 0, 0), (claude.Written.Count, claude.Written.Count(l => l.Contains("control_request")), claude.Written.Count(l => l.Contains("\"priority\":\"now\"")), claude.Written.Count(l => l.Contains("interrupt"))));
    }
}
