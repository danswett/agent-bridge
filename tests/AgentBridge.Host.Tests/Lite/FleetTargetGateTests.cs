using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using Xunit;

namespace AgentBridge.Host.Tests;

// Relay A (owner, Nov 20 12:37 PT): a session this host launched for Home Assistant or an agent is a reply target only for a sender
// the pinned, verified device roster serves as a host, by its exact session id, while it is the process its launch started.
public sealed class FleetTargetGateTests
{
    const string Target = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch;
    readonly World world = new();
    readonly RosterVerifier signed;
    readonly FleetTargets targets;
    SessionProcess? current = new(42, At); bool unreadable; Action? duringOwns;

    public FleetTargetGateTests()
    {
        targets = new(id => id == Target ? current : null, (started, process) =>
        {
            var during = duringOwns; duringOwns = null; during?.Invoke();
            return unreadable ? null : process.ProcessId == 42 && process.StartedAt == started.StartedAt;
        });
        (signed, _) = Serving(world); world.Add("Q", "P", "Q", "H");
        Assert.All(world.Feed(signed, "Q"), r => Assert.Equal(Verdict.Accepted, r.Verdict));
    }

    // A roster with one serving host, H.
    internal static (RosterVerifier Signed, string Host) Serving(World world)
    {
        world.Genesis("P"); world.Add("H", "P", "H", "G", kind: "host");
        var signed = new RosterVerifier(world.AccountId, world.GenerationId, () => world.Now);
        Assert.All(world.Feed(signed, "G", "H"), r => Assert.Equal(Verdict.Accepted, r.Verdict));
        return (signed, world.Id("H"));
    }

    static VerifiedEnvelope From(string machine) => new(new EnvelopeBody("22222222-2222-2222-2222-222222222222", "acct", "g", [],
        new AgentPrincipal(machine, "add", "sess-9", "inst", "cred", "copilot", "launcher"), new AgentChain("root", 0, null, 0, 1, []),
        new AgentProvenance(null, default, null), "message", new AgentTarget("acct", "HOST", Target, null), "sha", 0, 0), []);

    async Task<bool> Allowed(Func<RosterVerifier?>? roster = null, string target = Target, string? sender = null) =>
        (await new FleetTargetGate(targets, roster ?? (() => signed)).CheckAsync(From(sender ?? world.Id("H")), target)).Allowed;

    void Note(DateTimeOffset at, long generation = 1, long seen = 0) => targets.Launched(Target, new(new(42, at), generation, seen));

    [Fact]
    public async Task A_session_not_launched_as_a_fleet_target_since_the_restart_is_refused()
    {
        var decision = await new FleetTargetGate(targets, () => signed).CheckAsync(From(world.Id("H")), Target);
        Assert.Equal((false, LiteCodes.NotReplyTarget, FleetTargetGate.Reason), (decision.Allowed, decision.Code, decision.Reason));
    }

    [Fact]
    public async Task A_fleet_target_is_refused_without_a_verified_roster_or_for_a_sender_not_serving_as_a_host()
    {
        Note(At);
        Assert.True(await Allowed());
        Assert.False(await Allowed(() => null));
        Assert.False(await Allowed(() => throw new InvalidOperationException("refused: not verified recently")));
        Assert.False(await Allowed(sender: world.Id("Q")));
        Assert.False(await Allowed(sender: world.Id("X")));
        Assert.False(await Allowed(() => new RosterVerifier(world.AccountId, world.GenerationId, () => world.Now)));
    }

    [Theory, InlineData("aaaaaaaa"), InlineData("AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA"), InlineData("agent_bridge_aaaaaaaaaaaaaaaa")]
    public async Task Only_the_exact_session_id_matches_never_a_prefix_case_change_or_node_id(string guess)
    {
        Note(At);
        Assert.False(await Allowed(target: guess));
    }

    [Fact]
    public async Task Another_process_on_the_id_ends_the_entry_and_one_that_cannot_be_checked_is_refused_but_kept()
    {
        Note(At);
        unreadable = true;
        Assert.False(await Allowed());
        unreadable = false; current = null;
        Assert.False(await Allowed());
        current = new(42, At);
        Assert.True(await Allowed());
        current = new(42, At.AddTicks(1)); // the same id and pid, another process
        Assert.False(await Allowed());
        current = new(42, At);
        Assert.False(await Allowed());
        Note(At, 2); targets.Forget(Target, 1);
        Assert.False(await Allowed());
    }

    // Launches are ordered by the host's own generation, never by a process start time, which can tie or run backwards.
    [Theory, InlineData(1), InlineData(0), InlineData(-1)]
    public async Task A_late_note_from_an_older_launch_never_replaces_a_newer_one(int minutes)
    {
        Note(At, generation: 2);
        Note(At.AddMinutes(minutes), generation: 1);
        Assert.True(await Allowed());
    }

    // A note made from a look before a removal, even the launch's first, never brings the target back; a later launch's does.
    [Fact]
    public async Task A_note_seen_before_a_removal_never_restores_the_target()
    {
        targets.Forget(Target, 5);
        Note(At, generation: 1, seen: 4);
        Assert.False(await Allowed());
        Note(At, generation: 2, seen: 5);
        Assert.True(await Allowed());
        targets.Forget(Target, 7);
        Note(At, generation: 2, seen: 5);
        Note(At, generation: 3, seen: 6);
        Assert.False(await Allowed());
    }

    // Removals arrive later, on another thread: an older one must not end a launch seen after it.
    [Fact]
    public async Task A_queued_older_removal_never_ends_a_newer_launch()
    {
        Note(At, generation: 1, seen: 3);
        Note(At, generation: 2, seen: 6);
        targets.Forget(Target, 5);
        Assert.True(await Allowed());
    }

    // An entry another process ended stays ended: a late note of the same launch never revives it.
    [Fact]
    public async Task A_late_note_after_another_process_took_the_id_never_restores_the_launch()
    {
        Note(At);
        current = new(42, At.AddTicks(1));
        Assert.False(await Allowed());
        current = new(42, At);
        Note(At);
        Assert.False(await Allowed());
    }

    // The ownership walk is slow: a removal that lands during it ends that admission, even with the same process back under the id,
    // while a queued older removal still leaves a launch seen after it.
    [Theory, InlineData(2, false), InlineData(0, true)]
    public async Task A_removal_during_the_ownership_check_counts_against_that_check(long removedAt, bool allowed)
    {
        Note(At, seen: 1);
        duringOwns = () => targets.Forget(Target, removedAt);
        Assert.Equal(allowed, await Allowed());
        Assert.Equal(allowed, await Allowed());
    }
    [Fact]
    public async Task Another_process_found_during_a_concurrent_older_removal_still_ends_the_launch()
    {
        Note(At, seen: 6);
        current = new(42, At.AddTicks(1)); duringOwns = () => targets.Forget(Target, 5);
        Assert.False(await Allowed());
        current = new(42, At); Assert.False(await Allowed()); // the original back must not be admitted again
    }
    [Theory, InlineData("off", false), InlineData("observe", true), InlineData("enforce", true), InlineData("bogus", false)]
    public void Only_a_host_refreshing_its_roster_supplies_one_to_the_fleet_gate(string mode, bool supplied) =>
        Assert.Equal(supplied ? signed : null, FleetTargetGate.Refreshed(() => mode, () => signed)());

    // The recheck once the typing turn has come: the process admitted, a sender still serving, the switches still on.
    [Theory, InlineData("unchanged"), InlineData("dropped"), InlineData("replaced"), InlineData("off"), InlineData("removed")]
    public void The_fence_holds_only_while_the_same_process_and_a_serving_sender_remain(string change)
    {
        Note(At);
        RosterVerifier? roster = signed; var on = true;
        var (fence, removed) = new FleetTargetGate(targets, () => roster).Fence(Target, world.Id("H"), () => on);
        if (change == "dropped") { roster = null; }
        if (change == "replaced") { current = new(42, At.AddTicks(1)); }
        if (change == "off") { on = false; }
        if (change == "removed") { world.Remove("-H", "P", "H", "H"); world.Feed(signed, "-H"); }
        Assert.Equal((change == "unchanged", change == "removed"), (fence(), removed()));
    }
}
