using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// U4c: after publication the old pair leaves, the new host's health is judged, and the switch commits or is recovered,
// always inside its own update deadline.
public sealed class SwitchCompletionTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("switch-completion-").FullName;
    readonly string profile = Directory.CreateTempSubdirectory("switch-completion-profile-").FullName;
    readonly SteppedTime time = new();

    // Counts the waits the worker registers, so the driver moves time only as fast as the worker reaches them.
    sealed class SteppedTime() : FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero))
    {
        public int Timers;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Counted once registered, so an advance it prompts always reaches it.
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref Timers);
            return timer;
        }
    }
    const string Txn = "0123456789abcdef0123456789abcdef";
    static readonly UpdateTransaction.Pair OldPair = new(100, 200, 101, 201);
    static readonly UpdateTransaction.Pair NewPair = new(300, 400, 301, 401);
    static readonly SlotPointer.Target Next = new(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
        new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");
    static readonly TimeSpan Reserve = TimeSpan.FromSeconds(20);
    readonly HashSet<(int, long)> running = [(OldPair.HostPid, OldPair.HostStarted), (OldPair.LauncherPid, OldPair.LauncherStarted)];
    bool newHostUp = true, newLauncherUp = true;
    Func<int, bool> stops = _ => true;
    readonly List<string> recovered = [];

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
        Directory.Delete(profile, recursive: true);
    }

    UpdateTransaction.Record Published()
    {
        var now = time.GetUtcNow();
        var intent = new WriterIntent.Record(10, 20, Txn, 3, now, now + WriterIntent.UpdateBudget, now + WriterIntent.WriterBudget);
        File.WriteAllText(Path.Combine(root, "writer-intent.json"), JsonSerializer.Serialize(intent));
        var record = new UpdateTransaction.Record(Txn, 3, UpdateTransaction.Phase.PendingHealth, "0.2.0", Next, null, OldPair, intent.UpdateDeadline);
        using (var held = new WriterIntent(root, time).Lock(TimeSpan.FromSeconds(5)) ?? throw new TimeoutException())
        {
            new BaselineHandoff(root, time).Persist(held, intent, 10, 20, OldPair);
            new UpdateTransaction(root, time).Publish(held, intent, record);
        }
        File.WriteAllText(Path.Combine(root, "active-slot.json"),
            $$"""{"Current":{{JsonSerializer.Serialize(Next)}},"Previous":null,"Generation":3}""");
        SwitchHealthFiles.Write(root, SwitchHealthFiles.BaselineFile, new SwitchHealthFiles.Baseline(Txn, 3, []));
        // A first switch from legacy rolls back to legacy current.
        Directory.CreateDirectory(Path.Combine(root, "current"));
        File.WriteAllText(Path.Combine(root, "current", "AgentBridge.exe"), "");
        return record;
    }

    void Healthy(bool restored = true, int pid = 300) => SwitchHealthFiles.Write(root, SwitchHealthFiles.ResultFile,
        new SwitchHealthFiles.Result(Txn, 3, Next.Slot.RelativePath, pid, NewPair.HostStarted, true, true, restored, true, [], []));

    SwitchCompletion.Hosts Hosts(Action? onNewHostLook = null) => new(
        _ => { running.Clear(); return Task.CompletedTask; },
        (pid, started) => running.Contains((pid, started)) || (newHostUp && (pid, started) == (NewPair.HostPid, NewPair.HostStarted))
            || (newLauncherUp && (pid, started) == (NewPair.LauncherPid, NewPair.LauncherStarted)),
        () => { },
        () => { onNewHostLook?.Invoke(); return newHostUp ? NewPair : null; });

    // stops says whether each stop attempt (1, 2, ...) proved the failed pair ended.
    UpdateReconciler.RecoveryActions Recovery() => new(
        _ => { recovered.Add("stop"); return stops(recovered.Count(r => r == "stop")); }, _ => { recovered.Add("start"); return true; }, _ => recovered.Add("account"));

    // Drives fake time one poll per wait the worker registers, until the run finishes; a real-time watchdog only
    // catches a hang. beforeAdvance sees the time the next step reaches.
    async Task<string> Drive(Task<string> run, Action<DateTimeOffset>? beforeAdvance = null)
    {
        var (stepped, watchdog) = (0, System.Diagnostics.Stopwatch.StartNew());
        while (!run.IsCompleted && watchdog.Elapsed < TimeSpan.FromSeconds(60))
        {
            var timers = Volatile.Read(ref time.Timers);
            if (timers > stepped)
            {
                stepped = timers;
                beforeAdvance?.Invoke(time.GetUtcNow() + Poll);
                time.Advance(Poll);
            }
            await Task.Delay(1);
        }
        return await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    Task<string> Run(UpdateTransaction.Record record, SwitchCompletion.Hosts hosts, DateTimeOffset? exitBy = null) =>
        Task.Run(() => new SwitchCompletion(root, profile, time, _ => { }) { Poll = Poll, LockWait = TimeSpan.FromMilliseconds(50) }.RunAsync(record, true, exitBy ?? record.UpdateDeadline, Reserve, hosts, Recovery()));

    UpdateTransaction.Record? TransactionNow => new UpdateTransaction(root, time).Read();

    [Fact]
    public async Task A_new_host_that_passes_commits_the_switch()
    {
        var record = Published();
        Healthy();

        Assert.Equal("committed", await Drive(Run(record, Hosts())));
        Assert.Null(TransactionNow);
        Assert.Empty(recovered);
        // The switch is closed: its handoff and its exited helper's intent go too, so the next update is not refused.
        Assert.False(File.Exists(Path.Combine(root, "baseline-handoff.json")));
        Assert.False(File.Exists(Path.Combine(root, "writer-intent.json")));
    }

    [Fact]
    public async Task A_failed_health_result_recovers_at_once()
    {
        var record = Published();
        Healthy(restored: false);

        Assert.Equal("recovered", await Drive(Run(record, Hosts())));
        Assert.Equal(["stop", "start", "account"], recovered);
        Assert.Null(TransactionNow);
        Assert.False(File.Exists(Path.Combine(root, "baseline-handoff.json")));
        Assert.False(File.Exists(Path.Combine(root, "writer-intent.json")));
        Assert.True(time.GetUtcNow() < record.UpdateDeadline - Reserve);
    }

    [Fact]
    public async Task A_result_for_another_host_is_ignored_until_this_one_passes()
    {
        var record = Published();
        Healthy(pid: 999);
        var looks = 0;

        Assert.Equal("committed", await Drive(Run(record, Hosts(() => { if (++looks == 3) { Healthy(); } }))));
        Assert.True(looks >= 3);
        Assert.Empty(recovered);
    }

    [Fact]
    public async Task No_passing_result_by_the_cutoff_recovers_inside_the_deadline()
    {
        var record = Published();

        Assert.Equal("recovered", await Drive(Run(record, Hosts())));
        Assert.Equal(["stop", "start", "account"], recovered);
        Assert.InRange(time.GetUtcNow(), record.UpdateDeadline - Reserve, record.UpdateDeadline);
    }

    [Fact]
    public async Task A_new_host_that_ends_before_passing_recovers_at_once()
    {
        var record = Published();
        var looks = 0;

        Assert.Equal("recovered", await Drive(Run(record, Hosts(() => { if (++looks == 2) { newHostUp = false; } }))));
        Assert.Equal(["stop", "start", "account"], recovered);
        Assert.True(time.GetUtcNow() < record.UpdateDeadline - Reserve);
    }

    // Its launcher counts too: a pair whose launcher ended before it passed has failed, result or not.
    [Fact]
    public async Task A_new_launcher_that_ends_before_passing_recovers_at_once()
    {
        var record = Published();
        var looks = 0;

        Assert.Equal("recovered", await Drive(Run(record, Hosts(() => { if (++looks == 2) { newLauncherUp = false; } }))));
        Assert.Equal(["stop", "start", "account"], recovered);
        Assert.True(time.GetUtcNow() < record.UpdateDeadline - Reserve);
    }

    // An exit cutoff later than the health cutoff is held to it, so recovery keeps its reserve.
    [Theory]
    [InlineData(5)]
    [InlineData(60)]
    public async Task An_old_pair_that_does_not_leave_by_its_cutoff_recovers(int exitSeconds)
    {
        var record = Published();
        Healthy();
        var hosts = Hosts() with { AskRestart = _ => Task.CompletedTask };

        Assert.Equal("recovered", await Drive(Run(record, hosts, time.GetUtcNow().AddSeconds(exitSeconds))));
        Assert.Equal(["stop", "start", "account"], recovered);
        Assert.True(time.GetUtcNow() < record.UpdateDeadline);
    }

    // Sleep or a reboot past the whole deadline before it ran: the old pair was never asked to leave, so that is no
    // evidence against the release; recovery gets its own reserve and charges nothing.
    [Fact]
    public async Task A_switch_first_run_past_its_deadline_recovers_uncharged()
    {
        var record = Published();
        Healthy();
        time.Advance(WriterIntent.UpdateBudget + TimeSpan.FromSeconds(1));

        Assert.Equal("recovered", await Drive(Run(record, Hosts())));
        Assert.Equal(["stop", "start"], recovered);
        Assert.Null(TransactionNow);
    }

    [Fact]
    public async Task A_damaged_health_result_is_a_failure()
    {
        var record = Published();
        File.WriteAllText(Path.Combine(root, SwitchHealthFiles.ResultFile), "{\"Transaction\":");

        Assert.Equal("recovered", await Drive(Run(record, Hosts())));
        Assert.True(time.GetUtcNow() < record.UpdateDeadline - Reserve);
    }

    [Fact]
    public async Task A_pass_found_only_after_the_cutoff_does_not_commit()
    {
        var record = Published();
        Healthy();
        // The look itself takes the clock past the cutoff.
        var hosts = Hosts(() => time.SetUtcNow(record.UpdateDeadline - Reserve));

        Assert.Equal("recovered", await Drive(Run(record, hosts)));
        Assert.Equal(["stop", "start", "account"], recovered);
    }

    [Fact]
    public async Task A_cutoff_that_passes_while_the_commit_waits_for_the_lock_recovers_instead()
    {
        var record = Published();
        Healthy();
        LockHolder? holder = null;
        var looks = 0;
        try
        {
            // Taken elsewhere as the pass is found; released just before the step that crosses the cutoff, so the
            // commit's next attempt gets the lock past it.
            var outcome = await Drive(Run(record, Hosts(() => { looks++; holder ??= new LockHolder(root, time); })), next =>
            {
                if (next >= record.UpdateDeadline - Reserve && holder is { Released: false }) { holder.Release(); }
            });

            Assert.Equal("recovered", outcome);
            Assert.Equal(1, looks);
            Assert.Equal(["stop", "start", "account"], recovered);
        }
        finally { holder?.Dispose(); }
    }

    [Fact]
    public async Task A_new_host_replaced_before_passing_recovers_even_if_the_replacement_passes()
    {
        var record = Published();
        var looks = 0;
        UpdateTransaction.Pair first = new(299, 399, 298, 398);
        var plain = Hosts();
        var hosts = plain with
        {
            // The first pair still runs: only the replacement tells it apart.
            Alive = (pid, started) => (pid, started) == (first.HostPid, first.HostStarted) || (pid, started) == (first.LauncherPid, first.LauncherStarted)
                || plain.Alive(pid, started),
            NewPair = () =>
            {
                // Seen once, then another pair (a relaunch) whose result passes.
                if (++looks == 1) { return first; }
                Healthy();
                return NewPair;
            },
        };

        Assert.Equal("recovered", await Drive(Run(record, hosts)));
        Assert.Equal(2, looks);
        Assert.Equal(["stop", "start", "account"], recovered);
    }


    // Holds the package lock on its own thread until released (a named mutex belongs to the thread that took it).
    sealed class LockHolder : IDisposable
    {
        readonly ManualResetEventSlim holding = new(), release = new();
        readonly Thread thread;
        public LockHolder(string root, TimeProvider time)
        {
            thread = new Thread(() =>
            {
                using var held = new WriterIntent(root, time).Lock(TimeSpan.FromSeconds(5));
                holding.Set();
                release.Wait(TimeSpan.FromSeconds(60));
            }) { IsBackground = true };
            thread.Start();
            if (!holding.Wait(TimeSpan.FromSeconds(10))) { Dispose(); throw new TimeoutException("lock holder"); }
        }
        public bool Released => release.IsSet;
        public void Release() { release.Set(); thread.Join(TimeSpan.FromSeconds(10)); }
        public void Dispose() { Release(); holding.Dispose(); release.Dispose(); }
    }
}
