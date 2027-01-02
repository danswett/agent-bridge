using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

public sealed class StopDeadlineTests(ITestOutputHelper output)
{
    const string Id = "77777777-7777-4777-8777-777777777777";
    const int Pid = 700;
    static readonly DateTimeOffset Started = Fixture.T0.AddHours(-1);
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_enforces_its_deadline_even_when_exit_injection_does_not_finish(bool agentError) =>
        await CheckDeadlineAsync(agentError);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unproven_worker_keeps_the_PID_handle_and_typing_fence_until_it_is_proven_gone(bool faultedProof) =>
        await CheckDeadlineAsync(false, faultedProof);

    [Fact]
    public async Task A_stop_waiting_for_another_delivery_times_out_without_termination() =>
        await CheckDeadlineAsync(false, typingBusy: true);

    [Fact]
    public async Task A_queued_stop_gets_a_full_grace_period_after_acquiring_the_typing_slot() =>
        await CheckDeadlineAsync(false, queued: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_never_terminates_while_another_failed_worker_is_unproven(bool tracked) =>
        await CheckDeadlineAsync(false, typingBusy: true, otherWorker: tracked ? "tracked" : "unknown");

    [Fact]
    public async Task Stop_keeps_the_held_process_after_an_injector_exception_with_no_exit_proof() =>
        await CheckDeadlineAsync(false, unknownException: true);

    [Fact]
    public async Task Stop_during_a_departure_exclusion_ends_the_process_without_typing() =>
        await CheckDeadlineAsync(false, departureBlocked: true);

    [Fact]
    public async Task Stop_during_a_committed_departure_is_busy_and_opens_nothing() =>
        await CheckDeadlineAsync(false, departureBlocked: true, committed: true);

    [Theory, InlineData("draft"), InlineData("handoff"), InlineData("unreadable"), InlineData("late")]
    [InlineData("repaint"), InlineData("input-repaint"), InlineData("mode-repaint"), InlineData("footer-repaint")]
    public async Task An_occupied_or_unverified_input_box_voids_the_stop_without_keys_and_the_next_stop_ends(string composer)
    {
        foreach (var person in new[] { true, false })
        {
            using var f = new Fixture();
            var repaint = composer.EndsWith("repaint", StringComparison.Ordinal);
            var events = f.CopilotSession(Id, Pid);
            Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
            if (!person || !repaint) { Fixture.Append(events, Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4)); }
            f.Processes.Run(AgentKind.Copilot, Pid, startedAt: Started);
            await using var source = f.Source();
            await source.RefreshAsync();
            var injector = new StalledInjector { Keys = true, Screen = composer == "unreadable" ? null : composer == "draft" ? StalledInjector.Draft : StalledInjector.Empty, Worker = composer == "handoff" ? StalledInjector.Draft : null };
            if (repaint)
            {
                injector.Screen = ["Progress frame A", .. StalledInjector.Empty]; injector.Worker = [.. injector.Screen];
                injector.Worker[composer == "input-repaint" ? 2 : composer == "repaint" ? 0 : 4] =
                    composer == "input-repaint" ? "\u276F person's draft" : composer == "mode-repaint" ? "Shell \u00B7 / commands" : composer == "footer-repaint" ? "/ commands \u00B7 ? help" : "Progress frame B";
            }
            var (gate, control, calls, voids) = (new DeliveryGate(), new Control(f), 0, 0);
            // The confirm window is measured on the wall clock between the two presses, which a loaded runner can stretch past the
            // default 10 s and so ask again (https://github.com/danswett/agent-bridge/issues/8030); lapse is not what this test is about.
            var stopper = new StopService(gate, source, f.Processes, new NoBridge(), injector, control, new StopOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = Bound, TerminateWait = Bound, ConfirmWindow = TimeSpan.FromMinutes(5) });
            string? confirm = null;
            Task<StopResult> Stop() => stopper.StopAuditedAsync(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString("D"), Confirm = confirm }, (_, _) =>
            { if (++calls == (person ? 1 : 2) && composer == "late") { injector.Screen = StalledInjector.Draft; } return true; }, personConfirmation: person, voidDispatch: () => voids++);
            if (person && repaint) { var first = await Stop(); Assert.Equal(StopOutcome.Confirm, first.Outcome); confirm = first.Confirm; }
            var refused = await Stop();
            if (composer is "repaint" or "footer-repaint") { Assert.Equal((StopOutcome.Ended, 1, 1, 0, 0), (refused.Outcome, injector.Writes, control.Terminations, voids, control.Handles)); continue; }
            Assert.Equal((StopOutcome.Refused, StopService.ComposerRefusal, 1), (refused.Outcome, refused.Reason, voids));
            Assert.Equal((0, 0, 0, person && repaint ? SessionStatus.Working : SessionStatus.Idle), (injector.Writes, control.Terminations, control.Handles, source.Get(Id)!.Status));
            using (var quiet = gate.TryExclude(TimeSpan.FromSeconds(30), out _)) { Assert.NotNull(quiet); }
            (injector.Screen, injector.Worker, injector.Exit) = (StalledInjector.Empty, null, () => { control.Exited = true; f.Processes.Exit(AgentKind.Copilot, Pid); });
            if (person && repaint) { confirm = (await Stop()).Confirm; }
            Assert.Equal((StopOutcome.Ended, 1, 0, 1), ((await Stop()).Outcome, injector.Writes, control.Terminations, voids));
        }
    }

    // Owner Dec 12 (B): a session an agent launched is ended untyped when its box is occupied or unverified, never refused.
    [Theory, InlineData("draft", true), InlineData("unreadable", true), InlineData("draft", false)]
    public async Task An_agent_launched_session_with_an_occupied_or_unverified_box_is_terminated_without_keys(string composer, bool person)
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, Pid);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        f.Processes.Run(AgentKind.Copilot, Pid, startedAt: Started);
        await using var source = f.Source();
        await source.RefreshAsync();
        var injector = new StalledInjector { Keys = true, Screen = composer == "draft" ? StalledInjector.Draft : null };
        var (control, voids) = (new Control(f), 0);
        var stopper = new StopService(new DeliveryGate(), source, f.Processes, new NoBridge(), injector, control,
            new StopOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = Bound, TerminateWait = Bound }) { AgentLaunched = id => id == Id };
        var result = await stopper.StopAuditedAsync(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString("D") }, (_, _) => true,
            personConfirmation: person, voidDispatch: () => voids++);
        Assert.Equal((StopOutcome.Ended, true, 0, 1, 0), (result.Outcome, result.Forced, injector.Writes, control.Terminations, voids));
    }

    // #10242: the person's End on a headless session (no console box they can see) ends it untyped, as fleet end does, never refused.
    [Theory, InlineData("draft"), InlineData("unreadable")]
    public async Task A_person_end_of_a_headless_session_with_an_occupied_or_unverified_box_is_terminated_without_keys(string composer)
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, Pid);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        f.Processes.Run(AgentKind.Copilot, Pid, startedAt: Started);
        await using var source = f.Source();
        await source.RefreshAsync();
        var injector = new StalledInjector { Keys = true, Screen = composer == "draft" ? StalledInjector.Draft : null };
        var (control, voids) = (new Control(f), 0);
        var stopper = new StopService(new DeliveryGate(), source, f.Processes, new NoBridge(), injector, control,
            new StopOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = Bound, TerminateWait = Bound })
            { AgentLaunched = _ => false, Headless = id => id == Id };
        var result = await stopper.StopAuditedAsync(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString("D") }, (_, _) => true,
            personConfirmation: true, voidDispatch: () => voids++);
        Assert.Equal((StopOutcome.Ended, true, 0, 1, 0), (result.Outcome, result.Forced, injector.Writes, control.Terminations, voids));
    }

    // Chief (Dec 15): an end that leaves a draft untyped keeps its text for the person to recover, never submitted; nothing is kept when the box
    // could not be read.
    [Theory, InlineData("draft"), InlineData("unreadable")]
    public async Task An_end_that_leaves_a_draft_untyped_keeps_its_text(string composer)
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, Pid);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        f.Processes.Run(AgentKind.Copilot, Pid, startedAt: Started);
        await using var source = f.Source();
        await source.RefreshAsync();
        var injector = new StalledInjector { Keys = true, Screen = composer == "draft" ? StalledInjector.Draft : null };
        var drafts = Path.Combine(f.CopilotHome, "ended-drafts");
        var stopper = new StopService(new DeliveryGate(), source, f.Processes, new NoBridge(), injector, new Control(f),
            new StopOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = Bound, TerminateWait = Bound, DraftsFolder = drafts }) { AgentLaunched = id => id == Id };
        var result = await stopper.StopAuditedAsync(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString("D") }, (_, _) => true, personConfirmation: true);
        Assert.Equal((StopOutcome.Ended, 0), (result.Outcome, injector.Writes));
        var kept = Directory.Exists(drafts) ? Directory.GetFiles(drafts) : [];
        if (composer == "draft") { Assert.Equal("person's draft", File.ReadAllText(Assert.Single(kept))); Assert.EndsWith($"-{Id}.txt", kept[0]); }
        else { Assert.Empty(kept); }
    }

    // Session watch S3 (#6584): an end tells the watch which incarnation the host ended, so its vanish is not R3; a refused end tells it nothing.
    [Theory, InlineData(true), InlineData(false)]
    public async Task Only_an_end_reports_the_ended_incarnation_to_the_watch(bool agentLaunched)
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, Pid);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        f.Processes.Run(AgentKind.Copilot, Pid, startedAt: Started);
        await using var source = f.Source();
        await source.RefreshAsync();
        var ended = new List<(string, int, DateTimeOffset)>();
        var stopper = new StopService(new DeliveryGate(), source, f.Processes, new NoBridge(), new StalledInjector { Keys = true, Screen = StalledInjector.Draft }, new Control(f),
            new StopOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = Bound, TerminateWait = Bound })
        { AgentLaunched = _ => agentLaunched, SessionEnded = (id, pid, started) => ended.Add((id, pid, started)) };
        var result = await stopper.StopAuditedAsync(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString("D") }, (_, _) => true, personConfirmation: true);
        Assert.Equal(agentLaunched ? StopOutcome.Ended : StopOutcome.Refused, result.Outcome);
        Assert.Equal(agentLaunched ? [(Id, Pid, Started)] : [], ended);
    }

    // Self-review (Dec 15): only the main box over its footer is a draft; a box-shaped block with anything drawn below it may be the agent's output.
    [Fact]
    public void Only_the_main_input_box_is_kept_as_a_draft()
    {
        Assert.Equal(("person's draft", false), SubmitGuard.Draft(AgentKind.Copilot, StalledInjector.Draft));
        Assert.Null(SubmitGuard.Draft(AgentKind.Copilot, [.. StalledInjector.Draft, "Allow this tool? (y/n)"]));
        Assert.Null(SubmitGuard.Draft(AgentKind.Copilot, StalledInjector.Empty));
    }

    // Quality P2 (Dec 15): keeping a draft never stops the end, whatever it throws (here a folder name the file system refuses outright).
    [Fact]
    public async Task A_draft_that_cannot_be_kept_still_ends_the_session()
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, Pid);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        f.Processes.Run(AgentKind.Copilot, Pid, startedAt: Started);
        await using var source = f.Source();
        await source.RefreshAsync();
        var injector = new StalledInjector { Keys = true, Screen = StalledInjector.Draft };
        var control = new Control(f);
        var stopper = new StopService(new DeliveryGate(), source, f.Processes, new NoBridge(), injector, control,
            new StopOptions { CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = Bound, TerminateWait = Bound, DraftsFolder = "bad\0folder" }) { AgentLaunched = id => id == Id };
        var result = await stopper.StopAuditedAsync(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString("D") }, (_, _) => true, personConfirmation: true);
        Assert.Equal((StopOutcome.Ended, 0, 1), (result.Outcome, injector.Writes, control.Terminations));
    }

    [Fact]
    public void Ended_drafts_keep_only_the_newest_and_mark_a_cut_off_one()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ended-drafts-" + Guid.NewGuid().ToString("N"));
        try
        {
            var at = DateTimeOffset.Parse("2026-12-15T12:00:00Z");
            for (var i = 0; i < EndedDrafts.Kept + 2; i++) { EndedDrafts.Save(folder, "s" + i, "text", partial: false, at.AddSeconds(i)); }
            var last = EndedDrafts.Save(folder, "../evil", "cut", partial: true, at.AddHours(1));
            Assert.Equal(EndedDrafts.Kept, Directory.GetFiles(folder).Length);
            Assert.Equal(folder, Path.GetDirectoryName(last));
            Assert.Equal(EndedDrafts.PartialNote + "\ncut", File.ReadAllText(last));
            Assert.DoesNotContain(Directory.GetFiles(folder), file => file.EndsWith("-s0.txt") || file.EndsWith("-s1.txt") || file.EndsWith("-s2.txt"));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // r-s staging: an inbox-owned session's stop never reads its screen or types /exit; its keeper ends it, and the held process is still
    // waited for and terminated past the grace, as after /exit.
    [Theory]
    [InlineData("exits")]
    [InlineData("hangs")]
    [InlineData("no-keeper")]
    public async Task An_inbox_owned_session_is_ended_by_its_keeper_never_by_keys(string keeper)
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, Pid);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        f.Processes.Run(AgentKind.Copilot, Pid, startedAt: Started);
        await using var source = f.Source();
        await source.RefreshAsync();
        var (injector, control, asked) = (new Untouchable(), new Control(f), new List<string>());
        var stopper = new StopService(new DeliveryGate(), source, f.Processes, new NoBridge(), injector, control, new StopOptions
        {
            CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = Bound, TerminateWait = Bound, InputOwnership = new InboxOwned(Id),
            InboxEnd = keeper == "no-keeper" ? null : (id, _) =>
            {
                asked.Add(id);
                if (keeper == "exits") { control.Exited = true; f.Processes.Exit(AgentKind.Copilot, Pid); }
                return Task.FromResult(true);
            },
        });

        var result = await stopper.StopAsync(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString("D") });

        Assert.Equal((StopOutcome.Ended, keeper != "exits"), (result.Outcome, result.Forced == true));
        Assert.Equal((0, 0), (injector.Reads, injector.Writes));
        Assert.Equal(keeper == "exits" ? 0 : 1, control.Terminations);
        Assert.Equal(keeper == "no-keeper" ? [] : [Id], asked);
    }

    // Convert to headless: /exit is typed only into an idle, unowned session with a verified empty box, still so at the worker's slot, and the
    // session is adopted only once its console has exited. A console that does not exit stays typed and unadopted; none is ever terminated.
    [Theory]
    [InlineData("exits", null)]
    [InlineData("refused", "launch-backpressure")]
    [InlineData("stays", "console-did-not-exit")]
    [InlineData("draft", "composer-busy")]
    [InlineData("working", "in-turn")]
    [InlineData("late-turn", "in-turn")]
    [InlineData("owned", "already-headless")]
    [InlineData("turn-footer", "composer-busy")]
    [InlineData("footer-at-key", "exit-not-typed")]
    [InlineData("stopping", "host-stopping")]
    [InlineData("second-holder", "other-holder")]
    [InlineData("named-elsewhere", "other-holder")]
    [InlineData("unread-holder", "holders-unknown")]
    [InlineData("unlisted", "holders-unknown")]
    [InlineData("holder-appears", "other-holder")]
    [InlineData("wrapper-outlives", null)]
    [InlineData("log-dir-holder", "other-holder")]
    [InlineData("resumes-it", "other-holder")]
    [InlineData("continues", "holders-unknown")]
    [InlineData("continues-elsewhere", "holders-unknown")]
    [InlineData("command-unread", "holders-unknown")]
    [InlineData("appears-before-keys", "other-holder")]
    public async Task A_typed_session_exits_to_headless_only_between_turns_and_is_never_killed(string kind, string? refusal)
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, Pid);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        if (kind != "working") { Fixture.Append(events, Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4)); }
        f.Processes.Run(AgentKind.Copilot, Pid, startedAt: Started);
        await using var source = f.Source();
        await source.RefreshAsync();
        // Other runtimes holding the same session: never typed into, signalled or adopted beside.
        const int Other = 9100;
        var otherLock = Path.Combine(f.CopilotHome, "session-state", Id, $"inuse.{Other}.lock");
        if (kind is "second-holder" or "unread-holder" or "holder-appears" or "log-dir-holder") { File.WriteAllText(otherLock, ""); }
        if (kind == "second-holder") { f.Processes.Run(AgentKind.Copilot, Other, "copilot", DateTimeOffset.UtcNow.AddMinutes(-1)); }
        if (kind == "named-elsewhere") { f.Processes.Run(AgentKind.Copilot, Other, $"copilot --session-id {Id}", DateTimeOffset.UtcNow.AddMinutes(-1)); }
        if (kind == "unread-holder") { f.Processes.Run(AgentKind.Copilot, Other, "copilot"); f.Processes.Unidentify(AgentKind.Copilot, Other, DateTimeOffset.UtcNow.AddMinutes(-1)); }
        if (kind == "unlisted") { f.Processes.Unreadable(AgentKind.Copilot); }
        if (kind == "resumes-it") { f.Processes.Run(AgentKind.Copilot, Other, $"copilot --resume {Id}", DateTimeOffset.UtcNow.AddMinutes(-1)); }
        if (kind is "continues" or "continues-elsewhere") { f.Processes.Run(AgentKind.Copilot, Other, "copilot --continue", DateTimeOffset.UtcNow.AddMinutes(-1)); }
        if (kind == "continues-elsewhere")
        {
            var elsewhere = Directory.CreateDirectory(Path.Combine(f.CopilotHome, "session-state", "99999999-9999-4999-8999-999999999999"));
            File.WriteAllText(Path.Combine(elsewhere.FullName, $"inuse.{Other}.lock"), "");
        }
        if (kind == "command-unread") { f.Processes.Run(AgentKind.Copilot, Other, null, DateTimeOffset.UtcNow.AddMinutes(-1)); }
        // A self-relaunched console's wrapper (#7432) is the same console, not another holder.
        if (kind == "wrapper-outlives") { f.Processes.Run(AgentKind.Copilot, Other, $"copilot --session-id {Id}", Started.AddSeconds(-1)); f.Processes.Relaunches[Pid] = Other; }
        // #919: a copilot tied only by one --log-dir proves no identity, so it stays another holder.
        if (kind == "log-dir-holder") { f.Processes.Run(AgentKind.Copilot, Other, "copilot --log-dir D", Started.AddSeconds(-1)); f.Processes.Restarts[Pid] = Other; }
        var control = new Control(f);
        var injector = new StalledInjector { Keys = true, Screen = kind == "draft" ? StalledInjector.Draft : StalledInjector.Empty };
        if (kind != "stays") { injector.Exit = () => control.Exited = true; }
        if (kind == "holder-appears") { injector.Exit = () => { control.Exited = true; f.Processes.Run(AgentKind.Copilot, Other, "copilot", DateTimeOffset.UtcNow.AddMinutes(-1)); }; }
        string[] working = [StalledInjector.Empty[0], StalledInjector.Empty[1], StalledInjector.Empty[2], "esc interrupt \u00B7 / commands"];
        if (kind == "turn-footer") { injector.Screen = working; }
        if (kind == "footer-at-key") { injector.Worker = working; }
        var gate = new DeliveryGate();
        var stopper = new StopService(gate, source, f.Processes, new NoBridge(), injector, control, new StopOptions
        {
            CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = Bound, TerminateWait = Bound, InputOwnership = kind == "owned" ? new InboxOwned(Id) : null,
        });
        // A turn that starts while the screen is read is caught at the worker's slot.
        if (kind == "appears-before-keys") { injector.Read = () => f.Processes.Run(AgentKind.Copilot, Other, $"copilot --session-id {Id}", DateTimeOffset.UtcNow.AddMinutes(-1)); }
        if (kind == "late-turn") { injector.Read = () => { Fixture.Append(events, Copilot.User("more", 5), Copilot.TurnStart(6)); source.RefreshAsync().GetAwaiter().GetResult(); }; }
        using var lease = kind == "stopping" ? await gate.PrepareStopAsync(Bound) : null;
        var adopts = 0;

        var result = await stopper.ExitToHeadlessAsync(Id, Guid.NewGuid(), () => { Assert.True(control.Exited); adopts++; return kind == "refused" ? "launch-backpressure" : null; }, Bound);

        var exited = kind is "exits" or "refused" or "holder-appears" or "wrapper-outlives";
        var adopted = exited && kind != "holder-appears";
        Assert.Equal((exited, refusal), (result.Exited, result.Refusal));
        Assert.Equal((adopted ? 1 : 0, exited || kind == "stays" ? 1 : 0), (adopts, injector.Writes));
        if (kind == "wrapper-outlives") { Assert.Contains(new SessionProcess(Other, Started.AddSeconds(-1)), result.Console!); }
        Assert.Equal((0, 0), (control.Terminations, control.Handles));
        if (kind != "stopping") { Assert.True(gate.TryClaim(Id, Guid.NewGuid())); }
    }

    sealed class InboxOwned(string id) : IInputOwnership { public bool InboxOwns(string sessionId) => sessionId == id; }

    sealed class Untouchable : IConsoleInjector
    {
        public int Reads, Writes;
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        { Reads++; throw new InvalidOperationException("an inbox-owned session's screen must never be read"); }
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        { Writes++; throw new InvalidOperationException("an inbox-owned session must never be typed into"); }
    }

    async Task CheckDeadlineAsync(bool agentError, bool? faultedProof = null, bool typingBusy = false, string? otherWorker = null,
        bool unknownException = false, bool departureBlocked = false, bool committed = false, bool queued = false)
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, Pid);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        if (agentError)
        {
            Fixture.Append(events, Copilot.Event("session.error",
                new { errorType = "session", statusCode = 402, message = "Synthetic quota failure." }, 3));
        }
        else { Fixture.Append(events, Copilot.Assistant("Done.", 3)); }
        Fixture.Append(events, Copilot.TurnEnd(4));
        f.Processes.Run(AgentKind.Copilot, Pid, startedAt: Started);
        await using var source = f.Source();
        await source.RefreshAsync();
        Assert.Equal(SessionStatus.Idle, source.Get(Id)!.Status);
        if (agentError) { Assert.Equal(AttentionKind.Error, source.Get(Id)!.Attention?.Kind); }

        var injector = new StalledInjector { UnknownException = unknownException };
        var proof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (faultedProof is not null) { injector.WorkerExited = proof.Task; }
        if (faultedProof == true) { proof.SetException(new IOException("fixture cannot observe worker exit")); }
        var control = new Control(f);
        var gate = new DeliveryGate { TypingQueued = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var ownsSlot = typingBusy || queued;
        if (ownsSlot) { await gate.WaitToTypeAsync(); }
        if (queued) { injector.Exit = () => { control.Exited = true; f.Processes.Exit(AgentKind.Copilot, Pid); }; }
        if (otherWorker is not null) { gate.MarkWorkerUncertain(otherWorker == "tracked" ? other.Task : null); }
        using var exclusion = departureBlocked ? gate.TryExclude(TimeSpan.FromSeconds(30), out _) : null;
        if (departureBlocked) { Assert.NotNull(exclusion); }
        if (committed)
        {
            Assert.True(exclusion!.TryBeginCommit(out _));
            Assert.True(exclusion.TryCommit(new DepartureConnection(), 0, false, 0, out _));
        }
        var clock = new DeadlineClock();
        var stopper = new StopService(gate, source, f.Processes, new NoBridge(), injector, control,
            new StopOptions
            {
                CopilotHome = f.CopilotHome,
                PlatformSupported = true,
                Grace = TimeSpan.FromMilliseconds(20),
                TerminateWait = TimeSpan.FromMilliseconds(20),
                Time = clock,
            });
        var stopping = stopper.StopAsync(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString("D") });
        try
        {
            if (queued)
            {
                await gate.TypingQueued.Task.WaitAsync(Bound);
                clock.Advance(TimeSpan.FromMilliseconds(15));
                gate.DoneTyping(); ownsSlot = false;
            }
            if (!typingBusy && !departureBlocked) { await injector.Entered.Task.WaitAsync(Bound); }
            if (queued)
            {
                clock.Advance(TimeSpan.FromMilliseconds(10));
                injector.Release.TrySetResult();
            }
            else if (!committed)
            {
                await clock.Armed.Task.WaitAsync(Bound);
                clock.Advance(TimeSpan.FromMilliseconds(20));
            }
            var result = await stopping.WaitAsync(Bound);
            if (committed)
            {
                Assert.Equal(StopOutcome.Busy, result.Outcome);
                Assert.Equal(0, control.Opened);
                Assert.Equal(0, control.Terminations);
                Assert.False(injector.Entered.Task.IsCompleted);
                return;
            }
            if (queued)
            {
                Assert.Equal((StopOutcome.Ended, false, 0, (Session?)null),
                    (result.Outcome, result.Forced == true, control.Terminations, source.Get(Id)));
                return;
            }
            if (typingBusy || faultedProof is not null || unknownException || otherWorker is not null)
            {
                // Unknown worker proof never permits a kill or an ended result (#2910).
                Assert.Equal(StopOutcome.Failed, result.Outcome);
                Assert.Equal(0, control.Terminations);
                Assert.Equal(otherWorker is not null || !typingBusy ? 1 : 0, control.Handles);
                Assert.NotNull(source.Get(Id));
                if (otherWorker == "tracked")
                {
                    other.SetResult();
                    while (Volatile.Read(ref control.Handles) != 0) { Assert.True(await control.Disposals.WaitAsync(Bound)); }
                    return;
                }
                if (typingBusy || otherWorker is not null) { return; }
                using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.WaitToTypeAsync(wait.Token));
                if (faultedProof == false)
                {
                    proof.SetResult();
                    await gate.WaitToTypeAsync().WaitAsync(Bound);
                    gate.DoneTyping();
                    Assert.Equal(0, control.Handles);
                    using var quiet = gate.TryExclude(TimeSpan.FromSeconds(30), out _);
                    Assert.NotNull(quiet);
                }
                return;
            }
            Assert.Equal(StopOutcome.Ended, result.Outcome);
            Assert.True(result.Forced);
            Assert.Equal(1, control.Terminations);
            Assert.Null(source.Get(Id));
            if (typingBusy || departureBlocked)
            {
                Assert.False(injector.Entered.Task.IsCompleted);
                Assert.Equal(0, control.Handles);
                if (typingBusy)
                {
                    using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.WaitToTypeAsync(wait.Token));
                }
                else
                {
                    Assert.Null(gate.TryEnterDelivery());
                    exclusion!.Dispose();
                    await gate.WaitToTypeAsync().WaitAsync(Bound);
                    gate.DoneTyping();
                }
            }
        }
        finally
        {
            output.WriteLine($"Before cleanup: stop completed={stopping.IsCompleted}; "
                + $"terminations={control.Terminations}; status={source.Get(Id)?.Status}");
            injector.Release.TrySetResult();
            proof.TrySetResult();
            other.TrySetResult();
            if (ownsSlot) { gate.DoneTyping(); }
            await stopping.WaitAsync(Bound);
        }
    }

    sealed class DeadlineClock() : FakeTimeProvider(Fixture.T0)
    {
        public TaskCompletionSource Armed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Armed.TrySetResult();
            return timer;
        }
    }

    sealed class NoBridge : IAgentHaBridgeProbe
    {
        public string? Active() => null;
    }

    sealed class StalledInjector : IConsoleInjector
    {
        public static readonly string[] Empty = [new('\u2500', 80), "\u276F ", new('\u2500', 80), "/ commands"], Draft = [Empty[0], "\u276F person's draft", Empty[2], "@ files"];
        public string[]? Screen = Empty, Worker;
        public bool Keys; public int Writes;
        public Action? Read;
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) { var rows = Screen; Read?.Invoke(); return Task.FromResult(new ConsoleScreen(rows, null)); }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WorkerExited { get; set; } = Task.CompletedTask;
        public bool UnknownException { get; init; }
        public Action? Exit { get; set; }

        public async Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            if (Keys && (plan.Proceed?.Invoke() ?? plan.Final?.Invoke()) is { } stop) { return new(InjectionStatus.NothingTyped, stop); }
            if (Keys && plan.Sends.Any(s => s.Expect!.Any(r => (Worker ?? Screen)![r.Row] != r.Text) || s.Checks!.Any(c => !c.Passes(Worker ?? Screen!))))
            { return new(InjectionStatus.NothingTyped, AgentBridge.Host.Delivery.Windows.WorkerInjector.ScreenChanged); }
            if (Keys) { Writes++; Exit?.Invoke(); return new(InjectionStatus.Typed, "fixture wrote keys"); }
            Entered.TrySetResult();
            try { await Release.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException e)
            {
                if (UnknownException) { throw new IOException("fixture cannot identify its worker"); }
                throw new InjectorWorkerException(e, WorkerExited);
            }
            Exit?.Invoke();
            return new InjectionResult(Exit is null ? InjectionStatus.NothingTyped : InjectionStatus.Typed, "fixture released");
        }
    }

    sealed class Control(Fixture f) : IProcessControl
    {
        public int Terminations;
        public int Handles;
        public int Opened;
        public bool Exited;
        public SemaphoreSlim Disposals { get; } = new(0);

        public HeldOpen Open(int processId, DateTimeOffset startedAt)
        {
            Assert.Equal(Pid, processId);
            Assert.Equal(Started, startedAt);
            Interlocked.Increment(ref Opened);
            Interlocked.Increment(ref Handles);
            return HeldOpen.Of(new Held(this, f));
        }

        sealed class Held(Control owner, Fixture fixture) : IHeldProcess
        {
            public int Id => Pid;
            public Task<bool> WaitForExitAsync(TimeSpan timeout) => Task.FromResult(owner.Exited || owner.Terminations > 0);

            public string? Terminate()
            {
                Interlocked.Increment(ref owner.Terminations);
                fixture.Processes.Exit(AgentKind.Copilot, Pid);
                return null;
            }

            public void Dispose()
            {
                Interlocked.Decrement(ref owner.Handles);
                owner.Disposals.Release();
            }
        }
    }
}
