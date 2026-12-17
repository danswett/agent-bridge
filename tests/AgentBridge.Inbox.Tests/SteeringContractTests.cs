using AgentBridge.Inbox.Contract;
using Xunit;

// §5a, steering (owner decision, Dec 16): the two things the contract adds to the adapter interface, a phase in the snapshot and a
// capability for the background phase, and that adding them moved nothing an adapter or the host already relied on.
public sealed class SteeringContractTests
{
    static readonly IReadOnlySet<Guid> None = new HashSet<Guid>();

    [Fact]
    public void A_snapshot_that_states_no_phase_is_idle_without_a_turn_and_working_with_one_never_background()
    {
        Assert.Equal(TurnPhase.Idle, new RuntimeSnapshot(null, None).Phase);
        Assert.Equal(TurnPhase.Working, new RuntimeSnapshot("turn_1", None).Phase);
    }

    [Theory]
    [InlineData("turn_1", TurnPhase.Background)]
    [InlineData("turn_1", TurnPhase.Working)]
    [InlineData(null, TurnPhase.Idle)]
    public void An_adapter_that_can_tell_states_the_phase_and_its_word_stands(string? turn, TurnPhase stated) =>
        Assert.Equal(stated, new RuntimeSnapshot(turn, None, stated).Phase);

    // Capabilities.Missing maps a verb and a schedule to a capability by their numbers; the new capability is last so none of them moved.
    [Fact]
    public void The_background_phase_capability_is_added_last_and_every_earlier_capability_keeps_its_number()
    {
        Assert.Equal(Cap.BackgroundPhase, Enum.GetValues<Cap>().Max());
        Assert.Equal((Cap.Append, Cap.Steer, Cap.CancelTurn, Cap.Answer, Cap.LaunchInstruction),
            ((Cap)(int)Verb.Append, (Cap)(int)Verb.Steer, (Cap)(int)Verb.CancelTurn, (Cap)(int)Verb.Answer, (Cap)(int)Verb.LaunchInstruction));
        Assert.Equal((Cap.NextEligibleBoundary, Cap.NextTurn),
            (Cap.NextEligibleBoundary + (int)Schedule.NextEligibleBoundary, Cap.NextEligibleBoundary + (int)Schedule.NextTurn));
        Assert.Equal(21, (int)Cap.BackgroundPhase);
    }

    [Fact]
    public void An_adapter_that_does_not_declare_the_background_phase_does_not_have_it()
    {
        var without = new Capabilities(new Dictionary<Cap, Capability> { [Cap.Append] = Capability.Supported, [Cap.Steer] = Capability.Supported }, 1024);
        Assert.False(without.Allows(Cap.BackgroundPhase));
        var with = new Capabilities(new Dictionary<Cap, Capability> { [Cap.BackgroundPhase] = new(Support.Qualified, "sdk:send-after-turn") }, 1024);
        Assert.True(with.Allows(Cap.BackgroundPhase));
        Assert.Equal("unsupported:background-phase", Capabilities.Unsupported(Cap.BackgroundPhase));
    }
}