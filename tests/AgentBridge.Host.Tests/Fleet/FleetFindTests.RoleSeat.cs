using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

// R2 (#6866): fleet.find { role } resolves a catalog role's seat holder through the relay's seat store, then finds it by its ID.
public sealed partial class FleetFindTests
{
    sealed class Seats(SeatHolder holder, SeatList? all = null) : IRoleSeatClient
    {
        public readonly List<string> Read = [];
        public int ReadAll;
        public Action? OnReadAll;
        public Task<SeatList> ReadAllAsync(CancellationToken ct = default) { ReadAll++; OnReadAll?.Invoke(); return Task.FromResult(all ?? new("unavailable", [])); }
        public Task<SeatClaim> ClaimAsync(string roleName, string roleClass, string sessionId, string activationId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SeatHolder> ReadAsync(string roleName, CancellationToken ct = default) { Read.Add(roleName); return Task.FromResult(holder); }
        public Task<string?> EndAsync(string roleName, string sessionId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    FleetList WithSeats(IRoleSeatClient? seats, params FleetMachine[] machines) => new(store, new Roster(machines), audit: new AgentAuditLog(root))
    { AuditFleetList = audited.Add, LookupRetryDelay = (_, _) => Task.CompletedTask, LogLookup = _ => { }, Seats = seats };

    [Fact]
    public async Task A_role_finds_its_seat_holder_as_by_its_session_id()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, RoleSeatId.For("chief"), Uuid, 3));
        var row = new FleetSession(Node, "Chief", "idle", Started, SessionId: Uuid);

        var result = await Find(WithSeats(seats, DiscoveryMachine("a", row) with { Verified = true }), new { role = "chief" });

        Assert.Equal("found", result.GetProperty("result").GetString());
        Assert.Equal(Node, result.GetProperty("session").GetProperty("node").GetString());
        Assert.Equal(["chief"], seats.Read);
        // R2b: the seat it was resolved through, for the send to carry.
        Assert.Equal((RoleSeatId.For("chief"), 3), (result.GetProperty("seat").GetProperty("roleId").GetString(), result.GetProperty("seat").GetProperty("epoch").GetInt32()));
    }

    [Theory]
    [InlineData("unavailable", null, "seat unavailable")]
    [InlineData(null, null, "has no holder")]
    public async Task A_role_with_no_readable_holder_is_refused(string? error, string? holder, string says)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var op = WithSeats(new Seats(new(error, RoleSeatId.For("chief"), holder, 0)), DiscoveryMachine("a") with { Verified = true });

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(op, new { role = "chief" }));

        Assert.StartsWith("refused: fleet.find role chief", refused.Message);
        Assert.Contains(says, refused.Message);
    }

    [Fact]
    public async Task A_role_mixed_with_another_selector_or_without_a_seat_client_never_reads_a_seat()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, RoleSeatId.For("chief"), Uuid, 1));
        var machine = DiscoveryMachine("a") with { Verified = true };
        foreach (var data in new object[] { new { role = "chief", sessionId = Uuid }, new { role = "not a role" }, new { role = 5 } })
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(seats, machine), data));
            Assert.StartsWith("refused: fleet.find role needs one catalog role name", refused.Message);
        }
        Assert.Empty(seats.Read);
        var pin = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(seats, machine), new { role = "chief", machine = "not-a-device" }));
        Assert.EndsWith("machine must be an exact device ID", pin.Message);
        var wait = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(seats, machine), new { role = "chief", waitMs = -1 }));
        Assert.StartsWith("refused: fleet.find waitMs", wait.Message);
        Assert.Empty(seats.Read);
        var none = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(null, machine), new { role = "chief" }));
        Assert.Equal("refused: fleet.find role: this host reads no role seats", none.Message);
    }
}
