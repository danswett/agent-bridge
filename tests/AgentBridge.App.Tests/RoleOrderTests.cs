using System.Text.Json;
using AgentBridge.App.Core;
using Xunit;

// R9 (role-ids.md): a session holding a role's seat is listed in the role's place, so a successor takes its
// predecessor's position, pin and group.
public sealed class RoleOrderTests : IDisposable
{
    const string Role = "0f9c2b0e-7d1a-4c55-9a3e-1b2c3d4e5f60";
    static readonly string A = Guid.NewGuid().ToString(), B = Guid.NewGuid().ToString(), C = Guid.NewGuid().ToString(), D = Guid.NewGuid().ToString();
    readonly string folder = Path.Combine(Path.GetTempPath(), "abr-" + Guid.NewGuid().ToString("N"));
    string FilePath => Path.Combine(folder, "order.json");
    static OrderEntry E(string id) => new("local", Make.Session(id));
    static string K(string id) => E(id).Key;
    static Dictionary<string, string> Holds(string session) => new() { [session] = Role };
    static string[] Ids(IEnumerable<OrderEntry> rows) => [.. rows.Select(e => e.Session.Id)];

    // Lists the rows in this order: the first arrangement sorts new ones by their activity.
    static void Line(SessionOrder order, params string[] ids)
    {
        order.Arrange([.. ids.Select(E)]);
        for (var i = 1; i < ids.Length; i++) { Assert.True(order.Place(K(ids[i]), K(ids[i - 1]), after: true)); }
        Assert.Equal(ids, Ids(order.Arrange([.. ids.Select(E)]).Sessions));
    }
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); } }

    [Fact]
    public void Holders_keep_only_active_well_formed_seats_held_once()
    {
        var two = Guid.NewGuid().ToString();
        var seats = JsonDocument.Parse($$"""
            [
              { "roleId": "{{Role}}", "binding": { "state": "active", "holderSessionId": "{{A.ToUpperInvariant()}}" } },
              { "roleId": "{{Guid.NewGuid()}}", "binding": { "state": "noHolder" } },
              { "roleId": "NOT-A-ROLE", "binding": { "state": "active", "holderSessionId": "{{B}}" } },
              { "roleId": "{{Guid.NewGuid()}}", "binding": { "state": "active", "holderSessionId": "not-a-session" } },
              { "roleId": "{{Guid.NewGuid()}}", "binding": { "state": "active", "holderSessionId": "{{two}}" } },
              { "roleId": "{{Guid.NewGuid()}}", "binding": { "state": "active", "holderSessionId": "{{two}}" } },
              { "binding": null }, 7
            ]
            """).RootElement;
        var holders = RoleSeats.HoldersFrom(seats);
        Assert.Equal(Role, Assert.Single(holders, p => p.Key == A).Value);
        Assert.Single(holders);
        Assert.Empty(RoleSeats.HoldersFrom(JsonDocument.Parse("{}").RootElement));
    }

    [Fact]
    public void A_successor_takes_its_predecessors_place_and_group()
    {
        var order = new SessionOrder(FilePath);
        order.SetHolders(Holds(A));
        Line(order, A, B, C);
        Assert.True(order.Move(K(A), 1));
        var id = order.Groups.Create("Work");
        order.Groups.SetGroup(K(A), id);
        Assert.Equal([A, B, C], Ids(order.Arrange([E(A), E(B), E(C)]).Sessions));

        order.Ended("local", Make.Session(A));
        Assert.True(order.SetHolders(Holds(D)));
        var after = order.Arrange([E(B), E(C), E(D)]);
        Assert.Equal([D, B, C], Ids(after.Sessions));
        Assert.Equal(id, order.Groups.GroupOf(K(D)));

        // The role's row, not the session's, is what is kept.
        var again = new SessionOrder(FilePath);
        again.SetHolders(Holds(D));
        Assert.Equal([D, B, C], Ids(again.Arrange([E(B), E(C), E(D)]).Sessions));
        Assert.Equal(id, again.Groups.GroupOf(K(D)));
    }

    [Fact]
    public void A_successor_keeps_its_predecessors_pin_and_moves_as_the_role()
    {
        var order = new SessionOrder(null);
        order.SetHolders(Holds(A));
        order.Arrange([E(A), E(B), E(C)]);
        order.SetPinned(K(A), true);
        order.SetPinned(K(B), true);
        order.Arrange([E(A), E(B), E(C)]);
        order.Ended("local", Make.Session(A));
        order.SetHolders(Holds(D));
        var after = order.Arrange([E(B), E(C), E(D)]);
        Assert.Equal([D, B], Ids(after.Pinned));
        Assert.True(order.IsPinned(K(D)));
        Assert.True(order.Move(K(D), 1));
        Assert.Equal([B, D], Ids(order.Arrange([E(B), E(C), E(D)]).Pinned));
        order.SetPinned(K(D), false);
        Assert.Equal([D, C], Ids(order.Arrange([E(B), E(C), E(D)]).Sessions));
    }

    [Fact]
    public void A_first_holder_keeps_its_own_row_and_a_later_one_gives_its_own_up()
    {
        var order = new SessionOrder(null);
        Line(order, A, B, C);
        Assert.True(order.Move(K(A), 2));

        // First seen holding the role: its own row becomes the role's, where it was.
        order.SetHolders(Holds(A));
        Assert.Equal([B, C, A], Ids(order.Arrange([E(A), E(B), E(C)]).Sessions));
        var id = order.Groups.Create("Work");
        order.Groups.SetGroup(K(A), id);

        // D, listed on its own first and moved last, takes the seat: the role's place (its group) wins, D's own row goes.
        order.Ended("local", Make.Session(A));
        order.Arrange([E(B), E(C), E(D)]);
        Assert.True(order.Move(K(D), 2));
        Assert.Equal([B, C, D], Ids(order.Arrange([E(B), E(C), E(D)]).Sessions));
        order.SetHolders(Holds(D));
        Assert.Equal([D, B, C], Ids(order.Arrange([E(B), E(C), E(D)]).Sessions));
        Assert.Equal(id, order.Groups.GroupOf(K(D)));
    }

    // #8199: the place and pin a first holder brings roam under the role's key, so another device that lists the session
    // as the role draws them without waiting for the next edit.
    [Fact]
    public void A_first_holders_place_and_pin_roam_under_the_role()
    {
        var order = new SessionOrder(null);
        Line(order, A, B, C);
        Assert.True(order.Move(K(B), 1));
        order.SetPinned(K(A), true);
        var edits = 0;
        order.OwnEdited += () => edits++;
        order.SetHolders(Holds(A));
        order.Arrange([E(A), E(B), E(C)]);

        var other = new SessionOrder(null);
        other.SetHolders(Holds(A));
        other.Arrange([E(C), E(B), E(A)]);
        // New rows that tie on activity sort by id, so the other device's own C-before-B is placed, not left to the GUIDs.
        Assert.True(other.Place(K(B), K(C), after: true));
        other.SyncStore().ApplyBatch(order.SyncStore().Read());
        var drawn = other.Arrange([E(A), E(B), E(C)]);
        Assert.Equal([A], Ids(drawn.Pinned));
        Assert.Equal([C, B], Ids(drawn.Sessions));
        Assert.True(edits > 0);
    }

    // Copilot review (#8448): a role register already staged from another device is the role's; adopting a pinned holder
    // must not project over it with a newer counter that the batch would then keep.
    [Fact]
    public void A_staged_role_register_is_not_overwritten_when_a_pinned_holder_is_adopted()
    {
        var other = new SessionOrder(null);
        other.SetHolders(Holds(A));
        Line(other, A, B, C);
        Assert.True(other.Move(K(A), 1));
        var roamed = other.SyncStore().Read();

        var order = new SessionOrder(null);
        Line(order, A, B, C);
        order.SetPinned(K(A), true);
        order.SyncStore().Write(roamed);
        order.SetHolders(Holds(A));
        order.Arrange([E(A), E(B), E(C)]);
        order.SyncStore().ApplyBatch(roamed);
        var drawn = order.Arrange([E(A), E(B), E(C)]);
        Assert.Empty(drawn.Pinned);
        Assert.Equal([B, A, C], Ids(drawn.Sessions));
    }

    // #8242 review: the role seats read are one account's, so a pin under the next account is its session's, not that role's.
    [Fact]
    public void An_account_switch_drops_the_role_holders_read_for_the_account_before()
    {
        var order = new SessionOrder(null);
        order.UseAccount("1");
        order.SetHolders(Holds(A));
        order.UseAccount("2");
        order.SetPinned(K(A), true);
        order.SetHolders(new Dictionary<string, string>());
        Assert.True(order.IsPinned(K(A)));
        Assert.False(order.IsPinned(SessionOrder.KeyOf(RoleSeats.RoleHost, Role)));
    }
}
