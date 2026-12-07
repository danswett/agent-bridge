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
    [InlineData("newline"), InlineData("split"), InlineData("leading"), InlineData("wrapped"), InlineData("between"), InlineData("busy-truncated"), InlineData("confirm-truncated")]
    [InlineData("confirm-restored"), InlineData("late-truncated"), InlineData("scan-restored"), InlineData("scan-restored-partial")]
    // #5993: changed while the worker starts and attaches, after Proceed and before the Enter.
    [InlineData("attach-revoked"), InlineData("attach-recorded"), InlineData("attach-uncertain")]
    public async Task Unrecorded_whole_handoff_gets_one_fenced_Enter_only_on_its_own_text_and_never_after_a_record(string mode)
    {
        using var fixture = new Fixture(); const string id = "88888888-8888-4888-8888-888888888888";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100); await using var source = fixture.Source(); await source.RefreshAsync();
        // One drawn row is the only exact read; the same text wrapped at 100 columns fails closed.
        var console = new BatchConsole(events, "", "") { SwallowEnter = true, Width = mode == "wrapped" ? 100 : 200 };
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var gate = new DeliveryGate(); var logs = new List<string>(); var late = mode == "late-truncated";
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions
            {
                CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero,
                LateWatch = late ? TimeSpan.FromMinutes(1) : TimeSpan.Zero, LateLook = TimeSpan.FromMilliseconds(20),
            }, log: m => { lock (logs) logs.Add(m); });
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { }); ReplyResult? last = null;
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time) { Dispatch = async (request, ct) => last = await replier.ReplyAsync(request, cancellationToken: ct) };
        source.QueueDeferral = scheduler.ReadDeferral;
        var sender = new DeliverySender("agent"); var current = true; var original = Guid.NewGuid();
        scheduler.Offer(original, id, sender, "body", () => current);
        if (mode == "confirm-truncated")
        {
            // Seen during the confirmation wait, then truncated back before the recovery read: relinquished for good.
            var length = new FileInfo(events).Length;
            console.AfterInject = () => { Fixture.Append(events, Copilot.Event("session.info", new { message = "x" }, 5)); console.AfterInject = null; };
            replier.TranscriptOpened = () =>
            {
                using (var file = new FileStream(events, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) file.SetLength(length);
                replier.TranscriptOpened = null;
            };
            Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
            Assert.True(last!.ResumeHandoff is null && console.Submits == 1, last.Reason);
            return;
        }
        if (mode == "confirm-restored")
        {
            // Seen shorter during the confirmation wait, then restored byte for byte before the recovery read: relinquished for good.
            console.AfterInject = () =>
            {
                var bytes = File.ReadAllBytes(events);
                using (var file = new FileStream(events, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) file.SetLength(bytes.Length - 1);
                replier.TranscriptOpened = () => { File.WriteAllBytes(events, bytes); replier.TranscriptOpened = null; };
                console.AfterInject = null;
            };
            Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
            Assert.True(last!.ResumeHandoff is null && console.Submits == 1, last.Reason);
            return;
        }

        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        Assert.True(last!.ResumeHandoff is not null, last.Reason + "\n" + string.Join("\n", logs));
        Assert.Equal(("composer-unverified", 1), (scheduler.ReadDeferral(id)!.LaneError, console.Submits));
        var typed = console.Text;
        if (mode == "foreign") console.Text += " other";
        if (mode == "recorded") Fixture.Append(events, Copilot.User(typed, 5));
        if (mode == "advanced") Fixture.Append(events, Copilot.Event("session.info", new { message = "x" }, 5));
        if (mode.StartsWith("scan-restored", StringComparison.Ordinal))
        {
            // r4831281962: seen only by the recovery's first, keyless read for the record, then put back before Unrecorded() measures.
            var bytes = File.ReadAllBytes(events);
            if (mode == "scan-restored") Fixture.Append(events, Copilot.Event("session.info", new { message = "x" }, 5));
            else File.AppendAllText(events, "{\"type\":\"session.info\"");
            replier.TranscriptOpened = () => { File.WriteAllBytes(events, bytes); replier.TranscriptOpened = null; };
        }
        if (mode == "late") console.BeforeInject = () => { Fixture.Append(events, Copilot.User(typed, 5)); console.BeforeInject = null; };
        if (mode == "revoked") current = false;
        var exited = new TaskCompletionSource();
        console.Attached = mode switch
        {
            "attach-revoked" => () => current = false,
            "attach-recorded" => () => Fixture.Append(events, Copilot.User(typed, 5)),
            "attach-uncertain" => () => gate.MarkWorkerUncertain(exited.Task),
            _ => null,
        };
        // Person edits the loose Holds forgives (a hard newline at a space or mid-word, a leading space) must not get the Enter.
        if (mode == "newline") console.Text = typed[..typed.IndexOf(' ')] + "\n" + typed[(typed.IndexOf(' ') + 1)..];
        if (mode == "split") console.Text = typed.Insert(2, "\n");
        if (mode == "leading") console.Text = " " + typed;
        if (late)
        {
            // Recorded after the confirmation timed out, seen by the late watch, then truncated back: relinquished for good.
            var length = new FileInfo(events).Length; Fixture.Append(events, Copilot.User(typed, 5));
            await HostWait.UntilAsync(() => { lock (logs) return logs.Any(l => l.Contains(" late: recorded", StringComparison.Ordinal)); }, "the late watch to see the record");
            using (var file = new FileStream(events, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) file.SetLength(length);
        }
        // A record appended after the final fence opened the transcript, before it measured it.
        if (mode == "between") console.BeforeInject = () =>
        {
            replier.TranscriptOpened = () => { Fixture.Append(events, Copilot.User(typed, 5)); replier.TranscriptOpened = null; };
            console.BeforeInject = null;
        };
        if (mode == "busy-truncated")
        {
            // Seen advanced while busy, then truncated back to the very same bytes: still relinquished.
            var length = new FileInfo(events).Length; Fixture.Append(events, Copilot.TurnStart(5));
            await source.RefreshAsync(); await screens.RefreshAsync(id);
            Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); Assert.Equal(1, console.Submits);
            using (var file = new FileStream(events, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) file.SetLength(length);
        }
        await source.RefreshAsync(); await screens.RefreshAsync(id);

        var own = mode == "own";
        // #6110: once the transcript records the words, the parked send ends delivered rather than unconfirmed; recorded before
        // the resume, it is read from the transcript with no claim and no key.
        var recorded = mode is "own" or "recorded" or "late" or "between" or "attach-recorded";
        if (mode == "recorded") { Assert.Equal((LaneResult.HandedOff, 1, DeliveryOfferState.Delivered),
            (await scheduler.DeliverNextAsync(id), console.Submits, scheduler.Query(original, id, sender).State)); return; }
        Assert.Equal(own ? LaneResult.HandedOff : LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        Assert.Equal((own ? 2 : 1, own ? 1 : 0), (console.Submits, logs.Count(line => line.Contains("lane recovered", StringComparison.Ordinal))));
        if (own)
        {
            Assert.Single(AgentBridge.Host.Delivery.Copilot.CopilotPrompts.Since(events, 0).Prompts, p => p.Content == typed);
            Assert.Equal(DeliveryOfferState.Delivered, scheduler.Query(original, id, sender).State);
            await source.RefreshAsync(); await screens.RefreshAsync(id); await scheduler.DeliverNextAsync(id); Assert.Equal(2, console.Submits); return;
        }
        if (mode.StartsWith("attach-", StringComparison.Ordinal)) Assert.Contains(logs, l => l.EndsWith(" refused=fence", StringComparison.Ordinal));
        Assert.Equal(mode == "foreign" ? "foreign-draft" : "composer-unverified", scheduler.ReadDeferral(id)!.LaneError);

        // Never a second Enter within the attempt, whatever the box still shows; a record made meanwhile is read as delivered.
        Assert.Equal(recorded ? LaneResult.HandedOff : LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); Assert.Equal(1, console.Submits);
        if (recorded) { Assert.Equal(DeliveryOfferState.Delivered, scheduler.Query(original, id, sender).State); return; }
        current = true; console.Text = ""; exited.SetResult(); await screens.RefreshAsync(id);
        Assert.True(await scheduler.DeliverNextAsync(id) == LaneResult.HandedOff, last?.Reason + "\n" + string.Join("\n", logs));
        Assert.Equal(1, console.Submits);
        Assert.Equal(DeliveryOfferState.Unconfirmed, scheduler.Query(original, id, sender).State);
    }

    [Fact]
    public void A_transcript_given_another_creation_time_is_not_the_file_marked()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{}\n");
            var mark = AgentBridge.Host.Delivery.Copilot.JsonlMark.Of(path, 3);
            File.SetCreationTimeUtc(path, File.GetCreationTimeUtc(path).AddDays(-1));
            using var stream = AgentBridge.Host.Delivery.Copilot.Jsonl.Open(path)!;
            Assert.False(mark.Holds(stream));
        }
        finally { File.Delete(path); }
    }
}
