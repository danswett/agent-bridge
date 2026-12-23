using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

// The agent-readable role roster (design/role-roster.md, Eng ruling Dec 13): fleet.list {view:"roles"} answers one row per role from
// one seat read and one scoped registry snapshot. Only found carries IDs; no row carries a name.
public sealed partial class FleetFindTests
{
    const string Other = "22345678-90ab-cdef-1111-111111111111";

    static SeatView Seat(string role, string binding = "active", string? holder = Uuid, string state = "open") =>
        new(RoleSeatId.For(role), "lead", state, binding, binding == "active" ? holder : null);

    sealed class CountingRoster(FleetRosterSnapshot snapshot) : IScopedFleetRoster
    {
        public int Reads;
        public readonly List<bool> Fresh = [];
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) { Reads++; Fresh.Add(RegistryReads.FreshRequested); return Task.FromResult(snapshot); }
    }

    async Task<JsonElement> Roles(IRoleSeatClient? seats, CountingRoster roster, object data) => JsonSerializer.SerializeToElement(
        await new FleetList(store, roster, audit: new AgentAuditLog(root)) { AuditFleetList = audited.Add, Seats = seats }.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(data)), Web);

    static string[] Results(JsonElement answer) => answer.GetProperty("roles").EnumerateArray().Select(r => r.GetProperty("result").GetString()!).ToArray();

    [Fact]
    public async Task A_role_view_answers_every_role_in_order_from_one_seat_read_and_one_snapshot_with_ids_only_when_found()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, "", null, 0), new(null, [Seat("chief"), Seat("quality", "noHolder"), Seat("eng", "quiescing"), Seat("ops", state: "closing")]));
        var roster = new CountingRoster(new("account-a", [DiscoveryMachine("a", new FleetSession(Node, "Chief", "idle", Started, SessionId: Uuid, Model: "m")) with { Verified = true, Name = "Desk" }]));

        var answer = await Roles(seats, roster, new { view = "roles", roles = new[] { "quality", "chief", "eng", "ops", "absent" } });

        Assert.Equal(["noHolder", "found", "quiescing", "closed", "notOpen"], Results(answer));
        Assert.Equal(["quality", "chief", "eng", "ops", "absent"], answer.GetProperty("roles").EnumerateArray().Select(r => r.GetProperty("role").GetString()));
        var found = answer.GetProperty("roles")[1].GetProperty("session");
        Assert.Equal((Node, "a", "m"), (found.GetProperty("node").GetString(), found.GetProperty("machine").GetString(), found.GetProperty("model").GetString()));
        Assert.DoesNotContain("Chief", answer.GetRawText());
        Assert.DoesNotContain("Desk", answer.GetRawText());
        Assert.Single(answer.GetProperty("roles").EnumerateArray(), r => r.TryGetProperty("session", out _));
        Assert.Equal((1, 1, "account-a"), (seats.ReadAll, roster.Reads, answer.GetProperty("fleetScope").GetString()));
        Assert.Equal([true], roster.Fresh); // the latest publication only: a lagging one could show a live holder offline
    }

    // Found needs one uniquely verified live holder: two live matches or an unverified one are incomplete, as is unknown coverage.
    [Fact]
    public async Task A_holder_that_is_not_uniquely_verified_and_live_is_incomplete_or_offline_never_found()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        FleetSession Row(string id) => new("agent_bridge_" + id.Replace("-", "")[..16], null, "idle", Started, SessionId: id);
        var seats = new Seats(new(null, "", null, 0), new(null, [Seat("two"), Seat("unverified", holder: Other), Seat("gone", holder: "32345678-90ab-cdef-1111-111111111111")]));
        var twice = new CountingRoster(new("account-a", [DiscoveryMachine("a", Row(Uuid)) with { Verified = true }, DiscoveryMachine("b", Row(Uuid), Row(Other)) with { Verified = false }]));
        Assert.Equal(["incomplete", "incomplete", "incomplete"], Results(await Roles(seats, twice, new { view = "roles", roles = new[] { "two", "unverified", "gone" } })));

        var covered = new CountingRoster(new("account-a", [DiscoveryMachine("a", Row(Uuid)) with { Verified = true }, new FleetMachine("b", false, [Row(Other)], Verified: true, HasRegistryRecord: true)]));
        Assert.Equal(["found", "offline", "incomplete"], Results(await Roles(seats, covered, new { view = "roles", roles = new[] { "two", "unverified", "gone" } })));
        var every = new CountingRoster(new("account-a", [DiscoveryMachine("a", Row(Uuid)) with { Verified = true }]));
        Assert.Equal(["offline"], Results(await Roles(seats, every, new { view = "roles", roles = new[] { "gone" } })));
    }

    [Fact]
    public async Task A_bad_role_view_is_refused_before_any_read_and_a_seat_or_connection_failure_refuses_the_whole_read()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, "", null, 0), new(null, [Seat("chief")]));
        var roster = new CountingRoster(new("account-a", [DiscoveryMachine("a") with { Verified = true }]));
        foreach (var data in new object[] { new { view = "roles", roles = new[] { "chief" }, include = "content" }, new { view = "names", roles = new[] { "chief" } },
            new { view = "roles", roles = Array.Empty<string>() }, new { view = "roles", roles = new[] { "chief", "Chief" } }, new { view = "roles", roles = new[] { "not a role" } },
            new { view = "roles", roles = Enumerable.Range(0, 65).Select(i => $"r{i}").ToArray() }, new { view = "roles", roles = new[] { "chief" }, machine = "a" } })
        {
            Assert.StartsWith("refused: fleet.list view roles ", (await Assert.ThrowsAsync<InvalidOperationException>(() => Roles(seats, roster, data))).Message);
        }
        Assert.Equal((0, 0), (seats.ReadAll, roster.Reads));

        var request = new { view = "roles", roles = new[] { "chief" } };
        Assert.Equal("refused: fleet.list view roles: this host reads no role seats", (await Assert.ThrowsAsync<InvalidOperationException>(() => Roles(null, roster, request))).Message);
        Assert.Equal("refused: fleet.list view roles: seats unavailable", (await Assert.ThrowsAsync<InvalidOperationException>(() => Roles(new Seats(new(null, "", null, 0)), roster, request))).Message);
        // The snapshot is taken before the seat read, so its connection fence covers that read: a change refuses the whole answer.
        var order = new List<string>();
        var changed = new CountingRoster(new("account-a", [DiscoveryMachine("a") with { Verified = true }])
        { Completion = _ => { order.Add($"complete fresh {RegistryReads.FreshRequested}"); throw new InvalidOperationException("refused: the connection changed"); } });
        var watched = new Seats(new(null, "", null, 0), new(null, [Seat("chief")])) { OnReadAll = () => order.Add($"seats after {changed.Reads} snapshot") };
        Assert.Equal("refused: the connection changed", (await Assert.ThrowsAsync<InvalidOperationException>(() => Roles(watched, changed, request))).Message);
        Assert.Equal(["seats after 1 snapshot", "complete fresh True"], order);
    }
}
