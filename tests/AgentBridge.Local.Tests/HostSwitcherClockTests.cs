using AgentBridge.Local.Updates;
using Xunit;
using static AgentBridge.Local.Tests.ReconcileTests;

namespace AgentBridge.Local.Tests;

// What must hold before a real adapter stands behind the switch (#8472's review): the 3 s and the 20 s are measured on
// the clock that only goes forward, they hold whatever a call into the machine does before it returns, and a failed
// proof the record would not take is said, not dropped.
public sealed class HostSwitcherClockTests : IDisposable
{
    const string P = "default";
    static readonly TimeSpan Second = TimeSpan.FromSeconds(1), Hour = TimeSpan.FromHours(1);
    readonly FakeHostProcesses machine = new(new(N, Old));

    public void Dispose() => machine.Over();

    SwitchOutcome Switch(HostSeen? old) => machine.Pump(machine.Switcher().RunAsync(P, machine.Record, X, old));

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void A_wall_clock_set_forward_or_back_mid_switch_neither_cuts_nor_extends_a_bound(int hours)
    {
        var old = machine.Run(P, N);
        // The clock is set as the old host is asked, and again as the new one is first asked for its proof.
        machine.OnAsk = (_, _) => { machine.Time.SetWall(hours * Hour); return Task.CompletedTask; };
        var read = 0;
        machine.ProofOf["0.1.5"] = _ => { if (read++ == 0) { machine.Time.SetWall(hours * Hour); } return Task.FromResult<Proof?>(null); };

        var outcome = Switch(old);

        Assert.Equal(SwitchResult.Returned, outcome.Result);
        Assert.Equal(HostSwitcher.HandOver, machine.At($"end {old.Pid}"));
        Assert.Equal(HostSwitcher.HandOver + HostSwitcher.ProofWithin, machine.At("start 0.1.4"));
        Assert.Equal(HostSwitcher.ProofWithin, outcome.HostAway);
        // What is written is the time a person's clock shows, set as it now is.
        Assert.Equal(machine.Time.GetUtcNow(), Assert.Single(machine.Record.FailedProofs).LastAt);
        Assert.Equal(2 * hours * Hour + HostSwitcher.HandOver + HostSwitcher.ProofWithin, machine.Time.GetUtcNow() - new FakeClock().GetUtcNow());
    }

    [Fact]
    public void A_healthy_proof_is_not_failed_by_a_wall_clock_put_forward()
    {
        var old = machine.Run(P, N);
        machine.ProofOf["0.1.5"] = _ =>
        {
            machine.Time.SetWall(Hour);
            return Task.FromResult(machine.Elapsed >= HostSwitcher.HandOver + 2 * Second ? FakeHostProcesses.Serving : null);
        };
        var outcome = Switch(old);
        Assert.Equal((SwitchResult.Switched, (TimeSpan?)(2 * Second)), (outcome.Result, outcome.HostAway));
    }

    // Each call blocks before it returns anything, for as long as the test runs: no task to wait on, no token heard.
    [Theory]
    [InlineData("ask", SwitchResult.Switched, 3, "updated to 0.1.5")]
    [InlineData("end", SwitchResult.Unfinished, 8, "could not be ended (the call did not return within 5 s), so 0.1.5 was not started")]
    [InlineData("start", SwitchResult.Unfinished, 8, "starting 0.1.5 did not return within 5 s; nothing is started over it")]
    [InlineData("proof", SwitchResult.Returned, 23, "its host gave no proof within 20 s. Still on 0.1.4, which was started again (failed proof 1 of 3)")]
    public void A_call_that_blocks_for_ever_before_it_returns_holds_no_bound(string call, SwitchResult result, int seconds, string said)
    {
        var old = machine.Run(P, N);
        machine.Blocks = call;

        var outcome = Switch(old);

        Assert.Equal(result, outcome.Result);
        Assert.Contains(said, outcome.Said);
        Assert.Equal(seconds * Second, machine.Elapsed);
        Assert.Contains($"{call} blocks", machine.Effects);
        Assert.False(machine.HeldTheSequence, $"the {call} ran on the sequence's own thread");
        // The abandoned call is left where it is: nothing was started over a start or an end that may still happen.
        var running = machine.AliveNow.Select(p => p.Version.Version).ToArray();
        Assert.Equal(call switch { "ask" => ["0.1.5"], "proof" => ["0.1.4"], "end" => ["0.1.4"], _ => [] }, running);
        Assert.Equal(call == "proof" ? 1 : 0, machine.Record.FailedProofsOf("0.1.5", machine.Time.GetUtcNow()));
    }

    // #8821 review: a liveness check is a call into the machine like any other. One that blocks holds no bound, and
    // the switch does nothing on a liveness it could not read: the old host is not ended, the new one neither ended
    // nor counted as failed, and the next look tries again.
    [Theory]
    [InlineData(false, "0.1.4", 5, "whether default's host (pid 100) runs is not known (the call did not return within 5 s); nothing was done to it", "0.1.4")]
    [InlineData(true, "0.1.4", 5, "whether default's host (pid 100) runs is not known (the call did not return within 5 s); it was asked to hand over and 0.1.5 was not started", "0.1.4")]
    [InlineData(false, "0.1.5", 8, "whether 0.1.5's host (pid 101) runs is not known (the call did not return within 5 s); its proof is read again", "0.1.5")]
    public void A_liveness_check_that_blocks_holds_no_bound_and_is_not_acted_on(bool afterAsk, string whose, int seconds, string said, string runs)
    {
        var old = machine.Run(P, N);
        machine.Blocks = afterAsk ? "never" : $"alive {whose}";
        if (afterAsk) { machine.OnAsk = (_, _) => { machine.Blocks = $"alive {whose}"; return Task.CompletedTask; }; }

        var outcome = Switch(old);

        Assert.Equal(SwitchResult.Unfinished, outcome.Result);
        Assert.Contains(said, outcome.Said);
        Assert.Equal(seconds * Second, machine.Elapsed);
        Assert.False(machine.HeldTheSequence, "the liveness check ran on the sequence's own thread");
        Assert.Equal(afterAsk || whose == "0.1.5", machine.Effects.Any(e => e.StartsWith("ask ")));
        Assert.Equal([runs], machine.AliveNow.Select(p => p.Version.Version));
        Assert.Equal(0, machine.Record.FailedProofsOf("0.1.5", machine.Time.GetUtcNow()));
    }

    // From the ask to a host started, the switch is not cancelled: each step there is bounded already, and a cancel
    // between them would leave the profile with no host at all (an asked host that leaves by itself, an end that
    // still lands).
    [Theory]
    [InlineData("ask:1", null, "0.1.5", true)]
    [InlineData("end:1", "start", "0.1.5", false)]
    [InlineData("end:2", "start", "0.1.4", false)]
    public void A_cancel_after_the_old_host_is_asked_still_leaves_a_host_running(string after, string? slow, string runs, bool leaves)
    {
        var old = machine.Run(P, N);
        if (leaves) { machine.OnAsk = (asked, _) => { asked.ExitsAt = machine.Time.GetUtcNow() + Second; return Task.CompletedTask; }; }
        machine.ProofOf["0.1.5"] = _ => Task.FromResult<Proof?>(null);
        (machine.CancelAfter, machine.Slow) = (after, slow);

        try { machine.Pump(machine.Switcher().RunAsync(P, machine.Record, X, old, machine.Cancelled.Token)); }
        catch (OperationCanceledException) { }

        Assert.True(machine.Cancelled.IsCancellationRequested, string.Join(", ", machine.Journal));
        Assert.Contains($"start {runs}", machine.Effects);
        Assert.Equal([runs], machine.AliveNow.Select(p => p.Version.Version));
    }

    // #9251 (Q18 on #8821): an end or a start abandoned at its bound may still land. The switcher keeps it as its own until
    // it returns, so a later look is refused, nothing touched, rather than adopt and commit the very host a late end kills.
    [Fact]
    public void A_look_after_an_abandoned_end_touches_nothing_until_the_end_returns()
    {
        machine.Blocks = "end";
        var switcher = machine.Switcher();
        var serving = false;
        machine.ProofOf["0.1.5"] = _ => Task.FromResult(serving ? FakeHostProcesses.Serving : null);
        var first = machine.Pump(switcher.RunAsync(P, machine.Record, X, null));
        Assert.Equal(SwitchResult.Unfinished, first.Result);
        Assert.Contains("could not be ended (the call did not return within 5 s)", first.Said);
        var candidate = Assert.Single(machine.AliveNow).Seen;
        var (record, journal) = (machine.Record, machine.Journal.Count);
        serving = true;

        var second = machine.Pump(switcher.RunAsync(P, machine.Record, X, candidate));

        Assert.Equal(SwitchResult.Unfinished, second.Result);
        Assert.Contains("has not returned", second.Said);
        Assert.Equal(record, machine.Record);
        Assert.Equal(journal, machine.Journal.Count);
        Assert.True(switcher.Outstanding);
        // Once the end returns, the switcher owns nothing and a look goes on from what runs.
        machine.Over();
        Assert.True(SpinWait.SpinUntil(() => !switcher.Outstanding, TimeSpan.FromSeconds(10)));
    }

    // #8821 review: before the old host is asked, a cancel is heard: nothing is asked, ended or started, and the old
    // host keeps serving. Only from the ask on does the switch run its course.
    [Fact]
    public void A_cancel_before_the_old_host_is_asked_touches_no_host()
    {
        var old = machine.Run(P, N);
        machine.Cancelled.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => machine.Pump(machine.Switcher().RunAsync(P, machine.Record, X, old, machine.Cancelled.Token)));

        Assert.DoesNotContain(machine.Effects, e => e.StartsWith("ask ") || e.StartsWith("end ") || e.StartsWith("start "));
        Assert.Equal([N.Version], machine.AliveNow.Select(p => p.Version.Version));
    }

    // #8821's review: a start given up on may still create a host. Until it returns, a later look on the same switcher
    // starts nothing beside it, after the switch's own start and after the rollback's alike.
    [Theory]
    [InlineData("start", "0.1.5", 0)]
    [InlineData("start 0.1.4", "0.1.4", 1)]
    public void A_start_that_has_not_returned_is_not_started_over_by_the_next_look(string blocks, string late, int startsBefore)
    {
        var old = machine.Run(P, N);
        if (late == "0.1.4") { machine.ProofOf["0.1.5"] = _ => Task.FromResult<Proof?>(null); }
        machine.Blocks = blocks;
        var switcher = machine.Switcher();
        machine.Pump(switcher.RunAsync(P, machine.Record, X, old));
        Assert.Empty(machine.AliveNow);
        machine.Blocks = "never";   // later calls return; the abandoned start is still blocked

        var next = machine.Pump(switcher.RunAsync(P, machine.Record, X, null));

        Assert.Equal(SwitchResult.Unfinished, next.Result);
        Assert.Contains("a start of default's host from an earlier look has not returned", next.Said);
        Assert.Equal(startsBefore, machine.Effects.Count(e => e.StartsWith("start 0.") && !e.EndsWith(" blocks")));
        Assert.Empty(machine.AliveNow);

        // The abandoned start returns: its host is the only one, and the look after it is free to start again.
        machine.Over();
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!machine.AliveNow.Any() && waited.Elapsed < TimeSpan.FromSeconds(10)) { Thread.Sleep(10); }
        var running = Assert.Single(machine.AliveNow);
        Assert.Equal(late, running.Version.Version);
        Assert.DoesNotContain("earlier look", machine.Pump(switcher.RunAsync(P, machine.Record, X, running.Seen)).Said);
    }

    [Fact]
    public void A_cancellation_callback_that_blocks_holds_no_bound()
    {
        var old = machine.Run(P, N);
        machine.Blocks = "never";   // calls on the pool, none blocked on entry
        machine.OnAsk = (_, ct) => { ct.Register(machine.Wait); return new TaskCompletionSource().Task; };
        var outcome = Switch(old);
        Assert.Equal((SwitchResult.Switched, HostSwitcher.HandOver), (outcome.Result, machine.Elapsed));
    }

    // #8821 review: the proof read's token is not linked to the caller's, so a callback the read registered that blocks
    // holds a pool thread, never the thread that cancels the switch.
    [Fact]
    public void Cancelling_the_switch_runs_no_proof_read_callback_on_the_cancelling_thread()
    {
        var old = machine.Run(P, N);
        machine.Blocks = "never";
        using var reading = new ManualResetEventSlim();
        using var cancelled = new ManualResetEventSlim();
        // The read stays in progress until the switch is cancelled, so the clock cannot run its bound out first.
        machine.OnRead = ct => { ct.Register(machine.Wait); reading.Set(); cancelled.Wait(TimeSpan.FromSeconds(30)); };
        machine.ProofOf["0.1.5"] = _ => new TaskCompletionSource<Proof?>().Task;
        var switcher = machine.Switcher();
        var run = Task.Run(() => machine.Pump(switcher.RunAsync(P, machine.Record, X, old, machine.Cancelled.Token)));
        Assert.True(reading.Wait(TimeSpan.FromSeconds(10)));

        try { machine.Cancelled.Cancel(); }
        catch (AggregateException) { }   // what a held callback ends in, after its five seconds
        cancelled.Set();

        Assert.False(machine.HeldTheSequence);
        machine.Over();
        Assert.ThrowsAny<OperationCanceledException>(() => run.GetAwaiter().GetResult());
    }

    [Fact]
    public void A_failed_proof_the_record_will_not_take_is_said_and_handed_on_not_dropped()
    {
        var old = machine.Run(P, N);
        machine.ProofOf["0.1.5"] = _ => Task.FromResult<Proof?>(null);
        machine.WritesAllowed = 1;   // pending is written; the count is refused

        var outcome = Switch(old);

        Assert.Equal(SwitchResult.Returned, outcome.Result);
        Assert.Equal(new FailedProof("0.1.5", 1, machine.Time.GetUtcNow()), outcome.Uncounted);
        Assert.EndsWith("Still on 0.1.4, which was started again; this failed proof could not be written to the record, so the next look is handed it to count", outcome.Said);
        Assert.Empty(machine.Record.FailedProofs);
        Assert.Equal(machine.Record, outcome.State);
        // A count that was written is not handed on.
        machine.WritesAllowed = int.MaxValue;
        Assert.Null(Switch(Assert.Single(machine.AliveNow).Seen).Uncounted);
    }
}
