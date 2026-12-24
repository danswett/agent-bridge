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
    public void A_restart_closes_this_app_only_after_the_new_one_confirmed()
    {
        var order = new List<string>();
        ProcessStartInfo? started = null;
        TimeSpan? waited = null;
        var why = AppHandover.Start(@"C:\root\current\AgentBridge.exe", "dev", s => { started = s; order.Add("start"); return t => { waited = t; return true; }; },
            () => { order.Add("close"); return true; }, () => { order.Add("close, then start"); return true; });

        Assert.Null(why);
        Assert.Equal(["start", "close"], order);
        Assert.Equal(AppHandover.ConfirmWait, waited);
        Assert.Equal(["--profile", "dev", "--handover"], started!.ArgumentList);
        Assert.True(started.CreateNoWindow);
    }

    [Fact]
    public void A_restart_this_app_cannot_close_for_says_so()
    {
        Assert.Equal("it could not close", AppHandover.Start(@"C:\root\current\AgentBridge.exe", "dev", _ => _ => true, () => false, () => true));
    }

    // Q12's P2: an app from before #8955 ignores --handover and never confirms. Whether it left at once or is still
    // starting (and will leave on finding this one's lock), main's restart once this app has let go of the lock starts it.
    // Only if that can't close this one is the person told.
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "it did not confirm and this app could not close")]
    public void An_app_that_does_not_confirm_is_started_again_once_this_one_closed(bool canClose, string? said)
    {
        var order = new List<string>();
        var why = AppHandover.Start(@"C:\root\current\AgentBridge.exe", "dev", _ => { order.Add("start"); return _ => false; },
            () => { order.Add("close"); return true; }, () => { order.Add("close, then start"); return canClose; });

        Assert.Equal(said, why);
        Assert.Equal(["start", "close, then start"], order);
    }

    // Q12 R9: alive after the wait is not a handover; only the new app's confirmation is.
    [Fact]
    public void An_app_alive_after_the_wait_that_never_confirmed_is_started_again()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var profile = $"t{Guid.NewGuid():N}";
        using var running = new ManualResetEventSlim();
        var order = new List<string>();
        var why = AppHandover.Start(@"C:\root\current\AgentBridge.exe", profile, _ =>
            {
                order.Add("start");
                var ack = new EventWaitHandle(false, EventResetMode.ManualReset, AppHandover.Ack(profile));
                return t => { using (ack) { return AppHandover.Confirmed(ack, () => running.IsSet, t); } };
            },
            () => { order.Add("close"); return true; }, () => { order.Add("close, then start"); return true; },
            TimeSpan.FromMilliseconds(300));

        Assert.Null(why);
        Assert.Equal(["start", "close, then start"], order);
    }

    [Fact]
    public void The_new_app_confirms_before_it_waits_for_the_lock_and_one_that_left_is_not_waited_for()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var profile = $"t{Guid.NewGuid():N}";
        using var ack = new EventWaitHandle(false, EventResetMode.ManualReset, AppHandover.Ack(profile));

        var clock = Stopwatch.StartNew();
        Assert.False(AppHandover.Confirmed(ack, () => true, TimeSpan.FromSeconds(10)));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
        Assert.False(AppHandover.Confirmed(ack, () => false, TimeSpan.FromMilliseconds(50)));

        AppHandover.Confirm(profile);
        Assert.True(AppHandover.Confirmed(ack, () => false, TimeSpan.FromSeconds(10)));
    }
    [Fact]
    public void A_wait_that_runs_out_between_reads_is_not_confirmed_rather_than_thrown()
    {
        using var ack = new ManualResetEvent(false);
        // #8974 (1): the deadline passes between the loop's check and the rest it waits for.
        var reads = new Queue<TimeSpan>([TimeSpan.Zero, TimeSpan.FromMilliseconds(70)]);
        TimeSpan Elapsed() => reads.Count > 0 ? reads.Dequeue() : TimeSpan.FromSeconds(1);

        Assert.False(AppHandover.Confirmed(ack, () => false, TimeSpan.FromMilliseconds(50), Elapsed));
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
