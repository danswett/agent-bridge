using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

// r-0 (console-input-retirement.md): a session the shared gate names as inbox-owned never takes console input; any other is unchanged.
public sealed class ReplyInputOwnershipTests : IDisposable
{
    readonly Fixture f = new();

    public void Dispose() => f.Dispose();

    sealed class Owners(params string[] inbox) : IInputOwnership
    {
        public readonly List<string> Asked = [];
        public bool InboxOwns(string sessionId) { Asked.Add(sessionId); return inbox.Contains(sessionId); }
    }

    sealed class NoBridge : IAgentHaBridgeProbe { public string? Active() => null; }
    sealed class NoGuard : ITargetGuard { public string? Refuse(int processId) => null; }
    sealed class Untouched : IConsoleInjector
    {
        public int Calls;
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("an inbox-owned session must never be typed into");
        }
    }

    sealed class Recording : IConsoleInjector
    {
        public int Calls;
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        { Calls++; return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "")); }
        // An idle Copilot with an empty input box, so the reply really reaches typing.
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) => Task.FromResult(new ConsoleScreen(
            ["\u257B" + new string('\u2584', 95), "\u2503 ", "\u2579" + new string('\u2580', 95), "Interactive \u00B7 / commands \u00B7 ? help", .. Enumerable.Repeat("", 26)], null));
    }

    // No outcome change: with no ownership seam (production today, null) or one that owns nothing, every reply takes the same path and
    // ends the same way; only an inbox-owned session is refused (above). Each run gets a fresh fixture so one cannot shape the other.
    [Theory]
    [InlineData("running")]
    [InlineData("unknown")]
    [InlineData("ended")]
    public async Task A_null_seam_or_one_owning_nothing_leaves_the_reply_outcome_unchanged(string scenario)
    {
        async Task<(AnswerOutcome, string?, int, int)> Reply(IInputOwnership? ownership)
        {
            using var fixture = new Fixture();
            var session = "11111111-1111-4111-8111-111111111111";
            if (scenario != "unknown") { Fixture.Append(fixture.CopilotSession(session, 100), Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3)); }
            if (scenario == "running") { fixture.Processes.Run(AgentKind.Copilot, 100); }
            await using var source = fixture.Source();
            await source.RefreshAsync();
            var injector = new Recording();
            var replies = new ReplyService(new DeliveryGate(), source, fixture.Processes, new NoBridge(), new NoGuard(), injector,
                new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, InputOwnership = ownership,
                    ConfirmTimeout = TimeSpan.FromMilliseconds(200), PollInterval = TimeSpan.FromMilliseconds(10) });
            var result = await replies.ReplyAsync(new ReplyRequest { Id = session, Request = "22222222-2222-4222-8222-222222222222", Text = "hello" });
            return (result.Outcome, result.Reason, injector.Calls, (ownership as Owners)?.Asked.Count ?? 0);
        }

        var unchanged = await Reply(null);
        var owningNothing = await Reply(new Owners());
        Assert.Equal((unchanged.Item1, unchanged.Item2, unchanged.Item3), (owningNothing.Item1, owningNothing.Item2, owningNothing.Item3));
        Assert.Equal(1, owningNothing.Item4);
        Assert.Equal(scenario == "running" ? 1 : 0, unchanged.Item3); // the running case really reaches typing
    }

    [Fact]
    public async Task An_inbox_owned_session_is_refused_console_retired_before_anything_is_typed_or_remembered()
    {
        var session = Guid.NewGuid().ToString();
        f.CopilotSession(session, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var (injector, owners) = (new Untouched(), new Owners(session));
        var replies = new ReplyService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), injector,
            new ReplyOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, PreRead = false, InputOwnership = owners });
        var request = new ReplyRequest { Id = session, Request = Guid.NewGuid().ToString(), Text = "hello" };

        var result = await replies.ReplyAsync(request);

        Assert.Equal((AnswerOutcome.Refused, IInputOwnership.ConsoleRetired), (result.Outcome, result.Reason));
        Assert.Equal((0, session), (injector.Calls, Assert.Single(owners.Asked)));
        Assert.Equal(result, await replies.ReplyAsync(request)); // asked again, the gate answers again: nothing remembered from the console path
        Assert.Equal(0, injector.Calls);
    }

    [Fact]
    public async Task An_inbox_owned_sessions_reply_goes_whole_to_the_inbox_route_and_nothing_is_typed()
    {
        var session = Guid.NewGuid().ToString();
        f.CopilotSession(session, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var routed = new List<(ReplyRequest, string?)>();
        var injector = new Untouched();
        var replies = new ReplyService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), injector,
            new ReplyOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, PreRead = false, InputOwnership = new Owners(session),
                InboxReply = (r, peer, _) => { routed.Add((r, peer)); return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered)); } });
        var request = new ReplyRequest { Id = session, Request = Guid.NewGuid().ToString(), Text = "hello" };

        Assert.Equal(AnswerOutcome.Delivered, (await replies.ReplyAsync(request, "phone")).Outcome);
        Assert.Equal((request, "phone"), Assert.Single(routed));
        Assert.Equal(0, injector.Calls);
    }

    // headless ask_user Q3: an inbox-owned session's form answer goes whole to the inbox route, checked against the question it shows; one it
    // no longer shows is stale and goes nowhere, unless the inbox already admitted that request (a retry: its retained outcome); without the
    // route it is refused. Nothing is typed.
    [Theory]
    [InlineData("routed", AnswerOutcome.Delivered)]
    [InlineData("stale", AnswerOutcome.Stale)]
    [InlineData("not-a-field", AnswerOutcome.Refused)]
    [InlineData("no-route", AnswerOutcome.Refused)]
    [InlineData("retry", AnswerOutcome.Delivered)]
    public async Task An_inbox_owned_sessions_form_answer_goes_to_the_inbox_route_and_nothing_is_typed(string how, AnswerOutcome outcome)
    {
        var session = Guid.NewGuid().ToString();
        var arguments = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            message = "Tea?",
            requestedSchema = new { properties = new Dictionary<string, object> { ["drink"] = new { type = "string", @enum = new[] { "tea", "coffee" } } } },
        });
        Fixture.Append(f.CopilotSession(session, 100), Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.ToolStart("q1", "ask_user", arguments, 3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var routed = new List<(AnswerRequest, string?)>();
        var injector = new Untouched();
        var answers = new AnswerService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), injector,
            new AnswerOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, InputOwnership = new Owners(session),
                InboxAnswer = how == "no-route" ? null : (r, peer, _) => { routed.Add((r, peer)); return Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)); },
                InboxAnswered = (r, peer) => how == "retry" && peer == "phone" ? new AnswerResult(AnswerOutcome.Delivered) : null });
        var request = new AnswerRequest
        {
            Id = session, Question = how is "stale" or "retry" ? "q0" : "q1", Request = Guid.NewGuid().ToString(),
            Fields = new Dictionary<string, System.Text.Json.JsonElement> { [how == "not-a-field" ? "colour" : "drink"] = System.Text.Json.JsonSerializer.SerializeToElement("tea") },
        };

        var result = await answers.AnswerAsync(request, sender: "phone");

        Assert.Equal(outcome, result.Outcome);
        if (how == "no-route") { Assert.Equal(IInputOwnership.ConsoleRetired, result.Reason); }
        if (how == "routed") { Assert.Equal((request, "phone"), Assert.Single(routed)); } else { Assert.Empty(routed); }
        Assert.Equal(0, injector.Calls);
    }

    // R5 (P6b3): a headless Claude session's question (its keeper's, KeeperQuestion) is answered through the inbox: a form, or a permission
    // held to the same gates a typed approval is (its Input shown, an escaped one confirmed); Deny always goes. A Copilot permission is still
    // not routed. Nothing is typed.
    [Theory]
    [InlineData("approve", AnswerOutcome.Delivered)]
    [InlineData("deny", AnswerOutcome.Delivered)]
    [InlineData("form", AnswerOutcome.Delivered)]
    [InlineData("input-not-shown", AnswerOutcome.Refused)]
    [InlineData("escaped-unconfirmed", AnswerOutcome.Refused)]
    [InlineData("escaped-deny", AnswerOutcome.Delivered)]
    [InlineData("copilot-permission", AnswerOutcome.Refused)]
    public async Task A_headless_claude_sessions_question_goes_to_the_inbox_route_under_the_gates_a_typed_one_has(string how, AnswerOutcome outcome)
    {
        var session = Guid.NewGuid().ToString();
        var copilot = how == "copilot-permission";
        if (copilot)
        {
            Fixture.Append(f.CopilotSession(session, 100), Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Permission("r1", "c1", Copilot.Prompts["commands"], 3));
            f.Processes.Run(AgentKind.Copilot, 100);
        }
        else
        {
            var transcript = f.ClaudeTranscript(session);
            f.ClaudeRegistration(session, 100, transcript);
            Fixture.Append(transcript, Claude.User("go", 1));
            f.Processes.Run(AgentKind.Claude, 100);
        }
        var id = Guid.NewGuid().ToString("D");
        var escaped = how.StartsWith("escaped", StringComparison.Ordinal);
        var asked = how == "form"
            ? new Question
            {
                Id = id, Kind = QuestionKind.Form, Message = "Which?", AskedAt = DateTimeOffset.UtcNow,
                Fields = [new Field { Name = "Pick", Type = FieldType.Choice, Options = [new("a"), new("b")], Required = true }],
            }
            : AgentBridge.Host.Core.Parsing.QuestionMapper.Approval(id, escaped ? "Allow **Bash** `rm\u202Ex`?" : "Allow **Bash**?", DateTimeOffset.UtcNow)
                with { Input = escaped ? null : "ls -la" };
        await using var source = f.Source();
        source.KeeperQuestion = s => s == session ? asked : null;
        await source.RefreshAsync();
        await source.KeeperQuestionChangedAsync(session);
        var routed = new List<AnswerRequest>();
        var injector = new Untouched();
        var answers = new AnswerService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), injector,
            new AnswerOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, InputOwnership = new Owners(session),
                InboxAnswer = (r, _, _) => { routed.Add(r); return Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)); } });
        var (field, value) = how switch { "form" => ("Pick", "b"), "deny" or "escaped-deny" => ("decision", "deny"), _ => ("decision", "approve") };
        var request = new AnswerRequest
        {
            Id = session, Question = copilot ? (source.Get(session)?.Question?.Id ?? id) : id, Request = Guid.NewGuid().ToString(),
            Fields = new Dictionary<string, System.Text.Json.JsonElement> { [field] = System.Text.Json.JsonSerializer.SerializeToElement(value) },
            InputShown = how is "approve" ? QuestionInputs.Shown("ls -la") : null,
        };

        var result = await answers.AnswerAsync(request, sender: "phone");

        Assert.Equal(outcome, result.Outcome);
        if (!copilot) { Assert.Equal(asked, source.Get(session)!.Question); } else { Assert.StartsWith("inbox:answer-unsupported", result.Reason); }
        Assert.Equal(outcome == AnswerOutcome.Delivered ? [request] : [], routed);
        Assert.Equal(0, injector.Calls);
    }
}