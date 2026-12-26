using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;
using Xunit.Abstractions;

public sealed partial class FleetFindTests
{
    static readonly string[] DiscoveryStates = ["working", "waiting", "idle", "ending", "agents", "shell", "errored", "parked"];

    [Fact]
    public async Task Display_role_discovery_keeps_every_roster_state_discoverable_without_routing()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var rows = DiscoveryStates.Select((state, i) =>
            new FleetSession($"agent_bridge_{i:x16}", "Builder", state, Started, DisplayRole: "builder")).ToImmutableList();
        var op = Op(DiscoveryMachine("a", rows.ToArray()));
        var all = await Find(op, new { displayRole = "builder" });
        Assert.Equal(DiscoveryStates.Order(), all.GetProperty("candidates").EnumerateArray()
            .Select(c => c.GetProperty("state").GetString()).Order());
        foreach (var state in DiscoveryStates)
        {
            var result = await Find(op, new { displayRole = "builder", state });
            Assert.Equal("candidates", result.GetProperty("result").GetString());
            Assert.False(result.TryGetProperty("session", out _));
            Assert.Equal(state, Assert.Single(result.GetProperty("candidates").EnumerateArray()).GetProperty("state").GetString());
        }
    }

    [Fact]
    public async Task Discovery_indexes_replace_changed_rows_and_never_cache_mutable_collections()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var row = new FleetSession(Node, "Builder", "idle", Started, DisplayRole: "builder");
        var immutable = ImmutableList.Create(row, row);
        var mutable = new List<FleetSession> { row };
        var indexed = FleetDiscoveryIndex.Find(immutable, "builder", "idle");
        Assert.Equal(2, indexed.Count());
        Assert.Same(indexed, FleetDiscoveryIndex.Find(immutable, "builder", "idle"));
        Assert.Empty(FleetDiscoveryIndex.Find(immutable.SetItem(0, row with { State = "parked" }).RemoveAt(1), "builder", "idle"));
        Assert.NotSame(FleetDiscoveryIndex.Find(mutable, "builder", "idle"), FleetDiscoveryIndex.Find(mutable, "builder", "idle"));
        var snapshot = new FleetRosterSnapshot("account-a", [new FleetMachine("a", true, immutable)]);
        var roster = new ChangingDiscoveryRoster { Snapshot = snapshot };
        var op = new FleetList(store, roster, audit: new AgentBridge.Host.AgentAuditLog(root));
        Assert.Equal(2, (await Find(op, new { displayRole = "builder" })).GetProperty("candidates").GetArrayLength());
        roster.Snapshot = snapshot with { Machines = [snapshot.Machines[0] with { Sessions = immutable.Clear() }] };
        Assert.Empty((await Find(op, new { displayRole = "builder" })).GetProperty("candidates").EnumerateArray());
        roster.Snapshot = snapshot with { Machines = [snapshot.Machines[0] with { Sessions = mutable }] };
        Assert.Single((await Find(op, new { displayRole = "builder" })).GetProperty("candidates").EnumerateArray());
        mutable[0] = row with { DisplayRole = "reviewer", State = "parked" };
        Assert.Empty((await Find(op, new { displayRole = "builder" })).GetProperty("candidates").EnumerateArray());
        Assert.Single((await Find(op, new { displayRole = "reviewer", state = "parked" })).GetProperty("candidates").EnumerateArray());
        roster.Snapshot = snapshot with { Machines = [snapshot.Machines[0] with { Online = false }] };
        Assert.Empty((await Find(op, new { displayRole = "builder" })).GetProperty("candidates").EnumerateArray());
    }

    // The timing half runs alone, after the parallel collections, so other tests cannot inflate its p95 (#8978).
    [Collection(WallClockTimingCollection.Name)]
    public sealed class Timing(ITestOutputHelper output) : IDisposable
    {
        readonly FleetFindTests t = new(output);

        public void Dispose() => t.Dispose();

        [Theory, InlineData(false), InlineData(true)]
        public async Task Indexed_discovery_matches_linear_candidates_on_1500_sessions_and_incomplete_machines(bool content)
        {
            if (!OperatingSystem.IsWindows()) { return; }
            var roles = new string?[] { "lead", "builder", "reviewer", "helper", null, "BUILDER" };
            var machines = LargeRoster(1500, Started, truncated: true).Select((m, i) => m with
            {
                Online = i != 9,
                HasRegistryRecord = i != 8,
                Sessions = m.Sessions.Select((s, j) => s with
                {
                    DisplayRole = roles[j % roles.Length],
                    State = j % 11 == 0 ? "ended" : DiscoveryStates[(j / roles.Length) % DiscoveryStates.Length],
                    Evidence = j % 13 == 0 ? SessionEvidence.Read(Body(new { stale = true })) : null,
                }).ToImmutableList(),
            }).ToArray();
            var op = t.Op(machines);
            foreach (var role in roles.Take(4))
            foreach (var state in new string?[] { null }.Concat(DiscoveryStates))
            {
                var expected = machines.SelectMany(m => m.Sessions.Select(s => (m, s)))
                    .Where(p => p.m.Online && p.s.DisplayRole == role && DiscoveryStates.Contains(p.s.State)
                        && (state is null || p.s.State == state)
                        && !(p.s.Evidence?.Copy().TryGetValue("stale", out var stale) == true && stale.ValueKind == JsonValueKind.True))
                    .OrderBy(p => p.s.Node, StringComparer.Ordinal).ThenBy(p => p.m.Id, StringComparer.Ordinal)
                    .ThenBy(p => p.s.State, StringComparer.Ordinal).ThenBy(p => content ? p.s.Name : null, StringComparer.Ordinal)
                    .Select(p => content
                        ? Body(new { node = p.s.Node, state = p.s.State, displayRole = role, name = p.s.Name })
                        : Body(new { node = p.s.Node, state = p.s.State, displayRole = role })).ToArray();
                var request = new Dictionary<string, object?> { ["displayRole"] = role, ["include"] = content ? "content" : null };
                if (state is not null) { request["state"] = state; }
                var result = await t.Find(op, request);
                Assert.Equal(expected.Select(c => c.GetRawText()), result.GetProperty("candidates").EnumerateArray().Select(c => c.GetRawText()));
                Assert.Equal(10, result.GetProperty("machines").GetArrayLength());
                Assert.Equal(3, result.GetProperty("machines").EnumerateArray().Count(m => !m.GetProperty("complete").GetBoolean()));
            }
            var channel = t.Hello(AgentProtocol.ScopeRead);
            var data = Body(new { displayRole = "builder", state = "idle", include = content ? "content" : null });
            var samples = new List<double>();
            for (var i = 0; i < 20; i++)
            {
                var watch = Stopwatch.StartNew();
                var result = JsonSerializer.SerializeToElement(await op.FindAsync(channel, data), Web);
                samples.Add(watch.Elapsed.TotalMilliseconds);
                Assert.NotEmpty(result.GetProperty("candidates").EnumerateArray());
            }
            var p95 = samples.Order().ElementAt(18);
            output.WriteLine($"OFFLINE discovery 1500/10 p95={p95:F3} ms (20 bounded authenticated/audited samples; no transport or live hosts)");
            Assert.True(p95 < 300, "offline display-role discovery p95 must stay below 300 ms");
        }
    }

    sealed class ChangingDiscoveryRoster : IScopedFleetRoster
    {
        public required FleetRosterSnapshot Snapshot { get; set; }
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => Task.FromResult(Snapshot);
    }
}
