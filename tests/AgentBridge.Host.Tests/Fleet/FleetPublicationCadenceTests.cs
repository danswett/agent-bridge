using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Host.Core;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class FleetPublicationCadenceTests : IAsyncLifetime
{
    readonly FleetPublisherTests.Source source = new();
    readonly Clock clock = new();
    readonly Channel<JsonElement> sent = Channel.CreateUnbounded<JsonElement>();
    readonly CancellationTokenSource stop = new();
    readonly FleetPublication publication;
    TaskCompletionSource disconnected = new();
    Task? running;

    public FleetPublicationCadenceTests() => publication = new(source, "machine", share: true, time: clock);
    public Task InitializeAsync() => Task.CompletedTask;
    void Start(Func<JsonElement, CancellationToken, Task>? put = null)
    {
        disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        running = publication.RunAsync(put ?? Put, disconnected.Task, stop.Token);
    }
    Task Put(JsonElement record, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        sent.Writer.TryWrite(record.Clone());
        return Task.CompletedTask;
    }
    Task<JsonElement> Read() => sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    public async Task DisposeAsync()
    {
        await stop.CancelAsync();
        if (running is not null)
        {
            try { await running.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        Assert.Empty(source.Subscriptions);
        stop.Dispose();
    }

    [Fact]
    public async Task Changes_coalesce_for_seventy_five_ms_without_sliding_and_removals_during_put_are_rechecked()
    {
        source.BeforeSnapshot = () => Assert.Single(source.Subscriptions);
        var heartbeat = clock.Expect(20000);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Start(async (record, token) =>
        {
            await Put(record, token);
            if (++calls == 2) { await release.Task.WaitAsync(token); }
        });
        await Read();
        await heartbeat;
        var coalescing = clock.Expect(75);
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working };
        source.Notify();
        await coalescing;
        clock.Time.Advance(TimeSpan.FromMilliseconds(50));
        source.Sessions.Add(FleetPublisherTests.NewSession(4));
        source.Notify();
        source.Sessions.RemoveAt(0);
        source.Notify(Events.SessionRemove);
        Assert.False(sent.Reader.TryPeek(out _));
        clock.Time.Advance(TimeSpan.FromMilliseconds(25));
        var second = await Read();
        Assert.Equal(3, second.GetProperty("sessions").GetArrayLength());
        Assert.DoesNotContain(second.GetProperty("sessions").EnumerateArray(), s => s.GetProperty("id").GetString() == "0000000000000001");
        Assert.Contains(second.GetProperty("sessions").EnumerateArray(), s => s.GetProperty("id").GetString() == "0000000000000004");
        source.Sessions.RemoveAt(0);
        var next = clock.Expect(75);
        source.Notify(Events.SessionRemove);
        release.SetResult();
        await next;
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        Assert.Equal(2, (await Read()).GetProperty("sessions").GetArrayLength());
    }

    [Fact]
    public async Task Discovery_clear_wakes_without_snapshotting_a_hold_and_unchanged_content_waits_twenty_seconds()
    {
        source.Held = new DiscoveryHeld("incomplete", [AgentKind.Copilot]);
        var heartbeat = clock.Expect(20000);
        Start();
        await heartbeat;
        Assert.Equal(0, source.Snapshots);
        Assert.False(sent.Reader.TryPeek(out _));
        var coalescing = clock.Expect(75);
        source.BeforeSnapshot = () => source.Held = new DiscoveryHeld("raced", [AgentKind.Copilot]);
        source.Held = null;
        source.Notify(Events.DiscoveryChanged);
        await coalescing;
        heartbeat = clock.Expect(20000);
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        await heartbeat;
        Assert.Equal(1, source.Snapshots);
        Assert.False(sent.Reader.TryPeek(out _));
        source.BeforeSnapshot = null;
        coalescing = clock.Expect(75);
        source.Held = null;
        source.Notify(Events.DiscoveryChanged);
        await coalescing;
        heartbeat = clock.Expect(20000);
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        await Read();
        await heartbeat;
        coalescing = clock.Expect(75);
        source.Notify();
        await coalescing;
        heartbeat = clock.Expect(19925);
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        await heartbeat;
        var snapshots = source.Snapshots;
        clock.Time.Advance(TimeSpan.FromMilliseconds(19924));
        Assert.False(sent.Reader.TryPeek(out _));
        Assert.Equal(snapshots, source.Snapshots);
        clock.Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, (await Read()).GetProperty("seq").GetInt64());
    }

    [Fact]
    public async Task Failed_put_deadlines_survive_source_events_and_reconnect_and_a_quiet_source_retries_on_time()
    {
        var calls = 0;
        Task Flaky(JsonElement record, CancellationToken token)
        {
            if (++calls <= 2) { throw new IOException("refused"); }
            return Put(record, token);
        }
        var retry = clock.Expect(2000);
        Start(Flaky);
        await retry;
        source.Notify();
        clock.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, calls);
        disconnected.SetResult();
        await running!;
        Assert.Empty(source.Subscriptions);
        retry = clock.Expect(1000);
        Start(Flaky);
        await retry;
        source.Notify(Events.DiscoveryChanged);
        Assert.Equal(1, calls);
        retry = clock.Expect(4000);
        clock.Time.Advance(TimeSpan.FromSeconds(1));
        await retry;
        Assert.Equal(2, calls);
        clock.Time.Advance(TimeSpan.FromMilliseconds(3999));
        Assert.Equal(2, calls);
        var heartbeat = clock.Expect(20000);
        clock.Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(3, (await Read()).GetProperty("seq").GetInt64());
        await heartbeat;
        Assert.Equal("published", publication.Status.Result);
    }

    [Fact]
    public async Task Cancellation_cancels_the_owned_inflight_put_and_disposes_the_source_subscription()
    {
        var calls = 0;
        Start((_, token) => { calls++; return Task.Delay(Timeout.Infinite, token); });
        Assert.Single(source.Subscriptions);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running!);
        Assert.Empty(source.Subscriptions);
        clock.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, calls);
    }

    sealed class Clock : TimeProvider
    {
        public readonly FakeTimeProvider Time = new(new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero));
        sealed record Expectation(TimeSpan Due, TaskCompletionSource Ready);
        Expectation? expected;
        public Task Expect(int milliseconds)
        {
            var next = new Expectation(TimeSpan.FromMilliseconds(milliseconds), new(TaskCreationOptions.RunContinuationsAsynchronously));
            Volatile.Write(ref expected, next);
            return next.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        public override DateTimeOffset GetUtcNow() => Time.GetUtcNow();
        public override long GetTimestamp() => Time.GetTimestamp();
        public override long TimestampFrequency => Time.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = Time.CreateTimer(callback, state, dueTime, period);
            var waiting = Volatile.Read(ref expected);
            if (waiting?.Due == dueTime) { waiting.Ready.TrySetResult(); }
            return timer;
        }
    }
}
