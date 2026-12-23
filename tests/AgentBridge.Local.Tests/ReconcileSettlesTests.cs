using AgentBridge.Local.Updates;
using Xunit;
using static AgentBridge.Local.Tests.ReconcileTests;

namespace AgentBridge.Local.Tests;

// The planner against a machine that does what each step asks of it: from any state it must reach "nothing to do" in a
// bounded number of steps and never pass through the same state twice. A wedge is exactly a state the planner answers
// with a step that leaves it where it was.
public sealed class ReconcileSettlesTests
{
    static readonly VersionRef[] Versions = [Old, N, X, Y];
    const int MostSteps = 24;

    sealed class Machine
    {
        public InstallState? State;
        public StateRead Read;
        public InstallState? Adoptable;
        public HashSet<VersionRef> Verified = [];
        public Dictionary<string, string?> Hosts = [];   // profile -> the folder its host runs from; null when none runs
        public VersionRef? Offered;
        public HashSet<VersionRef> NeverProves = [];
        public VersionRef? Pointer, PointerPrevious;   // what active-slot.json names; it is looked at on every machine here

        public Observed Seen() => new(Read, State, Adoptable, [.. Versions.Select(v => new FolderSeen(v, Verified.Contains(v)))],
            [.. Hosts.Keys.Order()],
            [.. Hosts.Where(h => h.Value is not null).Select(h => new HostSeen(h.Key, 40 + h.Key.Length, 1000, null, h.Value))], Offered, Now,
            Pointer is null ? null : new(Pointer, PointerPrevious), PointerLooked: true);

        public string Key() => string.Join("|", Read, State, string.Join(",", State?.FailedProofs ?? []), string.Join(",", Verified.OrderBy(v => v.Version)),
            string.Join(",", Hosts.OrderBy(h => h.Key).Select(h => h.Key + "=" + h.Value)), Pointer?.Version, PointerPrevious?.Version);

        // What carrying the step out does to the machine when it goes as the step intends; a release in NeverProves
        // fails every proof, which is HostSwitcher's other outcome.
        public void Apply(Step step)
        {
            switch (step)
            {
                case Step.RebuildState rebuild: State = rebuild.State with { Generation = rebuild.State.Generation + 1 }; Read = StateRead.Ok; break;
                case Step.Prepare prepare:
                    Verified.Add(prepare.Version);
                    if (prepare.Pointer is { } also) { (Pointer, PointerPrevious) = (also.Current, also.Previous); }
                    break;
                case Step.ReturnToPrevious: State = Reconcile.Returned(State!); break;
                case Step.StartHost start: Hosts[start.Profile] = start.Version.Folder; break;
                case Step.MovePointer move: (Pointer, PointerPrevious) = (move.Current, move.Previous); break;
                case Step.Switch { To: var to } go when !NeverProves.Contains(to):
                    Hosts[go.Profile] = to.Folder;
                    if (to != State!.Current) { State = State with { Current = to, Previous = State.Current, Pending = null }; }
                    break;
                case Step.Switch { To: var to } go:
                    var trial = to != State!.Current;
                    Hosts[go.Profile] = (trial ? State.Current : State.Previous ?? to).Folder;
                    State = (trial ? State.OnTrial(to) : State).WithFailedProof(to.Version, Now);
                    break;
            }
        }
    }

    static Machine Any(Random random)
    {
        T? Maybe<T>(Func<T> make) where T : class => random.Next(3) == 0 ? null : make();
        VersionRef Version() => Versions[random.Next(Versions.Length)];
        InstallState Record()
        {
            var state = new InstallState(Version(), Maybe(Version), Maybe(Version), random.Next(1, 9), []);
            foreach (var version in Versions.Where(_ => random.Next(3) == 0))
            {
                var at = Now + TimeSpan.FromHours(new[] { -1, -30, 2 }[random.Next(3)]);
                state = state with { FailedProofs = [.. state.FailedProofs, new(version.Version, random.Next(1, 5), at)] };
            }
            return state;
        }
        var machine = new Machine { Read = (StateRead)random.Next(3), Offered = Maybe(Version), Pointer = Maybe(Version) };
        if (machine.Pointer is not null) { machine.PointerPrevious = Maybe(Version); }
        if (machine.Read == StateRead.Ok) { machine.State = Record(); } else { machine.Adoptable = Maybe(Record); }
        foreach (var version in Versions.Where(_ => random.Next(2) == 0)) { machine.Verified.Add(version); }
        foreach (var version in Versions.Where(_ => random.Next(4) == 0)) { machine.NeverProves.Add(version); }
        foreach (var profile in new[] { "default", "second" }.Take(random.Next(3)))
        { machine.Hosts[profile] = random.Next(4) switch { 0 => null, 1 => "current", _ => Version().Folder }; }
        return machine;
    }

    static string Short(Step step) => step switch
    {
        Step.Switch go => $"Switch({go.Profile} to {go.To.Version})",
        Step.Prepare prepare => $"Prepare({prepare.Version.Version})",
        Step.StartHost start => $"StartHost({start.Profile} on {start.Version.Version})",
        _ => step.GetType().Name,
    };

    [Fact]
    public void From_any_state_the_steps_settle_on_nothing_to_do_without_ever_repeating_a_state()
    {
        var longest = 0;
        for (var seed = 0; seed < 20_000; seed++)
        {
            var machine = Any(new Random(seed));
            var passed = new HashSet<string> { machine.Key() };
            var steps = new List<Step>();
            Step step;
            while ((step = Reconcile.Next(machine.Seen())) is not Step.Nothing)
            {
                steps.Add(step);
                Assert.True(steps.Count <= MostSteps, $"seed {seed}: not settled after {MostSteps} steps: {string.Join(" -> ", steps.Select(Short))}; now {machine.Key()}");
                machine.Apply(step);
                Assert.True(passed.Add(machine.Key()), $"seed {seed}: {step} left the machine in a state it had already been in");
            }
            longest = Math.Max(longest, steps.Count);
            var nothing = (Step.Nothing)step;
            Assert.False(string.IsNullOrWhiteSpace(nothing.Why));
            if (machine.State is not { } state) { Assert.Null(machine.Adoptable); continue; }
            // Settled means serving: a host for every profile, on the record's current version unless a hold with an
            // end says otherwise, and that version is one whose folder verifies.
            Assert.Contains(state.Current, machine.Verified);
            Assert.Equal((state.Current, state.Previous), (machine.Pointer, machine.PointerPrevious));
            Assert.All(machine.Hosts, host => Assert.True(host.Value is not null
                && (Reconcile.SameFolder(host.Value, state.Current.Folder) || nothing.LookAgainAt is not null), $"seed {seed}: {host.Key} left on {host.Value}: {nothing.Why}"));
        }
        Assert.InRange(longest, 6, MostSteps);
    }
}
