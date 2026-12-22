using AgentBridge.Host;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// One VM's 15813 install (#8602): a host the app stopped as it started took 71 s to exit, and its log
// said nothing between the Stop and "watching". The steps after the pipe opens are timed into one
// line, and none of them starts once the host is stopping.
public sealed class HostStartupTailTests
{
    readonly FakeTimeProvider time = new();
    readonly List<string> logged = [];

    [Fact]
    public void Each_step_is_timed_into_one_line()
    {
        using var stop = new CancellationTokenSource();
        var tail = new HostStartupTail(stop.Token, logged.Add, time);

        Assert.True(tail.Run("reaper", () => time.Advance(TimeSpan.FromMilliseconds(200))));
        Assert.True(tail.Run("lane pump", () => time.Advance(TimeSpan.FromSeconds(71))));
        tail.Done();

        Assert.Equal("startup tail: 71.2 s (reaper 0.2 s, lane pump 71.0 s)", Assert.Single(logged));
    }

    [Fact]
    public void A_stop_during_a_step_starts_no_later_step_and_says_where()
    {
        using var stop = new CancellationTokenSource();
        var tail = new HostStartupTail(stop.Token, logged.Add, time);
        var ran = new List<string>();

        Assert.True(tail.Run("reaper", () => { ran.Add("reaper"); time.Advance(TimeSpan.FromSeconds(3)); stop.Cancel(); }));
        Assert.False(tail.Run("resume", () => ran.Add("resume")));
        Assert.Null(tail.Make<object>("roster job", () => { ran.Add("roster job"); return new(); }));
        Assert.False(tail.Run("lane pump", () => ran.Add("lane pump")));
        tail.Done();

        Assert.Equal(["reaper"], ran);
        Assert.Equal("startup tail: 3.0 s (reaper 3.0 s); stopping, so resume, roster job and lane pump did not start", Assert.Single(logged));
    }

    [Fact]
    public void A_step_that_throws_logs_the_line_itself_once()
    {
        using var stop = new CancellationTokenSource();
        var tail = new HostStartupTail(stop.Token, logged.Add, time);

        Assert.True(tail.Run("reaper", () => time.Advance(TimeSpan.FromSeconds(2))));
        Assert.Throws<IOException>(() => tail.Run("roster", () => { time.Advance(TimeSpan.FromSeconds(1)); throw new IOException(); }));

        Assert.Equal("startup tail: 3.0 s (reaper 2.0 s, roster 1.0 s); roster threw", Assert.Single(logged));
        tail.Done();
        Assert.Single(logged);
    }
}
