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
        Assert.Equal(2, owningNothing.Item4); // once on entry, once more as delivery starts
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

    // #8104 review (r5083764121): a reply whose caller's authority lapsed (a lane send that found the session inbox-owned only after its
    // last check) is not handed to the inbox, which takes a sender-less reply for a person's and so urgent.
    [Fact]
    public async Task An_inbox_owned_sessions_reply_no_longer_current_is_not_handed_to_the_inbox()
    {
        var session = Guid.NewGuid().ToString();
        f.CopilotSession(session, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var routed = new List<ReplyRequest>();
        var replies = new ReplyService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), new Untouched(),
            new ReplyOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, PreRead = false, InputOwnership = new Owners(session),
                InboxReply = (r, _, _) => { routed.Add(r); return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered)); } });
        var request = new ReplyRequest { Id = session, Request = Guid.NewGuid().ToString(), Text = "hello", StillCurrent = () => false };

        Assert.Equal(AnswerOutcome.Stale, (await replies.ReplyAsync(request, "phone")).Outcome);
        Assert.Empty(routed);
    }

    sealed class Converted : IInputOwnership { public bool Inbox; public bool InboxOwns(string sessionId) => Inbox; }

    // A session that converts to headless after the reply is checked, before its delivery runs, is never typed into (#8082 review).
    sealed class ConvertsAfterFirstAsk : IInputOwnership { int asks; public bool InboxOwns(string sessionId) => ++asks > 1; }

    [Fact]
    public async Task A_session_converted_to_headless_before_delivery_runs_is_not_typed_into()
    {
        var session = "11111111-1111-4111-8111-111111111111";
        Fixture.Append(f.CopilotSession(session, 100), Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var injector = new Recording();
        var replies = new ReplyService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), injector,
            new ReplyOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, PreRead = false, InputOwnership = new ConvertsAfterFirstAsk(),
                ConfirmTimeout = TimeSpan.FromMilliseconds(200), PollInterval = TimeSpan.FromMilliseconds(10) });

        var result = await replies.ReplyAsync(new ReplyRequest { Id = session, Request = Guid.NewGuid().ToString(), Text = "hello" });

        Assert.Equal((AnswerOutcome.Refused, IInputOwnership.ConsoleRetired), (result.Outcome, result.Reason));
        Assert.Equal(0, injector.Calls);
    }

    // #7953 P3: a console reply whose answer was lost is retried with its UUID after the session converted to headless; the retry gets the
    // console's outcome and never reaches the inbox, so it is not delivered twice.
    [Fact]
    public async Task A_console_reply_retried_after_the_conversion_to_headless_is_answered_from_the_console_and_not_delivered_again()
    {
        var session = "11111111-1111-4111-8111-111111111111";
        Fixture.Append(f.CopilotSession(session, 100), Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var (injector, ownership, routed) = (new Recording(), new Converted(), new List<ReplyRequest>());
        var replies = new ReplyService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), injector,
            new ReplyOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, PreRead = false, InputOwnership = ownership,
                ConfirmTimeout = TimeSpan.FromMilliseconds(200), PollInterval = TimeSpan.FromMilliseconds(10),
                InboxReply = (r, _, _) => { routed.Add(r); return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered)); } });
        var request = new ReplyRequest { Id = session, Request = Guid.NewGuid().ToString(), Text = "hello" };
        var first = await replies.ReplyAsync(request);
        Assert.Equal(1, injector.Calls);

        ownership.Inbox = true;
        var retried = await replies.ReplyAsync(request);

        Assert.Equal((first.Outcome, first.Reason), (retried.Outcome, retried.Reason));
        Assert.Empty(routed);
        Assert.Equal(1, injector.Calls);
        var fresh = await replies.ReplyAsync(request with { Request = Guid.NewGuid().ToString() });
        Assert.Equal((AnswerOutcome.Delivered, 1), (fresh.Outcome, routed.Count)); // a new request still goes to the inbox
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

    // Conditions C2 and C3: a permission prompt answered through an inbox is checked before anything is admitted. A caller the host cannot
    // name is refused as no person, before the route's own refusal of approvals; from a named sender it still meets that refusal, and the
    // audit is never prepared nor the route called. A form from an unnamed caller is unchanged (D4).
    [Theory]
    [InlineData(null, "approve", AnswerService.AnswerRequiresPerson)]
    [InlineData(null, "deny", AnswerService.AnswerRequiresPerson)]
    [InlineData("untraced:local-3", "approve", AnswerService.AnswerRequiresPerson)]
    [InlineData("untraced:local-3", "deny", AnswerService.AnswerRequiresPerson)]
    [InlineData(AnswerService.HomeAssistantSender, "approve", AnswerService.HomeAssistantRefused)]
    [InlineData(AnswerService.HomeAssistantSender, "deny", AnswerService.HomeAssistantRefused)]
    public async Task An_inbox_owned_sessions_approval_is_refused_before_the_route_and_one_from_an_unnamed_caller_as_no_person(string? sender, string decision, string reason)
    {
        var session = Guid.NewGuid().ToString();
        Fixture.Append(f.CopilotSession(session, 100), Copilot.User("go", 1), Copilot.TurnStart(2),
            Copilot.ToolStart("c1", "powershell", new { command = "Get-Date" }, 3), Copilot.Permission("r1", "c1", Copilot.Prompts["commands"], 4));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var question = source.Get(session)!.Question!;
        Assert.Equal(QuestionKind.Approval, question.Kind);
        var routed = 0;
        var prepared = 0;
        var injector = new Untouched();
        var answers = new AnswerService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), injector,
            new AnswerOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, CopilotRemoteApproval = true, InputOwnership = new Owners(session),
                InboxAnswer = (_, _, _) => { routed++; return Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)); } });
        var request = new AnswerRequest
        {
            Id = session, Question = question.Id, Request = Guid.NewGuid().ToString(),
            Fields = new Dictionary<string, System.Text.Json.JsonElement> { ["decision"] = System.Text.Json.JsonSerializer.SerializeToElement(decision) },
        };

        var result = await answers.AnswerAuditedAsync(request, (_, _, _) => { prepared++; return _ => { }; }, sender: sender);

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.StartsWith(reason, result.Reason);
        Assert.Equal(0, routed);
        Assert.Equal(0, prepared);
        Assert.Equal(0, injector.Calls);
    }

    // N7c1 (#9730): a person's approval of an inbox-owned Copilot session goes to the inbox route, audited, unless answering is blocked
    // (platform, or the read-only probe) or remote approval is off: each fails closed, nothing prepared nor routed.
    [Theory]
    [InlineData("approve", "routed", null)]
    [InlineData("deny", "routed", null)]
    [InlineData("approve", "unsupported-platform", "not supported on this platform")]
    [InlineData("deny", "unsupported-platform", "not supported on this platform")]
    [InlineData("approve", "remote-approval-off", "inbox:approval-off")]
    [InlineData("deny", "remote-approval-off", "inbox:approval-off")]
    [InlineData("approve", "no-tool-call", "inbox:approval-unaddressable")]
    [InlineData("deny", "no-tool-call", "inbox:approval-unaddressable")]
    public async Task An_inbox_owned_sessions_approval_from_a_person_goes_to_the_route_only_when_remote_approval_is_on(string decision, string how, string? reason)
    {
        var session = Guid.NewGuid().ToString();
        Fixture.Append(f.CopilotSession(session, 100), Copilot.User("go", 1), Copilot.TurnStart(2),
            Copilot.ToolStart("c1", "powershell", new { command = "Get-Date" }, 3), Copilot.Permission("r1", how == "no-tool-call" ? "" : "c1", Copilot.Prompts["commands"], 4));
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var question = source.Get(session)!.Question!;
        Assert.Equal(how == "no-tool-call" ? null : "c1", question.ToolCall is "" ? null : question.ToolCall);
        // The tool call is the host's alone: never serialized, so a question or answer that crossed the wire (or a restart) carries none.
        var wire = System.Text.Json.JsonSerializer.Deserialize<Question>(System.Text.Json.JsonSerializer.Serialize(question))!;
        Assert.Null(wire.ToolCall);
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<AnswerRequest>("""{"Id":"s","Question":"q","Request":"r","ToolCall":"c1","toolCall":"c1"}""")!.ToolCall);
        var routed = new List<AnswerRequest>();
        var prepared = 0;
        var injector = new Untouched();
        var answers = new AnswerService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), injector,
            new AnswerOptions { CopilotHome = f.CopilotHome, PlatformSupported = how != "unsupported-platform", CopilotRemoteApproval = how != "remote-approval-off",
                InputOwnership = new Owners(session),
                InboxAnswer = (r, _, _) => { routed.Add(r); return Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)); } });
        var request = new AnswerRequest
        {
            Id = session, Question = question.Id, Request = Guid.NewGuid().ToString(),
            Fields = new Dictionary<string, System.Text.Json.JsonElement> { ["decision"] = System.Text.Json.JsonSerializer.SerializeToElement(decision) },
        };

        var result = await answers.AnswerAuditedAsync(request, (_, _, _) => { prepared++; return _ => { }; }, sender: "phone");

        Assert.Equal(0, injector.Calls);
        if (reason is null)
        {
            Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
            Assert.Equal(request with { ToolCall = "c1" }, Assert.Single(routed));
            Assert.Equal(1, prepared);
            return;
        }
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Contains(reason, result.Reason);
        Assert.Empty(routed);
        Assert.Equal(0, prepared);
    }

    [Fact]
    public async Task An_inbox_owned_sessions_form_answer_from_an_unnamed_caller_still_goes_to_the_route()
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
        var routed = 0;
        var answers = new AnswerService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), new Untouched(),
            new AnswerOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, InputOwnership = new Owners(session),
                InboxAnswer = (_, _, _) => { routed++; return Task.FromResult(new AnswerResult(AnswerOutcome.Delivered)); } });
        var request = new AnswerRequest
        {
            Id = session, Question = "q1", Request = Guid.NewGuid().ToString(),
            Fields = new Dictionary<string, System.Text.Json.JsonElement> { ["drink"] = System.Text.Json.JsonSerializer.SerializeToElement("tea") },
        };

        Assert.Equal(AnswerOutcome.Delivered, (await answers.AnswerAsync(request, sender: null)).Outcome);
        Assert.Equal(1, routed);
    }

    // C3: from a person, Deny always passes these checks; Allow only for a call shown whole, as a typed approval is held.
    [Theory]
    [InlineData("deny", "plain", null)]
    [InlineData("approve", "plain", null)]
    [InlineData("maybe", "plain", "decision approve or deny")]
    [InlineData("deny", "at-machine", "only be answered at the machine")]
    [InlineData("approve", "at-machine", "only be answered at the machine")]
    [InlineData("approve", "truncated", "only be approved at the machine")]
    [InlineData("deny", "truncated", null)]
    [InlineData("approve", "escaped-unconfirmed", "confirm")]
    [InlineData("deny", "escaped-unconfirmed", null)]
    [InlineData("approve", "escaped-confirmed", null)]
    [InlineData("approve", "escaped-changed", AnswerService.Changed)]
    public void An_inbox_approval_from_a_person_is_allowed_only_when_it_was_shown_whole(string decision, string question, string? reason)
    {
        var asked = new Question
        {
            Id = "r1", Kind = QuestionKind.Approval, Message = "Run Get-Date?", AskedAt = DateTimeOffset.UnixEpoch,
            AnswerAtMachine = question == "at-machine" ? true : null,
            Truncated = question == "truncated" ? true : null,
            Escaped = question.StartsWith("escaped", StringComparison.Ordinal) ? new EscapedText { Shown = "", Marks = [], Approve = EscapedApproval.Confirm } : null,
        };
        var request = new AnswerRequest
        {
            Id = "s", Question = "r1", Request = Guid.NewGuid().ToString(),
            Fields = new Dictionary<string, System.Text.Json.JsonElement> { ["decision"] = System.Text.Json.JsonSerializer.SerializeToElement(decision) },
        };
        IEscapedConfirmation? confirmed = question switch
        {
            "escaped-confirmed" => new Confirmation(null),
            "escaped-changed" => new Confirmation(AnswerService.Changed),
            _ => null,
        };

        var refusal = AnswerService.InboxApprovalRefusal(asked, request, "phone", confirmed);

        if (reason is null) { Assert.Null(refusal); } else { Assert.Contains(reason, refusal); }
    }

    sealed class Confirmation(string? check) : IEscapedConfirmation
    {
        public string? Check(Question question) => check;
    }
}
