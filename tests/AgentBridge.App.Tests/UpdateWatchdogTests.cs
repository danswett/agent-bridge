using AgentBridge.App.Core;
using Xunit;
using Identity = AgentBridge.App.Core.UpdateObserver.Identity;

public sealed class UpdateWatchdogTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("update-watchdog-").FullName;
    static readonly Identity Watchdog = new(40, 400);
    string ReadyFile => Path.Combine(root, "watchdog-ready.json");

    public void Dispose() => Directory.Delete(root, recursive: true);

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_observer_whose_exit_cannot_be_watched_is_not_ready_and_the_next_start_waits(bool synchronously)
    {
        var observers = new UpdateObserver(root);
        observers.Ready(Watchdog, new(99, 990));
        var started = new List<(FakeObserver Process, long At)>();
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var watching = UpdateWatchdog.WatchAsync(observers, Watchdog, () =>
        {
            var process = new FakeObserver(new(100 + started.Count, 1000 + started.Count))
            { Unwatchable = new System.ComponentModel.Win32Exception(5), Synchronously = synchronously };
            lock (started) { started.Add((process, System.Diagnostics.Stopwatch.GetTimestamp())); if (started.Count == 2) { second.TrySetResult(); } }
            return process;
        }, cancel.Token, TimeSpan.FromMilliseconds(200));

        await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await watching.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(observers.Read());
        lock (started)
        {
            Assert.True(started[0].Process.Disposed);
            Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started[0].At, started[1].At) >= TimeSpan.FromMilliseconds(150));
        }
    }

    [Fact]
    public async Task Nothing_new_starts_until_an_unwatchable_observers_readiness_is_withdrawn()
    {
        var observers = new UpdateObserver(root);
        observers.Ready(Watchdog, new(99, 990));
        var starts = 0;
        using var cancel = new CancellationTokenSource();
        Task watching;
        using (new FileStream(Path.Combine(root, ".watchdog-ready.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            watching = UpdateWatchdog.WatchAsync(observers, Watchdog, () =>
            {
                Interlocked.Increment(ref starts);
                return new FakeObserver(new(100, 1000)) { Unwatchable = new System.ComponentModel.Win32Exception(5) };
            }, cancel.Token, TimeSpan.FromMilliseconds(10));
            // Each withdrawal attempt waits about 2 s for the gate, then fails and is retried.
            await Task.Delay(TimeSpan.FromSeconds(2.5));
            Assert.Equal(1, Volatile.Read(ref starts));
            Assert.False(watching.IsCompleted);
            Assert.NotNull(observers.Read());
        }
        for (var i = 0; i < 400 && observers.Read() is not null; i++) { await Task.Delay(10); }
        Assert.Null(observers.Read());
        cancel.Cancel();
        await watching.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
