using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Adapters.Claude;
using AgentBridge.Inbox.Contract;
using Xunit;
using static ClaudeClientTests;
using static ClaudeQuestionTests;

// C5: what an open question asks, in the contract's one shape (IQuestionSource), against the in-memory peer. Never a live runtime.
public sealed class ClaudeAskedTests
{
    const string Request = "33333333-3333-4333-8333-333333333333";
    const string Several = """[{"question":"Which colour?","header":"Colour","options":[{"label":"Red","description":"Choose red"},{"label":"Blue"}],"multiSelect":false},{"question":"Which toppings?","header":"","options":[{"label":"Cheese","description":"Cheese topping"},{"label":"Olives","description":"Olives topping"}],"multiSelect":true},{"question":"Anything else?","options":[]}]""";
    readonly FakeClaude claude = new();
    readonly ClaudeStreamJsonAdapter adapter;
    public ClaudeAskedTests() => adapter = new(new ClaudeClient(claude), Session);
    IQuestionSource Source => adapter;
    static Envelope Answer(Guid question, string payload) => Encoding.UTF8.GetBytes(payload) is var bytes ? Envelope.Create(new(1, Guid.NewGuid(), "acct", new("ls", AddressMode.Exact, Guid.NewGuid()), Guid.Empty, 1, 1,
        Verb.Answer, MessageClass.Normal, Schedule.NextTurn, "turn", 0, question, "application/json", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null),
        new(OriginKind.Person, "pc", null)) : null!;
    // A turn of ours is open and the runtime has asked: the turn, the one question now open, and what it asks.
    async Task<(string Turn, Guid Id, AskedQuestion Asked)> Open(string request)
    {
        var turn = await InATurn(adapter, claude);
        claude.Say(request);
        await claude.Handled();
        var id = Assert.Single((await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot.OpenQuestions);
        var asked = Source.Asked(id)!;
        Assert.Null(asked.Invalid());
        return (turn, id, asked);
    }
    static string Shape(AskedField f) => $"{f.Name}|{f.Title ?? "-"}|{f.Description ?? "-"}|{f.Type}|{f.AllowOther}|{string.Join(",", f.Options.Select(o => $"{o.Value}={o.Description}"))}";

    [Fact]
    public async Task A_form_is_asked_as_one_field_a_question_named_by_its_text_in_the_requests_order_and_an_answer_built_from_those_names_is_taken()
    {
        var (_, id, asked) = await Open(Ask(Several));
        Assert.Equal(("toolu_01", AskedKind.Form, "Which colour?\n\nWhich toppings?\n\nAnything else?", null), (asked.NativeId, asked.Kind, asked.Message, asked.Input));
        Assert.Equal<string>(["Which colour?|Colour|-|Choice|True|Red=Choose red,Blue=", "Which toppings?|-|-|Multi|False|Cheese=Cheese topping,Olives=Olives topping", "Anything else?|-|-|Text|False|"], asked.Fields.Select(Shape));
        // Exactly what a host would send from those fields: a value of its own for the choice, offered values for the multi, words for the text.
        var payload = "{" + string.Join(",", asked.Fields.Select(f => System.Text.Json.JsonSerializer.Serialize(f.Name) + ":" + (f.Type == AskedType.Multi
            ? "[" + string.Join(",", f.Options.Select(o => System.Text.Json.JsonSerializer.Serialize(o.Value))) + "]" : f.Type == AskedType.Choice ? "\"my own colour\"" : "\"no thanks\""))) + "}";
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(id, Answer(id, payload), default).WaitAsync(Within)).Outcome);
        Assert.EndsWith(""","answers":{"Which colour?":"my own colour","Which toppings?":["Cheese","Olives"],"Anything else?":"no thanks"}}}}}""", await claude.Next());
        Assert.Null(Source.Asked(id)); // claimed by an answer: no longer open
    }
    [Fact]
    public async Task One_question_is_its_own_message_and_a_form_whose_question_reads_decision_is_still_a_form_answered_as_a_form()
    {
        var (_, id, asked) = await Open(Ask("""[{"question":"decision","header":"H","options":[{"label":"Allow"},{"label":"Deny"},{"label":"Later"}],"multiSelect":false}]"""));
        Assert.Equal((AskedKind.Form, "decision", null, "decision|H|-|Choice|True|Allow=,Deny=,Later="), (asked.Kind, asked.Message, asked.Input, Shape(Assert.Single(asked.Fields))));
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(id, Answer(id, """{"decision":"Later"}"""), default).WaitAsync(Within)).Outcome);
        Assert.EndsWith("""multiSelect":false}],"answers":{"decision":"Later"}}}}}""", await claude.Next()); // an allow carrying answers, never a deny
    }
    [Theory]
    [InlineData("Allow", """{"behavior":"allow","updatedInput":{"file_path":"C:\\work\\note.txt","content":"hi"}}""")]
    [InlineData("Deny", """{"behavior":"deny","message":"The owner of this session did not allow this."}""")]
    public async Task A_permission_is_asked_as_an_approval_with_the_one_decision_field_and_its_input_as_written_and_is_answered_under_decision(string decision, string response)
    {
        var (_, id, asked) = await Open(CanUseWrite);
        Assert.Equal(("toolu_02", AskedKind.Approval, "Write: note.txt", """{"file_path":"C:\\work\\note.txt","content":"hi"}"""), (asked.NativeId, asked.Kind, asked.Message, asked.Input));
        var field = Assert.Single(asked.Fields);
        Assert.Equal((AskedQuestion.Decision, null, null, AskedType.Choice, false, "Allow,Deny"), (field.Name, field.Title, field.Description, field.Type, field.AllowOther, string.Join(",", field.Options.Select(o => o.Value))));
        // The question's text is not a key: refused, nothing written, still open and still asked the same.
        Assert.Equal("answer:not-the-questions-answers", (await adapter.AnswerAsync(id, Answer(id, $$"""{"Write: note.txt":"{{decision}}"}"""), default).WaitAsync(Within)).Reason);
        Assert.Equal((asked.Message, true), (Source.Asked(id)?.Message, await claude.Silent()));
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(id, Answer(id, $$"""{"{{field.Name}}":"{{decision}}"}"""), default).WaitAsync(Within)).Outcome);
        Assert.Equal("""{"type":"control_response","response":{"subtype":"success","request_id":"66666666-6666-4666-8666-666666666666","response":""" + response + "}}", await claude.Next());
        Assert.Null(Source.Asked(id));
    }
    [Theory]
    [InlineData("result")]
    [InlineData("withdrawn")]
    [InlineData("stream-closed")]
    public async Task Nothing_is_asked_for_a_question_that_closed_or_was_never_opened_or_whose_shape_would_not_be_valid(string how)
    {
        Assert.Null(Source.Asked(Guid.NewGuid()));
        var (turn, id, _) = await Open(Ask(Colour));
        // A request that could not be shown whole in the contract's shape (a tool call id that is only white space) is never open:
        // what is open can be asked, and what cannot is said as unopened (ClaudeReviewFixTests).
        claude.Say(Ask(Toppings, request: "44444444-4444-4444-8444-444444444444", tool: "  "));
        await claude.Handled();
        var now = (await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot;
        Assert.Equal((id, 1, true), (Assert.Single(now.OpenQuestions), now.Unshown, Source.Asked(id) is not null));
        if (how == "result") { claude.Result("success", [turn]); }
        if (how == "withdrawn") { claude.Say("""{"type":"control_cancel_request","request_id":"REQUEST"}""".Replace("REQUEST", Request)); }
        if (how == "stream-closed") { claude.Close(); }
        for (var i = 0; i < 1000 && adapter.Question(id) is not null; i++) { await Task.Delay(5); }
        Assert.Equal((null, null), (adapter.Question(id), Source.Asked(id)));
    }
}
