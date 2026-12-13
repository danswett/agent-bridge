using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

// Owner 13:4x (Dec 12): a host opens a catalog role's seat at launch. A fleet launch that names a seat role (FleetLaunchInput.SeatRole,
// with its catalog kind as DisplayRole) claims that seat for the session once it registers here, the claiming host. The launch itself
// never waits on or fails for the seat: a refused or unavailable claim is logged, and the session runs unseated.
public sealed class RoleSeatLaunchHook
{
    // Launches still waiting to register; bounded, so launches that never register cannot grow it.
    const int MaxPending = 64;
    readonly IRoleSeatClient seats;
    readonly Action<string> log;
    readonly object gate = new();
    readonly OrderedDictionary<Guid, (string Role, string Class)> pending = [];

    public RoleSeatLaunchHook(ISessionLauncher launcher, IRoleSeatClient seats, Action<string> log)
    {
        this.seats = seats;
        this.log = log;
        launcher.RequestRegistered += Registered;
        launcher.RequestFailed += Forget;
        launcher.RequestNotStarted += Forget;
        // Following ended unregistered: a later registration would be the record path's, never this launch's seat.
        launcher.RequestFollowingEnded += (key, _) => Forget(key);
    }

    // Wraps the launcher's named-launch policy (FleetLaunchNames), which every fleet launch passes through.
    public Func<LaunchRequest, string, Func<Task<LaunchResult>>, Task<LaunchResult>> Wrap(
        Func<LaunchRequest, string, Func<Task<LaunchResult>>, Task<LaunchResult>> inner) => async (request, peer, start) =>
    {
        if (request.SeatRole is not { } role || request.SeatClass is not { } kind || !Guid.TryParseExact(request.Request, "D", out var key))
        { return await inner(request, peer, start); }
        lock (gate)
        {
            pending.Remove(key);
            if (pending.Count >= MaxPending) { pending.RemoveAt(0); }   // the oldest
            pending.Add(key, (role, kind));
        }
        var result = await inner(request, peer, start);
        if (result is { Outcome: LaunchOutcome.Started, Session: { } session }) { Registered(key, session); }
        else if (result.Outcome is not LaunchOutcome.Unconfirmed) { Forget(key); }
        return result;
    };

    void Forget(Guid key) { lock (gate) { pending.Remove(key); } }

    // Once per launch: the first registration takes the pending role.
    void Registered(Guid key, string session)
    {
        (string Role, string Class) seat;
        lock (gate) { if (!pending.Remove(key, out seat)) { return; } }
        _ = ClaimAsync(seat.Role, seat.Class, session, key);
    }

    async Task ClaimAsync(string role, string kind, string session, Guid activation)
    {
        var who = session.Length > 8 ? session[..8] : session;
        try
        {
            var claim = await seats.ClaimAsync(role, kind, session, activation, CancellationToken.None);
            log(claim.Error is null ? $"role seat: role={role} session={who} claimed epoch={claim.Epoch}"
                : $"role seat: role={role} session={who} not claimed ({claim.Error}); the session runs unseated");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        { log($"role seat: role={role} session={who} not claimed (unavailable: {e.GetType().Name}); the session runs unseated"); }
    }
}
