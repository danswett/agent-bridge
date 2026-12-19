using AgentBridge.App.Core;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #8272 (Q8 P1): a restart for an update whose started app takes the lock and never says it is up must still leave the
// person with a usable app: that start is stood down, and the recovery start runs, is shown to by a second start, and
// takes the lock once it is let go. Real named kernel objects, a profile per test.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class RelaunchHandoffTests
{
    static readonly TimeSpan Proof = TimeSpan.FromMilliseconds(300);
    readonly string profile = $"handoff-test-{Guid.NewGuid():N}";
    string LockName => $"AgentBridgeApp.{profile}";

    // The started app on its own thread (a mutex is held by a thread): takes the lock, then waits to be told to go on.
    sealed class Candidate : IDisposable
    {
        readonly Thread thread;
        readonly ManualResetEventSlim claimed = new(), goOn = new(), done = new(), release = new();
        public ProfileLock? Lock;
        public bool? Showed;

        public Candidate(string lockName, string profile, string id)
        {
            thread = new Thread(() =>
            {
                Lock = ProfileLock.TryClaim(lockName, quiet: true);
                claimed.Set();
                goOn.Wait();
                Showed = RelaunchHandoff.MayShow(profile, id);
                if (Showed is false) { Lock?.Dispose(); }
                done.Set();
                if (Showed is true) { release.Wait(); Lock?.Dispose(); }
            }) { IsBackground = true };
            thread.Start();
            Assert.True(claimed.Wait(TimeSpan.FromSeconds(5)));
        }

        // It reaches the point where it would show.
        public bool? Reach()
        {
            goOn.Set();
            Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
            return Showed;
        }

        public void Dispose()
        {
            goOn.Set();
            thread.Join(TimeSpan.FromSeconds(5));
        }
    }

    [WindowsFact("named kernel objects are Windows-only here")]
    public void A_start_that_holds_the_lock_and_never_says_it_is_up_is_stood_down_and_the_recovery_start_is_usable()
    {
        using var handoff = new RelaunchHandoff.Waiter(profile);
        using var candidate = new Candidate(LockName, profile, handoff.Id);
        Assert.True(candidate.Lock is { Owned: true });
        using var neverExits = new ManualResetEvent(false);

        Assert.Equal(RelaunchHandoff.Outcome.StoodDown, handoff.Await(neverExits, Proof));

        // The old way: a plain start is turned away by the hung start's lock and no app is left.
        Assert.Null(ProfileLock.TryClaim(LockName, quiet: true));
        // The recovery start runs beside that lock, and a later start of the app shows its window.
        using var recovery = ProfileLock.TryClaim(LockName, quiet: true, recovery: true);
        Assert.NotNull(recovery);
        Assert.False(recovery.Owned);
        Assert.Null(ProfileLock.TryClaim(LockName, quiet: false));
        Assert.True(recovery.Show.WaitOne(TimeSpan.FromSeconds(5)));

        // The hung start wakes: it never shows, quits, and the recovery start then holds the lock.
        Assert.False(candidate.Reach());
        Assert.True(SpinWait.SpinUntil(() => recovery.Owned, TimeSpan.FromSeconds(5)));
        Assert.Null(ProfileLock.TryClaim(LockName, quiet: true));
    }

    [WindowsFact("named kernel objects are Windows-only here")]
    public void A_start_that_says_it_is_up_in_time_is_the_app_and_is_never_stood_down()
    {
        using var handoff = new RelaunchHandoff.Waiter(profile);
        using var candidate = new Candidate(LockName, profile, handoff.Id);
        Assert.True(candidate.Reach());
        using var neverExits = new ManualResetEvent(false);
        Assert.Equal(RelaunchHandoff.Outcome.Ready, handoff.Await(neverExits, Proof));
    }

    [WindowsFact("named kernel objects are Windows-only here")]
    public void A_start_that_ends_before_it_is_up_is_reported_at_once_and_could_not_show_afterwards()
    {
        using var handoff = new RelaunchHandoff.Waiter(profile);
        using var exited = new ManualResetEvent(true);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(RelaunchHandoff.Outcome.Exited, handoff.Await(exited, TimeSpan.FromSeconds(30)));
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10));
        Assert.False(RelaunchHandoff.MayShow(profile, handoff.Id));
        // Its lock went with it: the recovery start owns the lock outright.
        using var recovery = ProfileLock.TryClaim(LockName, quiet: true, recovery: true);
        Assert.True(recovery is { Owned: true });
    }

    // Q8 P1 (#8499): a start that took the slot and then hangs before it says it is up must not read as up, or the
    // ending app quits with nothing proven; it is stood down and the recovery start runs beside it.
    [WindowsFact("named kernel objects are Windows-only here")]
    public void A_start_that_took_the_slot_and_then_hangs_is_stood_down_not_taken_as_up()
    {
        using var handoff = new RelaunchHandoff.Waiter(profile);
        using var slot = Semaphore.OpenExisting(RelaunchHandoff.DecisionName(profile, handoff.Id));
        Assert.True(slot.WaitOne(0));
        using var neverExits = new ManualResetEvent(false);
        Assert.Equal(RelaunchHandoff.Outcome.StoodDown, handoff.Await(neverExits, Proof));
    }

    // Eng R7b P2 (#8499): only the start this handover made can say it is up; any other start of the profile cannot.
    [WindowsFact("named kernel objects are Windows-only here")]
    public void Another_start_of_the_profile_saying_it_is_up_is_not_the_handed_over_start()
    {
        using var handoff = new RelaunchHandoff.Waiter(profile);
        Assert.True(RelaunchHandoff.MayShow(profile, null));
        Assert.True(RelaunchHandoff.MayShow(profile, Guid.NewGuid().ToString("N")));
        using var neverExits = new ManualResetEvent(false);
        Assert.Equal(RelaunchHandoff.Outcome.StoodDown, handoff.Await(neverExits, Proof));
        Assert.False(RelaunchHandoff.MayShow(profile, handoff.Id));
    }

    [WindowsFact("named kernel objects are Windows-only here")]
    public void A_start_with_no_handover_or_a_made_up_one_just_says_it_is_up()
    {
        Assert.True(RelaunchHandoff.MayShow(profile, null));
        Assert.True(RelaunchHandoff.MayShow(profile, "not-an-id"));
        Assert.True(RelaunchHandoff.MayShow(profile, Guid.NewGuid().ToString("N")));
        Assert.False(RelaunchHandoff.ValidId(@"..\x"));
    }

    // Fable's condition (ii) on #8499: a restart whose new start did not come up is not tried again in a tight loop.
    [Fact]
    public void A_failed_restart_waits_before_the_next_doubling_to_an_hour_and_a_new_entry_or_a_success_starts_afresh()
    {
        var time = new FakeTimeProvider();
        var backoff = new RelaunchHandoff.Backoff(time);
        Assert.True(backoff.MayTry("v2"));
        backoff.Failed("v2");
        Assert.False(backoff.MayTry("v2"));
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(backoff.MayTry("v2"));
        backoff.Failed("v2");
        time.Advance(TimeSpan.FromMinutes(9));
        Assert.False(backoff.MayTry("v2"));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(backoff.MayTry("v2"));
        for (var i = 0; i < 8; i++) { backoff.Failed("v2"); }
        time.Advance(TimeSpan.FromMinutes(59));
        Assert.False(backoff.MayTry("v2"));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(backoff.MayTry("v2"));
        backoff.Failed("v2");
        Assert.True(backoff.MayTry("v3"));
        backoff.Succeeded();
        Assert.True(backoff.MayTry("v2"));
    }

    // #8499: the ending app lets only its lock go while the new start comes up, and takes it back when it did not.
    [WindowsFact("named kernel objects are Windows-only here")]
    public void A_lock_let_go_for_a_restart_can_be_taken_back_when_the_new_start_never_came()
    {
        var held = ProfileLock.TryClaim(LockName, quiet: true);
        Assert.True(held is { Owned: true });
        Assert.Null(ProfileLock.TryClaim(LockName, quiet: true));
        held!.Dispose();
        using var back = ProfileLock.TryClaim(LockName, quiet: true);
        Assert.True(back is { Owned: true });
        Assert.Null(ProfileLock.TryClaim(LockName, quiet: true));
    }}
