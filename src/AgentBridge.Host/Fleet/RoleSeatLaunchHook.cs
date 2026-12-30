using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

// Owner 13:4x (Dec 12): a host opens a catalog role's seat at launch. A fleet launch that names a seat role (FleetLaunchInput.SeatRole,
// with its catalog kind as DisplayRole) claims that seat for the session once it registers here, the claiming host. The launch itself
// never waits on or fails for the seat: a refused or unavailable claim is logged, and the session runs unseated.
public sealed class RoleSeatLaunchHook
{
    // The host seat client's claim (ROSTER's RoleSeatClient.ClaimAsync): role name, catalog kind, session id and a canonical v4
    // activation id, answered with the store's error code (null when claimed) and the seat epoch. retry: a retry of this activation's
    // earlier claim, which the client fences so it never retakes a seat vacated since (r5092206176).
    public delegate Task<(string? Error, int Epoch)> Claim(string roleName, string roleClass, string sessionId, string activationId, bool retry, CancellationToken ct);
    // The host seat client's end (RoleSeatClient.EndAsync): seat-end for the binding the relay holds for that session under that
    // activation, answered with the store's error code (null when ended; "stale" when the binding is gone or another activation's).
    public delegate Task<string?> End(string roleName, string sessionId, string activationId, CancellationToken ct);

    // Launches still waiting to register; bounded, so launches that never register cannot grow it.
    const int MaxPending = 64;
    readonly Claim claim;
    readonly Action<string> log;
    readonly object gate = new();
    readonly OrderedDictionary<Guid, (string Role, string Class, string Activation)> pending = [];

    // The relay refuses a claim "not-allowed" until this host's published registry carries the session, so that is retried.
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(5);
    const int Attempts = 12;
    readonly Func<TimeSpan, Task> delay;
    // How often a seated session's exact process (pid and start time) is checked for its end.
    public static readonly TimeSpan WatchEvery = TimeSpan.FromSeconds(10);
    readonly End? end;
    readonly Func<string, SessionProcess?>? processOf;
    readonly Func<SessionProcess, bool>? processEnded;

    // end, processOf and processEnded together: the seat a session took here is ended (the stop proof a successor waits for,
    // roster-seats-phase1.md Succession) once that exact process has ended, and resent until the relay confirms it. Never
    // inferred from the session leaving discovery or from silence.
    public RoleSeatLaunchHook(ISessionLauncher launcher, Claim claim, Action<string> log, Func<TimeSpan, Task>? delay = null,
        End? end = null, Func<string, SessionProcess?>? processOf = null, Func<SessionProcess, bool>? processEnded = null)
    {
        this.claim = claim;
        this.log = log;
        this.delay = delay ?? (wait => Task.Delay(wait));
        (this.end, this.processOf, this.processEnded) = (end, processOf, processEnded);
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
            // The seat store wants a canonical v4 activation id; a launch key may be derived, so each launch gets its own.
            pending.Add(key, (role, kind, Guid.NewGuid().ToString("D")));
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
        (string Role, string Class, string Activation) seat;
        lock (gate) { if (!pending.Remove(key, out seat)) { return; } }
        _ = ClaimAsync(seat.Role, seat.Class, session, seat.Activation);
    }

    async Task ClaimAsync(string role, string kind, string session, string activation)
    {
        var who = session.Length > 8 ? session[..8] : session;
        // The exact process that holds the seat, captured at registration while it runs and before the claim, which can retry
        // for about a minute: a process that ends during the claim is still the one whose end is reported. A later process of
        // the same session (a resume) is a new activation, and its own launch claims afresh.
        SessionProcess? bound = null;
        try { bound = processOf?.Invoke(session); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"role seat: role={role} session={who} process lookup failed ({e.GetType().Name})"); }
        // An unavailable or unknown claim (a lost reply, or a commit the store could not confirm) may have committed: it is retried
        // with the same activation, which the client adopts if it did, and if it stays uncertain the exit is still watched, its end
        // fenced to this activation.
        var uncertain = false;
        async Task<(string? Error, int Epoch)> Attempt(bool retry)
        {
            try { var c = await claim(role, kind, session, activation, retry, CancellationToken.None); uncertain |= c.Error is "unavailable" or "unknown"; return c; }
            catch (Exception e) when (e is not OutOfMemoryException) { uncertain = true; return ($"unavailable: {e.GetType().Name}", 0); }
        }
        static bool Retried(string? e) => e is "not-allowed" or "unavailable" or "unknown" || e?.StartsWith("unavailable:", StringComparison.Ordinal) == true;
        var (error, epoch) = await Attempt(retry: false);
        for (var attempt = 1; Retried(error) && attempt < Attempts; attempt++)
        {
            await delay(RetryEvery);
            (error, epoch) = await Attempt(retry: true);
        }
        log(error is null ? $"role seat: role={role} session={who} claimed epoch={epoch}"
            : $"role seat: role={role} session={who} not claimed ({error}); the session runs unseated");
        if (error is not null && !uncertain) { return; }
        await EndWhenExitedAsync(role, session, activation, who, bound);
    }

    async Task EndWhenExitedAsync(string role, string session, string activation, string who, SessionProcess? process)
    {
        if (end is null || processOf is null || processEnded is null) { return; }
        try
        {
            if (process is not { StartedAt: not null } bound)
            { log($"role seat: role={role} session={who} has no exact process to watch; its end is not reported (a person vacates the seat)"); return; }
            while (!processEnded(bound)) { await delay(WatchEvery); }
            for (var attempt = 1; ; attempt++)
            {
                string? error;
                try { error = await end(role, session, activation, CancellationToken.None); }
                catch (Exception e) when (e is not OutOfMemoryException) { error = $"unavailable: {e.GetType().Name}"; }
                // Confirmed: ended now, or the relay holds no binding of this session's to end (already ended, replaced or killed).
                if (error is null or "stale" or "closed" or "killed")
                { log($"role seat: role={role} session={who} process ended; seat ended ({error ?? "confirmed"})"); return; }
                if (attempt == 1) { log($"role seat: role={role} session={who} process ended; seat end not confirmed ({error}), resending"); }
                await delay(RetryEvery);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        { log($"role seat: role={role} session={who} end watch stopped ({e.GetType().Name})"); }
    }
}
