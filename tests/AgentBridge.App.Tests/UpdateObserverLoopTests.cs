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

    UpdateObserverLoop.Adapters Adapters() => new(
        new(_ => { acts.Add("ask"); running.Remove((OldPair.HostPid, OldPair.HostStarted)); running.Remove((OldPair.LauncherPid, OldPair.LauncherStarted)); return Task.CompletedTask; },
            (pid, started) => running.Contains((pid, started)), () => acts.Add("root-alias"), () => NewPair),
        new(_ => { acts.Add("stop"); return true; }, _ => { acts.Add("start"); return true; }, _ => acts.Add("account")),
        _ => false, (_, _) => helperRunning);

    async Task<string> Step()
    {
        var run = Task.Run(() => new UpdateObserverLoop(root, profile, time, _ => { }) { SwitchPoll = Poll, LockWait = TimeSpan.FromMilliseconds(50), RollbackReserve = Reserve }
            .StepAsync(Adapters(), CancellationToken.None));
        var (stepped, watchdog) = (0, System.Diagnostics.Stopwatch.StartNew());
        while (!run.IsCompleted && watchdog.Elapsed < TimeSpan.FromSeconds(60))
        {
            var timers = Volatile.Read(ref time.Timers);
            if (timers > stepped) { stepped = timers; time.Advance(Poll); }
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
}
