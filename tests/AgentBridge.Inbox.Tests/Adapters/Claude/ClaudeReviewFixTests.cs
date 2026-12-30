using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Adapters.Claude;
using AgentBridge.Inbox.Contract;
using Xunit;
using static ClaudeClientTests;
using static ClaudeQuestionTests;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// C6: what the independent reads of the Claude stack found (Dec 18), each pinned against the in-memory peer. Never a live runtime.
public sealed class ClaudeReviewFixTests
{
    const string Interrupt = "\"subtype\":\"interrupt\"", Free = """[{"question":"TEXT","options":[]}]""";
    readonly FakeClaude claude = new();
    ClaudeStreamJsonAdapter adapter;
    public ClaudeReviewFixTests() => adapter = new(new ClaudeClient(claude), Session);
    static Envelope Mail(string text, Verb verb = Verb.Append, Guid? question = null) => Encoding.UTF8.GetBytes(text) is var bytes ? Envelope.Create(new(1, Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, verb, MessageClass.Normal, Schedule.NextTurn, null, null, question, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;
    async Task<RuntimeSnapshot> Now() { await claude.Handled(); return (await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot; }
    // Every event recorded so far, once what was said has been handled.
    Task<List<(string Kind, string? Turn, Guid? Question, Guid? Op)>> Events() => Events(adapter, claude);
    static async Task<List<(string Kind, string? Turn, Guid? Question, Guid? Op)>> Events(ClaudeStreamJsonAdapter from, FakeClaude peer)
    {
        await peer.Handled();
        var (all, stop) = (new List<(string, string?, Guid?, Guid?)>(), new CancellationTokenSource(250));
        try { await foreach (var e in from.SubscribeAsync(0, stop.Token)) { all.Add((e.Kind, e.TurnId, e.QuestionId, e.OperationId)); } }
        catch (OperationCanceledException) { }
        return all;
    }
    Task<AdapterResult> Cancel(string turn, CancellationToken ct = default) => adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Turn, ct);

    [Fact]
    public async Task Questions_past_the_cap_over_many_turns_all_open_and_one_repeated_in_its_turn_does_not_reopen()
    {
        adapter = new(new ClaudeClient(claude), Session, capacity: 3);
        for (var n = 0; n < 8; n++)
        {
            var turn = await InATurn(adapter, claude, "turn " + n);
            claude.Say(Ask(Free.Replace("TEXT", "Q" + n), request: "request-" + n));
            var id = Assert.Single((await Now()).OpenQuestions);
            if (n == 7)
            {
                // Withdrawn, then asked again under the same id in the same turn: it stays closed, and that is said.
                claude.Say("""{"type":"control_cancel_request","request_id":"request-7"}""");
                claude.Say(Ask(Free.Replace("TEXT", "Q7"), request: "request-7"));
                Assert.Equal((0, 1), (await Now() is var s ? (s.OpenQuestions.Count, s.Unshown) : default));
                Assert.Contains(("request-unopened:repeat", turn, (Guid?)id, (Guid?)null), await Events());
            }
            claude.Result("success", [turn]);
            Assert.Equal((null, 0, 0), (await Now() is var after ? (after.TurnId, after.OpenQuestions.Count, after.Unshown) : default));
        }
    }

    [Fact]
    public async Task A_request_that_is_not_opened_is_said_once_without_its_content_and_counted_until_its_turn_ends_or_it_is_withdrawn()
    {
        var negotiate = adapter.NegotiateAsync(default);
        claude.Answer(await claude.Next());
        await negotiate.WaitAsync(Within);
        claude.Say(Ask(Colour, request: "outside")); // no turn of ours is open
        claude.Say(Ask(Colour, request: "outside")); // said once
        Assert.Single(await Events(), x => x.Kind == "request-unopened:no-turn");
        Assert.Equal(("request-unopened:no-turn", null, 0), ((await Events()).Last() is var e ? (e.Kind, e.Turn, (await Now()).Unshown) : default));
        var turn = await InATurn(adapter, claude);
        claude.Say(Ask(Colour, request: "blank", tool: "  "));
        claude.Say(Ask(Colour, request: "blank", tool: "  ")); // said once
        claude.Say(Ask(Colour, request: "no-name", name: ""));
        claude.Say(CanUseWrite.Replace("""{"file_path":"C:\\work\\note.txt","content":"hi"}""", "\"note.txt\"").Replace("66666666-6666-4666-8666-666666666666", "no-input"));
        claude.Say(Ask("""[{"question":"Which colour?","options":"Red"}]""", request: "malformed"));
        claude.Say(Ask("""[{"question":"Bad \ud800 text","options":[]}]""", request: "not-text"));
        claude.Say(Ask(Colour, request: "bad-name").Replace("\"input\":{", "\"input\":{\"\\ud800\":1,")); // a member name the answer could not copy
        var waiting = await Now();
        Assert.Equal((turn, 0, 6), (waiting.TurnId, waiting.OpenQuestions.Count, waiting.Unshown));
        var said = (await Events()).Where(x => x.Kind.StartsWith("request-", StringComparison.Ordinal)).Skip(1).ToList();
        Assert.Equal(["request-unopened:no-tool-use-id", "request-unopened:not-shown-whole", "request-unopened:not-shown-whole", "request-unopened:not-shown-whole", "request-unopened:not-shown-whole", "request-unopened:not-shown-whole"], said.Select(x => x.Kind));
        // Each names its turn and an id of its own, and no operation: nothing of what was asked is in the event.
        Assert.All(said, x => Assert.Equal((turn, null, true), (x.Turn, x.Op, x.Question is { } q && adapter.Question(q) is null && ((IQuestionSource)adapter).Asked(q) is null)));
        Assert.Equal(6, said.Select(x => x.Question).Distinct().Count());
        claude.Say("""{"type":"control_cancel_request","request_id":"malformed"}""");
        Assert.Equal((5, ("request-closed", (string?)turn)), ((await Now()).Unshown, (await Events()).Select(x => (x.Kind, x.Turn)).Last()));
        claude.Result("success", [turn]);
        Assert.Equal(0, (await Now()).Unshown);
        Assert.True(await claude.Silent() && claude.Written.Count == 2); // initialize and the one message: nothing was answered
    }

    [Theory] // A request past a bound is not shown whole: it is never cut down to fit.
    [InlineData("questions")]
    [InlineData("options")]
    [InlineData("text")]
    [InlineData("label")]
    [InlineData("input")]
    [InlineData("at-capacity")]
    public async Task A_request_past_a_bound_or_the_turns_cap_opens_nothing_and_says_why(string what)
    {
        if (what == "at-capacity") { adapter = new(new ClaudeClient(claude), Session, capacity: 2); }
        var turn = await InATurn(adapter, claude);
        var one = """{"question":"TEXT","options":[]}""";
        var many = string.Join(",", Enumerable.Range(0, ClaudeStreamJsonAdapter.MaxQuestions + 1).Select(i => one.Replace("TEXT", "Q" + i)));
        var options = string.Join(",", Enumerable.Range(0, ClaudeStreamJsonAdapter.MaxOptions + 1).Select(i => $$"""{"label":"L{{i}}"}"""));
        var long_ = new string('x', ClaudeStreamJsonAdapter.MaxTextChars + 1);
        if (what == "at-capacity") { claude.Say(Ask(Free.Replace("TEXT", "A"), request: "a")); claude.Say(Ask(Free.Replace("TEXT", "B"), request: "b")); }
        claude.Say(what switch
        {
            "questions" => Ask($"[{many}]"),
            "options" => Ask($$"""[{"question":"Which?","options":[{{options}}]}]"""),
            "text" => Ask($"[{one.Replace("TEXT", long_)}]"),
            "label" => Ask($$"""[{"question":"Which?","options":[{"label":"{{long_}}"}]}]"""),
            "input" => CanUseWrite.Replace("\"content\":\"hi\"", $"\"content\":\"{new string('x', ClaudeStreamJsonAdapter.MaxRequestInputChars)}\""),
            _ => Ask(Free.Replace("TEXT", "C"), request: "c"),
        });
        var s = await Now();
        Assert.Equal((what == "at-capacity" ? 2 : 0, 1), (s.OpenQuestions.Count, s.Unshown));
        Assert.Equal(("request-unopened:" + (what == "at-capacity" ? ClaudeStreamJsonAdapter.AtCapacity : ClaudeStreamJsonAdapter.NotShownWhole), (string?)turn),
            (await Events()).Select(x => (x.Kind, x.Turn)).Last());
    }
    [Fact] // At a bound, not past it: still whole.
    public async Task A_request_exactly_at_the_bounds_is_opened()
    {
        await InATurn(adapter, claude);
        var options = string.Join(",", Enumerable.Range(0, ClaudeStreamJsonAdapter.MaxOptions).Select(i => $$"""{"label":"L{{i}}"}"""));
        var each = $$"""{"question":"TEXT","options":[{{options}}]}""";
        claude.Say(Ask("[" + string.Join(",", Enumerable.Range(0, ClaudeStreamJsonAdapter.MaxQuestions).Select(i => each.Replace("TEXT", i == 0 ? new string('q', ClaudeStreamJsonAdapter.MaxTextChars) : "Q" + i))) + "]"));
        var s = await Now();
        Assert.Equal((1, 0), (s.OpenQuestions.Count, s.Unshown));
    }

    [Fact]
    public async Task An_answer_whose_text_is_not_valid_is_refused_cleanly_and_the_question_stays_open()
    {
        await InATurn(adapter, claude);
        claude.Say(Ask(Colour));
        var id = Assert.Single((await Now()).OpenQuestions);
        foreach (var payload in new[] { """{"Which colour?":"\ud800"}""", """{"\ud800":"Blue"}""" })
        {
            var bytes = Encoding.UTF8.GetBytes(payload);
            var answer = Envelope.Create(new(1, Guid.NewGuid(), "acct", new("ls", AddressMode.Exact, Guid.NewGuid()), Guid.Empty, 1, 1, Verb.Answer, MessageClass.Normal, Schedule.NextTurn, "turn", 0, id,
                "application/json", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null));
            var result = await adapter.AnswerAsync(id, answer, default).WaitAsync(Within);
            Assert.Equal((Outcome.Refused, "answer:not-the-questions-answers", true), (result.Outcome, result.Reason, result.ProvenNoEffect));
        }
        Assert.Equal((id, true), (Assert.Single((await Now()).OpenQuestions), await claude.Silent() && claude.Written.Count == 2));
    }

    [Fact]
    public async Task A_response_is_one_line_or_it_is_not_written()
    {
        var (raw, client) = (new FakeClaude(), (ClaudeClient?)null);
        client = new ClaudeClient(raw);
        foreach (var broken in new[] { "{\"a\":\n1}", "{\"a\":\r1}" }) { await Assert.ThrowsAsync<ArgumentException>(() => client.RespondAsync("r", broken, default)); }
        Assert.True(await client.RespondAsync("r", "{\"a\":1}", default));
        Assert.Equal("""{"type":"control_response","response":{"subtype":"success","request_id":"r","response":{"a":1}}}""", Assert.Single(raw.Written));
        // And the adapter never has one to write: a request whose input holds a raw line break cannot be answered as written, so it is not opened.
        await InATurn(adapter, claude);
        claude.Say(CanUseWrite.Replace("\"content\":\"hi\"", "\"content\":\r\"hi\""));
        Assert.Equal((0, 1), (await Now() is var s ? (s.OpenQuestions.Count, s.Unshown) : default));
    }

    [Fact] // #8377 review: a held interrupt write that fails after its caller stopped waiting takes the transport down, as any failed write does.
    public async Task A_held_interrupt_write_that_fails_after_its_cancel_ended_takes_the_adapter_down_at_once()
    {
        var client = new ClaudeClient(claude);
        adapter = new(client, Session);
        var turn = await InATurn(adapter, claude);
        var failed = new TaskCompletionSource();
        client.WriteFailed += () => failed.TrySetResult(); // after the adapter's own handler
        var hold = new TaskCompletionSource();
        claude.Hold = hold.Task;
        using var stop = new CancellationTokenSource();
        var cancel = Cancel(turn, stop.Token);
        await claude.Reached.Task.WaitAsync(Within);
        stop.Cancel();
        Assert.Equal(Outcome.CancelUnknown, (await cancel.WaitAsync(Within)).Outcome);
        claude.Hold = null;
        hold.TrySetException(new IOException("the pipe broke part-way"));
        await failed.Task.WaitAsync(Within);
        claude.Say(Ask(Colour, request: "asked-after-the-failure"));
        Assert.Empty((await Now()).OpenQuestions); // down before anything else is sent: nothing could answer it
        var later = await adapter.SendAsync(Mail("after"), default).WaitAsync(Within);
        Assert.Equal((Outcome.Refused, "claude:write-failed", true), (later.Outcome, later.Reason, later.ProvenNoEffect));
        Assert.DoesNotContain(claude.Written, l => l.Contains("after"));
    }

    [Theory] // #8377 review: a send whose write began and blocks when the stream closes is unknown at once, not left waiting for evidence;
    // and its write failing after that says "unknown" no second time.
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_send_whose_write_began_and_blocks_is_unknown_when_the_stream_closes_and_unknown_is_said_once(bool writeFails)
    {
        await InATurn(adapter, claude);
        var hold = new TaskCompletionSource();
        claude.Hold = hold.Task;
        var mail = Mail("blocked");
        var send = adapter.SendAsync(mail, default);
        await claude.Reached.Task.WaitAsync(Within);
        claude.Close();
        var result = await send.WaitAsync(Within);
        Assert.Equal(Outcome.Unknown, result.Outcome);
        Assert.NotEqual(Outcome.Evidence, (await adapter.QueryOutcomeAsync(mail.Fields.OperationId, default).WaitAsync(Within)).Outcome);
        claude.Hold = null;
        if (writeFails) { hold.TrySetException(new IOException("the pipe broke part-way")); } else { hold.TrySetResult(); }
        await Task.Delay(100);
        Assert.Single(await Events(), e => e.Kind == "unknown");
    }

    [Fact] // #8377 review: a send that waited behind that held write was never written, so it is refused with no effect, not unknown.
    public async Task A_send_waiting_behind_a_held_write_that_fails_is_refused_with_no_effect()
    {
        var turn = await InATurn(adapter, claude);
        var hold = new TaskCompletionSource();
        claude.Hold = hold.Task;
        using var stop = new CancellationTokenSource();
        var cancel = Cancel(turn, stop.Token);
        await claude.Reached.Task.WaitAsync(Within);
        stop.Cancel();
        await cancel.WaitAsync(Within);
        var send = adapter.SendAsync(Mail("after"), default);
        claude.Hold = null;
        hold.TrySetException(new IOException("the pipe broke part-way"));
        var later = await send.WaitAsync(Within);
        Assert.Equal((Outcome.Refused, "claude:write-failed", true), (later.Outcome, later.Reason, later.ProvenNoEffect));
        Assert.DoesNotContain(claude.Written, l => l.Contains("after"));
    }

    [Fact] // #8377 review: process exit is terminal; a request read after it opens nothing and no turn is still reported.
    public async Task A_request_read_after_the_process_exited_opens_no_question_and_no_turn_is_reported()
    {
        await InATurn(adapter, claude);
        adapter.ProcessExited();
        claude.Say(Ask(Colour, request: "read-after-exit"));
        Assert.Empty((await Now()).OpenQuestions);
        Assert.Equal((null, null), (adapter.Running, adapter.TurnReport));
    }

    [Fact]
    public async Task A_process_that_exited_closes_its_open_questions_once_and_a_second_way_down_says_nothing_new()
    {
        var turn = await InATurn(adapter, claude);
        claude.Say(CanUseWrite);
        var id = Assert.Single((await Now()).OpenQuestions);
        adapter.ProcessExited();
        adapter.ProcessExited();
        Assert.Empty((await Now()).OpenQuestions);
        var events = await Events();
        Assert.Equal([("ended", null), ("question-closed", turn), ("ended", null)], events.Where(e => e.Kind is "ended" or "question-closed").Select(e => (e.Kind, e.Turn)));
        Assert.Equal((Guid?)id, events.Single(e => e.Kind == "question-closed").Question);
        // Down for a turn that never declared msg_lifecycle_v1, and then the stream closes: one unknown event, as the contract says.
        var other = new FakeClaude();
        var peer = new ClaudeStreamJsonAdapter(new ClaudeClient(other), Session);
        await InATurn(peer, other);
        other.TurnInit("""["interrupt_receipt_v1"]""");
        await other.Handled();
        Assert.Single(await Events(peer, other), x => x.Kind == "unknown");
        other.Close();
        await Task.Delay(200);
        Assert.Single(await Events(peer, other), x => x.Kind == "unknown");
    }

    // Until the adapter has gone down on a closed stream ("unknown" is said once).
    async Task WentDown() { for (var i = 0; i < 40 && !(await Events()).Any(x => x.Kind == "unknown"); i++) { } }

    [Fact] // #8377 review: a WriteFailed handler that threw left the line held, and every later write waited for good.
    public async Task A_write_failed_handler_that_throws_still_releases_the_line()
    {
        var raw = new FakeClaude();
        var client = new ClaudeClient(raw);
        client.WriteFailed += () => throw new InvalidOperationException("a handler that throws");
        var hold = new TaskCompletionSource();
        raw.Hold = hold.Task;
        using var stop = new CancellationTokenSource();
        var first = client.RespondAsync("r1", "{}", stop.Token);
        await raw.Reached.Task.WaitAsync(Within);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        raw.Hold = null;
        hold.TrySetException(new IOException("the pipe broke part-way"));
        await Assert.ThrowsAsync<ClaudeClosedException>(() => client.RespondAsync("r2", "{}", default).WaitAsync(Within));
    }

    [Fact] // #8377 CCR: a line writer that threw before returning its task released the line with the client still open.
    public async Task A_write_that_throws_before_returning_closes_the_client_and_says_so_once()
    {
        var client = new ClaudeClient(new ThrowsAtOnce());
        var failed = 0;
        client.WriteFailed += () => Interlocked.Increment(ref failed);
        await Assert.ThrowsAsync<IOException>(() => client.RespondAsync("r1", "{}", default).WaitAsync(Within));
        await Assert.ThrowsAsync<ClaudeClosedException>(() => client.RespondAsync("r2", "{}", default).WaitAsync(Within));
        Assert.Equal(0, failed); // its own caller was waiting and is told; WriteFailed is for a write nobody waits on
    }

    sealed class ThrowsAtOnce : AgentBridge.Inbox.Adapters.Copilot.IAcpLines
    {
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct) { await Task.Delay(Timeout.Infinite, ct); return null; }
        public ValueTask WriteLineAsync(string line, CancellationToken ct) => throw new IOException("the pipe broke before the write began");
    }
    [Fact] // #8377 review: the caller's cancel won, and the write failed before the client looked at it: still a failed write.
    public async Task A_write_that_fails_after_its_caller_stopped_waiting_but_before_the_client_looked_still_closes_the_client()
    {
        var raw = new FakeClaude();
        var client = new ClaudeClient(raw);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.WriteFailed += () => failed.TrySetResult();
        var hold = new TaskCompletionSource();
        raw.Hold = hold.Task;
        using var stop = new CancellationTokenSource();
        var context = new LastFirst();
        Task first;
        var prior = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try { first = client.RespondAsync("r1", "{}", stop.Token); }
        finally { SynchronizationContext.SetSynchronizationContext(prior); }
        Assert.True(raw.Holding);
        stop.Cancel(); // the caller's wait ends; the client's look at the write is queued
        raw.Hold = null;
        hold.TrySetException(new IOException("the pipe broke part-way")); // and the write fails, queued after it
        context.Run(); // the write fails first, then the client looks: it finds it already over
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await failed.Task.WaitAsync(Within);
        await Assert.ThrowsAsync<ClaudeClosedException>(() => client.RespondAsync("r2", "{}", default).WaitAsync(Within));
    }

    [Fact] // #8377 review: a send waiting for the line behind an interrupt that never finishes was neither held nor written when the stream closed.
    public async Task A_send_waiting_for_the_line_when_the_stream_closes_is_refused_with_no_effect()
    {
        var turn = await InATurn(adapter, claude);
        var hold = new TaskCompletionSource();
        try
        {
            claude.Hold = hold.Task;
            var cancel = Cancel(turn); // the interrupt holds the line and never finishes
            for (var i = 0; i < 1000 && !claude.Holding; i++) { await Task.Delay(5); }
            var send = adapter.SendAsync(Mail("behind"), default); // out of held at once, waiting for the line
            claude.Close();
            var refused = await send.WaitAsync(Within);
            Assert.Equal((Outcome.Refused, "claude:transport-closed", true), (refused.Outcome, refused.Reason, refused.ProvenNoEffect));
        }
        finally { (claude.Hold, _) = (null, hold.TrySetResult()); }
    }

    // Runs what was posted to it, the last first.
    sealed class LastFirst : SynchronizationContext
    {
        readonly Stack<(SendOrPostCallback, object?)> posted = new();
        public int Count { get { lock (posted) { return posted.Count; } } }
        public override void Post(SendOrPostCallback d, object? state) { lock (posted) { posted.Push((d, state)); } }
        public void Run()
        {
            while (true)
            {
                (SendOrPostCallback d, object? state) next;
                lock (posted) { if (!posted.TryPop(out next)) { return; } }
                var prior = Current;
                SetSynchronizationContext(this);
                try { next.d(next.state); }
                finally { SetSynchronizationContext(prior); }
            }
        }
    }

    [Fact] // #8377 review: a snapshot taken once down named the turn that was open, as if it still ran.
    public async Task A_snapshot_taken_once_down_names_no_turn()
    {
        var turn = await InATurn(adapter, claude);
        Assert.Equal(turn, (await Now()).TurnId);
        claude.Close();
        await WentDown();
        Assert.Null((await Now()).TurnId);
    }

    [Fact]
    public async Task Any_failure_of_the_interrupts_write_takes_the_adapter_down_as_a_failed_send_does()
    {
        var turn = await InATurn(adapter, claude);
        claude.Say(CanUseWrite);
        Assert.Single((await Now()).OpenQuestions);
        claude.FailWith = new InvalidOperationException("not an IOException");
        var result = await Cancel(turn).WaitAsync(Within);
        Assert.Equal((Outcome.CancelUnknown, "outcome-unknown:InvalidOperationException", S.CancelUnknown), (result.Outcome, result.Reason, result.State));
        claude.FailWith = null;
        var later = await adapter.SendAsync(Mail("after"), default).WaitAsync(Within);
        Assert.Equal((Outcome.Refused, "claude:write-failed", true, 0), (later.Outcome, later.Reason, later.ProvenNoEffect, (await Now()).OpenQuestions.Count));
    }

    [Fact] // Review, Dec 21: a writer's own OperationCanceledException is a failed write, not the caller's cancel.
    public async Task A_writer_that_throws_a_cancellation_not_the_callers_takes_the_adapter_down()
    {
        var turn = await InATurn(adapter, claude);
        claude.FailWith = new OperationCanceledException("the writer's own");
        using var caller = new CancellationTokenSource(); // never cancelled
        var result = await Cancel(turn, caller.Token).WaitAsync(Within);
        Assert.Equal((Outcome.CancelUnknown, "outcome-unknown:OperationCanceledException", S.CancelUnknown), (result.Outcome, result.Reason, result.State));
        claude.FailWith = null;
        var later = await adapter.SendAsync(Mail("after"), default).WaitAsync(Within);
        Assert.Equal((Outcome.Refused, "claude:write-failed", true), (later.Outcome, later.Reason, later.ProvenNoEffect));
    }

    [Fact]
    public async Task A_cancel_that_stops_waiting_before_its_line_is_written_spends_nothing_and_the_turn_may_be_cancelled_again()
    {
        var turn = await InATurn(adapter, claude);
        claude.Say(CanUseWrite);
        Assert.Single((await Now()).OpenQuestions);
        var hold = new TaskCompletionSource();
        claude.Hold = hold.Task;
        _ = adapter.SendAsync(Mail("behind"), default); // this write holds the line
        for (var i = 0; i < 1000 && !claude.Holding; i++) { await Task.Delay(5); }
        using var stop = new CancellationTokenSource();
        var cancel = Cancel(turn, stop.Token);
        stop.Cancel();
        var refused = await cancel.WaitAsync(Within);
        Assert.Equal((Outcome.Refused, turn, "cancel:not-written", true), (refused.Outcome, refused.NativeId, refused.Reason, refused.ProvenNoEffect));
        Assert.Single((await Now()).OpenQuestions); // the question was not closed: no interrupt went out
        (claude.Hold, _) = (null, hold.TrySetResult());
        Assert.DoesNotContain(Interrupt, await claude.Next());
        var again = Cancel(turn);
        Assert.Contains(Interrupt, await claude.Next()); // not the refused attempt's answer: a new interrupt, written once
        Assert.False(again.IsCompleted);
        Assert.Equal(1, claude.Written.Count(l => l.Contains(Interrupt)));
    }

    [Fact] // Review, Dec 21: a cancel whose interrupt write blocked could not be ended by its token, and hung.
    public async Task A_cancel_whose_interrupt_write_blocks_ends_with_its_token_and_the_line_still_goes_out_whole_once()
    {
        var turn = await InATurn(adapter, claude);
        var hold = new TaskCompletionSource();
        claude.Hold = hold.Task;
        using var stop = new CancellationTokenSource();
        var cancel = Cancel(turn, stop.Token);
        await claude.Reached.Task.WaitAsync(Within); // the interrupt's own write holds the line
        stop.Cancel();
        var result = await cancel.WaitAsync(Within);
        Assert.Equal((Outcome.CancelUnknown, turn, S.CancelUnknown), (result.Outcome, result.NativeId, result.State));
        Assert.Equal(result, await Cancel(turn).WaitAsync(Within)); // spent: its line is going out
        var send = adapter.SendAsync(Mail("after"), default); // waits behind the held write, never interleaved with it
        (claude.Hold, _) = (null, hold.TrySetResult());
        Assert.Contains(Interrupt, await claude.Next());
        Assert.Contains("after", await claude.Next()); // not taken down: the line went out whole
        Assert.False(send.IsFaulted);
        Assert.Equal(1, claude.Written.Count(l => l.Contains(Interrupt)));
    }

    [Theory] // #8377 review: an interrupt write left held (its turn ended, or its cancel stopped waiting) that then fails takes the adapter
    // down with the same transition as any failed write: mail already written goes unknown and "unknown" is said, not left waiting.
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_held_interrupt_write_that_fails_later_leaves_written_mail_unknown_and_the_adapter_down(bool turnEndsFirst)
    {
        var turn = await InATurn(adapter, claude);
        var written = adapter.SendAsync(Mail("written, not yet named"), default);
        Assert.Contains("written, not yet named", await claude.Next());
        var hold = new TaskCompletionSource();
        claude.Hold = hold.Task;
        using var stop = new CancellationTokenSource();
        var cancel = Cancel(turn, stop.Token);
        await claude.Reached.Task.WaitAsync(Within);
        if (turnEndsFirst) { claude.Result("success", [turn]); } else { stop.Cancel(); }
        Assert.Equal(turnEndsFirst ? Outcome.AlreadyCompleted : Outcome.CancelUnknown, (await cancel.WaitAsync(Within)).Outcome);
        claude.Hold = null;
        hold.TrySetException(new IOException("the pipe broke part-way"));
        Assert.Equal(Outcome.Unknown, (await written.WaitAsync(Within)).Outcome);
        Assert.Contains(await Events(), e => e.Kind == "unknown");
        var later = await adapter.SendAsync(Mail("after"), default).WaitAsync(Within);
        Assert.Equal((Outcome.Refused, "claude:write-failed", true), (later.Outcome, later.Reason, later.ProvenNoEffect));
    }

    [Fact] // #8377 review: the line was granted to a cancel whose caller stopped before it looked: nothing may be written or closed.
    public async Task A_cancel_stopped_after_the_line_is_granted_but_before_it_looks_is_refused_with_no_effect()
    {
        var turn = await InATurn(adapter, claude);
        claude.Say(CanUseWrite);
        Assert.Single((await Now()).OpenQuestions);
        var hold = new TaskCompletionSource();
        claude.Hold = hold.Task;
        _ = adapter.SendAsync(Mail("behind"), default); // this write holds the line
        for (var i = 0; i < 1000 && !claude.Holding; i++) { await Task.Delay(5); }
        using var stop = new CancellationTokenSource();
        var context = new LastFirst();
        Task<AdapterResult> cancel;
        var prior = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try { cancel = Cancel(turn, stop.Token); } // waits for the line; what follows the grant is queued on the context
        finally { SynchronizationContext.SetSynchronizationContext(prior); }
        (claude.Hold, _) = (null, hold.TrySetResult());
        for (var i = 0; i < 1000 && context.Count == 0; i++) { await Task.Delay(5); } // the line is granted to the cancel
        stop.Cancel();
        context.Run();
        var refused = await cancel.WaitAsync(Within);
        Assert.Equal((Outcome.Refused, turn, "cancel:not-written", true), (refused.Outcome, refused.NativeId, refused.Reason, refused.ProvenNoEffect));
        Assert.Single((await Now()).OpenQuestions); // not closed: no interrupt went out
        Assert.Equal(0, claude.Written.Count(l => l.Contains(Interrupt)));
    }

    [Fact] // #8377 review: a cancel its caller stopped in the queue was nothing written, even if the adapter went down meanwhile.
    public async Task A_cancel_stopped_in_the_queue_after_the_adapter_went_down_is_refused_with_no_effect_and_not_kept()
    {
        var client = new ClaudeClient(claude);
        adapter = new(client, Session);
        var turn = await InATurn(adapter, claude);
        var (failed, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        // After the adapter's own handler: the adapter is down (a failed write, so the turn has not ended) and the line is still held.
        client.WriteFailed += () => { failed.TrySetResult(); release.Task.Wait(); };
        try
        {
            var hold = new TaskCompletionSource();
            claude.Hold = hold.Task;
            using var gone = new CancellationTokenSource();
            var other = client.RespondAsync("held", "{}", gone.Token); // a write whose caller stops waiting holds the line
            await claude.Reached.Task.WaitAsync(Within);
            gone.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other);
            using var stop = new CancellationTokenSource();
            var cancel = Cancel(turn, stop.Token); // waits behind it
            (claude.Hold, _) = (null, hold.TrySetException(new IOException("the pipe broke part-way")));
            await failed.Task.WaitAsync(Within);
            stop.Cancel();
            var refused = await cancel.WaitAsync(Within);
            Assert.Equal((Outcome.Refused, turn, "cancel:not-written", true), (refused.Outcome, refused.NativeId, refused.Reason, refused.ProvenNoEffect));
            release.TrySetResult();
            // Not kept: asked again, it is answered as a cancel asked once down.
            Assert.Equal((Outcome.CancelUnknown, "claude:write-failed"), await Cancel(turn).WaitAsync(Within) is var again ? (again.Outcome, again.Reason) : default);
        }
        finally { release.TrySetResult(); }
    }

    [Fact] // #8377 review: requests not opened past the cap went uncounted, and were said again and never closed.
    public async Task Requests_not_opened_past_the_cap_are_each_counted_said_once_and_closed()
    {
        adapter = new(new ClaudeClient(claude), Session, capacity: 2);
        var turn = await InATurn(adapter, claude);
        string Bad(int i) => Ask("""[{"question":"Which colour?","options":"Red"}]""", request: "bad-" + i);
        for (var i = 0; i < 4; i++) { claude.Say(Bad(i)); }
        claude.Say(Bad(3)); // a repeat past the cap: said once
        var said = await Events(); // the log keeps the last two: bad-2 and bad-3, the repeat not said again
        Assert.Equal((4, 2), ((await Now()).Unshown, said.Where(x => x.Kind == "request-unopened:" + ClaudeStreamJsonAdapter.NotShownWhole).Select(x => x.Question).Distinct().Count()));
        claude.Say("""{"type":"control_cancel_request","request_id":"bad-3"}""");
        var last = (await Events()).Select(x => (x.Kind, x.Turn)).Last();
        Assert.Equal((3, ("request-closed", (string?)turn)), ((await Now()).Unshown, last));
    }
}
