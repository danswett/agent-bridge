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
        var why = AppHandover.Start(@"C:\root\current\AgentBridge.exe", "dev", _ => throw new Win32Exception(2, "not found"), () => { closed = true; return true; });

        Assert.Equal("it did not start: not found", why);
        Assert.False(closed);
    }

    [Fact]
    public void A_restart_closes_this_app_only_after_the_new_one_started()
    {
        var order = new List<string>();
        ProcessStartInfo? started = null;
        var why = AppHandover.Start(@"C:\root\current\AgentBridge.exe", "dev", s => { started = s; order.Add("start"); return null; }, () => { order.Add("close"); return true; });

        Assert.Null(why);
        Assert.Equal(["start", "close"], order);
        Assert.Equal(["--profile", "dev", "--handover"], started!.ArgumentList);
        Assert.True(started.CreateNoWindow);
    }

    [Fact]
    public void A_restart_this_app_cannot_close_for_says_so()
    {
        Assert.Equal("it could not close", AppHandover.Start(@"C:\root\current\AgentBridge.exe", "dev", _ => null, () => false));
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
