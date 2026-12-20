using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    [Theory]
    [InlineData("blank-row"), InlineData("hard-break"), InlineData("leading-space")]
    [InlineData("person-edit"), InlineData("partial"), InlineData("authority"), InlineData("question")]
    [InlineData("authority-before-paste"), InlineData("question-before-paste")]
    [InlineData("unchanged"), InlineData("soft-wrap"), InlineData("column-wrap")]
    [InlineData("plain-unchanged"), InlineData("plain-soft-wrap"), InlineData("plain-hard-break"), InlineData("plain-leading-space")]
    public async Task TypedDelivery_A_Copilot_handoff_checks_whole_text_and_attach_time_authority_without_retyping(string variant)
    {
        using var fixture = new Fixture();
        const string id = "77777777-7777-4777-8777-777777777777";
        var plain = variant.StartsWith("plain-", StringComparison.Ordinal);
        var change = plain ? variant[6..] : variant;
        var wrapped = change.EndsWith("-wrap", StringComparison.Ordinal);
        var words = wrapped ? new string('a', 100) + " body  " + new string('b', 100) + " body" : "complete message body";
        var events = fixture.CopilotSession(id, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { Width = wrapped ? 100 : 200, WordWrap = change != "column-wrap", Plain = plain };
        var pastes = 0;
        console.AfterPaste = () =>
        {
            pastes++;
            console.Text = change switch
            {
                "blank-row" => "complete\n\nmessage body",
                "hard-break" => "complete\nmessage body",
                "leading-space" => " " + words,
                "person-edit" => words + " my draft",
                "partial" => "complete",
                _ => words,
            };
        };
        var beforePaste = change.EndsWith("-before-paste", StringComparison.Ordinal);
        console.Attached = () =>
        {
            if (console.Text.Length == 0 && !beforePaste) { return; }
            if (change.StartsWith("authority", StringComparison.Ordinal)) { console.Current = false; }
            if (change.StartsWith("question", StringComparison.Ordinal))
            {
                Fixture.Append(events, Copilot.Event("permission.requested",
                    new
                    {
                        requestId = "q",
                        permissionRequest = new { kind = "shell" }
                    }, 4));
            }
        };
        var replier = new ReplyService(new DeliveryGate(), source, fixture.Processes, console, console, console,
            new ReplyOptions
            {
                CopilotHome = fixture.CopilotHome,
                PlatformSupported = true,
                PreRead = false,
                ConfirmTimeout = TimeSpan.Zero
            });
        var request = new ReplyRequest
        {
            Id = id,
            Request = Guid.NewGuid().ToString("D"),
            Text = words,
            HandoffText = () => words,
            StillCurrent = () => console.Current,
            RequireIdle = true,
        };
        var result = await replier.ReplyAsync(request);
        var success = change == "unchanged" || wrapped;
        Assert.Equal(beforePaste ? AnswerOutcome.Stale : success ? AnswerOutcome.Delivered : AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Equal(beforePaste ? ReplyKeyDisposition.NoKeysSent : ReplyKeyDisposition.MayHaveBeenSent, result.KeyDisposition);
        Assert.Equal(success ? 1 : 0, console.Submits);
        Assert.Null(console.Cleared);
        var left = console.Text;
        Assert.Equal(result, await replier.ReplyAsync(request));
        Assert.Equal(left, console.Text);
        Assert.Equal(beforePaste ? 0 : 1, pastes);
        Assert.Equal(success ? 1 : 0, console.Submits);
        if (!success) { Assert.DoesNotContain(AgentBridge.Host.Delivery.Copilot.CopilotPrompts.Since(events, 0).Prompts, p => p.Content == left); }
    }

    // #6307 (folded into #6335), ENG238C repro: the worker wrote the whole body, then the composer kept only its start (739
    // characters live), and every later look kept that prefix "still drawing", so it sat in the box for good. The same start on two
    // looks is not drawing: exactly that prefix is taken back out, no Enter, and the words are never typed again.
    [Theory]
    [InlineData(false), InlineData(true)]
    public async Task TypedDelivery_A_whole_write_the_composer_cut_short_is_removed_not_left_or_retyped(bool wrapped)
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

    // #6436 review r4854293571: the same start on two looks only names what a clear may take; it never replaces the proof. When
    // that clear is refused busy or its fence stops it before any key, and the renderer then shows the whole words again, they are
    // still ours: one recovery Enter, never a foreign draft.
    [Theory]
    [InlineData("busy"), InlineData("fence")]
    public async Task TypedDelivery_A_cut_start_whose_clear_did_not_happen_keeps_the_whole_words_owned(string mode)
    {
        using var fixture = new Fixture(); const string id = "99999999-9999-4999-8999-999999999997";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100); await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", ""); var typed = "";
        console.AfterPaste = () => { typed = console.Text; console.Text = typed[..13].TrimEnd(' '); console.AfterPaste = null; };
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var gate = new DeliveryGate(); var logs = new List<string>();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero, RecoverySettle = TimeSpan.Zero }, log: logs.Add);
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time) { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct) };
        var sender = new DeliverySender("agent"); var original = Guid.NewGuid(); var current = true;
        scheduler.Offer(original, id, sender, "body text the composer cut short", () => current);
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        var partial = console.Text; Assert.Equal(0, console.Submits);
        await screens.RefreshAsync(id); Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        // The second look sees the same start, but the clear does not happen.
        if (mode == "busy") console.Footer = " Working \u00B7 esc interrupt";
        else console.BeforeInject = () => { current = false; console.BeforeInject = null; };
        await screens.RefreshAsync(id); Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        Assert.Equal((partial, null, 0), (console.Text, console.Cleared, console.Submits));
        Assert.Contains(logs, l => l.EndsWith(mode == "busy" ? " refused=busy" : " refused=fence", StringComparison.Ordinal));
        // The renderer draws the whole words again.
        console.Footer = null; current = true; console.Text = typed;
        await source.RefreshAsync(); await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); // P0: the whole words seen once only start the settle window
        fixture.Time.Advance(AgentBridge.Host.Delivery.ReplyService.SettleTime); await screens.RefreshAsync(id);
        Assert.True(await scheduler.DeliverNextAsync(id) == LaneResult.HandedOff, string.Join("\n", logs));
        Assert.Equal((1, null, DeliveryOfferState.Delivered), (console.Submits, console.Cleared, scheduler.Query(original, id, sender).State));
        Assert.Single(logs, l => l.Contains("lane recovered", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, l => l.EndsWith(" refused=not-holds", StringComparison.Ordinal));
    }

    // #6436 review r4854293571: an unrecorded whole handoff owns only its whole words, so a start held over two looks is never
    // cut down to; when the whole words show again, its one recovery Enter still goes.
    [Fact]
    public async Task TypedDelivery_An_unrecorded_whole_handoff_shown_cut_then_whole_gets_its_one_recovery_Enter()
    {
        using var fixture = new Fixture(); const string id = "88888888-8888-4888-8888-888888888887";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100); await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { SwallowEnter = true, Width = 200 };
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var gate = new DeliveryGate(); var logs = new List<string>();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero,
                LateWatch = TimeSpan.Zero }, log: m => { lock (logs) logs.Add(m); });
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time) { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct) };
        source.QueueDeferral = scheduler.ReadDeferral;
        var sender = new DeliverySender("agent"); var original = Guid.NewGuid();
        scheduler.Offer(original, id, sender, "body", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id)); Assert.Equal(1, console.Submits);
        var typed = console.Text; console.Text = typed[..(typed.Length / 2)].TrimEnd(' ');
        for (var look = 0; look < 2; look++)
        {
            await source.RefreshAsync(); await screens.RefreshAsync(id);
            Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); Assert.Equal(1, console.Submits);
        }
        console.Text = typed;
        await source.RefreshAsync(); await screens.RefreshAsync(id);
        Assert.True(await scheduler.DeliverNextAsync(id) == LaneResult.HandedOff, string.Join("\n", logs));
        Assert.Equal((2, DeliveryOfferState.Delivered), (console.Submits, scheduler.Query(original, id, sender).State));
        Assert.Single(AgentBridge.Host.Delivery.Copilot.CopilotPrompts.Since(events, 0).Prompts, p => p.Content == typed);
    }
}
