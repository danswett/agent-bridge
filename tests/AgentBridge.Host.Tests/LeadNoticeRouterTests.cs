using AgentBridge.Host.Fleet;
using AgentBridge.Host.Supervision;
using Xunit;

// #6866 slice 3 (audit R10): a lead notice goes through the launch's leadRoleId to the seat's current verified holder.
public sealed class LeadNoticeRouterTests
{
    const string Lead = "11111111-1111-4111-8111-111111111111", Successor = "22222222-2222-4222-8222-222222222222";
    static readonly string RoleId = RoleSeatId.For("SG Quality Lead");

    static Func<string, CancellationToken, Task<SeatHolder>> Seat(Func<SeatHolder> read) => (_, _) => Task.FromResult(read());

    [Fact]
    public async Task A_seat_that_changed_hands_routes_the_notice_to_its_successor_not_the_recorded_lead()
    {
        var holder = Lead;
        var asked = new List<string>();
        Func<string, CancellationToken, Task<SeatHolder>> read = (id, _) => { asked.Add(id); return Task.FromResult(new SeatHolder(null, id, holder, 1)); };
        Assert.Equal(new LeadNoticeRoute(Lead, RoleId), await LeadNoticeRouter.RouteAsync((Lead, RoleId), read, _ => true));
        holder = Successor;
        Assert.Equal(new LeadNoticeRoute(Successor, RoleId), await LeadNoticeRouter.RouteAsync((Lead, RoleId), read, _ => true));
        Assert.Equal([RoleId, RoleId], asked);
    }

    public static TheoryData<string, SeatHolder?> Unverified => new()
    {
        { "no holder", new SeatHolder(null, RoleSeatId.For("SG Quality Lead"), null, 2) },
        { "read error", new SeatHolder("unavailable", RoleSeatId.For("SG Quality Lead"), null, 0) },
        { "not a session id", new SeatHolder(null, RoleSeatId.For("SG Quality Lead"), "quality lead", 1) },
        { "never claimed", new SeatHolder(null, RoleSeatId.For("SG Quality Lead"), Successor, 0) },
        { "another seat", new SeatHolder(null, RoleSeatId.For("SG Other Lead"), Successor, 1) },
        { "read throws", null },
    };

    [Theory]
    [MemberData(nameof(Unverified))]
    public async Task Without_a_verified_holder_only_the_exact_recorded_lead_while_live_otherwise_undeliverable(string _, SeatHolder? seat)
    {
        var read = Seat(() => seat ?? throw new InvalidOperationException("relay gone"));
        Assert.Equal(new LeadNoticeRoute(Lead), await LeadNoticeRouter.RouteAsync((Lead, RoleId), read, id => id == Lead));
        var dead = await LeadNoticeRouter.RouteAsync((Lead, RoleId), read, _ => false);
        Assert.Equal((null, RoleId), (dead!.Session, dead.RoleId));
        Assert.Contains($"no verified holder of seat {RoleId}", dead.Undeliverable);
    }

    [Fact]
    public async Task Without_a_lead_role_id_the_exact_lead_is_unchanged_and_no_seat_is_read()
    {
        var read = Seat(() => throw new InvalidOperationException("must not read"));
        Assert.Equal(new LeadNoticeRoute(Lead), await LeadNoticeRouter.RouteAsync((Lead, null), read, _ => false));
        Assert.Null(await LeadNoticeRouter.RouteAsync(null, read, _ => true));
    }

    [Fact]
    public async Task The_callers_cancellation_is_not_read_as_no_holder()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LeadNoticeRouter.RouteAsync((Lead, RoleId),
            (_, ct) => Task.FromCanceled<SeatHolder>(ct), _ => true, cancelled.Token));
    }
}
