using System.Text.Json;
using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Identity = AgentBridge.App.Core.UpdateObserver.Identity;

public sealed class UpdateObserverTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("update-observer-").FullName;
    const string Txn = "0123456789abcdef0123456789abcdef";
    static readonly Identity Watchdog = new(40, 400), Observer = new(41, 410);
    string ReadyFile => Path.Combine(root, "watchdog-ready.json");

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void Without_a_ready_watchdog_no_helper_is_admitted_or_may_lock()
    {
        var intent = new WriterIntent(root, new FakeTimeProvider(DateTimeOffset.UtcNow));
        using (var held = intent.Lock(TimeSpan.FromSeconds(5))!)
        {
            Assert.Equal("watchdog-not-ready",
                Assert.Throws<InvalidOperationException>(() => intent.Register(held, 10, 20, Txn, 3, () => null)).Message);
        }
        Assert.Null(intent.Read());

        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var live = new Identity(self.Id, self.StartTime.ToUniversalTime().Ticks);
        new UpdateObserver(root).Ready(live, live);
        using (var held = intent.Lock(TimeSpan.FromSeconds(5))!) { intent.Register(held, 10, 20, Txn, 3, () => null); }
        Assert.Null(intent.AdmitLock(10, 20, Txn, 3));

        // Readiness lost after admission still refuses the helper's lock request.
        new UpdateObserver(root).Withdraw(live);
        Assert.Equal("watchdog-not-ready", intent.AdmitLock(10, 20, Txn, 3));
    }

    [Theory]
    [InlineData(true, true, null)]
    [InlineData(false, true, "watchdog-gone")]
    [InlineData(true, false, "observer-gone")]
    public void Readiness_needs_the_watchdog_and_its_observer_both_running(bool watchdog, bool observer, string? refusal)
    {
        var observers = new UpdateObserver(root);
        observers.Ready(Watchdog, Observer);

        Assert.Equal(refusal, observers.Refusal((pid, started) =>
            new Identity(pid, started) == Watchdog ? watchdog : new Identity(pid, started) == Observer && observer));
    }

    [Theory]
    [InlineData("""{"Watchdog":{"Pid":40,"Started":400}}""")]
    [InlineData("""{"Watchdog":{"Pid":40,"Started":400},"Observer":{"Pid":41,"Started":410},"Extra":1}""")]
    [InlineData("""{"Watchdog":{"Pid":0,"Started":400},"Observer":{"Pid":41,"Started":410}}""")]
    [InlineData("not json")]
    public void Damaged_readiness_admits_nothing(string text)
    {
        File.WriteAllText(ReadyFile, text);
        Assert.Equal("watchdog-readiness-unreadable", new UpdateObserver(root).Refusal((_, _) => true));
    }

    [Fact]
    public void A_watchdog_withdraws_only_its_own_readiness()
    {
        var observers = new UpdateObserver(root);
        observers.Ready(Watchdog, Observer);
        observers.Withdraw(new(99, 990));
        Assert.Equal(new UpdateObserver.Readiness(Watchdog, Observer), observers.Read());
        observers.Withdraw(Watchdog);
        Assert.Null(observers.Read());
    }

    [Fact]
    public void One_observer_holds_the_singleton_and_a_replacement_takes_it_only_after_that_one_ends()
    {
        var observers = new UpdateObserver(root);
        var taken = new ManualResetEventSlim();
        var end = new ManualResetEventSlim();
        object? held = null;
        // The first observer's thread takes it and then ends without releasing it, as a crashed observer would. It keeps its
        // singleton until then: a crashed observer's handle closes only after its thread is gone (#8764). The test thread roots
        // it until the replacement has taken it, so no collection can close the handle and destroy the abandoned mutex (#8769).
        var first = new Thread(() =>
        {
            held = observers.Take(TimeSpan.FromSeconds(5));
            if (held is not null) { taken.Set(); }
            end.Wait();
        });
        first.Start();
        Assert.True(taken.Wait(TimeSpan.FromSeconds(5)));

        Assert.Null(RunOnThread(() => observers.Take(TimeSpan.FromMilliseconds(100))));

        // A collection here, as a full run's load brings, must not end the first observer's hold early (#8764).
        GC.Collect();
        GC.WaitForPendingFinalizers();
        end.Set();
        first.Join();
        // Nor may one after the first thread has ended, before the replacement takes it (#8769).
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var replacement = RunOnThread(() =>
        {
            using var singleton = observers.Take(TimeSpan.FromSeconds(5));
            return (Taken: singleton is not null, singleton?.TookOver);
        });
        GC.KeepAlive(held);
        Assert.True(replacement.Taken);
        // Only Windows reliably reports a named mutex abandoned when its owner's thread ends; elsewhere the replacement
        // still takes it, and startup reconciliation runs either way.
        if (OperatingSystem.IsWindows()) { Assert.True(replacement.TookOver); }
        Assert.False(RunOnThread(() => { using var singleton = observers.Take(TimeSpan.FromSeconds(5))!; return singleton.TookOver; }));
    }

    static T RunOnThread<T>(Func<T> action)
    {
        T result = default!;
        var thread = new Thread(() => result = action());
        thread.Start();
        thread.Join();
        return result;
    }

    [Fact]
    public void Readiness_needs_this_exact_process_not_merely_one_not_proven_gone()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var started = self.StartTime.ToUniversalTime().Ticks;
        Assert.True(UpdateObserver.Running(self.Id, started));
        Assert.False(UpdateObserver.Running(self.Id, started - 1));
        Assert.False(UpdateObserver.Running(self.Id, started + 1));
        Assert.False(UpdateObserver.Running(int.MaxValue, started));
    }


    [Fact]
    public async Task Withdrawal_waits_its_turn_behind_a_publication()
    {
        var observers = new UpdateObserver(root);
        observers.Ready(Watchdog, Observer);
        Task withdrawing;
        using (new FileStream(Path.Combine(root, ".watchdog-ready.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            withdrawing = Task.Run(() => observers.Withdraw(Watchdog));
            await Task.Delay(200);
            Assert.False(withdrawing.IsCompleted);
            Assert.NotNull(observers.Read());
        }
        await withdrawing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(observers.Read());
    }

}
