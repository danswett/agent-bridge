using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    [Theory]
    [InlineData("Waiting for background agents", 1, 0)]
    [InlineData("Waiting for background commands", 0, 1)]
    public void TypedDelivery_An_idle_Copilot_background_wait_is_not_ready_for_default_typed_delivery(string label, int agents, int shells)
    {
        var session = new Session
        {
            Id = "99999999-9999-4999-8999-999999999999", Agent = AgentKind.Copilot, Status = SessionStatus.Idle,
            StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch,
            Activity = new Activity { Background = Background.Of(agents, shells) },
        };
        string[] rows = [new('\u2500', 96), "\u276F ", new('\u2500', 96), label + " ctrl+c stop agents"];
        var screen = SubmitGuard.ReadCopilot(rows);
        Assert.True(screen.State is { BackgroundOnly: true, BackgroundWait: true });
        Assert.False(SubmitGuard.Ready(session, screen.State));
        Assert.Equal<(bool?, bool?)>((false, true), screen.Readings(session));
        Assert.Equal<(bool?, bool?)>((false, true), SubmitGuard.Read(session, rows));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Waiting for background agents")]
    [InlineData("Waiting for background commands")]
    public async Task TypedDelivery_An_idle_lane_types_once_unless_background_work_resumes_before_the_keys(string? wait)
    {
        using var fixture = new Fixture();
        const string id = "99999999-9999-4999-8999-999999999999";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2),
            Copilot.SubagentStarted("task", "helper", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        var session = Assert.IsType<Session>(source.Get(id));
        Assert.Equal(SessionStatus.Idle, session.Status);
        Assert.True(SubmitGuard.BackgroundWaitCandidate(session));
        var console = new BatchConsole(events, "", "")
        {
            Footer = wait is null ? null : "Interactive \u00B7 ctrl+c stop agents",
        };
        var screens = LaneScreens.Create(source, console, fixture.Time);
        await screens.RefreshAsync(id);
        Assert.Equal<(bool?, bool?)>((true, true), SubmitGuard.Read(session, (await console.ReadScreenAsync(100)).Rows!));
        if (wait is not null) console.BeforeInject = () => console.Footer = wait + " ctrl+c stop agents";
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false,
                ConfirmTimeout = TimeSpan.Zero });
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get,
            (_, _, _) => throw new InvalidOperationException(), _ => { }, fixture.Time)
        { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct), BatchDispatch = true };
        var sender = new DeliverySender("agent");
        var request = Guid.NewGuid();
        Assert.Equal(DeliveryOfferState.Pending, scheduler.Offer(request, id, sender, "one whole message", () => true).State);
        var result = await scheduler.DeliverNextAsync(id);
        if (wait is not null)
        {
            // #7798: no key went, so the send is offered again under a fresh id and waits for the background work to end.
            Assert.Equal(LaneResult.HandedOff, result);
            Assert.Contains((await console.ReadScreenAsync(100)).Rows!, row => row.Contains(wait, StringComparison.Ordinal));
            Assert.Empty(console.Text);
            Assert.Equal(0, console.Submits);
            Assert.Equal(DeliveryOfferState.Unconfirmed, scheduler.Query(request, id, sender).State);
            Assert.True(scheduler.HasPending(id));
        }
        else
        {
            Assert.Equal(LaneResult.HandedOff, result);
            Assert.Equal(1, console.Submits);
            Assert.Contains("one whole message", console.Text, StringComparison.Ordinal);
            Assert.Equal(DeliveryOfferState.Delivered, scheduler.Query(request, id, sender).State);
            Assert.False(scheduler.HasPending(id));
        }
    }
}
