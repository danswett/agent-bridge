using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class FleetStopTests
{
    // The class's 10 ms real-time grace can lapse before a slow runner reaches a self-end's screen reads, which
    // refuse once it has: here the grace ends only when a test advances this clock.
    readonly FakeTimeProvider selfEndTime = new();
    StopService? selfEndStops;
    StopService SelfEndStops => selfEndStops ??= new(deliveryGate, source, f.Processes, probe, injector, control,
        new() { CopilotHome = f.CopilotHome, PlatformSupported = true, Time = selfEndTime });

    Task<StopResult> SelfEndDelivery(Func<int, DateTimeOffset, bool>? guard = null, StopService? via = null) =>
        StopAudit.StopAsync(via ?? SelfEndStops, source, new AgentAuditLog(Folder),
            new() { Id = id, Request = Guid.NewGuid().ToString() }, "local", credentials.PrincipalOf(caller),
            actor: "agent", guard: guard ?? ((_, _) => true));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Self_end_interrupted_enter_reports_held_exit_or_uncertainty_never_refusal(bool exited, bool workerException)
    {
        control.ExitOnTyping = exited;
        if (workerException) { injector.SubmitFailure = new InjectorWorkerException(new IOException("console closed"), Task.CompletedTask); }
        else { injector.SubmitResult = new(InjectionStatus.Interrupted, "console closed"); }
        var result = await SelfEndDelivery();
        Assert.Equal(exited ? StopOutcome.Ended : StopOutcome.Failed, result.Outcome);
        Assert.NotEqual(true, result.Forced);
        if (!exited) { Assert.Contains("may have ended", result.Reason); }
        Assert.Equal((2, 0), (injector.Calls, control.Terminations));
        var rows = GateAuditProjection.Load(Folder).Rows.Where(r => r.Action == Ops.SessionStop).ToArray();
        Assert.Equal(["intent", "terminal"], rows.Select(r => r.Gate!.Phase));
        Assert.Equal(exited ? "ended" : "failed", rows[1].Outcome);
        Assert.All(rows, r => Assert.Equal("agent", r.Gate!.ActorKind));
    }

    [Fact]
    public async Task Self_end_enter_uncertainty_survives_revocation_during_the_held_exit_wait()
    {
        control.ExitOnTyping = false;
        injector.SubmitResult = new(InjectionStatus.Interrupted, "console closed");
        var allowed = true;
        control.BeforeWait = () => allowed = false;
        var result = await SelfEndDelivery((_, _) => allowed);
        Assert.Equal(StopOutcome.Failed, result.Outcome);
        Assert.Contains("may have ended", result.Reason);
        Assert.Equal(0, control.Terminations);
    }

    [Fact]
    public async Task Self_end_interrupted_enter_observes_an_exit_during_the_held_wait()
    {
        control.ExitOnTyping = false;
        injector.SubmitResult = new(InjectionStatus.Interrupted, "console closed");
        control.BeforeWait = () => control.Exited = true;
        Assert.Equal(StopOutcome.Ended, (await SelfEndDelivery()).Outcome);
        Assert.Equal(0, control.Terminations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Self_end_denied_before_intent_has_no_attempt_to_end(bool throws)
    {
        Assert.Equal(StopOutcome.Refused, (await SelfEndDelivery((_, _) => throws ? throw new IOException("authority unavailable") : false)).Outcome);
        var row = Assert.Single(GateAuditProjection.Load(Folder).Rows, r => r.Action == Ops.SessionStop);
        Assert.Equal(("terminal", "refused", "refused"), (row.Gate!.Phase, row.Outcome, row.Gate.ReasonCode));
        Assert.Equal((0, 0), (injector.Calls, control.Terminations));
    }

    [Fact]
    public async Task Self_end_authority_revoked_during_the_graceful_wait_prevents_termination()
    {
        control.ExitOnTyping = false;
        var allowed = true;
        control.BeforeWait = () => allowed = false;
        Assert.Equal(StopOutcome.Refused, (await SelfEndDelivery((_, _) => allowed)).Outcome);
        Assert.Equal((2, 0), (injector.Calls, control.Terminations));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Self_end_with_an_unproven_enter_worker_keeps_its_fence_and_process_handle(bool exited)
    {
        var quiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        control.ExitOnTyping = exited;
        injector.SubmitFailure = new InjectorWorkerException(new IOException("unknown worker"), quiet.Task);
        try
        {
            var result = await SelfEndDelivery();
            Assert.Equal(exited ? StopOutcome.Ended : StopOutcome.Failed, result.Outcome);
            Assert.NotEqual(true, result.Forced);
            if (!exited) { Assert.Contains("may have ended", result.Reason); }
            Assert.NotNull(deliveryGate.WorkerProof());
            Assert.Equal((1, 0), (control.Disposals, control.Terminations));
        }
        finally
        {
            quiet.TrySetResult();
            await control.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Self_end_enter_that_never_started_is_refused_not_uncertain(bool slotTimeout)
    {
        control.ExitOnTyping = false;
        if (slotTimeout) { injector.SubmitFailure = new InjectorWorkerException(new OperationCanceledException(), Task.CompletedTask) { Unstarted = true }; }
        else { injector.SubmitResult = new(InjectionStatus.NothingTyped, "screen"); }
        Assert.Equal(StopOutcome.Refused, (await SelfEndDelivery()).Outcome);
        Assert.Equal((2, 0), (injector.Calls, control.Terminations));
    }

    [Fact]
    public async Task Self_end_with_an_unproven_paste_worker_is_refused_and_holds_its_fence_until_it_exits()
    {
        var quiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        injector.Failure = new InjectorWorkerException(new IOException("unknown worker"), quiet.Task);
        Assert.Equal(StopOutcome.Refused, (await SelfEndDelivery()).Outcome);
        Assert.Equal((1, 0, 1), (injector.Calls, control.Terminations, control.Disposals));
        Assert.NotNull(deliveryGate.WorkerProof());
        quiet.SetResult();
        await control.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(InjectionStatus.NothingTyped)]
    [InlineData(InjectionStatus.Interrupted)]
    public async Task Self_end_that_stops_before_enter_is_refused_without_termination(InjectionStatus status)
    {
        injector.Result = new(status, "screen");
        Assert.Equal(StopOutcome.Refused, (await SelfEndDelivery()).Outcome);
        Assert.Equal(0, control.Terminations);
        var typed = Assert.Single(injector.Plans);
        Assert.True(typed.Sends.Single() is { Text: "/exit", Submit: SubmitKey.None, Expect.Count: 3, Checks.Count: > 0 });
        Assert.NotNull(typed.Final);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Self_end_requires_an_empty_readable_box_before_typing(bool unreadable)
    {
        injector.Screen = unreadable ? null : ["╻▄▄▄▄▄▄▄▄", "┃ a person's draft", "╹▀▀▀▀▀▀▀▀", " Interactive · Allow All · @ files · # issues"];
        Assert.Equal(StopOutcome.Refused, (await SelfEndDelivery()).Outcome);
        Assert.Equal((0, 0), (injector.Calls, control.Terminations));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task Self_end_whose_box_read_outlasts_the_deadline_is_refused_before_enter(int read, bool lateRows)
    {
        injector.StallRead = read;
        injector.LateRows = lateRows;
        injector.Stalled = () => selfEndTime.Advance(TimeSpan.FromMinutes(1));
        var result = await SelfEndDelivery();
        Assert.Equal(StopOutcome.Refused, result.Outcome);
        Assert.Equal((read, 0), (injector.Calls, control.Terminations));
        Assert.DoesNotContain(injector.Plans, p => p.Sends.Any(s => s.Submit != SubmitKey.None));
        var rows = GateAuditProjection.Load(Folder).Rows.Where(r => r.Action == Ops.SessionStop).ToArray();
        Assert.Equal(["intent", "terminal"], rows.Select(r => r.Gate!.Phase));
        Assert.Equal("refused", rows[1].Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Self_end_that_cannot_type_exit_never_forces_a_stop(bool slotTimeout)
    {
        if (slotTimeout) { await deliveryGate.WaitToTypeAsync(); }
        else
        {
            source.Sessions[0] = source.Sessions[0] with { Question = new() { Id = "q1", Kind = QuestionKind.Form, Message = "fixture", AskedAt = Fixture.T0 } };
        }
        try
        {
            // A held slot waits out the real 10 ms grace, so the slot timeout keeps the class's own service.
            var via = slotTimeout ? stops : SelfEndStops;
            var result = await SelfEndDelivery(via: via);
            if (!slotTimeout)
            {
                result = await StopAudit.StopAsync(via, source, new AgentAuditLog(Folder),
                    new() { Id = id, Request = Guid.NewGuid().ToString(), Confirm = result.Confirm }, "local", credentials.PrincipalOf(caller),
                    actor: "agent", guard: (_, _) => true);
            }
            Assert.Equal(StopOutcome.Refused, result.Outcome);
            Assert.Equal((0, 0), (injector.Calls, control.Terminations));
        }
        finally { if (slotTimeout) { deliveryGate.DoneTyping(); } }
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("leading-space")]
    [InlineData("plain-leading-space")]
    [InlineData("shell")]
    [InlineData("vim")]
    [InlineData("unreadable")]
    public async Task Self_end_with_a_changed_box_or_mode_never_submits(string change)
    {
        injector.Typed = change switch
        {
            "draft" => ["╻▄▄▄▄▄▄▄▄", "┃ /exit now", "╹▀▀▀▀▀▀▀▀", " ← open sidebar · Interactive · Allow All · ? help"],
            // The reader trims spaces from Content, so a typed leading space reads as "/exit" there (#6202 review).
            "leading-space" => ["╻▄▄▄▄▄▄▄▄", "┃  /exit", "╹▀▀▀▀▀▀▀▀", " ← open sidebar · Interactive · Allow All · ? help"],
            "plain-leading-space" => ["────────", "❯  /exit", "────────", " ← open sidebar · Interactive · Allow All · ? help"],
            "shell" => ["╻▄▄▄▄▄▄▄▄", "┃ /exit", "╹▀▀▀▀▀▀▀▀", " Shell · Allow All · esc exit shell mode"],
            "vim" => ["╻▄▄▄▄▄▄▄▄", "┃ /exit", "╹▀▀▀▀▀▀▀▀", " -- NORMAL -- · Interactive · Allow All"],
            _ => null,
        };
        Assert.Equal(StopOutcome.Refused, (await SelfEndDelivery()).Outcome);
        Assert.Equal((1, 0), (injector.Plans.Count, control.Terminations));
    }

    [Fact]
    public async Task Self_end_enter_holds_the_relocated_box_read_after_typing()
    {
        injector.Typed = ["  /exit   Exit the CLI", "", "╻▄▄▄▄▄▄▄▄", "┃ /exit", "╹▀▀▀▀▀▀▀▀", " ← open sidebar · Interactive · Allow All · ? help"];
        Assert.Equal(StopOutcome.Ended, (await SelfEndDelivery()).Outcome);
        var enter = Assert.Single(injector.Plans[1].Sends);
        Assert.True(enter is { Text: "", Submit: SubmitKey.Enter });
        Assert.Equal([2, 3, 4], enter.Expect!.Select(r => r.Row));
        Assert.Contains(enter.Checks!, c => c is { Row: 3, Kind: ScreenCheck.NotStartingWith });
        Assert.Contains(enter.Checks!, c => c is { Row: 5, Kind: ScreenCheck.WithoutParts });
        Assert.NotNull(injector.Plans[1].Final);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Self_end_rechecks_the_bridge_after_screen_reads_and_at_each_final_key_boundary(bool enter, bool final)
    {
        void Activate() { if (injector.Calls == (enter ? 1 : 0)) { probe.Running = true; } }
        if (final) { injector.BeforeFinal = Activate; }
        else { injector.BeforeRead = Activate; }
        var result = await SelfEndDelivery();
        Assert.Equal(StopOutcome.Refused, result.Outcome);
        Assert.Equal(probe.Active(), result.Reason);
        Assert.Equal((enter ? 1 : 0, 0), (injector.Calls, control.Terminations));
        var rows = GateAuditProjection.Load(Folder).Rows.Where(r => r.Action == Ops.SessionStop).ToArray();
        Assert.Equal(["intent", "terminal"], rows.Select(r => r.Gate!.Phase));
        Assert.Equal("refused", rows[1].Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Self_end_rechecks_authority_before_the_enter_key(bool final)
    {
        var allowed = true;
        injector.BeforeFinal = () => { if (injector.Calls == (final ? 1 : 0)) { allowed = false; } };
        Assert.Equal(StopOutcome.Refused, (await SelfEndDelivery((_, _) => allowed)).Outcome);
        Assert.Equal((final ? 1 : 0, 0), (injector.Calls, control.Terminations));
    }
}
