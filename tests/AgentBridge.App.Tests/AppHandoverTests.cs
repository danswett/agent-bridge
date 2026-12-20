using System.ComponentModel;
using System.Diagnostics;
using AgentBridge.App.Core;
using Xunit;

// #8945 (d): slots off starts the app from current while this one still has its window, and closes only once that start worked.
public sealed class AppHandoverTests
{
    [Fact]
    public void A_restart_that_does_not_start_says_why_and_keeps_this_app()
    {
        var closed = false;
        var why = AppHandover.Start(@"C:\root\current\AgentBridge.exe", "dev", _ => throw new Win32Exception(2, "not found"), () => { closed = true; return true; }, () => { closed = true; return true; });

        Assert.Equal("it did not start: not found", why);
        Assert.False(closed);
    }

    [Fact]
    public void A_restart_closes_this_app_only_after_the_new_one_started()
    {
        var order = new List<string>();
        ProcessStartInfo? started = null;
        var why = AppHandover.Start(@"C:\root\current\AgentBridge.exe", "dev", s => { started = s; order.Add("start"); return null; }, () => { order.Add("close"); return true; }, () => { order.Add("close, then start"); return true; });

        Assert.Null(why);
        Assert.Equal(["start", "close"], order);
        Assert.Equal(["--profile", "dev", "--handover"], started!.ArgumentList);
        Assert.True(started.CreateNoWindow);
    }

    [Fact]
    public void A_restart_this_app_cannot_close_for_says_so()
    {
        Assert.Equal("it could not close", AppHandover.Start(@"C:\root\current\AgentBridge.exe", "dev", _ => null, () => false, () => true));
    }

    // Q12's P2: an app from before #8955 ignores --handover, finds this one's lock and leaves at once. Main's restart
    // once this app has let go of the lock then starts it; only if that can't close this one is the person told.
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "it left at once and this app could not close")]
    public void An_app_that_leaves_at_once_is_started_again_once_this_one_closed(bool canClose, string? said)
    {
        var order = new List<string>();
        TimeSpan? waited = null;
        var why = AppHandover.Start(@"C:\root\current\AgentBridge.exe", "dev", _ => { order.Add("start"); return t => { waited = t; return true; }; },
            () => { order.Add("close"); return true; }, () => { order.Add("close, then start"); return canClose; });

        Assert.Equal(said, why);
        Assert.Equal(["start", "close, then start"], order);
        Assert.Equal(AppHandover.LeftAtOnce, waited);
    }

    [Fact]
    public void An_app_still_running_after_the_wait_takes_over()
    {
        var order = new List<string>();
        var why = AppHandover.Start(@"C:\root\current\AgentBridge.exe", "dev", _ => { order.Add("start"); return _ => false; },
            () => { order.Add("close"); return true; }, () => { order.Add("close, then start"); return true; });

        Assert.Null(why);
        Assert.Equal(["start", "close"], order);
    }

    [Fact]
    public void The_new_app_waits_for_the_old_one_to_let_go_of_the_lock()
    {
        var name = $@"Local\AgentBridgeTest.{Guid.NewGuid():N}";
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var old = new Mutex(true, name);
            held.Set();
            release.Wait();
            old.ReleaseMutex();
        });
        holder.Start();
        held.Wait();
        using var mutex = new Mutex(false, name);

        Assert.False(AppHandover.Claim(mutex, TimeSpan.FromMilliseconds(50)));
        release.Set();
        Assert.True(AppHandover.Claim(mutex, TimeSpan.FromSeconds(10)));
        mutex.ReleaseMutex();
        holder.Join();
    }
}
