using AgentBridge.Host.Delivery.Control;
using Xunit;

// #6431 (B282-04): typed cancel-turn and next-turn send, fenced on turn, epoch and owner revision.
// Fakes only: the barrier sits inside the runtime call, after our last check and before the effect.
public sealed class TurnControlTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "turn-control-" + Guid.NewGuid().ToString("N"));
    readonly TurnLedger ledger = new("epoch-1");
    readonly Guid control = Guid.NewGuid();
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); } }

    (TurnControl Control, FakeRuntime Runtime) Open(bool fences)
    {
        var runtime = new FakeRuntime(ledger, fences);
        return (new TurnControl(runtime, ledger, new ControlJournal(folder)), runtime);
    }

    TurnFence RunningA(FakeRuntime runtime)
    {
        runtime.Start("A");
        return new("epoch-1", "A", ledger.Snapshot().OwnerRevision);
    }

    // A finishes and the person submits B while the cancel for A is in flight.
    async Task<ControlOutcome> RaceCancelAgainstOwnerTurn(TurnControl control, FakeRuntime runtime, TurnFence fence)
    {
        runtime.Barrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancel = control.CancelTurnAsync(this.control, fence);
        await runtime.Reached.Task;
        runtime.Complete();
        ledger.OwnerSubmitted();
        runtime.Start("B");
        runtime.Barrier.SetResult();
        return await cancel;
    }

    [Fact]
    public async Task A_delayed_cancel_for_turn_A_leaves_the_owners_turn_B_running_when_the_runtime_fences_at_the_effect()
    {
        var (control, runtime) = Open(fences: true);
        var outcome = await RaceCancelAgainstOwnerTurn(control, runtime, RunningA(runtime));
        Assert.Equal(new ControlOutcome(ControlOutcomeKind.AlreadyCompleted, true), outcome);
        Assert.Equal("B", runtime.Active);
        Assert.Empty(runtime.Interrupted);
    }

    [Fact]
    public async Task An_unfenceable_runtime_that_hits_turn_B_reports_it_truthfully_and_replays_that_after_restart()
    {
        var (control, runtime) = Open(fences: false);
        var outcome = await RaceCancelAgainstOwnerTurn(control, runtime, RunningA(runtime));
        Assert.Equal(new ControlOutcome(ControlOutcomeKind.PossiblyAffectedSuccessor, false, "turn", FakeRuntime.Left, "B"), outcome);
        Assert.False(control.ExactFenceSupported);
        var (restarted, fresh) = Open(fences: false);
        Assert.Equal(outcome, await restarted.CancelTurnAsync(this.control, new("epoch-1", "A", 0)));
        Assert.Equal(0, fresh.Calls);
    }

    [Fact]
    public async Task A_cancel_aimed_at_an_older_owner_revision_or_epoch_never_reaches_the_runtime()
    {
        var (control, runtime) = Open(fences: false);
        var fence = RunningA(runtime);
        ledger.OwnerSubmitted();
        Assert.Equal(ControlOutcomeKind.Stale, (await         control.CancelTurnAsync(Guid.NewGuid(), fence)).Kind);
        Assert.Equal(ControlOutcomeKind.Stale, (await control.CancelTurnAsync(Guid.NewGuid(), fence with { RuntimeEpoch = "epoch-0", OwnerRevision = 1 })).Kind);
        Assert.Equal(0, runtime.Calls);
        Assert.Equal("A", runtime.Active);
    }

    [Theory]
    [InlineData(true, ControlOutcomeKind.Cancelled)]
    [InlineData(false, ControlOutcomeKind.CancelledUnfenced)]
    public async Task An_unraced_cancel_reports_its_scope_remaining_work_and_whether_it_was_fenced(bool fences, ControlOutcomeKind kind)
    {
        var (control, runtime) = Open(fences);
        var outcome = await control.CancelTurnAsync(this.control, RunningA(runtime));
        Assert.Equal(new ControlOutcome(kind, fences, "turn", FakeRuntime.Left, "A"), outcome);
        Assert.Equal(["A"], runtime.Interrupted);
    }

    [Fact]
    public async Task A_control_recorded_before_a_crash_replays_uncertain_and_a_reused_id_conflicts_without_another_effect()
    {
        var (control, runtime) = Open(fences: true);
        var fence = RunningA(runtime);
        new ControlJournal(folder).Save(new(new(this.control, ControlVerb.CancelTurn, "epoch-1", "A", 0, null), null));
        Assert.Equal(ControlOutcomeKind.Uncertain, (await control.CancelTurnAsync(this.control, fence)).Kind);
        Assert.Equal(ControlOutcomeKind.IdentityConflict, (await control.CancelTurnAsync(this.control, fence with { TurnId = "B" })).Kind);
        var broken = Guid.NewGuid();
        File.WriteAllText(Path.Combine(folder, broken.ToString("N") + ".json"), """{"Request":null,"Outcome":null}""");
        Assert.Equal(ControlOutcomeKind.Uncertain, (await control.CancelTurnAsync(broken, fence)).Kind);
        Assert.Equal(0, runtime.Calls);
        Assert.Equal("A", runtime.Active);
    }

    // The person's input (and turn B) is admitted after our idle observation, before the send takes effect.
    async Task<ControlOutcome> RaceSendAgainstOwnerTurn(TurnControl control, FakeRuntime runtime, bool successorRuns = true)
    {
        runtime.Barrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var send = control.SendNextTurnAsync(this.control, "epoch-1", 0, "next");
        await runtime.Reached.Task;
        ledger.OwnerSubmitted();
        if (successorRuns) { runtime.Start("B"); }
        runtime.Barrier.SetResult();
        return await send;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_queue_only_send_held_after_idle_does_not_follow_newer_owner_input_when_start_is_atomic(bool successorRuns)
    {
        var (control, runtime) = Open(fences: true);
        Assert.Equal(new ControlOutcome(ControlOutcomeKind.Stale, true), await RaceSendAgainstOwnerTurn(control, runtime, successorRuns));
        Assert.Empty(runtime.Inputs);
        Assert.Equal(successorRuns ? "B" : null, runtime.Active);
    }

    [Fact]
    public async Task A_start_or_steer_runtime_that_steers_turn_B_reports_it_and_never_claims_a_started_turn()
    {
        var (control, runtime) = Open(fences: false);
        Assert.Equal(new ControlOutcome(ControlOutcomeKind.SteeredSuccessor, false, AffectedTurnId: "B"), await RaceSendAgainstOwnerTurn(control, runtime));
        Assert.Equal([("B", "next")], runtime.Inputs);
    }

    [Fact]
    public async Task A_next_turn_send_while_idle_starts_a_new_turn_and_is_refused_while_a_turn_runs()
    {
        var (control, runtime) = Open(fences: false);
        var outcome = await control.SendNextTurnAsync(this.control, "epoch-1", 0, "next");
        Assert.Equal(new ControlOutcome(ControlOutcomeKind.StartedUnfenced, false, AffectedTurnId: "T1"), outcome);
        Assert.Equal(ControlOutcomeKind.Stale, (await control.SendNextTurnAsync(Guid.NewGuid(), "epoch-1", 0, "again")).Kind);
        Assert.Equal(1, runtime.Calls);
    }

    [Fact]
    public async Task A_second_controller_reusing_an_in_flight_id_neither_repeats_the_send_nor_hides_a_conflict()
    {
        var (first, runtime) = Open(fences: false);
        var (second, other) = Open(fences: false);
        runtime.Barrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var send = first.SendNextTurnAsync(control, "epoch-1", 0, "next");
        await runtime.Reached.Task;
        Assert.Equal(ControlOutcomeKind.Uncertain, (await second.SendNextTurnAsync(control, "epoch-1", 0, "next")).Kind);
        Assert.Equal(ControlOutcomeKind.IdentityConflict, (await second.SendNextTurnAsync(control, "epoch-1", 0, "other")).Kind);
        runtime.Barrier.SetResult();
        Assert.Equal(ControlOutcomeKind.StartedUnfenced, (await send).Kind);
        Assert.Equal(0, other.Calls);
    }

    sealed class FakeRuntime(TurnLedger ledger, bool fences) : ITurnRuntime
    {
        public const string Left = "1 tool call already running, left to finish";
        public string? Active;
        public int Calls;
        public List<string> Interrupted = [];
        public List<(string Turn, string Text)> Inputs = [];
        public TaskCompletionSource? Barrier;
        public TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool FencesAtEffect => fences;

        public void Start(string turn) { Active = turn; ledger.TurnStarted(turn); }
        public void Complete() { ledger.TurnEnded(Active!); Active = null; }

        async Task Hold()
        {
            Calls++;
            Reached.TrySetResult();
            if (Barrier is { } barrier) { await barrier.Task; }
        }

        public async Task<RuntimeEffect> CancelAsync(TurnFence expected, CancellationToken cancellationToken)
        {
            await Hold();
            if (fences && (Active != expected.TurnId || ledger.Snapshot().OwnerRevision != expected.OwnerRevision)) { return new(EffectResult.FenceMismatch); }
            if (Active is not { } hit) { return new(EffectResult.NothingToDo); }
            Interrupted.Add(hit);
            Complete();
            return new(EffectResult.Applied, hit, Left);
        }

        public async Task<RuntimeEffect> SendNextTurnAsync(string runtimeEpoch, long ownerRevision, string text, CancellationToken cancellationToken)
        {
            await Hold();
            if (fences && (Active is not null || ledger.Snapshot().OwnerRevision != ownerRevision)) { return new(EffectResult.FenceMismatch); }
            if (Active is { } busy)
            {
                Inputs.Add((busy, text));
                return new(EffectResult.Applied, busy, JoinedExistingTurn: true);
            }
            Start("T" + Calls);
            Inputs.Add((Active!, text));
            return new(EffectResult.Applied, Active);
        }
    }
}
