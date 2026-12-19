using System.Security.Cryptography;
using System.Text;

namespace AgentBridge.Host.Fleet;

// A catalog role's seat ID: the same on every host for the same role name (trimmed, case-insensitive), with no coordination.
// Shaped as a version-4 UUID, which the seat store requires, from SHA-256 of the name.
public static class RoleSeatId
{
    public static string For(string roleName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roleName);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("agent-bridge role seat v1\n" + roleName.Trim().ToLowerInvariant()))[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true).ToString("D");
    }
}

public sealed record SeatClaim(string? Error, string RoleId, int Epoch);
public sealed record SeatHolder(string? Error, string RoleId, string? HolderSessionId, int Epoch)
{
    // The holder a role lookup trusts (fleet.find role, send --role, a seat launch's replaces): a read without error, an active
    // binding's session id, at an epoch the store issued. Anything else is no holder.
    public string? Verified => Error is null && HolderSessionId is { } id && FleetSessionMatch.IsId(id) && Epoch >= 1 ? id : null;
}
// One seat as the relay shows it; HolderSessionId only for an active binding (a pending holder's ID is never a target).
public sealed record SeatView(string RoleId, string RoleClass, string State, string Binding, string? HolderSessionId);
public sealed record SeatList(string? Error, IReadOnlyList<SeatView> Seats);

// What the launch hook and send/find --role (LANE-NATIVE) use; the host's RoleSeatClient (#6866 step 4b) implements it.
public interface IRoleSeatClient
{
    Task<SeatClaim> ClaimAsync(string roleName, string roleClass, string sessionId, string activationId, CancellationToken ct = default);
    Task<SeatHolder> ReadAsync(string roleName, CancellationToken ct = default);
    // Every seat of this account in one relay read (the role roster, fleet.list view "roles").
    Task<SeatList> ReadAllAsync(CancellationToken ct = default);
    Task<string?> EndAsync(string roleName, string sessionId, CancellationToken ct = default);
}
