using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

// #9077 review: an answer to a Claude permission prompt the host holds is under session.answer's request memory, as a typed one is.
public sealed class HeldAnswerMemoryTests : IDisposable
{
    readonly Fixture f = new();

    public void Dispose() => f.Dispose();

    sealed class NoBridge : IAgentHaBridgeProbe { public string? Active() => null; }
    sealed class NoGuard : ITargetGuard { public string? Refuse(int processId) => null; }
    sealed class Untouched : IConsoleInjector
    {
        public int Calls;
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("a held answer is never typed");
        }
    }

    async Task<(ISessionAnswerer Answers, Untouched Injector, AnswerRequest Request, ISessionSource Source)> Start(string ledger)
    {
        var session = "6f1d4a7e-0b1c-4c55-9a51-3d0e4c1a2b77";
        var arguments = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            message = "Tea?",
            requestedSchema = new { properties = new Dictionary<string, object> { ["drink"] = new { type = "string", @enum = new[] { "tea", "coffee" } } } },
        });
        Fixture.Append(f.CopilotSession(session, 100), Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.ToolStart("q1", "ask_user", arguments, 3));
        f.Processes.Run(AgentKind.Copilot, 100);
        var source = f.Source();
        await source.RefreshAsync();
        var injector = new Untouched();
        var answers = new AnswerService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), injector,
            new AnswerOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, AttemptLedgerPath = ledger });
        var request = new AnswerRequest
        {
            Id = session, Question = "q1", Request = "0b7f3a52-9c1e-4d2a-8f61-5e4b3c2a1d90",
            Fields = new Dictionary<string, System.Text.Json.JsonElement> { ["drink"] = System.Text.Json.JsonSerializer.SerializeToElement("tea") },
        };
        return (answers, injector, request, source);
    }

    [Theory]
    [InlineData(AnswerOutcome.Delivered)]
    [InlineData(AnswerOutcome.Refused)]
    public async Task A_held_answers_outcome_is_given_again_to_its_request_once_listed_or_not_and_after_a_restart(AnswerOutcome first)
    {
        var ledger = Path.Combine(f.Root, "attempts.json");
        var (answers, injector, request, source) = await Start(ledger);
        await using var _ = source as IAsyncDisposable;
        var settled = 0;
        AnswerResult Settle(Guid key)
        {
            settled++;
            Assert.Equal(Guid.Parse(request.Request), key);
            return settled == 1 ? new(first, first == AnswerOutcome.Refused ? "agent-ha-bridge is running" : null) : new(AnswerOutcome.Delivered);
        }

        Assert.Equal(first, (await answers.HeldAsync(request, "phone", Settle)).Outcome);
        // Still listed (G5 since cleared, or a lost response): the request's own outcome, and nothing settled again.
        Assert.Equal(first, (await answers.HeldAsync(request, "phone", Settle)).Outcome);
        // No longer listed: the ordinary answerer gives the same request its outcome and types nothing.
        Assert.Equal(first, (await answers.AnswerAsync(request, sender: "phone")).Outcome);
        Assert.Equal(1, settled);
        Assert.Equal(0, injector.Calls);

        ISessionAnswerer restarted = new AnswerService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), injector,
            new AnswerOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, AttemptLedgerPath = ledger });
        Assert.Equal(first, (await restarted.HeldAsync(request, "phone", Settle)).Outcome);
        Assert.Equal(1, settled);
    }

    [Theory]
    [InlineData("7")]
    [InlineData("0b7f3a529c1e4d2a8f615e4b3c2a1d90")]
    [InlineData("{0b7f3a52-9c1e-4d2a-8f61-5e4b3c2a1d90}")]
    [InlineData("")]
    public async Task A_held_answer_under_a_request_that_is_not_a_canonical_UUID_is_refused_and_settles_nothing(string id)
    {
        var (answers, _, request, source) = await Start(Path.Combine(f.Root, "attempts.json"));
        await using var _ = source as IAsyncDisposable;
        var settled = 0;

        var result = await answers.HeldAsync(request with { Request = id }, "phone", _ => { settled++; return new(AnswerOutcome.Delivered); });

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Equal("request must be a UUID", result.Reason);
        Assert.Equal(0, settled);
    }
}