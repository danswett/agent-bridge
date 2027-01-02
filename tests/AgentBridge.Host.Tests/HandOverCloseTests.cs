using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using Xunit;

// #8403 (epic #8397): the close a supervisor's hand-over makes (PlannedStops.CloseForHandOverAsync). Every other stop is
// given back when its wait for the fence times out; this one shuts the host to new work at once and for good, because the
// host is leaving by its own clock whatever the wait found.
public sealed class HandOverCloseTests
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    static readonly TimeSpan Short = TimeSpan.FromMilliseconds(50);
    readonly DeliveryGate gate = new();

    PlannedStops Planned() => new(gate, Short, _ => { });

    // R8 P2 and Copilot on #8507: before, the wait's timeout reopened admissions, so a delivery, a doorbell's or an input
    // clear's typing (TryTypeNow), a quiet lease or a restart could start in the host's last second.
    [Fact]
    public async Task A_close_whose_wait_times_out_stays_shut_to_deliveries_typing_leases_and_restarts()
    {
        var planned = Planned();
        var typing = gate.TryEnterDelivery();
        Assert.NotNull(typing);

        Assert.False(await planned.CloseForHandOverAsync(Short));
        typing!.Dispose();

        Assert.Null(gate.TryEnterDelivery());
        Assert.False(gate.TryTypeNow());
        // Copilot on #10794: a keeper refresh claims its session with no delivery admission, then suspends and ends the keeper.
        Assert.False(gate.TryClaim("s1", Guid.NewGuid()));
        Assert.Null(gate.TryExclude(TimeSpan.FromSeconds(5), out _));
        Assert.True(planned.RestartToken().IsCancellationRequested);
        Assert.False(planned.TryCommitRestart(CancellationToken.None, () => { }));
    }

    // Copilot on #8507: the answer to the ask may stall on the pipe, so the host is shut before the wait, not after it.
    [Fact]
    public void The_close_shuts_the_host_before_its_wait_has_ended()
    {
        var planned = Planned();
        using var typing = gate.TryEnterDelivery();
        var restart = planned.RestartToken();

        var closing = planned.CloseForHandOverAsync(Patience);

        Assert.False(closing.IsCompleted);
        Assert.True(planned.HandedOver);
        Assert.True(restart.IsCancellationRequested);
        Assert.Null(gate.TryEnterDelivery());
    }

    [Fact]
    public async Task A_quiet_host_closes_at_once_and_says_nothing_was_in_progress()
    {
        var planned = Planned();
        Assert.False(planned.HandedOver);

        Assert.True(await planned.CloseForHandOverAsync(Patience).WaitAsync(Patience));

        Assert.True(planned.HandedOver); // what keeps new inbox replies out (HostInboxDelivery.Leaving)
        Assert.Null(gate.TryEnterDelivery());
    }

    // Copilot on #8507: a quiet lease taken just before the close can no longer clear or commit an update's departure (a
    // policy refresh finishing after it), and its expiry cleanup runs as for a lease that ran out.
    [Fact]
    public async Task A_quiet_lease_taken_before_the_close_is_revoked_by_it()
    {
        using var quiet = gate.TryExclude(TimeSpan.FromSeconds(30), out _)!;
        var revoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        quiet.Expired += () => revoked.TrySetResult();

        _ = Planned().CloseForHandOverAsync(Short);

        Assert.False(quiet.StillHeld(out _));
        Assert.False(quiet.TryBeginCommit(out _));
        await revoked.Task.WaitAsync(Patience);
    }

    // Copilot on #8507 (#9353): with the fence busy, the lane pump went on admitting offers (a session.reply queued and
    // acknowledged) while the host was leaving. The pump stops with the close, and no stop given back restarts it.
    [Fact]
    public async Task The_close_stops_the_lane_pump_even_while_the_fence_is_busy_and_nothing_reopens_it()
    {
        var planned = Planned();
        int held = 0, aborted = 0;
        planned.StopHeld = () => held++;
        planned.StopAborted = () => aborted++;
        var earlier = await planned.PrepareStopAsync(Patience);
        Assert.NotNull(earlier);
        held = 0;

        var closing = planned.CloseForHandOverAsync(Short);
        Assert.True(held > 0);
        earlier!.Dispose();
        await closing.WaitAsync(Patience);

        Assert.Equal(0, aborted);
        Assert.True(planned.RestartToken().IsCancellationRequested);
    }
}
