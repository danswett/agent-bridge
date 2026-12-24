using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Host.Mcp;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class McpReaderRegistrationTests
{
    sealed class Host : IMcpCalls
    {
        internal int Calls;
        internal string Reply = """{"refused":"unavailable"}""";
        internal Func<CancellationToken, Task<JsonElement>>? Pending;
        public Task<JsonElement> CallAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            Assert.Equal("inbox.register", op);
            Interlocked.Increment(ref Calls);
            return Pending?.Invoke(ct) ?? Task.FromResult(JsonSerializer.Deserialize<JsonElement>(Reply));
        }
    }

    sealed class Clock : TimeProvider
    {
        readonly FakeTimeProvider inner = new();
        readonly Channel<TimeSpan> scheduled = Channel.CreateUnbounded<TimeSpan>();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            scheduled.Writer.TryWrite(dueTime);
            return timer;
        }
        internal void Advance(int seconds) => inner.Advance(TimeSpan.FromSeconds(seconds));
        internal async Task DelayIs(int seconds) =>
            Assert.Equal(TimeSpan.FromSeconds(seconds), await scheduled.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("""{"registered":true}""", true)]
    [InlineData("""{"registered":false}""", false)]
    [InlineData("""{"registered":"true"}""", false)]
    [InlineData("""{"registered":true,"refused":"unavailable"}""", false)]
    [InlineData("""{"refused":"unavailable"}""", false)]
    [InlineData("{}", false)]
    [InlineData("null", false)]
    public async Task Only_an_explicit_success_acknowledgement_completes_registration(string reply, bool success) =>
        Assert.Equal(success, await McpInbox.RegisterAsync(new Host { Reply = reply }, "s"));

    [Theory, InlineData(false), InlineData(true)]
    public async Task Closing_the_connection_cancels_its_registration_not_the_read_but_caller_cancellation_propagates(bool callerCancels)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new Host { Pending = async ct => { entered.SetResult(); await Task.Delay(Timeout.Infinite, ct); return default; } };
        await using var registration = new McpReaderRegistration(host, "s", closed.Task, registered: true, new Clock());
        using var caller = new CancellationTokenSource();
        var refresh = registration.RefreshAsync(caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (callerCancels) { caller.Cancel(); } else { closed.SetResult(); }
        if (callerCancels) { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh); }
        else { Assert.False(await refresh.WaitAsync(TimeSpan.FromSeconds(5))); }
    }

    [Fact]
    public async Task A_cold_connection_retries_with_capped_backoff_and_renews_success_until_it_closes()
    {
        var host = new Host();
        var clock = new Clock();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = new McpReaderRegistration(host, "s", closed.Task, registered: false, clock);
        foreach (var seconds in new[] { 1, 2, 4, 8, 16, 30, 30 })
        {
            await clock.DelayIs(seconds);
            var before = host.Calls;
            clock.Advance(seconds - 1);
            Assert.Equal(before, host.Calls);
            clock.Advance(1);
        }
        await clock.DelayIs(30);
        Assert.Equal(7, host.Calls);
        host.Reply = """{"registered":true}""";
        clock.Advance(30);
        await clock.DelayIs(30);
        Assert.Equal(8, host.Calls);
        closed.SetResult();
        await registration.DisposeAsync();
        clock.Advance(300);
        Assert.Equal(8, host.Calls);
    }

    // #7699: against a host that signals, one registration per connection and then one more only when the host asks.
    [Fact]
    public async Task With_the_hosts_signal_it_never_renews_on_a_timer_and_registers_again_only_when_asked()
    {
        var host = new Host { Reply = """{"registered":true}""" };
        var clock = new Clock();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signals = Channel.CreateUnbounded<AgentBridge.Transport.ChannelEvent>();
        var registration = new McpReaderRegistration(host, "s", closed.Task, registered: true, clock, signals.Reader);
        clock.Advance(600);
        Assert.Equal(0, host.Calls);
        signals.Writer.TryWrite(new("hello.changed", 1, default));
        signals.Writer.TryWrite(new(AgentBridge.Host.InboxReadOps.Register, 2, default));
        Assert.True(SpinWait.SpinUntil(() => host.Calls == 1, TimeSpan.FromSeconds(5)));
        clock.Advance(600);
        await Task.Delay(100);
        Assert.Equal(1, host.Calls);
        closed.SetResult();
        await registration.DisposeAsync();
        signals.Writer.TryWrite(new(AgentBridge.Host.InboxReadOps.Register, 3, default));
        await Task.Delay(100);
        Assert.Equal(1, host.Calls);
    }
}
