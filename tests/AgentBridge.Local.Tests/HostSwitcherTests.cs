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

    SwitchOutcome Switch(HostSeen? old, VersionRef? to = null) => machine.Pump(machine.Switcher().RunAsync(P, machine.Record, to ?? X, old, machine.Verifies));

    [Fact]
    public void An_old_host_that_leaves_when_asked_is_not_ended_and_the_new_one_is_started_the_moment_it_is_gone()
    {
        var old = machine.Run(P, N);
        machine.OnAsk = (host, _) => { host.ExitsAt = machine.Time.GetUtcNow() + 0.4 * Second; return Task.CompletedTask; };
        machine.ProofOf["0.1.5"] = After(0.7 * Second);

        var outcome = Switch(old);

        Assert.Equal((SwitchResult.Switched, false), (outcome.Result, outcome.EndedByForce));
        // The folder is checked and held before the old host is asked, never while no host runs (#10811).
        Assert.Equal(["pin 0.1.5", "write", $"ask {old.Pid}", "start 0.1.5", "proof 0.1.5", "write"], machine.Effects);
        Assert.Equal(0.4 * Second, machine.At("start 0.1.5"));
        // The host was away for as long as the new one took to serve, and the sequence added nothing of its own.
        Assert.Equal(0.7 * Second, outcome.HostAway);
        Assert.Equal(1.1 * Second, machine.Elapsed);
        output.WriteLine($"happy path, fake clock: old host left {machine.At("start 0.1.5").TotalSeconds:0.0} s after the ask; "
            + $"host away {outcome.HostAway!.Value.TotalSeconds:0.0} s (budget 5 s); whole switch {machine.Elapsed.TotalSeconds:0.0} s");
    }

    [Fact]
    public void A_release_whose_folder_no_longer_verifies_is_not_switched_to_and_the_old_host_is_never_asked_to_leave()
    {
        var old = machine.Run(P, N);
        machine.FailsVerification.Add("0.1.5");
        var before = machine.Record;

        var outcome = Switch(old);

        Assert.Equal("could not switch to 0.1.5: the folder of 0.1.5 is missing or fails verification, so default's host was left as it is", outcome.Said);
        Assert.DoesNotContain(machine.Effects, e => e.StartsWith("ask") || e.StartsWith("end") || e.StartsWith("start"));
        Assert.Equal(old, Assert.Single(machine.AliveNow).Seen);
        Assert.Equal(0, machine.Record.FailedProofsOf("0.1.5", machine.Time.GetUtcNow()));
        Assert.Equal((SwitchResult.Unverified, before, before), (outcome.Result, machine.Record, outcome.State));
    }

    [Theory]
    [InlineData("the old host cannot be ended")]
    [InlineData("the switch is cancelled during the hand-over")]
    public void A_switch_that_stops_before_the_start_lets_the_pinned_folder_go(string abort)
    {
        var old = machine.Run(P, N);
        using var cancel = new CancellationTokenSource();
        if (abort.Contains("cancelled")) { machine.OnAsk = (_, _) => { cancel.Cancel(); return Task.CompletedTask; }; }
        else { machine.Processes.Single().CannotBeEnded = true; }

        var run = machine.Switcher().RunAsync(P, machine.Record, X, old, machine.Verifies, cancel.Token);
        if (abort.Contains("cancelled")) { Assert.ThrowsAny<OperationCanceledException>(() => machine.Pump(run)); }
        else { Assert.Equal(SwitchResult.Unfinished, machine.Pump(run).Result); }

        Assert.DoesNotContain("start 0.1.5", machine.Effects);
        Assert.True(Assert.Single(machine.Leases).Released);
    }

    [Fact]
    public void The_started_hosts_pinned_folder_stays_held_for_its_life()
    {
        var old = machine.Run(P, N);
        Assert.Equal(SwitchResult.Switched, Switch(old).Result);
        var lease = Assert.Single(machine.Leases);
        Assert.Equal((X, false), (lease.Version, lease.Released));
        Assert.Same(lease, Assert.Single(machine.AliveNow).Lease);
    }

    [Fact]
    public void With_hosts_that_leave_and_serve_at_once_the_sequence_itself_takes_no_time_at_all()
    {
        var old = machine.Run(P, N);
        machine.OnAsk = (host, _) => { host.ExitsAt = machine.Time.GetUtcNow(); return Task.CompletedTask; };
        var outcome = Switch(old);
        Assert.Equal((SwitchResult.Switched, (TimeSpan?)TimeSpan.Zero, TimeSpan.Zero), (outcome.Result, outcome.HostAway, machine.Elapsed));
    }

    // #8398: the switch's record is taken at the instants HostAway is timed from, so the two never disagree.
    [Fact]
    public void The_switch_measures_itself_from_the_same_instants_as_its_host_away_and_its_hand_over()
    {
        var old = machine.Run(P, N);
        machine.OnAsk = (host, _) => { host.ExitsAt = machine.Time.GetUtcNow() + 0.4 * Second; return Task.CompletedTask; };
        machine.ProofOf["0.1.5"] = After(0.7 * Second);

        var outcome = Switch(old);

        var measured = outcome.Measured!;
        Assert.Equal(("update", "supervisor", "0.1.4", "0.1.5", "slot", "switched"), (measured.Cause, measured.By, measured.From, measured.To, measured.Layout, measured.Result));
        Assert.Equal([SwitchRecord.Asked, SwitchRecord.Exited, SwitchRecord.Started, SwitchRecord.Proved], measured.Marks.Keys);
        Assert.Equal(outcome.HostAway, SwitchRecord.Summarize(measured).Away);
        Assert.Equal(0.4 * Second, SwitchRecord.Between(measured, SwitchRecord.Asked, SwitchRecord.Exited));
        Assert.StartsWith("switch: host away 0.7 s (hand-over 0.4 of 3:", SwitchRecord.Summarize(measured).Line);
    }

    // d1 = c (#10749): a host that proves itself after 19 s is inside the 20 s proof. The switch stands, and is said to be slow.
    [Fact]
    public void A_host_that_proves_itself_after_five_seconds_but_inside_twenty_stays_switched_and_is_reported_slow()
    {
        var old = machine.Run(P, N);
        machine.OnAsk = (host, _) => { host.ExitsAt = machine.Time.GetUtcNow(); return Task.CompletedTask; };
        machine.ProofOf["0.1.5"] = After(19 * Second);

        var outcome = Switch(old);

        Assert.Equal((SwitchResult.Switched, X, (TimeSpan?)(19 * Second)), (outcome.Result, machine.Record.Current, outcome.HostAway));
        Assert.Equal("updated to 0.1.5; slow: the host was away 19.0 s (over 5 s)", outcome.Said);
        Assert.True(SwitchRecord.Summarize(outcome.Measured!).Slow);
        Assert.Contains($"switch: {outcome.Said}", machine.Log);
        // Exactly 5 s is not slow: it is the target itself.
        var quick = new FakeHostProcesses(new(N, Old));
        var onN = quick.Run(P, N);
        quick.OnAsk = (host, _) => { host.ExitsAt = quick.Time.GetUtcNow(); return Task.CompletedTask; };
        quick.ProofOf["0.1.5"] = After(HostSwitcher.AwayTarget);
        Assert.Equal("updated to 0.1.5", quick.Pump(quick.Switcher().RunAsync(P, quick.Record, X, onN, quick.Verifies)).Said);
    }

    [Fact]
    public void A_failed_proof_is_measured_to_the_previous_version_started_again_and_a_switch_that_touched_no_host_is_not_measured()
    {
        var old = machine.Run(P, N);
        machine.ProofOf["0.1.5"] = _ => Task.FromResult<Proof?>(null);

        var outcome = Switch(old);

        Assert.Equal((SwitchResult.Returned, "returned"), (outcome.Result, outcome.Measured!.Result));
        Assert.Equal(outcome.HostAway, SwitchRecord.Between(outcome.Measured, SwitchRecord.Exited, SwitchRecord.Returned));
        Assert.StartsWith("switch: host away 20.0 s, failed: the version that worked was started again (hand-over 3.0 of 3:", SwitchRecord.Summarize(outcome.Measured).Line);
        machine.RecordCannotBeWritten = true;
        Assert.Null(Switch(machine.AliveNow.Single().Seen).Measured);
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
        // d1 = c (#10749): proved late but inside the 20 s, the switch stands and is said to be slow.
        Assert.StartsWith("updated to 0.1.5; slow: the host was away ", outcome.Said);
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
        Assert.Equal(new Step.Switch(P, X, Assert.Single(machine.AliveNow).Seen), Reconcile.Next(machine.Seen(P, X, N, X)));
    }

    [Fact]
    public void A_relay_that_is_not_connected_and_sessions_not_taken_back_are_said_and_do_not_fail_the_proof()
    {
        var old = machine.Run(P, N);
        machine.ProofOf["0.1.5"] = After(Second, new(true, true, true, RelayConnected: false, ["session 7f3a"]));
        var outcome = Switch(old);
        Assert.Equal(SwitchResult.Switched, outcome.Result);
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

    [Theory]
    [InlineData("the ask")]
    [InlineData("the read")]
    public void A_host_call_that_never_returns_does_not_hold_the_switch_past_its_deadline(string held)
    {
        var old = machine.Run(P, N);
        using var release = new ManualResetEventSlim();
        void Hold() { machine.Calls.Hold(); release.Wait(TimeSpan.FromSeconds(30)); }
        if (held == "the ask") { machine.OnAsk = (_, _) => { Hold(); return Task.CompletedTask; }; }
        else { machine.ProofOf["0.1.5"] = _ => { Hold(); return Task.FromResult<Proof?>(FakeHostProcesses.Serving); }; }
        try
        {
            // Off the test thread: a switch that makes the call itself would not even hand back its task.
            var outcome = machine.Pump(Task.Run(() => machine.Switcher().RunAsync(P, machine.Record, X, old, machine.Verifies)));
            Assert.Equal(HostSwitcher.HandOver, machine.At($"end {old.Pid}"));
            Assert.Equal(held == "the ask" ? SwitchResult.Switched : SwitchResult.Returned, outcome.Result);
            if (held == "the read") { Assert.Equal(HostSwitcher.HandOver + HostSwitcher.ProofWithin, machine.At("start 0.1.4")); }
        }
        finally { release.Set(); }
    }

    [Fact]
    public void A_previous_version_that_exits_as_soon_as_it_is_started_again_is_unfinished_not_returned()
    {
        var old = machine.Run(P, N);
        machine.ExitsAtStart.UnionWith(["0.1.5", "0.1.4"]);
        var outcome = Switch(old);
        Assert.Equal(SwitchResult.Unfinished, outcome.Result);
        Assert.Equal("could not switch to 0.1.5: its host exited before it proved itself. 0.1.4 was started again but exited at once; "
            + "the next look starts it (failed proof 1 of 3)", outcome.Said);
        Assert.Empty(machine.AliveNow);
        // Nothing came back, so the measurement has no end: no host is not a host back.
        Assert.Equal(("unfinished", false), (outcome.Measured!.Result, outcome.Measured.Has(SwitchRecord.Returned)));
    }

    [Fact]
    public void A_host_that_exits_while_its_serving_proof_is_read_has_not_proved_itself()
    {
        var old = machine.Run(P, N);
        machine.ProofOf["0.1.5"] = _ =>
        {
            machine.Processes.Single(p => p.Version.Version == "0.1.5").Ended = true;
            return Task.FromResult<Proof?>(FakeHostProcesses.Serving);
        };
        var outcome = Switch(old);
        Assert.Equal(SwitchResult.Returned, outcome.Result);
        Assert.StartsWith("could not switch to 0.1.5: its host exited before it proved itself. Still on 0.1.4", outcome.Said);
        Assert.Equal(N, machine.Record.Current);
        Assert.Equal("0.1.4", Assert.Single(machine.AliveNow).Version.Version);
    }

    [Fact]
    public void A_failed_proof_whose_previous_version_cannot_be_started_again_is_unfinished_not_returned()
    {
        var old = machine.Run(P, N);
        machine.ExitsAtStart.Add("0.1.5");
        machine.CannotStart.Add("0.1.4");
        var outcome = Switch(old);
        Assert.Equal(SwitchResult.Unfinished, outcome.Result);
        Assert.Equal("could not switch to 0.1.5: its host exited before it proved itself. 0.1.4 could not be started again either; "
            + "the next look starts it (failed proof 1 of 3)", outcome.Said);
        Assert.Empty(machine.AliveNow);
        Assert.Equal(1, machine.Record.FailedProofsOf("0.1.5", machine.Time.GetUtcNow()));
    }

    [Fact]
    public void A_failed_proof_that_cannot_be_counted_is_unfinished_and_leaves_the_record_as_it_was()
    {
        var old = machine.Run(P, N);
        machine.ProofOf["0.1.5"] = _ => { machine.RecordCannotBeWritten = true; return Task.FromResult<Proof?>(null); };
        var outcome = Switch(old);
        Assert.Equal(SwitchResult.Unfinished, outcome.Result);
        Assert.EndsWith("the failed proof could not be counted, so the next look tries again", outcome.Said);
        Assert.Equal(N, Assert.Single(machine.AliveNow).Version);
        Assert.Equal(0, outcome.State.FailedProofsOf("0.1.5", machine.Time.GetUtcNow()));
        Assert.Equal(machine.Record, outcome.State);
    }

    [Fact]
    public void A_record_that_cannot_be_written_stops_the_switch_before_any_host_is_touched()
    {
        var old = machine.Run(P, N);
        machine.RecordCannotBeWritten = true;
        var outcome = Switch(old);
        Assert.Equal((SwitchResult.Unfinished, TimeSpan.Zero), (outcome.Result, machine.Elapsed));
        // The folder was pinned first, and let go when the write failed.
        Assert.Equal(["pin 0.1.5"], machine.Effects);
        Assert.True(Assert.Single(machine.Leases).Released);
        Assert.Equal(old, Assert.Single(machine.AliveNow).Seen);
    }

    [Fact]
    public void A_repair_to_current_cut_short_after_the_start_leaves_its_proof_owed_to_the_next_look()
    {
        machine.Record = new InstallState(X, N, null, 1, []);
        var old = machine.Run(P, N);
        machine.CrashAfter = "start:1";
        Assert.Throws<FakeHostProcesses.Crashed>(() => Switch(old));
        machine.PowerBackOn();

        var onX = Assert.Single(machine.AliveNow).Seen;
        Assert.Equal(new Step.Switch(P, X, onX), Reconcile.Next(machine.Seen(P, null, N, X)));
        var outcome = Switch(onX);
        Assert.Equal((SwitchResult.Switched, "default's host is on 0.1.5"), (outcome.Result, outcome.Said));
        Assert.Equal(new Step.Nothing("up to date (0.1.5)"), Reconcile.Next(machine.Seen(P, null, N, X)));
    }

    [Fact]
    public void An_old_host_that_leaves_while_the_ask_is_still_being_made_is_gone_from_that_moment()
    {
        var old = machine.Run(P, N);
        using var release = new ManualResetEventSlim();
        machine.OnAsk = (host, _) => { host.ExitsAt = machine.Time.GetUtcNow() + 0.4 * Second; machine.Calls.Hold(); release.Wait(TimeSpan.FromSeconds(30)); return Task.CompletedTask; };
        machine.ProofOf["0.1.5"] = After(0.7 * Second);
        try
        {
            var outcome = machine.Pump(Task.Run(() => machine.Switcher().RunAsync(P, machine.Record, X, old, machine.Verifies)));
            Assert.Equal(0.4 * Second, machine.At("start 0.1.5"));
            Assert.Equal((SwitchResult.Switched, false, (TimeSpan?)(0.7 * Second)), (outcome.Result, outcome.EndedByForce, outcome.HostAway));
        }
        finally { release.Set(); }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void A_wall_clock_set_back_or_forward_moves_neither_the_three_nor_the_twenty_seconds(int hours)
    {
        var old = machine.Run(P, N);
        var step = TimeSpan.FromHours(hours);
        machine.OnAsk = (_, _) => { machine.Time.Step(step); return Task.CompletedTask; };
        var read = 0;
        machine.ProofOf["0.1.5"] = _ => { if (read++ == 0) { machine.Time.Step(step); } return Task.FromResult<Proof?>(null); };

        var outcome = Switch(old);

        Assert.Equal(HostSwitcher.HandOver, machine.At($"end {old.Pid}"));
        Assert.Equal(HostSwitcher.HandOver + HostSwitcher.ProofWithin, machine.At("start 0.1.4"));
        Assert.Equal((SwitchResult.Returned, (TimeSpan?)HostSwitcher.ProofWithin), (outcome.Result, outcome.HostAway));
    }

    [Fact]
    public void A_failed_repair_never_falls_back_to_a_previous_version_that_fails_verification()
    {
        machine.Record = new InstallState(X, N, null, 1, []);
        machine.FailsVerification.Add("0.1.4");
        var old = machine.Run(P, N);
        machine.ProofOf["0.1.5"] = _ => Task.FromResult<Proof?>(null);
        Assert.Equal(new Step.Switch(P, X, old), Reconcile.Next(machine.Seen(P, null, N, X)));

        Switch(old);

        Assert.DoesNotContain("start 0.1.4", machine.Effects);
        Assert.Equal(2, machine.Effects.Count(e => e == "start 0.1.5"));
        Assert.Equal(X, Assert.Single(machine.AliveNow).Version);
    }

    [Theory]
    [InlineData("blocks")]
    [InlineData("throws")]
    public void An_ask_whose_cancellation_blocks_or_throws_neither_holds_nor_ends_the_switch(string callback)
    {
        var old = machine.Run(P, N);
        using var release = new ManualResetEventSlim();
        machine.OnAsk = (_, ct) =>
        {
            ct.Register(() => { if (callback == "throws") { throw new InvalidOperationException("the ask's callback"); } release.Wait(TimeSpan.FromSeconds(10)); });
            return new TaskCompletionSource().Task;
        };
        var took = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var outcome = Switch(old);
            Assert.True(took.Elapsed < TimeSpan.FromSeconds(5), $"the switch waited {took.Elapsed} for the ask's cancellation");
            Assert.Equal((SwitchResult.Switched, true, HostSwitcher.HandOver), (outcome.Result, outcome.EndedByForce, machine.At($"end {old.Pid}")));
        }
        finally { release.Set(); }
    }

    [Fact]
    public void A_repair_of_one_profile_does_not_clear_the_proof_another_still_owes()
    {
        const string Q = "second";
        machine.Record = new InstallState(X, N, null, 1, []);
        var first = machine.Run(P, N);
        var second = machine.Run(Q, N);
        machine.CrashAfter = "start:1";
        Assert.Throws<FakeHostProcesses.Crashed>(() => machine.Pump(machine.Switcher().RunAsync(Q, machine.Record, X, second, machine.Verifies)));
        machine.PowerBackOn();
        Assert.Equal(new Step.Switch(P, X, first), Reconcile.Next(machine.Seen(P, null, N, X) with { Profiles = [P, Q] }));

        Assert.Equal(SwitchResult.Switched, Switch(first).Result);

        var onX = machine.AliveNow.Single(p => p.Seen.Profile == Q).Seen;
        Assert.Equal(new Step.Switch(Q, X, onX), Reconcile.Next(machine.Seen(P, null, N, X) with { Profiles = [P, Q] }));
    }

    [Fact]
    public void A_host_owing_its_proof_on_a_held_current_with_nothing_to_return_to_is_not_up_to_date()
    {
        var now = machine.Time.GetUtcNow();
        machine.Record = new InstallState(X, null, null, 1, [new FailedProof("0.1.5", InstallState.FailedProofLimit, now)], [P]);
        machine.Run(P, X);
        var step = Assert.IsType<Step.Nothing>(Reconcile.Next(machine.Seen(P, null, X)));
        Assert.Equal(now + InstallState.FailedProofExpiry, step.LookAgainAt);
        Assert.StartsWith("default's host runs 0.1.5 but has not proved itself", step.Why);
    }
}