using AgentBridge.Local.Updates;
using Xunit;
using Xunit.Abstractions;
using static AgentBridge.Local.Tests.ReconcileTests;

namespace AgentBridge.Local.Tests;

public sealed class HostSwitcherTests(ITestOutputHelper output)
{
    const string P = "default";
    static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    readonly FakeHostProcesses machine = new(new(N, Old));

    static Func<TimeSpan, Task<Proof?>> After(TimeSpan delay, Proof? proof = null) =>
        ran => Task.FromResult(ran >= delay ? proof ?? FakeHostProcesses.Serving : null);

    SwitchOutcome Switch(HostSeen? old, VersionRef? to = null) => machine.Pump(machine.Switcher().RunAsync(P, machine.Record, to ?? X, old, machine.Halts));

    [Fact]
    public void An_old_host_that_leaves_when_asked_is_not_ended_and_the_new_one_is_started_the_moment_it_is_gone()
    {
        var old = machine.Run(P, N);
        machine.OnAsk = (host, _) => { host.ExitsAt = machine.Time.GetUtcNow() + 0.4 * Second; return Task.CompletedTask; };
        machine.ProofOf["0.1.5"] = After(0.7 * Second);

        var outcome = Switch(old);

        Assert.Equal((SwitchResult.Switched, false), (outcome.Result, outcome.EndedByForce));
        Assert.Equal(["write", $"ask {old.Pid}", "start 0.1.5", "proof 0.1.5", "write"], machine.Effects);
        Assert.Equal(0.4 * Second, machine.At("start 0.1.5"));
        // The host was away for as long as the new one took to serve, and the sequence added nothing of its own.
        Assert.Equal(0.7 * Second, outcome.HostAway);
        Assert.Equal(1.1 * Second, machine.Elapsed);
        output.WriteLine($"happy path, fake clock: old host left {machine.At("start 0.1.5").TotalSeconds:0.0} s after the ask; "
            + $"host away {outcome.HostAway!.Value.TotalSeconds:0.0} s (budget 5 s); whole switch {machine.Elapsed.TotalSeconds:0.0} s");
    }

    [Fact]
    public void With_hosts_that_leave_and_serve_at_once_the_sequence_itself_takes_no_time_at_all()
    {
        var old = machine.Run(P, N);
        machine.OnAsk = (host, _) => { host.ExitsAt = machine.Time.GetUtcNow(); return Task.CompletedTask; };
        var outcome = Switch(old);
        Assert.Equal((SwitchResult.Switched, (TimeSpan?)TimeSpan.Zero, TimeSpan.Zero), (outcome.Result, outcome.HostAway, machine.Elapsed));
    }

    public static TheoryData<string> Asks() => ["answers yes and stays", "answers no", "never answers", "throws", "fails after a while"];

    [Theory]
    [MemberData(nameof(Asks))]
    public void The_old_host_is_ended_three_seconds_after_the_ask_whatever_the_ask_does(string ask)
    {
        var old = machine.Run(P, N);
        machine.OnAsk = ask switch
        {
            "answers no" => (_, _) => Task.FromException(new InvalidOperationException("stop refused: a delivery is in progress")),
            "never answers" => (_, _) => new TaskCompletionSource().Task,
            "throws" => (_, _) => throw new IOException("the pipe is gone"),
            "fails after a while" => async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); },   // until the switcher gives up on it
            _ => (_, _) => Task.CompletedTask,
        };

        var outcome = Switch(old);

        Assert.Equal(HostSwitcher.HandOver, machine.At($"end {old.Pid}"));
        Assert.Equal(3 * Second, HostSwitcher.HandOver);
        Assert.Equal(machine.At($"end {old.Pid}"), machine.At("start 0.1.5"));
        Assert.Equal((SwitchResult.Switched, true, (TimeSpan?)TimeSpan.Zero), (outcome.Result, outcome.EndedByForce, outcome.HostAway));
        Assert.Equal(X, Assert.Single(machine.AliveNow).Version);
    }

    [Fact]
    public void A_proof_within_twenty_seconds_commits_the_switch_in_one_write()
    {
        var old = machine.Run(P, N);
        machine.ProofOf["0.1.5"] = After(HostSwitcher.ProofWithin - 0.05 * Second);

        var outcome = Switch(old);

        Assert.Equal(20 * Second, HostSwitcher.ProofWithin);
        Assert.Equal(SwitchResult.Switched, outcome.Result);
        Assert.Equal("updated to 0.1.5", outcome.Said);
        // Pending before anything ran from the folder, then the one write that moves all three names together.
        Assert.Equal(2, machine.Effects.Count(e => e == "write"));
        Assert.Equal(new InstallState(X, N, null, 3, []), machine.Record);
        Assert.Equal(machine.Record, outcome.State);
        Assert.Equal(new Step.Nothing("up to date (0.1.5)"), Reconcile.Next(machine.Seen(P, X, N, X)));
    }

    public static TheoryData<string, string> Failures() => new()
    {
        { "says nothing", "gave no proof within 20 s" },
        { "never answers the read", "gave no proof within 20 s" },
        { "serves one read too late", "gave no proof within 20 s" },
        { "is up but not serving", "was not serving within 20 s (its stores are not open)" },
        { "exits at start", "exited before it proved itself" },
        { "cannot be started", "could not be started" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void Without_a_proof_the_previous_version_is_started_again_at_once_and_the_failed_proof_counted(string failure, string why)
    {
        var old = machine.Run(P, N);
        machine.ProofOf["0.1.5"] = failure switch
        {
            "never answers the read" => _ => new TaskCompletionSource<Proof?>().Task,
            "serves one read too late" => After(HostSwitcher.ProofWithin),
            "is up but not serving" => After(Second, new(true, false, true, true, [])),
            _ => _ => Task.FromResult<Proof?>(null),
        };
        if (failure == "exits at start") { machine.ExitsAtStart.Add("0.1.5"); }
        if (failure == "cannot be started") { machine.CannotStart.Add("0.1.5"); }

        var outcome = Switch(old);

        Assert.Equal(SwitchResult.Returned, outcome.Result);
        Assert.Equal($"could not switch to 0.1.5: its host {why}. Still on 0.1.4, which was started again (failed proof 1 of 3)", outcome.Said);
        // The version that worked is serving again, at the 20th second at the latest, and before the count is written.
        Assert.Equal(N, Assert.Single(machine.AliveNow).Version);
        var waited = failure is "exits at start" or "cannot be started" ? TimeSpan.Zero : HostSwitcher.ProofWithin;
        Assert.Equal(HostSwitcher.HandOver + waited, machine.At("start 0.1.4"));
        Assert.Equal(waited, outcome.HostAway);
        Assert.Equal("write", machine.Effects.Last());
        // The record still says current, the release stays named as pending, and the count is what the planner reads.
        Assert.Equal((N, Old, X, 1), (machine.Record.Current, machine.Record.Previous, machine.Record.Pending, machine.Record.FailedProofsOf("0.1.5", machine.Time.GetUtcNow())));
        // It is tried again a minute after (#8403 C1), not on the very next look.
        Assert.Equal(machine.Time.GetUtcNow() + InstallState.FailedProofBackoff[0], Assert.IsType<Step.Nothing>(Reconcile.Next(machine.Seen(P, X, N, X))).LookAgainAt);
        machine.Time.Advance(InstallState.FailedProofBackoff[0]);
        Assert.Equal(new Step.Switch(P, X, Assert.Single(machine.AliveNow).Seen), Reconcile.Next(machine.Seen(P, X, N, X)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_proof_never_starts_a_halted_version_again(bool halted)
    {
        var old = machine.Run(P, N);
        machine.CannotStart.Add("0.1.5");
        if (halted) { machine.Halts.Add(new("0.1.4", "pulled", null)); }

        var outcome = Switch(old);

        Assert.Equal(halted ? SwitchResult.Unfinished : SwitchResult.Returned, outcome.Result);
        Assert.Equal(halted ? "could not switch to 0.1.5: its host could not be started. 0.1.4 is halted, so it was not started again; "
                + "the next look plans what runs (failed proof 1 of 3)"
            : "could not switch to 0.1.5: its host could not be started. Still on 0.1.4, which was started again (failed proof 1 of 3)", outcome.Said);
        Assert.Equal(halted ? 0 : 1, machine.AliveNow.Count());
        Assert.Equal(1, machine.Record.FailedProofsOf("0.1.5", machine.Time.GetUtcNow()));
    }

    // #8889: the halts are the ones the look that planned the switch saw, handed from its Observed to RunAsync, so no
    // caller can build a switcher that leaves them out and starts a halted version again after a failed proof. A halt
    // that has ended by then does not stop it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_halts_the_planner_saw_are_the_ones_the_switch_it_planned_keeps(bool ended)
    {
        machine.Run(P, N);
        machine.CannotStart.Add("0.1.5");
        var seen = machine.Seen(P, X, N, X) with { Halted = [new("0.1.4", "pulled", ended ? machine.Time.GetUtcNow().AddSeconds(-1) : null)] };
        var step = Assert.IsType<Step.Switch>(Reconcile.Next(seen));

        var outcome = machine.Pump(machine.Switcher().RunAsync(P, machine.Record, step.To, step.Old, seen.Halted));

        Assert.Equal(ended ? SwitchResult.Returned : SwitchResult.Unfinished, outcome.Result);
        Assert.Equal(ended ? 1 : 0, machine.AliveNow.Count());
    }

    // #8889 review: the list handed in can be a mutable one; a halt dropped from it while the proof is awaited still
    // keeps the halted version from being started again.
    [Fact]
    public void A_halt_dropped_from_the_callers_list_during_the_proof_still_holds()
    {
        var old = machine.Run(P, N);
        machine.Halts.Add(new("0.1.4", "pulled", null));
        machine.ProofOf["0.1.5"] = _ => { machine.Halts.Clear(); return Task.FromResult<Proof?>(null); };

        var outcome = Switch(old);

        Assert.Equal(SwitchResult.Unfinished, outcome.Result);
        Assert.Empty(machine.AliveNow);
    }

    [Fact]
    public void A_relay_that_is_not_connected_and_sessions_not_taken_back_are_said_and_do_not_fail_the_proof()
    {
        var old = machine.Run(P, N);
        machine.ProofOf["0.1.5"] = After(Second, new(true, true, true, RelayConnected: false, ["session 7f3a"]));
        var outcome = Switch(old);
        Assert.Equal(SwitchResult.Switched, outcome.Result);
        Assert.Equal("updated to 0.1.5; the relay is not connected yet; not re-attached: session 7f3a", outcome.Said);
        Assert.Equal(X, machine.Record.Current);
    }

    [Fact]
    public void Nothing_the_hosts_do_makes_the_sequence_wait_past_three_and_twenty_seconds()
    {
        var old = machine.Run(P, N);
        machine.OnAsk = (_, _) => new TaskCompletionSource().Task;
        machine.ProofOf["0.1.5"] = _ => new TaskCompletionSource<Proof?>().Task;
        var outcome = Switch(old);   // Pump fails the test if the sequence is waiting on anything but the clock
        Assert.Equal(SwitchResult.Returned, outcome.Result);
        Assert.Equal(HostSwitcher.HandOver + HostSwitcher.ProofWithin, machine.Elapsed);
    }

    [Fact]
    public void A_record_that_cannot_be_written_stops_the_switch_before_any_host_is_touched()
    {
        var old = machine.Run(P, N);
        machine.RecordCannotBeWritten = true;
        var outcome = Switch(old);
        Assert.Equal((SwitchResult.Unfinished, TimeSpan.Zero), (outcome.Result, machine.Elapsed));
        Assert.Empty(machine.Journal);
        Assert.Equal(old, Assert.Single(machine.AliveNow).Seen);
    }
}
