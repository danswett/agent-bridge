using System.Reflection;
using System.Threading.Channels;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public class IdleDiscoveryTests
{
    const string Id = "88888888-8888-4888-8888-888888888888";

    // #7705 (B9): while settled, each discovery nothing woke doubles the wait from 15 s to a 1 min cap, and never runs sooner.
    [Fact]
    public async Task Empty_source_backs_off_settled_discovery_to_a_minute_and_never_repeats_sooner()
    {
        using var f = new Fixture();
        var time = new CountingClock();
        var queries = 0;
        f.Processes.Queried = _ => Interlocked.Increment(ref queries);
        await using var source = Source(f, time);
        await source.StartAsync();
        var startup = queries;
        Assert.True(startup > 0);
        Assert.Equal(TimeSpan.FromSeconds(15), await time.NextTimer());

        var waits = new[] { 15, 30, 60, 60, 60 };
        for (var pass = 0; pass < waits.Length - 1; pass++)
        {
            time.Advance(TimeSpan.FromSeconds(waits[pass] - 1));
            Assert.Equal(startup * (pass + 1), Volatile.Read(ref queries));
            Assert.Equal(pass, time.Callbacks);
            time.Advance(TimeSpan.FromSeconds(1));
            // The next timer is armed only after reconciliation has finished.
            Assert.Equal(TimeSpan.FromSeconds(waits[pass + 1]), await time.NextTimer());
            Assert.Equal(startup * (pass + 2), Volatile.Read(ref queries));
        }
        Assert.Equal(waits.Length - 1, time.Callbacks);
    }

    // Any wake starts the settled wait again at 15 s once its activity has passed (Eng m116).
    [Fact]
    public async Task A_wake_resets_the_settled_back_off_to_fifteen_seconds()
    {
        using var f = new Fixture();
        var time = new CountingClock();
        await using var source = Source(f, time);
        await source.StartAsync();
        foreach (var wait in new[] { 15, 30, 60 })
        {
            Assert.Equal(TimeSpan.FromSeconds(wait), await time.NextTimer());
            time.Advance(TimeSpan.FromSeconds(wait));
        }
        Assert.Equal(TimeSpan.FromSeconds(60), await time.NextTimer());

        Signal(source, f.CopilotSession(Id, 100));
        var spent = TimeSpan.Zero;
        var next = await time.NextTimer();
        for (; next <= TimeSpan.FromSeconds(1); next = await time.NextTimer()) { time.Advance(next); spent += next; }
        Assert.True(spent >= TimeSpan.FromSeconds(30), $"{spent}");
        Assert.InRange(next, TimeSpan.FromSeconds(13), TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Watcher_signal_wakes_idle_source_and_missed_signal_recovers_at_bound()
    {
        using var f = new Fixture();
        var time = new CountingClock();
        await using var source = Source(f, time);
        await source.StartAsync();
        Assert.Equal(TimeSpan.FromSeconds(15), await time.NextTimer());
        var transcript = f.CopilotSession(Id, 100);
        Fixture.Append(transcript, Copilot.User("go", 1));
        f.Processes.Run(AgentKind.Copilot, 100);

        Signal(source, transcript);
        Assert.Equal(TimeSpan.FromMilliseconds(50), await time.NextTimer());
        time.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimer());
        Assert.NotNull(source.Get(Id));

        f.Processes.Exit(AgentKind.Copilot, 100);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimer());
        Assert.Null(source.Get(Id));
        for (var second = 1; second < 30; second++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimer());
        }
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(14), await time.NextTimer());

        f.Processes.Run(AgentKind.Copilot, 100);
        time.Advance(TimeSpan.FromSeconds(13));
        Assert.Null(source.Get(Id));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimer());
        Assert.NotNull(source.Get(Id));
    }

    [Fact]
    public async Task Advancing_wall_clock_does_not_spin_idle_discovery()
    {
        using var f = new Fixture();
        var time = new CountingClock { StepUtc = true };
        var queries = 0;
        f.Processes.Queried = _ => Interlocked.Increment(ref queries);
        await using var source = Source(f, time);
        await source.StartAsync();
        Assert.Equal(TimeSpan.FromSeconds(15), await time.NextTimer());
        var startup = queries;
        time.UtcOffset = TimeSpan.FromDays(2);
        time.Advance(TimeSpan.FromSeconds(14));
        Assert.Equal(startup, Volatile.Read(ref queries));
        Assert.Equal(0, time.Callbacks);
        time.UtcOffset = TimeSpan.FromDays(-2);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(30), await time.NextTimer());
        Assert.Equal(startup * 2, Volatile.Read(ref queries));
        Assert.Equal(1, time.Callbacks);
    }

    [Fact]
    public async Task Held_discovery_retries_at_active_cadence_without_sessions()
    {
        using var f = new Fixture();
        f.Processes.Unreadable(AgentKind.Copilot);
        var time = new CountingClock();
        await using var source = Source(f, time);
        await source.StartAsync();
        Assert.NotNull(source.Held);
        Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimer());
        f.Processes.Unreadable(AgentKind.Copilot, false);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(15), await time.NextTimer());
        Assert.Null(source.Held);
    }

    // PR #10112 review: an explicit refresh is a wake too (E1 plan), so it starts the settled wait again at 15 s.
    [Fact]
    public async Task An_explicit_refresh_resets_the_settled_back_off()
    {
        using var f = new Fixture();
        var time = new CountingClock();
        await using var source = Source(f, time);
        await source.StartAsync();
        foreach (var wait in new[] { 15, 30, 60 })
        {
            Assert.Equal(TimeSpan.FromSeconds(wait), await time.NextTimer());
            time.Advance(TimeSpan.FromSeconds(wait));
        }
        Assert.Equal(TimeSpan.FromSeconds(60), await time.NextTimer());
        time.Advance(TimeSpan.FromSeconds(10));

        await source.RefreshAsync();

        Assert.Equal(TimeSpan.FromSeconds(15), await time.NextTimer());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_refresh_shortens_an_armed_idle_wait_for_sessions_and_holds(bool held)
    {
        using var f = new Fixture();
        var time = new CountingClock();
        await using var source = Source(f, time);
        await source.StartAsync();
        Assert.Equal(TimeSpan.FromSeconds(15), await time.NextTimer());
        time.Advance(TimeSpan.FromSeconds(1));
        if (held) { f.Processes.Unreadable(AgentKind.Copilot); }
        else
        {
            Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("go", 3601));
            f.Processes.Run(AgentKind.Copilot, 100);
        }

        await source.RefreshAsync();

        Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimer());
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimer());
        if (held)
        {
            Assert.NotNull(source.Held);
            f.Processes.Unreadable(AgentKind.Copilot, false);
            await source.RefreshAsync();
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(TimeSpan.FromSeconds(14), await time.NextTimer());
            Assert.Null(source.Held);
        }
        else { Assert.NotNull(source.Get(Id)); }
    }

    [Fact]
    public async Task A_data_wake_coalesced_behind_a_reschedule_still_keeps_active_recovery()
    {
        using var f = new Fixture();
        var time = new CountingClock();
        await using var source = Source(f, time);
        var wake = (Channel<bool>)typeof(SessionSource)
            .GetField("_wake", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(source)!;
        Assert.True(wake.Writer.TryWrite(false));
        Signal(source, Path.Combine(f.Root, "events.jsonl"));

        await source.StartAsync();

        Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimer());
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimer());
    }

    [Fact]
    public async Task A_silent_working_session_still_reaches_its_watchdog_deadline()
    {
        using var f = new Fixture();
        Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("go", 3600), Copilot.TurnStart(3600));
        f.Processes.Run(AgentKind.Copilot, 100);
        var time = new CountingClock();
        await using var source = Source(f, time, TimeSpan.FromSeconds(5));
        await source.StartAsync();
        Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimer());
        for (var second = 1; second <= 5; second++)
        {
            Assert.Null(source.Get(Id)!.Attention);
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimer());
            if (second < 5) { Assert.Null(source.Get(Id)!.Attention); }
        }
        Assert.Equal(AttentionKind.NotResponding, source.Get(Id)!.Attention?.Kind);
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("active")]
    [InlineData("debouncing")]
    public async Task Shutdown_cancels_each_discovery_wait_without_advancing_time(string state)
    {
        using var f = new Fixture();
        if (state == "active")
        {
            Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("go", 1));
            f.Processes.Run(AgentKind.Copilot, 100);
        }
        var time = new CountingClock();
        var source = Source(f, time);
        try
        {
            await source.StartAsync();
            await time.NextTimer();
            if (state == "debouncing")
            {
                Signal(source, Path.Combine(f.Root, "events.jsonl"));
                Assert.Equal(TimeSpan.FromMilliseconds(50), await time.NextTimer());
            }
        }
        finally { await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1)); }
        var callbacks = time.Callbacks;
        time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(callbacks, time.Callbacks);
    }

    [Fact]
    public async Task Settled_session_is_reconciled_on_its_exit_not_every_poll_interval()
    {
        using var f = new Fixture();
        Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("go", 3600), Copilot.TurnStart(3600), Copilot.TurnEnd(3601));
        f.Processes.Run(AgentKind.Copilot, 100);
        var exits = new ExitWatches();
        var queries = 0;
        f.Processes.Queried = _ => Interlocked.Increment(ref queries);
        var time = new CountingClock();
        await using var source = Source(f, time, watchExit: exits.Watch);
        await source.StartAsync();
        Assert.Equal(SessionStatus.Idle, source.Get(Id)!.Status);
        var (pid, watch) = Assert.Single(exits.Asked);
        Assert.Equal(100, pid);
        Assert.Equal(TimeSpan.FromSeconds(15), await time.NextTimer());
        var startup = queries;
        time.Advance(TimeSpan.FromSeconds(14));
        Assert.Equal(startup, Volatile.Read(ref queries));
        Assert.Equal(0, time.Callbacks);

        f.Processes.Exit(AgentKind.Copilot, 100);
        watch.Fire();
        // Reconciled at once, then polled while the exit is recent.
        Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimer());
        Assert.Null(source.Get(Id));
        Assert.True(watch.Disposed);
        Assert.Single(exits.Asked);
    }

    [Theory]
    [InlineData("unheard")]
    [InlineData("working")]
    [InlineData("no file watcher")]
    public async Task A_session_not_settled_under_watch_keeps_the_poll_interval(string why)
    {
        using var f = new Fixture();
        var transcript = f.CopilotSession(Id, 100);
        Fixture.Append(transcript, Copilot.User("go", 3600), Copilot.TurnStart(3600));
        if (why != "working") { Fixture.Append(transcript, Copilot.TurnEnd(3601)); }
        f.Processes.Run(AgentKind.Copilot, 100);
        var exits = new ExitWatches { Refuse = why == "unheard" };
        var time = new CountingClock();
        await using var source = Source(f, time, watchExit: exits.Watch, fileWatcher: why != "no file watcher");
        await source.StartAsync();
        Assert.NotNull(source.Get(Id));
        for (var second = 0; second < 3; second++)
        {
            Assert.Equal(TimeSpan.FromSeconds(1), await time.NextTimer());
            time.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Single(exits.Asked);
    }

    // #7705 gap (b): a process exit or a watcher Error resets the settled backoff from 60 s and discovers at once.
    [Theory]
    [InlineData("exit")]
    [InlineData("watcher error")]
    public async Task An_exit_or_watcher_error_resets_the_settled_back_off(string wake)
    {
        using var f = new Fixture();
        var (source, time, watch, queries) = await Settled(f);
        await using var _ = source;
        foreach (var wait in new[] { 15, 30 })
        {
            Assert.Equal(TimeSpan.FromSeconds(wait), await time.NextTimer());
            time.Advance(TimeSpan.FromSeconds(wait));
        }
        Assert.Equal(TimeSpan.FromSeconds(60), await time.NextTimer());
        var passes = Volatile.Read(ref queries.Value);
        if (wake == "exit") { watch.Fire(); } else { WatcherError(source); }
        var next = await time.NextTimer();
        while (next <= TimeSpan.FromSeconds(1))
        {
            time.Advance(next);
            next = await time.NextTimer();
        }
        Assert.True(next <= TimeSpan.FromSeconds(15), $"next settled reconcile in {next}");
        Assert.True(Volatile.Read(ref queries.Value) > passes);
    }

    sealed class Count { public int Value; }

    static async Task<(SessionSource, CountingClock, Watch, Count)> Settled(Fixture f)
    {
        Fixture.Append(f.CopilotSession(Id, 100), Copilot.User("go", 3600), Copilot.TurnStart(3600), Copilot.TurnEnd(3601));
        f.Processes.Run(AgentKind.Copilot, 100);
        var exits = new ExitWatches();
        var queries = new Count();
        f.Processes.Queried = _ => Interlocked.Increment(ref queries.Value);
        var time = new CountingClock();
        var source = Source(f, time, watchExit: exits.Watch);
        await source.StartAsync();
        Assert.Equal(SessionStatus.Idle, source.Get(Id)!.Status);
        return (source, time, Assert.Single(exits.Asked).Handle, queries);
    }

    static void WatcherError(SessionSource source) =>
        typeof(SessionSource).GetMethod("OnWatcherError", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(source, [source, new ErrorEventArgs(new InternalBufferOverflowException())]);
    sealed class ExitWatches
    {
        public bool Refuse { get; init; }
        public List<(int Pid, Watch Handle)> Asked { get; } = [];

        public IDisposable? Watch(int pid, DateTimeOffset? started, Action exited)
        {
            var handle = new Watch(exited);
            lock (Asked) { Asked.Add((pid, handle)); }
            return Refuse ? null : handle;
        }
    }

    sealed class Watch(Action exited) : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Fire() => exited();
        public void Dispose() => Disposed = true;
    }

    static SessionSource Source(Fixture f, CountingClock time, TimeSpan? watchdog = null,
        Func<int, DateTimeOffset?, Action, IDisposable?>? watchExit = null, bool fileWatcher = true) => new(new SessionSourceOptions
    {
        CopilotHome = f.CopilotHome,
        ClaudeHome = f.ClaudeHome,
        CodexHome = f.CodexHome,
        CoalesceInterval = TimeSpan.Zero,
        UseFileSystemWatcher = watchExit is not null && fileWatcher,
        WatchExit = watchExit,
        NotRespondingAfter = watchdog ?? TimeSpan.MaxValue,
        NotRespondingBusyAfter = TimeSpan.MaxValue,
    }, f.Processes, time);

    static void Signal(SessionSource source, string transcript) =>
        typeof(SessionSource).GetMethod("OnFileEvent", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(source, [source, new FileSystemEventArgs(WatcherChangeTypes.Changed,
                Path.GetDirectoryName(transcript)!, Path.GetFileName(transcript))]);

    sealed class CountingClock : TimeProvider
    {
        readonly FakeTimeProvider _clock = new(Fixture.T0.AddHours(1));
        readonly Channel<TimeSpan> _timers = Channel.CreateUnbounded<TimeSpan>();
        long _reads;
        int _callbacks;
        public bool StepUtc { get; init; }
        public TimeSpan UtcOffset { get; set; }
        public int Callbacks => Volatile.Read(ref _callbacks);
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override long GetTimestamp() => _clock.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow() + UtcOffset +
            (StepUtc ? TimeSpan.FromMilliseconds(Interlocked.Increment(ref _reads)) : TimeSpan.Zero);
        public void Advance(TimeSpan by) => _clock.Advance(by);
        public async Task<TimeSpan> NextTimer() =>
            await _timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _clock.CreateTimer(s =>
            {
                Interlocked.Increment(ref _callbacks);
                callback(s);
            }, state, dueTime, period);
            _timers.Writer.TryWrite(dueTime);
            return timer;
        }
    }
}
