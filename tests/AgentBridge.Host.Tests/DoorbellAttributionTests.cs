using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

// Owner, Dec 13: the doorbell's own lines are the mailbox's, never the person's: the turn they start is attributed to the mailbox (so
// the app draws "From: Mailbox (n messages)" in agent colour), and an attempt that typed nothing leaves the driver as it was.
public sealed class DoorbellAttributionTests
{
    const string S = "99999999-9999-4999-8999-999999999993";
    static readonly string Ring = Doorbell.Format(new(0, 3, 1, 3, S))!, ProbeLine = Doorbell.Probe(S)!;

    // A composer that asks its fences as the guard does (each fence twice, before and after its fresh read), then answers as told.
    sealed class Inner(DoorbellKeys keys, bool? own = true) : IDoorbellComposer
    {
        public DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter)
        {
            if (!paste() || !paste()) { return DoorbellKeys.NotTyped; }
            if (keys == DoorbellKeys.Submitted && !enter()) { return DoorbellKeys.Interrupted; }
            return keys;
        }
        public bool? SubmitOwnPrefix(string session, string text, Func<bool> enter) { var fenced = enter(); return own == true ? fenced : own; } // a refusal after its fence passed
        public (int Pid, long StartedAt)? Cleared;
        public bool? ClearOwn(string session, string text, Func<bool> clear, (int Pid, long StartedAt)? incarnation = null) { Cleared = incarnation; return clear() ? own : false; }
    }

    // Chief S54 P0: the production wrapper hands a clear of the host's own stranded words to the composer, its fence and incarnation intact.
    [Fact]
    public void A_clear_of_its_own_words_reaches_the_composer_and_arms_nothing()
    {
        var drivers = new SessionDrivers(); var d = drivers.For(S);
        d.Observe(At(1, SessionStatus.Idle, "the person's earlier words"), Fixture.T0, drivers.Arm);
        var inner = new Inner(DoorbellKeys.Submitted);
        var composer = new AttributedDoorbellComposer(inner, drivers, TimeProvider.System);
        Assert.True(composer.ClearOwn(S, Ring, () => true, (42, 7)));
        Assert.Equal((42, 7L), inner.Cleared);
        Assert.False(composer.ClearOwn(S, Ring, () => false));
        Assert.Equal(((DriverKind?, string?))(null, null), d.Shown);
    }

    static Session At(int turns, SessionStatus status, string message) => new()
    {
        Id = S, Agent = AgentKind.Copilot, Status = status, StatusSince = Fixture.T0, UpdatedAt = Fixture.T0,
        Activity = new Activity { TurnCount = turns, UserMessage = message },
    };

    [Theory, InlineData("ring", "Mailbox (3 messages)"), InlineData("probe", "Mailbox (first read)")]
    public void The_turn_a_doorbell_line_starts_is_the_mailboxs_not_the_persons(string which, string label)
    {
        var drivers = new SessionDrivers(); var d = drivers.For(S);
        d.Observe(At(1, SessionStatus.Idle, "the person's earlier words"), Fixture.T0, drivers.Arm);
        var text = which == "ring" ? Ring : ProbeLine;
        Assert.Equal(DoorbellKeys.Submitted, new AttributedDoorbellComposer(new Inner(DoorbellKeys.Submitted), drivers, TimeProvider.System).Type(S, text, () => true, () => true));
        d.Observe(At(1, SessionStatus.Working, text), Fixture.T0, drivers.Arm);
        Assert.Equal(((bool, string?))(true, label), d.PromptSender);
        Assert.Equal(((DriverKind?, string?))(DriverKind.Agent, AttributedDoorbellComposer.Principal), d.Shown);
    }

    // Nothing typed (a fence refused, or a check after it did): the arm it made is put back, so a turn the person starts stays theirs.
    [Theory, InlineData("paste-fence"), InlineData("after-fence")]
    public void An_attempt_that_typed_nothing_leaves_the_driver_as_it_was(string where)
    {
        var drivers = new SessionDrivers(); var d = drivers.For(S);
        d.Observe(At(1, SessionStatus.Idle, "the person's earlier words"), Fixture.T0, drivers.Arm);
        var composer = new AttributedDoorbellComposer(new Inner(where == "paste-fence" ? DoorbellKeys.Submitted : DoorbellKeys.NotTyped), drivers, TimeProvider.System);
        Assert.Equal(DoorbellKeys.NotTyped, composer.Type(S, Ring, () => where != "paste-fence", () => true));
        d.Observe(At(1, SessionStatus.Working, "my own words"), Fixture.T0, drivers.Arm);
        Assert.False(d.PromptSender.IsAgent);
        Assert.Equal(((DriverKind?, string?))(null, null), d.Shown);
    }

    // The recovery Enter on the doorbell's own words is the mailbox's too; one that sends nothing changes nothing.
    [Theory, InlineData(true), InlineData(false)]
    public void A_recovery_Enter_is_attributed_only_when_it_may_have_gone(bool sent)
    {
        var drivers = new SessionDrivers(); var d = drivers.For(S);
        d.Observe(At(1, SessionStatus.Idle, "the person's earlier words"), Fixture.T0, drivers.Arm);
        Assert.Equal(sent, new AttributedDoorbellComposer(new Inner(DoorbellKeys.Interrupted, sent), drivers, TimeProvider.System).SubmitOwnPrefix(S, Ring, () => true));
        d.Observe(At(1, SessionStatus.Working, Ring), Fixture.T0, drivers.Arm);
        Assert.Equal(sent, d.PromptSender.IsAgent);
    }

    // Quiet: the doorbell's fences run under the ringer's mailbox lock, and Changed can recommit a session synchronously into a path that
    // waits on that lock, so neither the arm nor its undo raises it; the source attributes the turn when it observes it.
    [Theory, InlineData(true), InlineData(false)]
    public void Arming_and_undoing_raise_no_change_from_inside_the_fences(bool typed)
    {
        var drivers = new SessionDrivers(); var raised = 0;
        drivers.Changed += _ => raised++;
        drivers.For(S).Observe(At(1, SessionStatus.Idle, "the person's earlier words"), Fixture.T0, drivers.Arm);
        var composer = new AttributedDoorbellComposer(new Inner(typed ? DoorbellKeys.Submitted : DoorbellKeys.NotTyped, own: false), drivers, TimeProvider.System);
        composer.Type(S, Ring, () => true, () => true);
        composer.SubmitOwnPrefix(S, Ring, () => true);
        Assert.Equal(0, raised);
    }
}