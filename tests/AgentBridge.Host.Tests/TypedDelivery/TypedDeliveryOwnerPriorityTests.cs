using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

// m125: the owner's reply has priority over agent mail into the same session, and a collision with words a delivery left in
// Claude's box does not leave the owner's reply unconfirmed.
public sealed class TypedDeliveryOwnerPriorityTests
{
    static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_person_waits_out_a_yielding_delivery_and_no_agent_delivery_starts_while_it_waits()
    {
        var gate = new DeliveryGate();
        Guid lane = Guid.NewGuid(), person = Guid.NewGuid(), next = Guid.NewGuid();
        Assert.True(gate.TryClaimYielding("s", lane));
        var waiting = gate.ClaimForPersonAsync("s", person, Watchdog);
        Assert.False(waiting.IsCompleted);
        Assert.False(gate.TryClaimYielding("s", next));
        Assert.True(gate.TryClaimYielding("other", next));
        gate.Release("s", lane);
        Assert.True(await waiting.WaitAsync(Watchdog));
        Assert.False(await gate.ClaimForPersonAsync("s", Guid.NewGuid(), Watchdog));
        gate.Release("s", person);
        Assert.True(gate.TryClaimYielding("s", next));
    }

    [Fact]
    public async Task A_person_is_busy_at_once_behind_another_person_and_after_its_patience()
    {
        var gate = new DeliveryGate();
        Assert.True(gate.TryClaim("s", Guid.NewGuid()));
        Assert.False(await gate.ClaimForPersonAsync("s", Guid.NewGuid(), Watchdog).WaitAsync(Watchdog));
        var held = Guid.NewGuid();
        Assert.True(gate.TryClaimYielding("t", held));
        Assert.False(await gate.ClaimForPersonAsync("t", Guid.NewGuid(), TimeSpan.FromMilliseconds(50)).WaitAsync(Watchdog));
        gate.Release("t", held);
        Assert.True(gate.TryClaimYielding("t", Guid.NewGuid()));
    }

    [Fact]
    public async Task The_owners_claude_reply_typed_while_agent_mail_holds_the_session_waits_then_is_delivered()
    {
        using var fixture = new Fixture();
        var (id, transcript) = ClaudeSession(fixture);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var gate = new DeliveryGate();
        var console = new ComposerConsole(AgentKind.Claude, transcript, ComposerFault.None);
        var replier = Replier(gate, source, fixture, console);
        var lane = Guid.NewGuid();
        Assert.True(gate.TryClaimYielding(id, lane));
        var reply = replier.ReplyAsync(Person(id, "Yes"), "person-device");
        await Task.Delay(100);
        Assert.False(reply.IsCompleted);
        gate.Release(id, lane);
        Assert.Equal(AnswerOutcome.Delivered, (await reply.WaitAsync(Watchdog)).Outcome);
        Assert.Equal("Yes", Assert.Single(console.Recorded));
    }

    [Fact]
    public async Task The_owners_claude_reply_typed_after_words_left_in_the_box_is_delivered_as_one_prompt()
    {
        using var fixture = new Fixture();
        var (id, transcript) = ClaudeSession(fixture);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var console = new ComposerConsole(AgentKind.Claude, transcript, ComposerFault.None);
        console.Draft("Chief S54: welcom");
        var result = await Replier(new DeliveryGate(), source, fixture, console).ReplyAsync(Person(id, "Yes"), "person-device");
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal("Chief S54: welcomYes", Assert.Single(console.Recorded));
    }

    [Fact]
    public async Task A_swallowed_enter_after_words_left_in_the_box_is_pressed_again()
    {
        using var fixture = new Fixture();
        var (id, transcript) = ClaudeSession(fixture);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var console = new ComposerConsole(AgentKind.Claude, transcript, ComposerFault.EnterSwallowed);
        console.Draft("Chief S54: welcom");
        var result = await Replier(new DeliveryGate(), source, fixture, console).ReplyAsync(Person(id, "Yes"), "person-device");
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal("Chief S54: welcomYes", Assert.Single(console.Recorded));
        Assert.Equal(2, console.Submits.Count);
    }

    [Fact]
    public async Task A_swallowed_enter_after_a_suggestion_the_reply_replaced_is_pressed_again()
    {
        using var fixture = new Fixture();
        var (id, transcript) = ClaudeSession(fixture);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var console = new ComposerConsole(AgentKind.Claude, transcript, ComposerFault.DimSuggestion) { SwallowEnter = true };
        var result = await Replier(new DeliveryGate(), source, fixture, console).ReplyAsync(Person(id, "Yes"), "person-device");
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal("Yes", Assert.Single(console.Recorded));
        Assert.Equal(2, console.Submits.Count);
    }

    [Fact]
    public async Task A_claude_prompt_that_only_contains_the_reply_is_still_another_message()
    {
        using var fixture = new Fixture();
        var (id, transcript) = ClaudeSession(fixture);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var console = new ComposerConsole(AgentKind.Claude, transcript, ComposerFault.ForeignParagraph);
        console.Draft("Chief S54: welcom");
        var result = await Replier(new DeliveryGate(), source, fixture, console).ReplyAsync(Person(id, "Yes"), "person-device");
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains("different message", result.Reason);
    }

    // Dec 17 (Fable): a lane send left in Claude's box and the owner's reply typed after it were recorded as one prompt; the
    // owner's reply was confirmed, and the lane's must be too, not left unconfirmed in the journal for good.
    [Theory]
    [InlineData(" Yes")]
    [InlineData("")]
    public async Task A_claude_lane_send_recorded_ahead_of_the_owners_words_is_delivered(string then)
    {
        using var fixture = new Fixture();
        var (id, transcript) = ClaudeSession(fixture);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var console = new ComposerConsole(AgentKind.Claude, transcript, ComposerFault.None) { Then = then.Length == 0 ? null : then };
        const string body = "[ab:from=agent|id=6f0c] status: green";
        var result = await Replier(new DeliveryGate(), source, fixture, console).ReplyAsync(new()
        {
            Id = id, Request = Guid.NewGuid().ToString("D"), Text = body, HandoffText = () => body, StillCurrent = () => true, RequireIdle = true,
        });
        Assert.True(result.Outcome == AnswerOutcome.Delivered, result.Reason);
        Assert.Equal(body + then, Assert.Single(console.Recorded));
    }

    [Fact]
    public async Task An_owners_reply_is_not_confirmed_by_a_prompt_that_only_starts_with_it()
    {
        using var fixture = new Fixture();
        var (id, transcript) = ClaudeSession(fixture);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var console = new ComposerConsole(AgentKind.Claude, transcript, ComposerFault.None) { Then = " and more" };
        var result = await Replier(new DeliveryGate(), source, fixture, console).ReplyAsync(Person(id, "Yes"), "person-device");
        Assert.NotEqual(AnswerOutcome.Delivered, result.Outcome);
    }

    static ReplyRequest Person(string id, string text) =>
        new() { Id = id, Request = Guid.NewGuid().ToString("D"), Text = text, IntentSource = () => ReplyIntent.Steer };

    static ReplyService Replier(DeliveryGate gate, SessionSource source, Fixture fixture, ComposerConsole console) =>
        new(gate, source, fixture.Processes, console, console, console, new ReplyOptions { CopilotHome = fixture.CopilotHome,
            PlatformSupported = true, PreRead = true, ConfirmTimeout = TimeSpan.FromSeconds(2), PollInterval = TimeSpan.FromMilliseconds(25),
            SubmitAfter = TimeSpan.FromMilliseconds(200) });

    static (string Id, string Transcript) ClaudeSession(Fixture fixture)
    {
        const string claude = "c1a0de00-0000-4000-8000-000000000021";
        var path = fixture.ClaudeTranscript(claude);
        fixture.ClaudeRegistration(claude, 300, path);
        Fixture.Append(path, Claude.User("plan it", 1), Claude.Assistant(2, "end_turn", Claude.Text("Done.")));
        fixture.Processes.Run(AgentKind.Claude, 300);
        return (claude, path);
    }
}
