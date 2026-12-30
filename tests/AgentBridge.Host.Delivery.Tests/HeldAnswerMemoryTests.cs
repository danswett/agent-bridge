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

    async Task<(ISessionAnswerer Answers, Untouched Injector, AnswerRequest Request, ISessionSource Source)> Start(string ledger, DeliveryGate? gate = null)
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
        var answers = new AnswerService(gate ?? new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), injector,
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

    // #9077 review: the decision is admitted to the ledger before the broker is given it, so a verdict released is never later reported refused.
    [Fact]
    public async Task A_held_answer_whose_outcome_cannot_be_written_after_its_verdict_went_is_unconfirmed_not_refused()
    {
        var ledger = Path.Combine(f.Root, "attempts.json");
        var (answers, _, request, source) = await Start(ledger);
        await using var _ = source as IAsyncDisposable;
        var settled = 0;

        var result = await answers.HeldAsync(request, "phone", _ =>
        {
            settled++;
            // A scanner takes the ledger's temporary file once the verdict has gone to Claude.
            Directory.CreateDirectory(ledger + ".tmp");
            return new(AnswerOutcome.Delivered);
        });
        Directory.Delete(ledger + ".tmp");

        Assert.Equal(1, settled);
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Equal(DeliveryReasons.CouldNotDeliver, result.Reason);
    }

    [Fact]
    public async Task A_held_answer_that_cannot_be_admitted_to_the_ledger_never_reaches_the_broker()
    {
        var ledger = Path.Combine(f.Root, "attempts.json");
        var (answers, _, request, source) = await Start(ledger);
        await using var _ = source as IAsyncDisposable;
        var settled = 0;
        Directory.CreateDirectory(ledger + ".tmp");

        var result = await answers.HeldAsync(request, "phone", _ => { settled++; return new(AnswerOutcome.Delivered); });
        Directory.Delete(ledger + ".tmp");

        Assert.Equal(0, settled);
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
    }

    // #9077 review: after a restart, a saved request UUID is given its outcome only by the sender, session and question it was admitted for.
    [Theory]
    [InlineData("tablet", null, null)]
    [InlineData(null, "7a2e5c10-3d4b-4f6a-9e8d-1c2b3a4d5e6f", null)]
    [InlineData(null, null, "q2")]
    public async Task After_a_restart_a_held_request_reused_by_another_sender_session_or_question_is_not_given_its_outcome(string? sender, string? session, string? question)
    {
        var ledger = Path.Combine(f.Root, "attempts.json");
        var (answers, injector, request, source) = await Start(ledger);
        await using var _ = source as IAsyncDisposable;
        Assert.Equal(AnswerOutcome.Delivered, (await answers.HeldAsync(request, "phone", _ => new(AnswerOutcome.Delivered))).Outcome);

        ISessionAnswerer restarted = new AnswerService(new DeliveryGate(), source, f.Processes, new NoBridge(), new NoGuard(), injector,
            new AnswerOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, AttemptLedgerPath = ledger });
        var reused = request with { Id = session ?? request.Id, Question = question ?? request.Question };
        Guid? settledAs = null;
        var result = await restarted.HeldAsync(reused, sender ?? "phone", key => { settledAs = key; return new(AnswerOutcome.Stale, "the session is no longer asking that question"); });

        // Its own request under a new UUID: the same prompt is refused as answered once already, another one is settled afresh.
        Assert.NotEqual(Guid.Parse(request.Request), settledAs);
        if (sender is not null)
        {
            Assert.Null(settledAs);
            Assert.Equal(AnswerOutcome.Refused, result.Outcome);
            Assert.Equal(AttemptLedger.AlreadyTyped, result.Reason);
        }
        else
        {
            Assert.NotNull(settledAs);
            Assert.Equal(AnswerOutcome.Stale, result.Outcome);
        }
    }

    // #9517 review: the same answer resent under a new UUID while the first still waits (its audit write, the broker) joins that first one,
    // is given its outcome, and the prompt is settled once.
    [Fact]
    public async Task The_same_held_answer_resent_under_a_new_UUID_while_the_first_is_in_flight_joins_it()
    {
        var (answers, injector, request, source) = await Start(Path.Combine(f.Root, "attempts.json"));
        await using var _ = source as IAsyncDisposable;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim();
        var settled = 0;
        AnswerResult Settle(Guid key)
        {
            Interlocked.Increment(ref settled);
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
            return new(AnswerOutcome.Delivered);
        }

        var first = answers.HeldAsync(request, "phone", Settle);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var resent = answers.HeldAsync(request with { Request = Guid.NewGuid().ToString("D") }, "phone", Settle);
        release.Set();

        Assert.Equal(AnswerOutcome.Delivered, (await first).Outcome);
        Assert.Equal(AnswerOutcome.Delivered, (await resent).Outcome);
        Assert.Equal(1, settled);
        Assert.Equal(0, injector.Calls);
    }

    // #9517 review: a held verdict holds its session's delivery slot, as a typed answer does, so it never reaches the broker during a sessions.stop.
    [Fact]
    public async Task A_held_answer_while_its_session_is_claimed_is_busy_and_leaves_the_prompt_held()
    {
        var gate = new DeliveryGate();
        var (answers, _, request, source) = await Start(Path.Combine(f.Root, "attempts.json"), gate);
        await using var _ = source as IAsyncDisposable;
        var stop = Guid.NewGuid();
        Assert.True(gate.TryClaim(request.Id, stop));
        var settled = 0;
        AnswerResult Settle(Guid key) { settled++; Assert.False(gate.TryClaim(request.Id, Guid.NewGuid())); return new(AnswerOutcome.Delivered); }

        var busy = await answers.HeldAsync(request, "phone", Settle);

        Assert.Equal(AnswerOutcome.Busy, busy.Outcome);
        Assert.Equal(0, settled);
        gate.Release(request.Id, stop);
        // The prompt was left held and unclaimed: a retry, under its own request as a busy typed answer's is, settles once the session is free and gives its slot back.
        Assert.Equal(AnswerOutcome.Delivered, (await answers.HeldAsync(request with { Request = Guid.NewGuid().ToString("D") }, "phone", Settle)).Outcome);
        Assert.Equal(1, settled);
        Assert.True(gate.TryClaim(request.Id, stop));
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