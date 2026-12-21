using AgentBridge.Local.Updates;
using Xunit;
using static AgentBridge.Local.Tests.ReconcileTests;

namespace AgentBridge.Local.Tests;

// The join between the switch and the planner (#8403, #8406): the machine dies just after any single
// effect of a switch, and from nothing but the record and the processes then running, Reconcile.Next names the step
// that goes on. No file says how far the switch got; update-txn.json and its seven companions existed to say exactly
// that, and each was a place a machine could be left waiting.
public sealed class HostSwitcherCrashTests
{
    const string P = "default";
    readonly FakeHostProcesses machine = new(new(N, Old));

    // The effect the machine dies after, what then runs for the profile ("none", "old", "new" or "previous"), and how
    // many failed proofs the record holds.
    public static TheoryData<bool, string, string, int> Points() => new()
    {
        // The release serves: every stop is on the way to "updated".
        { true, "write:1", "old", 0 },      // pending is written; nothing else has happened
        { true, "ask:1", "old", 0 },        // the old host was asked and still runs
        { true, "end:1", "none", 0 },       // the old host is gone and nothing is started
        { true, "start:1", "new", 0 },      // the new host runs, unproven
        { true, "proof:1", "new", 0 },      // it proved itself; the record does not say so yet
        { true, "write:2", "new", 0 },      // committed
        // The release never serves: every stop is on the way to "still on previous, counted".
        { false, "end:2", "none", 0 },      // the unproven host was ended; previous is not started yet
        { false, "start:2", "previous", 0 }, // previous runs again; the failed proof is not counted yet
        { false, "write:2", "previous", 1 }, // counted
    };

    [Theory]
    [MemberData(nameof(Points))]
    public void A_crash_after_any_single_step_leaves_a_record_and_processes_from_which_the_planner_names_the_next_step(
        bool serves, string after, string running, int counted)
    {
        var old = machine.Run(P, N);
        if (!serves) { machine.ProofOf["0.1.5"] = _ => Task.FromResult<Proof?>(null); }
        machine.CrashAfter = after;

        var first = Assert.IsType<Step.Switch>(Reconcile.Next(machine.Seen(P, X, N, X)));
        var run = machine.Switcher().RunAsync(P, machine.Record, first.To, first.Old, machine.Halts);
        if (after == "write:2") { machine.Pump(run); } else { Assert.Throws<FakeHostProcesses.Crashed>(() => machine.Pump(run)); }
        machine.PowerBackOn();

        // What is there to be seen: never two hosts, and exactly the one this point leaves.
        var host = machine.AliveNow.SingleOrDefault();
        Assert.Equal(running, host is null ? "none" : host.Seen == old ? "old" : host.Version == X ? "new" : "previous");
        Assert.Equal(counted, machine.Record.FailedProofsOf("0.1.5", machine.Time.GetUtcNow()));
        Assert.Equal(after == "write:2" && serves ? null : X, machine.Record.Pending);

        // The planner's answer, from that alone.
        var next = Reconcile.Next(machine.Seen(P, X, N, X));
        if (counted > 0 && !serves)
        {
            // A counted failure is tried again after the backoff (#8403 C1).
            Assert.Equal(Assert.Single(machine.Record.FailedProofs).LastAt + InstallState.FailedProofBackoff[0], Assert.IsType<Step.Nothing>(next).LookAgainAt);
        }
        else
        {
            Step expected = serves && after == "write:2" ? new Step.Nothing("up to date (0.1.5)") : new Step.Switch(P, X, host?.Seen);
            Assert.Equal(expected, next);
        }

        // And carrying the planner's steps out settles: on the release when it serves, and when it does not, on the
        // previous version with the release held after its third counted failure. The crash itself cost nothing.
        var steps = 0;
        for (; ; next = Reconcile.Next(machine.Seen(P, X, N, X)))
        {
            if (next is Step.Nothing { LookAgainAt: { } at } && machine.Record.FailedProofsOf("0.1.5", machine.Time.GetUtcNow()) < InstallState.FailedProofLimit)
            {
                machine.Time.Advance(at - machine.Time.GetUtcNow());
                continue;
            }
            if (next is not Step.Switch go) { break; }
            Assert.True(++steps <= InstallState.FailedProofLimit + 1, "the planner keeps asking for the same switch");
            machine.Pump(machine.Switcher().RunAsync(P, machine.Record, go.To, go.Old, machine.Halts));
            Assert.Single(machine.AliveNow);
        }
        var settled = Assert.IsType<Step.Nothing>(next);
        var serving = Assert.Single(machine.AliveNow);
        if (serves)
        {
            Assert.Equal(("up to date (0.1.5)", X, N, X), (settled.Why, serving.Version, machine.Record.Previous, machine.Record.Current));
            Assert.Null(machine.Record.Pending);
        }
        else
        {
            Assert.Equal((N, N, X, 3), (serving.Version, machine.Record.Current, machine.Record.Pending, machine.Record.FailedProofsOf("0.1.5", machine.Time.GetUtcNow())));
            Assert.Equal(machine.Time.GetUtcNow() + InstallState.FailedProofExpiry, settled.LookAgainAt);
        }
    }

    [Fact]
    public void A_crash_that_loses_the_record_as_well_is_rebuilt_from_the_folders_and_the_host_that_runs()
    {
        var old = machine.Run(P, N);
        machine.CrashAfter = "start:1";
        Assert.Throws<FakeHostProcesses.Crashed>(() => machine.Pump(machine.Switcher().RunAsync(P, machine.Record, X, old, machine.Halts)));
        machine.PowerBackOn();
        var onTrial = Assert.Single(machine.AliveNow).Seen;

        // state.json is gone; what Adopt would make of the folders with a host running from the newer one.
        var adoptable = new InstallState(X, N);
        var seen = machine.Seen(P, X, N, X) with { Read = StateRead.Missing, State = null, Adoptable = adoptable };
        Assert.Equal(new Step.RebuildState(adoptable), Reconcile.Next(seen));
        machine.Record = adoptable with { Generation = 1 };
        Assert.Equal(new Step.Nothing("up to date (0.1.5)"), Reconcile.Next(machine.Seen(P, X, N, X)));
        Assert.Equal(onTrial, Assert.Single(machine.AliveNow).Seen);
    }
}
