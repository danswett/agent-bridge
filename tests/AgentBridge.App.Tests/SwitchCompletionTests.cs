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
    static readonly (int Pid, long Started) NewHost = (300, 400);
    static readonly SlotPointer.Target Next = new(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
        new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");
    static readonly TimeSpan Reserve = TimeSpan.FromSeconds(20);
    readonly HashSet<(int, long)> running = [(OldPair.HostPid, OldPair.HostStarted), (OldPair.LauncherPid, OldPair.LauncherStarted)];
    bool newHostUp = true;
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
        new SwitchHealthFiles.Result(Txn, 3, Next.Slot.RelativePath, pid, NewHost.Started, true, true, restored, true, [], []));

    SwitchCompletion.Hosts Hosts(Action? onNewHostLook = null) => new(
        _ => { running.Clear(); return Task.CompletedTask; },
        (pid, started) => running.Contains((pid, started)) || (newHostUp && (pid, started) == NewHost),
        () => { },
        () => { onNewHostLook?.Invoke(); return newHostUp ? NewHost : null; });

    UpdateReconciler.RecoveryActions Recovery() => new(
        _ => { recovered.Add("stop"); return true; }, _ => { recovered.Add("start"); return true; }, _ => recovered.Add("account"));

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
    }

    [Fact]
    public async Task A_failed_health_result_recovers_at_once()
    {
        var record = Published();
        Healthy(restored: false);

        Assert.Equal("recovered", await Drive(Run(record, Hosts())));
        Assert.Equal(["stop", "start", "account"], recovered);
        Assert.Null(TransactionNow);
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
        using var holding = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var held = new WriterIntent(root, time).Lock(TimeSpan.FromSeconds(5));
            holding.Set();
            release.Wait(TimeSpan.FromSeconds(60));
        }) { IsBackground = true };
        holder.Start();
        try
        {
            Assert.True(holding.Wait(TimeSpan.FromSeconds(10)));
            // Released just before the step that crosses the cutoff: the next attempt gets the lock past it.
            var outcome = await Drive(Run(record, Hosts()), next =>
            {
                if (next >= record.UpdateDeadline - Reserve && !release.IsSet) { release.Set(); holder.Join(TimeSpan.FromSeconds(10)); }
            });

            Assert.Equal("recovered", outcome);
            Assert.Equal(["stop", "start", "account"], recovered);
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task A_new_host_replaced_before_passing_recovers_even_if_the_replacement_passes()
    {
        var record = Published();
        var looks = 0;
        var hosts = Hosts() with
        {
            NewHost = () =>
            {
                // Seen once, then another host (a relaunch) whose result passes.
                if (++looks == 1) { return (299, 399); }
                Healthy();
                return NewHost;
            },
        };

        Assert.Equal("recovered", await Drive(Run(record, hosts)));
        Assert.Equal(["stop", "start", "account"], recovered);
    }

    // A helper that died holding the package lock leaves it abandoned; its registered writer has provably exited, so
    // recovery's lock takes it.
    [Fact]
    public async Task A_lock_abandoned_by_an_exited_helper_is_taken()
    {
        var record = Published();
        Healthy(restored: false);
        // The lock object is kept, so its mutex handle stays open and the mutex is abandoned, not destroyed.
        WriterIntent.PackageLock? abandoned = null;
        var dying = new Thread(() => abandoned = new WriterIntent(root, time).Lock(TimeSpan.FromSeconds(5)));
        dying.Start();
        dying.Join();
        Assert.NotNull(abandoned);
        var probed = new System.Collections.Concurrent.ConcurrentBag<(int, long)>();
        var plain = Hosts();
        var hosts = plain with { Alive = (pid, started) => { probed.Add((pid, started)); return plain.Alive(pid, started); } };

        Assert.Equal("recovered", await Drive(Run(record, hosts)));
        Assert.Equal(["stop", "start", "account"], recovered);
        // Taken by proving the registered helper (writer intent pid 10, start 20) exited.
        Assert.Contains((10, 20L), probed);
        GC.KeepAlive(abandoned);
    }
}
