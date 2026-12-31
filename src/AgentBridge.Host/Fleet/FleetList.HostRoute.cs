namespace AgentBridge.Host.Fleet;

public sealed partial class FleetList
{
    // #10434: the host's own send to a role (the compaction-cap alert), routed as fleet.find { role } routes an agent's: the seat's holder
    // now, found by its ID on one live machine, and the seat it went through, so the relay admits the put only for that seat.
    // Throws a refusal when the role cannot be routed now (a seat or registry it cannot read, a holder not reachable), so the caller
    // tries again; null only when the role provably has no holder (an empty seat, or its holder proven ended). Never by name or to another session.
    internal async Task<(string Machine, string Session, Lite.RoleSeatPut Seat)?> RouteRoleAsync(string role, CancellationToken ct)
    {
        if (RoutingRoster is not IScopedFleetRoster scoped) { throw new InvalidOperationException("refused: fleet.find needs an authenticated account-scoped registry"); }
        if (Seats is null) { throw new InvalidOperationException("refused: fleet.find role: this host reads no role seats"); }
        var seat = await Seats.ReadAsync(role, ct);
        if (seat.Error is { } why) { throw new InvalidOperationException($"refused: fleet.find role {role}: seat {why}"); }
        if (seat.HolderSessionId is not { } holder || !FleetSessionMatch.IsId(holder) || seat.Epoch < 1) { return null; }
        using var pin = RegistryReads.PinAccount();
        using var fresh = RegistryReads.Scope(true);
        var snapshot = await scoped.ReadForIdAsync(holder, null, ct);
        if (string.IsNullOrWhiteSpace(snapshot.FleetScope)) { throw new InvalidOperationException("refused: fleet.find has no authenticated account scope"); }
        var outcome = "unavailable";
        FindSession? row = null;
        var found = snapshot.CompleteRead(() => Find(snapshot, holder, null, (time ?? TimeProvider.System).GetUtcNow(), out outcome, out row, false));
        if (found is FindRefusal refused) { throw new InvalidOperationException(refused.Reason); }
        if (outcome == "notFound") { return null; }
        if (outcome != "found" || row is null) { throw new InvalidOperationException($"refused: fleet.find role {role}: its holder is {outcome}"); }
        return (row.Machine, holder, new Lite.RoleSeatPut(seat.RoleId, seat.Epoch, holder));
    }
}
