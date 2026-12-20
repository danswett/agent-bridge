using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // TypedDelivery contract, #6199: an interrupted paste left in the box while a background turn ran merged with the person's
    // later words. Busy with no turn generating, the recovery takes exactly ours back out (no Enter); a person's words after it
    // get no key; at idle our own prefix is taken back too. Under 80 columns the background footer hides
    // the shell and vim labels, so it waits; a clear refused before any key keeps ours owned for the next look. "wrapped": the
    // whole words pasted and soft-wrapped over rows, Enter refused by the final check. "incident": the live state still idle
    // under the background footer. A clear fenced by authority, a question or an uncertain worker sends nothing and keeps
    // ours; a clear that may have sent part ("sent") gives ours up, so no later look types again. "spaced": a person turned a
    // wrap into a hard newline and a space, which Content's trimmed rows hide, so no key. Only Ctrl+End reaches a wrapped end.
    // "capped": a person's words before ours fill a row, and the window shrinks to four rows, where Copilot shows one input row
    // and scrolls theirs out above. The visible row reads exactly ours, but Ctrl+U would delete theirs too, so no key.
    // "lapsed" (#6307): authority lapses at the first readable look itself (a question answered, a status flicker); ours stays
    // owned, so a later look still takes it back out and an owner's reply is not refused over our own leftover words.
    // "unreadable" (#6307): idle, a row the reader does not know sits under the box (a picker, a notice) for many looks. No key
    // then, but ours stays owned, so the first look that reads the box again takes ours out and frees the lane.
    [Theory]
    [InlineData("background"), InlineData("busy"), InlineData("turn"), InlineData("typed"), InlineData("idle"), InlineData("narrow"), InlineData("refused")]
    [InlineData("wrapped"), InlineData("incident"), InlineData("authority"), InlineData("question"), InlineData("uncertain"), InlineData("sent"), InlineData("spaced")]
    [InlineData("capped"), InlineData("unreadable"), InlineData("lapsed"), InlineData("lapsed-foreign")]
    public async Task TypedDelivery_An_interrupted_paste_is_removed_or_completed_and_a_persons_words_are_never_touched(string mode)
    {
        using var fixture = new Fixture(); const string id = "99999999-9999-4999-8999-999999999999";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100); await using var source = fixture.Source(); await source.RefreshAsync();
        var current = true; var wrapped = mode is "wrapped" or "spaced";
        var console = new BatchConsole(events, "", "") { InterruptPaste = !wrapped, WordWrap = wrapped };
        if (wrapped) { console.AfterPaste = () => { current = false; console.AfterPaste = null; }; }
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var gate = new DeliveryGate(); var logs = new List<string>(); var clock = new ShiftedClock();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero, Time = clock }, log: logs.Add);
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time)
        { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct) };
        var sender = new DeliverySender("agent"); var original = Guid.NewGuid();
        scheduler.Offer(original, id, sender, wrapped ? string.Join(' ', Enumerable.Repeat("wrapped words", 12)) : "body text", () => current);
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id)); current = true;
        var partial = console.Text; Assert.NotEmpty(partial); Assert.Equal(wrapped, partial.Length > console.Width);
        if (mode == "spaced") { var cut = console.Width - 4; var at = cut + partial[cut..].LastIndexOf(' ', cut - 1); console.Text = partial = partial[..at] + "\n " + partial[(at + 1)..]; }
        if (mode is not ("idle" or "incident" or "unreadable")) { Fixture.Append(events, Copilot.TurnStart(5)); }
        const string background = " Waiting for background agents  ctrl+c clear input \u00B7 ctrl+q enqueue";
        console.Footer = mode is "busy" or "idle" ? null : mode == "unreadable" ? " \u25B8 src/notes.md" : mode == "turn" ? " Working \u00B7 esc interrupt" : background;
        if (mode == "typed") { console.Text += " and my own words"; }
        if (mode == "narrow") { console.Width = 60; }
        if (mode == "capped") { console.Text = partial = new string('p', console.Width - 4) + partial; console.Height = 4; }
        await source.RefreshAsync(); await screens.RefreshAsync(id);
        var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Each fence turns between the look's own checks and the clear's keys.
        console.BeforeInject = mode switch
        {
            "authority" => () => current = false,
            "question" => () =>
            {
                Fixture.Append(events, Copilot.Event("permission.requested", new { requestId = "r", permissionRequest = new { kind = "shell" } }, 6));
                Task.Run(() => source.RefreshAsync()).GetAwaiter().GetResult();
            }
            ,
            "uncertain" => () => gate.MarkWorkerUncertain(worker.Task),
            _ => null,
        };
        console.InterruptClear = mode == "sent";
        if (mode is "lapsed" or "lapsed-foreign")
        {
            current = false;
            if (mode == "lapsed-foreign") { console.Text = "a person's replacement draft"; }
            var before = console.Text;
            Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); Assert.Equal((before, 0, null), (console.Text, console.Submits, console.Cleared));
            if (mode == "lapsed") { Assert.Contains(logs, l => l.EndsWith(" refused=authority", StringComparison.Ordinal)); }
            console.Text = partial;
            current = true; await screens.RefreshAsync(id);
        }
        if (mode is "refused" or "authority" or "question" or "uncertain" or "sent")
        {
            // "refused": a turn starts while the worker attaches, so the clear's checks refuse it with nothing typed.
            if (mode == "refused") { console.Attached = () => { console.Footer = " Working \u00B7 esc interrupt"; console.Attached = null; }; }
            Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); Assert.Equal((partial, 0), (console.Text, console.Submits));
            Assert.Contains(logs, l => l.EndsWith(" refused=fence", StringComparison.Ordinal));
            if (mode == "question") { return; }
            console.BeforeInject = null; current = true; worker.TrySetResult();
            console.Footer = background; await screens.RefreshAsync(id);
        }
        if (mode == "unreadable")
        {
            for (var look = 0; look < 5; look++)
            { Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); Assert.Equal((partial, 0, (string?)null), (console.Text, console.Submits, console.Cleared)); }
            Assert.Contains(logs, l => l.EndsWith(" refused=unreadable", StringComparison.Ordinal));
            console.Footer = null; await screens.RefreshAsync(id);
        }
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        var removed = mode is not ("turn" or "typed" or "narrow" or "sent" or "spaced" or "capped" or "lapsed-foreign");
        Assert.Equal(removed ? "\u001b[1;5F\u0015" : null, console.Cleared);
        Assert.Equal((removed ? "" : mode == "typed" ? partial + " and my own words" : partial, 0),
            (console.Text, console.Submits));
        Assert.Equal(removed, logs.Any(l => l.Contains($"removed {partial.Length} owned characters", StringComparison.Ordinal)));
        Assert.DoesNotContain(logs, l => l.Contains("lane recovered", StringComparison.Ordinal));
        Assert.Equal(mode is "sent" or "lapsed-foreign", logs.Any(l => l.EndsWith(" refused=not-owned", StringComparison.Ordinal)));
        if (mode == "capped")
        {
            // A hold that lasts is named once, then again every ten minutes with the box's shape, so a lane held for hours shows in the log.
            Assert.Single(logs, l => l.Contains(" refused=capped lines=", StringComparison.Ordinal));
            Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
            Assert.Single(logs, l => l.Contains(" refused=capped", StringComparison.Ordinal));
            clock.Shift = TimeSpan.FromMinutes(10);
            Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
            Assert.Contains(logs, l => l.Contains(" refused=capped still lines=", StringComparison.Ordinal));
            Assert.Equal((partial, 0, (string?)null), (console.Text, console.Submits, console.Cleared));
        }
        Assert.Equal(mode is "typed" or "lapsed-foreign" ? "foreign-draft" : "composer-unverified", scheduler.ReadDeferral(id)!.LaneError);
        if (!removed) { return; }
        // The next pass finds the box empty and frees the lane; the original stays unconfirmed and, by owner decision (A), its
        // send waits to be offered again under a fresh id rather than being typed in that pass.
        await screens.RefreshAsync(id); Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
        Assert.Single(logs, l => l.Contains(" released: the box read empty after ours was taken out", StringComparison.Ordinal));
        Assert.Equal((0, "", DeliveryOfferState.Unconfirmed, true), (console.Submits, console.Text, scheduler.Query(original, id, sender).State, scheduler.HasPending(id)));
    }

    // TypedDelivery contract (live, Dec 13, 00:49): an interrupted paste's box read empty while a turn ran, and then showed ours
    // again. The empty read under a turn no longer spends the proof, so once the turn ends and ours is drawn again, it is taken
    // back out and the lane is freed, rather than left as composerNotEmpty for good. Nothing is typed or submitted.
    [Fact]
    public async Task TypedDelivery_A_box_read_empty_under_a_turn_keeps_ours_owned_so_ours_drawn_again_is_taken_back_out()
    {
        using var fixture = new Fixture(); const string id = "99999999-9999-4999-8999-999999999996";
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
        scheduler.Offer(Guid.NewGuid(), id, new DeliverySender("agent"), "body text", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        var partial = console.Text; Assert.NotEmpty(partial);
        // Mid-turn, the box reads empty: ours stays owned, the lane stays parked, and nothing is released.
        Fixture.Append(events, Copilot.TurnStart(5)); console.Footer = " Working \u00B7 esc interrupt"; console.Text = "";
        await source.RefreshAsync(); await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id)); Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        Assert.Single(logs, l => l.EndsWith(" refused=emptied-under-turn", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, l => l.Contains(" released: ", StringComparison.Ordinal));
        Assert.True(scheduler.CanResume(id));
        // The turn ends and ours is drawn again: still ours, so it is taken back out, then the empty box frees the lane.
        Fixture.Append(events, Copilot.TurnEnd(6)); console.Footer = null; console.Text = partial;
        await source.RefreshAsync(); await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        Assert.Equal(("", "\u001b[1;5F\u0015", 0), (console.Text, console.Cleared, console.Submits));
        Assert.Contains(logs, l => l.Contains($"removed {partial.Length} owned characters", StringComparison.Ordinal));
        await screens.RefreshAsync(id); Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
        Assert.Single(logs, l => l.Contains(" released: the box read empty after ours was taken out", StringComparison.Ordinal));
        Assert.False(scheduler.CanResume(id));
    }

    sealed class Residues : IPasteResidues
    {
        public readonly Dictionary<string, PasteResidue> Kept = [];
        public void Save(PasteResidue residue) => Kept[residue.Request] = residue;
        public void Drop(string session, string request) { if (Kept.TryGetValue(request, out var r) && r.Session == session) { Kept.Remove(request); } }
        public IReadOnlyList<PasteResidue> All() => [.. Kept.Values];
    }

    // TypedDelivery contract (#6401): an interrupted paste's proof is kept on disk, so after a host restart a clear-only recovery restored for
    // the same process takes exactly the host's words back out, never Enter, and frees the lane. "other": a record for another process start is
    // dropped and nothing parks. "changed": the process changes after the restore, so the park lets go with no key. "unseen": a session not
    // seen yet keeps its record for a later look. "raced": the process changes between the look's checks and the clear's keys, and the
    // recovery's own target fence stops the clear with nothing typed.
    [Theory, InlineData("same"), InlineData("other"), InlineData("changed"), InlineData("raced"), InlineData("unseen")]
    public async Task TypedDelivery_After_a_host_restart_the_kept_proof_takes_the_hosts_words_back_out_of_the_same_process_only(string mode)
    {
        using var fixture = new Fixture(); const string id = "99999999-9999-4999-8999-999999999995";
        var events = fixture.CopilotSession(id, 100); Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100); await using var source = fixture.Source(); await source.RefreshAsync();
        var console = new BatchConsole(events, "", "") { InterruptPaste = true };
        var screens = new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, console.Text.Length == 0)), fixture.Time);
        await screens.RefreshAsync(id);
        var kept = new Residues(); var logs = new List<string>();
        ReplyService Replier(DeliveryGate gate) => new(gate, source, fixture.Processes, console, console, console,
            new ReplyOptions { CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false, ConfirmTimeout = TimeSpan.Zero }, log: logs.Add) { Residues = kept };
        var first = Replier(new DeliveryGate());
        using (var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { }))
        {
            var scheduler = new DeliveryLaneScheduler(journal, new DeliveryGate(), screens.Get, (_, _, _) => throw new InvalidOperationException(),
                _ => { }, fixture.Time) { Dispatch = (request, ct) => first.ReplyAsync(request, cancellationToken: ct) };
            scheduler.Offer(Guid.NewGuid(), id, new DeliverySender("agent"), "body text", () => true);
            Assert.Equal(LaneResult.Unconfirmed, await scheduler.DeliverNextAsync(id));
        }
        var partial = console.Text; Assert.NotEmpty(partial);
        var residue = Assert.Single(kept.Kept.Values);
        Assert.Equal((id, 100, partial), (residue.Session, residue.ProcessId, residue.Words));
        // The host restarts: the in-memory recovery is gone, and only the kept proof remains.
        if (mode == "other") { kept.Kept[residue.Request] = residue = residue with { ProcessStarted = residue.ProcessStarted.AddSeconds(1) }; }
        if (mode == "unseen") { kept.Kept[residue.Request] = residue = residue with { Session = "99999999-9999-4999-8999-999999999990" }; }
        var gate = new DeliveryGate(); var restarted = Replier(gate);
        using var after = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var lane = new DeliveryLaneScheduler(after, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time) { Dispatch = (request, ct) => restarted.ReplyAsync(request, cancellationToken: ct) };
        var (resume, unseen) = restarted.ResumeResidue(residue);
        Assert.Equal(mode == "unseen", unseen);
        if (mode is "other" or "unseen")
        {
            Assert.Null(resume); Assert.Equal(mode == "unseen", kept.Kept.ContainsKey(residue.Request));
            Assert.Equal((partial, (string?)null), (console.Text, console.Cleared));
            return;
        }
        Assert.True(lane.ParkResidue(id, resume!));
        Assert.Contains(id, lane.PendingTargets());
        if (mode == "changed") { fixture.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0.AddSeconds(-1)); await source.RefreshAsync(); }
        await screens.RefreshAsync(id);
        if (mode == "raced")
        {
            console.BeforeInject = () => { fixture.Processes.Run(AgentKind.Copilot, 100, startedAt: Fixture.T0.AddSeconds(-1)); Task.Run(() => source.RefreshAsync()).GetAwaiter().GetResult(); };
            Assert.Equal(LaneResult.Waiting, await lane.DeliverNextAsync(id));
            Assert.Equal((partial, (string?)null, 0), (console.Text, console.Cleared, console.Submits));
            Assert.Contains(logs, l => l.EndsWith(" refused=fence", StringComparison.Ordinal));
            return;
        }
        await screens.RefreshAsync(id);
        if (mode == "changed")
        {
            Assert.Equal(LaneResult.HandedOff, await lane.DeliverNextAsync(id));
            Assert.Equal((partial, (string?)null, 0, false, 0), (console.Text, console.Cleared, console.Submits, lane.CanResume(id), kept.Kept.Count));
            Assert.Contains(logs, l => l.Contains(" released: the session is in another process since the host restarted", StringComparison.Ordinal));
            return;
        }
        Assert.Equal(LaneResult.Waiting, await lane.DeliverNextAsync(id));
        Assert.Equal(("", "\u001b[1;5F\u0015", 0), (console.Text, console.Cleared, console.Submits));
        Assert.Contains(logs, l => l.Contains($"removed {partial.Length} owned characters", StringComparison.Ordinal));
        await screens.RefreshAsync(id); Assert.Equal(LaneResult.HandedOff, await lane.DeliverNextAsync(id));
        Assert.Equal((false, 0), (lane.CanResume(id), kept.Kept.Count));
    }
    // Real timers (the paste's own redraw waits run), with the clock read moved on: the recovery's ten-minute re-log is reached at once.
    sealed class ShiftedClock : TimeProvider
    {
        public TimeSpan Shift;
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Shift;
        public override long GetTimestamp() => base.GetTimestamp() + (long)(Shift.TotalSeconds * TimestampFrequency);
    }
}
