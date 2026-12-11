using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    [Theory]
    [InlineData("own"), InlineData("foreign"), InlineData("foreign-ended"), InlineData("unknown"), InlineData("revoked"), InlineData("hash")]
    [InlineData("submit"), InlineData("submit-unknown"), InlineData("submit-fence"), InlineData("worker"), InlineData("worker-exited"), InlineData("worker-fence")]
    public async Task Interrupted_own_type_is_cleared_whole_type_gets_one_Enter_and_foreign_type_gets_none(string mode)
    {
        using var fixture = new Fixture(); const string id = "99999999-9999-4999-8999-999999999999";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100); await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { InterruptPaste = !mode.StartsWith("submit", StringComparison.Ordinal),
            InterruptSubmit = mode is "submit" or "submit-unknown", SubmitUnknown = mode is "unknown" or "submit-unknown", FingerprintWrong = mode == "hash" };
        var idle = true; var ended = false; var foreign = mode.StartsWith("foreign", StringComparison.Ordinal); var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((idle, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var gate = new DeliveryGate(); var logs = new List<string>();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero }, log: logs.Add);
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { }); ReplyResult? last = null;
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time) { Dispatch = async (request, ct) => last = await replier.ReplyAsync(request, cancellationToken: ct), TargetFailure = _ => ended ? "targetEnded" : null };
        source.QueueDeferral = scheduler.ReadDeferral;
        var sender = new DeliverySender("agent"); var current = true; var recovered = mode is "submit" or "submit-fence";
        // submit-fence: the host's final check refuses Enter after the paste, which proves no submit key went.
        if (mode == "submit-fence") console.AfterPaste = () => { current = false; console.AfterPaste = null; };
        var original = Guid.NewGuid(); scheduler.Offer(original, id, sender, "body", () => current);
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id)); current = true;
        fixture.Time.Advance(TimeSpan.FromSeconds(1)); var freshAt = fixture.Time.GetUtcNow();
        var fresh = Guid.NewGuid(); scheduler.Offer(fresh, id, sender, "fresh body", () => true);
        var read = scheduler.ReadDeferral(id)!; Assert.Equal(freshAt, read.OldestPendingAt); fixture.Time.Advance(TimeSpan.FromSeconds(1)); Assert.Equal(read, scheduler.ReadDeferral(id));
        if (foreign) console.Text += " other"; if (mode == "revoked") current = false;
        await source.RefreshAsync(); Assert.Equal((SessionStatus.Idle, SessionStatus.Idle, NotificationClass.Done), (source.Get(id)!.Status, source.GetForDelivery(id)!.Status, source.GetForDelivery(id)!.Class));
        Assert.Equal((NotificationClass.Done, source.GetForDelivery(id)!.ClassSince), (source.Get(id)!.Class, source.Get(id)!.ClassSince));
        Assert.Equal(scheduler.ReadDeferral(id), source.Get(id)!.QueueDeferral);
        var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (mode == "worker-exited") { worker.SetResult(); gate.MarkWorkerUncertain(worker.Task); } if (mode == "worker-fence") console.BeforeInject = () => gate.MarkWorkerUncertain(worker.Task);
        if (mode == "worker") { gate.TypingQueued = new(); await gate.WaitToTypeAsync(); }
        var resuming = scheduler.DeliverNextAsync(id);
        if (mode == "worker") { await gate.TypingQueued!.Task.WaitAsync(TimeSpan.FromSeconds(10)); gate.MarkWorkerUncertain(worker.Task); gate.DoneTyping(); }
        // #6110: a whole paste whose recovery Enter the transcript records ends delivered.
        var delivered = mode is "submit" or "submit-fence";
        Assert.Equal(delivered ? LaneResult.HandedOff : LaneResult.Waiting, await resuming);
        console.BeforeInject = null; worker.TrySetResult();
        Assert.Equal(mode == "worker-fence", logs.Any(l => l.EndsWith(" refused=fence", StringComparison.Ordinal)));
        Assert.Equal((recovered ? 1 : 0, recovered ? 1 : 0), (console.Submits, logs.Count(line => line.Contains("lane recovered", StringComparison.Ordinal))));
        if (mode is "own" or "worker-exited" or "worker")
        {
            if (mode == "worker") { Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); }
            Assert.Equal(("\u001b[1;5F\u0015", "", 0), (console.Cleared, console.Text, console.Submits));
            Assert.Single(logs, line => line.EndsWith("removed 12 owned characters", StringComparison.Ordinal));
            await screens.RefreshAsync(id); Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
            await screens.RefreshAsync(id); Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
            Assert.Equal((1, DeliveryOfferState.Unconfirmed, DeliveryOfferState.Delivered),
                (console.Submits, scheduler.Query(original, id, sender).State, scheduler.Query(fresh, id, sender).State));
            return;
        }
        if (delivered)
        { Assert.Equal(DeliveryOfferState.Delivered, scheduler.Query(original, id, sender).State); Fixture.Append(events, Copilot.TurnEnd(6)); console.Text = "";
            await source.RefreshAsync(); await screens.RefreshAsync(id); Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
            Assert.Equal((2, DeliveryOfferState.Delivered), (console.Submits, scheduler.Query(fresh, id, sender).State)); return; }
        current &= !foreign;
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); Assert.Equal(recovered ? 1 : 0, console.Submits);
        Assert.Equal((foreign ? "foreign-draft" : "composer-unverified", 1), (scheduler.ReadDeferral(id)!.LaneError, scheduler.ReadDeferral(id)!.PendingCount));
        Assert.Equal(scheduler.ReadDeferral(id)!.LaneError, scheduler.ReadDeferral(id)!.Reason); current |= foreign;
        if (recovered) Fixture.Append(events, Copilot.TurnEnd(6)); console.Text = ""; await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id)); Assert.Equal(1, scheduler.ReadDeferral(id)!.PendingCount);
        if (foreign) { console.Text = "later draft"; await screens.RefreshAsync(id); Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
            Assert.Equal("foreign-draft", scheduler.ReadDeferral(id)!.LaneError); console.Text = ""; await screens.RefreshAsync(id); }
        fixture.Time.Advance(TimeSpan.FromSeconds(11)); await source.RefreshAsync(); Assert.Equal((SessionStatus.Idle, NotificationClass.Done), (source.Get(id)!.Status, source.Get(id)!.Class));
        Assert.Equal(scheduler.ReadDeferral(id), source.Get(id)!.QueueDeferral);
        var third = Guid.NewGuid(); if (foreign) scheduler.Offer(third, id, sender, "third body", () => true);
        await screens.RefreshAsync(id); Assert.True(await scheduler.DeliverNextAsync(id) == LaneResult.HandedOff, last?.Reason + "\n" + string.Join("\n", logs));
        Assert.Equal((DeliveryOfferState.Unconfirmed, DeliveryOfferState.Delivered), (scheduler.Query(original, id, sender).State, scheduler.Query(fresh, id, sender).State));
        // #6806 (narrows the #6335 review, 47c26d49): a positive empty reading ends a parked draft error, busy or idle,
        // without waiting for the backlog to drain; the remaining item still waits for its own safe point.
        if (foreign) Assert.Null(scheduler.ReadDeferral(id)?.LaneError);
        if (mode == "foreign") { idle = false; console.Text = ""; await screens.RefreshAsync(id); Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
            Assert.Null(scheduler.ReadDeferral(id)?.LaneError); idle = true;
            console.Text = ""; await screens.RefreshAsync(id); Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id)); Assert.Equal(DeliveryOfferState.Delivered, scheduler.Query(third, id, sender).State); }
        // A target-ended drain of a parked backlog ends the episode too: a later queue's busy empty reading carries no stale error (#6335 review).
        if (mode == "foreign-ended") { ended = true; Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); ended = false;
            Assert.Equal(DeliveryOfferState.Dropped, scheduler.Query(third, id, sender).State); var fourth = Guid.NewGuid(); scheduler.Offer(fourth, id, sender, "fourth body", () => true);
            idle = false; console.Text = ""; await screens.RefreshAsync(id); Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); Assert.Null(scheduler.ReadDeferral(id)?.LaneError);
            idle = true; await screens.RefreshAsync(id); Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id)); Assert.Equal(DeliveryOfferState.Delivered, scheduler.Query(fourth, id, sender).State); }
        await source.RefreshAsync(); Assert.Null(source.Get(id)!.QueueDeferral); Assert.NotEqual(SessionStatus.Errored, source.Get(id)!.Status);
    }

    // #6806: a foreign-draft park is freed by the next timer look that proves the box empty, with no owner action. While the
    // target's turn runs the queue waits for idle as any queue does, but the lane is no longer parked, so it must not go on
    // reporting lane-parked/foreign-draft over an empty box until the whole backlog drains.
    [Fact]
    public async Task Foreign_draft_park_freed_by_an_empty_box_mid_turn_stops_reporting_a_foreign_draft()
    {
        using var fixture = new Fixture(); const string id = "99999999-9999-4999-8999-999999999999";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100); await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { InterruptPaste = true };
        var idle = true; var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((idle, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var gate = new DeliveryGate(); var logs = new List<string>();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero }, log: logs.Add);
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time) { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct) };
        var sender = new DeliverySender("agent");
        scheduler.Offer(Guid.NewGuid(), id, sender, "body", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        var queued = Guid.NewGuid(); scheduler.Offer(queued, id, sender, "queued body", () => true);
        console.Text += " other"; await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        Assert.Equal(("foreign-draft", true), (scheduler.ReadDeferral(id)!.LaneError, scheduler.CanResume(id)));
        // The box is emptied at the machine while the agent's turn runs on; only the pump's timer looks again.
        Fixture.Append(events, Copilot.User("next", 5), Copilot.TurnStart(6)); await source.RefreshAsync();
        idle = false; console.Footer = " Working \u00B7 esc interrupt"; console.Text = "";
        fixture.Time.Advance(TimeSpan.FromSeconds(2)); await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
        Assert.False(scheduler.CanResume(id));
        await screens.RefreshAsync(id); Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        Assert.Equal((0, "", true), (console.Submits, console.Text, scheduler.HasPending(id)));
        Assert.Null(scheduler.ReadDeferral(id)?.LaneError);
    }

    // #6110: the words are recorded only after the recovery look found a person's draft, or an empty box that freed the lane:
    // read from the transcript with no key, the draft left as it was. A freed lane is watched for 5 minutes only (aged).
    [Theory, InlineData(true, false), InlineData(false, false), InlineData(false, true)]
    public async Task A_parked_send_recorded_late_ends_delivered_without_a_key(bool draft, bool aged)
    {
        using var fixture = new Fixture(); const string id = "99999999-9999-4999-8999-999999999999";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100); await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { InterruptSubmit = true, SubmitUnknown = true }; var gate = new DeliveryGate();
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time); await screens.RefreshAsync(id);
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console, new ReplyOptions { CopilotHome = fixture.CopilotHome,
            PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.FromSeconds(10) });
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time) { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct) };
        var sender = new DeliverySender("agent"); var original = Guid.NewGuid(); scheduler.Offer(original, id, sender, "body", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        var words = console.Text; console.Text = draft ? "my own draft" : ""; await screens.RefreshAsync(id);
        Assert.Equal(draft ? LaneResult.Waiting : LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
        Assert.Equal((draft, DeliveryOfferState.Unconfirmed), (scheduler.CanResume(id), scheduler.Query(original, id, sender).State));
        if (aged) { fixture.Time.Advance(TimeSpan.FromMinutes(5)); }
        Fixture.Append(events, Copilot.User(words, 5)); Assert.True(scheduler.HasPending(id)); await scheduler.DeliverNextAsync(id);
        Assert.Equal((0, aged ? DeliveryOfferState.Unconfirmed : DeliveryOfferState.Delivered, draft ? "my own draft" : "", false),
            (console.Submits, scheduler.Query(original, id, sender).State, console.Text, scheduler.HasPending(id)));
    }
}
