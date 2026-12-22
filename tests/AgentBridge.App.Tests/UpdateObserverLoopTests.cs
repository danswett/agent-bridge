using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// U4 N2a: each look of the root observer takes the one act the durable records call for.
public sealed class UpdateObserverLoopTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("observer-loop-").FullName;
    readonly string profile = Directory.CreateTempSubdirectory("observer-loop-profile-").FullName;
    readonly SteppedTime time = new();
    const string Txn = "0123456789abcdef0123456789abcdef";
    static readonly UpdateTransaction.Pair OldPair = new(100, 200, 101, 201), NewPair = new(300, 400, 301, 401);
    static readonly SlotPointer.Target Next = new(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
        new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");
    static readonly TimeSpan Reserve = TimeSpan.FromSeconds(20), Poll = TimeSpan.FromMilliseconds(250);
    readonly HashSet<(int, long)> running = [(OldPair.HostPid, OldPair.HostStarted), (OldPair.LauncherPid, OldPair.LauncherStarted),
        (NewPair.HostPid, NewPair.HostStarted), (NewPair.LauncherPid, NewPair.LauncherStarted)];
    readonly List<string> acts = [];
    bool helperRunning;

    sealed class SteppedTime() : FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero))
    {
        public int Timers;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref Timers);
            return timer;
        }
    }

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
        Directory.Delete(profile, recursive: true);
    }

    UpdateTransaction.Record Pending(bool published = true)
    {
        var now = time.GetUtcNow();
        var intent = new WriterIntent.Record(10, 20, Txn, 3, now, now + WriterIntent.UpdateBudget, now + WriterIntent.WriterBudget);
        File.WriteAllText(Path.Combine(root, "writer-intent.json"), JsonSerializer.Serialize(intent));
        var record = new UpdateTransaction.Record(Txn, 3, UpdateTransaction.Phase.PendingHealth, "0.2.0", Next, null, OldPair, intent.UpdateDeadline);
        using (var held = Lock())
        {
            new BaselineHandoff(root, time).Persist(held, intent, 10, 20, OldPair);
            new UpdateTransaction(root, time).Publish(held, intent, record);
        }
        if (published)
        {
            File.WriteAllText(Path.Combine(root, "active-slot.json"), $$"""{"Current":{{JsonSerializer.Serialize(Next)}},"Previous":null,"Generation":3}""");
        }
        SwitchHealthFiles.Write(root, SwitchHealthFiles.BaselineFile, new SwitchHealthFiles.Baseline(Txn, 3, []));
        Directory.CreateDirectory(Path.Combine(root, "current"));
        File.WriteAllText(Path.Combine(root, "current", "AgentBridge.exe"), "");
        return record;
    }

    WriterIntent.PackageLock Lock() => new WriterIntent(root, time).Lock(TimeSpan.FromSeconds(5)) ?? throw new TimeoutException();

    void Healthy(bool restored = true) => SwitchHealthFiles.Write(root, SwitchHealthFiles.ResultFile,
        new SwitchHealthFiles.Result(Txn, 3, Next.Slot.RelativePath, NewPair.HostPid, NewPair.HostStarted, true, true, restored, true, [], []));

    // Set to make the old host's ask a real bounded one that never answers (its cutoff passes while it waits); what it
    // ended with is kept.
    bool askHangs, askSent;
    Exception? askEnded;

    UpdateObserverLoop.Adapters Adapters() => new(
        record => askHangs
            ? new(async ct =>
                {
                    try
                    {
                        await ObserverHosts.AskAsync(_ => Task.FromResult(new NoChannel()), (_, _, c) => { askSent = true; return Task.Delay(Timeout.InfiniteTimeSpan, c); },
                            record, record.UpdateDeadline - Reserve, time, ct);
                    }
                    catch (Exception e) { askEnded = e; throw; }
                }, (pid, started) => running.Contains((pid, started)), () => acts.Add("root-alias"), () => NewPair)
            : new(_ => { acts.Add("ask"); running.Remove((OldPair.HostPid, OldPair.HostStarted)); running.Remove((OldPair.LauncherPid, OldPair.LauncherStarted)); return Task.CompletedTask; },
            (pid, started) => running.Contains((pid, started)), () => acts.Add("root-alias"), () => NewPair),
        (pid, started) => running.Contains((pid, started)),
        new(_ => { acts.Add("stop"); return true; }, _ => { acts.Add("start"); return true; }, _ => acts.Add("account")),
        _ => false, (_, _) => helperRunning);

    UpdateObserver.Identity? self;
    Func<string, string?> halt = _ => null;
    Func<BaselineHandoff.Record, bool> abortAcknowledged = _ => false;
    Func<string, string, string?>? trigger;

    async Task<string> Step(TimeSpan? lockWait = null, Action? looked = null, Func<bool>? idleMayAdvance = null)
    {
        var run = Task.Run(() => new UpdateObserverLoop(root, profile, time, _ => { }) { SwitchPoll = Poll, LockWait = lockWait ?? TimeSpan.FromMilliseconds(50), RollbackReserve = Reserve, Looked = looked, Self = self, Halt = halt, AbortAcknowledged = abortAcknowledged, Trigger = trigger ?? ((t, _) => t == UpdateRequest.Explicit ? null : "install-window-unknown") }
            .StepAsync(Adapters(), CancellationToken.None));
        var (stepped, watchdog, idle) = (0, System.Diagnostics.Stopwatch.StartNew(), System.Diagnostics.Stopwatch.StartNew());
        while (!run.IsCompleted && watchdog.Elapsed < TimeSpan.FromSeconds(60))
        {
            var timers = Volatile.Read(ref time.Timers);
            // One poll per wait the worker registers; one long wait (an ask that is never answered) is moved on once the
            // worker has been idle a while.
            if (timers > stepped || (idleMayAdvance?.Invoke() == true && idle.Elapsed > TimeSpan.FromMilliseconds(100))) { stepped = timers; time.Advance(Poll); idle.Restart(); }
            await Task.Delay(1);
        }
        return await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    UpdateTransaction.Record? TransactionNow => new UpdateTransaction(root, time).Read();

    [Fact]
    public async Task Nothing_to_do_is_idle()
    {
        Assert.Equal("idle", await Step());
        Assert.Empty(acts);
    }

    [Fact]
    public async Task A_published_switch_pending_health_is_completed()
    {
        Pending();
        Healthy();

        Assert.Equal("committed", await Step());
        Assert.Equal(["ask", "root-alias"], acts);
        Assert.Null(TransactionNow);
    }

    // A relaunched observer after the exit: the old pair is gone, so nothing is asked and the root alias is not started again.
    [Fact]
    public async Task A_switch_whose_old_pair_already_left_is_not_exited_again()
    {
        Pending();
        Healthy();
        running.Remove((OldPair.HostPid, OldPair.HostStarted));
        running.Remove((OldPair.LauncherPid, OldPair.LauncherStarted));

        Assert.Equal("committed", await Step());
        Assert.Empty(acts);
    }

    [Fact]
    public async Task A_recovery_already_begun_is_carried_on()
    {
        var record = Pending();
        using (var held = Lock()) { Assert.Equal("recovering", new UpdateReconciler(root, time).BeginRecovery(held, Reserve, new(Txn, 3))); }

        Assert.Equal("recovered", await Step());
        Assert.Equal(["stop", "start", "account"], acts);
        Assert.Null(TransactionNow);
    }

    // A rollback that recovered (here to legacy; to a slot in RecoveryStepsTests) ends the switch's custody as a commit
    // does: its handoff goes while its record stands, then the record, then the intent once its helper has ended; the
    // observer is idle again, ready for the next update.
    [Fact]
    public async Task A_recovered_rollback_leaves_no_custody_behind()
    {
        Pending();
        using (var held = Lock()) { Assert.Equal("recovering", new UpdateReconciler(root, time).BeginRecovery(held, Reserve, new(Txn, 3))); }

        Assert.Equal("recovered", await Step());
        Assert.Null(TransactionNow);
        Assert.False(File.Exists(Path.Combine(root, "baseline-handoff.json")));
        Assert.False(File.Exists(Path.Combine(root, "writer-intent.json")));
        Assert.Equal("idle", await Step());
    }

    // Its handoff held open a moment: the record stays (recovery is done again from it, its steps already journaled),
    // never an orphaned handoff no later look can end.
    [Fact]
    public async Task A_recovered_rollback_whose_handoff_cannot_go_yet_keeps_its_record_for_the_retry()
    {
        // Holding a file open blocks its delete only on Windows; Unix unlinks it anyway.
        if (!OperatingSystem.IsWindows()) { return; }

        Pending();
        using (var held = Lock()) { Assert.Equal("recovering", new UpdateReconciler(root, time).BeginRecovery(held, Reserve, new(Txn, 3))); }
        var handoff = Path.Combine(root, "baseline-handoff.json");
        using (new FileStream(handoff, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal("handoff-held", await Step());
            Assert.Equal(UpdateTransaction.Phase.Recovering, TransactionNow!.Phase);
        }

        Assert.Equal("recovered", await Step());
        Assert.Equal(["stop", "start", "account"], acts);
        Assert.Null(TransactionNow);
        Assert.False(File.Exists(handoff));
        Assert.Equal("idle", await Step());
    }

    [Fact]
    public async Task Terminal_failed_recovery_is_left_as_it_is()
    {
        Pending();
        using (var held = Lock()) { Assert.Equal("recovering", new UpdateReconciler(root, time).BeginRecovery(held, Reserve, new(Txn, 3))); }
        time.Advance(WriterIntent.UpdateBudget);
        using (var held = Lock()) { Assert.Equal("failed-recovery", new UpdateReconciler(root, time).ContinueRecovery(held, new(_ => true, _ => true, _ => { }))); }
        var failed = TransactionNow;

        Assert.Equal("failed-recovery", await Step());
        Assert.Empty(acts);
        Assert.Equal(failed, TransactionNow);
    }

    [Fact]
    public async Task An_unpublished_switch_whose_helper_ended_is_aborted()
    {
        Pending(published: false);

        Assert.Equal("aborted", await Step());
        Assert.Equal(UpdateTransaction.Phase.Aborting, TransactionNow!.Phase);
        Assert.Empty(acts);
    }

    [Fact]
    public async Task A_live_helper_inside_its_deadline_keeps_its_switch()
    {
        var record = Pending(published: false);
        helperRunning = true;

        Assert.Equal("owner-live", await Step());
        Assert.Equal(record, TransactionNow);
        Assert.Empty(acts);
    }

    // The transaction can change while the look waits for the lock: what it completes is what it found under the lock.
    [Fact]
    public async Task A_switch_replaced_while_the_look_waits_for_the_lock_is_not_completed_for_the_old_one()
    {
        var a = Pending();
        const string TxnB = "fedcba9876543210fedcba9876543210";
        using var holding = new ManualResetEventSlim();
        using var replace = new ManualResetEventSlim();
        Exception? failed = null;
        var holder = new Thread(() =>
        {
            using var held = Lock();
            holding.Set();
            replace.Wait(TimeSpan.FromSeconds(30));
            try
            {
            // A finished elsewhere (its handoff gone while its record took over, then the record); B (generation 5)
            // published, with its own baseline and a passing result.
            var handoffs = new BaselineHandoff(root, time);
            if (handoffs.Clear(held, handoffs.Read()!) is { } kept) { throw new InvalidOperationException(kept); }
            if (new UpdateTransaction(root, time).Clear(held, a) is { } stays) { throw new InvalidOperationException(stays); }
            var now = time.GetUtcNow();
            var intent = new WriterIntent.Record(11, 21, TxnB, 5, now, now + WriterIntent.UpdateBudget, now + WriterIntent.WriterBudget);
            File.WriteAllText(Path.Combine(root, "writer-intent.json"), JsonSerializer.Serialize(intent));
            handoffs.Persist(held, intent, 11, 21, OldPair);
            new UpdateTransaction(root, time).Publish(held, intent, new(TxnB, 5, UpdateTransaction.Phase.PendingHealth, "0.2.0", Next, null, OldPair, intent.UpdateDeadline));
            File.WriteAllText(Path.Combine(root, "active-slot.json"), $$"""{"Current":{{JsonSerializer.Serialize(Next)}},"Previous":null,"Generation":5}""");
            SwitchHealthFiles.Write(root, SwitchHealthFiles.BaselineFile, new SwitchHealthFiles.Baseline(TxnB, 5, []));
            SwitchHealthFiles.Write(root, SwitchHealthFiles.ResultFile,
                new SwitchHealthFiles.Result(TxnB, 5, Next.Slot.RelativePath, NewPair.HostPid, NewPair.HostStarted, true, true, true, true, [], []));
            }
            catch (Exception e) { failed = e; }
        }) { IsBackground = true };
        holder.Start();
        Assert.True(holding.Wait(TimeSpan.FromSeconds(10)));
        try
        {
            // The look has read A (only then is the replacement let go), then waits for the lock; A is replaced by B
            // before it gets it.
            var outcome = await Step(TimeSpan.FromSeconds(10), () => { Assert.Equal(a, TransactionNow); replace.Set(); });

            Assert.Null(failed);
            Assert.Equal("committed", outcome);
            Assert.Null(TransactionNow);
        }
        finally
        {
            replace.Set();
            holder.Join(TimeSpan.FromSeconds(10));
        }
    }

    sealed class NoChannel : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }

    // The ask's own cutoff passing is the exit step's failed ask: the switch is recovered by this same look, inside its
    // deadline, never left pending for a relaunch.
    [Fact]
    public async Task An_ask_cut_off_at_the_cutoff_leads_to_recovery_not_an_escape()
    {
        Pending();
        askHangs = true;

        // Time moves on its own only once the ask is out and waiting for its answer.
        Assert.Equal("recovered", await Step(idleMayAdvance: () => askSent));
        Assert.Equal(["stop", "start", "account"], acts.Where(a => a is "stop" or "start" or "account"));
        Assert.Null(TransactionNow);
        // The ask itself ended as a timeout, the exit step's failed ask, not as a cancellation.
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref askEnded) is not null, TimeSpan.FromSeconds(5)));
        Assert.IsType<TimeoutException>(askEnded);
    }

    // Only a record published but its pointer not yet moved is acknowledged, and only by an observer that knows itself.
    [Theory]
    [InlineData("unpublished", true)]
    [InlineData("published", false)]
    [InlineData("no-self", false)]
    [InlineData("aborting", false)]
    public async Task Only_an_unpublished_record_pending_health_is_acknowledged(string state, bool acknowledged)
    {
        var record = Pending(published: state == "published");
        self = state == "no-self" ? null : new(41, 410);
        helperRunning = true;
        if (state == "aborting")
        {
            using var held = Lock();
            new UpdateTransaction(root, time).Advance(held, record, record with { Phase = UpdateTransaction.Phase.Aborting });
        }

        await Step();

        Assert.Equal(acknowledged, new UpdateAcknowledgment(root, time).Acknowledged(record));
    }

    // An acknowledgment that cannot be written just now (the committer is reading it) fails no look: the next one writes it.
    [Fact]
    public async Task An_acknowledgment_that_cannot_be_written_yet_is_written_on_a_later_look()
    {
        var record = Pending(published: false);
        self = new(41, 410);
        helperRunning = true;
        var blocked = Directory.CreateDirectory(Path.Combine(root, UpdateAcknowledgment.FileName)).FullName;

        // Tried again shortly, then this look ends at once: no wait on the lock the committer holds.
        using (var holder = new LockHolderThread(root, time))
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal("ack-pending", await Step(lockWait: TimeSpan.FromSeconds(10)));
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(5));
        }
        Assert.False(new UpdateAcknowledgment(root, time).Acknowledged(record));

        Directory.Delete(blocked);
        Assert.Equal("owner-live", await Step());
        Assert.True(new UpdateAcknowledgment(root, time).Acknowledged(record));
    }

    // The committer's package lock, held on a thread of its own until disposed.
    sealed class LockHolderThread : IDisposable
    {
        readonly ManualResetEventSlim holding = new(), release = new();
        readonly Thread thread;
        public LockHolderThread(string root, TimeProvider time)
        {
            thread = new Thread(() => { using var held = new WriterIntent(root, time).Lock(TimeSpan.FromSeconds(5)); holding.Set(); release.Wait(TimeSpan.FromSeconds(60)); }) { IsBackground = true };
            thread.Start();
            holding.Wait(TimeSpan.FromSeconds(10));
        }
        public void Dispose() { release.Set(); thread.Join(TimeSpan.FromSeconds(10)); holding.Dispose(); release.Dispose(); }
    }

    static UpdateObserver.Identity Me()
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        return new(me.Id, me.StartTime.ToUniversalTime().Ticks);
    }

    UpdateRequest.Request Asked(long generation = 3, long? oldGeneration = null, UpdateObserver.Identity? helper = null, string trigger = UpdateRequest.Explicit, string requester = "work")
    {
        var who = helper ?? Me();
        return new("fedcba9876543210fedcba9876543210", generation, oldGeneration, Next, who.Pid, who.Started, trigger, requester);
    }

    // A requested helper, its gates passing under the lock, is admitted: its intent is registered, the request consumed.
    [Fact]
    public async Task A_requested_helper_is_admitted_by_registering_its_intent()
    {
        new UpdateObserver(root).Ready(Me(), Me());
        Directory.CreateDirectory(Path.Combine(root, Next.Slot.RelativePath));
        new UpdateRequest(root).Write(Asked());

        Assert.Equal("admitted", await Step());

        var intent = new WriterIntent(root, time).Read()!;
        Assert.Equal((Me().Pid, Me().Started, "fedcba9876543210fedcba9876543210", 3L), (intent.Pid, intent.Started, intent.Transaction, intent.Generation));
        Assert.False(File.Exists(Path.Combine(root, UpdateRequest.FileName)));
    }

    [Theory]
    [InlineData("helper-gone", "helper-not-running")]
    [InlineData("pointer-moved", "pointer-changed")]
    [InlineData("not-newer", "generation-not-newer")]
    [InlineData("slot-missing", "slot-missing")]
    [InlineData("no-watchdog", "watchdog-not-ready")]
    public async Task A_request_whose_gates_fail_is_refused_and_consumed(string gap, string why)
    {
        if (gap != "no-watchdog") { new UpdateObserver(root).Ready(Me(), Me()); }
        if (gap != "slot-missing") { Directory.CreateDirectory(Path.Combine(root, Next.Slot.RelativePath)); }
        new UpdateRequest(root).Write(gap switch
        {
            "helper-gone" => Asked(helper: new(Me().Pid, Me().Started + 1)),
            "pointer-moved" => Asked(oldGeneration: 2),
            _ => Asked(),
        });
        if (gap == "not-newer")
        {
            File.WriteAllText(Path.Combine(root, "active-slot.json"), $$"""{"Current":{{JsonSerializer.Serialize(Next)}},"Previous":null,"Generation":1}""");
            new UpdateRequest(root).Write(Asked(generation: 1, oldGeneration: 1));
        }

        var outcome = await Step();

        Assert.Equal("request-refused: " + why, outcome);
        Assert.Null(new WriterIntent(root, time).Read());
        Assert.False(File.Exists(Path.Combine(root, UpdateRequest.FileName)));
    }

    // A switch in flight keeps any request waiting: it is neither admitted nor consumed.
    [Fact]
    public async Task A_request_waits_while_a_switch_is_in_flight()
    {
        Pending(published: false);
        helperRunning = true;
        new UpdateRequest(root).Write(Asked(generation: 5));

        Assert.Equal("owner-live", await Step());
        Assert.True(File.Exists(Path.Combine(root, UpdateRequest.FileName)));
    }

    // A request written while another is being taken waits for the next look: only the one read is consumed.
    [Fact]
    public void A_request_written_while_one_is_taken_is_kept()
    {
        var requests = new UpdateRequest(root, claimed: () => new UpdateRequest(root).Write(Asked(generation: 9)));
        new UpdateRequest(root).Write(Asked(generation: 3));

        Assert.Equal(3, requests.Take()!.Generation);
        Assert.Equal(9, new UpdateRequest(root).Take()!.Generation);
    }

    // A slot reference that is not one (no slot, no path, outside slots/) is consumed as damage, never dereferenced.
    [Theory]
    [InlineData("""{"Slot":null,"Package":"packages/0.2.0.nupkg"}""")]
    [InlineData("""{"Slot":{"RelativePath":null,"Version":"0.2.0","Digest":{"Algorithm":"sha256","Hex":"aa"},"ManifestIdentity":"i"},"Package":"packages/0.2.0.nupkg"}""")]
    // Otherwise valid (a whole digest): only its path is wrong.
    [InlineData("""{"Slot":{"RelativePath":"../../elsewhere","Version":"0.2.0","Digest":{"Algorithm":"SHA256","Hex":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},"ManifestIdentity":"i"},"Package":"packages/0.2.0.nupkg"}""")]
    [InlineData("""{"Slot":{"RelativePath":"slots/0.2.0-a/nested","Version":"0.2.0","Digest":{"Algorithm":"SHA256","Hex":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},"ManifestIdentity":"i"},"Package":"packages/0.2.0.nupkg"}""")]
    public void A_request_with_a_damaged_slot_reference_is_consumed_as_damage(string next)
    {
        File.WriteAllText(Path.Combine(root, UpdateRequest.FileName),
            $$"""{"Transaction":"fedcba9876543210fedcba9876543210","Generation":3,"OldGeneration":null,"Next":{{next}},"HelperPid":1,"HelperStarted":1,"Trigger":"explicit"}""");

        Assert.Null(new UpdateRequest(root).Take());
        Assert.False(File.Exists(Path.Combine(root, UpdateRequest.FileName)));
    }

    // A legacy restoration's mark counts: a generation at or under it is not newer.
    [Fact]
    public async Task A_generation_under_the_legacy_mark_is_refused()
    {
        new UpdateObserver(root).Ready(Me(), Me());
        Directory.CreateDirectory(Path.Combine(root, Next.Slot.RelativePath));
        File.WriteAllText(Path.Combine(root, "slot-generation.json"), """{"Generation":10}""");
        new UpdateRequest(root).Write(Asked(generation: 3));

        Assert.Equal("request-refused: generation-not-newer", await Step());
    }

    // An admitted helper that has not handed off yet keeps its turn while it runs (a request waits); once it has provably
    // ended, its intent goes and the next request is admitted.
    [Fact]
    public async Task An_admitted_helper_keeps_its_turn_until_it_has_ended()
    {
        new UpdateObserver(root).Ready(Me(), Me());
        Directory.CreateDirectory(Path.Combine(root, Next.Slot.RelativePath));
        using (var held = Lock()) { new WriterIntent(root, time).Register(held, 500, 600, "0123456789abcdef0123456789abcdef", 2, () => null); }
        running.Add((500, 600));
        new UpdateRequest(root).Write(Asked());

        Assert.Equal("helper-admitted", await Step());
        Assert.True(File.Exists(Path.Combine(root, UpdateRequest.FileName)));

        running.Remove((500, 600));
        Assert.Equal("intent-cleared", await Step());
        Assert.Equal("admitted", await Step());
        Assert.Equal(3, new WriterIntent(root, time).Read()!.Generation);
    }

    // An acknowledgment that cannot be written never keeps a dead or expired owner's switch from its abort.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task A_blocked_acknowledgment_does_not_hold_a_dead_or_expired_owners_abort(bool ownerRuns, bool expired)
    {
        var record = Pending(published: false);
        self = new(41, 410);
        helperRunning = ownerRuns;
        Directory.CreateDirectory(Path.Combine(root, UpdateAcknowledgment.FileName));
        if (expired) { time.Advance(WriterIntent.WriterBudget); }

        Assert.Equal("aborted", await Step());
        Assert.Equal(UpdateTransaction.Phase.Aborting, TransactionNow!.Phase);
    }

    // A replacement observer says it again, under its own identity, so the committer rechecks the one that runs.
    [Fact]
    public async Task A_replacement_observer_acknowledges_under_its_own_identity()
    {
        var record = Pending(published: false);
        helperRunning = true;
        new UpdateAcknowledgment(root, time).Acknowledge(record, new(41, 410));
        self = new(42, 420);

        await Step();

        Assert.True(new UpdateAcknowledgment(root, time).Acknowledged(record, new(42, 420)));
        Assert.Equal(new UpdateObserver.Identity(42, 420), await new UpdateAcknowledgment(root, time).WaitAsync(record, time.GetUtcNow(), Poll));
    }

    // A helper admitted (its intent registered) that died before any handoff: its intent goes once it has provably ended,
    // never while it runs, so it never blocks the next update.
    [Fact]
    public async Task An_admitted_helper_that_died_before_handing_off_has_its_intent_cleared()
    {
        var now = time.GetUtcNow();
        File.WriteAllText(Path.Combine(root, "writer-intent.json"), JsonSerializer.Serialize(new WriterIntent.Record(500, 600, Txn, 2, now, now + WriterIntent.UpdateBudget, now + WriterIntent.WriterBudget)));
        helperRunning = true;
        running.Add((500, 600));

        Assert.Equal("helper-admitted", await Step());
        Assert.NotNull(new WriterIntent(root, time).Read());

        helperRunning = false;
        running.Remove((500, 600));
        Assert.Equal("intent-cleared", await Step());
        Assert.Null(new WriterIntent(root, time).Read());
        Assert.Equal("idle", await Step());
    }

    // U5: a release the halt policy refuses is never admitted; the request is consumed and no intent is registered. Unset,
    // the gate refuses everything.
    [Fact]
    public async Task A_halted_release_is_refused_at_admission()
    {
        new UpdateObserver(root).Ready(Me(), Me());
        Directory.CreateDirectory(Path.Combine(root, Next.Slot.RelativePath));
        new UpdateRequest(root).Write(Asked());
        halt = release => release == Next.Slot.Version ? "release-halted" : null;

        Assert.Equal("request-refused: release-halted", await Step());
        Assert.Null(new WriterIntent(root, time).Read());
        Assert.False(File.Exists(Path.Combine(root, UpdateRequest.FileName)));
        Assert.Equal("halt-policy-unavailable", new UpdateObserverLoop(root, profile, time, _ => { }).Halt("0.2.0"));
    }

    // U5: a window's trigger is refused at admission once its window has closed (or a hold is set); an explicit one is not,
    // and unset, only an explicit trigger is admitted. A request with no trigger is damage.
    [Theory]
    [InlineData(UpdateRequest.Window, "outside-install-window", "request-refused: outside-install-window")]
    [InlineData(UpdateRequest.Explicit, "outside-install-window", "admitted")]
    [InlineData(UpdateRequest.Window, null, "request-refused: install-window-unknown")]
    public async Task A_windows_trigger_is_refused_once_its_window_has_closed(string kind, string? closed, string outcome)
    {
        new UpdateObserver(root).Ready(Me(), Me());
        Directory.CreateDirectory(Path.Combine(root, Next.Slot.RelativePath));
        new UpdateRequest(root).Write(Asked(trigger: kind));
        if (closed is not null) { trigger = (t, _) => t == UpdateRequest.Explicit ? null : closed; }

        Assert.Equal(outcome, await Step());
        Assert.False(File.Exists(Path.Combine(root, UpdateRequest.FileName)));
    }

    // The trigger is judged under the package lock, never before it: a look that cannot take the lock asks nothing and
    // leaves the request, and a hold set while it waited refuses it on the next look, with no intent registered.
    [Fact]
    public async Task The_trigger_is_judged_only_under_the_package_lock()
    {
        new UpdateObserver(root).Ready(Me(), Me());
        Directory.CreateDirectory(Path.Combine(root, Next.Slot.RelativePath));
        new UpdateRequest(root).Write(Asked(trigger: UpdateRequest.Window));
        var asked = new List<string>();
        string? held = null;
        trigger = (t, requester) => { asked.Add(requester); return held; };

        using (var holder = new LockHolderThread(root, time))
        {
            Assert.Equal("lock-held", await Step());
            Assert.Empty(asked);
            Assert.True(File.Exists(Path.Combine(root, UpdateRequest.FileName)));
            held = "updates-held";
        }

        Assert.Equal("request-refused: updates-held", await Step());
        Assert.Equal(["work"], asked);
        Assert.Null(new WriterIntent(root, time).Read());
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"Trigger\":\"\"")]
    [InlineData(",\"Trigger\":\"window\"")]
    [InlineData(",\"Trigger\":\"window\",\"Profile\":\"..\\\\work\"")]
    public void A_request_with_no_trigger_or_profile_is_consumed_as_damage(string trigger)
    {
        File.WriteAllText(Path.Combine(root, UpdateRequest.FileName),
            $$"""{"Transaction":"fedcba9876543210fedcba9876543210","Generation":3,"OldGeneration":null,"Next":{{JsonSerializer.Serialize(Next)}},"HelperPid":1,"HelperStarted":1{{trigger}}}""");

        Assert.Null(new UpdateRequest(root).Take());
    }

    // U5: a legacy switch's observer ended after the old pair left but before it started the root alias (its own stop
    // marker still stands): the relaunched observer finishes that start once, and the switch completes. A person's Stop in
    // its place starts nothing.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_legacy_start_left_unfinished_is_finished_once_by_a_relaunched_observer(bool ours)
    {
        Pending();
        Healthy();
        running.Remove((OldPair.HostPid, OldPair.HostStarted));
        running.Remove((OldPair.LauncherPid, OldPair.LauncherStarted));
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, ours ? LegacySwitch.MarkerText(3) : "stopped by a person");

        Assert.Equal("committed", await Step());
        Assert.Equal(ours ? ["root-alias"] : [], acts);
        // Its own marker gone, no later look can start it again.
        Assert.Equal(!ours, File.Exists(marker));
    }

    // U5: a committed switch leaves no custody behind (its handoff, record and, once its helper has ended, its intent), so
    // the next look is idle and the next update may come; a helper still running keeps its intent until it has ended.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_committed_switch_leaves_no_custody_behind(bool helperStillRuns)
    {
        Pending();
        Healthy();
        if (helperStillRuns) { running.Add((10, 20)); }

        Assert.Equal("committed", await Step());
        Assert.Null(TransactionNow);
        Assert.Null(new BaselineHandoff(root, time).Read());
        Assert.Equal(helperStillRuns, new WriterIntent(root, time).Read() is not null);

        if (helperStillRuns)
        {
            Assert.Equal("helper-admitted", await Step());
            running.Remove((10, 20));
            Assert.Equal("intent-cleared", await Step());
        }
        Assert.Equal("idle", await Step());
    }

    // U5: a release that failed to activate twice is refused at admission, its request consumed and no intent registered.
    [Fact]
    public async Task A_release_that_failed_twice_is_refused_at_admission()
    {
        new UpdateObserver(root).Ready(Me(), Me());
        Directory.CreateDirectory(Path.Combine(root, Next.Slot.RelativePath));
        File.WriteAllText(Path.Combine(root, ObserverRecovery.FailuresFile), JsonSerializer.Serialize(new ObserverRecovery.Journal(false,
            [new(Next.Slot.Version, 1, time.GetUtcNow()), new(Next.Slot.Version, 2, time.GetUtcNow())])));
        new UpdateRequest(root).Write(Asked());

        Assert.Equal("request-refused: release-failed-twice", await Step());
        Assert.Null(new WriterIntent(root, time).Read());
        Assert.False(File.Exists(Path.Combine(root, UpdateRequest.FileName)));
    }

    // A handoff held open a moment at the commit is kept with its record (the takeover) and tried again under the lock
    // until it goes, so the commit never leaves a handoff behind.
    [Fact]
    public async Task A_handoff_held_open_at_the_commit_is_retried_until_it_goes()
    {
        // Holding a file open blocks its delete only on Windows; Unix unlinks it anyway.
        if (!OperatingSystem.IsWindows()) { return; }

        Pending();
        Healthy();
        var handoff = Path.Combine(root, "baseline-handoff.json");
        var open = new FileStream(handoff, FileMode.Open, FileAccess.Read, FileShare.Read);
        // Released only after several polls of the commit's retry, all inside the health cutoff; never waited on unbounded,
        // and released whatever happens, so a commit that does not retry fails here instead of hanging the run.
        var timers = Volatile.Read(ref time.Timers);
        var release = Task.Run(async () =>
        {
            try
            {
                var waited = System.Diagnostics.Stopwatch.StartNew();
                while (Volatile.Read(ref time.Timers) < timers + 3)
                {
                    if (waited.Elapsed > TimeSpan.FromSeconds(30)) { throw new TimeoutException("the commit did not retry"); }
                    await Task.Delay(1);
                }
                Assert.True(File.Exists(handoff));
                Assert.NotNull(TransactionNow);
            }
            finally { open.Dispose(); }
        });
        try { Assert.Equal("committed", await Step()); }
        finally { open.Dispose(); }
        await release;

        Assert.False(File.Exists(handoff));
        Assert.Null(TransactionNow);
        Assert.Equal("idle", await Step());
    }

    // U5: an aborted switch (its helper gone before the pointer moved) is completed once the old host acknowledged the abort:
    // record, handoff and intent cleared, the old pointer standing, and the next look idle. Unacknowledged, it stands.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_acknowledged_abort_is_completed_and_the_next_update_may_come(bool acknowledged)
    {
        Pending(published: false);
        abortAcknowledged = _ => acknowledged;

        Assert.Equal(acknowledged ? "abort-cleared" : "aborted", await Step());

        Assert.Equal(acknowledged, TransactionNow is null);
        Assert.Equal(acknowledged, new BaselineHandoff(root, time).Read() is null);
        Assert.Equal(acknowledged, new WriterIntent(root, time).Read() is null);
        Assert.False(File.Exists(Path.Combine(root, "active-slot.json")));
        Assert.Equal(acknowledged ? "idle" : "aborted", await Step());
    }

    // The loop this machine runs acknowledges every abort while nothing is fenced on the old host.
    [Fact]
    public void The_observer_acknowledges_aborts_while_nothing_is_fenced()
    {
        var loop = AgentBridge.HostLauncher.ObserverMode.Loop(root, profile, Me(), _ => { });
        Assert.True(loop.AbortAcknowledged(new BaselineHandoff.Record("0123456789abcdef0123456789abcdef", 3, BaselineHandoff.Phase.Aborting, 10, 20,
            time.GetUtcNow(), time.GetUtcNow(), 1, OldPair)));
    }

    // One that cannot be finished yet (its marker's lock is held a while) is tried again, never skipped to the health gate:
    // its own marker still stands, so the root alias has not started.
    [Fact]
    public async Task A_legacy_start_that_cannot_take_its_lock_yet_is_tried_again()
    {
        Pending();
        Healthy();
        running.Remove((OldPair.HostPid, OldPair.HostStarted));
        running.Remove((OldPair.LauncherPid, OldPair.LauncherStarted));
        var marker = Path.Combine(profile, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, LegacySwitch.MarkerText(3));
        var held = HostLauncherContract.LockStopMarker(profile, TimeSpan.FromSeconds(5)) ?? throw new TimeoutException();
        var release = Task.Delay(TimeSpan.FromSeconds(2.5)).ContinueWith(_ => held.Dispose());
        try { Assert.Equal("committed", await Step()); }
        finally { await release; }

        Assert.Equal(["root-alias"], acts);
        Assert.False(File.Exists(marker));
    }
}

