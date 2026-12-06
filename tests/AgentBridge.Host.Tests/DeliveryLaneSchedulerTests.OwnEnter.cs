using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // Plan item 4(a), owner Q2 Dec 6: a whole handoff whose Enter went unrecorded gets ONE more fenced Enter on its own text.
    [Theory]
    [InlineData("own"), InlineData("foreign"), InlineData("recorded"), InlineData("late"), InlineData("revoked"), InlineData("advanced")]
    public async Task Unrecorded_whole_handoff_gets_one_fenced_Enter_only_on_its_own_text_and_never_after_a_record(string mode)
    {
        using var fixture = new Fixture(); const string id = "88888888-8888-4888-8888-888888888888";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100); await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { SwallowEnter = true };
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var gate = new DeliveryGate(); var logs = new List<string>();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero }, log: logs.Add);
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { }); ReplyResult? last = null;
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time) { Dispatch = async (request, ct) => last = await replier.ReplyAsync(request, cancellationToken: ct) };
        source.QueueDeferral = scheduler.ReadDeferral;
        var sender = new DeliverySender("agent"); var current = true; var original = Guid.NewGuid();
        scheduler.Offer(original, id, sender, "body", () => current);

        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        Assert.True(last!.ResumeHandoff is not null, last.Reason + "\n" + string.Join("\n", logs));
        Assert.Equal(("composer-unverified", 1), (scheduler.ReadDeferral(id)!.LaneError, console.Submits));
        var typed = console.Text;
        if (mode == "foreign") console.Text += " other";
        if (mode == "recorded") Fixture.Append(events, Copilot.User(typed, 5));
        if (mode == "advanced") Fixture.Append(events, Copilot.Event("session.info", new { message = "x" }, 5));
        if (mode == "late") console.BeforeInject = () => { Fixture.Append(events, Copilot.User(typed, 5)); console.BeforeInject = null; };
        if (mode == "revoked") current = false;
        await source.RefreshAsync(); await screens.RefreshAsync(id);

        var own = mode == "own";
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        Assert.Equal((own ? 2 : 1, own ? 1 : 0), (console.Submits, logs.Count(line => line.Contains("lane recovered", StringComparison.Ordinal))));
        Assert.Equal(mode == "foreign" ? "foreign-draft" : "composer-unverified", scheduler.ReadDeferral(id)!.LaneError);
        if (own) Assert.Single(AgentBridge.Host.Delivery.Copilot.CopilotPrompts.Since(events, 0).Prompts, p => p.Content == typed);

        // Never a second Enter within the attempt, whatever the box still shows.
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); Assert.Equal(own ? 2 : 1, console.Submits);
        current = true; console.Text = ""; await screens.RefreshAsync(id);
        Assert.True(await scheduler.DeliverNextAsync(id) == LaneResult.HandedOff, last?.Reason + "\n" + string.Join("\n", logs));
        Assert.Equal(own ? 2 : 1, console.Submits);
        Assert.Equal(DeliveryOfferState.Unconfirmed, scheduler.Query(original, id, sender).State);
    }
}
