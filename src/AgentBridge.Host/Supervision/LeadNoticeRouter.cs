using AgentBridge.Host.Fleet;

namespace AgentBridge.Host.Supervision;

// Where a lead notice goes (#6866 slice 3, audit R10): Session is the exact session it is for, RoleId the seat it was resolved
// through; Undeliverable says why there is none. Never a name.
public sealed record LeadNoticeRoute(string? Session, string? RoleId = null, string? Undeliverable = null);

public static class LeadNoticeRouter
{
    // A launch's leadRoleId goes to the seat's current verified holder, by the fleet.find {roleId} rule; with no verified holder,
    // to the exact recorded lead only while it is live, else nowhere. Without a leadRoleId, the exact lead, as before. No lead: null.
    public static async Task<LeadNoticeRoute?> RouteAsync((string SessionId, string? RoleId)? lead,
        Func<string, CancellationToken, Task<SeatHolder>> readSeat, Func<string, bool> live, CancellationToken ct = default)
    {
        if (lead is not { } known) { return null; }
        if (known.RoleId is not { } roleId) { return new(known.SessionId); }
        string? holder;
        try { holder = FleetList.VerifiedHolder(await readSeat(roleId, ct), roleId); }
        catch (Exception e) when (e is not OutOfMemoryException && (e is not OperationCanceledException || !ct.IsCancellationRequested)) { holder = null; }
        if (holder is not null) { return new(holder, roleId); }
        return live(known.SessionId) ? new(known.SessionId)
            : new(null, roleId, $"no verified holder of seat {roleId}, and the recorded lead is not live");
    }
}
