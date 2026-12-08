using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // TypedDelivery contract, #6199: an interrupted paste left in the box while a background turn ran merged with the person's
    // later words. Busy with no turn generating, the recovery takes exactly ours back out (no Enter); a person's words after it
    // get no key; at idle our own prefix still gets the one fenced #6110 Enter. Under 80 columns the background footer hides
    // the shell and vim labels, so it waits; a clear refused before any key keeps ours owned for the next look.
    [Theory]
    [InlineData("background"), InlineData("busy"), InlineData("turn"), InlineData("typed"), InlineData("idle"), InlineData("narrow"), InlineData("refused")]
    public async Task An_interrupted_paste_is_removed_or_completed_and_a_persons_words_are_never_touched(string mode)
    {
        using var fixture = new Fixture(); const string id = "99999999-9999-4999-8999-999999999999";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100); await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { InterruptPaste = true };
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var gate = new DeliveryGate(); var logs = new List<string>();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero }, log: logs.Add);
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time) { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct) };
        var sender = new DeliverySender("agent"); var original = Guid.NewGuid(); scheduler.Offer(original, id, sender, "body text", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        var partial = console.Text; Assert.NotEmpty(partial);
        if (mode != "idle") { Fixture.Append(events, Copilot.TurnStart(5)); }
        const string background = " Waiting for background agents  ctrl+c clear input \u00B7 ctrl+q enqueue";
        console.Footer = mode is "background" or "typed" or "narrow" or "refused" ? background : mode == "turn" ? " Working \u00B7 esc interrupt" : null;
        if (mode == "typed") { console.Text += " and my own words"; }
        if (mode == "narrow") { console.Width = 60; }
        await source.RefreshAsync(); await screens.RefreshAsync(id);
        if (mode == "refused")
        {
            // A turn starts while the worker attaches: the clear's checks refuse it with nothing typed.
            console.Attached = () => { console.Footer = " Working \u00B7 esc interrupt"; console.Attached = null; };
            Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); Assert.Equal(partial, console.Text);
            console.Footer = background; await screens.RefreshAsync(id);
        }
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        var removed = mode is "background" or "busy" or "refused";
        Assert.Equal((removed ? "" : mode == "typed" ? partial + " and my own words" : mode == "idle" ? console.Text : partial, mode == "idle" ? 1 : 0),
            (console.Text, console.Submits));
        Assert.Equal(removed, logs.Any(l => l.Contains($"removed {partial.Length} owned characters", StringComparison.Ordinal)));
        Assert.Equal(mode == "idle", logs.Any(l => l.Contains("lane recovered", StringComparison.Ordinal)));
        Assert.Equal(mode == "typed" ? "foreign-draft" : "composer-unverified", scheduler.ReadDeferral(id)!.LaneError);
        if (!removed) { return; }
        // The next pass finds the box empty and frees the lane; the words are never typed again.
        await screens.RefreshAsync(id); Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
        Assert.Equal((0, "", DeliveryOfferState.Unconfirmed), (console.Submits, console.Text, scheduler.Query(original, id, sender).State));
    }
}
