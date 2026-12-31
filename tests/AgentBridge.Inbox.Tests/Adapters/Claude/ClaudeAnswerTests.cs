using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Adapters.Claude;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Keeper;
using Xunit;
using static ClaudeClientTests;
using static ClaudeQuestionTests;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// Answers and permissions (C3b) against the in-memory peer: the response lines are the capture's. Never a live runtime.
public sealed class ClaudeAnswerTests
{
    const string Request = "33333333-3333-4333-8333-333333333333", Head = """{"type":"control_response","response":{"subtype":"success","request_id":""";
    readonly FakeClaude claude = new();
    readonly ClaudeStreamJsonAdapter adapter;
    public ClaudeAnswerTests() => adapter = new(new ClaudeClient(claude), Session);
    static Envelope Answer(Guid question, string payload, OriginKind origin = OriginKind.Person, Guid? op = null, Guid? names = null) =>
        Encoding.UTF8.GetBytes(payload) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct", new("ls", AddressMode.Exact, Guid.NewGuid()), Guid.Empty, 1, 1, Verb.Answer, MessageClass.Normal,
            Schedule.NextTurn, "turn", 0, names ?? question, "application/json", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null),
            new(origin, "pc", null)) : null!;
    // A turn of ours is open and the runtime has asked: returns the turn and the one question now open.
    async Task<(string Turn, Guid Question)> Asked(string request)
    {
        var turn = await InATurn(adapter, claude);
        claude.Say(request);
        return (turn, Assert.Single(await Open()));
    }
    async Task<Guid[]> Open() { await claude.Handled(); return [.. (await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot.OpenQuestions]; }
    Task<AdapterResult> Send(Guid question, string payload) => adapter.AnswerAsync(question, Answer(question, payload), default).WaitAsync(Within);
    async Task<(Outcome, S?, string?)> Query(Guid op) => await adapter.QueryOutcomeAsync(op, default).WaitAsync(Within) is var q ? (q.Outcome, q.State, q.NativeId) : default;
    Task<List<string>> Kinds(int count) => adapter.SubscribeAsync(4, default).Take(count).Select(e => e.Kind).ToListAsync().AsTask().WaitAsync(Within);
    static (Outcome, bool, string?, S?) Brief(AdapterResult r) => (r.Outcome, r.ProvenNoEffect, r.Reason, r.State);
    static readonly (Outcome, bool, string?, S?) NotTheAnswers = (Outcome.Refused, true, "answer:not-the-questions-answers", null), StaleQuestion = (Outcome.Stale, true, "stale:question", S.RejectedStale);

    [Theory] // The lines are the capture's: a label, the person's own words, several labels, a permission allowed and one denied.
    [InlineData("colour", """{"Which colour?":"Blue"}""", """{"behavior":"allow","updatedInput":{"questions":QUESTIONS,"answers":{"Which colour?":"Blue"}}}""", "accept")]
    [InlineData("colour", """{"Which colour?":"Something else entirely: a plain base"}""", """{"behavior":"allow","updatedInput":{"questions":QUESTIONS,"answers":{"Which colour?":"Something else entirely: a plain base"}}}""", "accept")]
    [InlineData("toppings", """{"Which toppings?":["Cheese","Olives"]}""", """{"behavior":"allow","updatedInput":{"questions":QUESTIONS,"answers":{"Which toppings?":["Cheese","Olives"]}}}""", "accept")]
    [InlineData("write", """{"decision":"Allow"}""", """{"behavior":"allow","updatedInput":{"file_path":"C:\\work\\note.txt","content":"hi"}}""", "accept")]
    [InlineData("write", """{"decision":"Deny"}""", """{"behavior":"deny","message":"The owner of this session did not allow this."}""", "reject")]
    public async Task An_answer_is_written_once_as_the_requests_own_response_and_is_resolved_by_the_tool_result_that_decides_the_same_way(string kind, string payload, string response, string decision)
    {
        var questions = kind == "toppings" ? Toppings : Colour;
        var (id, tool) = (kind == "write" ? "66666666-6666-4666-8666-666666666666" : Request, kind == "write" ? "toolu_02" : "toolu_01");
        var (_, question) = await Asked(kind == "write" ? CanUseWrite : Ask(questions));
        var answer = Answer(question, payload);
        var answered = await adapter.AnswerAsync(question, answer, default).WaitAsync(Within);
        Assert.Equal(Head + "\"" + id + "\",\"response\":" + response.Replace("QUESTIONS", questions) + "}}", await claude.Next());
        Assert.Equal((Outcome.Answered, tool, S.ProviderAdmitted, false), (answered.Outcome, answered.NativeId, answered.State, claude.Written[^1].Contains("permission_suggestions") || claude.Written[^1].Contains("acceptEdits")));
        Assert.Equal((0, null, (Outcome.Evidence, S.ProviderAdmitted, tool)), ((await Open()).Length, adapter.Question(question), await Query(answer.Fields.OperationId)));
        // Not this answer's evidence: another tool call, the other decision, another session. Then the one that is.
        claude.Say(ToolResult("toolu_09", decision, "user_temporary"));
        claude.Say(ToolResult(tool, decision == "accept" ? "reject" : "accept", "user_reject"));
        claude.Say(ToolResult(tool, decision, "user_temporary", session: "00000000-0000-4000-8000-000000000002"));
        await claude.Handled();
        Assert.Equal((Outcome.Evidence, S.ProviderAdmitted, tool), await Query(answer.Fields.OperationId));
        claude.Say(ToolResult(tool, decision, decision == "accept" ? "user_temporary" : "user_reject"));
        claude.Say(ToolResult(tool, decision, "user_temporary"));
        Assert.Equal<string>(["question-answered", "question-resolved"], await Kinds(2));
        Assert.Equal(((Outcome.Evidence, S.AnswerResolved, tool), true, true), (await Query(answer.Fields.OperationId), await claude.Silent(), !adapter.SubscribeAsync(6, default).FirstAsync().AsTask().IsCompleted));
    }
    [Fact]
    public async Task What_the_runtime_sent_goes_back_byte_for_byte_and_nothing_of_the_payload_reaches_the_line_unescaped()
    {
        const string input = """{ "questions" : [ {"question":"Caf\u00e9 or \"tea\"?","header":"H","options":[ ],"multiSelect":false} ],"metadata":{"source":"x","n":1.50},"answers":{"old":"dropped"} }""";
        var (_, question) = await Asked(Ask("[]").Replace("""{"questions":[]}""", input));
        Assert.Equal(Outcome.Answered, (await Send(question, """{"Café or \"tea\"?":"both\n\"quoted\" </x>"}""")).Outcome);
        Assert.Equal(Head + "\"" + Request + "\"" + ""","response":{"behavior":"allow","updatedInput":{"questions":[ {"question":"Caf\u00e9 or \"tea\"?","header":"H","options":[ ],"multiSelect":false} ],"metadata":{"source":"x","n":1.50},"answers":{"Caf\u00E9 or \u0022tea\u0022?":"both\n\u0022quoted\u0022 \u003C/x\u003E"}}}}}""", await claude.Next());
    }
    // Each row leads with its own short name: rows whose names differ only by case cannot be told apart by a test filter, so cannot be retried (#9820).
    [Theory]
    [InlineData("not-json", "colour", "not json")]
    [InlineData("a-list", "colour", """["Blue"]""")]
    [InlineData("empty", "colour", """{}""")]
    [InlineData("misspelt-question", "colour", """{"Which color?":"Blue"}""")]
    [InlineData("extra-question", "colour", """{"Which colour?":"Blue","Another?":"x"}""")]
    [InlineData("question-twice", "colour", """{"Which colour?":"Blue","Which colour?":"Red"}""")]
    [InlineData("number", "colour", """{"Which colour?":7}""")]
    [InlineData("blank", "colour", """{"Which colour?":"  "}""")]
    [InlineData("list-for-single", "colour", """{"Which colour?":["Blue"]}""")]
    [InlineData("text-for-multi", "toppings", """{"Which toppings?":"Cheese"}""")]
    [InlineData("none-chosen", "toppings", """{"Which toppings?":[]}""")]
    [InlineData("not-an-option", "toppings", """{"Which toppings?":["Cheese","Pineapple"]}""")]
    [InlineData("option-twice", "toppings", """{"Which toppings?":["Cheese","Cheese"]}""")]
    [InlineData("number-option", "toppings", """{"Which toppings?":["Cheese",7]}""")]
    [InlineData("lowercase-allow", "write", """{"decision":"allow"}""")]
    [InlineData("unknown-decision", "write", """{"decision":"Yes"}""")]
    [InlineData("allow-for-session", "write", """{"decision":"Allow for the session"}""")]
    [InlineData("list", "write", """{"decision":["Allow"]}""")]
    [InlineData("question-header-as-key", "write", """{"Write":"Allow"}""")]
    [InlineData("question-text-as-key", "write", """{"Write: note.txt":"Allow"}""")] // the question's text is not the key: only "decision" is
    [InlineData("capital-decision-key", "write", """{"Decision":"Allow"}""")]
    [InlineData("permission-for-a-form", "colour", """{"decision":"Allow"}""")] // and a form is never answered as a permission
    [InlineData("extra-mode", "write", """{"decision":"Allow","mode":"acceptEdits"}""")]
    public async Task An_answer_that_is_not_exactly_the_questions_answers_is_refused_writes_nothing_and_leaves_the_question_open(string why, string kind, string payload)
    {
        _ = why;
        var (_, question) = await Asked(kind == "write" ? CanUseWrite : Ask(kind == "toppings" ? Toppings : Colour));
        Assert.Equal(NotTheAnswers, Brief(await Send(question, payload)));
        Assert.Equal((question, true), (Assert.Single(await Open()), await claude.Silent()));
    }
    [Fact]
    public async Task Only_a_person_answers_only_an_open_question_once_and_a_retry_shares_the_attempt_while_another_payload_conflicts()
    {
        var (turn, question) = await Asked(Ask(Colour));
        const string blue = """{"Which colour?":"Blue"}""";
        foreach (var origin in new[] { OriginKind.Agent, OriginKind.Host, OriginKind.Script })
        {
            Assert.Equal((Outcome.Refused, true, "answer-requires-person", (S?)null), Brief(await adapter.AnswerAsync(question, Answer(question, blue, origin), default).WaitAsync(Within)));
        }
        Assert.Equal((StaleQuestion, StaleQuestion), (Brief(await Send(Guid.NewGuid(), blue)), Brief(await adapter.AnswerAsync(question, Answer(question, blue, names: Guid.NewGuid()), default).WaitAsync(Within))));
        Assert.True(await claude.Silent());
        var answer = Answer(question, blue);
        var answered = await adapter.AnswerAsync(question, answer, default).WaitAsync(Within);
        Assert.Equal((Outcome.Answered, answered), (answered.Outcome, await adapter.AnswerAsync(question, answer, default).WaitAsync(Within)));
        Assert.Contains("control_response", await claude.Next());
        // A second answer finds the question gone; the same operation id with another payload, or used by a send or a steer, conflicts.
        var conflict = (Outcome.Refused, true, "identity-conflict", (S?)S.IdentityConflict);
        Assert.Equal((StaleQuestion, conflict), (Brief(await Send(question, blue)), Brief(await adapter.AnswerAsync(question, Answer(question, """{"Which colour?":"Red"}""", op: answer.Fields.OperationId), default).WaitAsync(Within))));
        Assert.Equal((conflict, conflict), (Brief(await adapter.SendAsync(answer, default).WaitAsync(Within)), Brief(await adapter.AnswerAsync(question, Answer(question, blue, op: Guid.Parse(turn)), default).WaitAsync(Within))));
        Assert.True(await claude.Silent() && claude.Written.Count(l => l.Contains("control_response")) == 1);
    }
    [Fact]
    public async Task Two_requests_open_in_one_turn_are_answered_independently_each_by_its_own_request_id()
    {
        var (_, colour) = await Asked(Ask(Colour));
        claude.Say(CanUseWrite);
        var write = (await Open()).Single(q => q != colour);
        Assert.Equal(Outcome.Answered, (await Send(write, """{"decision":"Deny"}""")).Outcome);
        Assert.Contains("\"66666666-6666-4666-8666-666666666666\",\"response\":{\"behavior\":\"deny\"", await claude.Next());
        Assert.Equal(colour, Assert.Single(await Open()));
        Assert.Equal(Outcome.Answered, (await Send(colour, """{"Which colour?":"Red"}""")).Outcome);
        Assert.Contains("\"" + Request + "\",\"response\":{\"behavior\":\"allow\"", await claude.Next());
    }
    [Theory]
    [InlineData(false, false)] // withdrawn, then answered
    [InlineData(true, false)] // its turn ended, then answered
    [InlineData(false, true)] // withdrawn while the answer waited for the line
    [InlineData(true, true)] // its turn ended while the answer waited for the line
    public async Task An_answer_to_a_request_withdrawn_or_whose_turn_ended_is_stale_and_is_never_written_even_if_it_was_already_waiting_to_be(bool turnEnded, bool waiting)
    {
        var (turn, question) = await Asked(CanUseWrite);
        var release = new TaskCompletionSource();
        Task<AdapterResult>? answer = null;
        if (waiting)
        {
            // Another write holds the line; the answer is claimed and waits behind it.
            claude.Hold = release.Task;
            _ = adapter.SendAsync(Answer(Guid.NewGuid(), "{}"), default);
            answer = adapter.AnswerAsync(question, Answer(question, """{"decision":"Allow"}"""), default);
        }
        if (turnEnded) { claude.Result("error_during_execution", [turn], isError: true, reason: "aborted_tools"); } else { claude.Say("""{"type":"control_cancel_request","request_id":"66666666-6666-4666-8666-666666666666"}"""); }
        await claude.Handled();
        release.SetResult();
        var stale = await (answer ?? adapter.AnswerAsync(question, Answer(question, """{"decision":"Allow"}"""), default)).WaitAsync(Within);
        Assert.Equal(waiting ? (Outcome.Stale, true, "stale:question-settled", S.RejectedStale) : StaleQuestion, Brief(stale));
        if (waiting) { Assert.Contains("\"type\":\"user\"", await claude.Next()); } // the write it waited behind, and nothing after it
        Assert.True(await claude.Silent());
        Assert.DoesNotContain(claude.Written, l => l.Contains("control_response"));
    }
    [Fact]
    public async Task An_answer_whose_write_fails_is_unknown_is_never_written_again_and_nothing_is_written_after_it()
    {
        var (_, question) = await Asked(Ask(Colour));
        claude.FailWrites = true;
        var answer = Answer(question, """{"Which colour?":"Blue"}""");
        var unknown = await adapter.AnswerAsync(question, answer, default).WaitAsync(Within);
        claude.FailWrites = false;
        Assert.Equal((Outcome.Unknown, false, "outcome-unknown:IOException", (S?)null), Brief(unknown));
        Assert.Equal((unknown, unknown.Outcome), (await adapter.AnswerAsync(question, answer, default).WaitAsync(Within), (await adapter.QueryOutcomeAsync(answer.Fields.OperationId, default)).Outcome));
        Assert.Equal((Outcome.Refused, true, "claude:write-failed", (S?)null), Brief(await adapter.SendAsync(Answer(Guid.NewGuid(), "{}"), default).WaitAsync(Within)));
        Assert.Equal<string>(["question-unknown"], await Kinds(1));
        Assert.True(await claude.Silent() && claude.Written.Count == 2);
    }

    // #9963 review (Q35 R2): an answer write that fails takes the adapter down and clears Unshown, saying only question-unknown (no unknown,
    // no turn's end). The keeper re-reads on it, so claude-request-unshown clears rather than staying raised at a count of 0.
    [Fact]
    public async Task An_answer_whose_write_fails_clears_the_unshown_attention_its_adapter_going_down_zeroed()
    {
        var (_, question) = await Asked(Ask(Colour));
        var (raised, stop) = (new List<string?>(), new CancellationTokenSource());
        TaskCompletionSource[] said = [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
        var keeper = KeeperServe.RaiseFaultsAsync(adapter.SubscribeAsync(0, stop.Token), (code, _) => { lock (raised) { raised.Add(code); if (raised.Count <= 2) { said[raised.Count - 1].SetResult(); } } return Task.CompletedTask; },
            stop.Token, async ct => (await adapter.NegotiateAsync(ct)).Snapshot.Unshown);
        claude.Say(Ask("""[{"question":"Which colour?","options":"Red"}]""", request: "malformed"));
        await said[0].Task.WaitAsync(Within);
        claude.FailWrites = true;
        Assert.Equal(Outcome.Unknown, (await Send(question, """{"Which colour?":"Blue"}""")).Outcome);
        await said[1].Task.WaitAsync(Within);
        stop.Cancel();
        await keeper.WaitAsync(Within);
        Assert.Equal(["claude-request-unshown", null], raised);
    }
}