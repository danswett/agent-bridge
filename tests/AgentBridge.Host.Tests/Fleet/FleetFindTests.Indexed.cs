using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class FleetFindTests
{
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
        var mode = new AgentBridge.Host.Lite.LiteKill(root);
        IScopedFleetRoster lite = new LiteFleetRoster(reader.CaptureMessagingConnection, mode, () => "account-a", new());
        var op = new FleetList(store, reader, audit: new AgentAuditLog(root), messagingRoster: new LookupOnlyRoster(lite));
        const string node = "agent_bridge_0000001d00000031";
        var channel = Hello(AgentProtocol.ScopeRead);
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
}
