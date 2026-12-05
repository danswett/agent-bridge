using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class FleetFindTests
{
    internal static FleetMachine[] LargeRoster(int total, DateTimeOffset since, bool truncated = false) =>
        Enumerable.Range(0, 10).Select(m => new FleetMachine($"{m:x32}", true,
            Enumerable.Range(0, total / 10).Select(s => new FleetSession($"agent_bridge_{m:x8}{s:x8}",
                $"fixture {m} {s}".PadRight(64, 'x'), "idle", since)).ToImmutableList(),
            Truncated: truncated && m == 0, Verified: true, HasRegistryRecord: true)).ToArray();

    [Theory]
    [InlineData(false, false, "found")]
    [InlineData(true, false, "found")]
    [InlineData(false, true, "unverified")]
    public async Task Truncation_does_not_override_observed_id_trust(bool ownAccount, bool unverified, string expected)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var known = M("a", true, "known", truncated: true, verified: !unverified && !ownAccount)
            with { MessagingTrust = ownAccount ? LiteFleetRoster.Trust : null };
        var op = Op(known, M("b", true, null, truncated: true));
        Assert.Equal(expected, (await Find(op, new { sessionId = Node })).GetProperty("result").GetString());
        var unknown = await Find(op, new { sessionId = "agent_bridge_fedcba0987654321" });
        Assert.Equal("incomplete", unknown.GetProperty("result").GetString());
        Assert.Equal(["a", "b"], unknown.GetProperty("machines").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal("ambiguous", (await Find(Op(known with { Verified = true }, known with { Id = "c", Verified = true }),
            new { sessionId = Node })).GetProperty("result").GetString());
        var offline = known with { Online = false };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Find(Op(offline), new { sessionId = Node }));
    }

    [Fact]
    public void The_index_preserves_duplicates_checks_uuid_binding_and_replaces_removed_rows()
    {
        var row = new FleetSession(Node, "renamed", "idle", Started, SessionId: Uuid);
        var stale = row with { Evidence = SessionEvidence.Read(Body(new { stale = true })) };
        var rows = ImmutableList.Create(row, row, stale, row with { State = "ended" });
        foreach (var id in new[] { Node, Node[13..], Uuid })
        { Assert.Equal(2, FleetSessionIndex.Find(rows, id).Count()); }
        Assert.Empty(FleetSessionIndex.Find(rows, "renamed"));
        Assert.Empty(FleetSessionIndex.Find(rows, "12345678-90ab-cdef-2222-222222222222"));
        Assert.Empty(FleetSessionIndex.Find(ImmutableList.Create(row with { Node = "agent_bridge_fedcba0987654321" }), Uuid));
        Assert.Empty(FleetSessionIndex.Find(rows.RemoveAll(s => s == row), Node));
        var mutable = new List<FleetSession> { row };
        Assert.Single(FleetSessionIndex.Find(mutable, Node));
        mutable.Clear();
        Assert.Empty(FleetSessionIndex.Find(mutable, Node));
    }

    [Fact]
    public void Offline_1500_session_ten_machine_list_and_find_are_bounded_despite_one_truncated_machine()
    {
        var machines = LargeRoster(1500, Started, truncated: true);
        var snapshot = new FleetRosterSnapshot("offline", machines);
        void Lookup()
        {
            var result = JsonSerializer.SerializeToElement(FleetList.Find(snapshot, machines[^1].Sessions[^1].Node, null), ProtocolJson.Options);
            Assert.Equal("found", result.GetProperty("result").GetString());
            Assert.Equal(machines[^1].Id, result.GetProperty("session").GetProperty("machine").GetString());
        }
        void Listing()
        {
            var nodes = new HashSet<string>(StringComparer.Ordinal);
            var pages = FleetList.Pack("offline", machines, true, Started);
            foreach (var page in pages)
            {
                var result = JsonSerializer.SerializeToElement(page, ProtocolJson.Options);
                Assert.True(ProtocolJson.ByteCount(new { re = long.MinValue, ok = true, result }) <= 60_000);
                Assert.Equal(10, result.GetProperty("machines").GetArrayLength());
                Assert.Single(result.GetProperty("machines").EnumerateArray(), m => !m.GetProperty("complete").GetBoolean());
                foreach (var row in result.GetProperty("sessions").EnumerateArray())
                { Assert.True(nodes.Add(row.GetProperty("node").GetString()!)); }
                Assert.Equal(1500, result.GetProperty("page").GetProperty("rows").GetInt32());
            }
            Assert.Equal(1500, nodes.Count);
        }
        Lookup(); Listing();
        var find = new List<double>();
        var list = new List<double>();
        // A fixed, small offline sample; no sockets, live registry, agent processes or load loop.
        for (var i = 0; i < 20; i++)
        {
            var watch = Stopwatch.StartNew(); Lookup(); find.Add(watch.Elapsed.TotalMilliseconds);
            watch.Restart(); Listing(); list.Add(watch.Elapsed.TotalMilliseconds);
        }
        var find95 = find.Order().ElementAt(18);
        var list95 = list.Order().ElementAt(18);
        output.WriteLine($"offline roster core 1500/10 p95: find={find95:F2} ms; list={list95:F2} ms (20 samples; no auth/audit/transport)");
        // Absolute timings are evidence, not a hosted-runner gate (quality/README.md section 3.2).
    }
}
