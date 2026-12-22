using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

public sealed class ReconcileTests
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    internal static readonly VersionRef N = Ref("0.1.4", 'a'), X = Ref("0.1.5", 'b'), Y = Ref("0.1.6", 'c'), Old = Ref("0.1.3", 'd');
    const string P = "default", Q = "second";

    internal static VersionRef Ref(string version, char fill) => new(version, $"slots/{version}-{new string(fill, 64)}", new string(fill, 64));
    static HostSeen On(VersionRef? version, string profile = P, int pid = 41) => new(profile, pid, 1000 + pid, version?.Version, version?.Folder ?? "current");
    static InstallState State(VersionRef current, VersionRef? previous = null, VersionRef? pending = null) => new(current, previous, pending, 5, []);
    static InstallState Failed(InstallState state, VersionRef version, int times, DateTimeOffset? at = null)
    {
        for (var i = 0; i < times; i++) { state = state.WithFailedProof(version.Version, at ?? Now.AddHours(-1)); }
        return state;
    }

    // An observation in which everything named verifies and one profile's host runs, unless the row says otherwise.
    static Observed See(InstallState? state, HostSeen?[]? hosts = null, VersionRef? offered = null, VersionRef[]? broken = null,
        VersionRef[]? alsoVerified = null, string[]? profiles = null, InstallState? adoptable = null, StateRead read = StateRead.Ok)
    {
        var named = new[] { state?.Current, state?.Previous, state?.Pending, offered }.OfType<VersionRef>().Concat(alsoVerified ?? []).Distinct();
        return new(state is null && read == StateRead.Ok ? StateRead.Missing : read, state, adoptable,
            [.. named.Select(v => new FolderSeen(v, broken?.Contains(v) != true))],
            profiles ?? [P], [.. (hosts ?? [On(state?.Current)]).OfType<HostSeen>()], offered, Now);
    }

    static readonly HostSeen HostOnN = On(N), HostOnX = On(X), HostOnCurrentFolder = On(null);

    // One row per kind of state the audit found a machine left in for ever or until someone acted, and the step that
    // leaves it. `because` names the rows of the Dec 18 audit, as the child issues of #8397 cite them.
    public static TheoryData<string, Observed, Step> Table() => new()
    {
        { "rows 16, 24: a damaged record or pointer is rebuilt first, from what can be adopted",
            See(null, read: StateRead.Damaged, adoptable: State(N), hosts: [HostOnN]), new Step.RebuildState(State(N)) },
        { "row 24: a missing record is rebuilt even while a newer release is offered",
            See(null, adoptable: State(N), offered: X, hosts: [HostOnN]), new Step.RebuildState(State(N)) },
        { "rows 1-10: a host left on the older release after the record moved is moved",
            See(State(X, N), hosts: [HostOnN]), new Step.Switch(P, X, HostOnN) },
        { "rows 2, 6: it is moved again however often moving it has failed before",
            See(Failed(State(X, N), X, 2), hosts: [HostOnN]), new Step.Switch(P, X, HostOnN) },
        { "rows 9, 11: a host running from current\\ on a converted machine is moved onto the record's version",
            See(State(X, N), hosts: [HostOnCurrentFolder]), new Step.Switch(P, X, HostOnCurrentFolder) },
        { "rows 15, 52: a pending version with the old host still serving is a switch to finish, not an update under way",
            See(State(N, Old, X), hosts: [HostOnN]), new Step.Switch(P, X, HostOnN) },
        { "rows 4, 39, 52: a pending version with no host at all (a power cut mid-switch) goes forward",
            See(State(N, Old, X), hosts: []), new Step.Switch(P, X, null) },
        { "row 35: a host already running from pending and never committed has its proof read",
            See(State(N, Old, X), hosts: [HostOnX]), new Step.Switch(P, X, HostOnX) },
        { "rows 13, 14, 23: a current folder that no longer verifies is left for the previous version",
            See(State(X, N), broken: [X]), new Step.ReturnToPrevious("the folder of 0.1.5 is missing or fails verification") },
        { "rows 13, 24: with no previous version to return to, the current folder is repaired where it stands",
            See(State(X), broken: [X]), new Step.Prepare(X) },
        { "row 25: a previous version that does not verify either is not returned to",
            See(State(X, N), broken: [X, N]), new Step.Prepare(X) },
        { "rows 34, 36: a current version that failed its proof three times is left for the previous one",
            See(Failed(State(X, N), X, 3), hosts: [HostOnN]), new Step.ReturnToPrevious("0.1.5 failed its proof 3 times on this machine") },
        { "row 34: a host that is not running is started, on trial, however often it crashed",
            See(Failed(State(X, N), X, 2), hosts: []), new Step.Switch(P, X, null) },
        { "row 34: with no previous version, a thrice-failed current is still started: it is all there is",
            See(Failed(State(X), X, 3), hosts: []), new Step.StartHost(P, X) },
        { "row 61: an offered release not yet prepared is prepared",
            See(State(N, Old), offered: X, broken: [X]), new Step.Prepare(X) },
        { "rows 5, 40, 54: a prepared release is switched to at once; nothing about sessions is asked",
            See(State(N, Old), offered: X), new Step.Switch(P, X, HostOnN) },
        { "rows 44, 56: a host that is down is started before a release that still has to be prepared",
            See(State(N, Old), offered: X, broken: [X], hosts: []), new Step.Switch(P, N, null) },
        { "row 68: a newer release offered while an older one is on trial is prepared, and is then the target",
            See(State(N, Old, X), offered: Y, broken: [Y]), new Step.Prepare(Y) },
        { "row 13: a pending version whose folder was swept is prepared again",
            See(State(N, Old, X), broken: [X]), new Step.Prepare(X) },
        { "row 6: one or two failed proofs hold nothing",
            See(Failed(State(N, Old, X), X, 2), offered: X), new Step.Switch(P, X, HostOnN) },
        { "rows 6, 61: the hold of three failed proofs ends by itself 24 h after the last",
            See(Failed(State(N, Old, X), X, 3, Now - InstallState.FailedProofExpiry), offered: X), new Step.Switch(P, X, HostOnN) },
        { "row 6: the hold ends at once when a newer release is prepared, and that one is switched to",
            See(Failed(State(N, Old, X), X, 3), offered: Y), new Step.Switch(P, Y, HostOnN) },
        { "row 6: a newer release not yet prepared is prepared while the older one is held",
            See(Failed(State(N, Old, X), X, 3), offered: Y, broken: [Y]), new Step.Prepare(Y) },
        { "row 61: a newer folder that is not offered does not lift the hold: the held release is not tried on every look",
            See(Failed(State(N, Old, X), X, 3), offered: X, alsoVerified: [Y]),
            new Step.Nothing("0.1.5 failed its proof 3 times on this machine, so it stays on 0.1.4, which works; 0.1.5 is tried again after 2026-12-19 11:00:00Z or when a newer release is prepared", Now.AddHours(23)) },
        { "row 71: failed proofs dated in the future (a clock set back) hold nothing",
            See(Failed(State(N, Old, X), X, 3, Now.AddHours(2)), offered: X), new Step.Switch(P, X, HostOnN) },
        { "row 46: the second profile's host is moved once the first has proved the release",
            See(State(X, N), profiles: [P, Q], hosts: [HostOnX, On(N, Q, 77)]), new Step.Switch(Q, X, On(N, Q, 77)) },
        { "row 59: a profile whose host is gone is started while another serves",
            See(State(X, N), profiles: [P, Q], hosts: [HostOnX]), new Step.Switch(Q, X, null) },
        { "row 21: an offered release older than current is never switched to",
            See(State(X, N), offered: N), new Step.Nothing("up to date (0.1.5)") },
        { "row 15: a pending version older than current holds nothing and asks for nothing",
            See(State(X, N, Old)), new Step.Nothing("up to date (0.1.5)") },
        { "row 80: with no release known (offline) a healthy machine is up to date, not waiting",
            See(State(N, Old)), new Step.Nothing("up to date (0.1.4)") },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void Each_observed_state_calls_for_one_step(string because, Observed seen, Step step)
    {
        Assert.True(step.Equals(Reconcile.Next(seen)), $"{because}: expected {step}, got {Reconcile.Next(seen)}");
        // Nothing is remembered: asked again, the answer is the same.
        Assert.Equal(Reconcile.Next(seen), Reconcile.Next(seen));
    }

    [Fact]
    public void A_release_that_failed_three_proofs_is_named_with_the_time_it_is_tried_again_and_the_machine_stays_serving()
    {
        var state = Failed(State(N, Old, X), X, 3);
        var nothing = Assert.IsType<Step.Nothing>(Reconcile.Next(See(state, offered: X)));
        Assert.Equal(Now.AddHours(-1) + InstallState.FailedProofExpiry, nothing.LookAgainAt);
        Assert.Contains("0.1.5 failed its proof 3 times on this machine", nothing.Why);
        Assert.Contains("stays on 0.1.4", nothing.Why);
        // The hold stops only the switch to that release: a host that is down is still started on the version that works.
        Assert.Equal(new Step.Switch(P, N, null), Reconcile.Next(See(state, offered: X, hosts: [])));
        Assert.Equal(new Step.Switch(P, N, HostOnX), Reconcile.Next(See(state, offered: X, hosts: [HostOnX])));
    }

    [Fact]
    public void Every_step_that_waits_says_what_real_state_it_waits_on()
    {
        // Not converted: nothing to adopt. The converting release (#8413) is what changes this, and it is said.
        var none = Assert.IsType<Step.Nothing>(Reconcile.Next(See(null, hosts: [HostOnCurrentFolder])));
        Assert.Contains("has not been converted", none.Why);
        Assert.Null(none.LookAgainAt);
        // A record that reads as damaged is not acted on, whatever it seemed to hold.
        Assert.Equal(new Step.RebuildState(State(N)), Reconcile.Next(See(State(X, N), read: StateRead.Damaged, adoptable: State(N))));
        // A person stopped every host: the record does not move without a proof, and the reason names that.
        var stopped = Assert.IsType<Step.Nothing>(Reconcile.Next(See(State(N, Old), offered: X, profiles: [], hosts: [])));
        Assert.Contains("0.1.5 is prepared; no host is meant to be running", stopped.Why);
        // A held current with no previous and a host serving from elsewhere: left serving, with the time it ends.
        var held = Assert.IsType<Step.Nothing>(Reconcile.Next(See(Failed(State(X), X, 3), hosts: [HostOnCurrentFolder])));
        Assert.Equal(Now.AddHours(-1) + InstallState.FailedProofExpiry, held.LookAgainAt);
        // That reason must not stand in front of another profile whose host is down (found by ReconcileSettlesTests).
        Assert.Equal(new Step.StartHost(Q, X), Reconcile.Next(See(Failed(State(X), X, 3), profiles: [P, Q], hosts: [HostOnCurrentFolder])));
    }

    [Fact]
    public void Never_an_older_release_by_the_order_of_releases_and_not_of_their_text()
    {
        VersionRef beta9 = Ref("0.1.5-beta.9", 'e'), beta10 = Ref("0.1.5-beta.10", 'f');
        Assert.Equal(new Step.Switch(P, beta10, On(beta9)), Reconcile.Next(See(State(beta9), offered: beta10)));
        Assert.Equal(new Step.Nothing("up to date (0.1.5-beta.10)"), Reconcile.Next(See(State(beta10), offered: beta9)));
        Assert.Equal(new Step.Switch(P, X, On(beta10)), Reconcile.Next(See(State(beta10, null, beta9), offered: X)));
    }

    [Fact]
    public void The_pointer_follows_the_record_never_the_reverse_and_never_in_front_of_other_work()
    {
        Observed Pointing(VersionRef? at, Observed seen, VersionRef? previous = null) =>
            seen with { Pointer = at is null ? null : State(at, previous), PointerLooked = true };
        // After one switch the pointer still names what is now previous; after two, a folder no longer named at all.
        Assert.Equal(new Step.MovePointer(X, N), Reconcile.Next(Pointing(N, See(State(X, N)))));
        Assert.Equal(new Step.MovePointer(Y, X), Reconcile.Next(Pointing(N, See(State(Y, X)))));
        Assert.Equal(new Step.MovePointer(X, N), Reconcile.Next(Pointing(null, See(State(X, N)))));
        // A pointer ahead of the record is brought back to it: the record is the truth once there is one.
        Assert.Equal(new Step.MovePointer(X, N), Reconcile.Next(Pointing(Y, See(State(X, N)))));
        Assert.Equal(new Step.Nothing("up to date (0.1.5)"), Reconcile.Next(Pointing(X, See(State(X, N)), N)));
        // A publication missed and a second switch made: current agrees, the way back does not.
        Assert.Equal(new Step.MovePointer(Y, X), Reconcile.Next(Pointing(Y, See(State(Y, X)), N)));
        Assert.Equal(new Step.MovePointer(X, null), Reconcile.Next(Pointing(X, See(State(X)), N)));
        // Not looked at is not "missing".
        Assert.Equal(new Step.Nothing("up to date (0.1.5)"), Reconcile.Next(See(State(X, N))));
        // A host that is down, a switch and a rebuild all come first; a wait with an end does not hide it.
        Assert.Equal(new Step.Switch(P, X, null), Reconcile.Next(Pointing(N, See(State(X, N), hosts: []))));
        Assert.Equal(new Step.Switch(P, Y, HostOnX), Reconcile.Next(Pointing(N, See(State(X, N), hosts: [HostOnX], offered: Y))));
        Assert.Equal(new Step.RebuildState(State(N)), Reconcile.Next(Pointing(N, See(null, adoptable: State(N)))));
        Assert.Equal(new Step.MovePointer(N, Old), Reconcile.Next(Pointing(Old, See(Failed(State(N, Old, X), X, 3), offered: X))));
        // A newer offer not yet prepared (offline, say) does not hold the repair back: it rides with the Prepare. Never
        // onto a current that is itself being repaired.
        Assert.Equal(new Step.Prepare(Y, new Step.MovePointer(X, N)), Reconcile.Next(Pointing(N, See(State(X, N), offered: Y, broken: [Y]))));
        Assert.Equal(new Step.Prepare(X), Reconcile.Next(Pointing(N, See(State(X), broken: [X]))));
    }

    [Fact]
    public void Returning_to_previous_keeps_what_was_current_named_and_changes_nothing_without_a_previous()
    {
        Assert.Equal(State(N, null, X), Reconcile.Returned(State(X, N, Y)));
        Assert.Equal(State(X), Reconcile.Returned(State(X)));
    }

    // #8403 C1: a release that failed its proof once is tried again a minute after, twice five minutes after; the third
    // failure is the 24 h hold. Until then the machine stays on what works, and a host that is down is still started.
    [Theory]
    [InlineData(1, 30, false)]
    [InlineData(1, 61, true)]
    [InlineData(2, 61, false)]
    [InlineData(2, 301, true)]
    public void A_release_that_failed_its_proof_is_tried_again_only_after_a_backoff(int failed, int secondsAgo, bool tried)
    {
        var state = Failed(State(N, Old, X), X, failed, Now.AddSeconds(-secondsAgo));
        var step = Reconcile.Next(See(state, offered: X, hosts: [HostOnN]));
        if (tried) { Assert.Equal(new Step.Switch(P, X, HostOnN), step); return; }
        var nothing = Assert.IsType<Step.Nothing>(step);
        Assert.Equal(Now.AddSeconds(-secondsAgo) + (failed == 1 ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(5)), nothing.LookAgainAt);
        Assert.Contains($"0.1.5 failed its proof {failed} of 3 times", nothing.Why);
        Assert.Equal(new Step.Switch(P, N, null), Reconcile.Next(See(state, offered: X, hosts: [])));
    }

    // #8403 C4: a release on the halt list is not switched to, the reason and the time it comes off are said, and an
    // older release that is not halted is still gone forward to.
    [Fact]
    public void A_halted_release_is_not_planned_and_the_halt_is_said()
    {
        var halted = See(State(N, Old), offered: X, hosts: [HostOnN]) with { Halted = [new("0.1.5", "pulled by the service", Now.AddHours(2))] };
        var nothing = Assert.IsType<Step.Nothing>(Reconcile.Next(halted));
        Assert.Contains("0.1.5 is halted (pulled by the service)", nothing.Why);
        Assert.Equal(Now.AddHours(2), nothing.LookAgainAt);
        Assert.Equal(new Step.Switch(P, X, HostOnN), Reconcile.Next(halted with { Now = Now.AddHours(3) }));
        Assert.Equal(new Step.Switch(P, X, HostOnN), Reconcile.Next(halted with { State = State(N, Old, X), Offered = Y, Folders = [.. halted.Folders, new(Y, true)],
            Halted = [new("0.1.6", "pulled", null)] }));
    }

    // #8403 C4 (Q16 P2): a halted release is never a target from any direction: a profile left on the older release is
    // not moved up onto it, a host that is down is not started on it, it is not gone back to, and it is not repaired.
    [Fact]
    public void A_halted_release_is_never_a_target_even_once_the_record_is_on_it()
    {
        Halt[] haltX = [new("0.1.5", "pulled", null)];
        var older = See(State(X, N), profiles: [P, Q], hosts: [On(X), On(N, Q, 42)]) with { Halted = haltX };
        Assert.Contains("0.1.5 is halted (pulled), so no host is moved onto it", Assert.IsType<Step.Nothing>(Reconcile.Next(older)).Why);
        Assert.IsType<Step.Nothing>(Reconcile.Next(older with { Hosts = [On(X)] }));
        Assert.IsType<Step.Nothing>(Reconcile.Next(See(State(X), broken: [X], hosts: []) with { Halted = haltX }));

        Halt[] haltN = [new("0.1.4", "pulled", null)];
        Assert.Equal(new Step.Prepare(X), Reconcile.Next(See(State(X, N), broken: [X]) with { Halted = haltN }));
        Assert.IsNotType<Step.ReturnToPrevious>(Reconcile.Next(See(Failed(State(X, N), X, 3), hosts: [HostOnN]) with { Halted = haltN }));
    }

    // #8403 C4 (Q16 delta): a halted current is not kept because the newer release waits out its failed proofs. It is
    // left for the previous one, and with none it is said to be halted, not to be a version that works.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void A_halted_current_is_left_while_the_newer_release_waits_out_its_failed_proofs(int failures)
    {
        var waiting = See(Failed(State(N, Old), X, failures, Now.AddSeconds(-10)), offered: X) with { Halted = [new("0.1.4", "pulled", null)] };
        Assert.IsType<Step.ReturnToPrevious>(Reconcile.Next(waiting));
        var only = Assert.IsType<Step.Nothing>(Reconcile.Next(waiting with { State = waiting.State! with { Previous = null } }));
        Assert.Contains("0.1.4 is halted (pulled)", only.Why);
        Assert.DoesNotContain("which works", only.Why);
        Assert.NotNull(only.LookAgainAt);
    }

    // #8835: with every newer release halted, the look comes back at the first halt to end, not the newest one's: an
    // older release whose halt ends sooner is not left unplanned behind one halted for good. The newest is still said.
    [Fact]
    public void With_every_newer_release_halted_the_next_look_is_at_the_first_halt_to_end()
    {
        var both = See(State(N, Old, X), offered: Y, hosts: [HostOnN]) with { Folders = [.. See(State(N, Old, X), offered: Y).Folders, new(Y, true)],
            Halted = [new("0.1.6", "pulled", null), new("0.1.5", "held back", Now.AddHours(2))] };
        var nothing = Assert.IsType<Step.Nothing>(Reconcile.Next(both));
        Assert.Contains("0.1.6 is halted (pulled)", nothing.Why);
        Assert.Equal(Now.AddHours(2), nothing.LookAgainAt);
    }

    // #8835: a halted current is said to be halted even when every host already runs from it and nothing is to move.
    [Fact]
    public void A_halted_current_every_host_runs_from_is_said_to_be_halted_not_up_to_date()
    {
        var nothing = Assert.IsType<Step.Nothing>(Reconcile.Next(See(State(N), hosts: [HostOnN]) with { Halted = [new("0.1.4", "pulled", null)] }));
        Assert.Contains("0.1.4 is halted (pulled)", nothing.Why);
        Assert.DoesNotContain("up to date", nothing.Why);
    }
}
