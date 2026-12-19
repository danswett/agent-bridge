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
    // activation id, answered with the store's error code (null when claimed) and the seat epoch.
    public delegate Task<(string? Error, int Epoch)> Claim(string roleName, string roleClass, string sessionId, string activationId, CancellationToken ct);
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
    // The longest wait between retries of a claim that has not settled after Attempts (SettleAsync).
    public static readonly TimeSpan SettleMax = TimeSpan.FromMinutes(5);
    const int Attempts = 12;
    readonly Func<TimeSpan, Task> delay;
    // How often a seated session's exact process (pid and start time) is checked for its end.
    public static readonly TimeSpan WatchEvery = TimeSpan.FromSeconds(10);
    readonly End? end;
    readonly Func<string, SessionProcess?>? processOf;
    readonly Func<SessionProcess, bool>? processEnded;
    readonly RoleSeatRecords? records;
    readonly string? device;


    // end, processOf and processEnded together: the seat a session took here is ended (the stop proof a successor waits for,
    // roster-seats-phase1.md Succession) once that exact process has ended, and resent until the relay confirms it. Never
    // inferred from the session leaving discovery or from silence.
    public RoleSeatLaunchHook(ISessionLauncher launcher, Claim claim, Action<string> log, Func<TimeSpan, Task>? delay = null,
        End? end = null, Func<string, SessionProcess?>? processOf = null, Func<SessionProcess, bool>? processEnded = null,
        RoleSeatRecords? records = null, string? device = null)
    {
        (this.records, this.device) = (records, device);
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
        // The exact process that holds the seat, captured at registration while it runs and before the claim, which can retry
        // for about a minute: a process that ends during the claim is still the one whose end is reported. A later process of
        // the same session (a resume) is a new activation, and its own launch claims afresh.
        SessionProcess? bound = null;
        try { bound = processOf?.Invoke(session); }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"role seat: role={seat.Role} session={Who(session)} process lookup failed ({e.GetType().Name})"); }
        _ = ClaimAsync(seat.Role, seat.Class, session, seat.Activation, bound);
    }

    static string Who(string session) => session.Length > 8 ? session[..8] : session;

    // #8601: at startup, each seat this host's launches recorded. Its exact process still running: claimed again under its own
    // activation (the client renews the binding, or retakes it if the lease merely lapsed; Succession) and its exit watched. Ended
    // while the host was down: ended, never claimed. The recorded pid and start time decide, never the session's absence from
    // discovery. A record of another host device is never acted on.
    public Task RestoreAsync() => records is null || device is null || processEnded is null ? Task.CompletedTask
        : Task.WhenAll(records.All().Select(async r =>
        {
            try
            {
                if (r.Device != device) { log($"role seat: role={r.Role} session={Who(r.Session)} recorded by another host device; not restored"); return; }
                var process = new SessionProcess(r.Pid, r.StartedAt);
                var exited = processEnded(process);
                log($"role seat: role={r.Role} session={Who(r.Session)} restored after restart ({(exited ? "process ended" : "running")})");
                await (exited ? EndWhenExitedAsync(r.Role, r.Session, r.Activation, Who(r.Session), process)
                    : ClaimAsync(r.Role, r.Class, r.Session, r.Activation, process, restored: true));
            }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"role seat: role={r.Role} session={Who(r.Session)} not restored ({e.GetType().Name})"); }
        }));

    async Task ClaimAsync(string role, string kind, string session, string activation, SessionProcess? bound, bool restored = false)
    {
        var who = Who(session);
        // An unavailable or unknown claim (a lost reply, or a commit the store could not confirm) may have committed: it is retried
        // with the same activation, which the client adopts if it did, and if it stays uncertain the exit is still watched, its end
        // fenced to this activation.
        var uncertain = false;
        async Task<(string? Error, int Epoch)> Attempt()
        {
            try { var c = await claim(role, kind, session, activation, CancellationToken.None); uncertain |= c.Error is "unavailable" or "unknown"; return c; }
            catch (Exception e) when (e is not OutOfMemoryException) { uncertain = true; return ($"unavailable: {e.GetType().Name}", 0); }
        }
        static bool Retried(string? e) => e is "not-allowed" or "unavailable" or "unknown" || e?.StartsWith("unavailable:", StringComparison.Ordinal) == true;
        // Recorded before the first attempt: a claim the relay commits whose reply is lost, with the host stopping mid-retry, is still
        // restored and its exit watched. Epoch 0 until the claim's own epoch is known. A restored record is already there as it was.
        void Record(int at) { if (records is not null && device is not null && bound is { StartedAt: { } started }) { records.Put(new(role, kind, session, activation, device, at, bound.Id, started)); } }
        if (!restored) { Record(0); }
        var (error, epoch) = await Attempt();
        for (var attempt = 1; Retried(error) && attempt < Attempts; attempt++)
        {
            await delay(RetryEvery);
            (error, epoch) = await Attempt();
        }
        log(error is null ? $"role seat: role={role} session={who} claimed epoch={epoch}"
            : $"role seat: role={role} session={who} not claimed ({error}); the session runs unseated");
        // #8634: a claim still uncertain (the relay down at startup), or a restored seat refused only until the restarted host publishes
        // the session, keeps its record and is retried with backoff while its exact process runs; then its exit is watched as before.
        var settling = error is not null && (uncertain || restored && error == "not-allowed");
        // Refused for good: this binding is not held (or no longer), so nothing is restored or ended for it.
        if (error is not null && !settling) { records?.Remove(role, session, activation); return; }
        if (settling) { (error, epoch) = await SettleAsync(Attempt, Retried, error, role, who, bound); }
        // #8679: refused for good while settling is refused for good, as above.
        if (error is not null && !Retried(error)) { records?.Remove(role, session, activation); return; }
        if (error is null) { Record(epoch); }
        await EndWhenExitedAsync(role, session, activation, who, bound);
    }

    // Retried with backoff (RetryEvery doubled, at most SettleMax) until the claim settles, it is refused for good, or the exact
    // process ends; never once that process has ended, so a late claim cannot outlive its session's end.
    async Task<(string? Error, int Epoch)> SettleAsync(Func<Task<(string? Error, int Epoch)>> attempt, Func<string?, bool> retried, string? error,
        string role, string who, SessionProcess? bound)
    {
        var epoch = 0;
        if (processEnded is null || bound is not { StartedAt: not null } process) { return (error, epoch); }
        try
        {
            for (var wait = RetryEvery * 2; retried(error) && !processEnded(process); wait = wait * 2 < SettleMax ? wait * 2 : SettleMax)
            {
                await delay(wait);
                if (processEnded(process)) { break; }
                (error, epoch) = await attempt();
                if (error is null) { log($"role seat: role={role} session={who} claimed epoch={epoch} (settled late)"); }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"role seat: role={role} session={who} claim retry stopped ({e.GetType().Name})"); }
        return (error, epoch);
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
                {
                    records?.Remove(role, session, activation);
                    log($"role seat: role={role} session={who} process ended; seat ended ({error ?? "confirmed"})");
                    return;
                }
                if (attempt == 1) { log($"role seat: role={role} session={who} process ended; seat end not confirmed ({error}), resending"); }
                await delay(RetryEvery);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        { log($"role seat: role={role} session={who} end watch stopped ({e.GetType().Name})"); }
    }
}
