using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

// P6a: an approval that carries Input (Question.Input) is approved only by a client that showed the person that Input and says so
// (AnswerRequest.InputShown); Deny needs nothing. The fixture's prompt is given an Input here, as a producer would set it.
public sealed partial class CopilotPermissionFlowTests
{
    const string Call = "git push --force origin main";

    AnswerService InputAnswerer(WithInput over) => new(over, f.Processes, probe, guard, injector, new AnswerOptions
    {
        CopilotHome = f.CopilotHome, PlatformSupported = true, ConfirmTimeout = TimeSpan.FromMilliseconds(600),
        PollInterval = TimeSpan.FromMilliseconds(25), AttemptLedgerPath = ledger, CopilotRemoteApproval = true,
    });

    [Fact]
    public async Task Approve_on_an_approval_with_Input_is_refused_unless_the_client_names_the_Input_it_showed_and_Deny_is_not()
    {
        var over = new WithInput(source, Call);
        var refused = await InputAnswerer(over).AnswerAsync(Request("approve"));
        var other = await InputAnswerer(over).AnswerAsync(Request("approve") with { InputShown = QuestionInputs.Shown("git push") });
        Assert.Equal((AnswerOutcome.Refused, QuestionInputs.NotShown, AnswerReasons.InputNotShown), (refused.Outcome, refused.Reason, refused.Code));
        Assert.Equal((AnswerOutcome.Refused, QuestionInputs.Changed, AnswerReasons.InputChanged), (other.Outcome, other.Reason, other.Code));
        Assert.Empty(injector.Plans);

        Completes("approved");
        Assert.Equal(new AnswerResult(AnswerOutcome.Delivered), await InputAnswerer(over).AnswerAsync(Request("approve") with { InputShown = QuestionInputs.Shown(Call) }));
        Assert.Single(injector.Plans);
    }

    [Fact]
    public async Task Deny_on_an_approval_with_Input_needs_no_InputShown()
    {
        Completes("denied-interactively-by-user");
        Assert.Equal(new AnswerResult(AnswerOutcome.Delivered), await InputAnswerer(new WithInput(source, Call)).AnswerAsync(Request("deny")));
    }

    [Fact]
    public async Task An_Input_that_changes_after_the_answer_is_taken_stops_Approve_at_the_slot_before_any_key()
    {
        var over = new WithInput(source, Call);
        var shown = Request("approve") with { InputShown = QuestionInputs.Shown(Call) };
        over.OnGet = () => over.Input = "rm -rf /"; // read again at the typing slot, as the prompt now stands
        var result = await InputAnswerer(over).AnswerAsync(shown);
        Assert.Equal((AnswerOutcome.Refused, QuestionInputs.Changed), (result.Outcome, result.Reason));
        Assert.Empty(injector.Plans);
    }

    // The slot's check runs before the screen read; an Input that changes while the screen is read (same question id) stops Approve
    // before any key too.
    [Fact]
    public async Task An_Input_that_changes_while_the_screen_is_read_stops_Approve_before_any_key()
    {
        var over = new WithInput(source, Call);
        var shown = Request("approve") with { InputShown = QuestionInputs.Shown(Call) };
        injector.OnScreen = () => over.Input = "rm -rf /";
        Completes("approved");
        var result = await InputAnswerer(over).AnswerAsync(shown);
        Assert.Equal((AnswerOutcome.Refused, QuestionInputs.Changed), (result.Outcome, result.Reason));
        Assert.Empty(injector.Plans);
    }

    [Fact]
    public void Only_Approve_on_an_approval_that_carries_Input_is_gated()
    {
        var approval = new Question { Id = "q", Kind = QuestionKind.Approval, Message = "Run git push?", AskedAt = DateTimeOffset.UnixEpoch, Fields = [], Input = Call };
        AnswerRequest Answer(string decision) => new()
        {
            Id = Id, Question = "q", Request = Guid.NewGuid().ToString(),
            Fields = new Dictionary<string, JsonElement> { ["decision"] = JsonSerializer.SerializeToElement(decision) },
        };
        Assert.Equal(QuestionInputs.NotShown, AnswerService.InputRefusal(approval, Answer("approve")));
        Assert.Null(AnswerService.InputRefusal(approval, Answer("deny")));
        Assert.Null(AnswerService.InputRefusal(approval with { Input = null }, Answer("approve")));
        // An Input absent (a restart lost it) takes Approve whatever the client says it showed.
        Assert.Null(AnswerService.InputRefusal(approval with { Input = null }, Answer("approve") with { InputShown = QuestionInputs.Shown("anything") }));
        Assert.Null(AnswerService.InputRefusal(approval with { Kind = QuestionKind.Form }, Answer("approve")));
        Assert.Equal(QuestionInputs.Changed, AnswerService.InputRefusal(approval, Answer("approve") with { InputShown = QuestionInputs.Shown(Call).ToUpperInvariant() }));
    }

    // SessionBudget.Older keeps the question's id but clears Input and sets Truncated. Re-read at the typing slot (where Answers.Check
    // is not asked), that is not "no Input was produced": Approve is refused there, Deny still goes.
    [Fact]
    public void Approve_on_an_approval_whose_Input_a_budget_cut_away_is_refused_at_the_slot()
    {
        var cut = new Question { Id = "q", Kind = QuestionKind.Approval, Message = "Run git push?", AskedAt = DateTimeOffset.UnixEpoch, Fields = [], Truncated = true };
        AnswerRequest Answer(string decision) => new()
        {
            Id = Id, Question = "q", Request = Guid.NewGuid().ToString(),
            Fields = new Dictionary<string, JsonElement> { ["decision"] = JsonSerializer.SerializeToElement(decision) },
        };
        Assert.Equal(AnswerService.InputCut, AnswerService.InputRefusal(cut, Answer("approve")));
        Assert.Equal(AnswerService.InputCut, AnswerService.InputRefusal(cut, Answer("approve") with { InputShown = QuestionInputs.Shown(Call) }));
        Assert.Null(AnswerService.InputRefusal(cut, Answer("deny")));
        Assert.Null(AnswerService.InputRefusal(cut with { Truncated = null }, Answer("approve")));
    }

    [Fact]
    public void An_old_clients_Approve_which_names_no_InputShown_is_refused_as_not_shown()
    {
        var approval = new Question { Id = "q", Kind = QuestionKind.Approval, Message = "Run git push?", AskedAt = DateTimeOffset.UnixEpoch, Fields = [], Input = Call };
        var old = JsonSerializer.Deserialize<AnswerRequest>("""{"id":"s","question":"q","request":"r","fields":{"decision":"approve"}}""", ProtocolJson.Options)!;
        Assert.Equal(QuestionInputs.NotShown, AnswerService.InputRefusal(approval, old));
    }

    // The session as the real source reads it, its question carrying Input. GetForDelivery is where the answer is taken; Get is the
    // re-read at the typing slot, where OnGet can change what the prompt now says.
    internal sealed class WithInput(ISessionSource inner, string input) : ISessionSource
    {
        public string Input = input;
        public Action? OnGet;
        Session? With(Session? s) => s is { Question: { } q } ? s with { Question = q with { Input = Input } } : s;
        public long Revision => inner.Revision;
        public event EventHandler<SessionChange>? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }
        public IReadOnlyList<Session> Snapshot() => [.. inner.Snapshot().Select(s => With(s)!)];
        public SessionList List(string? cursor = null) => inner.List(cursor);
        public Session? Get(string id) { OnGet?.Invoke(); return With(inner.Get(id)); }
        public Session? GetForDelivery(string id) => With(inner.GetForDelivery(id));
        public SessionFiles? Files(string id) => inner.Files(id);
        public SessionProcess? ProcessOf(string id) => inner.ProcessOf(id);
        public DiscoveryHeld? Held => inner.Held;
        public SessionSubscription Subscribe() => inner.Subscribe();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => inner.RefreshAsync(cancellationToken);
        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
