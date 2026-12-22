using AgentBridge.Local.Updates;
using Xunit;
using static AgentBridge.Local.Tests.ReconcileTests;

namespace AgentBridge.Local.Tests;

// What the planner's next look makes of a switch that did not simply succeed: one that failed its proof, one whose
// old host would not go, one an earlier run left half done, and a host being put back on the version the record names.
public sealed class HostSwitcherFollowUpTests
{
    const string P = "default";
    readonly FakeHostProcesses machine = new(new(N, Old));

    SwitchOutcome Switch(HostSeen? old, VersionRef? to = null) => machine.Pump(machine.Switcher().RunAsync(P, machine.Record, to ?? X, old, machine.Halts));

    [Theory]
    [InlineData(false, true, true, "its pipe does not answer")]
    [InlineData(true, false, true, "its stores are not open")]
    [InlineData(true, true, false, "its sessions are not re-attached")]
    public void Each_thing_the_host_itself_controls_is_needed_for_the_proof(bool pipe, bool stores, bool reattached, string missing)
    {
        var old = machine.Run(P, N);
        machine.ProofOf["0.1.5"] = _ => Task.FromResult<Proof?>(new(pipe, stores, reattached, RelayConnected: true, []));
        var outcome = Switch(old);
        Assert.Equal(SwitchResult.Returned, outcome.Result);
        Assert.Contains($"was not serving within 20 s ({missing})", outcome.Said);
    }

    [Fact]
    public void The_third_failed_proof_leaves_the_release_held_by_the_planner_and_the_machine_serving_on_the_previous_version()
    {
        machine.Run(P, N);
        machine.ProofOf["0.1.5"] = _ => Task.FromResult<Proof?>(null);
        for (var failed = 1; failed <= InstallState.FailedProofLimit; failed++)
        {
            if (failed > 1) { machine.Time.Advance(InstallState.FailedProofBackoff[failed - 2]); }
            var step = Assert.IsType<Step.Switch>(Reconcile.Next(machine.Seen(P, X, N, X)));
            Assert.EndsWith($"(failed proof {failed} of 3)", Switch(step.Old, step.To).Said);
        }
        var held = Assert.IsType<Step.Nothing>(Reconcile.Next(machine.Seen(P, X, N, X)));
        Assert.Equal(machine.Time.GetUtcNow() + InstallState.FailedProofExpiry, held.LookAgainAt);
        Assert.Equal(N, Assert.Single(machine.AliveNow).Version);
        // A newer release going on trial ends that hold, in the same write that names it pending.
        machine.Time.Advance(TimeSpan.FromMinutes(5));
        var newer = Assert.IsType<Step.Switch>(Reconcile.Next(machine.Seen(P, Y, N, X, Y)));
        Assert.Equal(SwitchResult.Switched, Switch(newer.Old, newer.To).Result);
        Assert.Empty(machine.Record.FailedProofs);
    }

    [Fact]
    public void An_old_host_that_cannot_be_ended_is_said_and_nothing_is_started_over_it_or_counted()
    {
        var old = machine.Run(P, N);
        machine.Processes[0].CannotBeEnded = true;
        var outcome = Switch(old);
        Assert.Equal(SwitchResult.Unfinished, outcome.Result);
        Assert.Contains($"(pid {old.Pid}) could not be ended", outcome.Said);
        Assert.DoesNotContain(machine.Effects, e => e.StartsWith("start"));
        Assert.Empty(machine.Record.FailedProofs);
        // Not a refusal to remember: the planner asks for the same switch on the next look.
        Assert.Equal(new Step.Switch(P, X, old), Reconcile.Next(machine.Seen(P, X, N, X)));
    }

    [Fact]
    public void A_host_already_running_from_the_pending_folder_only_has_its_proof_read()
    {
        machine.Record = machine.Record with { Pending = X };
        var onTrial = machine.Run(P, X);
        var outcome = Switch(onTrial);
        Assert.Equal((SwitchResult.Switched, (TimeSpan?)null), (outcome.Result, outcome.HostAway));
        Assert.Equal(["write", "proof 0.1.5", "write"], machine.Effects);
        Assert.Equal((X, N), (machine.Record.Current, machine.Record.Previous));
    }

    [Fact]
    public void A_host_put_back_on_current_that_does_not_serve_falls_back_to_previous_and_the_record_does_not_move()
    {
        var stale = machine.Run(P, Old);
        Assert.Equal("default's host is on 0.1.4", Switch(stale, N).Said);
        Assert.Equal(new InstallState(N, Old, null, 2, []), machine.Record);

        machine.ProofOf["0.1.4"] = _ => Task.FromResult<Proof?>(null);
        var outcome = Switch(Assert.Single(machine.AliveNow).Seen, N);
        Assert.Equal(SwitchResult.Returned, outcome.Result);
        Assert.Equal(Old, Assert.Single(machine.AliveNow).Version);
        Assert.Equal((N, Old, (VersionRef?)null, 1), (machine.Record.Current, machine.Record.Previous, machine.Record.Pending, machine.Record.FailedProofsOf("0.1.4", machine.Time.GetUtcNow())));
    }

    [Fact]
    public void The_commit_moves_the_pointer_after_the_record_and_a_crash_between_them_is_repaired_on_the_next_look()
    {
        machine.PointerFollows = true;
        machine.Pointer = N;
        Assert.Equal("updated to 0.1.5", Switch(machine.Run(P, N)).Said);
        Assert.Equal(["write", "ask 100", "end 100", "start 0.1.5", "proof 0.1.5", "write", "pointer"], machine.Effects);
        Assert.Equal((X, X), (machine.Record.Current, machine.Pointer));
        Assert.Equal(new Step.Nothing("up to date (0.1.5)"), Reconcile.Next(machine.Seen(P, X, N, X)));

        // The power goes between the two writes: the record says 0.1.6, the pointer still 0.1.5.
        machine.CrashAfter = "write:4";
        machine.Pump(machine.Switcher().RunAsync(P, machine.Record, Y, Assert.Single(machine.AliveNow).Seen, machine.Halts));
        machine.PowerBackOn();
        Assert.Equal((Y, X), (machine.Record.Current, machine.Pointer));
        Assert.Equal(new Step.MovePointer(Y, X), Reconcile.Next(machine.Seen(P, Y, N, X, Y)));
    }

    [Fact]
    public void A_pointer_that_cannot_be_moved_is_said_and_does_not_undo_the_switch()
    {
        (machine.PointerFollows, machine.PointerCannotMove, machine.Pointer) = (true, true, N);
        var outcome = Switch(machine.Run(P, N));
        Assert.Equal((SwitchResult.Switched, X), (outcome.Result, machine.Record.Current));
        Assert.Equal("updated to 0.1.5; active-slot.json could not be moved yet, and the next look moves it", outcome.Said);
        Assert.Equal(new Step.MovePointer(X, N), Reconcile.Next(machine.Seen(P, X, N, X)));
    }

    [Fact]
    public void A_missed_publication_and_a_second_switch_leave_the_pointer_naming_the_records_way_back()
    {
        (machine.PointerFollows, machine.PointerCannotMove, machine.Pointer) = (true, true, N);
        Switch(machine.Run(P, N));   // to 0.1.5; the pointer stays on 0.1.4
        machine.PointerCannotMove = false;
        machine.Pump(machine.Switcher().RunAsync(P, machine.Record, Y, Assert.Single(machine.AliveNow).Seen, machine.Halts));
        Assert.Equal((Y, X), (machine.Record.Current, machine.Record.Previous));
        Assert.Equal((Y, X), (machine.Pointer, machine.PointerPrevious));
        Assert.Equal(new Step.Nothing("up to date (0.1.6)"), Reconcile.Next(machine.Seen(P, Y, N, X, Y)));
    }
}
