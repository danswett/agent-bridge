using System.Security.Cryptography;
using System.Text.Json;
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

    // A seat named directly (send --role-id): only the store's own form, a lowercase "D" version-4 UUID with the RFC variant.
    public static bool IsCanonical(string? roleId) =>
        AgentBridge.Protocol.FleetSessionId.IsCanonical(roleId) && roleId![14] == '4' && roleId[19] is '8' or '9' or 'a' or 'b';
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

// A typed subject's custody (#6865, roster-custody-index.md): Outcome is "assigned" (RoleId's seat holds it; its holder now, if any),
// "noMatch" (released or never assigned) or "unknown" (expired without a release, or unreadable). Only the first two are decisions.
// Account: the account whose relay connection answered both reads (gpt #7216 P1), so a caller can keep its later reads to it;
// Current: whether that same connection is still the one attached, so a caller can refuse once it has been replaced.
public sealed record CustodyHolder(string? Error, string Outcome, string? RoleId, string? HolderSessionId, int Epoch, long Revision, string? Account = null,
    Func<bool>? Current = null);

// A class's seats at one store read (#6866): Open is the seat's state, HolderSessionId only an active binding's, and a load count
// the relay did not give is null (unknown), never zero.
public sealed record ClassSeat(string RoleId, bool Open, string? HolderSessionId, int Epoch, int? AssignedSubjects, int? QueuedMessages);
public sealed record ClassSeats(string? Error, IReadOnlyList<ClassSeat> Seats);

// What the launch hook and send/find --role (LANE-NATIVE) use; the host's RoleSeatClient (#6866 step 4b) implements it.
public interface IRoleSeatClient
{
    Task<SeatClaim> ClaimAsync(string roleName, string roleClass, string sessionId, string activationId, CancellationToken ct = default);
    Task<SeatHolder> ReadAsync(string roleName, CancellationToken ct = default);

    // The holder of a seat named by its canonical ID; a client that cannot read one by ID says so.
    Task<SeatHolder> ReadIdAsync(string roleId, CancellationToken ct = default) => Task.FromResult(new SeatHolder("unavailable", roleId, null, 0));
    // Every seat of this account in one relay read (the role roster, fleet.list view "roles").
    Task<SeatList> ReadAllAsync(CancellationToken ct = default);
    Task<string?> EndAsync(string roleName, string sessionId, CancellationToken ct = default);

    // The custody of `subject` (a relay subject object) in roleClass, and that seat's holder; a client that cannot read custody says so.
    Task<CustodyHolder> ResolveCustodyAsync(string roleClass, JsonElement subject, CancellationToken ct = default) =>
        Task.FromResult(new CustodyHolder("unavailable", "unknown", null, null, 0, 0));

    // Every seat of roleClass with its load, at one store view; a client that cannot read them says so.
    Task<ClassSeats> ReadClassAsync(string roleClass, CancellationToken ct = default) => Task.FromResult(new ClassSeats("unavailable", []));
}
