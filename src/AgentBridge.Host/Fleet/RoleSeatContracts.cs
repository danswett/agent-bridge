namespace AgentBridge.Host.Fleet;

// The host's role-seat client (#6866; ROSTER step 4, RoleSeatClient implements it): a catalog role's seat is opened if missing and
// claimed for a session, read for its holder, and ended. Error codes are the seat store's: held, stale, closed, killed, busy,
// unknown, unavailable, not-allowed. RoleId is the role name's deterministic seat id (RoleSeatId.For); a holder carries no host.
public sealed record SeatClaim(string? Error, Guid RoleId, long Epoch);
public sealed record SeatHolder(string? Error, Guid RoleId, string? HolderSessionId, long Epoch);

public interface IRoleSeatClient
{
    // roleClass is the catalog kind (lead, builder, reviewer, helper); activationId names this launch, so a retry is the same claim.
    Task<SeatClaim> ClaimAsync(string roleName, string roleClass, string sessionId, Guid activationId, CancellationToken ct);
    Task<SeatHolder> ReadAsync(string roleName, CancellationToken ct);
    Task EndAsync(string roleName, string sessionId, CancellationToken ct);
}
