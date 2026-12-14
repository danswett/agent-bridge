using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

// The agent-readable role roster (design/role-roster.md, seat-based, Eng ruling Dec 13): fleet.list {view:"roles", roles:[...]}
// reads the relay's seats once and takes ONE scoped registry snapshot, then answers one row per requested role in request order.
// Only a found row carries a session's typed IDs; no row carries a name. Nothing is kept: a later answer is another read.
public sealed partial class FleetList
{
    public const int MaxRoleView = 64;

    // Every input is checked before any read; a refusal never echoes what the caller sent.
    static List<string> RoleView(JsonElement data)
    {
        static InvalidOperationException Refuse(string why) => new($"refused: fleet.list view roles {why}");
        if (data.EnumerateObject().Any(p => p.Name is not ("view" or "roles"))) { throw Refuse("takes only view and roles"); }
        if (data.GetProperty("view") is not { ValueKind: JsonValueKind.String } view || view.GetString() != "roles") { throw Refuse("is the only view"); }
        if (!data.TryGetProperty("roles", out var roles) || roles.ValueKind != JsonValueKind.Array || roles.GetArrayLength() is 0 or > MaxRoleView)
        { throw Refuse($"needs roles: 1 to {MaxRoleView} catalog role names"); }
        var names = new List<string>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in roles.EnumerateArray())
        {
            var name = role.ValueKind == JsonValueKind.String ? role.GetString() : null;
            if (name is null || !LaunchProtocol.IsRole(name)) { throw Refuse("takes only catalog role names (letters, digits and hyphens, up to 64)"); }
            if (!ids.Add(RoleSeatId.For(name))) { throw Refuse("names a role twice"); }
            names.Add(name);
        }
        return names;
    }

    async Task<object> RolesAsync(JsonElement data, AgentCredential caller, CancellationToken ct)
    {
        var roles = RoleView(data);
        if (Seats is null) { throw new InvalidOperationException("refused: fleet.list view roles: this host reads no role seats"); }
        if (RoutingRoster is not IScopedFleetRoster scoped) { throw new InvalidOperationException("refused: fleet.list view roles needs an authenticated account-scoped registry"); }
        // The registry snapshot first, so its connection, account and scope fence covers the seat read too, and fresh through to
        // completion (a lagging or superseded publication could make a live holder look offline): any change refuses every row.
        using var fresh = RegistryReads.Scope(true);
        var snapshot = await scoped.ReadScopedAsync(ct);
        if (string.IsNullOrWhiteSpace(snapshot.FleetScope)) { throw new InvalidOperationException("refused: fleet.list view roles has no authenticated account scope"); }
        var seats = await Seats.ReadAllAsync(ct);
        if (seats.Error is { } why) { throw new InvalidOperationException($"refused: fleet.list view roles: seats {why}"); }
        var now = (time ?? TimeProvider.System).GetUtcNow();
        return snapshot.CompleteRead(() => Complete(caller, new
        {
            fleetScope = snapshot.FleetScope,
            roles = roles.Select(r => RoleRow(r, seats.Seats, snapshot.Machines, now)).ToList(),
        }));
    }

    static RoleRowView RoleRow(string role, IReadOnlyList<SeatView> seats, IReadOnlyList<FleetMachine> machines, DateTimeOffset now)
    {
        var roleId = RoleSeatId.For(role);
        if (seats.FirstOrDefault(s => s.RoleId == roleId) is not { } seat) { return new(role, roleId, null, "notOpen"); }
        // A closing or closed seat routes to no one; a pending (quiescing) binding is never a target, so it shows no IDs.
        if (seat.State != "open") { return new(role, roleId, seat.State, "closed"); }
        if (seat.Binding == "quiescing") { return new(role, roleId, seat.State, "quiescing"); }
        if (seat.Binding != "active" || seat.HolderSessionId is not { } holder || !FleetSessionMatch.IsId(holder)) { return new(role, roleId, seat.State, "noHolder"); }

        var hits = machines.SelectMany(m => FleetSessionIndex.Find(m.Sessions, holder).Select(s => (Machine: m, Session: s))).ToList();
        var live = hits.Where(h => h.Machine.Online).ToList();
        // Found needs one uniquely verified live holder; two live matches, or an unverified one, cannot be told apart (incomplete).
        if (live.Count == 1 && (live[0].Machine.Verified || live[0].Machine.MessagingTrust == LiteFleetRoster.Trust))
        {
            var (m, s) = live[0];
            return new(role, roleId, seat.State, "found", new RoleSession(s.Id ?? s.Node, s.Node, m.Id, s.State, s.Since, s.Model));
        }
        if (live.Count > 0) { return new(role, roleId, seat.State, "incomplete"); }
        // No live match: offline when a row shows it on an offline machine or every counted machine covers; else coverage is unknown.
        var counted = machines.Where(x => !FleetLookupOutcome.Lapsed(x, now)).ToList();
        var covered = hits.Count > 0 || counted.Count > 0 && counted.All(FleetLookupOutcome.Covers);
        return new(role, roleId, seat.State, covered ? "offline" : "incomplete");
    }

    sealed record RoleRowView(string Role, string RoleId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? State,
        string Result,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RoleSession? Session = null);

    sealed record RoleSession(string Id, string? Node, string Machine, string State, DateTimeOffset Since,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model);
}
