using AgentBridge.Host.Fleet;
using AgentBridge.Transport.Tests;
using Xunit;

// #6866 step 4a: the role-seat contracts and the seat request path the host's client uses.
public sealed class RoleSeatContractTests
{
    [Fact]
    public void A_role_name_gives_every_host_the_same_seat_id()
    {
        var id = RoleSeatId.For("SG Quality Lead");
        Assert.Equal(id, RoleSeatId.For("  sg quality lead "));
        Assert.NotEqual(id, RoleSeatId.For("SG Chief"));
        Assert.Equal('4', id[14]);
        Assert.Contains(id[19], "89ab");
        AgentBridge.Roster.RoleId.Parse(id, "roleId");
    }

    // A request in flight when the connection ends fails at once rather than after its 30-second timeout, so a renewal pass is
    // not held up while a binding's lease runs out.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_seat_request_fails_at_once_when_the_connection_ends()
    {
        await using var relay = await TestRelay.StartWithSeatsAsync();
        var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "desk", "host");
        var started = System.Diagnostics.Stopwatch.StartNew();
        var never = host.Relay.SeatRequestAsync(id => new { t = "never-answered", id });
        await host.Relay.DisposeAsync();
        await Assert.ThrowsAsync<IOException>(() => never.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10));
    }
}