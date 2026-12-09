using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // #6307 (folded into #6335), ENG238C repro: the worker wrote the whole body, then the composer kept only its start (739
    // characters live), and every later look kept that prefix "still drawing", so it sat in the box for good. The same start on two
    // looks is not drawing: exactly that prefix is taken back out, no Enter, and the words are never typed again.
    [Theory]
    [InlineData(false), InlineData(true)]
    public async Task A_whole_write_the_composer_cut_short_is_removed_not_left_or_retyped(bool wrapped)
    {
        using var fixture = new Fixture(); const string id = "99999999-9999-4999-8999-999999999998";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100); await using var source = fixture.Source(); await source.RefreshAsync();
        var words = wrapped ? string.Join(' ', Enumerable.Repeat("wrapped words", 60)) : "body text the composer cut short";
        // A box at its line cap may hide a person's rows above, so the wrapped start stays under it (UnderCap).
        var cut = wrapped ? 300 : 13;
        var console = new BatchConsole(events, "", "") { WordWrap = wrapped };
        var typed = "";
        console.AfterPaste = () =>
        {
            typed = console.Text; while (char.IsWhiteSpace(typed[cut - 1])) { cut--; }
            console.Text = typed[..cut]; console.AfterPaste = null;
        };
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var gate = new DeliveryGate(); var logs = new List<string>();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero }, log: logs.Add);
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time) { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct) };
        var sender = new DeliverySender("agent"); var original = Guid.NewGuid();
        scheduler.Offer(original, id, sender, words, () => true);
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        var partial = console.Text; Assert.Equal(cut, partial.Length); Assert.True(typed.Length > cut && typed.StartsWith(partial, StringComparison.Ordinal));
        Assert.Equal(0, console.Submits);
        // The first look may still be a redraw; the second sees the same start and takes it back.
        await screens.RefreshAsync(id); Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        Assert.Equal(partial, console.Text);
        await screens.RefreshAsync(id); Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        Assert.Equal(("", "\u001b[1;5F\u0015", 0), (console.Text, console.Cleared, console.Submits));
        Assert.Contains(logs, l => l.Contains($"removed {cut} owned characters", StringComparison.Ordinal));
        await screens.RefreshAsync(id); Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
        Assert.Equal((0, "", DeliveryOfferState.Unconfirmed), (console.Submits, console.Text, scheduler.Query(original, id, sender).State));
    }
}
