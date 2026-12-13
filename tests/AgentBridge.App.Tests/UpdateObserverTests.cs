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
        // The first observer's thread takes it and then ends without releasing it, as a crashed observer would.
        var first = new Thread(() => { if (observers.Take(TimeSpan.FromSeconds(5)) is not null) { taken.Set(); } end.Wait(); });
        first.Start();
        Assert.True(taken.Wait(TimeSpan.FromSeconds(5)));

        Assert.Null(RunOnThread(() => observers.Take(TimeSpan.FromMilliseconds(100))));

        end.Set();
        first.Join();
        var replacement = RunOnThread(() =>
        {
            using var singleton = observers.Take(TimeSpan.FromSeconds(5))!;
            return singleton.TookOver;
        });
        Assert.True(replacement);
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

    sealed class FakeObserver(Identity identity) : IObservedProcess
    {
        public Identity Identity => identity;
        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Asked for its exit, which the watchdog does before it publishes readiness and waits.
        public TaskCompletionSource Watched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public Exception? Unwatchable { get; init; }
        public bool Synchronously { get; init; }
        public Task WaitForExitAsync(CancellationToken cancel)
        {
            Watched.TrySetResult();
            if (Unwatchable is not null) { return Synchronously ? throw Unwatchable : Task.FromException(Unwatchable); }
            return Exited.Task.WaitAsync(cancel);
        }
        public void Dispose() => Disposed = true;
    }

    async Task<UpdateObserver.Readiness> ReadinessNaming(Identity observer)
    {
        var observers = new UpdateObserver(root);
        for (var i = 0; i < 200; i++)
        {
            try { if (observers.Read() is { } ready && ready.Observer == observer) { return ready; } }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            await Task.Delay(10);
        }
        throw new TimeoutException("readiness never named " + observer);
    }

    [Fact]
    public async Task The_watchdog_relaunches_a_dead_observer_at_once_and_withdraws_readiness_when_it_stops()
    {
        var observers = new UpdateObserver(root);
        var started = new List<FakeObserver>();
        using var cancel = new CancellationTokenSource();
        var watching = UpdateWatchdog.WatchAsync(observers, Watchdog, () =>
        {
            var process = new FakeObserver(new(100 + started.Count, 1000 + started.Count));
            started.Add(process);
            return process;
        }, cancel.Token);
        await ReadinessNaming(new(100, 1000)).WaitAsync(TimeSpan.FromSeconds(5));

        started[0].Exited.SetResult();
        Assert.Equal(new UpdateObserver.Readiness(Watchdog, new(101, 1001)),
            await ReadinessNaming(new(101, 1001)).WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.True(started[0].Disposed);
        cancel.Cancel();
        await watching.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(observers.Read());
        Assert.True(started[1].Disposed);
        Assert.Equal(2, started.Count);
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
    public async Task A_failed_observer_start_is_retried_not_the_end_of_supervision()
    {
        var observers = new UpdateObserver(root);
        var attempts = 0;
        using var cancel = new CancellationTokenSource();
        var watching = UpdateWatchdog.WatchAsync(observers, Watchdog, () =>
            ++attempts == 1 ? throw new System.ComponentModel.Win32Exception(5) : new FakeObserver(new(100, 1000)),
            cancel.Token, TimeSpan.FromMilliseconds(10));

        await ReadinessNaming(new(100, 1000)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, attempts);
        cancel.Cancel();
        await watching.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_failed_readiness_publication_is_retried_for_the_same_observer()
    {
        var observers = new UpdateObserver(root);
        Directory.CreateDirectory(ReadyFile);
        var started = new List<FakeObserver>();
        using var cancel = new CancellationTokenSource();
        var watching = UpdateWatchdog.WatchAsync(observers, Watchdog, () =>
        {
            var process = new FakeObserver(new(100 + started.Count, 1000 + started.Count));
            started.Add(process);
            return process;
        }, cancel.Token, TimeSpan.FromMilliseconds(10));
        // Started synchronously; publication keeps failing while the folder is in the way.
        await started[0].Watched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.NotNull(observers.Refusal((_, _) => true));

        Directory.Delete(ReadyFile);
        await ReadinessNaming(new(100, 1000)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(started);
        cancel.Cancel();
        await watching.WaitAsync(TimeSpan.FromSeconds(5));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_observer_whose_exit_cannot_be_watched_is_not_ready_and_the_next_start_waits(bool synchronously)
    {
        var observers = new UpdateObserver(root);
        observers.Ready(Watchdog, new(99, 990));
        var started = new List<FakeObserver>();
        using var cancel = new CancellationTokenSource();
        var watching = UpdateWatchdog.WatchAsync(observers, Watchdog, () =>
        {
            var process = new FakeObserver(new(100 + started.Count, 1000 + started.Count))
            { Unwatchable = new System.ComponentModel.Win32Exception(5), Synchronously = synchronously };
            started.Add(process);
            return process;
        }, cancel.Token, TimeSpan.FromMilliseconds(200));

        await Task.Delay(300);

        Assert.Null(observers.Read());
        Assert.InRange(started.Count, 1, 3);
        Assert.All(started, process => Assert.True(process.Disposed || process == started[^1]));
        cancel.Cancel();
        await watching.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
