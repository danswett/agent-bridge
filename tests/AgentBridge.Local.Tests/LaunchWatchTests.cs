using AgentBridge.Local;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class LaunchWatchTests
{
    sealed class Clock : FakeTimeProvider
    {
        public readonly TaskCompletionSource Armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Armed.TrySetResult();
            return timer;
        }
    }

    [Theory]
    [InlineData("launch.watch", false, false, 60)]
    [InlineData("launch.status", true, false, 60)]
    [InlineData("launch.watch", true, true, 60)]
    [InlineData("launch.watch", false, false, -30)]
    public async Task Only_a_watch_uses_its_deadline_instead_of_the_default_fifteen_seconds(string op, bool timesOut, bool explicitTimeout, int deadlineSeconds)
    {
        var folder = Directory.CreateTempSubdirectory("ab-watch-").FullName;
        try
        {
            var clock = new Clock();
            var terminal = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var server = LocalServer.Start(LocalEndpoint.For(folder), (_, _, _) => terminal.Task);
            await using var client = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(5));
            client.Time = clock;
            var call = client.RequestAsync(op, new { request = Guid.NewGuid(), deadline = clock.GetUtcNow().AddSeconds(deadlineSeconds) },
                timeout: explicitTimeout ? TimeSpan.FromSeconds(15) : null);
            await clock.Armed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (deadlineSeconds >= 0) { clock.Advance(TimeSpan.FromSeconds(40)); }
            if (timesOut) { await Assert.ThrowsAsync<TimeoutException>(() => call); }
            else
            {
                Assert.False(call.IsCompleted);
                terminal.SetResult(new { state = "launched", session = "terminal-session" });
                var response = await call.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("terminal-session", response.GetProperty("result").GetProperty("session").GetString());
            }
            terminal.TrySetResult(new { state = "launching" });
        }
        finally { Directory.Delete(folder, true); }
    }
}
