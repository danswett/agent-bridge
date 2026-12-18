using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Inbox.Adapters.Claude;
using AgentBridge.Inbox.Contract;
using Xunit;
using static ClaudeClientTests;
using static ClaudeQuestionTests;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// Cancel (C4) against the in-memory peer, which plays the capture's interrupted turn: the interrupt is answered with the messages
// still queued, a pending request is withdrawn, the turn's result is error_during_execution, and the queued message then runs.
public sealed class ClaudeCancelTests
{
    const string Interrupt = """{"type":"control_request","request_id":"bridge-2","request":{"subtype":"interrupt"}}""";
    readonly FakeClaude claude = new();
    readonly ClaudeStreamJsonAdapter adapter;
    public ClaudeCancelTests() => adapter = new(new ClaudeClient(claude), Session);
    static Envelope Mail(string text) => Encoding.UTF8.GetBytes(text) is var bytes ? Envelope.Create(new(1, Guid.NewGuid(), "acct", new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append,
        MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;
    // A message sent and named queued behind the open turn.
    async Task<Envelope> Queued(string text)
    {
        var (env, admission) = Mail(text) is var e ? (e, adapter.SendAsync(e, default)) : default;
        await claude.Next();
        claude.Lifecycle(env.Fields.OperationId.ToString("D"), "queued");
        await admission.WaitAsync(Within);
        return env;
    }
    Task<AdapterResult> Cancel(string turn, Guid? epoch = null, CancelScope scope = CancelScope.Turn, CancellationToken ct = default) => adapter.CancelAsync(Guid.NewGuid(), epoch ?? adapter.RuntimeEpoch, turn, 0, scope, ct);
    // The runtime's answer to the interrupt, as captured: success, with the uuids of the messages it still holds.
    void Accept(string request, string stillQueued = "[]", string subtype = "success") => claude.Say("""{"type":"control_response","response":{"subtype":"SUBTYPE","request_id":"ID","response":{"still_queued":QUEUED}}}"""
        .Replace("SUBTYPE", subtype).Replace("ID", JsonDocument.Parse(request).RootElement.GetProperty("request_id").GetString()).Replace("QUEUED", stillQueued));
    void Aborted(string turn) { claude.Result("error_during_execution", [turn], isError: true, reason: "aborted_tools"); claude.Lifecycle(turn, "cancelled"); }
    Task<List<(string Kind, Guid? Op, string? Turn, S? State)>> Events(int skip, int count) => adapter.SubscribeAsync(skip, default).Take(count).Select(e => (e.Kind, e.OperationId, e.TurnId, e.State)).ToListAsync().AsTask().WaitAsync(Within);
    async Task<S?> State(Envelope env) => await adapter.QueryOutcomeAsync(env.Fields.OperationId, default).WaitAsync(Within) is { Outcome: Outcome.Evidence } q ? q.State : null;
    async Task<(string? Turn, int Questions)> Snapshot() { await claude.Handled(); return (await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot is var s ? (s.TurnId, s.OpenQuestions.Count) : default; }
    static (Outcome, string?, string?, bool, S?) Brief(AdapterResult r) => (r.Outcome, r.NativeId, r.Reason, r.ProvenNoEffect, r.State);
    static (Outcome, string?, string?, bool, S?) Unknown(string turn, string reason) => (Outcome.CancelUnknown, turn, reason, false, S.CancelUnknown);

    [Fact]
    public async Task A_cancel_of_the_open_turn_writes_one_interrupt_its_aborted_end_is_cancel_unknown_and_the_mail_still_queued_runs_afterwards()
    {
        var turn = await InATurn(adapter, claude);
        var queued = await Queued("behind");
        claude.Say(CanUseWrite);
        Assert.Equal((turn, 1), await Snapshot());
        var cancel = Cancel(turn);
        Assert.Equal(Interrupt, await claude.Next());
        // Recorded as the line was written, before the runtime has said anything: nothing it says in answer can come first (CI, Dec 18).
        Assert.Equal("cancel-requested", (await Events(5, 1)).Single().Kind);
        // The turn's question closed as the interrupt was written: nothing may answer a request the runtime is withdrawing.
        Assert.Equal((turn, 0, false), (await Snapshot() is var s ? (s.Turn, s.Questions, cancel.IsCompleted) : default));
        claude.Say("""{"type":"control_cancel_request","request_id":"66666666-6666-4666-8666-666666666666"}""");
        Accept(Interrupt, $"""["{queued.Fields.OperationId:D}","99999999-9999-4999-8999-999999999999",7]""");
        await claude.Handled();
        await Events(4, 3); // the answer's still-queued evidence is recorded off the read, so it is waited for before the turn is ended
        Assert.False(cancel.IsCompleted); // accepted is not ended: the turn's end decides
        Aborted(turn);
        // An aborted end of the expected turn, with no ownership proof (§3): cancel-unknown, never cancelled. It replays for the turn.
        var result = await cancel.WaitAsync(Within);
        Assert.Equal(Unknown(turn, "cancel-unknown-only:no-ownership-proof"), Brief(result));
        Assert.Equal((result, result), (await Cancel(turn).WaitAsync(Within), await Cancel(turn).WaitAsync(Within)));
        var id = Guid.Parse(turn);
        Assert.Equal([("question-closed", null, null, null), ("cancel-requested", id, turn, S.CancelRequested), ("still-queued", queued.Fields.OperationId, turn, null), ("turn-end:error_during_execution", id, turn, null)],
            (await Events(4, 4)).Select(e => (e.Kind, e.Op, e.Turn, e.State)));
        // Nothing queued was dropped: the runtime starts the queued message, and its receipts go on as for any message.
        claude.Lifecycle($"{queued.Fields.OperationId:D}", "started");
        Assert.Equal(($"{queued.Fields.OperationId:D}", 0), await Snapshot());
        claude.Result("success", [$"{queued.Fields.OperationId:D}"]);
        Assert.Equal((null, 0), await Snapshot());
        Assert.Equal((S.Processed, true, 1), (await State(queued), await claude.Silent(), claude.Written.Count(l => l.Contains("interrupt"))));
    }
    [Fact]
    public async Task A_cancel_for_another_epoch_or_turn_or_scope_or_with_no_turn_open_is_refused_with_no_effect_and_writes_nothing()
    {
        var negotiate = adapter.NegotiateAsync(default);
        claude.Answer(await claude.Next());
        await negotiate.WaitAsync(Within);
        Assert.Equal((Outcome.Stale, null, "stale:turn", true, null), Brief(await Cancel(A).WaitAsync(Within))); // no turn is open
        var caps = (await adapter.NegotiateAsync(default).WaitAsync(Within)).Capabilities.Declared;
        Assert.Equal((new(Support.Qualified, "claude:interrupt:adapter-fenced:cancel-unknown-only"), new(Support.Qualified, "turn")), (caps[Cap.CancelTurn], caps[Cap.CancelScope]));
        var turn = await InATurn(adapter, claude);
        Assert.Equal((Outcome.Stale, null, "stale:runtime-epoch", true, null), Brief(await Cancel(turn, epoch: Guid.NewGuid()).WaitAsync(Within)));
        Assert.Equal((Outcome.Unsupported, null, "unsupported:cancel-scope", true, null), Brief(await Cancel(turn, scope: CancelScope.Session).WaitAsync(Within)));
        foreach (var other in new[] { A, "", null! }) { Assert.Equal((Outcome.Stale, null, "stale:turn", true, null), Brief(await Cancel(other).WaitAsync(Within))); }
        Assert.True(await claude.Silent() && claude.Written.Count == 2);
        // None of those is remembered against the turn: a cancel that names it is still written.
        _ = Cancel(turn);
        Assert.Equal(Interrupt, await claude.Next());
    }
    [Theory]
    [InlineData(true)] // the turn finished first: its success end came after the interrupt was written
    [InlineData(false)] // the turn had already ended when the cancel was asked: nothing is written
    public async Task A_turn_that_ended_in_success_is_already_completed_and_one_that_had_already_ended_otherwise_is_cancel_unknown_with_nothing_written(bool written)
    {
        var turn = await InATurn(adapter, claude);
        var cancel = written ? Cancel(turn) : null;
        if (written) { Accept(await claude.Next()); }
        claude.Result("success", [turn]);
        await claude.Handled();
        Assert.Equal((Outcome.AlreadyCompleted, turn, "completed", false, S.AlreadyCompleted), Brief(await (cancel ?? Cancel(turn)).WaitAsync(Within)));
        // The next turn has its own end: a cancel of it waits for that, and one asked after it ended otherwise is cancel-unknown unwritten.
        var second = await InATurn(adapter, claude, "second");
        var next = written ? Cancel(second) : null;
        if (written) { Accept(await claude.Next()); await claude.Handled(); Assert.False(next!.IsCompleted); }
        claude.Result("success", [second], isError: true); // not a success, though it says so
        await claude.Handled();
        Assert.Equal(Unknown(second, "cancel-unknown-only:no-ownership-proof"), Brief(await (next ?? Cancel(second)).WaitAsync(Within)));
        Assert.True(await claude.Silent() && claude.Written.Count(l => l.Contains("interrupt")) == (written ? 2 : 0));
    }
    [Fact]
    public async Task Two_cancels_of_one_turn_share_one_interrupt_and_a_result_for_another_turn_or_a_malformed_answer_settles_nothing()
    {
        var turn = await InATurn(adapter, claude);
        var (first, second) = (Cancel(turn), Cancel(turn));
        var interrupt = await claude.Next();
        Accept(interrupt.Replace("bridge-2", "bridge-9")); // an answer to another request
        Accept(interrupt, "\"all\""); // still_queued of another shape names nothing
        claude.Result("error_during_execution", [A], isError: true);
        claude.Result("error_during_execution", [turn], isError: true, session: "00000000-0000-4000-8000-000000000002");
        await claude.Handled();
        Assert.True(!first.IsCompleted && !second.IsCompleted && await claude.Silent());
        Aborted(turn);
        var settled = await first.WaitAsync(Within);
        Assert.Equal((Unknown(turn, "cancel-unknown-only:no-ownership-proof"), settled), (Brief(settled), await second.WaitAsync(Within)));
        Assert.Equal(["cancel-requested", "turn-end:error_during_execution"], (await Events(3, 2)).Select(e => e.Kind));
    }
    [Theory]
    [InlineData("turn-ended")] // the turn ends, and a queued message's turn starts, while the interrupt waits for the line
    [InlineData("write-failed")]
    [InlineData("refused")] // the runtime answers the interrupt with something other than success
    [InlineData("stream-closed")]
    [InlineData("gave-up")] // the caller stops waiting
    public async Task A_cancel_is_never_written_into_another_turn_and_one_that_fails_or_is_never_settled_is_cancel_unknown_and_never_written_again(string how)
    {
        var turn = await InATurn(adapter, claude);
        var queued = await Queued("behind");
        var (release, gaveUp) = (new TaskCompletionSource(), new CancellationTokenSource());
        if (how == "turn-ended") { claude.Hold = release.Task; _ = adapter.SendAsync(Mail("holds the line"), default); }
        claude.FailWrites = how == "write-failed";
        var cancel = Cancel(turn, ct: gaveUp.Token);
        if (how == "turn-ended") { claude.Result("success", [turn]); claude.Lifecycle($"{queued.Fields.OperationId:D}", "started"); await claude.Handled(); release.SetResult(); Assert.DoesNotContain("interrupt", await claude.Next()); }
        if (how == "refused") { Accept(await claude.Next(), subtype: "error"); }
        if (how == "stream-closed") { Accept(await claude.Next()); await claude.Handled(); claude.Close(); }
        if (how == "gave-up") { Accept(await claude.Next()); await claude.Handled(); gaveUp.Cancel(); }
        var result = await cancel.WaitAsync(Within);
        Assert.Equal(how switch { "turn-ended" => (Outcome.AlreadyCompleted, turn, "completed", false, S.AlreadyCompleted), "write-failed" => Unknown(turn, "outcome-unknown:IOException"),
            "refused" => Unknown(turn, "outcome-unknown:ClaudeException"), "stream-closed" => Unknown(turn, "outcome-unknown:turn-end"), _ => Unknown(turn, "outcome-unknown:TaskCanceledException") }, Brief(result));
        claude.FailWrites = false;
        Assert.Equal(result, await Cancel(turn).WaitAsync(Within));
        // Only a failed write takes the adapter down; a refused interrupt leaves it up.
        if (how == "write-failed") { Assert.Equal((Outcome.Refused, "claude:write-failed"), await adapter.SendAsync(Mail("after"), default).WaitAsync(Within) is var late ? (late.Outcome, late.Reason) : default); }
        if (how == "refused") { await Queued("after"); }
        Assert.True(await claude.Silent() && claude.Written.Count(l => l.Contains("interrupt")) == (how is "turn-ended" or "write-failed" ? 0 : 1));
    }
}
