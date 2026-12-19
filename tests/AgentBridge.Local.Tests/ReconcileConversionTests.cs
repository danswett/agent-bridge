using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

// #8413 B2: the bridge release's first passes on a machine whose update owner is not yet the supervisor. One step per
// pass, in order: store the running version's package, prepare its folder, write the record, move the hosts onto it,
// let the pointer follow, repair the entry points, and only then take over.
public sealed class ReconcileConversionTests
{
    static readonly DateTimeOffset Now = ReconcileTests.Now;
    static readonly VersionRef N = ReconcileTests.N, X = ReconcileTests.X, Old = ReconcileTests.Old;
    const string P = "default";
    static readonly InstallCensus InPlace = new(InstallLayout.InPlace, []), Slotted = new(InstallLayout.Slotted, []);
    static readonly HostSeen OnCurrentFolder = new(P, 41, 1041, null, "current"), OnN = new(P, 41, 1041, N.Version, N.Folder);

    static Observed See(InstallCensus census, VersionRef? running = null, VersionRef[]? stored = null, VersionRef[]? verified = null,
        InstallState? state = null, InstallState? adoptable = null, HostSeen[]? hosts = null, InstallState? pointer = null,
        bool entryPointsHold = false, VersionRef? offered = null) =>
        new(state is null ? StateRead.Missing : StateRead.Ok, state, adoptable, [.. (verified ?? []).Select(v => new FolderSeen(v, true))],
            [P], hosts ?? [OnCurrentFolder], offered, Now, pointer, PointerLooked: true)
        { Census = census, Running = running, Stored = stored ?? [], EntryPointsHold = entryPointsHold };

    static InstallState State(VersionRef current, VersionRef? previous = null) => new(current, previous, null, 1, []);

    [Fact]
    public void Without_a_census_or_once_converted_the_plan_is_the_ordinary_one()
    {
        var ordinary = See(InPlace, state: State(N), verified: [N, X], hosts: [OnN], pointer: State(N), offered: X);
        Assert.Equal(new Step.Switch(P, X, OnN), Reconcile.Next(ordinary with { Census = null }));
        Assert.Equal(new Step.Switch(P, X, OnN), Reconcile.Next(ordinary with { Census = new(InstallLayout.Converted, []) }));
    }

    [Fact]
    public void Nothing_installed_or_linked_slots_is_not_converted_and_says_why()
    {
        Assert.Contains("nothing is installed", ((Step.Nothing)Reconcile.Next(See(new(InstallLayout.Empty, []), running: N))).Why);
        var linked = new InstallCensus(InstallLayout.InPlace, [new("H27", "slots", "the slots folder is a link")]);
        Assert.Contains("slots", ((Step.Nothing)Reconcile.Next(See(linked, running: N, stored: [N]))).Why);
    }

    [Fact]
    public void An_in_place_machine_whose_running_version_is_not_known_waits_for_it()
    {
        Assert.IsType<Step.Nothing>(Reconcile.Next(See(InPlace)));
    }

    [Fact]
    public void An_in_place_machine_stores_then_prepares_then_records_its_running_version()
    {
        Assert.Equal(new Step.Store(N), Reconcile.Next(See(InPlace, running: N)));
        Assert.Equal(new Step.Prepare(N), Reconcile.Next(See(InPlace, running: N, stored: [N])));
        var record = Assert.IsType<Step.RebuildState>(Reconcile.Next(See(InPlace, running: N, stored: [N], verified: [Old, N])));
        Assert.Equal((N, Old, (VersionRef?)null), (record.State.Current, record.State.Previous, record.State.Pending));
    }

    [Fact]
    public void A_slotted_machine_stores_its_adopted_version_before_its_record_is_rebuilt()
    {
        var adopted = State(N, Old);
        Assert.Equal(new Step.Store(N), Reconcile.Next(See(Slotted, running: X, adoptable: adopted, verified: [Old, N])));
        Assert.Equal(new Step.RebuildState(adopted), Reconcile.Next(See(Slotted, adoptable: adopted, stored: [N], verified: [Old, N])));
    }

    [Fact]
    public void The_host_moves_from_current_onto_the_record_and_no_offered_release_is_taken_first()
    {
        Assert.Equal(new Step.Switch(P, N, OnCurrentFolder),
            Reconcile.Next(See(InPlace, running: N, stored: [N], verified: [N, X], state: State(N), offered: X)));
    }

    [Fact]
    public void A_version_that_failed_its_proof_three_times_with_no_way_back_leaves_the_machine_on_todays_path()
    {
        var state = State(N);
        for (var i = 0; i < InstallState.FailedProofLimit; i++) { state = state.WithFailedProof(N.Version, Now.AddHours(-1)); }
        var held = Assert.IsType<Step.Nothing>(Reconcile.Next(See(InPlace, running: N, stored: [N], verified: [N], state: state, hosts: [])));
        Assert.Contains("today's update path", held.Why);
        Assert.NotNull(held.LookAgainAt);
    }

    [Fact]
    public void The_pointer_follows_then_the_entry_points_are_repaired_then_the_supervisor_takes_over()
    {
        var serving = See(InPlace, running: N, stored: [N], verified: [N], state: State(N), hosts: [OnN], pointer: State(X));
        Assert.Equal(new Step.MovePointer(N), Reconcile.Next(serving));
        Assert.Equal(new Step.RepairEntryPoints(), Reconcile.Next(serving with { Pointer = State(N) }));
        Assert.Equal(new Step.TakeOver(), Reconcile.Next(serving with { Pointer = State(N), EntryPointsHold = true }));
    }

    [Fact]
    public void It_never_takes_over_without_having_looked_at_the_pointer()
    {
        var unlooked = See(InPlace, running: N, stored: [N], verified: [N], state: State(N), hosts: [OnN], entryPointsHold: true) with { PointerLooked = false };
        Assert.IsType<Step.Nothing>(Reconcile.Next(unlooked));
    }
}
