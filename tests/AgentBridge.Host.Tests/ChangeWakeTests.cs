using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #7705 (B9): a host loop waits for a session change, its nearest deadline or Bound, never sooner than Floor after its last pass began.
public sealed class ChangeWakeTests
{
    static readonly TimeSpan Floor = TimeSpan.FromSeconds(30), Bound = TimeSpan.FromMinutes(1);

    // Records each timer's due time, so the waits are read in order rather than timed.
    sealed class Clock() : FakeTimeProvider(DateTimeOffset.Parse("2026-12-23T20:00:00Z"))
    {
        readonly global::System.Threading.Channels.Channel<TimeSpan> armed = global::System.Threading.Channels.Channel.CreateUnbounded<TimeSpan>();
        public Task<TimeSpan> NextTimer() => armed.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        public bool NoTimer => !armed.Reader.TryPeek(out _);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            armed.Writer.TryWrite(dueTime);
            return timer;
        }
    }

    sealed class Source : ISessionSource
    {
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed;
        public int Listeners => Changed?.GetInvocationList().Length ?? 0;
        public void Change() => Changed?.Invoke(this, null!);
        public IReadOnlyList<Session> Snapshot() => [];
        public DiscoveryHeld? Held => null;
        public SessionProcess? ProcessOf(string id) => null;
        public SessionList List(string? cursor = null) => new([], 0);
        public Session? Get(string id) => null;
        public Session? GetForStop(string id) => null;
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task With_nothing_due_it_waits_for_a_change_or_the_bound_and_a_change_still_waits_out_the_floor()
    {
        var (clock, source) = (new Clock(), new Source());
        using var wake = new ChangeWake(source, clock, Floor, Bound);
        Assert.Equal(1, source.Listeners);

        wake.Begin();
        var waiting = wake.WaitAsync(null, CancellationToken.None);
        Assert.Equal(Bound, await clock.NextTimer());
        source.Change();
        Assert.Equal(Floor, await clock.NextTimer());
        Assert.False(waiting.IsCompleted);
        clock.Advance(Floor);
        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));

        wake.Begin();
        waiting = wake.WaitAsync(null, CancellationToken.None);
        Assert.Equal(Bound, await clock.NextTimer());
        clock.Advance(Bound);
        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(clock.NoTimer);
    }

    [Theory]
    [InlineData(45, 45)]   // a deadline inside the bound is woken for
    [InlineData(600, 60)]  // one past it waits only the bound
    [InlineData(0, 30)]    // one already due (a retry) waits the floor
    public async Task A_deadline_is_woken_for_within_the_floor_and_the_bound(int dueSeconds, int armedSeconds)
    {
        var (clock, source) = (new Clock(), new Source());
        using var wake = new ChangeWake(source, clock, Floor, Bound);
        wake.Begin();
        var waiting = wake.WaitAsync(TimeSpan.FromSeconds(dueSeconds), CancellationToken.None);
        Assert.Equal(TimeSpan.FromSeconds(armedSeconds), await clock.NextTimer());
        clock.Advance(TimeSpan.FromSeconds(armedSeconds));
        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_change_during_the_pass_is_not_lost_and_stopping_ends_the_wait_and_the_subscription()
    {
        var (clock, source) = (new Clock(), new Source());
        var wake = new ChangeWake(source, clock, Floor, Bound);
        wake.Begin();
        source.Change();
        using var stop = new CancellationTokenSource();
        var waiting = wake.WaitAsync(null, stop.Token);
        Assert.Equal(Floor, await clock.NextTimer());
        await stop.CancelAsync();
        Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        wake.Dispose();
        Assert.Equal(0, source.Listeners);
    }
}
