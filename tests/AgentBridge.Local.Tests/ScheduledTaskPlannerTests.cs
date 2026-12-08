using AgentBridge.Local;
using Xunit;

namespace AgentBridge.Local.Tests;

public sealed class ScheduledTaskPlannerTests
{
    const string Existing = @"\Slipgates\existing";
    const string Created = @"\Slipgates\new";
    const string Other = @"\Other\untouched";
    static readonly ScheduledTaskDefinition Old = new("<Task id=\"old\" />", "old-acl", true);
    static readonly ScheduledTaskDefinition New = new("<Task id=\"new\" />", "new-acl", true);
    static readonly ScheduledTaskSnapshot[] Before =
        [new(Existing, Old, true), new(Created, null, false), new(Other, Old, false)];
    static readonly ScheduledTaskDesired[] Desired = [new(Existing, New, true), new(Created, New, true)];

    [Fact]
    public void Change_and_create_keep_order_and_restore_exact_previous_state()
    {
        var plan = ScheduledTaskPlanner.Build(Desired, Before);
        Assert.Equal(new[] { ScheduledTaskOperation.Stop, ScheduledTaskOperation.Register,
            ScheduledTaskOperation.Start, ScheduledTaskOperation.Register, ScheduledTaskOperation.Start },
            plan.Steps.Select(s => s.Forward.Operation));
        Assert.Equal(new[] { Existing, Existing, Existing, Created, Created },
            plan.Steps.Select(s => s.Forward.Path));
        Assert.Equal(Old, plan.Steps[1].Undo.Definition);
        var adapter = new FakeAdapter();
        adapter.Apply(plan.Steps.Select(s => s.Forward));
        Assert.Equal(new ScheduledTaskSnapshot(Existing, New, true), adapter.State[Existing]);
        Assert.Equal(new ScheduledTaskSnapshot(Created, New, true), adapter.State[Created]);
        adapter.Apply(plan.Rollback(plan.Steps.Count).Steps);
        AssertOriginal(adapter);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public void Every_failed_effect_leaves_a_rollback_for_the_confirmed_prefix(int failed, bool applied)
    {
        var plan = ScheduledTaskPlanner.Build(Desired, Before);
        var adapter = new FakeAdapter();
        adapter.Apply(plan.Steps.Take(failed).Select(s => s.Forward));
        Assert.Throws<IOException>(() => adapter.Fail(plan.Steps[failed].Forward, applied));
        var rollback = plan.Rollback(failed, applied ? ScheduledTaskFailure.Applied : ScheduledTaskFailure.Unchanged);
        Assert.False(rollback.RequiresReconciliation);
        Assert.Equal(failed + (applied ? 1 : 0), rollback.Steps.Count);
        adapter.Apply(rollback.Steps);
        AssertOriginal(adapter);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Unknown_effects_keep_candidate_undo_but_require_reconciliation(int failed)
    {
        var plan = ScheduledTaskPlanner.Build(Desired, Before);
        var rollback = plan.Rollback(failed, ScheduledTaskFailure.Unknown);
        Assert.True(rollback.RequiresReconciliation);
        Assert.Equal(plan.Steps[failed].Undo, rollback.Steps[0]);
        Assert.Equal(failed + 1, rollback.Steps.Count);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Disabled_tasks_are_temporarily_enabled_to_restore_or_request_running_state(bool running, bool wanted)
    {
        var disabled = Old with { Enabled = false };
        var prior = new ScheduledTaskSnapshot(Existing, disabled, running);
        var plan = ScheduledTaskPlanner.Build([new(Existing, disabled, wanted)], [prior]);
        var adapter = new FakeAdapter();
        adapter.State[Existing] = prior;
        adapter.Apply(plan.Steps.Select(s => s.Forward));
        Assert.Equal(new ScheduledTaskSnapshot(Existing, disabled, wanted), adapter.State[Existing]);
        adapter.Apply(plan.Rollback(plan.Steps.Count).Steps);
        Assert.Equal(prior, adapter.State[Existing]);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    public void Failed_enable_transition_or_disable_can_each_be_undone(bool running, int failed)
    {
        var disabled = Old with { Enabled = false };
        var prior = new ScheduledTaskSnapshot(Existing, disabled, running);
        var plan = ScheduledTaskPlanner.Build([new(Existing, disabled, !running)], [prior]);
        var adapter = new FakeAdapter();
        adapter.State[Existing] = prior;
        adapter.Apply(plan.Steps.Take(failed).Select(s => s.Forward));
        Assert.Throws<IOException>(() => adapter.Fail(plan.Steps[failed].Forward, true));
        adapter.Apply(plan.Rollback(failed, ScheduledTaskFailure.Applied).Steps);
        Assert.Equal(prior, adapter.State[Existing]);
    }

    [Fact]
    public void Case_insensitive_matching_preserves_the_observed_task_identity()
    {
        var plan = ScheduledTaskPlanner.Build([Desired[0] with { Path = Existing.ToUpperInvariant() }], Before);
        Assert.All(plan.Steps, s => Assert.Equal(Existing, s.Forward.Path));
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, true, 0)]
    [InlineData(false, true, 1)]
    [InlineData(true, false, 1)]
    public void Identical_definitions_only_plan_a_requested_running_state_change(bool running, bool wanted, int count)
    {
        var plan = ScheduledTaskPlanner.Build([new(Existing, Old, wanted)], [new(Existing, Old, running)]);
        Assert.Equal(count, plan.Steps.Count);
        if (count == 0) { return; }
        Assert.Equal(wanted ? ScheduledTaskOperation.Start : ScheduledTaskOperation.Stop,
            plan.Steps[0].Forward.Operation);
        var adapter = new FakeAdapter();
        adapter.State[Existing] = new(Existing, Old, running);
        adapter.Apply(plan.Steps.Select(s => s.Forward));
        adapter.Apply(plan.Rollback(count).Steps);
        Assert.Equal(running, adapter.State[Existing].Running);
    }

    [Fact]
    public void Missing_or_unknown_observation_is_not_permission_to_create()
    {
        Assert.Throws<InvalidOperationException>(() => ScheduledTaskPlanner.Build(Desired, []));
        Assert.Throws<InvalidOperationException>(() => ScheduledTaskPlanner.Build(Desired,
            [Before[0], Before[1] with { Known = false }]));
    }

    [Theory]
    [InlineData("relative")]
    [InlineData(@"\Slipgates\..\task")]
    [InlineData(@"\Slipgates\\task")]
    [InlineData(@"\Slipgates\task\")]
    [InlineData(@"\Slipgates\*")]
    [InlineData(@"\Slipgates/task")]
    [InlineData("\\Slipgates\\line\nbreak")]
    public void Noncanonical_task_identities_are_rejected(string path)
    {
        Assert.Throws<ArgumentException>(() => ScheduledTaskPlanner.Build(
            [new(path, New, false)], [new(path, null, false)]));
    }

    [Fact]
    public void Case_aliases_cannot_duplicate_a_desired_or_observed_identity()
    {
        Assert.Throws<ArgumentException>(() => ScheduledTaskPlanner.Build(
            [Desired[0], Desired[0] with { Path = Existing.ToUpperInvariant() }], Before));
        Assert.Throws<ArgumentException>(() => ScheduledTaskPlanner.Build(Desired,
            [.. Before, Before[0] with { Path = Existing.ToUpperInvariant() }]));
    }

    [Fact]
    public void Invalid_payloads_and_impossible_absent_state_fail_before_planning()
    {
        Assert.Throws<ArgumentException>(() => ScheduledTaskPlanner.Build(
            [Desired[0] with { Definition = New with { Xml = "" } }], Before));
        Assert.Throws<ArgumentException>(() => ScheduledTaskPlanner.Build(
            [Desired[0] with { Definition = New with { SecurityDescriptor = "" } }], Before));
        Assert.Throws<ArgumentException>(() => ScheduledTaskPlanner.Build(Desired,
            [Before[0], Before[1] with { Running = true }]));
    }

    [Fact]
    public void Planner_copies_inputs_and_rejects_an_impossible_failure_position()
    {
        var desired = Desired.ToArray();
        var before = Before.ToArray();
        var plan = ScheduledTaskPlanner.Build(desired, before);
        desired[0] = new(Other, Old, false);
        before[0] = new(Other, New, false);
        Assert.Equal(Existing, plan.Steps[0].Forward.Path);
        Assert.Equal(Old, plan.Steps[1].Undo.Definition);
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.Rollback(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.Rollback(plan.Steps.Count + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.Rollback(plan.Steps.Count, ScheduledTaskFailure.Unknown));
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.Rollback(0, (ScheduledTaskFailure)99));
    }

    static void AssertOriginal(FakeAdapter adapter) =>
        Assert.All(Before, snapshot => Assert.Equal(snapshot, adapter.State[snapshot.Path]));

    sealed class FakeAdapter
    {
        internal Dictionary<string, ScheduledTaskSnapshot> State { get; } =
            Before.ToDictionary(s => s.Path, StringComparer.OrdinalIgnoreCase);

        internal void Fail(ScheduledTaskEffect effect, bool applied)
        {
            if (applied) { Apply([effect]); }
            throw new IOException("fake scheduler failure");
        }

        internal void Apply(IEnumerable<ScheduledTaskEffect> effects)
        {
            foreach (var effect in effects)
            {
                var state = State[effect.Path];
                State[effect.Path] = effect.Operation switch
                {
                    ScheduledTaskOperation.Register => state with { Definition = effect.Definition, Running = false },
                    ScheduledTaskOperation.Delete => state with { Definition = null, Running = false },
                    ScheduledTaskOperation.Enable when state.Definition is not null =>
                        state with { Definition = state.Definition with { Enabled = true } },
                    ScheduledTaskOperation.Disable when state.Definition is not null =>
                        state with { Definition = state.Definition with { Enabled = false } },
                    ScheduledTaskOperation.Start when state.Definition is { Enabled: true } => state with { Running = true },
                    ScheduledTaskOperation.Stop => state with { Running = false },
                    _ => throw new InvalidOperationException("invalid fake effect")
                };
            }
        }
    }
}
