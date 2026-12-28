using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

public sealed partial class FleetFindTests
{
    sealed class CountedRows(IReadOnlyList<FleetSession> source) : IReadOnlyList<FleetSession>
    {
        public int Reads { get; private set; }
        public int Count => source.Count;
        public FleetSession this[int index] { get { Reads++; return source[index]; } }
        public IEnumerator<FleetSession> GetEnumerator()
        {
            for (var i = 0; i < Count; i++) { yield return this[i]; }
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void A_thousand_row_index_matches_the_scan_without_reading_the_roster_again()
    {
        var rows = Enumerable.Range(0, 1000).Select(i =>
            new FleetSession($"agent_bridge_{i:x8}00000000", "fixture", "idle", Started,
                SessionId: $"{i:x8}-0000-0000-0000-000000000000")).ToArray();
        var target = rows[777];
        rows[100] = rows[100] with { Evidence = SessionEvidence.Read(Body(new { stale = true })) };
        rows[101] = rows[101] with { State = "ended" };
        rows[778] = target;
        rows[779] = target with { State = "ended" };
        rows[780] = target with { Evidence = SessionEvidence.Read(Body(new { stale = true })) };
        rows[781] = target with { Node = "agent_bridge_fedcba0987654321" };
        var counted = new CountedRows(rows);
        var index = FleetSessionIndex.Get(counted);
        Assert.Equal(1000, counted.Reads);

        foreach (var id in new[] { target.Node, target.Node[13..], target.SessionId!,
            rows[0].Node, rows[^1].SessionId!, "agent_bridge_ffffffffffffffff",
            "ffffffff-ffff-ffff-ffff-ffffffffffff", "fixture" })
        {
            var expected = rows.Where(s => FleetSessionMatch.Matches(s, id)).ToArray();
            Assert.Equal(expected, index.Find(id));
            Assert.Equal(expected, index.Find(id));
        }
        Assert.Equal(2, index.Find(target.SessionId!).Count());
        Assert.DoesNotContain(rows[100].Node, index.LiveIds);
        Assert.DoesNotContain(rows[101].Node, index.LiveIds);
        Assert.Equal(1000, counted.Reads);
    }

    [Fact]
    public void Publication_builds_reusable_row_indices_and_replacement_drops_old_execution_keys()
    {
        var row = new FleetSession(Node, "renamed", "idle", Started, SessionId: Uuid);
        var rows = System.Collections.Immutable.ImmutableList.Create(row, row);
        var machine = M("a", true, null, verified: true) with { Sessions = rows };
        var machines = System.Collections.Immutable.ImmutableArray.Create(machine);
        Assert.Null(FleetSessionIndex.Prepared(rows));
        var published = new FleetMachineIndex(machines);
        var rowIndex = FleetSessionIndex.Prepared(rows);
        Assert.NotNull(rowIndex);
        Assert.Same(rowIndex, FleetSessionIndex.Get(rows));
        foreach (var id in new[] { Node, Node[13..], Uuid })
        {
            Assert.Equal([machine], published.Find(id, null));
            Assert.Equal(rows, FleetSessionIndex.Find(rows, id));
        }

        var successor = row with { Node = "agent_bridge_fedcba0987654321", SessionId = null };
        var replacement = System.Collections.Immutable.ImmutableList.Create(successor);
        var changed = new FleetMachineIndex(System.Collections.Immutable.ImmutableArray.Create(
            machine with { Sessions = replacement }));
        Assert.Equal("notFound", JsonSerializer.SerializeToElement(FleetList.Find(new("account",
            changed.Find(Uuid, null).ToArray()), Uuid, null), Web).GetProperty("result").GetString());
        Assert.Empty(FleetSessionIndex.Find(replacement, Uuid));
        Assert.Single(changed.Find(successor.Node, null));
        Assert.Equal(2, FleetSessionIndex.Find(rows, Uuid).Count());
    }

    sealed class LookupOnlyRoster(IScopedFleetRoster source) : IScopedFleetRoster
    {
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => throw new InvalidOperationException("unexpected full read");
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => throw new InvalidOperationException("unexpected full read");
        public Task<FleetRosterSnapshot> ReadForIdAsync(string id, string? machine, CancellationToken ct) => source.ReadForIdAsync(id, machine, ct);
    }

    sealed class IndexedConnection(OfflineRegistryStream stream) : ILocalFleetRegistry
    {
        public string AccountId => "account-a";
        public RelayRegistrySnapshot? RegistrySnapshot => stream.Snapshot;
        public PresenceSnapshot Snapshot { get; } = new(Enumerable.Range(0, 30)
            .Select(m => new PresenceEntry($"{m:x32}", "fixture", "host", Started)).ToArray(), []);
        public string? RegistryStreamError => "not-ready";
        public event Action? RegistryChanged { add => stream.Changed += value; remove => stream.Changed -= value; }
        public event Action<IReadOnlyList<PresenceEntry>>? PresenceChanged { add { } remove { } }
    }

    static JsonElement IndexedFrame(int machine, long revision, bool delta = false, bool empty = false, DateTimeOffset? at = null) => Body(new
    {
        t = delta ? "registry-changed" : "registry", generation = "0123456789abcdef", revision,
        part = machine + 1, of = 30, machine = $"{machine:x32}", online = true,
        record = new { epoch = "0123456789abcdef", seq = revision + 1, at = at ?? Started, truncated = machine == 0,
            sessions = Enumerable.Range(0, empty ? 0 : 50).Select(s => new
            {
                node = $"agent_bridge_{machine:x8}{s:x8}", state = "idle", since = Started,
                sessionId = $"{machine:x8}-0000-{s:x4}-0000-000000000000",
            }).ToArray() },
    });

    static JsonElement IndexedEnd(long revision = 0) => Body(new
    { t = "registry", generation = "0123456789abcdef", revision, known = Array.Empty<object>() });

    // The p95 bound runs alone, after the parallel collections, so other tests cannot inflate it (#8978, #9785).
    [Collection(WallClockTimingCollection.Name)]
    public sealed class IndexedTiming(ITestOutputHelper output) : IDisposable
    {
        readonly FleetFindTests t = new(output);

        public void Dispose() => t.Dispose();

        [Fact]
        public async Task Indexed_find_1500_sessions_uses_one_fake_relay_bootstrap_and_projects_only_candidates()
        {
            if (!OperatingSystem.IsWindows()) { return; }
            await using var stream = new OfflineRegistryStream();
            stream.Start(); stream.Start();
            await stream.Baseline(Enumerable.Range(0, 30).Select(m => IndexedFrame(m, 0)).Append(IndexedEnd()).ToArray());
            var clock = new FakeTimeProvider(Started);
            var reader = new RelayFleetRoster(time: clock);
            reader.AttachRegistry(new IndexedConnection(stream));
            var mode = new AgentBridge.Host.Lite.LiteKill(t.root);
            IScopedFleetRoster lite = new LiteFleetRoster(reader.CaptureMessagingConnection, mode, () => "account-a", new());
            var op = new FleetList(t.store, reader, audit: new AgentAuditLog(t.root), messagingRoster: new LookupOnlyRoster(lite))
            { LookupRetryDelay = (_, _) => Task.CompletedTask };
            const string node = "agent_bridge_0000001d00000031";
            var channel = t.Hello(AgentProtocol.ScopeRead);
            var request = Body(new { sessionId = node });
            var endToEnd = Stopwatch.StartNew();
            Assert.Equal("found", JsonSerializer.SerializeToElement(await op.FindAsync(channel, request), Web).GetProperty("result").GetString());
            endToEnd.Stop();
            var samples = new List<double>();
            for (var i = 0; i < 20; i++)
            {
                var watch = Stopwatch.StartNew();
                var reply = JsonSerializer.SerializeToElement(await op.FindAsync(channel, request), Web);
                samples.Add(watch.Elapsed.TotalMilliseconds);
                Assert.Equal("found", reply.GetProperty("result").GetString());
            }
            output.WriteLine($"offline fake relay 1500/30: first={endToEnd.Elapsed.TotalMilliseconds:F3} ms; p95={samples.Order().ElementAt(18):F3} ms; registry-get={stream.Gets} (20 bounded authenticated/audited lookups)");
            Assert.True(samples.Order().ElementAt(18) < 300, "offline id lookup p95 must stay below 300 ms");
            Assert.Equal(1, stream.Gets);
            foreach (var id in new[] { node, node[13..], "0000001d-0000-0031-0000-000000000000" })
            {
                var selected = await lite.ReadForIdAsync(id, null, default);
                Assert.Equal(2, selected.Machines.Count); // The target and the truncated-machine fallback.
                Assert.Equal("found", JsonSerializer.SerializeToElement(FleetList.Find(selected, id, null), Web).GetProperty("result").GetString());
            }
            var pinned = await lite.ReadForIdAsync(node, $"{29:x32}", default);
            Assert.Single(pinned.Machines);
            stream.Change(IndexedFrame(29, 1, delta: true, empty: true));
            var removed = await lite.ReadForIdAsync(node, null, default);
            Assert.Equal("incomplete", JsonSerializer.SerializeToElement(FleetList.Find(removed, node, null), Web).GetProperty("result").GetString());
            stream.Change(IndexedFrame(29, 2, delta: true));
            var readers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => lite.ReadForIdAsync(node, null, default))));
            Assert.All(readers, snapshot => Assert.Equal(2, snapshot.Machines.Count));
            clock.Advance(TimeSpan.FromSeconds(61));
            await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(channel, request));
            stream.Change(IndexedFrame(29, 4, delta: true)); // A gap fences all captures until the one stream-owned resync.
            Assert.Throws<InvalidOperationException>(() => readers[0].CompleteRead(() => new object()));
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
                Task.Run(() => Assert.ThrowsAsync<InvalidOperationException>(() => lite.ReadForIdAsync(node, null, default)))));
            await stream.Baseline(Enumerable.Range(0, 30).Select(m => IndexedFrame(m, 4, at: clock.GetUtcNow())).Append(IndexedEnd(4)).ToArray());
            Assert.Equal(2, stream.Gets);
            Assert.Throws<InvalidOperationException>(() => readers[0].CompleteRead(() => new object()));
            Assert.Equal("found", JsonSerializer.SerializeToElement(await op.FindAsync(channel, request), Web).GetProperty("result").GetString());
            Assert.Equal(2, stream.Gets);
        }
    }

    // #9785: a p95 bound fails under parallel contention, so every fleet.find test that asserts one runs alone (#8978).
    [Theory]
    [InlineData("Indexed_find_1500_sessions_uses_one_fake_relay_bootstrap_and_projects_only_candidates")]
    [InlineData("Indexed_discovery_matches_linear_candidates_on_1500_sessions_and_incomplete_machines")]
    public void A_fleet_find_test_with_a_wall_clock_bound_runs_in_the_wall_clock_collection(string test)
    {
        var method = typeof(FleetFindTests).Assembly.GetTypes().SelectMany(t => t.GetMethods()).Single(m => m.Name == test);
        var collection = method.DeclaringType!.CustomAttributes.SingleOrDefault(a => a.AttributeType == typeof(CollectionAttribute));
        Assert.Equal(WallClockTimingCollection.Name, collection?.ConstructorArguments[0].Value);
    }

    [Fact]
    public void The_machine_index_preserves_lookup_results_for_duplicates_stale_rows_and_machine_pins()
    {
        var row = new FleetSession(Node, "renamed", "errored", Started, SessionId: Uuid);
        var stale = row with { Evidence = SessionEvidence.Read(Body(new { stale = true })) };
        var machines = System.Collections.Immutable.ImmutableArray.Create(
            M("a", true, null, truncated: true),
            M("b", true, null, verified: true) with { Sessions = [row, row, stale] },
            M("c", true, null, verified: true) with { Sessions = [row with { State = "ended" }] },
            M("d", false, null, verified: true) with { Sessions = [row] },
            M("e", true, null) with { Sessions = [row] });
        var index = new FleetMachineIndex(machines);
        foreach (var id in new[] { Node, Node[13..], Uuid, "12345678-90ab-cdef-2222-222222222222", "agent_bridge_fedcba0987654321" })
        foreach (var pin in new string?[] { null, "a", "b", "c", "d", "e", "absent" })
        {
            var full = FleetList.Find(new("account", machines), id, pin);
            var selected = FleetList.Find(new("account", index.Find(id, pin).ToArray()), id, pin);
            Assert.Equal(JsonSerializer.Serialize(full, Web), JsonSerializer.Serialize(selected, Web));
        }
        Assert.Equal(["a", "b", "d", "e"], index.Find(Node, null).Select(m => m.Id));
    }

    [Fact]
    public void An_incrementally_updated_machine_index_matches_a_fresh_build()
    {
        // https://github.com/danswett/agent-bridge/issues/6440: only changed immutable session lists are re-indexed.
        var row = new FleetSession(Node, "renamed", "idle", Started, SessionId: Uuid);
        var other = new FleetSession("agent_bridge_fedcba0987654321", "other", "idle", Started);
        static FleetMachine With(FleetMachine m, params FleetSession[] rows) => m with { Sessions = System.Collections.Immutable.ImmutableList.Create(rows) };
        var before = System.Collections.Immutable.ImmutableArray.Create(
            With(M("a", true, null, truncated: true)), With(M("b", true, null), row, other), With(M("c", true, null), other), With(M("d", true, null), row));
        var previous = new FleetMachineIndex(before);
        var moved = before.SetItem(1, With(before[1], other)).SetItem(2, With(before[2], row, other)).SetItem(3, before[3] with { Online = false });
        var mutable = moved.SetItem(3, moved[3] with { Sessions = new List<FleetSession>() });
        foreach (var after in new[] { moved, mutable, before.RemoveAt(3) })
        {
            var incremental = new FleetMachineIndex(after, previous);
            var fresh = new FleetMachineIndex(after);
            foreach (var id in new[] { Node, Node[13..], Uuid, other.Node, "agent_bridge_0000000000000000" })
            foreach (var pin in new string?[] { null, "a", "b", "c", "d" })
            {
                Assert.Equal(fresh.Find(id, pin), incremental.Find(id, pin));
            }
        }
        Assert.Equal(["a", "c", "d"], new FleetMachineIndex(moved, previous).Find(Node, null).Select(m => m.Id));
    }
}
