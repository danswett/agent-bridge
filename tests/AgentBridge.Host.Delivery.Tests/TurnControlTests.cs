using System.Security.AccessControl;
using System.Security.Principal;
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

    (TurnControl Control, FakeRuntime Runtime) Open(bool fences) { var runtime = new FakeRuntime(ledger, fences); return (new TurnControl(runtime, ledger, new ControlJournal(folder)), runtime); }

    TurnFence RunningA(FakeRuntime runtime) { runtime.Start("A"); return new("epoch-1", "A", ledger.Snapshot().OwnerRevision); }

    // Holds the runtime call at its barrier; a control that fails or is refused before it fails the test instead of hanging.
    static async Task<Task<ControlOutcome>> Held(FakeRuntime runtime, Func<Task<ControlOutcome>> start) { runtime.Barrier = new(TaskCreationOptions.RunContinuationsAsynchronously); var control = start(); await Task.WhenAny(runtime.Reached.Task, control).WaitAsync(TimeSpan.FromMinutes(1)); if (!runtime.Reached.Task.IsCompleted) { await control; Assert.Fail("the control finished before reaching the runtime"); } return control; }

    // A finishes and the person submits B while the cancel for A is in flight.
    async Task<ControlOutcome> RaceCancelAgainstOwnerTurn(TurnControl control, FakeRuntime runtime, TurnFence fence)
    {
        var cancel = await Held(runtime, () => control.CancelTurnAsync(this.control, fence));
        runtime.Complete();
        ledger.OwnerSubmitted();
        runtime.Start("B");
        runtime.Barrier!.SetResult();
        return await cancel;
    }

    [Fact] public async Task A_delayed_cancel_for_turn_A_leaves_the_owners_turn_B_running_when_the_runtime_fences_at_the_effect()
    {
        var (control, runtime) = Open(fences: true);
        var outcome = await RaceCancelAgainstOwnerTurn(control, runtime, RunningA(runtime));
        Assert.Equal(new ControlOutcome(ControlOutcomeKind.AlreadyCompleted, true), outcome);
        Assert.Equal("B", runtime.Active);
        Assert.Empty(runtime.Interrupted);
    }

    [Theory, InlineData(true), InlineData(false)] public async Task An_unfenceable_runtime_is_not_called_and_its_unsupported_result_survives_restart(bool cancel)
    {
        var (first, runtime) = Open(fences: false);
        var fence = RunningA(runtime);
        if (!cancel) { runtime.Complete(); }
        Task<ControlOutcome> Run(TurnControl controller, string text = "next") => cancel
            ? controller.CancelTurnAsync(control, fence)
            : controller.SendNextTurnAsync(control, "epoch-1", 0, text);

        var outcome = await Run(first);
        Assert.Equal(0, runtime.Calls);
        Assert.False(first.ExactFenceSupported);
        Assert.Equal(ControlOutcomeKind.Unsupported, outcome.Kind);
        Assert.False(outcome.ExactFence);
        Assert.Empty(runtime.Interrupted);
        Assert.Empty(runtime.Inputs);

        ledger.OwnerSubmitted();
        runtime.Start("B");
        var (restarted, fresh) = Open(fences: true);
        Assert.Equal(outcome, await Run(restarted));
        var conflict = cancel
            ? await restarted.CancelTurnAsync(control, fence with { TurnId = "B" })
            : await Run(restarted, "different");
        Assert.Equal(ControlOutcomeKind.IdentityConflict, conflict.Kind);
        Assert.Equal(0, fresh.Calls);
        Assert.Equal("B", runtime.Active);
    }

    [Fact] public async Task A_legacy_unfenced_outcome_still_replays_without_reissuing_the_control()
    {
        var (control, runtime) = Open(fences: false);
        var outcome = new ControlOutcome(ControlOutcomeKind.PossiblyAffectedSuccessor, false, "turn", FakeRuntime.Left, "B");
        new ControlJournal(folder).Save(new(new(this.control, ControlVerb.CancelTurn, "epoch-1", "A", 0, null), outcome));
        Assert.Equal(outcome, await control.CancelTurnAsync(this.control, new("epoch-1", "A", 0)));
        Assert.Equal(0, runtime.Calls);
    }

    [Fact] public async Task A_cancel_aimed_at_an_older_owner_revision_or_epoch_never_reaches_the_runtime()
    {
        var (control, runtime) = Open(fences: false);
        var fence = RunningA(runtime);
        ledger.OwnerSubmitted();
        Assert.Equal(ControlOutcomeKind.Stale, (await control.CancelTurnAsync(Guid.NewGuid(), fence)).Kind);
        Assert.Equal(ControlOutcomeKind.Stale, (await control.CancelTurnAsync(Guid.NewGuid(), fence with { RuntimeEpoch = "epoch-0", OwnerRevision = 1 })).Kind);
        Assert.Equal(0, runtime.Calls);
        Assert.Equal("A", runtime.Active);
    }

    [Fact] public async Task An_unraced_fenced_cancel_reports_its_scope_and_remaining_work()
    {
        var (control, runtime) = Open(fences: true);
        var outcome = await control.CancelTurnAsync(this.control, RunningA(runtime));
        Assert.Equal(new ControlOutcome(ControlOutcomeKind.Cancelled, true, "turn", FakeRuntime.Left, "A"), outcome);
        Assert.Equal(["A"], runtime.Interrupted);
    }

    [Fact] public async Task A_control_recorded_before_a_crash_replays_uncertain_and_a_reused_id_conflicts_without_another_effect()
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
        var send = await Held(runtime, () => control.SendNextTurnAsync(this.control, "epoch-1", 0, "next"));
        ledger.OwnerSubmitted();
        if (successorRuns) { runtime.Start("B"); }
        runtime.Barrier!.SetResult();
        return await send;
    }

    [Theory, InlineData(true), InlineData(false)] public async Task A_queue_only_send_held_after_idle_does_not_follow_newer_owner_input_when_start_is_atomic(bool successorRuns)
    {
        var (control, runtime) = Open(fences: true);
        Assert.Equal(new ControlOutcome(ControlOutcomeKind.Stale, true), await RaceSendAgainstOwnerTurn(control, runtime, successorRuns));
        Assert.Empty(runtime.Inputs);
        Assert.Equal(successorRuns ? "B" : null, runtime.Active);
    }

    [Fact] public async Task A_next_turn_send_while_idle_starts_a_new_turn_and_is_refused_while_a_turn_runs()
    {
        var (control, runtime) = Open(fences: true);
        var outcome = await control.SendNextTurnAsync(this.control, "epoch-1", 0, "next");
        Assert.Equal(new ControlOutcome(ControlOutcomeKind.Started, true, AffectedTurnId: "T1"), outcome);
        Assert.Equal(ControlOutcomeKind.Stale, (await control.SendNextTurnAsync(Guid.NewGuid(), "epoch-1", 0, "again")).Kind);
        Assert.Equal(1, runtime.Calls);
    }

    [Fact] public async Task A_second_controller_reusing_an_in_flight_id_neither_repeats_the_send_nor_hides_a_conflict()
    {
        var (first, runtime) = Open(fences: true);
        var (second, other) = Open(fences: true);
        var send = await Held(runtime, () => first.SendNextTurnAsync(control, "epoch-1", 0, "next"));
        Assert.Equal(ControlOutcomeKind.Uncertain, (await second.SendNextTurnAsync(control, "epoch-1", 0, "next")).Kind);
        Assert.Equal(ControlOutcomeKind.IdentityConflict, (await second.SendNextTurnAsync(control, "epoch-1", 0, "other")).Kind);
        runtime.Barrier!.SetResult();
        Assert.Equal(ControlOutcomeKind.Started, (await send).Kind);
        Assert.Equal(0, other.Calls);
    }

    ControlRequest Claimed(ControlJournal journal) { var request = new ControlRequest(control, ControlVerb.CancelTurn, "epoch-1", "A", 0, null); Assert.True(journal.TryClaim(request)); return request; }
    static string[] Above(string dir) => OperatingSystem.IsWindows() || Path.GetDirectoryName(dir) is not { } up ? [] : [up, .. Above(up)];

    [Fact] public void The_journal_fsyncs_the_folder_link_before_its_first_claim_and_every_claim_and_replace_so_a_crash_keeps_them()
    {
        var synced = new List<string>();
        var journal = new ControlJournal(folder, synced.Add);
        journal.Save(new(Claimed(journal), new ControlOutcome(ControlOutcomeKind.AlreadyCompleted, true)));
        Assert.True(new ControlJournal(folder, synced.Add).TryClaim(new(Guid.NewGuid(), ControlVerb.CancelTurn, "epoch-1", "A", 0, null)));
        var parent = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        Assert.Equal([parent, .. Above(parent), folder, folder, parent, .. Above(parent), folder], synced);
        synced.Clear();
        var nested = Path.Combine(folder, "a", "b");
        Assert.True(new ControlJournal(nested, synced.Add).TryClaim(new(control, ControlVerb.CancelTurn, "epoch-1", "A", 0, null)));
        Assert.Equal([Path.Combine(folder, "a"), folder, .. Above(folder), nested], synced); // every new link; Unix also every existing one
    }

    [Fact] public async Task Claims_racing_to_publish_one_id_leave_exactly_one_owner_whose_record_is_never_overwritten()
    {
        foreach (var id in Enumerable.Range(0, 16).Select(_ => Guid.NewGuid()))
        {
            using var start = new Barrier(4);
            var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Factory.StartNew(() => { var journal = new ControlJournal(folder, _ => { }); var request = new ControlRequest(id, ControlVerb.CancelTurn, "epoch-1", "T" + i, 0, null); start.SignalAndWait(); return journal.TryClaim(request) ? request : null; }, TaskCreationOptions.LongRunning)));
            Assert.Equal(claims.Single(claim => claim is not null), new ControlJournal(folder).Find(id)?.Request);
        }
    }

    [Fact] public void A_failed_write_leaves_no_temp_file_and_a_directory_sync_fails_closed_on_every_platform()
    {
        var journal = new ControlJournal(folder, _ => { });
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => journal.Save(new(new(control, ControlVerb.CancelTurn, null!, "A", 0, null), null)));
        Assert.Empty(Directory.GetFiles(folder));
        Assert.ThrowsAny<IOException>(() => ControlJournal.SyncDirectory(Path.Combine(folder, "missing")));
    }

    [Fact] public void A_replay_read_shares_delete_so_it_never_blocks_the_owners_atomic_replace()
    {
        var journal = new ControlJournal(folder);
        var request = Claimed(journal);
        // A replace in flight holds the record with delete access, as File.Move does.
        using var replacing = new FileStream(Path.Combine(folder, control.ToString("N") + ".json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose);
        Assert.Equal(request, journal.Find(control)?.Request);
    }

    [Fact] public void A_claim_the_folder_denies_on_an_already_recorded_id_is_lost_not_thrown()
    {
        var journal = new ControlJournal(folder);
        var request = Claimed(journal);
        var deny = OperatingSystem.IsWindows() ? new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.CreateFiles, AccessControlType.Deny) : null;
        void Acl(bool add)
        {
            if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(folder, add ? (UnixFileMode)0b101_101_101 : (UnixFileMode)0b111_000_000); return; }
            var acl = new DirectoryInfo(folder).GetAccessControl();
            if (add) { acl.AddAccessRule(deny!); } else { acl.RemoveAccessRule(deny!); }
            new DirectoryInfo(folder).SetAccessControl(acl);
        }
        Acl(add: true);
        try { Assert.False(journal.TryClaim(request)); }
        finally { Acl(add: false); }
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
        async Task Hold() { Calls++; Reached.TrySetResult(); if (Barrier is { } barrier) { await barrier.Task; } }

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
            if (Active is { } busy) { Inputs.Add((busy, text)); return new(EffectResult.Applied, busy, JoinedExistingTurn: true); }
            Start("T" + Calls);
            Inputs.Add((Active!, text));
            return new(EffectResult.Applied, Active);
        }
    }
}
