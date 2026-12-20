using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

// P0 (Dec 13, host log 20:11, NATIVE's root cause): a long paste whose read-back timed out was submitted by the lane's recovery on its first
// look at the whole words, while Copilot was still taking the paste in; the Enter landed inside it and, ownership spent, nothing could
// clear the box. The recovery Enter now needs the same whole box on two looks RecoverySettle apart, and an Enter that is absorbed
// (not recorded, ours still in the box) keeps ours for one fenced clear at idle, never a second Enter.
public sealed partial class DeliveryLaneSchedulerTests
{
    (BatchConsole Console, DeliveryLaneScheduler Scheduler, List<string> Logs, Fixture Fixture, LaneScreens Screens, Action<bool> Turn) WholePasteWithheld(
        string id, TimeSpan settle, Func<ReplyRequest, ReplyRequest>? shape = null)
    {
        var fixture = new Fixture();
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        var source = fixture.Source(); source.RefreshAsync().GetAwaiter().GetResult();
        var console = new BatchConsole(events, "", "") { InterruptSubmit = true };
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time);
        screens.RefreshAsync(id).GetAwaiter().GetResult();
        var gate = new DeliveryGate(); var logs = new List<string>();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero, RecoverySettle = settle }, log: logs.Add);
        var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time) { Dispatch = (request, ct) => replier.ReplyAsync(shape?.Invoke(request) ?? request, cancellationToken: ct) };
        scheduler.Offer(Guid.NewGuid(), id, new DeliverySender("agent"), "body", () => true);
        var turn = 6;
        void Turn(bool on) { Fixture.Append(events, on ? Copilot.TurnStart(turn++) : Copilot.TurnEnd(turn++)); source.RefreshAsync().GetAwaiter().GetResult(); }
        return (console, scheduler, logs, fixture, screens, Turn);
    }

    [Fact]
    public async Task TypedDelivery_A_whole_paste_whose_read_back_gave_up_gets_its_recovery_Enter_only_once_the_same_whole_box_shows_a_second_later()
    {
        const string id = "99999999-9999-4999-8999-999999999990";
        var (console, scheduler, logs, fixture, screens, _) = WholePasteWithheld(id, TimeSpan.FromHours(1));
        using var owned = fixture;
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id)); // the whole paste went; its Enter was withheld
        var whole = console.Text;
        await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); // the whole words, seen once: no Enter yet
        Assert.Equal(0, console.Submits);
        Assert.Contains(logs, l => l.EndsWith(" refused=settling", StringComparison.Ordinal));
        await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); // the same box, but not a settle window later
        Assert.Equal((0, whole), (console.Submits, console.Text));
    }

    // A frame still drawing between two whole looks starts the settle window over: the whole words must hold again from there.
    [Fact]
    public async Task TypedDelivery_A_redraw_between_whole_looks_starts_the_settle_window_over()
    {
        const string id = "99999999-9999-4999-8999-999999999992";
        var (console, scheduler, logs, fixture, screens, _) = WholePasteWithheld(id, TimeSpan.Zero);
        using var owned = fixture;
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        var whole = console.Text;
        await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); // whole, seen once: settling
        console.Text = whole[..4]; // the paste is still drawing
        await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        console.Text = whole;
        await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); // whole again: a new window, still no Enter
        Assert.Equal(0, console.Submits);
        await screens.RefreshAsync(id);
        await scheduler.DeliverNextAsync(id);
        Assert.Equal(1, console.Submits);
    }

    // #7261 reads (P1): an owner's urgent send may steer a turn, but its recovery Enter sent at idle and absorbed is no steer: it is cleared too.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TypedDelivery_An_absorbed_recovery_Enter_keeps_ours_for_one_fenced_clear_at_idle_never_a_second_Enter(bool ownerUrgent)
    {
        const string id = "99999999-9999-4999-8999-999999999991";
        var (console, scheduler, logs, fixture, screens, _) = WholePasteWithheld(id, TimeSpan.Zero, ownerUrgent
            ? r => r with { Urgent = true, RequireIdle = false, Sender = new DeliverySender("owner", Owner: true) } : null);
        using var owned = fixture;
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); // seen once: settling
        console.SwallowEnter = true; // the Enter lands inside a paste still arriving: Copilot keeps the text and records nothing
        await screens.RefreshAsync(id);
        await scheduler.DeliverNextAsync(id);
        Assert.Equal((1, null), (console.Submits, console.Cleared));
        Assert.Single(logs, l => l.Contains("lane recovered", StringComparison.Ordinal));
        for (var look = 0; look < 3; look++) { await screens.RefreshAsync(id); await scheduler.DeliverNextAsync(id); }
        // Taken back out once, never a second recovery Enter; the send whose text was taken out is then offered again (owner A) and typed.
        Assert.Equal(("\u001b[1;5F\u0015", 2), (console.Cleared, console.Submits));
        Assert.Single(logs, l => l.Contains("lane recovered", StringComparison.Ordinal));
        Assert.Single(logs, l => l.Contains("removed", StringComparison.Ordinal) && l.Contains("owned characters", StringComparison.Ordinal));
    }

    // #7261 reads (P1): an owner's recovery Enter let go under a turn and absorbed keeps ours too, but takes it back out only once no turn
    // runs: a steer Copilot took is recorded only at its next model round, so not even an owner waiting for the box clears it under the turn.
    [Fact]
    public async Task TypedDelivery_An_owner_recovery_Enter_absorbed_under_a_turn_is_taken_back_out_only_once_no_turn_runs()
    {
        const string id = "99999999-9999-4999-8999-999999999994";
        var (console, scheduler, logs, fixture, screens, turn) = WholePasteWithheld(id, TimeSpan.Zero, r => r with
        { Urgent = true, RequireIdle = false, Sender = new DeliverySender("owner", Owner: true), OwnerWaiting = () => true });
        using var owned = fixture;
        console.Width = 300; // one row, exactly ours: the Enter may go under a turn
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); // seen once: settling
        turn(true); console.Footer = " Working \u00B7 esc interrupt"; console.SwallowEnter = true;
        await screens.RefreshAsync(id);
        await scheduler.DeliverNextAsync(id);
        Assert.Equal(1, console.Submits);
        for (var look = 0; look < 3; look++) { await screens.RefreshAsync(id); await scheduler.DeliverNextAsync(id); }
        Assert.Equal((1, (string?)null), (console.Submits, console.Cleared));
        Assert.Contains(logs, l => l.EndsWith(" refused=busy", StringComparison.Ordinal));
        turn(false); console.Footer = null;
        for (var look = 0; look < 3 && console.Cleared is null; look++) { await screens.RefreshAsync(id); await scheduler.DeliverNextAsync(id); }
        Assert.Equal("\u001b[1;5F\u0015", console.Cleared);
        Assert.Single(logs, l => l.Contains("lane recovered", StringComparison.Ordinal));
    }

    // #7261 reads (P2): a background footer reads as Working, but an owner waiting never preempts an absorbed steer's clear: its keys keep
    // the idle footer checks, so a turn starting while the worker attaches stops them; a background footer alone still lets ours go.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TypedDelivery_An_absorbed_owner_steer_cleared_at_a_background_footer_keeps_its_idle_checks(bool turnStarts)
    {
        const string id = "99999999-9999-4999-8999-999999999995";
        var (console, scheduler, logs, fixture, screens, turn) = WholePasteWithheld(id, TimeSpan.Zero, r => r with
        { Urgent = true, RequireIdle = false, Sender = new DeliverySender("owner", Owner: true), OwnerWaiting = () => true });
        using var owned = fixture;
        console.Width = 300;
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        turn(true); console.Footer = " Working \u00B7 esc interrupt"; console.SwallowEnter = true;
        await screens.RefreshAsync(id);
        await scheduler.DeliverNextAsync(id);
        Assert.Equal(1, console.Submits);
        var ours = console.Text;
        turn(false); console.Footer = "Interactive \u00B7 ctrl+c stop agents";
        if (turnStarts) { console.Attached = () => console.Footer = " Working \u00B7 esc interrupt"; } // a turn starts while the worker attaches
        for (var look = 0; look < 3; look++) { await screens.RefreshAsync(id); await scheduler.DeliverNextAsync(id); console.Footer = "Interactive \u00B7 ctrl+c stop agents"; }
        // Once taken back out, the send is offered again and typed: a second Enter only after the clear.
        Assert.Equal(turnStarts ? (1, null) : (2, "\u001b[1;5F\u0015"), (console.Submits, console.Cleared));
        if (turnStarts) { Assert.Equal(ours, console.Text); }
    }

    // #7261 reads (P1): without a lane, Lite makes the one recovery's two looks itself, so a whole paste whose Enter was withheld is
    // still entered once, after it settles, instead of staying in the box.
    [Fact]
    public async Task TypedDelivery_Without_a_lane_a_whole_paste_whose_Enter_was_withheld_is_entered_once_after_it_settles()
    {
        using var fixture = new Fixture();
        const string id = "99999999-9999-4999-8999-999999999993";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { InterruptSubmit = true };
        var logs = new List<string>();
        var replier = new ReplyService(new DeliveryGate(), source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero }, log: logs.Add);
        var deliver = new LiteDeliver([], source, replier, console, _ => { });
        var request = Guid.NewGuid().ToString("D");
        const string body = "body";
        var sender = new AgentPrincipal("SENDER", "add", "sess-9", "inst", "cred", "copilot", "launcher");
        var envelope = new VerifiedEnvelope(new EnvelopeBody(request, "acct", "g", [], sender, new AgentChain("root", 0, null, 0, 1, []),
            new AgentProvenance(null, default, null), "message", new AgentTarget("acct", "HOST", id, null),
            EnvelopeBody.HashOf(System.Text.Encoding.UTF8.GetBytes(body)), 0, 0), []);

        var result = await deliver.ReplyAsAgentAsync(new ReplyRequest { Id = id, Request = request, Text = body, HandoffText = () => body,
            StillCurrent = () => true, RequireIdle = true }, envelope, default, resume: true);

        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(1, console.Submits);
        Assert.Contains(logs, l => l.EndsWith(" refused=settling", StringComparison.Ordinal));
        Assert.Single(logs, l => l.Contains("lane recovered", StringComparison.Ordinal));
    }
}
