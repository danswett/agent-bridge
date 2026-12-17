using AgentBridge.Inbox.Update;
using Xunit;
using A = AgentBridge.Inbox.Update.Availability;

// f-u1 (§7.2, §7 table "e-s, f-u"): only a matching open generation answers updating; nothing else is fabricated, and the kill switch refuses.
public sealed class UpdateAvailabilityTests
{
    const string Account = "acct", Device = "dev-1";
    DateTimeOffset now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    bool killed;
    readonly Generations store = new();

    // The record a restarted host or the supervisor reads: shared by every instance, replaced only by compare-and-set.
    sealed class Generations : IUpdateGenerations
    {
        public UpdateGeneration? Current { get; private set; }
        public bool Commit(UpdateGeneration? expected, UpdateGeneration next)
        {
            if (Current != expected) { return false; }
            Current = next;
            return true;
        }
    }

    UpdateAvailability For(string account = Account, string device = Device) => new(store, account, device, () => now, () => killed);

    [Fact]
    public void An_open_generation_answers_updating_until_its_deadline_then_overdue_afresh_and_nothing_once_closed()
    {
        var host = For();
        Assert.Equal(A.Unknown, host.Query(Account, Device).State); // no generation: never updating
        var g = host.Begin(TimeSpan.FromSeconds(120))!;
        Assert.True(host.Advance(g.Generation, UpdatePhase.Stopped));
        now += TimeSpan.FromSeconds(30);
        var supervisor = For(); // another instance, as after the host stopped: it reads the committed record
        Assert.Equal(new AvailabilityAnswer(A.Updating, UpdateAvailability.Updating, TimeSpan.FromSeconds(90), g.Generation), supervisor.Query(Account, Device));
        now = g.Deadline;
        Assert.Equal(new AvailabilityAnswer(A.Overdue, UpdateAvailability.Overdue, null, g.Generation), supervisor.Query(Account, Device));
        now += TimeSpan.FromMinutes(10);
        Assert.Equal(A.Overdue, supervisor.Query(Account, Device).State);
        Assert.True(For().Close()); // Running handback
        Assert.Equal(A.Unknown, supervisor.Query(Account, Device).State);
    }

    [Fact]
    public void A_wrong_account_or_device_a_future_start_or_a_record_of_another_host_never_claims_updating_and_the_kill_switch_refuses()
    {
        var g = For().Begin(TimeSpan.FromSeconds(120))!;
        Assert.Equal(A.Unknown, For().Query("other", Device).State);
        Assert.Equal(A.Unknown, For().Query(Account, "dev-2").State);
        Assert.Equal(A.Unknown, For(device: "dev-2").Query(Account, "dev-2").State); // the record names dev-1
        Assert.Equal(A.Unknown, For(account: "other").Query("other", Device).State);
        now = g.Start - TimeSpan.FromTicks(1);
        Assert.Equal(A.Unknown, For().Query(Account, Device).State);
        now = g.Start;
        killed = true;
        Assert.Equal(new AvailabilityAnswer(A.Refused, Refused: UpdateAvailability.KillSwitch), For().Query(Account, Device));
    }

    [Fact]
    public void One_generation_at_a_time_moving_forward_only_and_a_crashed_update_is_closed_at_the_next_handback()
    {
        var host = For();
        var g = host.Begin(TimeSpan.FromSeconds(120))!;
        Assert.Equal((1L, UpdatePhase.Quiescing), (g.Generation, g.Phase));
        Assert.Null(host.Begin(TimeSpan.FromSeconds(120))); // still open
        Assert.True(host.Advance(1, UpdatePhase.Starting));
        Assert.False(host.Advance(1, UpdatePhase.Stopped)); // backward
        Assert.False(host.Advance(2, UpdatePhase.Closed)); // not this generation
        Assert.Equal(UpdatePhase.Starting, store.Current!.Phase);
        // The host crashed while starting; the restarted host closes it at Running, and only then can the next update begin.
        Assert.True(For().Close());
        Assert.False(For().Close());
        Assert.False(host.Advance(1, UpdatePhase.Closed));
        Assert.Equal(2L, For().Begin(TimeSpan.FromSeconds(60))!.Generation);
        Assert.Throws<ArgumentOutOfRangeException>(() => For().Begin(TimeSpan.Zero));
    }

    // Another host's instance on a shared record cannot move or close it, and no phase value reopens a closed generation.
    [Fact]
    public void Only_this_hosts_open_record_moves_and_a_closed_generation_never_reopens()
    {
        var g = For().Begin(TimeSpan.FromSeconds(120))!;
        Assert.False(For(device: "dev-2").Close());
        Assert.False(For(account: "other").Advance(g.Generation, UpdatePhase.Stopped));
        Assert.Equal(A.Updating, For().Query(Account, Device).State);
        Assert.False(For().Advance(g.Generation, (UpdatePhase)4));
        Assert.True(For().Close());
        Assert.False(For().Advance(g.Generation, (UpdatePhase)4));
        Assert.Equal((UpdatePhase.Closed, A.Unknown), (store.Current!.Phase, For().Query(Account, Device).State));
        Assert.True(store.Commit(store.Current, store.Current with { Phase = (UpdatePhase)4 })); // a record no defined phase names is not open
        Assert.Equal(A.Unknown, For().Query(Account, Device).State);
    }
}
