using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Adapters.Claude;
using AgentBridge.Inbox.Contract;
using Xunit;
using static ClaudeClientTests;

// Questions (C3) against the in-memory peer: the capture's can_use_tool requests are opened, shown and closed. Never a live runtime.
public sealed class ClaudeQuestionTests
{
    internal const string Colour = """[{"question":"Which colour?","header":"Colour","options":[{"label":"Red","description":"Choose red"},{"label":"Blue","description":"Choose blue"}],"multiSelect":false}]""";
    internal const string Toppings = """[{"question":"Which toppings?","header":"Toppings","options":[{"label":"Cheese","description":"Cheese topping"},{"label":"Olives","description":"Olives topping"},{"label":"Basil","description":"Basil topping"}],"multiSelect":true}]""";
    // The can_use_tool request as captured for AskUserQuestion, with these questions.
    internal static string Ask(string questions, string request = "33333333-3333-4333-8333-333333333333", string tool = "toolu_01", string name = "AskUserQuestion") =>
        """{"type":"control_request","request_id":"REQUEST","request":{"subtype":"can_use_tool","tool_name":"NAME","display_name":"NAME","input":{"questions":QUESTIONS},"tool_use_id":"TOOL","requires_user_interaction":true}}"""
            .Replace("REQUEST", request).Replace("NAME", name).Replace("QUESTIONS", questions).Replace("TOOL", tool);
    readonly FakeClaude claude = new();
    readonly ClaudeStreamJsonAdapter adapter;
    public ClaudeQuestionTests() => adapter = new(new ClaudeClient(claude), Session);
    // Negotiated, with one message of ours sent, named queued and started: its turn is open, and its id is the message's uuid.
    Task<string> InATurn(string text = "ask") => InATurn(adapter, claude, text);
    internal static async Task<string> InATurn(ClaudeStreamJsonAdapter adapter, FakeClaude claude, string text = "ask")
    {
        if (claude.Written.Count == 0) { var negotiate = adapter.NegotiateAsync(default); claude.Answer(await claude.Next()); await negotiate.WaitAsync(Within); }
        var bytes = Encoding.UTF8.GetBytes(text);
        var env = Envelope.Create(new(1, Guid.NewGuid(), "acct", new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append, MessageClass.Normal, Schedule.NextTurn, null, null, null,
            "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null));
        var (admission, uuid) = (adapter.SendAsync(env, default), env.Fields.OperationId.ToString("D"));
        await claude.Next();
        claude.Lifecycle(uuid, "queued");
        await admission.WaitAsync(Within);
        claude.Lifecycle(uuid, "started");
        await claude.Handled();
        return uuid;
    }
    async Task<Guid[]> Open() { await claude.Handled(); return [.. (await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot.OpenQuestions]; }
    Task<List<(string Kind, Guid? Question)>> Events(int skip, int count) => adapter.SubscribeAsync(skip, default).Take(count).Select(e => (e.Kind, e.QuestionId)).ToListAsync().AsTask().WaitAsync(Within);

    [Fact]
    public async Task An_ask_user_question_request_opens_one_question_bound_to_its_turn_showing_what_it_asks_and_nothing_is_written()
    {
        var turn = await InATurn();
        claude.Say(Ask(Colour));
        claude.Say(Ask(Colour)); // the same request again is the same question, not another
        var id = Assert.Single(await Open());
        var q = adapter.Question(id)!;
        Assert.Equal((id, "33333333-3333-4333-8333-333333333333", "toolu_01", "AskUserQuestion", 1), (q.Id, q.RequestId, q.ToolUseId, q.Tool, q.Questions.Count));
        Assert.Equal(("Which colour?", "Colour", false), (q.Questions[0].Text, q.Questions[0].Header, q.Questions[0].MultiSelect));
        Assert.Equal<ClaudeOption>([new("Red", "Choose red"), new("Blue", "Choose blue")], q.Questions[0].Options);
        var opened = await adapter.SubscribeAsync(3, default).FirstAsync().AsTask().WaitAsync(Within);
        Assert.Equal(("question", turn, id, true), (opened.Kind, opened.TurnId, opened.QuestionId, !adapter.SubscribeAsync(4, default).FirstAsync().AsTask().IsCompleted));
        // Shown, and never answered without a person: nothing is written on the adapter's own account.
        var caps = (await adapter.NegotiateAsync(default).WaitAsync(Within)).Capabilities;
        Assert.Equal((new(Support.Qualified, "claude:can-use-tool-response"), new(Support.Qualified, "claude:can-use-tool-response"), new(Support.Qualified, "claude:tool-result-permission-decision")),
            (caps.Declared[Cap.Questions], caps.Declared[Cap.Answer], caps.Declared[Cap.AnswerResolution]));
        Assert.True(await claude.Silent() && claude.Written.Count == 2);
    }
    [Fact]
    public async Task Each_request_in_a_turn_is_its_own_question_and_a_question_taking_several_answers_says_so()
    {
        await InATurn();
        claude.Say(Ask(Colour));
        claude.Say(Ask(Toppings, request: "44444444-4444-4444-8444-444444444444", tool: "toolu_02"));
        var open = await Open();
        Assert.Equal(2, open.Length);
        var toppings = open.Select(adapter.Question).Single(q => q!.RequestId == "44444444-4444-4444-8444-444444444444")!;
        Assert.Equal((true, 3, "toolu_02"), (toppings.Questions[0].MultiSelect, toppings.Questions[0].Options.Count, toppings.ToolUseId));
        // Withdrawing a request this adapter never opened changes nothing; withdrawing one closes that one only.
        claude.Say("""{"type":"control_cancel_request","request_id":"99999999-9999-4999-8999-999999999999"}""");
        Assert.Equal(2, (await Open()).Length);
        claude.Say("""{"type":"control_cancel_request","request_id":"44444444-4444-4444-8444-444444444444"}""");
        Assert.Equal((open.Single(id => id != toppings.Id), null), (Assert.Single(await Open()), adapter.Question(toppings.Id)));
        Assert.Equal(("question-closed", toppings.Id), (await Events(5, 1))[0]);
    }
    // Each row leads with its own short name: xunit cuts long strings to 50 characters, and rows sharing a display name can't be retried (#9655).
    [Theory]
    [InlineData("none", """[]""")]
    [InlineData("not-a-list", """{"question":"Which colour?"}""")]
    [InlineData("empty-text", """[{"question":"","options":[]}]""")]
    [InlineData("no-text", """[{"header":"Colour","options":[]}]""")]
    [InlineData("same-text", """[{"question":"Same?","options":[]},{"question":"Same?","options":[]}]""")]
    [InlineData("options-not-a-list", """[{"question":"Which colour?","options":"Red"}]""")]
    [InlineData("no-options", """[{"question":"Which colour?"}]""")]
    [InlineData("option-without-label", """[{"question":"Which colour?","options":[{"label":"Red"},{"description":"no label"}]}]""")]
    [InlineData("empty-label", """[{"question":"Which colour?","options":[{"label":""}]}]""")]
    [InlineData("multi-select-not-bool", """[{"question":"Which colour?","options":[{"label":"Red"}],"multiSelect":"yes"}]""")]
    [InlineData("multi-select-no-options", """[{"question":"Which toppings?","options":[],"multiSelect":true}]""")]
    [InlineData("not-an-object", """[{"question":"Which colour?","options":[{"label":"Red"}]},7]""")]
    public async Task A_request_that_cannot_be_shown_whole_opens_nothing_and_is_left_unanswered(string why, string questions)
    {
        _ = why;
        await InATurn();
        claude.Say(Ask(questions));
        Assert.Empty(await Open());
        Assert.True(await claude.Silent());
    }
    [Fact]
    public async Task A_request_without_its_tool_call_or_input_or_outside_a_turn_of_ours_opens_nothing_and_any_other_tools_request_is_a_permission_question()
    {
        var negotiate = adapter.NegotiateAsync(default);
        claude.Answer(await claude.Next());
        await negotiate.WaitAsync(Within);
        claude.Say(Ask(Colour)); // no turn of ours is open: nothing here could ever close it
        Assert.Empty(await Open());
        await InATurn();
        claude.Say(Ask(Colour, tool: ""));
        claude.Say(Ask(Colour).Replace("can_use_tool", "can_use_tool_v2"));
        claude.Say(Ask(Colour, name: ""));
        claude.Say(CanUseWrite.Replace("""{"file_path":"C:\\work\\note.txt","content":"hi"}""", "\"note.txt\"")); // no input to give back in an allow
        Assert.Empty(await Open());
        claude.Say(Ask("""[{"question":"A free one?","options":[]}]"""));
        Assert.Empty(adapter.Question(Assert.Single(await Open()))!.Questions[0].Options); // a question offering no options is still whole
        // A tool permission, as captured: one question, Allow or Deny, saying the tool and the runtime's own description of the call and
        // nothing else of its input. A tool with no display name or description is shown by its name.
        claude.Say(CanUseWrite);
        claude.Say(Ask(Colour, request: "77777777-7777-4777-8777-777777777777", name: "Bash").Replace("\"display_name\":\"Bash\",", ""));
        var asked = (await Open()).Select(adapter.Question).Where(q => q!.Tool != "AskUserQuestion").OrderBy(q => q!.Tool).ToList();
        Assert.Equal([("Bash", "Bash", "toolu_01"), ("Write", "Write: note.txt", "toolu_02")], asked.Select(q => (q!.Tool, q.Questions.Single().Text, q.ToolUseId)));
        Assert.All(asked, q => Assert.Equal(("Allow,Deny", "Permission", false), (string.Join(",", q!.Questions[0].Options.Select(o => o.Label)), q.Questions[0].Header, q.Questions[0].MultiSelect)));
        // What an Allow would let run goes with the question, exactly as the runtime wrote it, for whatever shows it to a person;
        // a question the model asks carries no such thing.
        Assert.Equal("""{"file_path":"C:\\work\\note.txt","content":"hi"}""", asked.Single(q => q!.Tool == "Write")!.Input);
        Assert.Null((await Open()).Select(adapter.Question).Single(q => q!.Tool == "AskUserQuestion")!.Input);
        Assert.True(await claude.Silent() && claude.Written.Count == 2); // initialize and the one message: no request was answered
    }
    [Theory]
    [InlineData("result")]
    [InlineData("cancelled")]
    [InlineData("withdrawn")]
    [InlineData("stream-closed")]
    [InlineData("no-msg-lifecycle")]
    [InlineData("write-failed")]
    public async Task A_question_closes_when_its_turn_ends_or_it_is_withdrawn_or_the_adapter_goes_down_and_the_same_request_never_reopens_it(string how)
    {
        var turn = await InATurn();
        claude.Say(Ask(Colour));
        var id = Assert.Single(await Open());
        if (how == "result") { claude.Result("success", [turn]); }
        if (how == "cancelled") { claude.Lifecycle(turn, "cancelled"); }
        if (how == "withdrawn") { claude.Say("""{"type":"control_cancel_request","request_id":"33333333-3333-4333-8333-333333333333"}"""); }
        if (how == "stream-closed") { claude.Close(); }
        if (how == "no-msg-lifecycle") { claude.TurnInit(capabilities: "[]"); }
        if (how == "write-failed") { claude.FailWrites = true; await adapter.SendAsync(Envelope.Create(new(1, Guid.NewGuid(), "acct", new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1,
            Verb.Append, MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", 0, Convert.ToHexString(SHA256.HashData([])), Array.Empty<byte>(), DateTimeOffset.UtcNow, null, "corr", null, null),
            new(OriginKind.Person, "pc", null)), default).WaitAsync(Within); }
        Assert.Contains(("question-closed", id), await Events(4, how is "withdrawn" ? 1 : 2));
        Assert.Equal((null, 0), (adapter.Question(id), how == "stream-closed" ? 0 : (await Open()).Length));
        // The same request id again in that turn opens nothing. In a later turn it is another request, and so another question.
        if (how == "withdrawn") { claude.Say(Ask(Colour)); Assert.Empty(await Open()); }
        if (how is "cancelled" or "result") { await InATurn("again"); claude.Say(Ask(Colour)); Assert.NotEqual(id, Assert.Single(await Open())); }
    }
}
